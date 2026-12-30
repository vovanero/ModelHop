using System.Text.Json.Nodes;

namespace ModelHop.Core;

/// <summary>Builds the environment for processes we start (Claude Desktop, Claude Code, terminals).</summary>
public static class ChildEnvironment
{
    private static readonly string[] DropPrefixes = { "CLAUDE", "ANTHROPIC" };

    private static readonly string[] DropExact =
    {
        "DISABLE_AUTOUPDATER", "DISABLE_MICROCOMPACT", "DISABLE_TELEMETRY", "DISABLE_ERROR_REPORTING",
        "DO_NOT_TRACK", "DISABLE_FEEDBACK_COMMAND", "DISABLE_BUG_COMMAND",
    };

    /// <summary>Every variable name the privacy settings can set.</summary>
    public static readonly string[] PrivacyVarNames =
    {
        "DISABLE_TELEMETRY", "DISABLE_ERROR_REPORTING", "CLAUDE_CODE_DISABLE_FEEDBACK_SURVEY",
        "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC",
    };

    /// <summary>Remove variables inherited from other Claude / Claude Code processes (including the one that may have started us).</summary>
    public static void Clean(IDictionary<string, string?> env)
    {
        foreach (var key in env.Keys.ToList())
        {
            if (DropPrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ||
                DropExact.Any(e => key.Equals(e, StringComparison.OrdinalIgnoreCase)))
                env.Remove(key);
        }
    }

    public static Dictionary<string, string> PrivacyVars(PrivacySettings p)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (p.DisableTelemetry) d["DISABLE_TELEMETRY"] = "1";
        if (p.DisableErrorReporting) d["DISABLE_ERROR_REPORTING"] = "1";
        if (p.DisableFeedbackSurvey) d["CLAUDE_CODE_DISABLE_FEEDBACK_SURVEY"] = "1";
        if (p.DisableNonessentialTraffic) d["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
        return d;
    }
}

/// <summary>Edits the "env" block of a Claude Code settings.json without touching other keys.</summary>
public static class ClaudeSettingsFile
{
    public static void MergeEnv(string settingsPath, IReadOnlyDictionary<string, string> set,
        IEnumerable<string> remove, string? backupDir)
    {
        var root = JsonUtil.ReadObjectOrEmpty(settingsPath);
        var env = root["env"] as JsonObject;
        var before = env?.ToJsonString();
        if (env is null)
        {
            env = new JsonObject();
            root["env"] = env;
        }

        foreach (var key in remove)
            if (!set.ContainsKey(key)) env.Remove(key);
        foreach (var (k, v) in set)
            env[k] = v;
        if (env.Count == 0) root.Remove("env");

        var after = (root["env"] as JsonObject)?.ToJsonString();
        if (before == after && File.Exists(settingsPath)) return;
        if (backupDir is not null) JsonUtil.Backup(settingsPath, backupDir);
        JsonUtil.WriteNode(settingsPath, root);
    }

    public static IReadOnlyDictionary<string, string> ReadEnv(string settingsPath)
    {
        var env = JsonUtil.ReadObjectOrEmpty(settingsPath)["env"] as JsonObject;
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (env is null) return d;
        foreach (var (k, v) in env)
            if (v is JsonValue jv && jv.TryGetValue<string>(out var s)) d[k] = s;
        return d;
    }
}
