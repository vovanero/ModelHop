using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace ModelHop.Ui;

public enum ButtonKind { Primary, Secondary, Ghost, Danger }

/// <summary>Rounded surface with an optional title, subtitle and header action. Add content to <see cref="Content"/>.</summary>
internal sealed class Card : Panel, IThemed
{
    private readonly TableLayoutPanel _layout;

    public Card(string? title = null, string? subtitle = null, Control? headerAction = null)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        Padding = new Padding(20, 16, 20, 18);
        Margin = new Padding(0, 0, 0, 16);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Theme.Window;

        _layout = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            BackColor = Theme.Surface,
            Margin = Padding.Empty,
            Location = new Point(Padding.Left, Padding.Top),
        };
        if (title is not null)
        {
            var head = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, BackColor = Theme.Surface, Margin = Padding.Empty, Dock = DockStyle.Top };
            head.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            head.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            head.Controls.Add(new Label { Text = title, AutoSize = true, Font = Theme.Section, ForeColor = Theme.Text, BackColor = Theme.Surface, Margin = new Padding(0, 2, 0, 0) }, 0, 0);
            if (headerAction is not null) { headerAction.Anchor = AnchorStyles.Right | AnchorStyles.Top; head.Controls.Add(headerAction, 1, 0); }
            _layout.Controls.Add(head);
            if (subtitle is not null)
                _layout.Controls.Add(new Label
                {
                    Text = subtitle, AutoSize = true, MaximumSize = new Size(820, 0), Font = Theme.Small, ForeColor = Theme.Muted,
                    BackColor = Theme.Surface, Margin = new Padding(0, 2, 0, 0),
                });
        }
        Content = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Surface,
            Margin = new Padding(0, title is null ? 0 : 10, 0, 0),
        };
        _layout.Controls.Add(Content);
        Controls.Add(_layout);
    }

    public FlowLayoutPanel Content { get; }

    public Card Add(params Control[] controls)
    {
        Content.Controls.AddRange(controls);
        return this;
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (_layout is null) return; // layout runs while the constructor is still setting Padding
        _layout.Location = new Point(Padding.Left, Padding.Top);
        // Let wrapped labels use the card width.
        var inner = Math.Max(200, Width - Padding.Horizontal);
        _layout.MinimumSize = new Size(Dock == DockStyle.Fill || MinimumSize.Width > 0 ? inner : 0, 0);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.BackOf(this, Theme.Window));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Theme.Smooth(e.Graphics);
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = Theme.RoundRect(r, 10);
        using var fill = new SolidBrush(Theme.Surface);
        using var pen = new Pen(Theme.Border);
        e.Graphics.FillPath(fill, path);
        e.Graphics.DrawPath(pen, path);
    }
}

/// <summary>Flat rounded button: Primary (accent), Secondary (outlined), Ghost, Danger. Optional icon glyph.</summary>
internal sealed class KitButton : Button, IThemed
{
    private bool _hover, _down;

    public KitButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        Font = Theme.Body;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Margin = new Padding(0, 4, 8, 4);
        BackColor = Color.Transparent;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ButtonKind Kind { get; set; } = ButtonKind.Secondary;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string? Glyph { get; set; }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = TextRenderer.MeasureText(Text, Font);
        var glyph = string.IsNullOrEmpty(Glyph) ? 0 : 22;
        return new Size(text.Width + glyph + 28, 34);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs mevent) { _down = true; Invalidate(); base.OnMouseDown(mevent); }
    protected override void OnMouseUp(MouseEventArgs mevent) { _down = false; Invalidate(); base.OnMouseUp(mevent); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.BackOf(this));
        Theme.Smooth(g);
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = Theme.RoundRect(r, 7);

        Color fill, text, border;
        switch (Kind)
        {
            case ButtonKind.Primary:
                fill = _down ? Theme.Mix(Theme.AccentHover, Color.Black, 0.1f) : _hover ? Theme.AccentHover : Theme.Accent;
                text = Theme.OnAccent; border = fill;
                break;
            case ButtonKind.Danger:
                fill = _hover ? Color.FromArgb(Theme.Dark ? 60 : 30, Theme.Danger) : Color.FromArgb(Theme.Dark ? 36 : 16, Theme.Danger);
                text = Theme.Danger; border = Color.FromArgb(90, Theme.Danger);
                break;
            case ButtonKind.Ghost:
                fill = _hover ? Theme.SurfaceAlt : Color.Transparent;
                text = Theme.Text; border = fill;
                break;
            default:
                fill = _down ? Theme.Mix(Theme.SurfaceAlt, Theme.Border, 0.6f) : _hover ? Theme.SurfaceAlt : Theme.Surface;
                text = Theme.Text; border = Theme.Border;
                break;
        }
        if (!Enabled)
        {
            fill = Color.FromArgb(Theme.Dark ? 40 : 160, fill);
            text = Theme.Muted;
        }
        using (var b = new SolidBrush(fill)) g.FillPath(b, path);
        if (border.A > 0) using (var p = new Pen(border)) g.DrawPath(p, path);

        var x = 14;
        if (!string.IsNullOrEmpty(Glyph))
        {
            using var icon = Theme.Icon(10.5f);
            TextRenderer.DrawText(g, Glyph, icon, new Rectangle(x, 0, 18, Height), text, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            x += 22;
        }
        TextRenderer.DrawText(g, Text, Font, new Rectangle(x, 0, Width - x - 12, Height), text,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(Color.FromArgb(140, Theme.Accent), 1.5f) { DashStyle = DashStyle.Solid };
            using var inner = Theme.RoundRect(new RectangleF(2.5f, 2.5f, Width - 5.5f, Height - 5.5f), 5);
            g.DrawPath(focus, inner);
        }
    }
}

/// <summary>Small pill with a coloured dot: "Running", "3P", "Out of credit".</summary>
internal sealed class Badge : Control, IThemed
{
    private Tone _tone;

    public Badge(string text = "", Tone tone = Tone.Neutral)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Font = Theme.Small;
        Text = text;
        _tone = tone;
        Margin = new Padding(0, 6, 6, 6);
        Size = GetPreferredSize(Size.Empty);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Tone Tone { get => _tone; set { _tone = value; Invalidate(); } }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        Size = GetPreferredSize(Size.Empty);
        Invalidate();
    }

    public override Size GetPreferredSize(Size proposedSize) =>
        new(TextRenderer.MeasureText(Text, Font).Width + 24, 22);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Smooth(g);
        var c = Theme.ToneColor(_tone);
        using var path = Theme.RoundRect(new RectangleF(0, 0, Width - 1, Height - 1), (Height - 1) / 2f);
        using (var b = new SolidBrush(Color.FromArgb(Theme.Dark ? 48 : 26, c))) g.FillPath(b, path);
        using (var dot = new SolidBrush(c)) g.FillEllipse(dot, 8, Height / 2f - 3.5f, 7, 7);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(19, 0, Width - 21, Height),
            Theme.Dark ? c : Theme.Mix(c, Color.Black, 0.25f), TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
    }
}

/// <summary>Sidebar navigation item with icon, label and selected state.</summary>
internal sealed class NavButton : Control, IThemed
{
    private bool _hover, _selected;

    public NavButton(string glyph, string text)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
        Glyph = glyph;
        Text = text;
        Font = Theme.Body;
        Height = 40;
        Cursor = Cursors.Hand;
        Margin = new Padding(10, 1, 10, 1);
    }

    public string Glyph { get; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Selected { get => _selected; set { _selected = value; Invalidate(); } }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Sidebar);
        Theme.Smooth(g);
        if (_selected || _hover)
        {
            using var path = Theme.RoundRect(new RectangleF(0, 2, Width - 1, Height - 5), 8);
            using var b = new SolidBrush(_selected ? (Theme.Dark ? Theme.SurfaceAlt : Theme.Surface) : Color.FromArgb(Theme.Dark ? 30 : 140, Theme.Dark ? Color.White : Theme.Surface));
            g.FillPath(b, path);
            if (_selected)
            {
                using var bar = new SolidBrush(Theme.Accent);
                g.FillRectangle(bar, 0, 11, 3, Height - 24);
            }
        }
        using var icon = Theme.Icon(12f);
        TextRenderer.DrawText(g, Glyph, icon, new Rectangle(12, 0, 24, Height), _selected ? Theme.Accent : Theme.Muted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
        TextRenderer.DrawText(g, Text, _selected ? Theme.Strong : Font, new Rectangle(44, 0, Width - 48, Height),
            _selected ? Theme.Text : Theme.Mix(Theme.Text, Theme.Muted, 0.35f), TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPrefix);
    }
}

/// <summary>On/off switch with a label (a CheckBox underneath, so Checked/CheckedChanged work as usual).</summary>
internal sealed class ToggleSwitch : CheckBox, IThemed
{
    public ToggleSwitch(string text = "")
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        Text = text;
        Font = Theme.Body;
        AutoSize = false;
        Cursor = Cursors.Hand;
        Margin = new Padding(0, 4, 0, 4);
        Size = GetPreferredSize(Size.Empty);
    }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Size = GetPreferredSize(Size.Empty); }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var t = TextRenderer.MeasureText(Text, Font, new Size(700, 0), TextFormatFlags.WordBreak);
        return new Size(Math.Min(760, t.Width + 56), Math.Max(26, t.Height + 6));
    }

    protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.BackOf(this));
        Theme.Smooth(g);
        var track = new RectangleF(0, 4, 38, 20);
        using (var path = Theme.RoundRect(track, 10))
        {
            var on = Checked && Enabled;
            using var b = new SolidBrush(on ? Theme.Accent : Theme.Dark ? Theme.Border : Theme.Mix(Theme.Border, Theme.Muted, 0.35f));
            g.FillPath(b, path);
        }
        var knobX = Checked ? track.Right - 17 : track.X + 3;
        using (var knob = new SolidBrush(Color.White)) g.FillEllipse(knob, knobX, track.Y + 3, 14, 14);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(50, 0, Width - 50, Height), Enabled ? Theme.Text : Theme.Muted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
    }
}

/// <summary>Big number with a caption, for dashboards.</summary>
internal sealed class StatTile : Control, IThemed
{
    private string _value = "0";
    private string _caption = "";
    private Tone _tone = Tone.Neutral;

    public StatTile(string caption, string value = "0", Tone tone = Tone.Neutral)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        _caption = caption;
        _value = value;
        _tone = tone;
        Size = new Size(170, 64);
        Margin = new Padding(0, 4, 18, 4);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Value { get => _value; set { _value = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Caption { get => _caption; set { _caption = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Tone Tone { get => _tone; set { _tone = value; Invalidate(); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.Smooth(g);
        TextRenderer.DrawText(g, _value, Theme.Stat, new Rectangle(0, 0, Width, 38),
            _tone == Tone.Neutral ? Theme.Text : Theme.ToneColor(_tone), TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.EndEllipsis);
        TextRenderer.DrawText(g, _caption, Theme.Small, new Rectangle(0, 40, Width, 20), Theme.Muted,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
    }
}

/// <summary>Scrolling page body: vertical stack that stretches cards and rows to the page width.</summary>
internal sealed class PageHost : FlowLayoutPanel, IThemed
{
    public PageHost()
    {
        Dock = DockStyle.Fill;
        FlowDirection = FlowDirection.TopDown;
        WrapContents = false;
        AutoScroll = true;
        Padding = new Padding(32, 26, 32, 26);
        BackColor = Theme.Window;
        DoubleBuffered = true;
    }

    // A FlowLayoutPanel leaves its top and bottom padding out of the scroll range, which cut off the end of long pages.
    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (!Visible) return; // children count as hidden while the page is hidden; measured again when it is shown
        var bottom = 0;
        foreach (Control c in Controls)
            if (c.Visible) bottom = Math.Max(bottom, c.Bottom + c.Margin.Bottom);
        var needed = new Size(0, bottom - AutoScrollPosition.Y + Padding.Bottom);
        if (AutoScrollMinSize == needed) return;
        AutoScrollMinSize = needed;       // only stores the value: a layout requested during a layout is dropped
        AdjustFormScrollbars(AutoScroll); // so apply the new range now
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) PerformLayout();
    }

    /// <summary>Width available to stretched children.</summary>
    public int ContentWidth => Math.Max(480, ClientSize.Width - Padding.Horizontal - (VerticalScroll.Visible ? 0 : SystemInformation.VerticalScrollBarWidth) - 4);

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        Stretch();
    }

    protected override void OnControlAdded(ControlEventArgs e)
    {
        base.OnControlAdded(e);
        Stretch();
    }

    public void Stretch()
    {
        var w = Math.Min(ContentWidth, 1100);
        SuspendLayout();
        foreach (Control c in Controls)
        {
            if (c is Card or TableLayoutPanel || Equals(c.Tag, "stretch"))
            {
                c.MinimumSize = new Size(w, 0);
                c.MaximumSize = new Size(w, 0);
            }
        }
        ResumeLayout(true);
    }
}
