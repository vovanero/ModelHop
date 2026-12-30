using System.Diagnostics;
using ModelHop.Core;
using ModelHop.Core.Gateway;

namespace ModelHop.Ui;

internal interface IPage
{
    void RefreshView();
}

/// <summary>
/// Home: the active provider and Claude Code, the gateway with today's numbers, every Desktop profile with a Launch
/// button, the portable Claude Desktop files (update / roll back) and where things live on this PC.
/// </summary>
internal sealed class OverviewPage : UserControl, IPage
{
    private const int FullWidthKey = 150; // key column of the label/value lists in full-width cards

    private readonly AppCore _core;
    private readonly Action<int> _showTab;
    private readonly ToolTip _tips = new();
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 3000 };
    private bool _loading, _importing, _startingGateway, _fitting;

    // ---- Active provider ----
    private readonly Card _providerCard;
    private readonly Badge _account = HeaderBadge();
    private readonly ComboBox _active = Kit.Combo(400);
    private readonly TableLayoutPanel _slots = Pairs();
    private readonly Label _opus = Value(), _sonnet = Value(), _haiku = Value();
    private readonly Label _mappingNote = Kit.Muted("");
    private readonly Label _balance = Kit.Muted("");
    private readonly KitButton _openCode = Btn("Open Claude Code", ButtonKind.Primary, Theme.GlyphTerminal);
    private readonly KitButton _addProvider = Btn("Add a provider", ButtonKind.Primary, Theme.GlyphAdd);
    private readonly KitButton _manageProviders = Btn("Manage providers", ButtonKind.Ghost);
    private readonly FlowLayoutPanel _providerActions = ActionRow();
    private readonly Label _providerStatus = StatusLabel();

    // ---- Gateway ----
    private readonly Card _gatewayCard;
    private readonly Badge _gatewayBadge = HeaderBadge();
    private readonly Label _gatewayUrl = Kit.Label("");
    private readonly Panel _tiles = new() { BackColor = Theme.Surface, Margin = new Padding(0, 8, 0, 0) };
    private readonly StatTile _requests = new("Requests"), _inputTokens = new("Input tokens"),
        _outputTokens = new("Output tokens"), _errors = new("Errors");
    private readonly Label _usageByProvider = Kit.Muted("");
    private readonly KitButton _startGateway = Btn("Start gateway", ButtonKind.Primary, Theme.GlyphPlay);
    private readonly KitButton _viewTraffic = Btn("View traffic", ButtonKind.Ghost, Theme.GlyphTraffic);
    private readonly FlowLayoutPanel _gatewayActions = ActionRow();
    private readonly Label _gatewayStatus = StatusLabel();

    // ---- Claude Desktop profiles ----
    private readonly Card _desktopCard;
    private readonly KitButton _manageProfiles = Btn("Manage profiles", ButtonKind.Ghost, Theme.GlyphSettings);
    private readonly Label _desktopWarning = Kit.Label("");
    private readonly FlowLayoutPanel _profileList = Stack();
    private readonly List<ProfileRow> _rows = new();
    private readonly Label _noProfiles = Kit.Muted("No profiles yet. Use Manage profiles to create one.");
    private readonly Label _desktopStatus = StatusLabel();
    private string? _profileIds;

    // ---- Claude Desktop app files ----
    private readonly Card _filesCard;
    private readonly Badge _filesBadge = HeaderBadge();
    private readonly TableLayoutPanel _versions = Pairs();
    private readonly Label _portable = Value(), _installed = Value();
    private readonly Label _filesHint = Kit.Muted(
        "The Claude Desktop installed on this PC keeps itself up to date; Update copies its files here. " +
        "The copy it replaces is kept in app.prev.");
    private readonly KitButton _import = Btn("Update", ButtonKind.Secondary, Theme.GlyphDownload);
    private readonly KitButton _rollback = Btn("Roll back", ButtonKind.Secondary);
    private readonly KitButton _openFolder = Btn("Open folder", ButtonKind.Ghost, Theme.GlyphFolder);
    private readonly FlowLayoutPanel _filesActions = ActionRow();
    private readonly Label _filesStatus = StatusLabel();

    // ---- Details ----
    private readonly Card _detailsCard;
    private readonly TableLayoutPanel _details = Pairs();
    private readonly Label _root = Value(), _engine = Value();
    private readonly Badge _vault = new() { Margin = new Padding(0, 3, 0, 3) };

    public OverviewPage(AppCore core, Action<int> showTab)
    {
        _core = core;
        _showTab = showTab;
        Dock = DockStyle.Fill;

        var page = Kit.Page(this, "Home", "Switch providers, launch Claude Desktop and see what is running.");
        _providerCard = BuildProviderCard();
        _gatewayCard = BuildGatewayCard();
        _desktopCard = BuildDesktopCard();
        _filesCard = BuildFilesCard();
        _detailsCard = BuildDetailsCard();
        page.Controls.Add(Kit.Columns(_providerCard, _gatewayCard));
        page.Controls.Add(_desktopCard);
        page.Controls.Add(_filesCard);
        page.Controls.Add(_detailsCard);

        // Card widths follow the window; fit the content (combo, tiles, rows, wrapping labels) to them.
        foreach (var card in new[] { _providerCard, _gatewayCard, _desktopCard, _filesCard, _detailsCard })
            card.SizeChanged += (_, _) => Safe(FitAll);

        _active.SelectionChangeCommitted += (_, _) =>
        {
            if (_loading || _active.SelectedItem is not ProviderConfig p) return;
            try { _core.SetActiveProvider(p.Id); }
            catch (Exception ex) { Ui.Error(FindForm(), ex); }
        };
        _poll.Tick += (_, _) => Poll();
        _poll.Start();
        Safe(FitAll);
    }

    // ===================================================================== layout

    private Card BuildProviderCard()
    {
        _active.Margin = new Padding(0, 2, 0, 6);
        AddPair(_slots, "Opus", _opus);
        AddPair(_slots, "Sonnet", _sonnet);
        AddPair(_slots, "Haiku", _haiku);
        _mappingNote.Margin = new Padding(0, 2, 0, 2);
        _balance.Margin = new Padding(0, 2, 0, 0);
        _providerActions.Controls.AddRange(new Control[] { _openCode, _addProvider, _manageProviders });
        _openCode.Click += (_, _) => OpenClaudeCode();
        _addProvider.Click += (_, _) => _showTab(Tabs.Providers);
        _manageProviders.Click += (_, _) => _showTab(Tabs.Providers);
        return new Card("Active provider", "Used by Claude Code and 3P profiles", _account)
            .Add(_active, _slots, _mappingNote, _balance, _providerActions, _providerStatus);
    }

    private Card BuildGatewayCard()
    {
        _gatewayUrl.Margin = new Padding(0, 0, 0, 2);
        _tiles.Controls.AddRange(new Control[] { _requests, _inputTokens, _outputTokens, _errors });
        _usageByProvider.Margin = new Padding(0, 6, 0, 0);
        _gatewayActions.Controls.AddRange(new Control[] { _startGateway, _viewTraffic });
        _startGateway.Click += async (_, _) => await StartGatewayAsync();
        _viewTraffic.Click += (_, _) => _showTab(Tabs.Traffic);
        return new Card("Gateway", "Local endpoint and today's requests", _gatewayBadge)
            .Add(_gatewayUrl, _tiles, _usageByProvider, _gatewayActions, _gatewayStatus);
    }

    private Card BuildDesktopCard()
    {
        _manageProfiles.Margin = Padding.Empty;
        _manageProfiles.Click += (_, _) => _showTab(Tabs.Profiles);
        _desktopWarning.ForeColor = Theme.Warning;
        _desktopWarning.Margin = new Padding(0, 0, 0, 6);
        _desktopWarning.Visible = false;
        _noProfiles.Visible = false;
        return new Card("Claude Desktop", "Each profile keeps its own sign-in, chats and settings", _manageProfiles)
            .Add(_desktopWarning, _profileList, _noProfiles, _desktopStatus);
    }

    private Card BuildFilesCard()
    {
        AddPair(_versions, "Portable copy", _portable, FullWidthKey);
        AddPair(_versions, "Installed app", _installed, FullWidthKey);
        _filesHint.Margin = new Padding(0, 6, 0, 0);
        _filesActions.Controls.AddRange(new Control[] { _import, _rollback, _openFolder });
        _import.Click += (_, _) => UpdateFiles();
        _rollback.Click += (_, _) => Rollback();
        _openFolder.Click += (_, _) => OpenRootFolder();
        return new Card("Claude Desktop app files", "The portable copy never updates itself; you update it here", _filesBadge)
            .Add(_versions, _filesHint, _filesActions, _filesStatus);
    }

    private Card BuildDetailsCard()
    {
        AddPair(_details, "Portable folder", _root, FullWidthKey);
        AddPair(_details, "Claude Code engine", _engine, FullWidthKey);
        AddPair(_details, "Key vault", _vault, FullWidthKey);
        return new Card("Details", "Where this setup lives on this PC").Add(_details);
    }

    // ===================================================================== refresh

    public void RefreshView()
    {
        if (IsDisposed) return;
        _loading = true;
        try
        {
            Safe(RefreshProvider);
            Safe(RefreshGateway);
            Safe(RefreshUsage);
            Safe(RefreshProfiles);
            Safe(RefreshFiles);
            Safe(RefreshDetails);
        }
        finally { _loading = false; }
        Safe(FitAll);
    }

    private void RefreshProvider()
    {
        var cfg = _core.Store.Config;
        var active = _core.ActiveProvider;
        if (!_active.DroppedDown) // never pull the list away while the person is choosing
        {
            _active.BeginUpdate();
            _active.Items.Clear();
            foreach (var p in cfg.Providers) _active.Items.Add(p);
            _active.SelectedItem = active;
            _active.EndUpdate();
        }
        var hasProviders = cfg.Providers.Count > 0;
        _active.Enabled = hasProviders;

        var mapped = active is not null && !active.Models.IsPassthrough;
        if (active is not null && mapped)
        {
            _opus.Text = SlotText(active, ModelTier.Opus);
            _sonnet.Text = SlotText(active, ModelTier.Sonnet);
            _haiku.Text = SlotText(active, ModelTier.Haiku);
        }
        _slots.Visible = mapped;
        _mappingNote.Text = active is not null ? "Claude model names pass through unchanged."
            : hasProviders ? "No active provider. Pick one above."
            : "No provider yet. Add one to use Claude Code and 3P profiles.";
        _mappingNote.Visible = !mapped;

        var health = active is null ? null : _core.Health(active.Id);
        _account.Visible = active is not null;
        _account.Text = health is null ? "Not checked" : AccountText(health);
        _account.Tone = health is null ? Tone.Neutral : AccountTone(health);
        _tips.SetToolTip(_account, health is null
            ? "The key has not been checked yet. Test it on the Providers page."
            : $"{health.Summary}\nChecked {health.CheckedAt:g}");
        _balance.Text = health?.Balance ?? "";
        _balance.Visible = !string.IsNullOrWhiteSpace(health?.Balance);

        // Gateway launchers need the gateway; "direct" launchers carry the key themselves.
        _openCode.Visible = hasProviders;
        _openCode.Enabled = active is not null && (_core.Gateway.IsRunning || cfg.Cli.BatMode == BatMode.Direct);
        _addProvider.Visible = !hasProviders;
        _manageProviders.Visible = hasProviders;
    }

    private void RefreshGateway()
    {
        var gateway = _core.Gateway;
        var running = gateway.IsRunning;
        _gatewayBadge.Text = running ? "Running" : "Stopped";
        _gatewayBadge.Tone = running ? Tone.Success : Tone.Danger;
        var error = gateway.LastError;
        _gatewayUrl.Font = running ? Theme.Mono : Theme.Body;
        _gatewayUrl.Text = running ? gateway.BaseUrl : string.IsNullOrWhiteSpace(error) ? "Not running." : error;
        _gatewayUrl.ForeColor = running ? Theme.Text : string.IsNullOrWhiteSpace(error) ? Theme.Muted : Theme.Danger;
        _startGateway.Visible = !running;
        _startGateway.Enabled = !_startingGateway;
    }

    /// <summary>Today's totals through the gateway, plus a line per provider when more than one was used.</summary>
    private void RefreshUsage()
    {
        var totals = _core.Usage.Totals(1);
        long requests = 0, input = 0, output = 0, errors = 0;
        foreach (var c in totals.Values)
        {
            requests += c.Requests;
            input += c.InputTokens;
            output += c.OutputTokens;
            errors += c.Errors;
        }
        _requests.Value = requests.ToString("N0");
        _inputTokens.Value = Ui.FormatTokens(input);
        _outputTokens.Value = Ui.FormatTokens(output);
        _errors.Value = errors.ToString("N0");
        _errors.Tone = errors > 0 ? Tone.Danger : Tone.Neutral;

        var cfg = _core.Store.Config;
        var used = totals.Where(kv => kv.Value.Requests > 0).OrderByDescending(kv => kv.Value.Requests).ToList();
        string ProviderName(string id) => cfg.FindProvider(id)?.Name ?? id;
        var text = used.Count switch
        {
            0 => "No requests yet today.",
            1 => $"All requests went to {ProviderName(used[0].Key)}.",
            _ => string.Join(Environment.NewLine, used.Take(4).Select(kv => UsageLine(ProviderName(kv.Key), kv.Value))) +
                 (used.Count > 4 ? $"{Environment.NewLine}{used.Count - 4} more on the Traffic page." : ""),
        };
        if (_usageByProvider.Text != text) _usageByProvider.Text = text;
    }

    private void RefreshProfiles()
    {
        var cfg = _core.Store.Config;
        var ids = string.Join("\n", cfg.Profiles.Select(p => p.Id));
        if (ids != _profileIds || _rows.Count != cfg.Profiles.Count)
        {
            _profileIds = ids;
            RebuildProfileRows(cfg.Profiles);
        }
        for (var i = 0; i < _rows.Count && i < cfg.Profiles.Count; i++)
        {
            var p = cfg.Profiles[i];
            _rows[i].Update(p, ProfileDetail(p, cfg), _core.Desktop.IsRunning(p), _tips);
        }
        _noProfiles.Visible = cfg.Profiles.Count == 0;

        var warning = !_core.Paths.HasClaudeApp
            ? "Claude Desktop is not in the portable folder yet. Copy it below before launching."
            : !_core.Gateway.IsRunning && cfg.Profiles.Any(p => p.Mode == DesktopMode.ThirdParty)
                ? "3P profiles need the gateway, and it is stopped."
                : _core.DesktopUpdate() is { } newer
                    ? $"Claude Desktop {newer.Version} is available and this copy is older. claude.ai can refuse an old version: update it below."
                    : "";
        _desktopWarning.Text = warning;
        _desktopWarning.Visible = warning.Length > 0;
    }

    /// <summary>Only the Running / Stopped badges (cheap; used by the poll timer and after a launch).</summary>
    private void RefreshProfileStates()
    {
        var cfg = _core.Store.Config;
        foreach (var row in _rows)
            if (cfg.FindProfile(row.Id) is { } p) row.SetRunning(_core.Desktop.IsRunning(p), _tips);
    }

    private void RefreshFiles()
    {
        var paths = _core.Paths;
        var hasApp = paths.HasClaudeApp;
        var portable = ClaudeInstallation.PortableVersion(paths);
        var installed = ClaudeInstallation.FindInstalled();
        var newer = installed is not null && ClaudeInstallation.IsNewer(installed.Version, portable);
        var older = installed is not null && portable is not null && ClaudeInstallation.IsNewer(portable, installed.Version);

        _portable.Text = hasApp
            ? $"{portable?.ToString() ?? "Unknown version"} · no auto-update"
            : "Missing. Copy it from the installed Claude Desktop.";
        _portable.ForeColor = hasApp ? Theme.Text : Theme.Danger;
        _installed.Text = installed is null
            ? "Not found"
            : $"{installed.Version} · " + (newer ? "newer than the portable copy" : older ? "older than the portable copy" : "same as the portable copy");
        _installed.ForeColor = installed is null ? Theme.Muted : Theme.Text;

        if (!hasApp) { _filesBadge.Text = "Missing"; _filesBadge.Tone = Tone.Danger; }
        else if (newer) { _filesBadge.Text = "Update available"; _filesBadge.Tone = Tone.Warning; }
        else if (installed is not null) { _filesBadge.Text = "Up to date"; _filesBadge.Tone = Tone.Success; }
        else { _filesBadge.Text = "Ready"; _filesBadge.Tone = Tone.Success; }

        // Copying is the card's main action only when it brings something new.
        var kind = installed is not null && newer ? ButtonKind.Primary : ButtonKind.Secondary;
        if (_import.Kind != kind) { _import.Kind = kind; _import.Invalidate(); }
        var text = installed is null ? "Update" : !hasApp ? $"Copy Claude Desktop {installed.Version}"
            : newer ? $"Update to {installed.Version}" : "Copy again";
        if (_import.Text != text) _import.Text = text;
        _import.Enabled = !_importing;
        _rollback.Enabled = !_importing && ClaudeInstallation.CanRollback(paths);
    }

    private void RefreshDetails()
    {
        _root.Text = _core.Paths.Root;
        var exe = _core.Cli.FindClaudeExe();
        _engine.Text = exe ?? "Not found. Open the Code tab in Claude Desktop once, or install Claude Code.";
        _engine.ForeColor = exe is null ? Theme.Warning : Theme.Text;
        _vault.Text = _core.Vault.IsOpen ? "Encrypted for this Windows user" : "Unavailable";
        _vault.Tone = _core.Vault.IsOpen ? Tone.Success : Tone.Danger;
    }

    /// <summary>Keeps the Running badges and today's numbers live while Home is on screen.</summary>
    private void Poll()
    {
        if (IsDisposed || !Visible || FindForm() is not { Visible: true, WindowState: not FormWindowState.Minimized }) return;
        Safe(RefreshProfileStates);
        Safe(RefreshUsage);
    }

    // ===================================================================== actions

    private void OpenClaudeCode()
    {
        var p = _core.ActiveProvider;
        if (p is null) return;
        try
        {
            var exe = _core.Cli.FindClaudeExe();
            _core.Cli.OpenTerminal(p, runClaude: true);
            if (exe is null)
                SetStatus(_providerStatus, $"Terminal opened on {p.Name}, but Claude Code was not found.", Theme.Warning);
            else
                SetStatus(_providerStatus, $"Claude Code opened in a new terminal on {p.Name}.", Theme.Success);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private async Task StartGatewayAsync()
    {
        if (_startingGateway) return;
        _startingGateway = true;
        _startGateway.Enabled = false;
        SetStatus(_gatewayStatus, "Starting…", Theme.Muted);
        try
        {
            var ok = await _core.RestartGatewayAsync();
            SetStatus(_gatewayStatus, "", Theme.Muted);
            if (!ok) Ui.Error(FindForm(), _core.Gateway.LastError ?? "Could not start the gateway.");
        }
        catch (Exception ex)
        {
            SetStatus(_gatewayStatus, "", Theme.Muted);
            Ui.Error(FindForm(), ex);
        }
        finally
        {
            _startingGateway = false;
            if (!IsDisposed) RefreshView();
        }
    }

    private void LaunchProfile(string id)
    {
        var profile = _core.Store.Config.FindProfile(id);
        if (profile is null) return;
        try
        {
            var result = DesktopActions.Launch(_core, profile, FindForm());
            if (result is not null) SetStatus(_desktopStatus, result, Theme.Success);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
        Safe(RefreshProfileStates);
    }

    private void UpdateFiles()
    {
        if (_importing) return;
        _importing = true;
        _import.Enabled = false;
        _rollback.Enabled = false;
        try
        {
            if (DesktopActions.Update(_core, FindForm()))
                SetStatus(_filesStatus, $"Claude Desktop {ClaudeInstallation.PortableVersion(_core.Paths)} is in place. The copy it replaced is in app.prev.", Theme.Success);
        }
        catch (Exception ex)
        {
            SetStatus(_filesStatus, "The update did not finish.", Theme.Danger);
            Ui.Error(FindForm(), ex);
        }
        finally
        {
            _importing = false;
            if (!IsDisposed) RefreshView();
        }
    }

    private void Rollback()
    {
        if (!Ui.Confirm(FindForm(), "Roll back to the previous version?\n" +
                                    "The current copy and the one kept in app.prev swap places. The portable Claude Desktop must be closed.")) return;
        try
        {
            ClaudeInstallation.Rollback(_core.Paths);
            SetStatus(_filesStatus, "Rolled back to the previous version.", Theme.Success);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
        RefreshView();
    }

    private void OpenRootFolder()
    {
        try { Ui.OpenFolder(_core.Paths.Root); }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private void RebuildProfileRows(IReadOnlyList<DesktopProfile> profiles)
    {
        _profileList.SuspendLayout();
        try
        {
            foreach (var row in _rows) _tips.SetToolTip(row.Launch, null);
            var old = _profileList.Controls.Cast<Control>().ToArray();
            _profileList.Controls.Clear();
            foreach (var c in old) c.Dispose();
            _rows.Clear();
            for (var i = 0; i < profiles.Count; i++)
            {
                if (i > 0) _profileList.Controls.Add(new Rule());
                var row = new ProfileRow(profiles[i].Id, LaunchProfile);
                _rows.Add(row);
                _profileList.Controls.Add(row.Table);
            }
        }
        finally { _profileList.ResumeLayout(true); }
    }

    // ===================================================================== fitting to the window

    private void FitAll()
    {
        if (_fitting || IsDisposed) return;
        _fitting = true;
        try
        {
            // Fitting can trigger nested layouts; repeat (bounded) until the card widths stop moving.
            for (var pass = 0; pass < 3; pass++)
            {
                var widths = CardWidths();
                Fit(widths.Provider, widths.Gateway, widths.Desktop, widths.Files, widths.Details);
                if (widths == CardWidths()) break;
            }
        }
        finally { _fitting = false; }
    }

    private (int Provider, int Gateway, int Desktop, int Files, int Details) CardWidths() =>
        (Inner(_providerCard), Inner(_gatewayCard), Inner(_desktopCard), Inner(_filesCard), Inner(_detailsCard));

    private void Fit(int provider, int gateway, int desktop, int files, int details)
    {
        if (_active.Width != Math.Min(420, provider)) _active.Width = Math.Min(420, provider);
        FitPairs(_slots, provider);
        Wrap(provider, _mappingNote, _balance, _providerActions, _providerStatus);

        Wrap(gateway, _gatewayUrl, _usageByProvider, _gatewayActions, _gatewayStatus);
        LayoutTiles(gateway);

        foreach (var row in _rows) row.Fit(desktop);
        foreach (Control c in _profileList.Controls)
            if (c is Rule rule && rule.Width != desktop) rule.Width = desktop;
        Wrap(desktop, _desktopWarning, _noProfiles, _desktopStatus);

        FitPairs(_versions, files);
        Wrap(files, _filesHint, _filesActions, _filesStatus);

        FitPairs(_details, details);
    }

    /// <summary>Content width inside a card: cards stretch with the window, and Kit.Columns splits the row.</summary>
    private static int Inner(Card card) => Math.Max(200, card.Width - card.Padding.Horizontal);

    /// <summary>Labels wrap and button rows break at the card edge instead of running past it.</summary>
    private static void Wrap(int width, params Control[] controls)
    {
        var max = new Size(width, 0);
        foreach (var c in controls)
            if (c.MaximumSize != max) c.MaximumSize = max;
    }

    private static void FitPairs(TableLayoutPanel pairs, int width)
    {
        var key = pairs.ColumnStyles.Count > 0 ? (int)pairs.ColumnStyles[0].Width : 0;
        var max = new Size(Math.Max(80, width - key), 0);
        foreach (Control c in pairs.Controls)
            if (c is Label && pairs.GetColumn(c) == 1 && c.MaximumSize != max) c.MaximumSize = max;
    }

    /// <summary>Four stat tiles in a row when there is room, otherwise two by two.</summary>
    private void LayoutTiles(int width)
    {
        StatTile[] tiles = { _requests, _inputTokens, _outputTokens, _errors };
        const int gap = 12, rowGap = 6, height = 64, minTile = 86;
        var columns = width >= 4 * minTile + 3 * gap ? 4 : 2;
        var tileWidth = (width - (columns - 1) * gap) / columns;
        for (var i = 0; i < tiles.Length; i++)
        {
            var bounds = new Rectangle(i % columns * (tileWidth + gap), i / columns * (height + rowGap), tileWidth, height);
            if (tiles[i].Bounds != bounds) tiles[i].Bounds = bounds;
        }
        var rows = (tiles.Length + columns - 1) / columns;
        var size = new Size(width, rows * height + (rows - 1) * rowGap);
        if (_tiles.Size != size) _tiles.Size = size;
    }

    // ===================================================================== text

    private static string SlotText(ProviderConfig p, ModelTier tier)
    {
        var model = ModelMapper.SlotTarget(p, tier);
        return model.Length == 0 ? "unchanged" : model;
    }

    private static string AccountText(AccountStatus h) => h.State switch
    {
        AccountState.Ok => "Account OK",
        AccountState.Unknown => "Not checked",
        _ => h.ShortLabel.Length == 0 ? "Problem" : char.ToUpperInvariant(h.ShortLabel[0]) + h.ShortLabel[1..],
    };

    private static Tone AccountTone(AccountStatus h) => h.State switch
    {
        AccountState.Ok => Tone.Success,
        AccountState.Unknown => Tone.Neutral,
        AccountState.RateLimited => Tone.Warning,
        _ => Tone.Danger,
    };

    private string ProfileDetail(DesktopProfile p, AppConfig cfg)
    {
        if (p.Mode == DesktopMode.Official) return "Signs in with your claude.ai account";
        if (p.RouteProviderId is null) return $"Follows the active provider ({_core.ActiveProvider?.Name ?? "none"})";
        return $"Always {cfg.FindProvider(p.RouteProviderId)?.Name ?? p.RouteProviderId}, through the gateway";
    }

    private static string UsageLine(string name, UsageCounter c) =>
        $"{name}: {Plural(c.Requests, "request")}, {Ui.FormatTokens(c.InputTokens)} in, {Ui.FormatTokens(c.OutputTokens)} out" +
        (c.Errors > 0 ? ", " + Plural(c.Errors, "error") : "");

    private static string Plural(long n, string word) => $"{n:N0} {word}{(n == 1 ? "" : "s")}";

    // ===================================================================== small helpers

    private static void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex) { Debug.WriteLine(ex); } // a refresh must never take the window down
    }

    private static void SetStatus(Label label, string text, Color color)
    {
        label.ForeColor = color;
        label.Text = text;
        label.Visible = text.Length > 0;
    }

    private static KitButton Btn(string text, ButtonKind kind, string? glyph = null) =>
        new() { Text = text, Kind = kind, Glyph = glyph };

    private static Badge HeaderBadge() => new() { Margin = new Padding(8, 2, 0, 0) };

    private static Label Value() => new()
    {
        AutoSize = true, Font = Theme.Body, ForeColor = Theme.Text, BackColor = Color.Transparent,
        MaximumSize = new Size(400, 0), Margin = new Padding(0, 4, 0, 4),
    };

    private static Label StatusLabel()
    {
        var label = Kit.Label("");
        label.Margin = new Padding(0, 6, 0, 0);
        label.Visible = false;
        return label;
    }

    /// <summary>Buttons left to right; wraps when the card is narrow. Opaque so button corners paint correctly.</summary>
    private static FlowLayoutPanel ActionRow() => new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true,
        FlowDirection = FlowDirection.LeftToRight, BackColor = Theme.Surface, Margin = new Padding(0, 8, 0, 0),
    };

    private static FlowLayoutPanel Stack() => new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
        FlowDirection = FlowDirection.TopDown, BackColor = Theme.Surface, Margin = Padding.Empty,
    };

    private static TableLayoutPanel Pairs() => new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2,
        BackColor = Theme.Surface, Margin = new Padding(0, 0, 0, 2),
    };

    /// <summary>Adds a muted key and its value to a two-column list; the key column fits the longest key.</summary>
    private static void AddPair(TableLayoutPanel table, string key, Control value, int minKeyWidth = 0)
    {
        var label = new Label
        {
            Text = key, AutoSize = true, Font = Theme.Body, ForeColor = Theme.Muted, BackColor = Color.Transparent,
            Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(0, 4, 12, 4),
        };
        var width = Math.Max(minKeyWidth, label.PreferredWidth + label.Margin.Horizontal);
        if (table.ColumnStyles.Count == 0)
        {
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, width));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        }
        else if (table.ColumnStyles[0].Width < width) table.ColumnStyles[0].Width = width;
        var row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        value.Anchor = AnchorStyles.Left | AnchorStyles.Top;
        table.Controls.Add(label, 0, row);
        table.Controls.Add(value, 1, row);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _poll.Stop();
            _poll.Dispose();
            _tips.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>One-pixel divider between profile rows (paints itself, so page theming never hides it).</summary>
    private sealed class Rule : Control, IThemed
    {
        public Rule()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            TabStop = false;
            Height = 1;
            Margin = new Padding(0, 4, 0, 4);
        }

        protected override void OnPaint(PaintEventArgs e) => e.Graphics.Clear(Theme.Border);
    }

    /// <summary>A profile on Home: name and route, Official/3P and Running/Stopped badges, Launch.</summary>
    private sealed class ProfileRow
    {
        private static readonly int ModeColumn = Math.Max(BadgeWidth("Official"), BadgeWidth("3P")) + 8;
        private static readonly int StateColumn = Math.Max(BadgeWidth("Running"), BadgeWidth("Stopped")) + 8;

        private readonly Label _title = new()
        {
            AutoSize = true, Font = Theme.Strong, ForeColor = Theme.Text, BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 1),
        };
        private readonly Label _detail = Kit.Muted("");
        private readonly Badge _mode = new() { Anchor = AnchorStyles.Left, Margin = new Padding(8, 0, 0, 0) };
        private readonly Badge _state = new() { Anchor = AnchorStyles.Left, Margin = new Padding(8, 0, 0, 0) };
        private bool? _running;

        public ProfileRow(string id, Action<string> launch)
        {
            Id = id;
            Launch = Btn("Launch", ButtonKind.Secondary, Theme.GlyphPlay);
            Launch.Anchor = AnchorStyles.Right;
            Launch.Margin = new Padding(12, 0, 0, 0);
            Launch.Click += (_, _) => launch(Id);
            _detail.Margin = Padding.Empty;

            var text = Stack();
            text.Anchor = AnchorStyles.Left;
            text.Controls.Add(_title);
            text.Controls.Add(_detail);

            Table = new TableLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 4, RowCount = 1,
                BackColor = Theme.Surface, Margin = new Padding(0, 4, 0, 4),
            };
            Table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, ModeColumn));
            Table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, StateColumn));
            Table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Table.Controls.Add(text, 0, 0);
            Table.Controls.Add(_mode, 1, 0);
            Table.Controls.Add(_state, 2, 0);
            Table.Controls.Add(Launch, 3, 0);
        }

        public string Id { get; }
        public TableLayoutPanel Table { get; }
        public KitButton Launch { get; }

        public void Update(DesktopProfile p, string detail, bool running, ToolTip tips)
        {
            _title.Text = p.Name;
            _detail.Text = detail;
            var official = p.Mode == DesktopMode.Official;
            _mode.Text = official ? "Official" : "3P";
            _mode.Tone = official ? Tone.Neutral : Tone.Info;
            SetRunning(running, tips);
        }

        public void SetRunning(bool running, ToolTip tips)
        {
            if (_running == running) return;
            _running = running;
            _state.Text = running ? "Running" : "Stopped";
            _state.Tone = running ? Tone.Success : Tone.Neutral;
            tips.SetToolTip(Launch, running ? "Already open: restart it to load new settings, or bring it to the front." : null);
        }

        /// <summary>The row spans the card; name and route wrap before they reach the badges.</summary>
        public void Fit(int width)
        {
            var size = new Size(width, 0);
            if (Table.MinimumSize != size) Table.MinimumSize = size;
            if (Table.MaximumSize != size) Table.MaximumSize = size;
            var right = ModeColumn + StateColumn + Launch.PreferredSize.Width + Launch.Margin.Horizontal + 8;
            var text = new Size(Math.Max(120, width - right), 0);
            if (_title.MaximumSize != text) _title.MaximumSize = _detail.MaximumSize = text;
        }

        private static int BadgeWidth(string text) => TextRenderer.MeasureText(text, Theme.Small).Width + 24;
    }
}
