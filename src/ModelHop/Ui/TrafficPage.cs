using System.Globalization;
using ModelHop.Core;
using ModelHop.Core.Gateway;

namespace ModelHop.Ui;

/// <summary>
/// Traffic and usage: totals per provider for a chosen period, and a live list of the requests that pass
/// through the local gateway.
/// </summary>
internal sealed class TrafficPage : UserControl, IPage
{
    private const int MaxRows = 300;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly int BodyHeight = Theme.Body.Height;
    private static readonly int SmallHeight = Theme.Small.Height;
    private static readonly int StrongHeight = Theme.Strong.Height;

    // Usage periods: segment label, card badge, phrase used in sentences, days passed to UsageTracker.Totals.
    private static readonly string[] RangeNames = { "Today", "7 days", "30 days" };
    private static readonly string[] RangeTitles = { "Today", "Last 7 days", "Last 30 days" };
    private static readonly string[] RangePhrases = { "today", "in the last 7 days", "in the last 30 days" };
    private static readonly int[] RangeDays = { 1, 7, 30 };

    private readonly AppCore _core;
    private readonly ToolTip _tips = Tips.Create();
    private readonly RangeSwitch _range = new(RangeNames);
    private readonly StatTile _requests = new("Requests");
    private readonly StatTile _input = new("Input tokens");
    private readonly StatTile _output = new("Output tokens");
    private readonly StatTile _errors = new("Errors");
    private readonly Badge _period = new(RangeTitles[0]);
    private readonly ProviderTable _providers = new();
    private readonly Badge _live = new("Live", Tone.Success);
    private readonly RequestList _list = new();
    private readonly ToggleSwitch _bodies = new("Save request and response bodies");
    private readonly Badge _bodiesOn = new("Saving to disk", Tone.Warning);
    private bool _loading;

    public TrafficPage(AppCore core)
    {
        _core = core;
        Dock = DockStyle.Fill;
        BackColor = Theme.Window;

        // PageHost (a FlowLayoutPanel) leaves its own top and bottom padding out of the scroll range, which would hide
        // the end of this long page. The same spacing as margins on the first and last block is always reachable.
        var page = new PageHost();
        var (gapTop, gapBottom) = (page.Padding.Top, page.Padding.Bottom);
        page.Padding = new Padding(page.Padding.Left, 0, page.Padding.Right, 0);

        var header = BuildHeader();
        header.Margin = new Padding(0, gapTop, 0, 18);
        page.Controls.Add(header);
        page.Controls.Add(TileRow(TileCard(_requests), TileCard(_input), TileCard(_output), TileCard(_errors)));

        _period.Margin = new Padding(0, 1, 0, 0);
        var byProvider = new Card("By provider", null, _period).Add(_providers);
        FitToCard(byProvider, _providers);
        page.Controls.Add(byProvider);

        var live = new Card("Live requests", $"Newest first, up to {MaxRows}. Every request is also written to the daily log.",
            BuildLiveActions()).Add(_list);
        FitToCard(live, _list);
        page.Controls.Add(live);

        _bodiesOn.Visible = false;
        _bodiesOn.Margin = new Padding(12, 6, 0, 6);
        var bodiesRow = Kit.Row(_bodies, _bodiesOn);
        bodiesRow.BackColor = Theme.Surface; // the switch paints its corners in its parent's colour
        var advanced = new Card("Advanced").Add(
            bodiesRow,
            Kit.Muted("For debugging. Writes full prompts, code and replies to the log folder.", 560));
        advanced.Margin = new Padding(0, 0, 0, advanced.Margin.Bottom + gapBottom);
        page.Controls.Add(advanced);

        Controls.Add(page);

        _range.SelectedIndexChanged += (_, _) => UpdateUsage();
        _bodies.CheckedChanged += (_, _) => OnBodiesChanged();
        _core.Traffic.EntryAdded += OnEntry;
        Disposed += (_, _) =>
        {
            _core.Traffic.EntryAdded -= OnEntry;
            _tips.Dispose();
        };
    }

    public void RefreshView()
    {
        try
        {
            var logBodies = _core.Store.Config.Gateway.LogBodies;
            if (_bodies.Checked != logBodies)
            {
                _loading = true;
                try { _bodies.Checked = logBodies; }
                finally { _loading = false; }
            }
            _bodiesOn.Visible = logBodies;
            UpdateGatewayState();
            _list.SetEntries(_core.Traffic.Snapshot().Take(MaxRows));
            UpdateUsage();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("TrafficPage.RefreshView: " + ex);
        }
    }

    // ---------------------------------------------------------------- layout

    /// <summary>Page title and subtitle on the left, the usage period on the right.</summary>
    private Control BuildHeader()
    {
        var header = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 2,
            BackColor = Theme.Window,
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.Controls.Add(new Label
        {
            Text = "Traffic & usage", UseMnemonic = false, AutoSize = true, Font = Theme.Title, ForeColor = Theme.Text,
            BackColor = Theme.Window, Margin = new Padding(0, 0, 0, 2),
        }, 0, 0);
        header.Controls.Add(new Label
        {
            Text = "Gateway requests and token usage per provider.", UseMnemonic = false, AutoSize = true, Font = Theme.Body,
            ForeColor = Theme.Muted, BackColor = Theme.Window, Margin = Padding.Empty,
        }, 0, 1);
        _range.Anchor = AnchorStyles.Right;
        _range.Margin = new Padding(16, 0, 0, 0);
        header.Controls.Add(_range, 1, 0);
        header.SetRowSpan(_range, 2);
        return header;
    }

    /// <summary>Live badge, Log folder and Clear at the right of the "Live requests" title.</summary>
    private Control BuildLiveActions()
    {
        var folder = HeaderButton("Log folder", Theme.GlyphFolder, (_, _) => OpenLogFolder());
        var clear = HeaderButton("Clear", Theme.GlyphDelete, (_, _) => ClearList());
        _tips.SetToolTip(folder, "Open the folder with the daily request logs");
        _tips.SetToolTip(clear, "Empty this list. The log files are kept.");
        _live.Margin = new Padding(0, 3, 6, 0);
        var row = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Theme.Surface,
        };
        row.Controls.AddRange(new Control[] { _live, folder, clear });
        return row;
    }

    private static KitButton HeaderButton(string text, string glyph, EventHandler onClick)
    {
        var button = Kit.Button(text, onClick, ButtonKind.Ghost, glyph);
        button.AutoSize = false;
        button.Size = new Size(button.GetPreferredSize(Size.Empty).Width, 28);
        button.Margin = new Padding(2, 0, 0, 0);
        return button;
    }

    /// <summary>Equal-width tiles with even 16 px gaps; PageHost stretches the row to the page width.</summary>
    private static TableLayoutPanel TileRow(params Control[] cells)
    {
        var row = new TableLayoutPanel
        {
            ColumnCount = cells.Length * 2 - 1,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Window,
            Margin = new Padding(0, 0, 0, 16),
        };
        for (var i = 0; i < cells.Length; i++)
        {
            if (i > 0) row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 16));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / cells.Length));
            cells[i].Dock = DockStyle.Fill;
            cells[i].Margin = Padding.Empty;
            row.Controls.Add(cells[i], i * 2, 0);
        }
        return row;
    }

    private static Card TileCard(StatTile tile)
    {
        var card = new Card { Padding = new Padding(18, 14, 18, 12) };
        tile.Margin = Padding.Empty;
        card.Add(tile);
        FitToCard(card, tile);
        return card;
    }

    /// <summary>Keeps <paramref name="child"/> as wide as the inside of <paramref name="card"/>; cards stretch with the page.</summary>
    private static void FitToCard(Card card, Control child)
    {
        void Fit()
        {
            var width = Math.Max(80, card.Width - card.Padding.Horizontal);
            if (child.Width != width) child.Width = width;
        }
        card.Resize += (_, _) => Fit();
        card.PaddingChanged += (_, _) => Fit();
    }

    // ---------------------------------------------------------------- data

    private void UpdateGatewayState()
    {
        var running = _core.Gateway.IsRunning;
        _live.Text = running ? "Live" : "Gateway stopped";
        _live.Tone = running ? Tone.Success : Tone.Warning;
        _tips.SetToolTip(_live, running
            ? $"New requests appear as they happen ({_core.Gateway.BaseUrl})"
            : "Nothing new arrives while the gateway is stopped. Start it in Settings.");
        _list.SetGatewayRunning(running);
    }

    /// <summary>Stat tiles and the provider table for the selected period.</summary>
    private void UpdateUsage()
    {
        var index = Math.Clamp(_range.SelectedIndex, 0, RangeDays.Length - 1);
        var period = RangePhrases[index];
        var config = _core.Store.Config;
        var rows = _core.Usage.Totals(RangeDays[index])
            .Select(kv =>
            {
                var provider = config.FindProvider(kv.Key);
                return new ProviderRow(kv.Key, provider?.Name ?? kv.Key, provider is null, kv.Value);
            })
            .OrderByDescending(r => r.Usage.Requests)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        long requests = 0, input = 0, output = 0, errors = 0;
        foreach (var r in rows)
        {
            requests += r.Usage.Requests;
            input += r.Usage.InputTokens;
            output += r.Usage.OutputTokens;
            errors += r.Usage.Errors;
        }

        _period.Text = RangeTitles[index];
        _requests.Value = FormatCount(requests);
        _input.Value = FormatCompact(input);
        _output.Value = FormatCompact(output);
        _errors.Value = FormatCount(errors);
        _errors.Tone = errors > 0 ? Tone.Danger : Tone.Neutral;
        _errors.Caption = errors > 0 ? "Errors · " + Percent(errors, requests) : "Errors";
        _tips.SetToolTip(_requests, $"{requests.ToString("N0", Inv)} {Plural(requests, "request")} {period}");
        _tips.SetToolTip(_input, $"{input.ToString("N0", Inv)} input tokens {period}");
        _tips.SetToolTip(_output, $"{output.ToString("N0", Inv)} output tokens {period}");
        _tips.SetToolTip(_errors, errors == 0
            ? $"No failed requests {period}"
            : $"{errors.ToString("N0", Inv)} failed {Plural(errors, "request")} {period} (HTTP 4xx/5xx, timeouts, cancelled)");
        _providers.SetRows(rows, period);
    }

    /// <summary>Called on a gateway thread for every finished request.</summary>
    private void OnEntry(RequestLogEntry e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                _list.AddNewest(e, MaxRows);
                UpdateUsage();
            }));
        }
        catch (InvalidOperationException) { /* the window closed while the request finished */ }
    }

    private void OnBodiesChanged()
    {
        _bodiesOn.Visible = _bodies.Checked;
        if (_loading) return;
        var on = _bodies.Checked;
        try
        {
            _core.Store.Update(c => c.Gateway.LogBodies = on);
        }
        catch (Exception ex)
        {
            Ui.Error(FindForm(), ex);
            _loading = true;
            try { _bodies.Checked = _core.Store.Config.Gateway.LogBodies; }
            finally { _loading = false; }
            _bodiesOn.Visible = _bodies.Checked;
        }
    }

    private void OpenLogFolder()
    {
        try { Ui.OpenFolder(_core.Paths.LogsDir); }
        catch (Exception ex) { Ui.Error(FindForm(), ex); }
    }

    private void ClearList()
    {
        _core.Traffic.Clear();
        _list.ClearRows();
    }

    // ---------------------------------------------------------------- formatting (English UI: invariant culture)

    private static string FormatCount(long n) => n < 100_000 ? n.ToString("N0", Inv) : FormatCompact(n);

    private static string FormatCompact(long n) => n switch
    {
        >= 1_000_000_000 => (n / 1_000_000_000.0).ToString("0.0", Inv) + "B",
        >= 1_000_000 => (n / 1_000_000.0).ToString("0.0", Inv) + "M",
        >= 1_000 => (n / 1_000.0).ToString("0.0", Inv) + "K",
        _ => n.ToString(Inv),
    };

    private static string FormatDuration(long ms) => ms switch
    {
        < 1_000 => ms.ToString(Inv) + " ms",
        < 60_000 => (ms / 1_000.0).ToString("0.0", Inv) + " s",
        _ => (ms / 60_000.0).ToString("0.0", Inv) + " min",
    };

    private static string Percent(long part, long total)
    {
        if (total <= 0) return "0%";
        var p = part * 100.0 / total;
        return p is > 0 and < 0.1 ? "<0.1%" : p.ToString(p >= 10 ? "0" : "0.#", Inv) + "%";
    }

    private static string Plural(long n, string word) => n == 1 ? word : word + "s";

    private static string OneLine(string text) => text.Replace("\r", " ").Replace("\n", " ").Trim();

    private static bool IsActiveRoute(RequestLogEntry e) => string.Equals(e.Route, "active", StringComparison.OrdinalIgnoreCase);

    private static string ModelText(RequestLogEntry e)
    {
        var requested = string.IsNullOrEmpty(e.ModelIn) ? "(none)" : e.ModelIn;
        return string.IsNullOrEmpty(e.ModelOut) || e.ModelOut == e.ModelIn ? requested : $"{requested} → {e.ModelOut}";
    }

    /// <summary>Everything about one request, for the hover tip and "Copy details".</summary>
    private static string Details(RequestLogEntry e)
    {
        var lines = new List<string>
        {
            $"{e.Time.ToString("yyyy-MM-dd HH:mm:ss", Inv)}  ·  {e.ProviderName}" +
            (IsActiveRoute(e) ? "  (active provider)" : $"  (pinned route {e.Route})"),
            $"{e.Method} {e.Path}  ·  HTTP {e.Status.ToString(Inv)}  ·  {FormatDuration(e.DurationMs)}" + (e.Streamed ? "  ·  streamed" : ""),
            "Model: " + ModelText(e),
            $"Tokens: {e.InputTokens.ToString("N0", Inv)} in, {e.OutputTokens.ToString("N0", Inv)} out",
        };
        if (!string.IsNullOrWhiteSpace(e.Note)) lines.Add("Note: " + OneLine(e.Note));
        if (!string.IsNullOrWhiteSpace(e.Error)) lines.Add("Error: " + OneLine(e.Error));
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Green = OK, amber = rate limited / cancelled / broke off midway, red = failed.</summary>
    private static Tone StatusTone(RequestLogEntry e) => e.Status switch
    {
        429 or 499 => Tone.Warning,
        >= 400 or <= 0 => Tone.Danger,
        _ => string.IsNullOrWhiteSpace(e.Error) ? Tone.Success : Tone.Warning,
    };

    // ---------------------------------------------------------------- drawing helpers

    private static void DrawCell(Graphics g, string text, Font font, int x, int y, int width, int height, Color color, bool right = false)
    {
        if (width <= 0) return;
        var flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | (right ? TextFormatFlags.Right : TextFormatFlags.Left);
        TextRenderer.DrawText(g, text, font, new Rectangle(x, y, width, height), color, flags);
    }

    /// <summary>"requested → used", with the model that really ran in full colour. Shortens the requested name first.</summary>
    private static void DrawModel(Graphics g, RequestLogEntry e, Rectangle r, int minPart)
    {
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        var requested = string.IsNullOrEmpty(e.ModelIn) ? "(none)" : e.ModelIn;
        if (string.IsNullOrEmpty(e.ModelOut) || e.ModelOut == e.ModelIn)
        {
            TextRenderer.DrawText(g, requested, Theme.Body, r, Theme.Text, flags | TextFormatFlags.EndEllipsis);
            return;
        }
        const string arrow = " → ";
        var arrowWidth = TextRenderer.MeasureText(g, arrow, Theme.Body, Size.Empty, flags).Width;
        var usedWidth = TextRenderer.MeasureText(g, e.ModelOut, Theme.Body, Size.Empty, flags).Width;
        var room = r.Width - arrowWidth - usedWidth;
        if (room < minPart)
        {
            TextRenderer.DrawText(g, e.ModelOut, Theme.Body, r, Theme.Text, flags | TextFormatFlags.EndEllipsis);
            return;
        }
        var shown = Shorten(g, requested, Theme.Body, room, flags);
        var shownWidth = TextRenderer.MeasureText(g, shown, Theme.Body, Size.Empty, flags).Width;
        TextRenderer.DrawText(g, shown, Theme.Body, new Rectangle(r.X, r.Y, shownWidth, r.Height), Theme.Muted, flags);
        TextRenderer.DrawText(g, arrow, Theme.Body, new Rectangle(r.X + shownWidth, r.Y, arrowWidth, r.Height), Theme.Muted, flags);
        TextRenderer.DrawText(g, e.ModelOut, Theme.Body, new Rectangle(r.X + shownWidth + arrowWidth, r.Y, usedWidth, r.Height),
            Theme.Text, flags);
    }

    /// <summary>The longest start of <paramref name="text"/> that fits in <paramref name="width"/>, with "…" when shortened.</summary>
    private static string Shorten(Graphics g, string text, Font font, int width, TextFormatFlags flags)
    {
        if (TextRenderer.MeasureText(g, text, font, Size.Empty, flags).Width <= width) return text;
        int fits = 0, tooLong = text.Length;
        while (tooLong - fits > 1)
        {
            var mid = (fits + tooLong) / 2;
            if (TextRenderer.MeasureText(g, text[..mid] + "…", font, Size.Empty, flags).Width <= width) fits = mid;
            else tooLong = mid;
        }
        return text[..fits].TrimEnd('-', '_', '.', '/', ' ') + "…";
    }

    /// <summary>Soft rounded background for the row under the mouse.</summary>
    private static void FillRow(Graphics g, RectangleF bounds)
    {
        using var path = Theme.RoundRect(bounds, 6);
        using var fill = new SolidBrush(Theme.SurfaceAlt);
        g.FillPath(fill, path);
    }

    // ================================================================ nested types

    private sealed record ProviderRow(string Id, string Name, bool Removed, UsageCounter Usage);

    /// <summary>Segmented control for the usage period (Today / 7 days / 30 days). Arrow keys move the selection.</summary>
    private sealed class RangeSwitch : Control, IThemed
    {
        private readonly string[] _items;
        private int _selected, _hover = -1;

        public RangeSwitch(string[] items)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.UserPaint | ControlStyles.Selectable, true);
            _items = items;
            Font = Theme.Body;
            TabStop = true;
            Cursor = Cursors.Hand;
            AccessibleName = "Usage period";
            AccessibleRole = AccessibleRole.PageTabList;
            Size = GetPreferredSize(Size.Empty);
        }

        public event EventHandler? SelectedIndexChanged;

        public int SelectedIndex => _selected;

        private int Px(int value) => LogicalToDeviceUnits(value);
        private int Inset => Px(3);

        private int SegmentWidth(int i) => TextRenderer.MeasureText(_items[i], Theme.Strong).Width + Px(20);

        public override Size GetPreferredSize(Size proposedSize)
        {
            var width = 2 * Inset;
            for (var i = 0; i < _items.Length; i++) width += SegmentWidth(i);
            return new Size(width, Math.Max(Px(32), BodyHeight + Px(14)));
        }

        private void SetIndex(int index)
        {
            index = Math.Clamp(index, 0, _items.Length - 1);
            if (index == _selected) return;
            _selected = index;
            Invalidate();
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }

        private int IndexAt(int x)
        {
            var left = Inset;
            for (var i = 0; i < _items.Length; i++)
            {
                var width = SegmentWidth(i);
                if (x >= left && x < left + width) return i;
                left += width;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var i = IndexAt(e.X);
            if (i == _hover) return;
            _hover = i;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = -1;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            var i = IndexAt(e.X);
            if (i >= 0) SetIndex(i);
        }

        protected override bool IsInputKey(Keys keyData) =>
            (keyData & Keys.KeyCode) is Keys.Left or Keys.Right || base.IsInputKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Left) SetIndex(_selected - 1);
            else if (e.KeyCode == Keys.Right) SetIndex(_selected + 1);
            else return;
            e.Handled = true;
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var background = Parent?.BackColor ?? Theme.Window;
            g.Clear(background.A == 255 ? background : Theme.Window);
            Theme.Smooth(g);
            using (var track = Theme.RoundRect(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 8))
            using (var trackFill = new SolidBrush(Theme.SurfaceAlt))
            using (var trackPen = new Pen(Theme.Border))
            {
                g.FillPath(trackFill, track);
                g.DrawPath(trackPen, track);
            }

            var x = Inset;
            for (var i = 0; i < _items.Length; i++)
            {
                var width = SegmentWidth(i);
                var segment = new Rectangle(x, Inset, width, Height - 2 * Inset);
                var selected = i == _selected;
                if (selected)
                {
                    using var path = Theme.RoundRect(new RectangleF(segment.X + 0.5f, segment.Y + 0.5f, segment.Width - 1, segment.Height - 1), 6);
                    using var fill = new SolidBrush(Theme.Dark ? Theme.Mix(Theme.SurfaceAlt, Theme.Text, 0.12f) : Theme.Surface);
                    using var pen = new Pen(Focused && ShowFocusCues ? Theme.Accent
                        : Theme.Dark ? Theme.Mix(Theme.SurfaceAlt, Theme.Text, 0.2f) : Theme.Border);
                    g.FillPath(fill, path);
                    g.DrawPath(pen, path);
                }
                TextRenderer.DrawText(g, _items[i], selected ? Theme.Strong : Theme.Body, segment,
                    selected || i == _hover ? Theme.Text : Theme.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                x += width;
            }
        }
    }

    /// <summary>Usage per provider for the chosen period, busiest first, with a bar for each one's share of requests.</summary>
    private sealed class ProviderTable : Control, IThemed
    {
        private readonly List<ProviderRow> _rows = new();
        private readonly HoverTip _tip;
        private string _period = "today";
        private long _requests;
        private string? _hoverId;

        public ProviderTable()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.UserPaint, true);
            Margin = Padding.Empty;
            AccessibleName = "Usage by provider";
            AccessibleRole = AccessibleRole.Table;
            _tip = new HoverTip(this);
            Size = new Size(600, EmptyHeight);
        }

        private int Px(int value) => LogicalToDeviceUnits(value);
        private int HeaderHeight => SmallHeight + Px(14);
        private int RowHeight => BodyHeight + Px(22);
        private int EmptyHeight => Px(64);

        public void SetRows(IReadOnlyList<ProviderRow> rows, string period)
        {
            _rows.Clear();
            _rows.AddRange(rows);
            _period = period;
            _requests = rows.Sum(r => r.Usage.Requests);
            var height = rows.Count == 0 ? EmptyHeight : HeaderHeight + rows.Count * RowHeight;
            if (Height != height) Height = height;
            if (_hoverId is not null && !_rows.Any(r => r.Id == _hoverId))
            {
                _hoverId = null;
                _tip.Hide();
            }
            Invalidate();
        }

        private readonly record struct Cols(int Name, int NameW, int Requests, int Input, int Output, int Errors, int NumW, int ErrorsW, int Right);

        private Cols GetCols()
        {
            var gap = Px(12);
            var right = Width - Px(12);
            var numW = Math.Clamp(Width * 14 / 100, Px(76), Px(124));
            var errorsW = Math.Clamp(Width * 10 / 100, Px(56), Px(96));
            var errors = right - errorsW;
            var output = errors - gap - numW;
            var input = output - gap - numW;
            var requests = input - gap - numW;
            var name = Px(12);
            return new Cols(name, Math.Max(Px(40), requests - gap - name), requests, input, output, errors, numW, errorsW, right);
        }

        private ProviderRow? RowAt(Point p)
        {
            if (_rows.Count == 0 || p.Y < HeaderHeight) return null;
            var i = (p.Y - HeaderHeight) / RowHeight;
            return i >= 0 && i < _rows.Count ? _rows[i] : null;
        }

        private string Describe(ProviderRow r)
        {
            var u = r.Usage;
            return string.Join(Environment.NewLine,
                r.Removed ? $"{r.Id} (no longer in your providers)" : r.Name,
                $"{u.Requests.ToString("N0", Inv)} {Plural(u.Requests, "request")} {_period} ({Percent(u.Requests, _requests)} of all)",
                $"{u.InputTokens.ToString("N0", Inv)} input and {u.OutputTokens.ToString("N0", Inv)} output tokens",
                u.Errors == 0 ? "No errors" : $"{u.Errors.ToString("N0", Inv)} {Plural(u.Errors, "error")} ({Percent(u.Errors, u.Requests)})");
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var row = RowAt(e.Location);
            if (row?.Id == _hoverId) return;
            _hoverId = row?.Id;
            Invalidate();
            if (row is null) _tip.Hide();
            else _tip.Track(row.Id, Describe(row), new Point(e.X + Px(14), e.Y + Px(20)));
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hoverId = null;
            _tip.Hide();
            Invalidate();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) return;
            _hoverId = null;
            _tip.Hide();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _tip.Dispose();
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Theme.Surface);
            Theme.Smooth(g);
            if (_rows.Count == 0)
            {
                TextRenderer.DrawText(g, $"No requests {_period}.", Theme.Body, ClientRectangle, Theme.Muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                return;
            }

            var c = GetCols();
            var header = HeaderHeight;
            DrawCell(g, "Provider", Theme.Small, c.Name, 0, c.NameW, header, Theme.Muted);
            DrawCell(g, "Requests", Theme.Small, c.Requests, 0, c.NumW, header, Theme.Muted, right: true);
            DrawCell(g, "Input tokens", Theme.Small, c.Input, 0, c.NumW, header, Theme.Muted, right: true);
            DrawCell(g, "Output tokens", Theme.Small, c.Output, 0, c.NumW, header, Theme.Muted, right: true);
            DrawCell(g, "Errors", Theme.Small, c.Errors, 0, c.ErrorsW, header, Theme.Muted, right: true);
            using (var line = new Pen(Theme.Border)) g.DrawLine(line, 0, header - 1, Width, header - 1);

            var rowHeight = RowHeight;
            for (var i = 0; i < _rows.Count; i++)
                PaintRow(g, c, _rows[i], header + i * rowHeight, rowHeight, i == _rows.Count - 1);
        }

        private void PaintRow(Graphics g, Cols c, ProviderRow r, int y, int rowHeight, bool last)
        {
            if (r.Id == _hoverId) FillRow(g, new RectangleF(Px(2), y + 1, Width - Px(4), rowHeight - 2));
            else if (!last)
            {
                using var line = new Pen(Theme.Border);
                g.DrawLine(line, c.Name, y + rowHeight - 1, c.Right, y + rowHeight - 1);
            }

            var u = r.Usage;
            var top = y + Px(8);
            DrawCell(g, r.Removed ? r.Id + " (removed)" : r.Name, Theme.Body, c.Name, top, c.NameW, BodyHeight,
                r.Removed ? Theme.Muted : Theme.Text);

            // Share of all requests in the period.
            var track = Math.Min(c.NameW - Px(8), Px(220));
            if (track > 0)
            {
                var barY = top + BodyHeight + Px(4);
                var barHeight = Px(3);
                var share = _requests <= 0 ? 0f : (float)u.Requests / _requests;
                using var trackPath = Theme.RoundRect(new RectangleF(c.Name, barY, track, barHeight), barHeight / 2f);
                using var trackFill = new SolidBrush(Theme.SurfaceAlt);
                g.FillPath(trackFill, trackPath);
                using var barPath = Theme.RoundRect(new RectangleF(c.Name, barY, Math.Max(barHeight, track * share), barHeight), barHeight / 2f);
                using var barFill = new SolidBrush(Theme.Info);
                g.FillPath(barFill, barPath);
            }

            DrawCell(g, u.Requests.ToString("N0", Inv), Theme.Body, c.Requests, top, c.NumW, BodyHeight, Theme.Text, right: true);
            DrawCell(g, FormatCompact(u.InputTokens), Theme.Body, c.Input, top, c.NumW, BodyHeight, Theme.Text, right: true);
            DrawCell(g, FormatCompact(u.OutputTokens), Theme.Body, c.Output, top, c.NumW, BodyHeight, Theme.Text, right: true);
            DrawCell(g, u.Errors.ToString("N0", Inv), Theme.Body, c.Errors, top, c.ErrorsW, BodyHeight,
                u.Errors > 0 ? Theme.Danger : Theme.Muted, right: true);
        }
    }

    /// <summary>
    /// Gateway requests, newest first: two lines per request, a slim scrollbar, full details on hover and
    /// Copy on right-click. Scrolls on its own; the wheel passes to the page at either end.
    /// </summary>
    private sealed class RequestList : Control, IThemed
    {
        private const int VisibleRows = 8;
        private readonly List<RequestLogEntry> _rows = new();
        private readonly HoverTip _tip;
        private readonly ContextMenuStrip _menu;
        private readonly ToolStripMenuItem _copyError;
        private RequestLogEntry? _hover, _menuEntry, _menuTarget;
        private int _scroll, _dragOffset;
        private bool _barHover, _dragging, _gatewayRunning = true;

        public RequestList()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.UserPaint | ControlStyles.Selectable, true);
            TabStop = true;
            Margin = Padding.Empty;
            AccessibleName = "Live requests";
            AccessibleRole = AccessibleRole.List;
            _tip = new HoverTip(this);
            _copyError = new ToolStripMenuItem("Copy error", null, (_, _) => Copy(_menuTarget?.Error));
            _menu = Menus.Create(
                new ToolStripMenuItem("Copy details", null, (_, _) => Copy(_menuTarget is null ? null : Details(_menuTarget))),
                _copyError);
            _menu.Closed += (_, _) =>
            {
                _menuEntry = null;
                Invalidate();
            };
            Size = new Size(600, EmptyHeight);
        }

        private int Px(int value) => LogicalToDeviceUnits(value);
        private int BarWidth => Px(12);
        private int HeaderHeight => SmallHeight + Px(14);
        private int RowHeight => BodyHeight + SmallHeight + Px(18);
        private int EmptyHeight => Px(150);
        private int ViewHeight => Math.Max(0, Height - HeaderHeight);
        private int MaxScroll => Math.Max(0, _rows.Count * RowHeight - ViewHeight);

        public void SetGatewayRunning(bool running)
        {
            if (_gatewayRunning == running) return;
            _gatewayRunning = running;
            if (_rows.Count == 0) Invalidate();
        }

        /// <summary>Replaces the rows (newest first) and keeps the rows the person is reading in place.</summary>
        public void SetEntries(IEnumerable<RequestLogEntry> entries)
        {
            var anchor = _scroll > 0 && _rows.Count > 0 ? _rows[0] : null;
            _rows.Clear();
            _rows.AddRange(entries);
            if (anchor is not null)
            {
                var shift = _rows.FindIndex(r => ReferenceEquals(r, anchor));
                if (shift > 0) _scroll += shift * RowHeight;
            }
            AfterRowsChanged();
        }

        /// <summary>Adds a finished request at the top. Does nothing when a refresh already picked it up.</summary>
        public void AddNewest(RequestLogEntry entry, int max)
        {
            foreach (var row in _rows)
                if (ReferenceEquals(row, entry)) return;
            _rows.Insert(0, entry);
            if (_scroll > 0) _scroll += RowHeight;
            if (_rows.Count > max) _rows.RemoveRange(max, _rows.Count - max);
            AfterRowsChanged();
        }

        public void ClearRows()
        {
            _rows.Clear();
            _scroll = 0;
            AfterRowsChanged();
        }

        private void AfterRowsChanged()
        {
            var rowHeight = RowHeight;
            var height = _rows.Count == 0
                ? EmptyHeight
                : HeaderHeight + Math.Min(_rows.Count * rowHeight, VisibleRows * rowHeight + rowHeight / 2);
            if (Height != height) Height = height;
            _scroll = Math.Clamp(_scroll, 0, MaxScroll);
            RefreshHover();
            Invalidate();
        }

        // ---- hit testing, hover and scrolling

        private RequestLogEntry? EntryAt(Point p)
        {
            if (_rows.Count == 0 || p.Y < HeaderHeight || p.X < 0 || p.X >= Width) return null;
            if (MaxScroll > 0 && p.X >= Width - BarWidth) return null;
            var i = (p.Y - HeaderHeight + _scroll) / RowHeight;
            return i >= 0 && i < _rows.Count ? _rows[i] : null;
        }

        private void SetHover(RequestLogEntry? entry, Point at, bool showTip)
        {
            if (ReferenceEquals(entry, _hover)) return;
            _hover = entry;
            Invalidate();
            if (entry is null || !showTip) _tip.Hide();
            else _tip.Track(entry, Details(entry), new Point(at.X + Px(14), at.Y + Px(20)));
        }

        /// <summary>After scrolling or new rows, highlight whatever is under the mouse now (without a new tip).</summary>
        private void RefreshHover()
        {
            if (!IsHandleCreated || !Visible)
            {
                SetHover(null, Point.Empty, false);
                return;
            }
            var p = PointToClient(MousePosition);
            SetHover(ClientRectangle.Contains(p) && !_dragging ? EntryAt(p) : null, p, false);
        }

        private (int Top, int Length) Thumb()
        {
            var max = MaxScroll;
            var view = ViewHeight;
            if (max <= 0 || view <= 0) return (0, 0);
            var length = Math.Min(view, Math.Max(Px(28), view * view / Math.Max(1, _rows.Count * RowHeight)));
            return (HeaderHeight + (int)((long)(view - length) * _scroll / max), length);
        }

        private void ScrollTo(int value)
        {
            var target = Math.Clamp(value, 0, MaxScroll);
            if (target == _scroll) return;
            _scroll = target;
            RefreshHover();
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_dragging)
            {
                var (_, length) = Thumb();
                var range = ViewHeight - length;
                if (range > 0) ScrollTo((int)((long)(e.Y - _dragOffset - HeaderHeight) * MaxScroll / range));
                return;
            }
            var onBar = MaxScroll > 0 && e.X >= Width - BarWidth && e.Y >= HeaderHeight;
            if (onBar != _barHover)
            {
                _barHover = onBar;
                Invalidate();
            }
            SetHover(onBar ? null : EntryAt(e.Location), e.Location, true);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _barHover = false;
            SetHover(null, Point.Empty, false);
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            _tip.Hide();
            if (e.Button != MouseButtons.Left) return;
            Focus();
            if (MaxScroll <= 0 || e.X < Width - BarWidth || e.Y < HeaderHeight) return;
            var (top, length) = Thumb();
            if (e.Y >= top && e.Y < top + length)
            {
                _dragging = true;
                _dragOffset = e.Y - top;
                Capture = true;
                Invalidate();
            }
            else ScrollTo(_scroll + (e.Y < top ? -1 : 1) * Math.Max(RowHeight, ViewHeight - RowHeight));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragging)
            {
                _dragging = false;
                Capture = false;
                Invalidate();
            }
            if (e.Button == MouseButtons.Right && EntryAt(e.Location) is { } entry)
            {
                _tip.Hide();
                _menuEntry = _menuTarget = entry;
                _copyError.Visible = !string.IsNullOrWhiteSpace(entry.Error);
                Invalidate();
                _menu.Show(this, e.Location);
            }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!_dragging || Capture) return;
            _dragging = false;
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            var max = MaxScroll;
            if (max > 0 && (e.Delta > 0 ? _scroll > 0 : _scroll < max))
            {
                ScrollTo(_scroll - e.Delta * RowHeight * 2 / 120);
                if (e is HandledMouseEventArgs handled) handled.Handled = true; // otherwise the page scrolls
            }
            base.OnMouseWheel(e);
        }

        protected override bool IsInputKey(Keys keyData) =>
            (keyData & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.PageUp or Keys.PageDown or Keys.Home or Keys.End ||
            base.IsInputKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            var page = Math.Max(RowHeight, ViewHeight - RowHeight);
            int? target = e.KeyCode switch
            {
                Keys.Up => _scroll - RowHeight,
                Keys.Down => _scroll + RowHeight,
                Keys.PageUp => _scroll - page,
                Keys.PageDown => _scroll + page,
                Keys.Home => 0,
                Keys.End => MaxScroll,
                _ => null,
            };
            if (target is null) return;
            ScrollTo(target.Value);
            e.Handled = true;
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible) SetHover(null, Point.Empty, false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _tip.Dispose();
                _menu.Dispose();
            }
            base.Dispose(disposing);
        }

        private void Copy(string? text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try { Clipboard.SetText(text); }
            catch (System.Runtime.InteropServices.ExternalException) { Ui.Error(FindForm(), "The clipboard is busy. Try again."); }
        }

        // ---- painting

        private readonly record struct Cols(int Time, int TimeW, int Provider, int ProviderW, int Model, int ModelW,
            int Status, int StatusW, int Duration, int DurationW, int Tokens, int TokensW, int Right);

        private Cols GetCols()
        {
            var gap = Px(12);
            var right = Width - Px(12);
            int timeW = Px(58), statusW = Px(52), durationW = Px(56), tokensW = Px(88);
            var time = Px(12);
            var provider = time + timeW + gap;
            var providerW = Math.Clamp(Width * 17 / 100, Px(90), Px(180));
            var model = provider + providerW + gap;
            var tokens = right - tokensW;
            var duration = tokens - gap - durationW;
            var status = duration - gap - statusW;
            var modelW = Math.Max(Px(40), status - gap - model);
            return new Cols(time, timeW, provider, providerW, model, modelW, status, statusW, duration, durationW, tokens, tokensW, right);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Theme.Surface);
            Theme.Smooth(g);
            if (_rows.Count == 0) PaintEmpty(g);
            else
            {
                var c = GetCols();
                var rowHeight = RowHeight;
                for (var i = _scroll / rowHeight; i < _rows.Count; i++)
                {
                    var y = HeaderHeight + i * rowHeight - _scroll;
                    if (y >= Height) break;
                    PaintRow(g, c, _rows[i], y, rowHeight, i == _rows.Count - 1);
                }
                PaintHeader(g, c); // drawn last so a half-scrolled row never shows above it
                PaintScrollbar(g);
            }
            if (Focused && ShowFocusCues)
            {
                using var path = Theme.RoundRect(new RectangleF(1, 1, Width - 3, Height - 3), 8);
                using var pen = new Pen(Color.FromArgb(150, Theme.Accent), 1.5f);
                g.DrawPath(pen, path);
            }
        }

        private void PaintHeader(Graphics g, Cols c)
        {
            var h = HeaderHeight;
            using (var fill = new SolidBrush(Theme.Surface)) g.FillRectangle(fill, 0, 0, Width, h);
            DrawCell(g, "Time", Theme.Small, c.Time, 0, c.TimeW, h, Theme.Muted);
            DrawCell(g, "Provider", Theme.Small, c.Provider, 0, c.ProviderW, h, Theme.Muted);
            DrawCell(g, "Model", Theme.Small, c.Model, 0, c.ModelW, h, Theme.Muted);
            DrawCell(g, "Status", Theme.Small, c.Status, 0, c.StatusW, h, Theme.Muted);
            DrawCell(g, "Duration", Theme.Small, c.Duration, 0, c.DurationW, h, Theme.Muted, right: true);
            DrawCell(g, "Tokens in/out", Theme.Small, c.Tokens, 0, c.TokensW, h, Theme.Muted, right: true);
            using var line = new Pen(Theme.Border);
            g.DrawLine(line, 0, h - 1, Width, h - 1);
        }

        private void PaintRow(Graphics g, Cols c, RequestLogEntry e, int y, int rowHeight, bool last)
        {
            if (ReferenceEquals(e, _hover) || ReferenceEquals(e, _menuEntry))
                FillRow(g, new RectangleF(Px(2), y + 1, Width - Px(4), rowHeight - 2));
            else if (!last)
            {
                using var line = new Pen(Theme.Border);
                g.DrawLine(line, c.Time, y + rowHeight - 1, c.Right, y + rowHeight - 1);
            }

            var top = y + Px(8);
            var second = top + BodyHeight + Px(2);
            var soft = Theme.Mix(Theme.Text, Theme.Muted, 0.4f);

            DrawCell(g, e.Time.ToString("HH:mm:ss", Inv), Theme.Body, c.Time, top, c.TimeW, BodyHeight, soft);
            if (e.Time.Date != DateTime.Today)
                DrawCell(g, e.Time.ToString("MMM d", Inv), Theme.Small, c.Time, second, c.TimeW, SmallHeight, Theme.Muted);

            DrawCell(g, e.ProviderName, Theme.Body, c.Provider, top, c.ProviderW, BodyHeight, Theme.Text);
            if (!IsActiveRoute(e))
                DrawCell(g, "pinned", Theme.Small, c.Provider, second, c.ProviderW, SmallHeight, Theme.Muted);

            DrawModel(g, e, new Rectangle(c.Model, top, c.ModelW, BodyHeight), Px(48));
            var error = string.IsNullOrWhiteSpace(e.Error) ? null : e.Error;
            var note = error ?? e.Note;
            if (!string.IsNullOrWhiteSpace(note))
                DrawCell(g, OneLine(note), Theme.Small, c.Model, second, c.Right - c.Model, SmallHeight,
                    error is null ? Theme.Muted : Theme.Danger);

            DrawStatus(g, e, c.Status, top);
            DrawCell(g, FormatDuration(e.DurationMs), Theme.Body, c.Duration, top, c.DurationW, BodyHeight, soft, right: true);
            var noTokens = e.InputTokens == 0 && e.OutputTokens == 0;
            DrawCell(g, noTokens ? "—" : $"{FormatCompact(e.InputTokens)} / {FormatCompact(e.OutputTokens)}", Theme.Body,
                c.Tokens, top, c.TokensW, BodyHeight, noTokens ? Theme.Muted : Theme.Text, right: true);
        }

        /// <summary>HTTP status as a small coloured pill with a dot, like a Badge.</summary>
        private void DrawStatus(Graphics g, RequestLogEntry e, int x, int lineTop)
        {
            const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                                          TextFormatFlags.NoPadding;
            var color = Theme.ToneColor(StatusTone(e));
            var text = e.Status > 0 ? e.Status.ToString(Inv) : "—";
            var height = SmallHeight + Px(4);
            var width = TextRenderer.MeasureText(g, text, Theme.Small, Size.Empty, flags).Width + Px(24);
            var top = lineTop + (BodyHeight - height) / 2;
            using (var path = Theme.RoundRect(new RectangleF(x, top, width, height), height / 2f))
            using (var fill = new SolidBrush(Color.FromArgb(Theme.Dark ? 48 : 26, color)))
                g.FillPath(fill, path);
            var dot = Px(6);
            using (var dotFill = new SolidBrush(color))
                g.FillEllipse(dotFill, x + Px(8), top + (height - dot) / 2f, dot, dot);
            TextRenderer.DrawText(g, text, Theme.Small, new Rectangle(x + Px(18), top, width - Px(18), height),
                Theme.Dark ? color : Theme.Mix(color, Color.Black, 0.25f), flags);
        }

        private void PaintScrollbar(Graphics g)
        {
            var (top, length) = Thumb();
            if (length <= 0) return;
            var active = _barHover || _dragging;
            var width = Px(active ? 8 : 5);
            var x = Width - BarWidth + (BarWidth - width) / 2f;
            using var path = Theme.RoundRect(new RectangleF(x, top + Px(2), width, Math.Max(width, length - Px(4))), width / 2f);
            using var fill = new SolidBrush(Theme.Mix(Theme.Border, Theme.Muted, active ? 0.75f : 0.35f));
            g.FillPath(fill, path);
        }

        private void PaintEmpty(Graphics g)
        {
            const TextFormatFlags center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                                           TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            using var icon = Theme.Icon(18f);
            var iconHeight = icon.Height;
            var total = iconHeight + Px(6) + StrongHeight + Px(2) + SmallHeight;
            var y = Math.Max(0, (Height - total) / 2);
            TextRenderer.DrawText(g, Theme.GlyphTraffic, icon, new Rectangle(0, y, Width, iconHeight), Theme.Muted, center);
            y += iconHeight + Px(6);
            TextRenderer.DrawText(g, "No requests yet", Theme.Strong, new Rectangle(0, y, Width, StrongHeight), Theme.Text, center);
            y += StrongHeight + Px(2);
            var hint = _gatewayRunning
                ? "Requests through the gateway show up here as they happen."
                : "The gateway is stopped. Start it in Settings.";
            TextRenderer.DrawText(g, hint, Theme.Small, new Rectangle(Px(12), y, Math.Max(0, Width - Px(24)), SmallHeight), Theme.Muted, center);
        }
    }

    /// <summary>Shows a tooltip for the item under the mouse after a short pause.</summary>
    private sealed class HoverTip : IDisposable
    {
        private readonly Control _owner;
        private readonly ToolTip _tip;
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 450 };
        private object? _key;
        private string? _text;
        private Point _at;

        public HoverTip(Control owner)
        {
            _owner = owner;
            _tip = Tips.Create(() => _text);
            _timer.Tick += (_, _) =>
            {
                _timer.Stop();
                if (_text is not null && !_owner.IsDisposed && _owner.IsHandleCreated && _owner.Visible)
                    _tip.Show(_text, _owner, _at.X, _at.Y, 20_000);
            };
        }

        /// <summary>Starts the tip for <paramref name="key"/>; the same key again keeps the current tip.</summary>
        public void Track(object key, string text, Point at)
        {
            if (Equals(key, _key)) return;
            Hide();
            _key = key;
            _text = text;
            _at = at;
            _timer.Start();
        }

        public void Hide()
        {
            _timer.Stop();
            if (_key is not null && !_owner.IsDisposed && _owner.IsHandleCreated) _tip.Hide(_owner);
            _key = null;
            _text = null;
        }

        public void Dispose()
        {
            _timer.Dispose();
            _tip.Dispose();
        }
    }

    /// <summary>Tooltips drawn in the app's colours, so they match light and dark mode.</summary>
    private static class Tips
    {
        private const int MaxTextWidth = 480;
        private const TextFormatFlags Flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.Left | TextFormatFlags.Top;

        /// <param name="shownText">Text of tips opened with ToolTip.Show (SetToolTip texts are looked up).</param>
        public static ToolTip Create(Func<string?>? shownText = null)
        {
            var tip = new ToolTip
            {
                OwnerDraw = true,
                ShowAlways = true,
                UseAnimation = false,
                UseFading = false,
                InitialDelay = 400,
                ReshowDelay = 100,
                AutoPopDelay = 20_000,
            };
            tip.Popup += (_, e) =>
            {
                var text = shownText?.Invoke() ?? (e.AssociatedControl is { } control ? tip.GetToolTip(control) : "");
                var size = TextRenderer.MeasureText(text, Theme.Small, new Size(MaxTextWidth, 0), Flags);
                e.ToolTipSize = new Size(size.Width + 22, size.Height + 14);
            };
            tip.Draw += (_, e) =>
            {
                var g = e.Graphics;
                using (var fill = new SolidBrush(Theme.Dark ? Theme.SurfaceAlt : Theme.Surface)) g.FillRectangle(fill, e.Bounds);
                using (var pen = new Pen(Theme.Border)) g.DrawRectangle(pen, e.Bounds.X, e.Bounds.Y, e.Bounds.Width - 1, e.Bounds.Height - 1);
                TextRenderer.DrawText(g, e.ToolTipText, Theme.Small,
                    new Rectangle(e.Bounds.X + 10, e.Bounds.Y + 7, e.Bounds.Width - 20, e.Bounds.Height - 14), Theme.Text, Flags);
            };
            return tip;
        }
    }

    /// <summary>Context menus in the app's colours.</summary>
    private static class Menus
    {
        public static ContextMenuStrip Create(params ToolStripItem[] items)
        {
            var menu = new ContextMenuStrip
            {
                Font = Theme.Body,
                ShowImageMargin = false,
                Renderer = new MenuRenderer(),
                BackColor = Theme.Surface,
                ForeColor = Theme.Text,
            };
            menu.Items.AddRange(items);
            return menu;
        }
    }

    private sealed class MenuRenderer : ToolStripProfessionalRenderer
    {
        public MenuRenderer() : base(new MenuColors()) => RoundedEdges = false;

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Theme.Text : Theme.Muted;
            base.OnRenderItemText(e);
        }
    }

    private sealed class MenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.Surface;
        public override Color ImageMarginGradientBegin => Theme.Surface;
        public override Color ImageMarginGradientMiddle => Theme.Surface;
        public override Color ImageMarginGradientEnd => Theme.Surface;
        public override Color MenuBorder => Theme.Border;
        public override Color MenuItemBorder => Theme.SurfaceAlt;
        public override Color MenuItemSelected => Theme.SurfaceAlt;
        public override Color MenuItemSelectedGradientBegin => Theme.SurfaceAlt;
        public override Color MenuItemSelectedGradientEnd => Theme.SurfaceAlt;
        public override Color SeparatorDark => Theme.Border;
        public override Color SeparatorLight => Theme.Surface;
    }
}
