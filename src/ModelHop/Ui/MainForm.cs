using ModelHop.Core;
using ModelHop.Core.Gateway;

namespace ModelHop.Ui;

internal static class Tabs
{
    public const int Overview = 0, Providers = 1, Profiles = 2, Cli = 3, Privacy = 4, Traffic = 5, Security = 6, Rules = 7, Logs = 8;
}

/// <summary>Main window: sidebar navigation on the left, the selected page on the right.</summary>
internal sealed class MainForm : Form
{
    private readonly AppCore _core;
    private readonly Panel _content = new() { Dock = DockStyle.Fill };
    private readonly Panel _sidebar = new() { Dock = DockStyle.Left, Width = 240 };
    private readonly FlowLayoutPanel _nav = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(0, 6, 0, 0) };
    private readonly Dictionary<int, (UserControl Page, NavButton Nav)> _pages = new();
    private readonly Badge _gatewayBadge = new();
    private readonly Badge _vaultBadge = new() { Text = "Key vault unavailable", Tone = Tone.Danger };
    private readonly Label _activeName = new() { AutoSize = true, Font = Theme.Strong, Margin = new Padding(0, 0, 0, 0) };
    private readonly Label _activeModel = new() { AutoSize = true, Font = Theme.Small, MaximumSize = new Size(200, 0), Margin = new Padding(0, 1, 0, 0) };
    private int _current = -1;

    public MainForm(AppCore core)
    {
        _core = core;
        Text = "ModelHop";
        Icon = IconFactory.Create(Theme.Accent);
        Font = Theme.Body;
        BackColor = Theme.Window;
        ForeColor = Theme.Text;
        Size = new Size(1240, 840);
        MinimumSize = new Size(1000, 700); // nine sidebar items and the status block
        StartPosition = FormStartPosition.CenterScreen;

        BuildSidebar();
        _content.BackColor = Theme.Window;

        AddPage(Tabs.Overview, Theme.GlyphHome, "Home", new OverviewPage(core, ShowTab));
        AddPage(Tabs.Providers, Theme.GlyphProviders, "Providers", new ProvidersPage(core));
        AddPage(Tabs.Profiles, Theme.GlyphDesktop, "Desktop profiles", new ProfilesPage(core));
        AddPage(Tabs.Cli, Theme.GlyphCode, "Claude Code", new CliPage(core));
        AddPage(Tabs.Rules, Theme.GlyphRules, "Rules & plugins", new RulesPage(core));
        AddPage(Tabs.Traffic, Theme.GlyphTraffic, "Traffic & usage", new TrafficPage(core));
        AddPage(Tabs.Logs, Theme.GlyphLog, "Logs & health", new LogsPage(core));
        AddPage(Tabs.Privacy, Theme.GlyphPrivacy, "Privacy & updates", new PrivacyPage(core));
        AddPage(Tabs.Security, Theme.GlyphSettings, "Settings", new SecurityPage(core));

        Controls.Add(_content);
        Controls.Add(_sidebar);

        core.Store.Changed += OnCoreChanged;
        core.Vault.StateChanged += OnCoreChanged;
        core.Gateway.StateChanged += OnCoreChanged;
        core.ActiveProviderChanged += OnCoreChanged;
        core.HealthChanged += OnCoreChanged;
        HandleCreated += (_, _) => Theme.ApplyTitleBar(this);
        Shown += (_, _) => { if (_current < 0) ShowTab(Tabs.Overview); else RefreshCurrent(); };
        FormClosing += (_, e) =>
        {
            if (AllowClose || e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            Hide();
            HiddenToTray?.Invoke(this, EventArgs.Empty);
        };
        FormClosed += (_, _) =>
        {
            core.Store.Changed -= OnCoreChanged;
            core.Vault.StateChanged -= OnCoreChanged;
            core.Gateway.StateChanged -= OnCoreChanged;
            core.ActiveProviderChanged -= OnCoreChanged;
            core.HealthChanged -= OnCoreChanged;
        };
    }

    /// <summary>Set before Close() when the app exits; otherwise closing only hides the window.</summary>
    public bool AllowClose;

    /// <summary>Raised when the user closes the window and the app keeps running in the tray.</summary>
    public event EventHandler? HiddenToTray;

    private void BuildSidebar()
    {
        _sidebar.BackColor = Theme.Sidebar;
        _nav.BackColor = Theme.Sidebar;

        var brand = new BrandHeader { Dock = DockStyle.Top, Height = 78 };

        var status = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Height = 176,
            Padding = new Padding(20, 12, 12, 14),
            BackColor = Theme.Sidebar,
        };
        var caption = new Label { Text = "ACTIVE PROVIDER", AutoSize = true, Font = new Font(Theme.UiFamily, 7.75f, FontStyle.Bold), ForeColor = Theme.Muted, Margin = new Padding(0, 0, 0, 4) };
        _activeName.ForeColor = Theme.Text;
        _activeModel.ForeColor = Theme.Muted;
        status.Controls.AddRange(new Control[] { caption, _activeName, _activeModel, _gatewayBadge, _vaultBadge });
        _gatewayBadge.Margin = new Padding(0, 10, 0, 2);
        _vaultBadge.Margin = new Padding(0, 2, 0, 0);

        var line = new Panel { Dock = DockStyle.Right, Width = 1, BackColor = Theme.Border };

        _sidebar.Controls.Add(_nav);
        _sidebar.Controls.Add(status);
        _sidebar.Controls.Add(brand);
        _sidebar.Controls.Add(line);
    }

    private void AddPage(int index, string glyph, string title, UserControl page)
    {
        page.Dock = DockStyle.Fill;
        page.Visible = false;
        page.BackColor = Theme.Window;
        Theme.Style(page, Theme.Window);
        _content.Controls.Add(page);

        var nav = new NavButton(glyph, title) { Width = 218 };
        nav.Click += (_, _) => ShowTab(index);
        _nav.Controls.Add(nav);
        _pages[index] = (page, nav);
    }

    public void ShowTab(int index)
    {
        if (!_pages.ContainsKey(index)) index = _current < 0 ? Tabs.Overview : _current;
        if (_current != index)
        {
            if (_current >= 0) { _pages[_current].Page.Visible = false; _pages[_current].Nav.Selected = false; }
            _current = index;
            _pages[index].Page.Visible = true;
            _pages[index].Nav.Selected = true;
        }
        RefreshCurrent();
    }

    public void RefreshCurrent()
    {
        if (_current >= 0 && _pages[_current].Page is IPage page)
        {
            try { page.RefreshView(); }
            catch (Exception ex) { _activeModel.Text = "Refresh error: " + ex.Message; }
            Theme.Style(_pages[_current].Page, Theme.Window);
        }
        UpdateStatus();
    }

    private void OnCoreChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(new Action(() =>
        {
            if (Visible && WindowState != FormWindowState.Minimized) RefreshCurrent();
            else UpdateStatus();
        }));
    }

    private void UpdateStatus()
    {
        var active = _core.ActiveProvider;
        _activeName.Text = active?.Name ?? "None selected";
        _activeModel.Text = active is null ? "Add one on the Providers page"
            : active.Models.IsPassthrough ? "Claude models (passthrough)"
            : ModelMapper.SlotTarget(active, ModelTier.Opus);
        _gatewayBadge.Text = _core.Gateway.IsRunning ? $"Gateway on :{_core.Gateway.Port}" : "Gateway stopped";
        _gatewayBadge.Tone = _core.Gateway.IsRunning ? Tone.Success : Tone.Danger;
        _vaultBadge.Visible = !_core.Vault.IsOpen; // shown only when something is wrong
        if (active is not null && _core.Health(active.Id) is { IsProblem: true } h)
        {
            _activeModel.Text = $"⚠ {h.ShortLabel}";
            _activeModel.ForeColor = Theme.Danger;
        }
        else _activeModel.ForeColor = Theme.Muted;
    }

    /// <summary>Logo tile and app name at the top of the sidebar.</summary>
    private sealed class BrandHeader : Control, IThemed
    {
        public BrandHeader()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Theme.Sidebar);
            Theme.Smooth(g);
            using (var path = Theme.RoundRect(new RectangleF(20, 22, 34, 34), 9))
            using (var b = new SolidBrush(Theme.Accent))
                g.FillPath(b, path);
            using (var f = new Font(Theme.DisplayFamily, 13f, FontStyle.Bold))
                TextRenderer.DrawText(g, "M", f, new Rectangle(20, 22, 34, 34), Theme.OnAccent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, "ModelHop", Theme.Section, new Point(64, 22), Theme.Text);
            TextRenderer.DrawText(g, "Any model, one session", Theme.Small, new Point(65, 42), Theme.Muted);
        }
    }
}
