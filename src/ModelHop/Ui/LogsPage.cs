using System.Diagnostics;
using ModelHop.Core;

namespace ModelHop.Ui;

/// <summary>Logs and health: what works right now, and the app's log with every failed request in full.</summary>
internal sealed class LogsPage : UserControl, IPage
{
    private const int MaxLines = 500;

    private readonly AppCore _core;
    private readonly PageHost _page;
    private readonly ToolTip _tips = new();

    private readonly Badge _overall = new();
    private readonly KitButton _test;
    private readonly TableLayoutPanel _health = new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, BackColor = Theme.Surface, Margin = Padding.Empty,
    };
    private readonly List<(Label Name, Badge State, Label Detail)> _rows = new();

    private readonly ToggleSwitch _problemsOnly = new("Problems only") { Checked = true };
    private readonly Label _summary = Kit.Muted("");
    private readonly LogList _list = new();
    private readonly TextBox _detail = new()
    {
        Multiline = true, ReadOnly = true, WordWrap = true, ScrollBars = ScrollBars.Vertical, Height = 92, Font = Theme.Mono,
        BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 8, 0, 0), AccessibleName = "Selected log line",
    };
    private bool _stale = true; // lines were written since the list was filled
    private bool _kept;         // the "keep logs" setting the list was filled with
    private bool _reloadQueued;
    private bool _testing;

    public LogsPage(AppCore core)
    {
        _core = core;
        Dock = DockStyle.Fill;
        _page = Kit.Page(this, "Logs & health", "What is working right now, and what went wrong");

        // ---- Health ----
        _test = HeaderButton("Test providers", Theme.GlyphRefresh, async (_, _) => await TestProvidersAsync());
        _tips.SetToolTip(_test, "Sends one tiny request to every provider that has a key (a few tokens each)");
        _overall.Margin = new Padding(0, 3, 6, 0);
        _health.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
        _health.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        _health.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _page.Controls.Add(new Card("Health", "The gateway, the key vault, Claude Desktop and every provider", HeaderRow(_overall, _test))
            .Add(_health));

        // ---- Log ----
        var copy = HeaderButton("Copy", Theme.GlyphCopy, (_, _) => CopyLines());
        var open = HeaderButton("Open file", Theme.GlyphLink, (_, _) => OpenFile());
        var folder = HeaderButton("Log folder", Theme.GlyphFolder, (_, _) => Try(() => Ui.OpenFolder(_core.Paths.LogsDir)));
        var clear = HeaderButton("Clear", Theme.GlyphDelete, (_, _) => ClearLogs());
        _tips.SetToolTip(clear, "Delete all log files now");
        _tips.SetToolTip(copy, "Copy the lines shown below");
        _tips.SetToolTip(open, "Open today's log file in Notepad");
        _tips.SetToolTip(folder, "modelhop-*.log: this log. gateway-*.log: one line for every request.");
        _problemsOnly.Margin = new Padding(0, 1, 10, 0);
        _summary.Margin = new Padding(0, 0, 0, 6);
        var log = new Card("Log", "Newest first. Select a line to read all of it.", HeaderRow(_problemsOnly, copy, open, folder, clear))
            .Add(_summary, _list, _detail);
        _page.Controls.Add(log);

        _problemsOnly.CheckedChanged += (_, _) => ReloadLog();
        _list.SelectedIndexChanged += (_, _) => ShowSelected();
        log.Resize += (_, _) => Fit(log);
        Fit(log);
        _core.Log.Changed += OnLogChanged;
        RefreshView();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _core.Log.Changed -= OnLogChanged;
            _tips.Dispose();
        }
        base.Dispose(disposing);
    }

    public void RefreshView()
    {
        Safe(RefreshHealth);
        if (_stale || _kept != _core.Store.Config.Ui.KeepLogs) Safe(ReloadLog);
    }

    // ------------------------------------------------------------------ health

    private void RefreshHealth()
    {
        var cfg = _core.Store.Config;
        var gateway = _core.Gateway;
        var problems = 0;
        var row = 0;

        void Add(string name, string state, Tone tone, string detail)
        {
            if (tone is Tone.Danger or Tone.Warning) problems++;
            SetRow(row++, name, state, tone, detail);
        }

        if (gateway.IsRunning) Add("Gateway", "Running", Tone.Success, $"Listening on {gateway.BaseUrl}");
        else Add("Gateway", "Stopped", Tone.Danger, gateway.LastError is { Length: > 0 } error ? error : "Start it on the Home page or from the tray menu.");

        if (_core.Vault.IsOpen) Add("Key vault", "Ready", Tone.Success, "API keys are stored encrypted in the app folder.");
        else Add("Key vault", "Unavailable", Tone.Danger, _core.VaultError ?? Vault.UnavailableMessage);

        var portable = ClaudeInstallation.PortableVersion(_core.Paths);
        if (!_core.Paths.HasClaudeApp) Add("Claude Desktop", "Missing", Tone.Warning, "Not in the app folder yet. Copy it on the Home page.");
        else if (_core.DesktopUpdate() is { } newer)
            Add("Claude Desktop", "Update available", Tone.Warning,
                $"This copy is {portable}; {newer.Version} is installed on this PC. claude.ai can refuse an old version: update on the Home page.");
        else Add("Claude Desktop", "Up to date", Tone.Success, $"Version {portable}" +
                 (ClaudeInstallation.FindInstalled() is null ? ". Claude Desktop is not installed on this PC, so newer versions are not seen." : ""));

        var today = _core.Usage.Totals(1);
        foreach (var p in cfg.Providers)
        {
            var name = p.Id == cfg.ActiveProviderId ? p.Name + " (active)" : p.Name;
            var usage = today.TryGetValue(p.Id, out var counter) && counter.Requests > 0
                ? $" Today: {counter.Requests} request{(counter.Requests == 1 ? "" : "s")}, {counter.Errors} failed."
                : "";
            if (_core.Vault.IsOpen && !_core.HasApiKey(p.Id))
                Add(name, "No API key", Tone.Warning, "Enter its key on the Providers page." + usage);
            else if (_core.Health(p.Id) is not { } health)
                Add(name, "Not checked yet", Tone.Neutral, "Nothing has gone through it since ModelHop started." + usage);
            else
                Add(name, health.IsProblem ? Capital(health.ShortLabel) : "Working",
                    !health.IsProblem ? Tone.Success : health.State == AccountState.RateLimited ? Tone.Warning : Tone.Danger,
                    $"{health.Summary} ({When(health.CheckedAt)})." + (health.Balance is { Length: > 0 } balance ? $" Balance: {balance}." : "") + usage);
        }
        for (var i = row; i < _rows.Count; i++) _rows[i].Name.Visible = _rows[i].State.Visible = _rows[i].Detail.Visible = false;

        _overall.Text = problems == 0 ? "All good" : problems == 1 ? "1 thing needs attention" : $"{problems} things need attention";
        _overall.Tone = problems == 0 ? Tone.Success : Tone.Warning;
        _test.Enabled = !_testing && cfg.Providers.Count > 0;
    }

    private void SetRow(int index, string name, string state, Tone tone, string detail)
    {
        if (index == _rows.Count)
        {
            var added = (Name: Kit.Label("", Theme.Strong), State: new Badge(), Detail: Kit.Muted(""));
            added.Name.UseMnemonic = added.Detail.UseMnemonic = false; // provider names and error texts may contain '&'
            added.Name.AutoEllipsis = true;
            added.Name.MaximumSize = new Size(190, 22);
            added.Name.Margin = new Padding(0, 6, 8, 6);
            added.State.Margin = new Padding(0, 5, 8, 5);
            added.Detail.Margin = new Padding(0, 7, 0, 6);
            _health.RowCount = index + 1;
            _health.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _health.Controls.Add(added.Name, 0, index);
            _health.Controls.Add(added.State, 1, index);
            _health.Controls.Add(added.Detail, 2, index);
            _rows.Add(added);
            FitDetail(added.Detail);
        }
        var row = _rows[index];
        if (row.Name.Text != name) row.Name.Text = name;
        if (row.State.Text != state) row.State.Text = state;
        if (row.State.Tone != tone) row.State.Tone = tone;
        if (row.Detail.Text != detail) row.Detail.Text = detail;
        row.Name.Visible = row.State.Visible = row.Detail.Visible = true;
    }

    private async Task TestProvidersAsync()
    {
        if (_testing) return;
        _testing = true;
        _test.Enabled = false;
        _test.Text = "Testing…";
        try
        {
            foreach (var p in _core.Store.Config.Providers.ToList())
            {
                if (!_core.HasApiKey(p.Id)) continue;
                try { await _core.CheckAccountAsync(p.Id, testRequest: true); }
                catch (Exception ex) { _core.Log.Warn("account", $"{p.Name}: the test could not run: {ex.Message}"); }
            }
        }
        finally
        {
            _testing = false;
            if (!IsDisposed)
            {
                _test.Text = "Test providers";
                RefreshView();
            }
        }
    }

    // ------------------------------------------------------------------ log

    private void OnLogChanged()
    {
        _stale = true;
        if (_reloadQueued || !IsHandleCreated || IsDisposed) return;
        _reloadQueued = true; // a burst of lines fills the list once
        try
        {
            BeginInvoke(() =>
            {
                _reloadQueued = false;
                if (Visible) Safe(ReloadLog);
            });
        }
        catch (InvalidOperationException) { _reloadQueued = false; /* closing */ }
    }

    private void ReloadLog()
    {
        _stale = false;
        _kept = _core.Store.Config.Ui.KeepLogs;
        var lines = _core.Log.Tail(MaxLines, _problemsOnly.Checked, _kept ? null : DateTime.Now - AppLog.KeepFor);
        lines.Reverse();
        var selected = _list.SelectedItem;
        _list.BeginUpdate();
        _list.Items.Clear();
        _list.Items.AddRange(lines.Cast<object>().ToArray());
        if (selected is not null) _list.SelectedItem = selected;
        if (_list.SelectedIndex < 0 && _list.Items.Count > 0) _list.SelectedIndex = 0; // the newest line, in full below
        _list.EndUpdate();
        var span = _kept ? "7 days" : "24 hours";
        _summary.Text = lines.Count > 0 ? $"{lines.Count} line{(lines.Count == 1 ? "" : "s")} from the last {span}." +
                                          (_kept ? "" : " Older ones are deleted; Settings can keep them.")
            : _problemsOnly.Checked ? $"No problems in the last {span}. Turn off \"Problems only\" to see everything the app did."
            : "Nothing logged yet.";
        ShowSelected();
    }

    private void ShowSelected()
    {
        var text = _list.SelectedItem is string line
            ? (line.Length > 26 && AppLog.LevelOf(line).Length > 0 ? $"{line[..19]}  {AppLog.LevelOf(line)}{Environment.NewLine}{line[26..]}" : line)
            : "";
        if (_detail.Text != text) _detail.Text = text;
    }

    private void CopyLines()
    {
        if (_list.Items.Count == 0) return;
        Try(() => Clipboard.SetText(string.Join(Environment.NewLine, _list.Items.Cast<string>())));
    }

    private void ClearLogs()
    {
        if (Ui.Confirm(FindForm(), "Delete all log files now?\n\nThis log and the log of every request are deleted. Usage totals stay."))
            Try(_core.Log.Clear);
    }

    private void OpenFile()
    {
        var file = _core.Log.TodayFile;
        Try(() =>
        {
            if (File.Exists(file)) Process.Start("notepad.exe", $"\"{file}\"");
            else Ui.OpenFolder(_core.Paths.LogsDir);
        });
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The list, the details box and the wrapped texts follow the card width.</summary>
    private void Fit(Card card)
    {
        var inner = Math.Max(320, card.Width - card.Padding.Horizontal);
        if (_list.Width != inner) _list.Width = inner;
        if (_detail.Width != inner) _detail.Width = inner;
        _summary.MaximumSize = new Size(inner, 0);
        foreach (var row in _rows) FitDetail(row.Detail);
    }

    private void FitDetail(Label detail) =>
        detail.MaximumSize = new Size(Math.Max(200, Math.Min(_page.ContentWidth, 1100) - 40 - 350), 0);

    /// <summary>For refreshes: they must not throw, and must not write to the log they are showing. The next one tries again.</summary>
    private static void Safe(Action refresh)
    {
        try { refresh(); }
        catch { /* see above */ }
    }

    /// <summary>For buttons: the person sees what went wrong.</summary>
    private void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static string When(DateTime time) =>
        time.Date == DateTime.Today ? $"at {time:HH:mm}" : $"on {time:MMM d} at {time:HH:mm}";

    private static KitButton HeaderButton(string text, string glyph, EventHandler onClick)
    {
        var button = Kit.Button(text, onClick, ButtonKind.Ghost, glyph);
        button.AutoSize = false;
        button.Size = new Size(button.GetPreferredSize(Size.Empty).Width, 28);
        button.Margin = new Padding(2, 0, 0, 0);
        return button;
    }

    private static FlowLayoutPanel HeaderRow(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, FlowDirection = FlowDirection.LeftToRight,
            Margin = Padding.Empty, Padding = Padding.Empty, BackColor = Theme.Surface,
        };
        row.Controls.AddRange(controls);
        return row;
    }

    /// <summary>Log lines: time, level in its colour, then the message cut to the width. The details box shows the rest.</summary>
    private sealed class LogList : ListBox, IThemed
    {
        public LogList()
        {
            DrawMode = DrawMode.OwnerDrawFixed;
            ItemHeight = 26;
            IntegralHeight = false;
            Height = 12 * 26 + 2;
            BorderStyle = BorderStyle.None;
            Font = Theme.Body;
            BackColor = Theme.Surface;
            ForeColor = Theme.Text;
            Margin = Padding.Empty;
            AccessibleName = "Log lines";
            HandleCreated += (_, _) => Theme.DarkScrollbars(this);
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= Items.Count) return;
            var line = (string)Items[e.Index];
            var level = AppLog.LevelOf(line);
            var g = e.Graphics;
            var bounds = e.Bounds;
            using (var back = new SolidBrush(e.State.HasFlag(DrawItemState.Selected) ? Theme.SurfaceAlt : Theme.Surface))
                g.FillRectangle(back, bounds);
            using (var rule = new Pen(Theme.Mix(Theme.Surface, Theme.Border, 0.6f)))
                g.DrawLine(rule, bounds.Left, bounds.Bottom - 1, bounds.Right, bounds.Bottom - 1);
            if (level.Length == 0) // not one of ours: show it as it is
            {
                Draw(line, Theme.Body, Theme.Text, bounds.Left + 8, bounds.Width - 12);
                return;
            }
            var today = line.StartsWith(DateTime.Today.ToString("yyyy-MM-dd"), StringComparison.Ordinal);
            // Measured, not fixed: on a scaled display the date and time did not fit and were cut to "12-29 ...".
            var time = Math.Max(92, TextRenderer.MeasureText(g, "00-00 00:00", Theme.Mono).Width);
            Draw(today ? line[11..19] : line[5..16], Theme.Mono, Theme.Muted, bounds.Left + 8, time);
            Draw(level, Theme.Small, level == "ERROR" ? Theme.Danger : level == "WARN" ? Theme.Warning : Theme.Muted, bounds.Left + time + 12, 62);
            Draw(line[26..], Theme.Body, Theme.Text, bounds.Left + time + 76, bounds.Width - time - 84);

            void Draw(string text, Font font, Color color, int x, int width) =>
                TextRenderer.DrawText(g, text, font, new Rectangle(x, bounds.Top, Math.Max(0, width), bounds.Height), color,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }
    }
}
