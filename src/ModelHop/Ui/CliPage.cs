using System.Drawing.Drawing2D;
using ModelHop.Core;

namespace ModelHop.Ui;

/// <summary>
/// Claude Code page: what the system-wide claude command opens with, shortcuts that open Claude Code anywhere,
/// provider launchers, and advanced options (claude.exe, config folder, key mode, permanent environment variables).
/// </summary>
internal sealed class CliPage : UserControl, IPage
{
    private const int FieldWidth = 380;
    private const int ToggleIndent = 50;   // ToggleSwitch draws its label at x = 50
    private const int MaxCardWidth = 1100; // PageHost never stretches cards wider than this

    private readonly AppCore _core;
    private readonly PageHost _page;
    private readonly List<Card> _cards = new();
    private readonly List<(Control Control, bool Fill)> _fluid = new();
    private int _lastInner = -1;
    private string? _tileSignature, _checkProviders;
    private bool _loading;

    // ---- The claude command ----
    private readonly Badge _cmdBadge = new();
    private readonly ToggleSwitch _cmdOn = new() { Width = 40, AccessibleName = "Open claude through ModelHop" };
    private readonly FlowLayoutPanel _startTiles = new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.LeftToRight, WrapContents = true,
        BackColor = Theme.Surface, Margin = new Padding(0, 0, 0, 4),
    };
    private readonly FlowLayoutPanel _chips = Row();
    private readonly Label _copied = Kit.Muted("Click to copy");
    private readonly ToolTip _tips = new();
    private readonly KitButton _more;
    private readonly FlowLayoutPanel _moreOptions;
    private readonly ComboBox _cmdModel = Kit.Combo(FieldWidth, editable: true);
    private readonly TextBox _cmdArgs = Kit.TextBox("", FieldWidth);
    private readonly ToggleSwitch _cmdSkipPermissions = new("Skip permission prompts");
    private readonly Label _cmdResolve = Kit.Label("");
    private readonly Label _cmdExeMissing = Kit.Label("claude.exe was not found. Set its path under Advanced.", Theme.Body, ToneText(Tone.Warning));
    private readonly Label _cmdStatus = StatusLabel();

    // ---- Open from anywhere ----
    private readonly ToggleSwitch _hotkey = new("Ctrl+Alt+C opens Claude Code here");
    private readonly ToggleSwitch _statusLine = new("Show the provider and real model in the status line");
    private readonly Badge _menuBadge = new();
    private readonly KitButton _menuButton;
    private readonly Label _anywhereStatus = StatusLabel();

    // ---- Launchers ----
    private readonly FlowLayoutPanel _providerList = new()
    {
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        FlowDirection = FlowDirection.LeftToRight,
        WrapContents = true,
        BackColor = Theme.Surface,
        Margin = new Padding(0, 0, 0, 4),
    };
    private readonly Label _noProviders = Kit.Muted("No providers yet. Add one on the Providers page.");
    private readonly Badge _pathBadge = new();
    private readonly KitButton _pathButton;
    private readonly Label _pathState = Kit.Muted("");
    private readonly Label _launchStatus = StatusLabel();

    // ---- Advanced ----
    private readonly Badge _exeBadge = new();
    private readonly Label _exe = Kit.Label("", Theme.Mono);
    private readonly OptionButton _cfgPortable = new("Portable", @"data\cli inside the portable folder.", tile: false);
    private readonly OptionButton _cfgUser = new("User profile", @"%USERPROFILE%\.claude, shared with a normal Claude Code install.", tile: false);
    private readonly OptionButton _modeGateway = new("Through the gateway", "Recommended. The key stays encrypted; ModelHop must be running.", tile: false);
    private readonly OptionButton _modeDirect = new("Direct", "Works without ModelHop. The key is stored in plain text.", tile: false);
    private readonly OptionButton _envUser = new("Windows user environment", "Permanent: every new terminal gets the variables.", tile: false);
    private readonly OptionButton _envSettings = new("Claude Code settings.json", "The env block of settings.json in the config folder above.", tile: false);
    private readonly Badge _envBadge = new();
    private readonly Label _currentEnv = Kit.Label("", Theme.Mono);
    private readonly Label _advStatus = StatusLabel();

    public CliPage(AppCore core)
    {
        _core = core;
        Dock = DockStyle.Fill;
        _menuButton = Kit.Button("Add to Explorer menu", (_, _) => ToggleExplorerMenu());
        _pathButton = Kit.Button("Add to PATH", (_, _) => TogglePath());
        _envUser.Checked = true;
        _noProviders.Visible = false;
        _cmdExeMissing.Visible = false;
        _pathState.Margin = new Padding(0, 0, 0, 6);
        _exe.Margin = new Padding(0, 0, 0, 2);
        _currentEnv.Margin = new Padding(0, 0, 0, 6);

        _page = Kit.Page(this, "Claude Code", "The claude command, shortcuts and provider launchers.");
        _more = Kit.Button("More options", (_, _) => ShowMore(!_moreOptions!.Visible), ButtonKind.Ghost, Theme.GlyphClosed);
        _moreOptions = MoreOptions();
        ShowMore(false);
        _cards.Add(CommandCard());
        _cards.Add(AnywhereCard());
        _cards.Add(LaunchersCard());
        _cards.Add(AdvancedCard());
        foreach (var card in _cards) _page.Controls.Add(card);

        WireEvents();
        _page.Resize += (_, _) => ApplyWidths();
        ApplyWidths();
    }

    // ================================================================== cards

    private FlowLayoutPanel CommandOptions()
    {
        _copied.Margin = new Padding(2, 9, 0, 0);
        _cmdSkipPermissions.Margin = new Padding(0, 10, 0, 0);
        return Stack(
            Heading("Opens with"),
            Fluid(_startTiles),
            Heading("Switch inside the session", top: 4),
            Fluid(_chips),
            _cmdSkipPermissions,
            Hint("Claude Code runs commands and changes files without asking (" + CliIntegration.SkipPermissionsFlag + ").", ToggleIndent),
            _more,
            _moreOptions);
    }

    private FlowLayoutPanel MoreOptions()
    {
        var form = FormGrid();
        AddRow(form, "Model", _cmdModel);
        AddRow(form, null, FormHint("Optional: start with this model instead."));
        AddRow(form, "Arguments", _cmdArgs);
        AddRow(form, null, FormHint("For example --permission-mode acceptEdits"));
        return Stack(
            form,
            Fluid(_cmdResolve),
            Hint(@"While the switch is on, launchers\claude.cmd is first on your user PATH. claude -p and commands such as claude mcp run plain Claude Code. Claude Desktop is not affected."),
            Buttons(Kit.Button("Apply again", (_, _) => ApplyCommand(), ButtonKind.Secondary, Theme.GlyphRefresh)));
    }

    private void ShowMore(bool open)
    {
        _moreOptions.Visible = open;
        _more.Glyph = open ? Theme.GlyphOpened : Theme.GlyphClosed;
        _more.Invalidate();
    }

    private Card CommandCard()
    {
        _cmdBadge.Margin = new Padding(0, 6, 10, 0);
        var header = Row(_cmdBadge, _cmdOn);
        header.WrapContents = false;
        return new Card("The claude command", "Opens at once, without a menu. Change the model inside. Off: plain Claude Code.", header).Add(
            CommandOptions(),
            Fluid(_cmdExeMissing),
            Fluid(_cmdStatus));
    }

    private Card AnywhereCard() => new Card("Open from anywhere", "Shortcuts that start Claude Code in any folder.").Add(
        _hotkey,
        Hint("Opens in the folder of the active Explorer window (or the Desktop).", ToggleIndent),
        Heading("Explorer right-click menu", _menuBadge, top: 6),
        Hint("Adds Open Claude Code here to folders. On Windows 11 it is under Show more options."),
        Buttons(_menuButton),
        Hint("Both shortcuts follow the claude command above. While it is off they use the tray's provider."),
        Fluid(new Rule(), fill: true),
        _statusLine,
        Hint("For Claude Code sessions started by ModelHop.", ToggleIndent),
        Fluid(_anywhereStatus));

    private Card LaunchersCard() => new Card("Launchers", ".bat files that start Claude Code on a provider.").Add(
        Heading("Providers"),
        Fluid(_providerList),
        Fluid(_noProviders),
        Hint("Check the providers to use. The terminal buttons use the first one."),
        Buttons(
            Kit.Button("Create .bat files", (_, _) => GenerateBats(), ButtonKind.Primary, Theme.GlyphAdd),
            Kit.Button("Create claude-active.bat", (_, _) => GenerateActive())),
        Hint("claude-<provider>.bat always uses that provider. claude-active.bat follows the tray."),
        Buttons(
            Kit.Button("Start Claude Code", (_, _) => OpenTerminal(runClaude: true), ButtonKind.Secondary, Theme.GlyphPlay),
            Kit.Button("Open terminal only", (_, _) => OpenTerminal(runClaude: false), ButtonKind.Secondary, Theme.GlyphTerminal)),
        Fluid(new Rule(), fill: true),
        Heading("Launchers folder on PATH", _pathBadge),
        Fluid(_pathState),
        Buttons(_pathButton, Kit.Button("Open folder", (_, _) => OpenLaunchersFolder(), ButtonKind.Ghost, Theme.GlyphFolder)),
        Fluid(_launchStatus));

    private Card AdvancedCard() => new Card("Advanced", "Engine path, config folder, key mode and permanent variables.").Add(
        Heading("claude.exe", _exeBadge),
        Fluid(_exe),
        Buttons(
            Kit.Button("Change…", (_, _) => PickExe(), ButtonKind.Secondary, Theme.GlyphFolder),
            Kit.Button("Auto-detect", (_, _) => ResetExe(), ButtonKind.Secondary, Theme.GlyphSearch)),
        Hint("Auto: claude.exe on PATH, otherwise the engine the portable Desktop downloaded."),
        Fluid(new Rule(), fill: true),
        Heading("Config folder (CLAUDE_CONFIG_DIR)"),
        Options(_cfgPortable, _cfgUser),
        Fluid(new Rule(), fill: true),
        Heading("How the key is passed"),
        Hint("Used by .bat files, the terminal buttons and permanent variables."),
        Options(_modeGateway, _modeDirect),
        Fluid(new Rule(), fill: true),
        Heading("Permanent environment variables", _envBadge),
        Fluid(_currentEnv),
        Fluid(Kit.Label("Permanent ANTHROPIC_* variables reach every claude process you start, including the official " +
                        "profile's Code tab. Prefer the launchers.", Theme.Body, ToneText(Tone.Warning))),
        Options(_envUser, _envSettings),
        Buttons(
            Kit.Button("Write first checked provider", (_, _) => WriteEnv(), ButtonKind.Secondary, Theme.GlyphKey),
            Kit.Button("Clear variables", (_, _) => ClearEnv(), ButtonKind.Secondary, Theme.GlyphDelete)),
        Hint("Write uses the first provider checked under Launchers."),
        Fluid(_advStatus));

    private void WireEvents()
    {
        // The claude command: every choice is saved and applied at once, so a page refresh never undoes a click.
        ComboSearch.Attach(_cmdModel, CommandModelChoices);
        _cmdOn.CheckedChanged += (_, _) => { if (!_loading) ApplyCommand(); };
        _cmdModel.SelectionChangeCommitted += (_, _) => { if (!_loading) BeginInvoke(new Action(ApplyCommand)); };
        _cmdModel.Leave += (_, _) => { if (!_loading && _cmdModel.Text.Trim() != _core.Store.Config.Cli.CommandModel) ApplyCommand(); };
        _cmdArgs.Leave += (_, _) => { if (!_loading && _cmdArgs.Text.Trim() != _core.Store.Config.Cli.CommandArgs) ApplyCommand(); };
        _cmdArgs.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            if (!_loading && _cmdArgs.Text.Trim() != _core.Store.Config.Cli.CommandArgs) ApplyCommand();
        };
        _cmdSkipPermissions.CheckedChanged += (_, _) => { if (!_loading) ApplyCommand(); };

        // Open from anywhere.
        _hotkey.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            try { _core.Store.Update(c => c.Cli.OpenHereHotkey = _hotkey.Checked); }
            catch (Exception ex) { Ui.Error(FindForm(), ex); }
        };
        _statusLine.CheckedChanged += (_, _) =>
        {
            if (_loading) return;
            try
            {
                _core.Store.Update(c => c.Cli.ShowStatusLine = _statusLine.Checked);
                var problems = _core.Cli.RefreshGeneratedFiles();
                SetStatus(_anywhereStatus, problems.Count == 0 ? "Launchers updated." : string.Join("\n", problems),
                    problems.Count == 0 ? Tone.Success : Tone.Danger);
            }
            catch (Exception ex) { Ui.Error(FindForm(), ex); }
        };

        // Advanced: one handler per radio pair is enough (CheckedChanged fires on check and on uncheck).
        _cfgPortable.CheckedChanged += (_, _) => SaveOptions();
        _modeGateway.CheckedChanged += (_, _) => SaveOptions();
    }

    // ================================================================== refresh

    public void RefreshView()
    {
        _loading = true;
        try
        {
            var cfg = _core.Store.Config;
            string? exe = null;
            Safely(() => exe = _core.Cli.FindClaudeExe());
            Safely(() => RefreshCommand(cfg, exe));
            Safely(() => RefreshAnywhere(cfg));
            Safely(() => RefreshLaunchers(cfg));
            Safely(() => RefreshAdvanced(cfg, exe));
        }
        finally { _loading = false; }
    }

    private void RefreshCommand(AppConfig cfg, string? exe)
    {
        var cli = cfg.Cli;
        _cmdOn.Checked = cli.CommandOn;
        FillStartTiles(cli);
        if (!_cmdModel.ContainsFocus)
        {
            FillCommandModels();
            _cmdModel.Text = cli.CommandModel;
        }
        if (!_cmdArgs.ContainsFocus) _cmdArgs.Text = cli.CommandArgs;
        _cmdSkipPermissions.Checked = cli.CommandSkipPermissions;

        var resolved = _core.Cli.ResolveClaudeCommand();
        var viaModelHop = resolved is not null && resolved.Equals(_core.Cli.ShimPath, StringComparison.OrdinalIgnoreCase);
        _cmdResolve.Text = resolved is null
            ? "'claude' is not on PATH."
            : $"A new terminal runs: {resolved}" + (viaModelHop ? "  (ModelHop)" : "  (normal Claude Code)");
        // Only what the switch next to it does not say: it is on, but a new terminal runs something else.
        SetBadge(_cmdBadge, "Not in effect", Tone.Warning);
        _cmdBadge.Visible = _cmdOn.Checked && !viaModelHop;
        _cmdExeMissing.Visible = exe is null;
    }

    /// <summary>A tile per provider with a key; rebuilt only when that list changes.</summary>
    private void FillStartTiles(CliSettings cli)
    {
        var providers = _core.Cli.SwitchNames();
        var signature = string.Join("\n", providers.Select(p => $"{p.Provider.Id}\t{p.Provider.Name}\t{p.Name}\t{p.Model}"));
        if (signature != _tileSignature)
        {
            _tileSignature = signature;
            var tiles = providers.Select(p => (Title: p.Provider.Name, Text: p.Model,
                    Glyph: p.Provider.PresetId is "custom" or "ollama" ? Theme.GlyphGateway : Theme.GlyphProviders, OpensWith: p.Provider.Id))
                .Append((Title: "The tray's provider", Text: "Follows the tray while it is open", Glyph: Theme.GlyphSwitch, OpensWith: "")).ToList();
            _startTiles.SuspendLayout();
            foreach (var old in _startTiles.Controls.OfType<Control>().ToList()) old.Dispose();
            foreach (var (title, description, glyph, opensWith) in tiles)
            {
                var tile = new OptionButton(title, description, tile: true, glyph) { Tag = opensWith, Margin = new Padding(0, 0, _startTiles.Controls.Count % 2 == 0 ? TileGap : 0, TileGap) };
                tile.CheckedChanged += (_, _) =>
                {
                    if (_loading || !tile.Checked) return;
                    _cmdModel.Text = ""; // it was chosen for the other start
                    _loading = true;
                    _cmdOn.Checked = true; // choosing what claude opens with turns it on
                    _loading = false;
                    ApplyCommand();
                };
                _startTiles.Controls.Add(tile);
            }
            FitTiles();
            _startTiles.ResumeLayout(true);

            _chips.SuspendLayout();
            foreach (var old in _chips.Controls.OfType<KitButton>().ToList()) old.Dispose();
            foreach (var (type, goes) in providers.Select(p => ("/model " + p.Name, $"{p.Provider.Name}, {p.Model}")).Prepend(("/model", "Claude Code's list of all of these")))
            {
                var chip = Kit.Button(type, (_, _) => CopyChip(type));
                chip.Font = Theme.Mono;
                _tips.SetToolTip(chip, goes);
                _chips.Controls.Add(chip);
            }
            _chips.Controls.Add(_copied); // last, after the chips
            _chips.Controls.SetChildIndex(_copied, _chips.Controls.Count - 1);
            _chips.ResumeLayout(true);
        }
        var chosen = providers.Any(p => p.Provider.Id == cli.OpensWith) ? cli.OpensWith : "";
        foreach (var tile in _startTiles.Controls.OfType<OptionButton>())
            tile.Checked = _cmdOn.Checked && (string)tile.Tag! == chosen;
    }

    private void CopyChip(string text)
    {
        try
        {
            Clipboard.SetText(text);
            _copied.Text = $"Copied {text}";
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private const int TileGap = 8;

    /// <summary>Two tiles side by side, as wide as the card.</summary>
    private void FitTiles()
    {
        foreach (Control tile in _startTiles.Controls) tile.Width = Math.Max(160, (_lastInner - TileGap) / 2);
    }

    private void RefreshAnywhere(AppConfig cfg)
    {
        _hotkey.Checked = cfg.Cli.OpenHereHotkey;
        _statusLine.Checked = cfg.Cli.ShowStatusLine;
        var menu = ExplorerIntegration.IsMenuInstalled();
        _menuButton.Text = menu ? "Remove from Explorer menu" : "Add to Explorer menu";
        SetBadge(_menuBadge, menu ? "Added" : "Not added", menu ? Tone.Success : Tone.Neutral);
    }

    private void RefreshLaunchers(AppConfig cfg)
    {
        FillProviders(cfg);
        var onPath = _core.Cli.LaunchersOnUserPath();
        _pathButton.Text = onPath ? "Remove from PATH" : "Add to PATH";
        SetBadge(_pathBadge, onPath ? "On PATH" : "Not on PATH", onPath ? Tone.Success : Tone.Neutral);
        _pathState.Text = onPath
            ? $"{_core.Paths.LaunchersDir} is on your PATH: run claude-active or claude-<provider> in any new terminal."
            : "Add it to run claude-active or claude-<provider> in any new terminal.";
    }

    private void RefreshAdvanced(AppConfig cfg, string? exe)
    {
        var custom = exe is not null && !string.IsNullOrWhiteSpace(cfg.Cli.ClaudeExeOverride) &&
                     string.Equals(exe, cfg.Cli.ClaudeExeOverride, StringComparison.OrdinalIgnoreCase);
        _exe.Text = exe ?? "Install Claude Code, or pick claude.exe with Change…";
        _exe.ForeColor = exe is null ? Theme.Muted : Theme.Text;
        SetBadge(_exeBadge, exe is null ? "Not found" : custom ? "Custom path" : "Auto-detected",
            exe is null ? Tone.Danger : custom ? Tone.Info : Tone.Success);

        _cfgPortable.Checked = cfg.Cli.ConfigDirMode == CliConfigDirMode.Portable;
        _cfgUser.Checked = !_cfgPortable.Checked;
        _modeGateway.Checked = cfg.Cli.BatMode == BatMode.Gateway;
        _modeDirect.Checked = !_modeGateway.Checked;

        var env = _core.Cli.ReadUserEnvironment();
        SetBadge(_envBadge, env.Count == 0 ? "None set" : $"{env.Count} set", env.Count == 0 ? Tone.Neutral : Tone.Warning);
        _currentEnv.Text = env.Count == 0
            ? "No ANTHROPIC_* variables in the user environment."
            : string.Join(Environment.NewLine, env.Select(kv => $"{kv.Key} = {Mask(kv.Key, kv.Value)}"));
        _currentEnv.ForeColor = env.Count == 0 ? Theme.Muted : Theme.Text;
    }

    /// <summary>Checked provider list; rebuilt only when providers are added, removed or renamed, so checks survive refreshes.</summary>
    private void FillProviders(AppConfig cfg)
    {
        var boxes = _providerList.Controls.OfType<KitCheck>().ToList();
        var signature = ProviderSignature(cfg);
        if (signature == _checkProviders)
        {
            // Same providers: keep the checks, refresh the objects (saving a provider replaces it).
            foreach (var box in boxes)
                if (box.Tag is ProviderConfig old && cfg.FindProvider(old.Id) is { } live) box.Tag = live;
        }
        else
        {
            _checkProviders = signature;
            var wasChecked = boxes.Where(b => b.Checked).Select(b => (b.Tag as ProviderConfig)?.Id).OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _providerList.SuspendLayout();
            _providerList.Controls.Clear();
            foreach (var box in boxes) box.Dispose();
            foreach (var p in cfg.Providers)
            {
                _providerList.Controls.Add(new KitCheck(p.Name)
                {
                    Tag = p,
                    Checked = wasChecked.Count == 0
                        ? string.Equals(p.Id, cfg.ActiveProviderId, StringComparison.OrdinalIgnoreCase)
                        : wasChecked.Contains(p.Id),
                });
            }
            _providerList.ResumeLayout(true);
        }
        _providerList.Visible = cfg.Providers.Count > 0;
        _noProviders.Visible = cfg.Providers.Count == 0;
    }

    private static string ProviderSignature(AppConfig cfg) =>
        string.Join("\n", cfg.Providers.Select(p => p.Id + "\t" + p.Name));

    private static string Mask(string name, string value) =>
        name.Contains("TOKEN") || name.Contains("KEY")
            ? (value.Length <= 8 ? "****" : value[..4] + "…" + value[^4..])
            : value;

    private List<ProviderConfig> Chosen()
    {
        var cfg = _core.Store.Config;
        return _providerList.Controls.OfType<KitCheck>()
            .Where(b => b.Checked)
            .Select(b => b.Tag as ProviderConfig)
            .OfType<ProviderConfig>()
            .Select(p => cfg.FindProvider(p.Id) ?? p)
            .ToList();
    }

    /// <summary>"", the slot names, then the models of the provider the session opens with.</summary>
    private IReadOnlyList<string> CommandModelChoices()
    {
        var list = new List<string> { "", "opus", "sonnet", "haiku" };
        if (_core.Store.Config.FindProvider(_core.Store.Config.Cli.OpensWith) is { } live)
        {
            list.AddRange(new[] { live.Models.Default, live.Models.Opus, live.Models.Sonnet, live.Models.Haiku }.Where(m => !string.IsNullOrWhiteSpace(m)));
            list.AddRange(live.KnownModels);
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void FillCommandModels()
    {
        var choices = CommandModelChoices().Take(400).ToList();
        if (_cmdModel.Items.Count == choices.Count && _cmdModel.Items.Cast<object>().Select(o => o as string).SequenceEqual(choices)) return;
        var text = _cmdModel.Text;
        _cmdModel.BeginUpdate();
        _cmdModel.Items.Clear();
        _cmdModel.Items.AddRange(choices.Cast<object>().ToArray());
        _cmdModel.EndUpdate();
        _cmdModel.Text = text;
    }

    // ================================================================== actions

    private void SaveOptions()
    {
        if (_loading) return;
        try
        {
            _core.Store.Update(c =>
            {
                c.Cli.ConfigDirMode = _cfgPortable.Checked ? CliConfigDirMode.Portable : CliConfigDirMode.UserProfile;
                c.Cli.BatMode = _modeGateway.Checked ? BatMode.Gateway : BatMode.Direct;
            });
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private void ApplyCommand()
    {
        var start = _startTiles.Controls.OfType<OptionButton>().FirstOrDefault(t => t.Checked)?.Tag as string;
        try
        {
            System.Windows.Forms.Cursor.Current = Cursors.WaitCursor;
            _core.Store.Update(c =>
            {
                c.Cli.CommandOn = _cmdOn.Checked;
                c.Cli.OpensWith = start ?? c.Cli.OpensWith;
                c.Cli.CommandModel = _cmdModel.Text.Trim();
                c.Cli.CommandArgs = _cmdArgs.Text.Trim();
                c.Cli.CommandSkipPermissions = _cmdSkipPermissions.Checked;
            });
            var message = _core.Cli.ApplyClaudeCommand();
            SetStatus(_cmdStatus, message + "\nOpen a new terminal window to use it (Windows Terminal: close and reopen the app).", Tone.Success);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
        RefreshView();
    }

    private void ToggleExplorerMenu()
    {
        try
        {
            if (ExplorerIntegration.IsMenuInstalled())
            {
                ExplorerIntegration.UninstallMenu();
                SetStatus(_anywhereStatus, "Removed \"Open Claude Code here\" from the Explorer menu.", Tone.Success);
            }
            else
            {
                ExplorerIntegration.InstallMenu(Environment.ProcessPath!, _core.Paths.Root);
                SetStatus(_anywhereStatus, "Added: right-click a folder (or empty space in a folder) > Open Claude Code here.", Tone.Success);
            }
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
        RefreshView();
    }

    private void GenerateBats()
    {
        var chosen = Chosen();
        if (chosen.Count == 0) { Ui.Error(FindForm(), "Check at least one provider."); return; }
        var mode = _core.Store.Config.Cli.BatMode;
        if (mode == BatMode.Direct && !Ui.Confirm(FindForm(), "In direct mode API keys are written into the .bat files in plain text. Continue?")) return;
        try
        {
            Directory.CreateDirectory(_core.Paths.LaunchersDir);
            List<string> paths;
            if (chosen.Count == 1)
            {
                using var save = new SaveFileDialog
                {
                    Title = "Save Claude Code launcher",
                    FileName = $"claude-{chosen[0].Id}.bat",
                    InitialDirectory = _core.Paths.LaunchersDir,
                    Filter = "Batch file (*.bat)|*.bat",
                    OverwritePrompt = true,
                };
                if (save.ShowDialog(FindForm()) != DialogResult.OK) return;
                paths = new List<string> { _core.Cli.GenerateBat(chosen[0], mode, save.FileName) };
            }
            else
            {
                using var folder = new FolderBrowserDialog
                {
                    Description = "Folder for the Claude Code launchers",
                    InitialDirectory = _core.Paths.LaunchersDir,
                    UseDescriptionForTitle = true,
                };
                if (folder.ShowDialog(FindForm()) != DialogResult.OK) return;
                paths = chosen.Select(p => _core.Cli.GenerateBat(p, mode, Path.Combine(folder.SelectedPath, $"claude-{p.Id}.bat"))).ToList();
            }
            SetStatus(_launchStatus, "Created:\n" + string.Join("\n", paths), Tone.Success);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private void GenerateActive()
    {
        try
        {
            Directory.CreateDirectory(_core.Paths.LaunchersDir);
            using var save = new SaveFileDialog
            {
                Title = "Save the 'active provider' launcher",
                FileName = "claude-active.bat",
                InitialDirectory = _core.Paths.LaunchersDir,
                Filter = "Batch file (*.bat)|*.bat",
                OverwritePrompt = true,
            };
            if (save.ShowDialog(FindForm()) != DialogResult.OK) return;
            var path = _core.Cli.GenerateActiveBat(save.FileName);
            SetStatus(_launchStatus, $"Created: {path}\nIt runs Claude Code on whichever provider is active in the tray " +
                                     "(switches take effect on the next request).", Tone.Success);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private void TogglePath()
    {
        try
        {
            System.Windows.Forms.Cursor.Current = Cursors.WaitCursor;
            var on = _core.Cli.LaunchersOnUserPath();
            if (!on && !File.Exists(_core.Cli.ActiveBatPath)) _core.Cli.GenerateActiveBat();
            _core.Cli.SetLaunchersOnUserPath(!on);
            SetStatus(_launchStatus, !on
                ? "Added to your user PATH. Open a new terminal and run claude-active (or claude-<provider>)."
                : "Removed from your user PATH.", Tone.Success);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
        RefreshView();
    }

    private void OpenLaunchersFolder()
    {
        try { Ui.OpenFolder(_core.Paths.LaunchersDir); }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private void OpenTerminal(bool runClaude)
    {
        var p = Chosen().FirstOrDefault() ?? _core.ActiveProvider;
        if (p is null) { Ui.Error(FindForm(), "No provider. Add one on the Providers page."); return; }
        try
        {
            _core.Cli.OpenTerminal(p, runClaude).Dispose();
            SetStatus(_launchStatus, runClaude ? $"Claude Code opened in a new terminal on {p.Name}." : $"Terminal opened for {p.Name}.", Tone.Success);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private void WriteEnv()
    {
        var p = Chosen().FirstOrDefault();
        if (p is null) { Ui.Error(FindForm(), "Check a provider under Launchers first."); return; }
        var mode = _core.Store.Config.Cli.BatMode;
        try
        {
            if (_envUser.Checked)
            {
                if (!Ui.Confirm(FindForm(), $"Write the variables for '{p.Name}' permanently into the Windows user environment?" +
                                            (mode == BatMode.Direct ? "\nThe key will be stored in the registry in plain text." : ""))) return;
                System.Windows.Forms.Cursor.Current = Cursors.WaitCursor;
                var names = _core.Cli.WriteUserEnvironment(p, mode);
                SetStatus(_advStatus, $"Written: {string.Join(", ", names)}. Applies to newly opened terminals.", Tone.Success);
            }
            else
            {
                _core.Cli.WriteSettingsEnv(p, mode, _core.Cli.CliSettingsFile);
                SetStatus(_advStatus, $"Written: {_core.Cli.CliSettingsFile}", Tone.Success);
            }
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
        RefreshView();
    }

    private void ClearEnv()
    {
        try
        {
            if (_envUser.Checked)
            {
                System.Windows.Forms.Cursor.Current = Cursors.WaitCursor;
                var removed = _core.Cli.ClearUserEnvironment();
                SetStatus(_advStatus, removed.Count == 0 ? "No variables written by ModelHop." : "Removed: " + string.Join(", ", removed), Tone.Success);
            }
            else
            {
                _core.Cli.ClearSettingsEnv(_core.Cli.CliSettingsFile);
                SetStatus(_advStatus, "Provider variables removed from the settings.json env block.", Tone.Success);
            }
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
        RefreshView();
    }

    private void PickExe()
    {
        using var dlg = new OpenFileDialog { Filter = "claude.exe|claude.exe|Programs|*.exe", Title = "Select claude.exe" };
        if (dlg.ShowDialog(FindForm()) != DialogResult.OK) return;
        UseClaudeExe(dlg.FileName);
    }

    private void ResetExe() => UseClaudeExe("");

    /// <summary>Saves the claude.exe override ("" = auto-detect) and rewrites the files that point at it.</summary>
    private void UseClaudeExe(string path)
    {
        try
        {
            _core.Store.Update(c => c.Cli.ClaudeExeOverride = path);
            _core.Cli.UpdateClaudeExePointer();
            var problems = _core.Cli.RefreshGeneratedFiles();
            if (problems.Count > 0) SetStatus(_advStatus, string.Join("\n", problems), Tone.Danger);
        }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
        RefreshView();
    }

    // ================================================================== layout helpers

    /// <summary>
    /// Registers a control whose width follows the card: Fill = exactly the inner card width,
    /// otherwise the inner width is its maximum (labels and button rows wrap instead of being clipped).
    /// </summary>
    private T Fluid<T>(T control, bool fill = false) where T : Control
    {
        _fluid.Add((control, fill));
        return control;
    }

    /// <summary>Sizes the fluid controls to the card width PageHost uses (window width, capped at 1100).</summary>
    private void ApplyWidths()
    {
        if (_cards.Count == 0) return;
        var inner = Math.Min(_page.ContentWidth, MaxCardWidth) - _cards[0].Padding.Horizontal;
        if (inner == _lastInner) return;
        _lastInner = inner;
        _page.SuspendLayout();
        foreach (var card in _cards) card.Content.SuspendLayout();
        try
        {
            foreach (var (control, fill) in _fluid)
            {
                var width = Math.Max(160, inner - control.Margin.Horizontal);
                if (fill) control.Width = width;
                else control.MaximumSize = new Size(width, 0);
            }
            FitTiles();
        }
        finally
        {
            foreach (var card in _cards) card.Content.ResumeLayout(true);
            _page.ResumeLayout(true);
        }
    }

    private void SetStatus(Label label, string text, Tone tone)
    {
        label.Text = text;
        label.ForeColor = ToneText(tone);
        label.Visible = text.Length > 0;
        if (label.Visible && _page.IsHandleCreated) _page.ScrollControlIntoView(label);
    }

    private static void SetBadge(Badge badge, string text, Tone tone)
    {
        badge.Text = text;
        if (badge.Tone != tone) badge.Tone = tone;
    }

    /// <summary>Runs one part of the refresh; a failing registry or file read must not break the rest of the page.</summary>
    private static void Safely(Action refresh)
    {
        try { refresh(); }
        catch (Exception) { /* the next refresh tries again */ }
    }

    /// <summary>Tone colour for text: slightly darker in light mode so green and amber stay readable on white.</summary>
    private static Color ToneText(Tone tone)
    {
        var color = Theme.ToneColor(tone);
        return Theme.Dark ? color : Theme.Mix(color, Color.Black, 0.2f);
    }

    private static Label StatusLabel()
    {
        var label = Kit.Label("");
        label.Visible = false;
        label.Margin = new Padding(0, 6, 0, 2);
        return label;
    }

    private Label Hint(string text, int indent = 0)
    {
        var label = Kit.Muted(text);
        label.Margin = new Padding(indent, 0, 0, 8);
        return Fluid(label);
    }

    /// <summary>Sub-section title inside a card, optionally with a state badge next to it.</summary>
    private static Control Heading(string text, Badge? badge = null, int top = 0)
    {
        var label = Kit.Strong(text);
        if (badge is null)
        {
            label.Margin = new Padding(0, top + 2, 0, 4);
            return label;
        }
        label.Margin = new Padding(0, 4, 8, 4);
        label.Anchor = AnchorStyles.Left; // centred vertically against the badge
        badge.Anchor = AnchorStyles.Left;
        var row = Row(label, badge);
        row.Margin = new Padding(0, top, 0, 2);
        return row;
    }

    private FlowLayoutPanel Buttons(params Control[] buttons)
    {
        var row = Row(buttons);
        row.Margin = new Padding(0, 2, 0, 6);
        return Fluid(row);
    }

    /// <summary>A radio group: the options share one container, each spans the card width.</summary>
    private FlowLayoutPanel Options(params OptionButton[] options)
    {
        foreach (var option in options) Fluid(option, fill: true);
        var stack = Stack(options);
        stack.Margin = new Padding(0, 0, 0, 8);
        return stack;
    }

    /// <summary>Kit.Row on the card surface (kit buttons and switches paint their corners with the parent colour).</summary>
    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = Kit.Row(controls);
        row.BackColor = Theme.Surface;
        return row;
    }

    private static FlowLayoutPanel Stack(params Control[] controls)
    {
        var stack = Kit.Stack(controls);
        stack.BackColor = Theme.Surface;
        return stack;
    }

    private static TableLayoutPanel FormGrid()
    {
        var grid = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            BackColor = Theme.Surface,
            Margin = new Padding(0, 0, 0, 4),
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, FieldWidth));
        return grid;
    }

    /// <summary>One grid row: a label (vertically centred on the field) and the field; a null label leaves the cell empty (hint rows).</summary>
    private static void AddRow(TableLayoutPanel grid, string? label, Control field)
    {
        var row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        if (label is not null)
        {
            grid.Controls.Add(new Label
            {
                Text = label,
                AutoSize = true,
                Font = Theme.Body,
                ForeColor = Theme.Mix(Theme.Text, Theme.Muted, 0.3f),
                BackColor = Color.Transparent,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 0, 16, 0),
            }, 0, row);
        }
        if (field is not Label)
        {
            field.Width = FieldWidth;
            field.Margin = new Padding(0, 4, 0, 4);
        }
        grid.Controls.Add(field, 1, row);
    }

    private static Label FormHint(string text)
    {
        var hint = Kit.Muted(text, FieldWidth);
        hint.Margin = new Padding(0, 0, 0, 6);
        return hint;
    }

    /// <summary>First opaque background up the parent chain (kit rows start out transparent).</summary>
    private static Color SolidBack(Control control)
    {
        for (var parent = control.Parent; parent is not null; parent = parent.Parent)
            if (parent.BackColor.A == 255) return parent.BackColor;
        return Theme.Surface;
    }

    // ================================================================== small themed controls

    /// <summary>
    /// Radio button drawn with the theme: a title and a short description, optionally as a bordered tile. A tile can have
    /// an icon in place of the radio dot; its border then shows the choice.
    /// </summary>
    private sealed class OptionButton : RadioButton, IThemed
    {
        private const TextFormatFlags Flags = TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix;
        private readonly bool _tile;
        private readonly string _description = "";
        private readonly string? _glyph;
        private bool _ready, _hover;
        private int _fittedWidth = -1;

        public OptionButton(string title, string description, bool tile, string? glyph = null)
        {
            _glyph = glyph;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            _tile = tile;
            _description = description;
            AutoSize = false;
            Font = tile ? Theme.Strong : Theme.Body;
            Cursor = Cursors.Hand;
            Margin = tile ? new Padding(0, 0, 0, 6) : new Padding(0, 0, 0, 2);
            Text = title;
            AccessibleDescription = description;
            _ready = true;
            Width = 480;
            FitHeight();
        }

        private float UiScale => DeviceDpi / 96f;
        private int Px(float value) => (int)Math.Round(value * UiScale);
        private int PadX => _tile ? Px(14) : Px(2);
        private int PadY => Px(_tile ? 9 : 5);
        private int Dot => Px(16);
        private int Icon => Px(32);
        private int TextLeft => _glyph is null ? PadX + Dot + Px(10) : PadX + Icon + Px(12);
        private int TextWidth => Math.Max(Px(80), Width - TextLeft - PadX - Px(4));

        /// <summary>Height of the title block (at least the radio dot) and of the description at the current width.</summary>
        private (int Title, int Description) Measure()
        {
            var title = TextRenderer.MeasureText(Text, Font, new Size(TextWidth, 0), Flags).Height;
            var description = _description.Length == 0 ? 0
                : TextRenderer.MeasureText(_description, Theme.Small, new Size(TextWidth, 0), Flags).Height;
            return (Math.Max(title, Dot), description);
        }

        private void FitHeight()
        {
            if (!_ready) return;
            _fittedWidth = Width;
            var (title, description) = Measure();
            var height = PadY * 2 + Math.Max(_glyph is null ? 0 : Icon, title + (description > 0 ? Px(1) + description : 0));
            if (height != Height) Height = height;
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (_ready && Width != _fittedWidth) FitHeight();
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            if (!_ready) return;
            FitHeight();
            Invalidate();
        }

        protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); Invalidate(); }
        protected override void OnMouseEnter(EventArgs eventargs) { _hover = true; Invalidate(); base.OnMouseEnter(eventargs); }
        protected override void OnMouseLeave(EventArgs eventargs) { _hover = false; Invalidate(); base.OnMouseLeave(eventargs); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var back = SolidBack(this);
            g.Clear(back);
            Theme.Smooth(g);
            var on = Checked;
            var hot = _hover && Enabled;

            if (_tile)
            {
                var fill = on ? Theme.Mix(back, Theme.Accent, Theme.Dark ? 0.14f : 0.06f) : hot ? Theme.SurfaceAlt : back;
                var border = on ? Theme.Accent : hot ? Theme.Mix(Theme.Border, Theme.Muted, 0.5f) : Theme.Border;
                using var path = Theme.RoundRect(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Px(8));
                using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);
                using (var pen = new Pen(border, on ? 1.5f : 1f)) g.DrawPath(pen, path);
            }

            // Radio dot, centred on the first title line.
            var (titleHeight, descriptionHeight) = Measure();
            var line = TextRenderer.MeasureText("Ag", Font).Height;
            float d = Dot;
            var ring = new RectangleF(PadX + 0.5f, PadY + Math.Max(0f, (line - d) / 2f) + 0.5f, d - 1, d - 1);
            if (_glyph is not null)
            {
                var box = new Rectangle(PadX, (Height - Icon) / 2, Icon, Icon);
                using (var brush = new SolidBrush(on ? Theme.Mix(back, Theme.Accent, Theme.Dark ? 0.28f : 0.14f) : Theme.SurfaceAlt))
                using (var shape = Theme.RoundRect(box, Px(8))) g.FillPath(brush, shape);
                using var icon = Theme.Icon(12.5f);
                TextRenderer.DrawText(g, _glyph, icon, box, on ? Theme.Accent : Theme.Mix(Theme.Text, Theme.Muted, 0.6f),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
            else if (on)
            {
                using var brush = new SolidBrush(Enabled ? Theme.Accent : Theme.Muted);
                g.FillEllipse(brush, ring);
                var inner = d * 0.4f;
                using var dot = new SolidBrush(Theme.OnAccent);
                g.FillEllipse(dot, ring.X + (ring.Width - inner) / 2f, ring.Y + (ring.Height - inner) / 2f, inner, inner);
            }
            else
            {
                using var brush = new SolidBrush(Theme.Dark ? Theme.SurfaceAlt : Theme.Surface);
                g.FillEllipse(brush, ring);
                using var pen = new Pen(hot ? Theme.Accent : Theme.Mix(Theme.Border, Theme.Muted, 0.45f), Math.Max(1f, 1.25f * UiScale));
                g.DrawEllipse(pen, ring);
            }

            var top = _glyph is null ? PadY : (Height - titleHeight - Px(1) - descriptionHeight) / 2;
            TextRenderer.DrawText(g, Text, Font, new Rectangle(TextLeft, top, TextWidth, titleHeight),
                Enabled ? Theme.Text : Theme.Muted, Flags);
            if (descriptionHeight > 0)
                TextRenderer.DrawText(g, _description, Theme.Small,
                    new Rectangle(TextLeft, top + titleHeight + Px(1), TextWidth, descriptionHeight), Theme.Muted, Flags);

            if (Focused && ShowFocusCues)
            {
                var inset = _tile ? 3.5f : 0.5f;
                using var pen = new Pen(Color.FromArgb(150, Theme.Accent), 1.5f);
                using var focus = Theme.RoundRect(new RectangleF(inset, inset, Width - inset * 2 - 1, Height - inset * 2 - 1), Px(6));
                g.DrawPath(pen, focus);
            }
        }
    }

    /// <summary>Check box drawn with the theme: an accent box with a check mark.</summary>
    private sealed class KitCheck : CheckBox, IThemed
    {
        private bool _ready, _hover;

        public KitCheck(string text)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            AutoSize = false;
            Font = Theme.Body;
            Cursor = Cursors.Hand;
            Margin = new Padding(0, 2, 16, 2);
            Text = text;
            _ready = true;
            Size = GetPreferredSize(Size.Empty);
        }

        private float UiScale => DeviceDpi / 96f;
        private int Px(float value) => (int)Math.Round(value * UiScale);

        public override Size GetPreferredSize(Size proposedSize)
        {
            var text = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            return new Size(Math.Max(Px(150), Px(16) + Px(10) + text.Width + Px(4)), Math.Max(Px(16), text.Height) + Px(10));
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            if (!_ready) return;
            Size = GetPreferredSize(Size.Empty);
            Invalidate();
        }

        protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); Invalidate(); }
        protected override void OnMouseEnter(EventArgs eventargs) { _hover = true; Invalidate(); base.OnMouseEnter(eventargs); }
        protected override void OnMouseLeave(EventArgs eventargs) { _hover = false; Invalidate(); base.OnMouseLeave(eventargs); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(SolidBack(this));
            Theme.Smooth(g);
            float d = Px(16);
            var box = new RectangleF(1.5f, (Height - d) / 2f, d - 1, d - 1);
            var hot = _hover && Enabled;
            using (var path = Theme.RoundRect(box, Px(4)))
            {
                if (Checked)
                {
                    using var fill = new SolidBrush(Enabled ? Theme.Accent : Theme.Muted);
                    g.FillPath(fill, path);
                    using var tick = new Pen(Theme.OnAccent, Math.Max(1.5f, 1.8f * UiScale))
                    {
                        StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round,
                    };
                    g.DrawLines(tick, new[]
                    {
                        new PointF(box.X + box.Width * 0.24f, box.Y + box.Height * 0.52f),
                        new PointF(box.X + box.Width * 0.42f, box.Y + box.Height * 0.70f),
                        new PointF(box.X + box.Width * 0.77f, box.Y + box.Height * 0.32f),
                    });
                }
                else
                {
                    using var fill = new SolidBrush(Theme.Dark ? Theme.SurfaceAlt : Theme.Surface);
                    g.FillPath(fill, path);
                    using var border = new Pen(hot ? Theme.Accent : Theme.Mix(Theme.Border, Theme.Muted, 0.45f), Math.Max(1f, UiScale));
                    g.DrawPath(border, path);
                }
            }

            var x = (int)box.Right + Px(10);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, Math.Max(0, Width - x), Height), Enabled ? Theme.Text : Theme.Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            if (Focused && ShowFocusCues)
            {
                using var pen = new Pen(Color.FromArgb(150, Theme.Accent), 1.5f);
                using var ring = Theme.RoundRect(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Px(5));
                g.DrawPath(pen, ring);
            }
        }
    }

    /// <summary>Thin divider that paints itself (Theme.Style would give a plain panel the card colour).</summary>
    private sealed class Rule : Control, IThemed
    {
        public Rule()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.UserPaint, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            Size = new Size(400, 1);
            Margin = new Padding(0, 10, 0, 12);
        }

        protected override void OnPaint(PaintEventArgs e) => e.Graphics.Clear(Theme.Border);
    }
}
