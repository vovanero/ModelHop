using System.Diagnostics;
using System.Text.Json.Nodes;
using ModelHop.Core.Gateway;
using Microsoft.Win32;

namespace ModelHop.Core;

/// <summary>Everything the tray app needs, wired together for one portable root.</summary>
public sealed class AppCore : IAsyncDisposable
{
    public AppCore(PortablePaths paths)
    {
        Paths = paths;
        Store = new ConfigStore(paths);
        Vault = new Vault(paths);
        Traffic = new TrafficLog(paths);
        Usage = new UsageTracker(paths);
        Gateway = new GatewayServer(Store, Vault, Traffic, Usage, paths);
        Desktop = new DesktopLauncher(paths, Store, Gateway);
        Cli = new CliIntegration(paths, Store, Vault, Gateway);
        Log = new AppLog(paths);
        Traffic.EntryAdded += OnTraffic;
        Gateway.Refused += (status, message) => Log.Warn("gateway", $"HTTP {status}: {message}");
        Gateway.StateChanged += (_, _) =>
        {
            if (Gateway.IsRunning) Log.Info("gateway", $"Started on {Gateway.BaseUrl}.");
            else if (Gateway.LastError is { Length: > 0 } error) Log.Error("gateway", "Could not start: " + error);
            else Log.Info("gateway", "Stopped.");
        };
        Vault.StateChanged += (_, _) => { if (Vault.IsOpen) _ = RefreshBalancesAsync(); };
        _healthTimer = new Timer(_ => { PruneLogs(); _ = RefreshBalancesAsync(); }, null, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30));
    }

    /// <summary>Logs are deleted after a day, unless the user keeps them.</summary>
    private void PruneLogs()
    {
        if (!Store.Config.Ui.KeepLogs) Log.Prune();
    }

    // ----- account health (key / credit status per provider) -----

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, AccountStatus> _health = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _healthTimer;

    public event EventHandler? HealthChanged;

    public AccountStatus? Health(string providerId) => _health.TryGetValue(providerId, out var s) ? s : null;

    /// <param name="testRequest">Also send a tiny test request (a few tokens). Without it only the balance is read.</param>
    public async Task<AccountStatus> CheckAccountAsync(string providerId, bool testRequest)
    {
        var p = Store.SnapshotProvider(providerId) ?? throw new InvalidOperationException("Unknown provider.");
        var key = GetApiKey(providerId) ?? throw new InvalidOperationException("No API key stored.");
        var status = await AccountChecker.CheckAsync(p, key, testRequest);
        var previous = Health(providerId);
        if (status.State == AccountState.Unknown && previous is not null)
            status = previous with { Balance = status.Balance ?? previous.Balance, CheckedAt = status.CheckedAt };
        if (status.IsProblem && status.State != previous?.State) Log.Warn("account", $"{p.Name}: {status.Summary}");
        _health[providerId] = status;
        HealthChanged?.Invoke(this, EventArgs.Empty);
        return status;
    }

    /// <summary>Free balance lookups for providers that have a balance API (no test request).</summary>
    public async Task RefreshBalancesAsync()
    {
        if (!Vault.IsOpen) return;
        foreach (var p in Store.SnapshotProviders().Where(AccountChecker.HasBalanceApi))
        {
            if (!HasApiKey(p.Id)) continue;
            try { await CheckAccountAsync(p.Id, testRequest: false); } catch { /* shown on next manual check */ }
        }
    }

    /// <summary>Passive check: every real gateway request updates the provider's status for free.</summary>
    private void OnTraffic(RequestLogEntry e)
    {
        if (e.Status == 499) return; // the client gave up; nothing is wrong with the provider
        if (e.Failed)
        {
            var line = $"{e.ProviderName}: HTTP {e.Status} on {e.Method} {e.Path}" +
                       (e.ModelOut.Length > 0 ? $" (model {e.ModelOut})" : "") + $" after {e.DurationMs} ms: {e.Error ?? "no details"}";
            if (e.Status >= 500 || e.Status is 401 or 402 or 403 || e.Status < 400) Log.Error("gateway", line);
            else Log.Warn("gateway", line);
        }
        if (!e.Path.Contains("/messages", StringComparison.OrdinalIgnoreCase) ||
            e.Path.Contains("count_tokens", StringComparison.OrdinalIgnoreCase)) return;
        var state = AccountChecker.Classify(e.Status, e.Error);
        var previous = Health(e.ProviderId);
        if (state == AccountState.Ok && previous is { State: AccountState.Ok }) return;
        var reason = e.Error is { Length: > 240 } longText ? longText[..240] + "…" : e.Error; // shown in tooltips and menus
        var summary = state == AccountState.Ok
            ? "Last request through the gateway succeeded"
            : $"{AccountChecker.Describe(state)}: {reason}";
        _health[e.ProviderId] = new AccountStatus(state, summary, previous?.Balance, e.Time, "traffic");
        HealthChanged?.Invoke(this, EventArgs.Empty);
    }

    public PortablePaths Paths { get; }
    public ConfigStore Store { get; }
    public Vault Vault { get; }
    public TrafficLog Traffic { get; }
    public UsageTracker Usage { get; }
    public GatewayServer Gateway { get; }
    public DesktopLauncher Desktop { get; }
    public CliIntegration Cli { get; }
    public AppLog Log { get; }

    /// <summary>The kept copy of a key vault that could not be opened at start and was replaced by an empty one.</summary>
    public string? ReplacedVault { get; private set; }

    /// <summary>Why the key vault could not be opened or created at start.</summary>
    public string? VaultError { get; private set; }

    public event EventHandler? ActiveProviderChanged;

    public ProviderConfig? ActiveProvider => Store.Config.FindProvider(Store.Config.ActiveProviderId);

    public async Task InitializeAsync()
    {
        Store.Load();
        _ = Store.LocalToken;
        PruneLogs();
        Log.Info("app", $"ModelHop {typeof(AppCore).Assembly.GetName().Version?.ToString(3)} started.");
        try { ReplacedVault = Vault.Open(); }
        catch (Exception ex) { VaultError = ex.Message; }
        if (VaultError is not null) Log.Error("vault", "The key vault could not be opened: " + VaultError);
        else if (ReplacedVault is not null)
            Log.Warn("vault", $"The saved keys could not be opened, so the vault starts empty. The old one was kept as {Path.GetFileName(ReplacedVault)}.");
        if (Store.Config.Gateway.AutoStart) await Gateway.StartAsync(Store.Config.Gateway.Port);
        _ = RefreshBalancesAsync();
        try { RepairAfterMove(); } catch { /* tried again on the next start */ }
        try { Cli.RefreshGeneratedFiles(); } catch { /* shown when the user regenerates */ }
        try { Cli.UpdateClaudeExePointer(); } catch { /* optional */ }
        try { ApplyRules(); } catch { /* the Rules page shows the state of every file */ }
        try { ApplyPlugins(); } catch { /* synced again on the next launch or from the Rules page */ }
    }

    public void SetActiveProvider(string providerId)
    {
        if (Store.Config.FindProvider(providerId) is not { } provider) return;
        Store.Update(c => c.ActiveProviderId = providerId);
        Log.Info("app", $"Active provider: {provider.Name}.");
        try { Cli.WriteActiveEnv(); } catch { /* next launch rewrites it */ }
        ActiveProviderChanged?.Invoke(this, EventArgs.Empty);
    }

    public ProviderConfig AddProvider(ProviderPreset preset, string? name = null)
    {
        var display = string.IsNullOrWhiteSpace(name) ? preset.Name : name.Trim();
        var id = Store.NewProviderId(preset.Id == "custom" ? display : preset.Id);
        var provider = preset.CreateProvider(id);
        provider.Name = display;
        Store.Update(c =>
        {
            c.Providers.Add(provider);
            c.ActiveProviderId ??= provider.Id;
        });
        return provider;
    }

    /// <param name="newApiKey">null = keep the stored key, "" = remove it.</param>
    public void SaveProvider(ProviderConfig edited, string? newApiKey)
    {
        Store.Update(c =>
        {
            var i = c.Providers.FindIndex(p => string.Equals(p.Id, edited.Id, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) c.Providers[i] = edited.Clone();
            else c.Providers.Add(edited.Clone());
        });
        if (newApiKey is not null) Vault.Set(SecretNames.Provider(edited.Id), newApiKey.Trim());
        try { Cli.RefreshGeneratedFiles(); } catch { /* shown when the user regenerates */ }
        if (string.Equals(Store.Config.ActiveProviderId, edited.Id, StringComparison.OrdinalIgnoreCase))
            ActiveProviderChanged?.Invoke(this, EventArgs.Empty);
    }

    public void DeleteProvider(string providerId)
    {
        var wasActive = string.Equals(Store.Config.ActiveProviderId, providerId, StringComparison.OrdinalIgnoreCase);
        Store.Update(c =>
        {
            c.Providers.RemoveAll(p => string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase));
            foreach (var prof in c.Profiles.Where(p => string.Equals(p.RouteProviderId, providerId, StringComparison.OrdinalIgnoreCase)))
                prof.RouteProviderId = null;
            if (wasActive) c.ActiveProviderId = c.Providers.FirstOrDefault()?.Id;
        });
        if (Vault.IsOpen) Vault.Set(SecretNames.Provider(providerId), null);
        try { var bat = Path.Combine(Paths.LaunchersDir, $"claude-{providerId}.bat"); if (File.Exists(bat)) File.Delete(bat); } catch { }
        try { Cli.RefreshGeneratedFiles(); } catch { /* the claude menu drops the provider on the next start */ }
        if (wasActive) ActiveProviderChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Fetches the provider's live model list, remembers it, replaces slot models the provider does not offer
    /// (e.g. outdated template examples) with suggestions, and fills unknown context / output limits.
    /// </summary>
    /// <param name="keepModels">Leave the slot models alone (they were chosen on purpose, e.g. imported from a file).</param>
    public async Task<string> AutoConfigureModelsAsync(string providerId, bool keepModels = false)
    {
        var p = Store.SnapshotProvider(providerId) ?? throw new InvalidOperationException("Unknown provider.");
        var key = GetApiKey(providerId) ?? throw new InvalidOperationException("No API key stored.");
        var infos = await ProviderClient.FetchModelInfosAsync(p, key);
        var ids = infos.Select(i => i.Id).ToList();
        p.KnownModels = ids;
        var known = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        var changed = new List<string>();
        bool Missing(string m) => !string.IsNullOrWhiteSpace(m) && !known.Contains(m);
        if (!keepModels && !p.Models.IsPassthrough && (Missing(p.Models.Opus) || Missing(p.Models.Sonnet) || Missing(p.Models.Haiku) ||
                                        string.IsNullOrWhiteSpace(p.Models.Opus)))
        {
            var pick = ModelSuggester.Suggest(ids, p);
            if (pick is not null)
            {
                if (Missing(p.Models.Opus) || string.IsNullOrWhiteSpace(p.Models.Opus)) { p.Models.Opus = pick.Opus; changed.Add("opus → " + pick.Opus); }
                if (Missing(p.Models.Sonnet) || string.IsNullOrWhiteSpace(p.Models.Sonnet)) { p.Models.Sonnet = pick.Sonnet; changed.Add("sonnet → " + pick.Sonnet); }
                if (Missing(p.Models.Haiku) || string.IsNullOrWhiteSpace(p.Models.Haiku)) { p.Models.Haiku = pick.Haiku; changed.Add("haiku → " + pick.Haiku); }
                if (Missing(p.Models.Default)) { p.Models.Default = ""; changed.Add("default cleared"); }
            }
        }
        var main = string.IsNullOrWhiteSpace(p.Models.Default) ? p.Models.Opus : p.Models.Default;
        if (p.ContextWindow == 0 || p.MaxOutputTokens == 0)
        {
            ModelLimits? limits = null;
            try { limits = await ProviderClient.DetectLimitsAsync(p, main, key, infos); }
            catch (InvalidOperationException) { /* the public catalog is unreachable: the sizes stay as they are */ }
            if (limits?.ContextWindow is int ctx && p.ContextWindow == 0) { p.ContextWindow = ctx; changed.Add($"context {ctx:N0}"); }
            if (limits?.MaxOutput is int mo && p.MaxOutputTokens == 0) { p.MaxOutputTokens = mo; changed.Add($"max output {mo:N0}"); }
        }
        SaveProvider(p, newApiKey: null);
        return $"{ids.Count} models found" + (changed.Count == 0 ? "; slots already valid." : "; " + string.Join(", ", changed) + ".");
    }

    // ----- import from text (see ProviderImport) -----

    /// <summary>
    /// The provider an import updates instead of adding a new one: the same address with the same name, or the same
    /// address with the very key that is being imported (the same account under another name).
    /// </summary>
    public ProviderConfig? FindImportTarget(ImportedProvider item) => Store.Config.Providers.FirstOrDefault(p =>
        string.Equals(p.BaseUrl.TrimEnd('/'), item.BaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) &&
        (string.Equals(p.Name, item.Name, StringComparison.OrdinalIgnoreCase) ||
         (item.ApiKey is not null && GetApiKey(p.Id) == item.ApiKey)));

    /// <summary>Adds the imported provider or updates its match (<see cref="FindImportTarget"/>). Returns the provider's id.</summary>
    public string ImportProvider(ImportedProvider item)
    {
        var p = FindImportTarget(item)?.Clone();
        if (p is null)
        {
            p = AddProvider(Presets.Find(item.PresetId) ?? Presets.Find("custom")!, item.Name);
            p.BaseUrl = item.BaseUrl;
        }
        if (item.HasModels)
        {
            p.Models.Opus = item.Opus;
            p.Models.Sonnet = item.Sonnet;
            p.Models.Haiku = item.Haiku;
            p.Models.Default = item.Default;
        }
        if (item.ContextWindow > 0) p.ContextWindow = item.ContextWindow;
        if (item.MaxOutputTokens > 0) p.MaxOutputTokens = item.MaxOutputTokens;
        if (item.AutoCompactWindow > 0) p.AutoCompactWindow = item.AutoCompactWindow;
        SaveProvider(p, item.ApiKey);
        return p.Id;
    }

    public bool HasApiKey(string providerId) => !string.IsNullOrEmpty(Vault.Get(SecretNames.Provider(providerId)));
    public string? GetApiKey(string providerId) => Vault.Get(SecretNames.Provider(providerId));

    // ----- the portable Claude Desktop copy: it never updates itself, the installed app does -----

    /// <summary>The Claude Desktop installed on this PC when it is newer than the portable copy, or when there is no copy yet.</summary>
    public InstalledClaude? DesktopUpdate() =>
        ClaudeInstallation.FindInstalled() is { } installed &&
        ClaudeInstallation.IsNewer(installed.Version, ClaudeInstallation.PortableVersion(Paths)) ? installed : null;

    /// <summary>
    /// Copies the installed Claude Desktop into the portable folder; the copy it replaces stays in app.prev. With
    /// <paramref name="closeRunning"/> the open windows of the portable copy are closed first. Returns the new version.
    /// </summary>
    public async Task<Version> UpdateDesktopAsync(IProgress<string>? progress, bool closeRunning = false)
    {
        var source = ClaudeInstallation.FindInstalled() ?? throw new InvalidOperationException(
            "Claude Desktop is not installed on this PC. Install it from claude.ai/download, then update again.");
        var before = ClaudeInstallation.PortableVersion(Paths);
        try
        {
            if (closeRunning)
            {
                progress?.Report("Closing Claude Desktop…");
                await Task.Run(() => ClaudeInstallation.StopPortableApp(Paths));
            }
            await ClaudeInstallation.ImportAsync(source, Paths, progress);
        }
        catch (Exception ex)
        {
            Log.Error("desktop", $"Updating Claude Desktop to {source.Version} did not finish: {ex.Message}");
            throw;
        }
        Log.Info("desktop", before is null
            ? $"Claude Desktop {source.Version} copied into the app folder."
            : $"Claude Desktop updated from {before} to {source.Version}.");
        return source.Version;
    }

    public async Task<bool> RestartGatewayAsync(int? port = null)
    {
        if (port is int p && p != Store.Config.Gateway.Port) Store.Update(c => c.Gateway.Port = p);
        return await Gateway.StartAsync(Store.Config.Gateway.Port);
    }

    public DesktopProfile AddProfile(string name, DesktopMode mode, string? routeProviderId)
    {
        var id = Store.NewProfileId(name);
        var profile = new DesktopProfile
        {
            Id = id,
            Name = name.Trim(),
            Mode = mode,
            RouteProviderId = mode == DesktopMode.ThirdParty ? routeProviderId : null,
            DesktopDir = Path.Combine("data", "profiles", id, "desktop"),
            ClaudeConfigDir = Path.Combine("data", "profiles", id, "claude"),
        };
        Store.Update(c => c.Profiles.Add(profile));
        try { ApplyRules(); } catch { /* written again when the profile starts */ }
        try { ApplyPlugins(); } catch { /* synced again when the profile starts */ }
        return profile;
    }

    // ----- rules: CLAUDE.md in every Claude Code config folder -----

    public sealed record RulesTarget(string Label, string Folder)
    {
        public string FilePath => Path.Combine(Folder, ClaudeRules.FileName);
    }

    /// <summary>The user's own Claude Code folder, used by plain claude and the installed Claude app.</summary>
    public static string UserClaudeFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    /// <summary>Config folders that get the rules with the current options.</summary>
    public List<RulesTarget> RulesTargets()
    {
        var rules = Store.Config.Rules;
        var list = new List<RulesTarget> { new("Claude Code sessions started by ModelHop", Cli.CliConfigDir) };
        if (rules.DesktopProfiles)
            list.AddRange(Store.Config.Profiles.Select(p => new RulesTarget($"Code tab of the \"{p.Name}\" profile", Desktop.ClaudeConfigDir(p))));
        if (rules.UserFolder) list.Add(new RulesTarget("Your own Claude Code and the installed Claude app", UserClaudeFolder));
        return list.DistinctBy(t => FullFolder(t.Folder), StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Writes the rules into every target folder. With <paramref name="updateDesktopProfiles"/> the 3P profiles also get
    /// them as Desktop organization instructions; with <paramref name="removeFromOthers"/> folders whose option was turned
    /// off lose ModelHop's block (nothing else in those files changes). Returns one line per problem.
    /// </summary>
    public List<string> ApplyRules(bool updateDesktopProfiles = false, bool removeFromOthers = false)
    {
        var problems = new List<string>();
        var text = Store.Config.Rules.Text;
        var targets = RulesTargets();
        foreach (var t in targets)
        {
            try { ClaudeRules.ApplyTo(t.Folder, text); }
            catch (Exception ex) { problems.Add($"{t.Label}: {ex.Message}"); }
        }
        if (removeFromOthers)
        {
            var keep = targets.Select(t => FullFolder(t.Folder)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var candidates = Store.Config.Profiles.Select(p => Desktop.ClaudeConfigDir(p)).Append(UserClaudeFolder);
            foreach (var folder in candidates.Where(f => !keep.Contains(FullFolder(f))))
            {
                try { ClaudeRules.ApplyTo(folder, null); }
                catch (Exception ex) { problems.Add($"{folder}: {ex.Message}"); }
            }
        }
        if (updateDesktopProfiles)
        {
            foreach (var p in Store.Config.Profiles.Where(p => p.Mode == DesktopMode.ThirdParty).ToList())
            {
                try { Desktop.PrepareProfile(p); }
                catch (Exception ex) { problems.Add($"\"{p.Name}\" profile: {ex.Message}"); }
            }
        }
        return problems;
    }

    private static string FullFolder(string folder) => Path.GetFullPath(folder).TrimEnd('\\', '/');

    // ----- what this setup registers on the PC outside its own folder -----

    /// <summary>
    /// After the folder was moved (by hand or by Setup) the user PATH, the Explorer menu and shortcuts still point at the
    /// old place; this points them at the new one. A copy of a folder that still exists elsewhere is left alone.
    /// </summary>
    public void RepairAfterMove()
    {
        var last = Store.Config.LastRoot;
        if (string.Equals(last, Paths.Root, StringComparison.OrdinalIgnoreCase)) return;
        if (!string.IsNullOrEmpty(last) && !File.Exists(new PortablePaths(last).ConfigFile))
        {
            var oldLaunchers = new PortablePaths(last).LaunchersDir;
            var wasOnPath = Cli.LaunchersOnUserPath(oldLaunchers);
            if (wasOnPath) Cli.SetLaunchersOnUserPath(add: false, dir: oldLaunchers);
            if (Store.Config.Cli.CommandOn)
            {
                try { Cli.ApplyClaudeCommand(); }
                catch { /* claude.exe not found yet: applied again from the Claude Code page */ }
            }
            else if (wasOnPath) Cli.SetLaunchersOnUserPath(add: true);
            if (ExplorerIntegration.MenuPointsTo(last) && Environment.ProcessPath is { } exe) ExplorerIntegration.InstallMenu(exe, Paths.Root);
            AppInstaller.RetargetShortcuts(last, Paths.Root, new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            });
        }
        Store.Update(c => c.LastRoot = Paths.Root);
    }

    /// <summary>Removes what this setup registered on the PC outside its own folder. Used when the app is uninstalled.</summary>
    public void RemovePcIntegration()
    {
        if (Cli.LaunchersOnUserPath()) Cli.SetLaunchersOnUserPath(add: false);
        if (ExplorerIntegration.MenuPointsTo(Paths.Root)) ExplorerIntegration.UninstallMenu();
        if (Store.Config.Cli.WrittenUserEnvVars.Count > 0) Cli.ClearUserEnvironment();
        if (Store.Config.Rules.UserFolder) ClaudeRules.ApplyTo(UserClaudeFolder, null);
        // Gateway settings written into the user's own Claude Code folder would keep pointing at a gateway that is gone.
        if (Store.Config.Cli.ConfigDirMode == CliConfigDirMode.UserProfile &&
            ClaudeSettingsFile.ReadEnv(Cli.CliSettingsFile).GetValueOrDefault("ANTHROPIC_BASE_URL", "")
                .StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase))
            Cli.ClearSettingsEnv(Cli.CliSettingsFile);
    }

    // ----- plugins: every managed config folder loads the plugins of the user's own Claude Code -----

    public static string UserPluginsFolder => Path.Combine(UserClaudeFolder, "plugins");

    private static string UserSettingsFile => Path.Combine(UserClaudeFolder, "settings.json");

    /// <summary>Plugins turned on in the user's own Claude Code, as "name@marketplace".</summary>
    public static List<string> UserPlugins() =>
        ClaudePlugins.ReadEnabled(UserSettingsFile).Where(kv => kv.Value?.ToJsonString() != "false").Select(kv => kv.Key).ToList();

    /// <summary>
    /// With the option on, ModelHop sessions and every Desktop profile load the plugins installed in the user's own
    /// Claude Code folder; with it off, what was written for that is removed again. The user's own folder is only read.
    /// Returns one line per problem.
    /// </summary>
    public List<string> ApplyPlugins()
    {
        var share = Store.Config.Plugins.ShareUserPlugins;
        // Read first: if the user's settings cannot be read, nothing is changed anywhere.
        var enabled = share ? ClaudePlugins.ReadEnabled(UserSettingsFile) : new JsonObject();
        var previous = Store.Config.Plugins.Synced.ToList();
        var own = FullFolder(UserClaudeFolder);
        var folders = Store.Config.Profiles.Select(p => Desktop.ClaudeConfigDir(p)).Prepend(Cli.CliConfigDir)
            .Where(f => !string.Equals(FullFolder(f), own, StringComparison.OrdinalIgnoreCase));

        var problems = new List<string>();
        foreach (var folder in folders)
        {
            try
            {
                ClaudePlugins.Apply(Path.Combine(folder, "settings.json"), share ? UserPluginsFolder : null, enabled, previous, Paths.BackupsDir);
            }
            catch (Exception ex) { problems.Add($"{folder}: {ex.Message}"); }
        }

        // After a failure keep the old keys too, so the folder that was skipped is cleaned up next time.
        var synced = enabled.Select(kv => kv.Key).ToList();
        if (problems.Count > 0) synced = synced.Union(previous).ToList();
        if (!synced.SequenceEqual(previous)) Store.Update(c => c.Plugins.Synced = synced);
        return problems;
    }

    public void UpdateProfile(DesktopProfile edited) => Store.Update(c =>
    {
        var i = c.Profiles.FindIndex(p => p.Id == edited.Id);
        if (i >= 0) c.Profiles[i] = edited;
    });

    /// <summary>Removes the profile; with deleteData also its folder under data\profiles (never anything outside it).</summary>
    public void DeleteProfile(string profileId, bool deleteData)
    {
        var profile = Store.Config.FindProfile(profileId);
        if (profile is null) return;
        if (Desktop.IsRunning(profile)) throw new InvalidOperationException("This profile is running. Close its Claude Desktop window first.");
        Store.Update(c => c.Profiles.RemoveAll(p => p.Id == profileId));
        if (!deleteData) return;
        var folder = Path.GetFullPath(Path.Combine(Paths.ProfilesDir, profileId));
        var desktopDir = Paths.Resolve(profile.DesktopDir);
        if (desktopDir.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }

    // ----- installed (MSIX) Claude Desktop auto-update policy -----

    public static bool? InstalledAutoUpdatesDisabled()
    {
        foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            using var key = hive.OpenSubKey(@"SOFTWARE\Policies\Claude");
            if (key?.GetValue("disableAutoUpdates") is { } v)
                return Convert.ToInt32(v) != 0 || string.Equals(v.ToString(), "true", StringComparison.OrdinalIgnoreCase);
        }
        return null;
    }

    /// <summary>HKCU\Software\Policies is admin-only, so this asks for elevation (reg.exe).</summary>
    public static bool SetInstalledAutoUpdatesDisabled(bool disabled)
    {
        var args = disabled
            ? @"add HKCU\SOFTWARE\Policies\Claude /v disableAutoUpdates /t REG_DWORD /d 1 /f"
            : @"delete HKCU\SOFTWARE\Policies\Claude /v disableAutoUpdates /f";
        try
        {
            using var p = Process.Start(new ProcessStartInfo("reg.exe", args)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            p?.WaitForExit(30_000);
            return p is not null && p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false; // elevation declined
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _healthTimer.DisposeAsync();
        await Gateway.DisposeAsync();
        Usage.Dispose();
    }
}
