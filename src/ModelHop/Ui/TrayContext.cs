using System.Drawing.Drawing2D;
using ModelHop.Core;
using ModelHop.Core.Gateway;

namespace ModelHop.Ui;

/// <summary>The tray icon and its menu; owns the settings window.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private static readonly Color Ready = Color.FromArgb(204, 120, 92);
    private static readonly Color Off = Color.FromArgb(115, 115, 115);
    private static readonly Color Failing = Color.FromArgb(185, 28, 28);

    private readonly AppCore _core;
    private readonly SingleInstance _instance;
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu = new() { Font = Theme.Body, Renderer = new MenuRenderer() };
    private readonly Control _ui = new();
    private MainForm? _form;
    private DateTime _lastErrorAt = DateTime.MinValue;
    private DateTime _lastBalloonAt = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> _failureShown = new(); // provider and status -> when its message was shown
    private int _balloonTab = -1; // the page a click on the message opens
    private bool _exiting;
    private bool _hideHintShown;
    private readonly HotkeyWindow _hotkey = new();
    private bool _hotkeyWarned;

    public TrayContext(AppCore core, SingleInstance instance, bool background, string? startupCommand)
    {
        _core = core;
        _instance = instance;
        _ = _ui.Handle; // create the handle used to marshal events onto the UI thread

        _tray = new NotifyIcon { ContextMenuStrip = _menu, Visible = true };
        _menu.Opening += (_, _) => BuildMenu();
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };
        _tray.BalloonTipClicked += (_, _) => { if (_balloonTab >= 0) ShowWindow(_balloonTab); };
        BuildMenu();
        UpdateIcon();

        core.Gateway.StateChanged += (_, _) => OnUi(UpdateIcon);
        core.Vault.StateChanged += (_, _) => OnUi(UpdateIcon);
        core.Store.Changed += (_, _) => OnUi(UpdateIcon);
        core.ActiveProviderChanged += (_, _) => OnUi(() =>
        {
            UpdateIcon();
            var p = _core.ActiveProvider;
            if (p is not null) Balloon("Active provider", $"{p.Name}  ({ModelMapper.SlotTarget(p, ModelTier.Sonnet)})", ToolTipIcon.Info);
        });
        core.Traffic.EntryAdded += e =>
        {
            if (e.Status is 401 or 402 or 403 or 429 || e.Status >= 500) OnUi(() => OnFailure(e));
        };
        instance.CommandReceived += cmd => OnUi(() => HandleCommand(cmd));
        _hotkey.Pressed += OpenHere;
        core.Store.Changed += (_, _) => OnUi(ApplyHotkey);
        ApplyHotkey();
        OnUi(() => Startup(background, startupCommand));
    }

    private void OnUi(Action action)
    {
        if (_exiting || _ui.IsDisposed) return;
        try { _ui.BeginInvoke(action); } catch (InvalidOperationException) { /* shutting down */ }
    }

    private void Startup(bool background, string? command)
    {
        var cfg = _core.Store.Config;
        var keysLost = _core.ReplacedVault is not null && cfg.Providers.Count > 0;
        if (!background && (cfg.Ui.OpenWindowOnStart || cfg.Providers.Count == 0 || keysLost))
            ShowWindow(cfg.Providers.Count == 0 || keysLost ? Tabs.Providers : Tabs.Overview);
        if (keysLost)
            Balloon("Enter your API keys again", "The saved keys could not be opened on this PC, so the key vault starts empty. " +
                                                  "The old one was kept as a backup.", ToolTipIcon.Warning, force: true);
        if (cfg.Gateway.AutoStart && !_core.Gateway.IsRunning)
            Balloon("Gateway could not start", _core.Gateway.LastError ?? "", ToolTipIcon.Error, force: true, tab: Tabs.Logs);
        if (_core.Paths.HasClaudeApp && _core.DesktopUpdate() is { } newer)
            Balloon("Claude Desktop update available", $"Version {newer.Version} is installed on this PC and the portable copy is older. " +
                                                       "Click to open the Home page and update it.", ToolTipIcon.Info, tab: Tabs.Overview);
        if (command is not null) HandleCommand(command);
        UpdateIcon();
    }

    public void HandleCommand(string command)
    {
        if (_exiting) return;
        var (verb, arg) = command.IndexOf(':') is var i and > 0 ? (command[..i], command[(i + 1)..]) : (command, "");
        switch (verb.ToLowerInvariant())
        {
            case "show": ShowWindow(); break;
            case "exit": Exit(); break;
            case "opencode":
                try { _core.Cli.OpenClaudeHere(arg.Length > 0 ? arg.Trim('"') : null); }
                catch (Exception ex) { Ui.Error(null, ex); }
                break;
            case "switch":
                if (_core.Store.Config.FindProvider(arg) is { } p) _core.SetActiveProvider(p.Id);
                else Balloon("Provider not found", arg, ToolTipIcon.Warning, force: true);
                break;
            case "launch":
                if (_core.Store.Config.FindProfile(arg) is { } profile) Launch(profile);
                else Balloon("Profile not found", arg, ToolTipIcon.Warning, force: true);
                break;
        }
    }

    private void BuildMenu()
    {
        _menu.Items.Clear();
        var cfg = _core.Store.Config;
        var active = _core.ActiveProvider;

        _menu.Items.Add(new ToolStripMenuItem(active is null ? "No active provider" : $"Active: {active.Name}")
        {
            Enabled = false, Font = Ui.Bold,
        });
        if (active is not null && !active.Models.IsPassthrough)
            _menu.Items.Add(new ToolStripMenuItem(
                $"   opus → {ModelMapper.SlotTarget(active, ModelTier.Opus)}   sonnet → {ModelMapper.SlotTarget(active, ModelTier.Sonnet)}")
            { Enabled = false });
        _menu.Items.Add(new ToolStripMenuItem(_core.Gateway.IsRunning ? $"   Gateway {_core.Gateway.BaseUrl}" : "   Gateway stopped")
        { Enabled = false });
        if (active is not null)
        {
            var open = new ToolStripMenuItem($"Open Claude Code ({active.Name})") { Font = Ui.Bold };
            open.Click += (_, _) =>
            {
                try { if (_core.ActiveProvider is { } ap) _core.Cli.OpenTerminal(ap, runClaude: true); }
                catch (Exception ex) { Ui.Error(null, ex); }
            };
            _menu.Items.Add(open);
        }
        _menu.Items.Add(new ToolStripSeparator());

        foreach (var p in cfg.Providers)
        {
            var hasKey = !_core.Vault.IsOpen || _core.HasApiKey(p.Id);
            var item = new ToolStripMenuItem(p.Name + (hasKey ? "" : "  (no key)") +
                (_core.Health(p.Id) is { IsProblem: true } h ? $"  ⚠ {h.ShortLabel}" : ""))
            {
                Checked = active is not null && p.Id == active.Id,
            };
            var id = p.Id;
            item.Click += (_, _) => _core.SetActiveProvider(id);
            _menu.Items.Add(item);
        }
        if (cfg.Providers.Count == 0)
        {
            var add = new ToolStripMenuItem("Add provider…");
            add.Click += (_, _) => ShowWindow(Tabs.Providers);
            _menu.Items.Add(add);
        }
        _menu.Items.Add(new ToolStripSeparator());

        var desktop = new ToolStripMenuItem("Launch Claude Desktop");
        foreach (var profile in cfg.Profiles)
        {
            var running = _core.Desktop.IsRunning(profile);
            var item = new ToolStripMenuItem(profile.Name + (running ? "  (running)" : ""));
            var pid = profile.Id;
            item.Click += (_, _) => { if (_core.Store.Config.FindProfile(pid) is { } pr) Launch(pr); };
            desktop.DropDownItems.Add(item);
        }
        if (_core.DesktopUpdate() is { } newer)
        {
            desktop.DropDownItems.Add(new ToolStripSeparator());
            var update = new ToolStripMenuItem(_core.Paths.HasClaudeApp ? $"Update to {newer.Version}…" : $"Copy Claude Desktop {newer.Version}…");
            update.Click += (_, _) => UpdateDesktop();
            desktop.DropDownItems.Add(update);
        }
        _menu.Items.Add(desktop);

        var terminal = new ToolStripMenuItem("Claude Code terminal");
        foreach (var p in cfg.Providers)
        {
            var id = p.Id;
            var item = new ToolStripMenuItem(p.Name);
            item.Click += (_, _) =>
            {
                try { if (_core.Store.Config.FindProvider(id) is { } pr) _core.Cli.OpenTerminal(pr, runClaude: true); }
                catch (Exception ex) { Ui.Error(null, ex); }
            };
            terminal.DropDownItems.Add(item);
        }
        terminal.DropDownItems.Add(new ToolStripSeparator());
        var bats = new ToolStripMenuItem("Create .bat launchers (all providers)");
        bats.Click += (_, _) =>
        {
            try
            {
                var made = _core.Cli.GenerateAllBats(_core.Store.Config.Cli.BatMode);
                Balloon("Launchers created", $"{made.Count} files in {_core.Paths.LaunchersDir}", ToolTipIcon.Info, force: true);
            }
            catch (Exception ex) { Ui.Error(null, ex); }
        };
        terminal.DropDownItems.Add(bats);
        var folder = new ToolStripMenuItem("Open launchers folder");
        folder.Click += (_, _) => Ui.OpenFolder(_core.Paths.LaunchersDir);
        terminal.DropDownItems.Add(folder);
        var cmdSettings = new ToolStripMenuItem("\"claude\" command settings…");
        cmdSettings.Click += (_, _) => ShowWindow(Tabs.Cli);
        terminal.DropDownItems.Add(cmdSettings);
        terminal.Enabled = cfg.Providers.Count > 0;
        _menu.Items.Add(terminal);
        _menu.Items.Add(new ToolStripSeparator());

        var gw = new ToolStripMenuItem(_core.Gateway.IsRunning ? "Stop gateway" : "Start gateway");
        gw.Click += async (_, _) =>
        {
            if (_core.Gateway.IsRunning) await _core.Gateway.StopAsync();
            else if (!await _core.RestartGatewayAsync()) Ui.Error(null, _core.Gateway.LastError ?? "Could not start.");
        };
        _menu.Items.Add(gw);

        AddItem("Settings…", () => ShowWindow(Tabs.Overview));
        AddItem("Providers…", () => ShowWindow(Tabs.Providers));
        AddItem("Traffic and usage…", () => ShowWindow(Tabs.Traffic));
        AddItem("Logs and health…", () => ShowWindow(Tabs.Logs));
        _menu.Items.Add(new ToolStripSeparator());
        AddItem("Exit", Exit);
    }

    private void ApplyHotkey()
    {
        if (_exiting) return;
        if (!_core.Store.Config.Cli.OpenHereHotkey) { _hotkey.Unregister(); return; }
        if (_hotkey.Register() || _hotkeyWarned) return;
        _hotkeyWarned = true;
        Balloon("Ctrl+Alt+C is taken", "Another program uses Ctrl+Alt+C, so the 'open Claude Code here' hotkey is off.", ToolTipIcon.Warning, force: true);
    }

    private void OpenHere()
    {
        try { _core.Cli.OpenClaudeHere(ExplorerIntegration.ForegroundFolder()); }
        catch (Exception ex) { Ui.Error(null, ex); }
    }

    private void AddItem(string text, Action onClick)
    {
        var item = new ToolStripMenuItem(text);
        item.Click += (_, _) => onClick();
        _menu.Items.Add(item);
    }

    private void Launch(DesktopProfile profile)
    {
        try
        {
            if (DesktopActions.Launch(_core, profile, null) is not null)
                Balloon("Claude Desktop", $"Starting {profile.Name}…", ToolTipIcon.Info);
        }
        catch (Exception ex) { Ui.Error(null, ex); }
    }

    private void UpdateDesktop()
    {
        try
        {
            if (DesktopActions.Update(_core, null))
                Balloon("Claude Desktop updated", $"Version {ClaudeInstallation.PortableVersion(_core.Paths)} is in place. Start a profile to use it.",
                    ToolTipIcon.Info, force: true);
        }
        catch (Exception ex) { Ui.Error(null, ex); }
    }

    /// <summary>A failed request turns the icon red; the message comes once per provider and status in ten minutes.</summary>
    private void OnFailure(RequestLogEntry e)
    {
        _lastErrorAt = DateTime.Now;
        UpdateIcon();
        // A client that retries sends the same failure many times a minute; every one of them is in the log.
        var key = $"{e.ProviderId}:{e.Status}";
        if (_failureShown.TryGetValue(key, out var shown) && DateTime.Now - shown < TimeSpan.FromMinutes(10)) return;
        var reason = e.Error ?? "Request failed.";
        if (reason.Length > 150) reason = reason[..150] + "…";
        if (Balloon($"{e.ProviderName}: HTTP {e.Status}", reason + " Click for the log.", ToolTipIcon.Warning, tab: Tabs.Logs))
            _failureShown[key] = DateTime.Now;
    }

    private void UpdateIcon()
    {
        if (_exiting) return;
        var active = _core.ActiveProvider;
        var color = !_core.Gateway.IsRunning ? Off
            : !_core.Vault.IsOpen || DateTime.Now - _lastErrorAt < TimeSpan.FromMinutes(2) ? Failing
            : Ready;
        _tray.Icon = IconFactory.Create(color);
        var text = $"ModelHop - {active?.Name ?? "no provider"}" +
                   (!_core.Gateway.IsRunning ? " (gateway stopped)" : !_core.Vault.IsOpen ? " (key vault unavailable)" : "");
        _tray.Text = text.Length > 127 ? text[..127] : text;
    }

    /// <returns>False when the message was not shown: notifications are off, or another one came a moment ago.</returns>
    private bool Balloon(string title, string text, ToolTipIcon icon, bool force = false, int tab = -1)
    {
        if (_exiting) return false;
        if (!force && !_core.Store.Config.Ui.ShowNotifications) return false;
        if (!force && DateTime.Now - _lastBalloonAt < TimeSpan.FromSeconds(5)) return false;
        _lastBalloonAt = DateTime.Now;
        _balloonTab = tab;
        _tray.ShowBalloonTip(4000, title, string.IsNullOrEmpty(text) ? " " : (text.Length > 200 ? text[..200] : text), icon);
        return true;
    }

    private void ShowWindow(int tab = -1)
    {
        if (_form is null || _form.IsDisposed)
        {
            _form = new MainForm(_core);
            _form.HiddenToTray += (_, _) =>
            {
                if (_hideHintShown) return;
                _hideHintShown = true;
                Balloon("ModelHop is still running",
                    "It stays in the tray (^ next to the clock). Right-click the icon to switch provider, open Claude Code or launch Desktop.",
                    ToolTipIcon.Info, force: true);
            };
        }
        _form.Show();
        if (_form.WindowState == FormWindowState.Minimized) _form.WindowState = FormWindowState.Normal;
        _form.Activate();
        _form.ShowTab(tab);
    }

    private async void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        // Safety net, set before anything below can wait (a hung request, a window that will not close): never leave a
        // headless process behind, and let go of the exe file in time for a Setup that is waiting to replace it.
        _ = Task.Delay(4000).ContinueWith(_ =>
        {
            _ = Task.Delay(3000).ContinueWith(_ => System.Diagnostics.Process.GetCurrentProcess().Kill()); // exit handlers can hang too
            Environment.Exit(0);
        });
        _tray.Visible = false;
        if (_form is not null && !_form.IsDisposed)
        {
            _form.AllowClose = true;
            _form.Close();
        }
        // Close any open dialog so its modal loop ends.
        foreach (var form in Application.OpenForms.Cast<Form>().ToList())
            if (form != _form) form.Close();
        try { await _core.DisposeAsync(); } catch { /* exiting */ }
        _hotkey.Dispose();
        _instance.Dispose();
        _tray.Dispose();
        ExitThread();
    }

    /// <summary>Tray menu colours from the app theme; read on every paint, so a theme switch shows on the next open.</summary>
    private sealed class MenuColors : ProfessionalColorTable
    {
        public MenuColors() => UseSystemColors = false;

        public override Color ToolStripDropDownBackground => Theme.Surface;
        public override Color ImageMarginGradientBegin => Theme.Surface;
        public override Color ImageMarginGradientMiddle => Theme.Surface;
        public override Color ImageMarginGradientEnd => Theme.Surface;
        public override Color ImageMarginRevealedGradientBegin => Theme.Surface;
        public override Color ImageMarginRevealedGradientMiddle => Theme.Surface;
        public override Color ImageMarginRevealedGradientEnd => Theme.Surface;
        public override Color MenuBorder => Theme.Border;
        public override Color ToolStripBorder => Theme.Border;
        public override Color MenuItemBorder => Theme.SurfaceAlt;
        public override Color MenuItemSelected => Theme.SurfaceAlt;
        public override Color MenuItemSelectedGradientBegin => Theme.SurfaceAlt;
        public override Color MenuItemSelectedGradientEnd => Theme.SurfaceAlt;
        public override Color MenuItemPressedGradientBegin => Theme.SurfaceAlt;
        public override Color MenuItemPressedGradientMiddle => Theme.SurfaceAlt;
        public override Color MenuItemPressedGradientEnd => Theme.SurfaceAlt;
        public override Color CheckBackground => Theme.SurfaceAlt;
        public override Color CheckSelectedBackground => Theme.SurfaceAlt;
        public override Color CheckPressedBackground => Theme.SurfaceAlt;
        public override Color ButtonSelectedBorder => Theme.SurfaceAlt;
        public override Color SeparatorDark => Theme.Border;
        public override Color SeparatorLight => Theme.Surface;
    }

    /// <summary>Tray menu look: theme colours, rounded hover, accent check mark, muted status lines. Submenus use it too.</summary>
    private sealed class MenuRenderer : ToolStripProfessionalRenderer
    {
        public MenuRenderer() : base(new MenuColors()) { }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (e.Item is not { IsOnDropDown: true } item) { base.OnRenderMenuItemBackground(e); return; }
            if (!item.Selected || !item.Enabled) return;
            var g = e.Graphics;
            var smoothing = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Theme.RoundRect(new RectangleF(4f, 1f, item.Width - 8f, item.Height - 2f), 4f))
            using (var fill = new SolidBrush(Theme.SurfaceAlt))
                g.FillPath(fill, path);
            g.SmoothingMode = smoothing;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            if (e.Item is { Enabled: false })
            {
                // Disabled lines are status info: the bold "Active: …" line in text colour, the details muted.
                var color = e.TextFont is { Bold: true } ? Theme.Text : Theme.Muted;
                TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, color, e.TextFormat);
                return;
            }
            e.TextColor = Theme.Text;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item is { Enabled: false } ? Theme.Muted : Theme.Text;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            using var font = Theme.Icon(9f);
            TextRenderer.DrawText(e.Graphics, Theme.GlyphCheck, font, e.ImageRectangle, Theme.Accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            if (e.Vertical || e.Item is not { IsOnDropDown: true } item) { base.OnRenderSeparator(e); return; }
            var y = item.Height / 2;
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, 8, y, item.Width - 8, y);
        }
    }
}
