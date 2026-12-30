using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelHop.Core.Gateway;

namespace ModelHop.Core;

/// <summary>
/// Puts a portable Desktop profile into third-party (3P) inference mode, pointed at our gateway.
/// Claude Desktop reads this from %LOCALAPPDATA%\Claude-3p (verified with Desktop 6.28899: "[managedConfig]
/// configuration at launch { type: 'local' }", "[custom-3p] 3P mode active"); DesktopLauncher links that folder
/// to the profile folder. Layout:
///   claude_desktop_config.json   { "deploymentMode": "3p", ... }
///   configLibrary\_meta.json     { "appliedId": "&lt;uuid&gt;", "entries": [ { "id", "name" } ] }
///   configLibrary\&lt;uuid&gt;.json  flat policy keys: inferenceProvider, inferenceGatewayBaseUrl, ...
/// </summary>
public static class ThirdPartyConfigWriter
{
    private static readonly Regex IdPattern = new("^[a-f0-9-]{36}$", RegexOptions.Compiled);
    public const string DesktopConfigFile = "claude_desktop_config.json";

    /// <param name="instructions">Rules shown to every chat and Code session as Desktop's organization instructions
    /// (at most <see cref="ClaudeRules.DesktopChatLimit"/> characters); null removes them.</param>
    public static string Write(string desktopDir, string? existingId, string gatewayUrl, string localToken,
        PrivacySettings privacy, string entryName, string backupDir, string? instructions = null)
    {
        Directory.CreateDirectory(desktopDir);

        // 1) Deployment mode
        var cfgPath = Path.Combine(desktopDir, DesktopConfigFile);
        var cfg = JsonUtil.ReadObjectOrEmpty(cfgPath);
        if (cfg["deploymentMode"]?.GetValue<string>() != "3p")
        {
            JsonUtil.Backup(cfgPath, backupDir);
            cfg["deploymentMode"] = "3p";
            JsonUtil.WriteNode(cfgPath, cfg);
        }

        // 2) Our config entry (other keys a person added in Desktop's own settings stay)
        var lib = Path.Combine(desktopDir, "configLibrary");
        Directory.CreateDirectory(lib);
        var id = existingId is not null && IdPattern.IsMatch(existingId) ? existingId : Guid.NewGuid().ToString("D");
        var entryPath = Path.Combine(lib, id + ".json");
        var entry = JsonUtil.ReadObjectOrEmpty(entryPath);
        entry["deploymentMode"] = "3p";                     // start in 3P, no claude.ai sign-in choice
        entry["disableDeploymentModeChooser"] = true;
        entry["inferenceProvider"] = "gateway";
        entry["inferenceGatewayBaseUrl"] = gatewayUrl;
        entry["inferenceGatewayApiKey"] = localToken;      // plain text; Desktop seals it with DPAPI on start
        entry["inferenceGatewayAuthScheme"] = "x-api-key";
        entry["inferenceModels"] = new JsonArray(ClaudeSlots.All.Select(s => (JsonNode)JsonValue.Create(s.Id)!).ToArray());
        entry["modelDiscoveryEnabled"] = true;
        entry["isClaudeCodeForDesktopEnabled"] = true;
        entry["disableEssentialTelemetry"] = privacy.ThirdPartyDesktopTelemetryOff;
        entry["disableNonessentialTelemetry"] = privacy.ThirdPartyDesktopTelemetryOff;
        if (instructions is { Length: > 0 }) entry["organizationInstructions"] = instructions;
        else entry.Remove("organizationInstructions");
        JsonUtil.WriteNode(entryPath, entry);

        // 3) Applied pointer + library listing
        var metaPath = Path.Combine(lib, "_meta.json");
        var meta = JsonUtil.ReadObjectOrEmpty(metaPath);
        meta["appliedId"] = id;
        if (meta["entries"] is not JsonArray entries)
        {
            entries = new JsonArray();
            meta["entries"] = entries;
        }
        var mine = entries.OfType<JsonObject>().FirstOrDefault(e => e["id"]?.GetValue<string>() == id);
        if (mine is null)
        {
            mine = new JsonObject { ["id"] = id };
            entries.Add(mine);
        }
        mine["name"] = entryName;
        JsonUtil.WriteNode(metaPath, meta);
        return id;
    }

    /// <summary>For an official profile: make sure it is not left in 3P mode.</summary>
    public static void EnsureOfficial(string desktopDir, string backupDir)
    {
        var cfgPath = Path.Combine(desktopDir, DesktopConfigFile);
        if (!File.Exists(cfgPath)) return;
        var cfg = JsonUtil.ReadObjectOrEmpty(cfgPath);
        if (cfg["deploymentMode"]?.GetValue<string>() != "3p") return;
        JsonUtil.Backup(cfgPath, backupDir);
        cfg.Remove("deploymentMode");
        JsonUtil.WriteNode(cfgPath, cfg);
    }
}
