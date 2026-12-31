namespace ModelHop.Core;

/// <summary>How the gateway authenticates to an upstream provider.</summary>
public enum AuthScheme { Bearer, XApiKey, Both }

/// <summary>What to do with extended-thinking fields for a provider.</summary>
public enum ThinkingMode { Keep, Strip }

/// <summary>Official claude.ai sign-in, or third-party inference through the local gateway.</summary>
public enum DesktopMode { Official, ThirdParty }

/// <summary>Claude Code .bat launchers either go through the gateway (key stays encrypted) or embed the key.</summary>
public enum BatMode { Gateway, Direct }

/// <summary>Where Claude Code CLI keeps its config when started from our launchers.</summary>
public enum CliConfigDirMode { Portable, UserProfile }

/// <summary>Maps Claude tier names (what Desktop / Claude Code send) to the provider's own model ids.</summary>
public sealed class ModelMap
{
    public string Opus { get; set; } = "";
    public string Sonnet { get; set; } = "";
    public string Haiku { get; set; } = "";
    /// <summary>Used for claude-* names whose tier is unknown. Empty = pass the name through.</summary>
    public string Default { get; set; } = "";
    /// <summary>Exact incoming model id -> provider model id. Checked first.</summary>
    public Dictionary<string, string> Overrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsPassthrough =>
        string.IsNullOrWhiteSpace(Opus) && string.IsNullOrWhiteSpace(Sonnet) &&
        string.IsNullOrWhiteSpace(Haiku) && string.IsNullOrWhiteSpace(Default) && Overrides.Count == 0;

    public ModelMap Clone() => new()
    {
        Opus = Opus, Sonnet = Sonnet, Haiku = Haiku, Default = Default,
        Overrides = new Dictionary<string, string>(Overrides, StringComparer.OrdinalIgnoreCase),
    };
}

/// <summary>Request clean-up applied before forwarding to a provider that is not Anthropic's own API.</summary>
public sealed class SanitizeOptions
{
    /// <summary>Drop the anthropic-beta header.</summary>
    public bool StripBetaHeaders { get; set; } = true;
    /// <summary>Keep only the standard Messages API top-level fields.</summary>
    public bool StripUnknownFields { get; set; } = true;
    /// <summary>Let output_config (the effort level) through even when other non-standard fields are removed.</summary>
    public bool KeepEffort { get; set; }
    /// <summary>Remove Anthropic server/built-in tools (web_search, code_execution, ...); keep custom tools.</summary>
    public bool StripServerTools { get; set; } = true;
    public ThinkingMode Thinking { get; set; } = ThinkingMode.Keep;
    public bool StripCacheControl { get; set; }
    /// <summary>Answer /v1/messages/count_tokens locally with an estimate instead of forwarding.</summary>
    public bool EmulateCountTokens { get; set; } = true;
    /// <summary>Clamp max_tokens (0 = no limit).</summary>
    public int MaxTokensCap { get; set; }
    /// <summary>Rewrite Claude Code's "You are powered by the model named ..." line to the real model and provider.</summary>
    public bool FixIdentity { get; set; } = true;

    public static SanitizeOptions None() => new()
    {
        StripBetaHeaders = false, StripUnknownFields = false, StripServerTools = false,
        Thinking = ThinkingMode.Keep, StripCacheControl = false, EmulateCountTokens = false, MaxTokensCap = 0,
        FixIdentity = false,
    };

    public SanitizeOptions Clone() => (SanitizeOptions)MemberwiseClone();
}

public sealed class ProviderConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string PresetId { get; set; } = "custom";
    /// <summary>Anthropic-compatible base URL, without /v1 (the client path is appended).</summary>
    public string BaseUrl { get; set; } = "";
    public AuthScheme Auth { get; set; } = AuthScheme.Bearer;
    public ModelMap Models { get; set; } = new();
    public SanitizeOptions Sanitize { get; set; } = new();
    public Dictionary<string, string> ExtraHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int TimeoutSeconds { get; set; } = 900;
    public string Notes { get; set; } = "";
    /// <summary>Context window of the main model in tokens (0 = Claude Code decides). Sets CLAUDE_CODE_MAX_CONTEXT_TOKENS.</summary>
    public int ContextWindow { get; set; }
    /// <summary>Max output tokens per request (0 = Claude Code default). Sets CLAUDE_CODE_MAX_OUTPUT_TOKENS.</summary>
    public int MaxOutputTokens { get; set; }
    /// <summary>How full the context may get before Claude Code compacts, in tokens (0 = a little below the context window).</summary>
    public int AutoCompactWindow { get; set; }
    /// <summary>Model ids from the provider's last model list (for search boxes and checks).</summary>
    public List<string> KnownModels { get; set; } = new();
    /// <summary>Plugins Claude Code starts without for this provider, as "name@marketplace".</summary>
    public List<string> DisabledPlugins { get; set; } = new();
    /// <summary>
    /// Start Claude Code without its domain check before WebFetch (a host name lookup at api.anthropic.com against
    /// Anthropic's block list). Only used for a provider with its own models.
    /// </summary>
    public bool SkipWebFetchPreflight { get; set; }

    public ProviderConfig Clone() => new()
    {
        Id = Id, Name = Name, PresetId = PresetId, BaseUrl = BaseUrl, Auth = Auth,
        Models = Models.Clone(), Sanitize = Sanitize.Clone(),
        ExtraHeaders = new Dictionary<string, string>(ExtraHeaders, StringComparer.OrdinalIgnoreCase),
        TimeoutSeconds = TimeoutSeconds, Notes = Notes,
        ContextWindow = ContextWindow, MaxOutputTokens = MaxOutputTokens, AutoCompactWindow = AutoCompactWindow,
        KnownModels = KnownModels.ToList(),
        DisabledPlugins = DisabledPlugins.ToList(),
        SkipWebFetchPreflight = SkipWebFetchPreflight,
    };

    public override string ToString() => Name;
}

public sealed class DesktopProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DesktopMode Mode { get; set; } = DesktopMode.Official;
    /// <summary>For ThirdParty: provider to pin this profile to. Null = follow the active provider.</summary>
    public string? RouteProviderId { get; set; }
    /// <summary>Electron --user-data-dir, relative to the portable root.</summary>
    public string DesktopDir { get; set; } = "";
    /// <summary>CLAUDE_CONFIG_DIR for the Code tab engine, relative to the portable root.</summary>
    public string ClaudeConfigDir { get; set; } = "";
    /// <summary>Id of the entry we own in the 3P configLibrary.</summary>
    public string? ThirdPartyConfigId { get; set; }

    public override string ToString() => Name;
}

public sealed class GatewaySettings
{
    public int Port { get; set; } = 47921;
    public bool AutoStart { get; set; } = true;
    /// <summary>Write request/response bodies to the log folder (debugging only; contains prompts and code).</summary>
    public bool LogBodies { get; set; }
}

public sealed class PrivacySettings
{
    public bool DisableTelemetry { get; set; } = true;
    public bool DisableErrorReporting { get; set; } = true;
    public bool DisableFeedbackSurvey { get; set; } = true;
    /// <summary>CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC: also turns off Remote Control and release notes.</summary>
    public bool DisableNonessentialTraffic { get; set; }
    /// <summary>Experimental: null-route Desktop's crash/analytics hosts with a Chromium switch.</summary>
    public bool BlockDesktopTelemetryHosts { get; set; }
    /// <summary>3P profiles: disableEssentialTelemetry / disableNonessentialTelemetry in the config library.</summary>
    public bool ThirdPartyDesktopTelemetryOff { get; set; } = true;
}

public sealed class CliSettings
{
    public BatMode BatMode { get; set; } = BatMode.Gateway;
    public CliConfigDirMode ConfigDirMode { get; set; } = CliConfigDirMode.Portable;
    /// <summary>Absolute path to a claude.exe to use instead of auto-detection.</summary>
    public string ClaudeExeOverride { get; set; } = "";
    /// <summary>User environment variables we wrote, so "clean" removes exactly those.</summary>
    public List<string> WrittenUserEnvVars { get; set; } = new();

    // ---- system-wide "claude" command ----
    /// <summary>"claude" in a terminal opens through the app (via launchers\claude.cmd placed first on the user PATH).</summary>
    public bool CommandOn { get; set; }
    /// <summary>The provider it opens with; empty = whichever is active in the tray.</summary>
    public string OpensWith { get; set; } = "";
    /// <summary>"" = provider default, or opus / sonnet / haiku / any model id. Passed as --model.</summary>
    public string CommandModel { get; set; } = "";
    /// <summary>Extra arguments for provider sessions, e.g. "--permission-mode acceptEdits".</summary>
    public string CommandArgs { get; set; } = "";
    /// <summary>
    /// Start provider sessions with --dangerously-skip-permissions: Claude Code then runs commands and changes files
    /// without asking. Off unless the user switches it on.
    /// </summary>
    public bool CommandSkipPermissions { get; set; }
    /// <summary>Show "provider · real model" in Claude Code's status line for sessions started by ModelHop.</summary>
    public bool ShowStatusLine { get; set; } = true;
    /// <summary>Ctrl+Alt+C opens Claude Code in the folder of the active Explorer window.</summary>
    public bool OpenHereHotkey { get; set; } = true;
}

public enum ThemePreference { System, Light, Dark }

public sealed class UiSettings
{
    /// <summary>Light by default; System follows the Windows app theme.</summary>
    public ThemePreference Theme { get; set; } = ThemePreference.Light;
    public bool ShowNotifications { get; set; } = true;
    public bool OpenWindowOnStart { get; set; } = true;
    /// <summary>Keep the log files until they are cleared by hand. Off: they are deleted after a day.</summary>
    public bool KeepLogs { get; set; }
}

/// <summary>Standing instructions for Claude Code, kept in CLAUDE.md of every config folder ModelHop manages.</summary>
public sealed class RulesSettings
{
    /// <summary>Markdown text; empty = no rules (ModelHop's block is removed from the files).</summary>
    public string Text { get; set; } = "";
    /// <summary>Also the Code tab of every Desktop profile (each profile has its own config folder).</summary>
    public bool DesktopProfiles { get; set; } = true;
    /// <summary>Also the user's own folder (%USERPROFILE%\.claude): plain claude and the installed Claude app. Off by default
    /// because it is outside the portable folder.</summary>
    public bool UserFolder { get; set; }
    /// <summary>Also Claude Desktop chats in 3P profiles (organizationInstructions, first 3,000 characters).</summary>
    public bool DesktopChats { get; set; } = true;
}

/// <summary>Claude Code plugins: managed config folders can load the plugins of the user's own Claude Code.</summary>
public sealed class PluginSettings
{
    /// <summary>Every config folder ModelHop manages loads the plugins installed in %USERPROFILE%\.claude, so one
    /// install serves all profiles. Off by default because that folder is outside the portable folder.</summary>
    public bool ShareUserPlugins { get; set; }
    /// <summary>enabledPlugins keys ModelHop copied, so a plugin removed in the user's folder is removed elsewhere too.</summary>
    public List<string> Synced { get; set; } = new();
}

public sealed class AppConfig
{
    public int Version { get; set; } = 1;
    /// <summary>The folder this setup last ran from. When it differs, the folder was moved and PATH and Explorer entries are repaired.</summary>
    public string? LastRoot { get; set; }
    public string? ActiveProviderId { get; set; }
    public GatewaySettings Gateway { get; set; } = new();
    public List<ProviderConfig> Providers { get; set; } = new();
    public List<DesktopProfile> Profiles { get; set; } = new();
    public PrivacySettings Privacy { get; set; } = new();
    public CliSettings Cli { get; set; } = new();
    public UiSettings Ui { get; set; } = new();
    public RulesSettings Rules { get; set; } = new();
    public PluginSettings Plugins { get; set; } = new();

    public ProviderConfig? FindProvider(string? id) =>
        id is null ? null : Providers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public DesktopProfile? FindProfile(string? id) =>
        id is null ? null : Profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
}
