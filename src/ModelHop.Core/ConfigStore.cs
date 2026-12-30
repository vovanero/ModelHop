using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ModelHop.Core;

/// <summary>Loads and saves data\modelhop\config.json. All writes go through <see cref="Update"/>.</summary>
public sealed class ConfigStore
{
    private readonly PortablePaths _paths;
    private readonly object _gate = new();
    private AppConfig _config = new();
    private string? _localToken;

    public ConfigStore(PortablePaths paths) => _paths = paths;

    public event EventHandler? Changed;

    /// <summary>Current config. Read freely on the UI thread; change it only inside <see cref="Update"/>.</summary>
    public AppConfig Config { get { lock (_gate) return _config; } }

    public void Load()
    {
        _paths.EnsureBaseFolders();
        AppConfig? loaded = null;
        try { loaded = JsonUtil.ReadFile<AppConfig>(_paths.ConfigFile); }
        catch (Exception)
        {
            JsonUtil.Backup(_paths.ConfigFile, _paths.BackupsDir);
        }

        var cfg = loaded ?? CreateDefaults();
        Normalize(cfg);
        lock (_gate) _config = cfg;
        if (loaded is null) Save();
    }

    public void Save()
    {
        lock (_gate) JsonUtil.WriteFile(_paths.ConfigFile, _config);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Update(Action<AppConfig> change)
    {
        lock (_gate)
        {
            change(_config);
            Normalize(_config);
            JsonUtil.WriteFile(_paths.ConfigFile, _config);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A private copy of a provider, safe to use from the gateway threads.</summary>
    public ProviderConfig? SnapshotProvider(string? id)
    {
        lock (_gate) return _config.FindProvider(id)?.Clone();
    }

    public ProviderConfig? SnapshotActiveProvider()
    {
        lock (_gate) return _config.FindProvider(_config.ActiveProviderId)?.Clone();
    }

    public List<ProviderConfig> SnapshotProviders()
    {
        lock (_gate) return _config.Providers.Select(p => p.Clone()).ToList();
    }

    /// <summary>Token that local clients (Desktop 3P, Claude Code launchers) use to call the gateway.</summary>
    public string LocalToken
    {
        get
        {
            lock (_gate)
            {
                if (_localToken is not null) return _localToken;
                if (File.Exists(_paths.LocalTokenFile))
                {
                    var t = File.ReadAllText(_paths.LocalTokenFile).Trim();
                    if (t.Length >= 32) return _localToken = t;
                }
                return _localToken = WriteNewToken();
            }
        }
    }

    public string RegenerateLocalToken()
    {
        lock (_gate) _localToken = WriteNewToken();
        Changed?.Invoke(this, EventArgs.Empty);
        return _localToken;
    }

    private string WriteNewToken()
    {
        var token = "mhp-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        JsonUtil.WriteTextAtomic(_paths.LocalTokenFile, token);
        return token;
    }

    public string NewProviderId(string baseName) => UniqueId(baseName, id => Config.FindProvider(id) is not null);
    public string NewProfileId(string baseName) => UniqueId(baseName, id => Config.FindProfile(id) is not null);

    public static string Slug(string s)
    {
        // Letters with a mark count as the plain letter: "Café" gives "cafe".
        var plain = string.Concat(s.ToLowerInvariant().Normalize(NormalizationForm.FormD)
            .Where(ch => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark));
        var slug = Regex.Replace(plain, "[^a-z0-9]+", "-").Trim('-');
        return slug.Length == 0 ? "item" : (slug.Length > 32 ? slug[..32].Trim('-') : slug);
    }

    private static string UniqueId(string baseName, Func<string, bool> exists)
    {
        var slug = Slug(baseName);
        var id = slug;
        for (var i = 2; exists(id); i++) id = $"{slug}-{i}";
        return id;
    }

    private AppConfig CreateDefaults()
    {
        var cfg = new AppConfig();
        cfg.Profiles.Add(new DesktopProfile
        {
            Id = "official",
            Name = "Official (claude.ai account)",
            Mode = DesktopMode.Official,
            DesktopDir = Path.Combine("data", "desktop"),
            ClaudeConfigDir = Path.Combine("data", "claude"),
        });
        cfg.Profiles.Add(new DesktopProfile
        {
            Id = "3p",
            Name = "Providers (3P, follows the active provider)",
            Mode = DesktopMode.ThirdParty,
            DesktopDir = Path.Combine("data", "profiles", "3p", "desktop"),
            ClaudeConfigDir = Path.Combine("data", "profiles", "3p", "claude"),
        });
        return cfg;
    }

    /// <returns>True when an old config was migrated and should be saved.</returns>
    private static void Normalize(AppConfig cfg)
    {
        foreach (var p in cfg.Providers)
        {
            p.Models ??= new ModelMap();
            p.Models.Overrides = new Dictionary<string, string>(p.Models.Overrides ?? new(), StringComparer.OrdinalIgnoreCase);
            p.ExtraHeaders = new Dictionary<string, string>(p.ExtraHeaders ?? new(), StringComparer.OrdinalIgnoreCase);
            p.Sanitize ??= new SanitizeOptions();
            p.DisabledPlugins ??= new();
            p.BaseUrl = (p.BaseUrl ?? "").Trim().TrimEnd('/');
            if (p.BaseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) p.BaseUrl = p.BaseUrl[..^3];
            if (p.TimeoutSeconds <= 0) p.TimeoutSeconds = 900;
        }
        if (cfg.ActiveProviderId is not null && cfg.FindProvider(cfg.ActiveProviderId) is null)
            cfg.ActiveProviderId = cfg.Providers.FirstOrDefault()?.Id;
        if (cfg.ActiveProviderId is null && cfg.Providers.Count > 0)
            cfg.ActiveProviderId = cfg.Providers[0].Id;
        if (cfg.Gateway.Port is < 1024 or > 65535) cfg.Gateway.Port = 47921;
        cfg.Cli.WrittenUserEnvVars ??= new List<string>();
    }
}
