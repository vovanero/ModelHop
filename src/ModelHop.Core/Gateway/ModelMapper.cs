namespace ModelHop.Core.Gateway;

public enum ModelTier { Unknown, Opus, Sonnet, Haiku, Fable }

/// <summary>Model ids Desktop and Claude Code see. The gateway maps them to the provider's real models.</summary>
public static class ClaudeSlots
{
    public const string Opus = "claude-opus-5-5";
    public const string Sonnet = "claude-sonnet-5-5";
    public const string Haiku = "claude-haiku-5-5";

    public static readonly IReadOnlyList<(string Id, ModelTier Tier)> All = new[]
    {
        (Opus, ModelTier.Opus), (Sonnet, ModelTier.Sonnet), (Haiku, ModelTier.Haiku),
    };
}

public static class ModelMapper
{
    public static ModelTier DetectTier(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return ModelTier.Unknown;
        var m = model.ToLowerInvariant();
        if (m.Contains("opus")) return ModelTier.Opus;
        if (m.Contains("sonnet")) return ModelTier.Sonnet;
        if (m.Contains("haiku")) return ModelTier.Haiku;
        if (m.Contains("fable")) return ModelTier.Fable;
        return ModelTier.Unknown;
    }

    public static bool LooksLikeClaude(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return true;
        var m = model.Trim().ToLowerInvariant();
        return m.StartsWith("claude", StringComparison.Ordinal) ||
               m is "opus" or "sonnet" or "haiku" or "fable" or "default" or "best" or "opusplan";
    }

    /// <summary>Provider model id for an incoming model id.</summary>
    public static string Map(ProviderConfig provider, string? incoming)
    {
        var models = provider.Models;
        incoming = incoming?.Trim() ?? "";

        if (incoming.Length > 0 && models.Overrides.TryGetValue(incoming, out var exact) && !string.IsNullOrWhiteSpace(exact))
            return exact.Trim();

        var target = DetectTier(incoming) switch
        {
            ModelTier.Opus or ModelTier.Fable => models.Opus,
            ModelTier.Sonnet => models.Sonnet,
            ModelTier.Haiku => models.Haiku,
            _ => null,
        };
        if (!string.IsNullOrWhiteSpace(target)) return target.Trim();

        if (LooksLikeClaude(incoming))
        {
            var fallback = FirstNonBlank(models.Default, models.Sonnet, models.Opus, models.Haiku);
            return fallback ?? incoming;
        }

        // Already a provider-native name (for example set directly in a Claude Code launcher).
        return incoming;
    }

    /// <summary>
    /// The provider that serves a request, by the model it names, and that provider's model id. This is what lets
    /// /model inside a running session move it to another provider. A Claude name, and a name <paramref name="home"/>
    /// has itself, stay there. A model another provider lists goes to that provider, except in a session that follows
    /// the tray: it was given the model names of the provider that was active when it started, so after a switch those
    /// names mean the same slot of the provider active now. A provider's id or name (its main model), and three or more
    /// letters that start one of its models ("glm", "qwen"), are a choice in any session and go to that provider.
    /// A name nobody has is passed on as it came: the provider is never guessed.
    /// </summary>
    public static (ProviderConfig Provider, string Model) Route(ProviderConfig home, string? incoming, IReadOnlyList<ProviderConfig> all, bool followsTray)
    {
        var name = incoming?.Trim() ?? "";
        // A home without slots of its own (Anthropic's API) has no use for a tier word in another provider's model name.
        if (name.Length == 0 || LooksLikeClaude(name) || (DetectTier(name) != ModelTier.Unknown && !home.Models.IsPassthrough) ||
            SlotOf(home, name) != ModelTier.Unknown ||
            (home.Models.Overrides.TryGetValue(name, out var overridden) && !string.IsNullOrWhiteSpace(overridden)))
            return (home, Map(home, name));

        var others = all.Where(p => !string.Equals(p.Id, home.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (others.FirstOrDefault(p => SlotOf(p, name) != ModelTier.Unknown) is { } owner)
        {
            if (!followsTray) return (owner, OwnModels(owner).First(m => string.Equals(m, name, StringComparison.OrdinalIgnoreCase)));
            var tier = SlotOf(owner, name);
            var slot = SlotTarget(home, tier);
            return (home, slot.Length > 0 ? slot : ClaudeSlots.All.FirstOrDefault(s => s.Tier == tier).Id ?? ClaudeSlots.Sonnet);
        }

        var asked = others.Prepend(home).ToList();
        if (asked.FirstOrDefault(p => IsNamed(p, name) && OwnModels(p).Any()) is { } named) return (named, OwnModels(named).First());
        // Letters alone are a short name. A full id is never swapped for a longer one that starts the same way.
        if (name.Length >= 3 && name.All(char.IsAsciiLetter))
            foreach (var p in asked)
                if (OwnModels(p).FirstOrDefault(m => Begins(m, name)) is { } begun) return (p, begun);

        return (home, Map(home, name));
    }

    /// <summary>A provider's models, the main one first.</summary>
    public static IEnumerable<string> OwnModels(ProviderConfig p) =>
        new[] { p.Models.Default, p.Models.Sonnet, p.Models.Opus, p.Models.Haiku }.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim());

    /// <summary>
    /// What to type after /model to reach a provider's main model from a session of <paramref name="home"/>: "glm" for
    /// glm-5.3, else the provider's id. Null when neither leads there.
    /// </summary>
    public static string? ShortName(ProviderConfig home, ProviderConfig p, IReadOnlyList<ProviderConfig> all, bool followsTray)
    {
        if (OwnModels(p).FirstOrDefault() is not { } main) return null;
        var letters = string.Concat(main[(main.LastIndexOf('/') + 1)..].TakeWhile(char.IsAsciiLetter));
        return new[] { letters, p.Id }.FirstOrDefault(name => name.Length >= 3 &&
            Route(home, name, all, followsTray) is var (to, model) && to.Id == p.Id && model == main);
    }

    private static bool IsNamed(ProviderConfig p, string text) =>
        string.Equals(p.Id, text, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Name, text, StringComparison.OrdinalIgnoreCase);

    /// <summary>"glm" begins "glm-5.3", and "gpt" begins "openai/gpt-5".</summary>
    private static bool Begins(string model, string text) =>
        model.StartsWith(text, StringComparison.OrdinalIgnoreCase) ||
        model[(model.LastIndexOf('/') + 1)..].StartsWith(text, StringComparison.OrdinalIgnoreCase);

    /// <summary>Which slot of <paramref name="p"/> uses this exact model id (Unknown when none).</summary>
    public static ModelTier SlotOf(ProviderConfig p, string model)
    {
        var m = p.Models;
        if (Same(m.Opus, model)) return ModelTier.Opus;
        if (Same(m.Sonnet, model)) return ModelTier.Sonnet;
        if (Same(m.Haiku, model)) return ModelTier.Haiku;
        if (Same(m.Default, model)) return ModelTier.Sonnet;
        return ModelTier.Unknown;

        static bool Same(string a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim(), b, StringComparison.OrdinalIgnoreCase);
    }

    public static string SlotTarget(ProviderConfig provider, ModelTier tier)
    {
        var m = provider.Models;
        var direct = tier switch
        {
            ModelTier.Opus or ModelTier.Fable => m.Opus,
            ModelTier.Sonnet => m.Sonnet,
            ModelTier.Haiku => m.Haiku,
            _ => m.Default,
        };
        return FirstNonBlank(direct, m.Default, m.Sonnet, m.Opus, m.Haiku) ?? "";
    }

    private static string? FirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}
