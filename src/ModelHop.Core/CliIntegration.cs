using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using ModelHop.Core.Gateway;
using Microsoft.Win32;

namespace ModelHop.Core;

/// <summary>Claude Code CLI helpers: .bat launchers, permanent env, settings.json env, terminals.</summary>
public sealed class CliIntegration
{
    private static readonly string[] ProviderVarNames =
    {
        "ANTHROPIC_BASE_URL", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_API_KEY", "ANTHROPIC_MODEL",
        "ANTHROPIC_DEFAULT_OPUS_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL", "ANTHROPIC_DEFAULT_HAIKU_MODEL",
        "ANTHROPIC_DEFAULT_FABLE_MODEL", "CLAUDE_CONFIG_DIR",
        "CLAUDE_CODE_MAX_CONTEXT_TOKENS", "CLAUDE_CODE_MAX_OUTPUT_TOKENS", "CLAUDE_CODE_AUTO_COMPACT_WINDOW",
        "ENABLE_TOOL_SEARCH", "CLAUDE_CODE_ATTRIBUTION_HEADER", HintHeaders,
    };

    /// <summary>Makes Claude Code say what a request is for, so the gateway can tell a summary from an ordinary turn.</summary>
    private const string HintHeaders = "CLAUDE_CODE_GATEWAY_HINT_HEADERS";

    private static readonly string[] ModelVarNames =
    {
        "ANTHROPIC_MODEL", "ANTHROPIC_DEFAULT_OPUS_MODEL", "ANTHROPIC_DEFAULT_SONNET_MODEL", "ANTHROPIC_DEFAULT_HAIKU_MODEL",
        "ANTHROPIC_DEFAULT_FABLE_MODEL", "CLAUDE_CODE_MAX_CONTEXT_TOKENS", "CLAUDE_CODE_MAX_OUTPUT_TOKENS", "CLAUDE_CODE_AUTO_COMPACT_WINDOW",
        "ENABLE_TOOL_SEARCH", "CLAUDE_CODE_ATTRIBUTION_HEADER",
    };

    private readonly PortablePaths _paths;
    private readonly ConfigStore _store;
    private readonly Vault _vault;
    private readonly GatewayServer _gateway;

    public CliIntegration(PortablePaths paths, ConfigStore store, Vault vault, GatewayServer gateway)
    {
        _paths = paths;
        _store = store;
        _vault = vault;
        _gateway = gateway;
    }

    public string CliConfigDir => _store.Config.Cli.ConfigDirMode == CliConfigDirMode.Portable
        ? _paths.CliConfigDir
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    public string CliSettingsFile => Path.Combine(CliConfigDir, "settings.json");

    // ---------- claude.exe discovery ----------

    /// <summary>Override, then claude on PATH, then the newest engine a portable Desktop profile downloaded.</summary>
    public string? FindClaudeExe()
    {
        var o = _store.Config.Cli.ClaudeExeOverride;
        if (!string.IsNullOrWhiteSpace(o) && File.Exists(o)) return o;

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim().Trim('"'), "claude.exe");
                if (File.Exists(candidate) && !candidate.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }
            catch (ArgumentException) { /* odd PATH entry */ }
        }

        var desktopDirs = _store.Config.Profiles.Select(p => _paths.Resolve(p.DesktopDir));
        return ClaudeInstallation.FindNewestEngine(desktopDirs);
    }

    /// <summary>data\modelhop\claude-exe.txt: path the .bat launchers use (root-relative when inside the portable folder).</summary>
    public string? UpdateClaudeExePointer()
    {
        var exe = FindClaudeExe();
        if (exe is null)
        {
            if (File.Exists(_paths.ClaudeExePointerFile)) File.Delete(_paths.ClaudeExePointerFile);
            return null;
        }
        JsonUtil.WriteTextAtomic(_paths.ClaudeExePointerFile, _paths.MakeRelative(exe));
        return exe;
    }

    // ---------- environment for a provider ----------

    public Dictionary<string, string> BuildEnv(ProviderConfig p, BatMode mode, bool includeSecret = true)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (mode == BatMode.Gateway)
        {
            env["ANTHROPIC_BASE_URL"] = $"http://127.0.0.1:{_store.Config.Gateway.Port}/p/{Uri.EscapeDataString(p.Id)}";
            if (includeSecret) env["ANTHROPIC_AUTH_TOKEN"] = _store.LocalToken;
            env[HintHeaders] = "1";
        }
        else
        {
            env["ANTHROPIC_BASE_URL"] = p.BaseUrl;
            if (includeSecret)
            {
                var key = _vault.Get(SecretNames.Provider(p.Id))
                          ?? throw new InvalidOperationException($"No API key for '{p.Name}'.");
                if (p.Auth is AuthScheme.Bearer or AuthScheme.Both) env["ANTHROPIC_AUTH_TOKEN"] = key;
                if (p.Auth is AuthScheme.XApiKey or AuthScheme.Both) env["ANTHROPIC_API_KEY"] = key;
            }
            // Tool search needs the gateway, which hands the provider the tools the model asks for.
            if (!p.Models.IsPassthrough) env["ENABLE_TOOL_SEARCH"] = "false";
            // Such a session stays with this provider. Through the gateway the window is set per model, see OtherModels.
            if (AutoCompactWindow(p) is { } window) env["CLAUDE_CODE_AUTO_COMPACT_WINDOW"] = window.ToString();
        }

        foreach (var (k, v) in ModelEnv(p)) env[k] = v;
        foreach (var (k, v) in ChildEnvironment.PrivacyVars(_store.Config.Privacy)) env[k] = v;
        return env;
    }

    /// <summary>
    /// Real model names (so Claude Code shows e.g. "glm-5.3" instead of "Opus" and /model lists the provider's models)
    /// plus the context window / output limit Claude Code cannot know for non-Claude models, and the two switches such
    /// models need.
    /// The gateway passes a provider's own names through. In a session that follows the tray it maps another provider's
    /// names by slot, so the names a session started with keep working after a switch.
    /// </summary>
    public static Dictionary<string, string> ModelEnv(ProviderConfig p)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!p.Models.IsPassthrough)
        {
            var opus = ModelMapper.SlotTarget(p, ModelTier.Opus);
            var sonnet = ModelMapper.SlotTarget(p, ModelTier.Sonnet);
            var haiku = ModelMapper.SlotTarget(p, ModelTier.Haiku);
            env["ANTHROPIC_DEFAULT_OPUS_MODEL"] = opus;
            env["ANTHROPIC_DEFAULT_FABLE_MODEL"] = opus;
            env["ANTHROPIC_DEFAULT_SONNET_MODEL"] = sonnet;
            env["ANTHROPIC_DEFAULT_HAIKU_MODEL"] = haiku;
            env["ANTHROPIC_MODEL"] = string.IsNullOrWhiteSpace(p.Models.Default) ? opus : p.Models.Default;
            // Only Anthropic's own API reads the billing line; one that changes with every request defeats another
            // provider's prompt cache.
            env["CLAUDE_CODE_ATTRIBUTION_HEADER"] = "0";
        }
        if (p.ContextWindow > 0) env["CLAUDE_CODE_MAX_CONTEXT_TOKENS"] = p.ContextWindow.ToString();
        if (p.MaxOutputTokens > 0) env["CLAUDE_CODE_MAX_OUTPUT_TOKENS"] = p.MaxOutputTokens.ToString();
        return env;
    }

    /// <summary>
    /// How full the context may get before Claude Code compacts: the provider's own value, else a little below its context
    /// window. A server that rejects a request over that window (such as a local llama.cpp) otherwise has no room for the
    /// summary request, which carries the whole conversation. Claude Code accepts no less than 100000.
    /// </summary>
    public static int? AutoCompactWindow(ProviderConfig p) =>
        p.AutoCompactWindow > 0 ? Math.Max(100000, p.AutoCompactWindow)
        : p.ContextWindow - AutoCompactHeadroom is >= 100000 and var window ? window : null;

    private const int AutoCompactHeadroom = 11072;

    public string ActiveEnvFile => Path.Combine(_paths.StateDir, "active-env.cmd");

    /// <summary>data\modelhop\active-env.cmd: model names and limits of the active provider, read by claude-active.bat at start.</summary>
    public void WriteActiveEnv()
    {
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("rem Written by ModelHop whenever the active provider or its models change.");
        foreach (var n in ModelVarNames) sb.AppendLine($"set \"{n}=\"");
        var p = _store.SnapshotActiveProvider();
        if (p is not null)
            foreach (var (k, v) in ModelEnv(p)) sb.AppendLine($"set \"{k}={EscapeBat(v)}\"");
        JsonUtil.WriteTextAtomic(ActiveEnvFile, sb.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n"));
        WriteSettingsFile(null, _store.Config.Cli.ShowStatusLine, hops: true); // the plugin switches follow the active provider too
    }

    public string StatusLineFile(string? providerId) =>
        Path.Combine(_paths.StateDir, "statusline", (providerId ?? "active") + ".json");

    /// <summary>
    /// The --settings file of a launcher: the status line ("provider · real model" from the gateway) and the plugins
    /// the provider runs without. Null when there is nothing to put in it.
    /// </summary>
    /// <param name="pinned">The launcher's provider; null for the launcher that follows the tray.</param>
    /// <param name="hops">The session runs through the gateway, so /model can take it to the other providers.</param>
    public string? WriteSettingsFile(ProviderConfig? pinned, bool statusLine, bool hops)
    {
        var root = new System.Text.Json.Nodes.JsonObject();
        if (statusLine)
        {
            root["statusLine"] = StatusLineCommand(pinned is null ? "" : "?p=" + Uri.EscapeDataString(pinned.Id));
        }
        if (hops)
        {
            var windows = new System.Text.Json.Nodes.JsonObject();
            var rows = OtherModels(pinned, windows);
            if (rows.Count > 0) root["modelPicker"] = new System.Text.Json.Nodes.JsonObject { ["options"] = rows };
            if (windows.Count > 0) root["modelSettings"] = windows;
        }
        var provider = pinned ?? _store.SnapshotActiveProvider();
        var off = new System.Text.Json.Nodes.JsonObject();
        foreach (var plugin in provider?.DisabledPlugins ?? [])
            off[plugin] = false;
        if (off.Count > 0) root["enabledPlugins"] = off;
        // The user's choice per provider, and never for Claude models: there Claude Code keeps its own check.
        if (provider is { SkipWebFetchPreflight: true, Models.IsPassthrough: false }) root["skipWebFetchPreflight"] = true;
        // The launcher that follows the tray always names its file: the active provider can change after it is written.
        if (root.Count == 0 && pinned is not null) return null;
        var path = StatusLineFile(pinned?.Id);
        JsonUtil.WriteNode(path, root);
        return path;
    }

    // ---------- moving a session with /model ----------

    /// <summary>Providers a session can move to: they have a key and models of their own.</summary>
    private List<ProviderConfig> ReachableProviders() => _store.SnapshotProviders()
        .Where(p => ModelMapper.OwnModels(p).Any() && _vault.IsOpen && !string.IsNullOrEmpty(_vault.Get(SecretNames.Provider(p.Id)))).ToList();

    /// <summary>Per reachable provider: what to type after /model for its main model, and that model.</summary>
    public List<(ProviderConfig Provider, string Name, string Model)> SwitchNames()
    {
        var all = _store.SnapshotProviders();
        return ReachableProviders().Select(p => (p, ModelMapper.ShortName(new ProviderConfig(), p, all, followsTray: false) ?? p.Id, ModelMapper.OwnModels(p).First())).ToList();
    }

    /// <summary>
    /// The other providers' models for Claude Code's own /model list. A session that follows the tray only lists the short
    /// names: there a full model name means a slot of the provider that is active.
    /// </summary>
    /// <param name="windows">
    /// Gets the auto-compact window of each model the session can reach. The environment variable would hold for all of them,
    /// so a session that starts with a small local model would compact a model with a million tokens just as early.
    /// </param>
    private System.Text.Json.Nodes.JsonArray OtherModels(ProviderConfig? pinned, System.Text.Json.Nodes.JsonObject windows)
    {
        var rows = new System.Text.Json.Nodes.JsonArray();
        if ((pinned ?? _store.SnapshotActiveProvider()) is not { } home) return rows;
        var all = _store.SnapshotProviders();
        var own = new HashSet<string>(ModelMapper.OwnModels(home), StringComparer.OrdinalIgnoreCase);
        foreach (var model in own) SetWindow(home, model);
        var listed = new HashSet<string>(own, StringComparer.OrdinalIgnoreCase);
        foreach (var provider in ReachableProviders().Where(p => pinned is null || p.Id != pinned.Id))
        {
            var models = ModelMapper.OwnModels(provider).ToList();
            var name = ModelMapper.ShortName(home, provider, all, followsTray: pinned is null);
            foreach (var model in pinned is null ? models.Take(1) : models)
            {
                var id = model == models[0] ? name ?? (pinned is null ? null : model) : model;
                if (id is null || !listed.Add(id)) continue;
                var row = new System.Text.Json.Nodes.JsonObject { ["model"] = id, ["label"] = model, ["description"] = provider.Name };
                // Claude Code gives one window to all names it does not know. A main model with a million tokens is listed
                // as one that behaves like a Claude model of that size, so it keeps its own.
                if (model == models[0] && provider.ContextWindow >= 1_000_000) row["behavesAs"] = ClaudeSlots.Opus;
                rows.Add(row);
                SetWindow(provider, id);
                if (pinned is not null && !own.Contains(model)) SetWindow(provider, model); // a main model's full name works too
            }
        }
        return rows;

        void SetWindow(ProviderConfig p, string name)
        {
            // With a million tokens Claude Code's own window fits. And a router's name for a Claude model
            // ("anthropic/claude-opus-5-6") would set the window of that model itself, which Anthropic's API serves.
            if ((p.AutoCompactWindow == 0 && p.ContextWindow >= 1_000_000) || windows.ContainsKey(name) ||
                (home.Models.IsPassthrough && name.Contains("claude", StringComparison.OrdinalIgnoreCase))) return;
            if (AutoCompactWindow(p) is { } window) windows[name] = new System.Text.Json.Nodes.JsonObject { ["autoCompactWindow"] = window };
        }
    }

    private System.Text.Json.Nodes.JsonObject StatusLineCommand(string query) => new()
    {
        ["type"] = "command",
        ["command"] = $"curl.exe -s --max-time 2 --data-binary '@-' \"http://127.0.0.1:{_store.Config.Gateway.Port}/modelhop/status{query}\"",
        ["padding"] = 0,
    };

    /// <summary>Rewrites every generated file (launchers, active env, claude command) after providers or settings change.</summary>
    public List<string> RefreshGeneratedFiles()
    {
        var problems = new List<string>();
        try { WriteActiveEnv(); } catch (Exception ex) { problems.Add("active-env: " + ex.Message); }
        // The claude command calls a launcher for every provider it offers, so a provider added later needs one too.
        var shim = _store.Config.Cli.CommandOn && File.Exists(ShimPath);
        foreach (var p in _store.SnapshotProviders())
        {
            var bat = BatPath(p);
            var exists = File.Exists(bat);
            if (!exists && !shim) continue;
            try { GenerateBat(p, exists && !File.ReadAllText(bat).Contains("--ensure-running") ? BatMode.Direct : BatMode.Gateway); }
            catch (Exception ex) { problems.Add($"{Path.GetFileName(bat)}: {ex.Message}"); }
        }
        try { if (shim || File.Exists(ActiveBatPath)) GenerateActiveBat(); } catch (Exception ex) { problems.Add("claude-active.bat: " + ex.Message); }
        if (shim)
        {
            try
            {
                var real = FindClaudeExe();
                if (real is not null)
                    File.WriteAllText(ShimPath, BuildShim(real).Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
            }
            catch (Exception ex) { problems.Add("claude.cmd: " + ex.Message); }
        }
        return problems;
    }

    /// <summary>
    /// "Open Claude Code here": runs the system-wide claude command (respecting its mode) in <paramref name="dir"/>,
    /// or, when that mode is Normal, Claude Code on the active provider.
    /// </summary>
    public Process OpenClaudeHere(string? dir)
    {
        var workDir = dir is not null && Directory.Exists(dir) ? dir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (_store.Config.Cli.CommandOn && File.Exists(ShimPath))
        {
            var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, WorkingDirectory = workDir };
            ChildEnvironment.Clean(psi.Environment);
            psi.Arguments = $"/k \"title Claude Code & \"{ShimPath}\"\"";
            return Process.Start(psi) ?? throw new InvalidOperationException("Could not open a terminal.");
        }
        var p = _store.SnapshotActiveProvider() ?? throw new InvalidOperationException("No active provider.");
        return OpenTerminal(p, runClaude: true, workDir);
    }

    // ---------- .bat launchers ----------

    public string BatPath(ProviderConfig p) => Path.Combine(_paths.LaunchersDir, $"claude-{p.Id}.bat");

    public string ActiveBatPath => Path.Combine(_paths.LaunchersDir, "claude-active.bat");

    /// <summary>Gateway route without a provider pin: requests follow the provider selected in the tray.</summary>
    public Dictionary<string, string> BuildActiveEnv(bool includeSecret = true)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ANTHROPIC_BASE_URL"] = $"http://127.0.0.1:{_store.Config.Gateway.Port}",
            [HintHeaders] = "1",
        };
        if (includeSecret) env["ANTHROPIC_AUTH_TOKEN"] = _store.LocalToken;
        foreach (var (k, v) in ChildEnvironment.PrivacyVars(_store.Config.Privacy)) env[k] = v;
        return env;
    }

    public string GenerateBat(ProviderConfig p, BatMode mode, string? targetPath = null) =>
        WriteBat(targetPath ?? BatPath(p), p.Name, mode, BuildEnv(p, mode, includeSecret: mode == BatMode.Direct), p, activeEnv: false);

    /// <summary>launchers\claude-active.bat: Claude Code on whatever provider is active in the tray.</summary>
    public string GenerateActiveBat(string? targetPath = null) =>
        WriteBat(targetPath ?? ActiveBatPath, "active provider (follows the tray)", BatMode.Gateway, BuildActiveEnv(includeSecret: false), null, activeEnv: true);

    private string WriteBat(string path, string title, BatMode mode, Dictionary<string, string> env, ProviderConfig? pinned, bool activeEnv)
    {
        Directory.CreateDirectory(_paths.LaunchersDir);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        UpdateClaudeExePointer();
        var portableCli = _store.Config.Cli.ConfigDirMode == CliConfigDirMode.Portable;
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("setlocal EnableExtensions");
        sb.AppendLine($"rem Claude Code - {title} ({(mode == BatMode.Gateway ? "ModelHop gateway" : "direct")})");
        sb.AppendLine($"rem Generated by ModelHop: {DateTime.Now:yyyy-MM-dd HH:mm}");
        if (mode == BatMode.Direct)
            sb.AppendLine("rem WARNING: this file contains the API key in plain text. Do not share it.");
        var inLaunchers = string.Equals(Path.GetFullPath(Path.GetDirectoryName(Path.GetFullPath(path))!).TrimEnd('\\'),
            _paths.LaunchersDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        sb.AppendLine(inLaunchers
            ? "for %%I in (\"%~dp0..\") do set \"ROOT=%%~fI\""
            : $"set \"ROOT={EscapeBat(_paths.Root)}\"");
        sb.AppendLine("for /f \"delims==\" %%V in ('set ^| findstr /b /i \"CLAUDE ANTHROPIC\"') do set \"%%V=\"");

        if (mode == BatMode.Gateway)
        {
            sb.AppendLine("if not exist \"%ROOT%\\ModelHop.exe\" (echo ModelHop.exe not found: %ROOT% & exit /b 1)");
            sb.AppendLine("start \"\" /wait \"%ROOT%\\ModelHop.exe\" --ensure-running");
            sb.AppendLine("if errorlevel 1 (echo ModelHop gateway is not running or its key vault could not be opened. & exit /b 1)");
            sb.AppendLine("set /p ANTHROPIC_AUTH_TOKEN=<\"%ROOT%\\data\\modelhop\\local-token.txt\"");
        }

        foreach (var (k, v) in env)
            sb.AppendLine($"set \"{k}={EscapeBat(v)}\"");

        if (activeEnv)
        {
            WriteActiveEnv();
            sb.AppendLine("if exist \"%ROOT%\\data\\modelhop\\active-env.cmd\" call \"%ROOT%\\data\\modelhop\\active-env.cmd\"");
        }

        sb.AppendLine(portableCli
            ? "set \"CLAUDE_CONFIG_DIR=%ROOT%\\data\\cli\""
            : "set \"CLAUDE_CONFIG_DIR=\"");

        var settingsFile = WriteSettingsFile(pinned, _store.Config.Cli.ShowStatusLine && mode == BatMode.Gateway, hops: mode == BatMode.Gateway);
        var settingsArg = settingsFile is null ? "" : "--settings \"%ROOT%\\" + Path.GetRelativePath(_paths.Root, settingsFile) + "\" ";

        sb.AppendLine("set \"CLAUDE_EXE=\"");
        sb.AppendLine("if exist \"%ROOT%\\data\\modelhop\\claude-exe.txt\" set /p CLAUDE_EXE=<\"%ROOT%\\data\\modelhop\\claude-exe.txt\"");
        sb.AppendLine("if defined CLAUDE_EXE if not \"%CLAUDE_EXE:~1,1%\"==\":\" set \"CLAUDE_EXE=%ROOT%\\%CLAUDE_EXE%\"");
        sb.AppendLine("if not defined CLAUDE_EXE for /f \"delims=\" %%E in ('where claude 2^>nul') do if not defined CLAUDE_EXE set \"CLAUDE_EXE=%%E\"");
        sb.AppendLine("if not defined CLAUDE_EXE (echo claude.exe not found. Pick a path on the Claude Code tab in ModelHop. & exit /b 1)");
        sb.AppendLine("\"%CLAUDE_EXE%\" " + settingsArg + "%*");
        sb.AppendLine("exit /b %errorlevel%");

        File.WriteAllText(path, sb.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
        return path;
    }

    public List<string> GenerateAllBats(BatMode mode)
    {
        var list = _store.Config.Providers.Select(p => GenerateBat(p, mode)).ToList();
        list.Add(GenerateActiveBat());
        return list;
    }

    // ---------- system-wide "claude" command ----------

    public string ShimPath => Path.Combine(_paths.LaunchersDir, "claude.cmd");

    /// <summary>
    /// Applies the chosen behaviour of the plain "claude" command. Normal removes the shim; otherwise this writes
    /// launchers\claude.cmd and puts the launchers folder first on the user PATH. Claude Desktop is not affected:
    /// it starts its own engine by full path.
    /// </summary>
    public string ApplyClaudeCommand()
    {
        var cli = _store.Config.Cli;
        if (!cli.CommandOn)
        {
            if (File.Exists(ShimPath)) File.Delete(ShimPath);
            return "Off: 'claude' runs plain Claude Code with your own Anthropic login.";
        }

        var real = FindClaudeExe() ?? throw new InvalidOperationException("claude.exe not found. Install Claude Code or pick its path first.");
        GenerateAllBats(BatMode.Gateway);
        File.WriteAllText(ShimPath, BuildShim(real).Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
        SetLaunchersOnUserPath(add: true, front: true);
        return $"'claude' opens with {OpensWithName()}.";
    }

    private string OpensWithName() => _store.Config.FindProvider(_store.Config.Cli.OpensWith)?.Name ?? "the tray's provider";

    public const string SkipPermissionsFlag = "--dangerously-skip-permissions";

    public string BuildShim(string realClaudeExe)
    {
        var cfg = _store.Config;
        var cli = cfg.Cli;
        var real = _paths.MakeRelative(realClaudeExe);
        var realRef = Path.IsPathRooted(real) ? real : "%~dp0..\\" + real;
        var extra = (string.IsNullOrWhiteSpace(cli.CommandModel) ? "" : $"--model {cli.CommandModel.Trim()} ") + cli.CommandArgs.Trim();
        // The switch and the same flag typed into the arguments give one flag, not two.
        if (cli.CommandSkipPermissions && !extra.Contains(SkipPermissionsFlag, StringComparison.OrdinalIgnoreCase))
            extra = (extra.TrimEnd() + " " + SkipPermissionsFlag).Trim();

        var start = cfg.FindProvider(cli.OpensWith); // null for the tray's provider, also when the chosen one was deleted
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("setlocal EnableExtensions");
        sb.AppendLine($"rem ModelHop: system-wide \"claude\" command, opens with {start?.Id ?? "the tray's provider"}. Generated {DateTime.Now:yyyy-MM-dd HH:mm}.");
        sb.AppendLine("rem Turn it off in ModelHop > Claude Code > The claude command.");
        sb.AppendLine($"set \"SW_EXTRA={EscapeBat(extra)}\"");
        // A program that already points Claude Code somewhere gets Claude Code as it is: one with its own gateway
        // address (another router, a script, teamclaude run --no-mitm), teamclaude run in its proxy mode, which sets
        // no address and is known by its certificate file, and anything started with MODELHOP_SKIP set.
        var own = $"http://127.0.0.1:{cfg.Gateway.Port}";
        sb.AppendLine("if defined MODELHOP_SKIP goto :real");
        // cmd reads a whole line before it runs any of it, and %NAME:~0,5% of a variable that does not exist breaks the
        // line. So each comparison sits on a line that is reached only when its variable exists.
        sb.AppendLine("if not defined ANTHROPIC_BASE_URL goto :sw_ca");
        sb.AppendLine($"if /i not \"%ANTHROPIC_BASE_URL:~0,{own.Length}%\"==\"{own}\" goto :real");
        sb.AppendLine(":sw_ca");
        sb.AppendLine("if not defined NODE_EXTRA_CA_CERTS goto :sw_go");
        sb.AppendLine("if /i not \"%NODE_EXTRA_CA_CERTS:teamclaude-ca.pem=%\"==\"%NODE_EXTRA_CA_CERTS%\" goto :real");
        sb.AppendLine(":sw_go");

        // Script-style calls, and commands that open no session, run Claude Code as it is.
        sb.AppendLine("for %%A in (-p --print -v --version -h --help agents attach auth auto-mode config daemon doctor gateway import install logs mcp " +
                      "migrate-installer plugin plugins purge remote-control respawn rm setup-token stop ultrareview update upgrade) do if /i \"%~1\"==\"%%A\" goto :real");
        sb.AppendLine($"call \"%~dp0{(start is null ? "claude-active" : "claude-" + start.Id)}.bat\" %SW_EXTRA% %*");
        sb.AppendLine("exit /b %errorlevel%");
        sb.AppendLine(":real");
        sb.AppendLine($"\"{realRef}\" %*");
        sb.AppendLine("exit /b %errorlevel%");
        return sb.ToString();
    }

    /// <summary>The file a new terminal runs for "claude" (first match on machine PATH + user PATH with PATHEXT).</summary>
    public string? ResolveClaudeCommand()
    {
        static string Read(RegistryKey root, string sub)
        {
            using var k = root.OpenSubKey(sub);
            return Environment.ExpandEnvironmentVariables(k?.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "");
        }
        var path = Read(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment") + ";" +
                   Read(Registry.CurrentUser, "Environment");
        var exts = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in path.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), "claude" + ext.ToLowerInvariant());
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { /* odd PATH entry */ }
            }
        }
        return null;
    }

    // ---------- launchers folder on the user PATH ----------

    /// <param name="dir">Another launchers folder to look for (a folder this setup was moved from); this root's by default.</param>
    public bool LaunchersOnUserPath(string? dir = null)
    {
        var target = (dir ?? _paths.LaunchersDir).TrimEnd('\\');
        using var key = Registry.CurrentUser.OpenSubKey("Environment");
        var path = key?.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        return path.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Any(p => string.Equals(p.Trim().TrimEnd('\\'), target, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Adds or removes root\launchers on the user PATH so claude-&lt;provider&gt; works in any new terminal.</summary>
    /// <param name="dir">Another launchers folder to add or remove; this root's by default.</param>
    public void SetLaunchersOnUserPath(bool add, bool front = false, string? dir = null)
    {
        var target = dir ?? _paths.LaunchersDir;
        using var key = Registry.CurrentUser.OpenSubKey("Environment", writable: true) ?? Registry.CurrentUser.CreateSubKey("Environment");
        var raw = key.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        var kind = key.GetValueNames().Contains("Path", StringComparer.OrdinalIgnoreCase) ? key.GetValueKind("Path") : RegistryValueKind.ExpandString;
        var parts = raw.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !string.Equals(p.Trim().TrimEnd('\\'), target.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (add && front) parts.Insert(0, target);
        else if (add) parts.Add(target);
        key.SetValue("Path", string.Join(';', parts), kind == RegistryValueKind.String ? RegistryValueKind.String : RegistryValueKind.ExpandString);
        BroadcastEnvironmentChange();
    }

    private static string EscapeBat(string value)
    {
        if (value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            throw new InvalidOperationException("This value cannot go into a .bat file (it contains a quote or a line break).");
        return value.Replace("%", "%%");
    }

    // ---------- permanent user environment ----------

    public IReadOnlyList<string> WriteUserEnvironment(ProviderConfig p, BatMode mode)
    {
        var env = BuildEnv(p, mode);
        ClearUserEnvironment(broadcast: false);
        using (var key = Registry.CurrentUser.OpenSubKey("Environment", writable: true)
                         ?? Registry.CurrentUser.CreateSubKey("Environment"))
        {
            foreach (var (k, v) in env) key.SetValue(k, v, RegistryValueKind.String);
        }
        var names = env.Keys.ToList();
        _store.Update(c => c.Cli.WrittenUserEnvVars = names);
        BroadcastEnvironmentChange();
        return names;
    }

    public IReadOnlyList<string> ClearUserEnvironment(bool broadcast = true)
    {
        var names = _store.Config.Cli.WrittenUserEnvVars.ToList();
        using (var key = Registry.CurrentUser.OpenSubKey("Environment", writable: true))
        {
            if (key is not null)
                foreach (var n in names) key.DeleteValue(n, throwOnMissingValue: false);
        }
        _store.Update(c => c.Cli.WrittenUserEnvVars = new List<string>());
        if (broadcast) BroadcastEnvironmentChange();
        return names;
    }

    /// <summary>Provider variables currently present in the user's permanent environment.</summary>
    public Dictionary<string, string> ReadUserEnvironment()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var key = Registry.CurrentUser.OpenSubKey("Environment");
        if (key is null) return d;
        foreach (var n in ProviderVarNames.Concat(ChildEnvironment.PrivacyVarNames))
            if (key.GetValue(n, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string v) d[n] = v;
        return d;
    }

    // ---------- settings.json env block ----------

    public void WriteSettingsEnv(ProviderConfig p, BatMode mode, string settingsPath)
    {
        var env = BuildEnv(p, mode);
        ClaudeSettingsFile.MergeEnv(settingsPath, env, ProviderVarNames.Concat(ChildEnvironment.PrivacyVarNames), _paths.BackupsDir);
    }

    public void ClearSettingsEnv(string settingsPath) =>
        ClaudeSettingsFile.MergeEnv(settingsPath, new Dictionary<string, string>(),
            ProviderVarNames.Concat(ChildEnvironment.PrivacyVarNames), _paths.BackupsDir);

    // ---------- terminals ----------

    /// <summary>Opens a console window with the provider's environment; optionally starts Claude Code in it.</summary>
    public Process OpenTerminal(ProviderConfig p, bool runClaude, string? workingDir = null)
    {
        var mode = _store.Config.Cli.BatMode;
        if (mode == BatMode.Gateway && !_gateway.IsRunning)
            throw new InvalidOperationException("The gateway is not running.");
        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            WorkingDirectory = workingDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        ChildEnvironment.Clean(psi.Environment);
        foreach (var (k, v) in BuildEnv(p, mode)) psi.Environment[k] = v;
        psi.Environment["CLAUDE_CONFIG_DIR"] = CliConfigDir;

        var exe = UpdateClaudeExePointer();
        if (exe is not null)
            psi.Environment["PATH"] = Path.GetDirectoryName(exe) + ";" + (psi.Environment.TryGetValue("PATH", out var path) ? path : "");

        var title = new string($"Claude Code - {p.Name}".Where(ch => !"&|<>^\"%".Contains(ch)).ToArray());
        var settingsFile = WriteSettingsFile(p, _store.Config.Cli.ShowStatusLine && mode == BatMode.Gateway, hops: mode == BatMode.Gateway);
        var settings = settingsFile is null ? "" : $" --settings \"{settingsFile}\"";
        psi.Arguments = runClaude && exe is not null
            ? $"/k \"title {title} & \"{exe}\"{settings}\""
            : $"/k title {title}";
        return Process.Start(psi) ?? throw new InvalidOperationException("Could not open a terminal.");
    }

    // ---------- native ----------

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam,
        uint flags, uint timeout, out UIntPtr result);

    private static void BroadcastEnvironmentChange()
    {
        const uint wmSettingChange = 0x001A, smtoAbortIfHung = 0x0002;
        SendMessageTimeout(new IntPtr(0xFFFF), wmSettingChange, UIntPtr.Zero, "Environment", smtoAbortIfHung, 3000, out _);
    }
}
