using System.Text.Json.Nodes;

namespace ModelHop.Core.Gateway;

/// <summary>Removes Anthropic-only parts of a Messages API request that other providers reject.</summary>
public static class RequestSanitizer
{
    private static readonly HashSet<string> StandardFields = new(StringComparer.Ordinal)
    {
        "model", "messages", "system", "max_tokens", "metadata", "stop_sequences", "stream",
        "temperature", "top_p", "top_k", "tools", "tool_choice", "thinking",
    };

    /// <returns>Short descriptions of what was removed, for the traffic log.</returns>
    public static List<string> Apply(JsonObject body, SanitizeOptions o)
    {
        var removed = new List<string>();

        if (o.StripUnknownFields)
        {
            foreach (var key in body.Select(kv => kv.Key).ToList())
            {
                if (StandardFields.Contains(key) || (o.KeepEffort && key == "output_config")) continue;
                body.Remove(key);
                removed.Add(key);
            }
        }

        if (o.Thinking == ThinkingMode.Strip)
        {
            if (body.Remove("thinking")) removed.Add("thinking");
            var blocks = StripThinkingBlocks(body);
            if (blocks > 0) removed.Add($"{blocks} thinking blocks");
        }

        if (o.StripServerTools && body["tools"] is JsonArray tools)
        {
            var dropped = new List<string>();
            for (var i = tools.Count - 1; i >= 0; i--)
            {
                if (IsCustomTool(tools[i])) continue;
                dropped.Add((tools[i] as JsonObject)?["name"]?.GetValue<string>() ?? "?");
                tools.RemoveAt(i);
            }
            if (dropped.Count > 0)
            {
                removed.Add("server tools: " + string.Join(",", dropped));
                if (tools.Count == 0)
                {
                    body.Remove("tools");
                    body.Remove("tool_choice");
                }
                else if (body["tool_choice"] is JsonObject choice &&
                         choice["name"]?.GetValue<string>() is { } chosen && dropped.Contains(chosen))
                {
                    body.Remove("tool_choice");
                }
            }
        }

        if (o.StripCacheControl)
        {
            var n = RemoveKeyRecursive(body, "cache_control");
            if (n > 0) removed.Add($"{n} cache_control");
        }

        if (o.MaxTokensCap > 0 && body["max_tokens"] is JsonValue mt && mt.TryGetValue<int>(out var maxTokens) &&
            maxTokens > o.MaxTokensCap)
        {
            body["max_tokens"] = o.MaxTokensCap;
            removed.Add($"max_tokens {maxTokens}->{o.MaxTokensCap}");
        }

        return removed;
    }

    /// <summary>
    /// Tool search for a provider that does not know it. Claude Code sends its MCP tools marked defer_loading, and its
    /// ToolSearch tool answers with tool_reference parts; Anthropic's API then shows the model only the tools it asked
    /// for. The same happens here: tools nobody asked for are left out, and a reference becomes a line of text.
    /// </summary>
    /// <returns>How many tools were left out.</returns>
    public static int ResolveDeferredTools(JsonObject body)
    {
        static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        var asked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in (body["messages"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            foreach (var part in (message["content"] as JsonArray)?.OfType<JsonObject>() ?? [])
            {
                if (Text(part["type"]) == "tool_use") asked.Add(Text(part["name"])); // used before, so it stays known
                if (part["content"] is not JsonArray result) continue;
                for (var i = 0; i < result.Count; i++)
                {
                    if (result[i] is not JsonObject reference || Text(reference["type"]) != "tool_reference") continue;
                    var name = Text(reference["tool_name"]);
                    asked.Add(name);
                    result[i] = new JsonObject { ["type"] = "text", ["text"] = $"The tool {name} is loaded now. Call it directly." };
                }
            }
        }
        if (body["tools"] is not JsonArray tools) return 0;
        var left = 0;
        for (var i = tools.Count - 1; i >= 0; i--)
        {
            if (tools[i] is not JsonObject tool || tool["defer_loading"] is not JsonValue deferred) continue;
            tool.Remove("defer_loading");
            if (!deferred.TryGetValue<bool>(out var later) || !later || asked.Contains(Text(tool["name"]))) continue;
            tools.RemoveAt(i);
            left++;
        }
        return left;
    }

    private static bool IsCustomTool(JsonNode? tool)
    {
        if (tool is not JsonObject t) return false;
        var type = t["type"];
        if (type is null) return true;
        return type is JsonValue v && v.TryGetValue<string>(out var s) && s == "custom";
    }

    private static int StripThinkingBlocks(JsonObject body)
    {
        if (body["messages"] is not JsonArray messages) return 0;
        var count = 0;
        foreach (var msg in messages.OfType<JsonObject>())
        {
            if (msg["content"] is not JsonArray content) continue;
            for (var i = content.Count - 1; i >= 0; i--)
            {
                var type = (content[i] as JsonObject)?["type"]?.GetValue<string>();
                if (type is "thinking" or "redacted_thinking")
                {
                    content.RemoveAt(i);
                    count++;
                }
            }
            if (content.Count == 0)
                content.Add(new JsonObject { ["type"] = "text", ["text"] = " " });
        }
        return count;
    }

    private static int RemoveKeyRecursive(JsonNode? node, string key)
    {
        var count = 0;
        switch (node)
        {
            case JsonObject obj:
                if (obj.Remove(key)) count++;
                foreach (var kv in obj.ToList()) count += RemoveKeyRecursive(kv.Value, key);
                break;
            case JsonArray arr:
                foreach (var item in arr) count += RemoveKeyRecursive(item, key);
                break;
        }
        return count;
    }

    private static readonly System.Text.RegularExpressions.Regex IdentityLine = new(
        @"You are powered by the model named (?<name>.+?)\. The exact model ID is (?<id>[A-Za-z0-9._:/\-\[\]]+?)\.(?=\s|$)",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Claude Code tells the model "You are powered by the model named Opus 5.5 ...". Rewrite that sentence to the model
    /// that really answers, so asking "which model are you?" gives a true answer. Returns true when something changed.
    /// </summary>
    /// <summary>Lowers max_tokens to <paramref name="cap"/>. The note for the log, or null when it was within the cap.</summary>
    public static string? CapMaxTokens(JsonObject body, int cap)
    {
        if (cap <= 0 || body["max_tokens"] is not JsonValue value || !value.TryGetValue<int>(out var asked) || asked <= cap) return null;
        body["max_tokens"] = cap;
        return $"max_tokens {asked}->{cap}";
    }

    public static bool FixIdentity(JsonObject body, string realModel, string providerName)
    {
        if (string.IsNullOrWhiteSpace(realModel)) return false;
        var replacement = $"You are powered by the model {realModel}, served by {providerName} through ModelHop " +
                          $"(the client may label it with a Claude model name). The exact model ID is {realModel}.";
        var changed = false;
        string Fix(string text)
        {
            var result = IdentityLine.Replace(text, _ => replacement);
            if (result != text) changed = true;
            return result;
        }

        switch (body["system"])
        {
            case JsonValue v when v.TryGetValue<string>(out var s):
                body["system"] = Fix(s);
                break;
            case JsonArray blocks:
                foreach (var block in blocks.OfType<JsonObject>())
                    if (block["text"] is JsonValue tv && tv.TryGetValue<string>(out var t))
                        block["text"] = Fix(t);
                break;
        }
        return changed;
    }

    /// <summary>Rough token estimate (about 4 characters per token) for emulated count_tokens.</summary>
    public static int EstimateTokens(JsonObject body)
    {
        long chars = 0;
        foreach (var field in new[] { "system", "messages", "tools" })
            if (body[field] is { } n) chars += n.ToJsonString().Length;
        return (int)Math.Max(1, Math.Ceiling(chars / 4.0));
    }
}
