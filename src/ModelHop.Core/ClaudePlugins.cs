using System.Text.Json.Nodes;

namespace ModelHop.Core;

/// <summary>
/// Lets a Claude Code config folder load the plugins installed in another plugins folder. Two keys in that config
/// folder's settings.json do it (verified with Claude Code 2.1.330, in "plugin list" and in a real session):
/// env.CLAUDE_CODE_PLUGIN_CACHE_DIR names the folder that holds the installs, and enabledPlugins turns each one on.
/// </summary>
public static class ClaudePlugins
{
    public const string FolderVariable = "CLAUDE_CODE_PLUGIN_CACHE_DIR";
    private const string EnabledKey = "enabledPlugins";

    /// <summary>The enabledPlugins map of a settings.json; empty when the file or the key is missing.</summary>
    public static JsonObject ReadEnabled(string settingsFile) =>
        JsonUtil.ReadObjectOrEmpty(settingsFile)[EnabledKey]?.DeepClone() as JsonObject ?? new JsonObject();

    /// <summary>
    /// Points <paramref name="settingsFile"/> at <paramref name="pluginsFolder"/> and copies <paramref name="enabled"/> into it.
    /// Keys in <paramref name="previous"/> (copied earlier) that are gone from <paramref name="enabled"/> are removed; every
    /// other key stays. A null folder removes the variable.
    /// </summary>
    /// <returns>True when the file changed.</returns>
    public static bool Apply(string settingsFile, string? pluginsFolder, JsonObject enabled, IEnumerable<string> previous, string backupDir)
    {
        var root = JsonUtil.ReadObjectOrEmpty(settingsFile);
        var before = root.ToJsonString();

        var env = root["env"] as JsonObject ?? new JsonObject();
        if (pluginsFolder is null) env.Remove(FolderVariable);
        else env[FolderVariable] = pluginsFolder;
        SetOrRemove(root, "env", env);

        var map = root[EnabledKey] as JsonObject ?? new JsonObject();
        foreach (var key in previous)
            if (!enabled.ContainsKey(key)) map.Remove(key);
        foreach (var (key, value) in enabled) map[key] = value?.DeepClone();
        SetOrRemove(root, EnabledKey, map);

        if (root.ToJsonString() == before) return false;
        JsonUtil.Backup(settingsFile, backupDir);
        JsonUtil.WriteNode(settingsFile, root);
        return true;
    }

    private static void SetOrRemove(JsonObject root, string key, JsonObject value)
    {
        if (value.Count == 0) root.Remove(key);
        else if (!ReferenceEquals(root[key], value)) root[key] = value; // a node that is already attached cannot be assigned again
    }
}
