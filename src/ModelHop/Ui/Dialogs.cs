using ModelHop.Core;

namespace ModelHop.Ui;

/// <summary>
/// Shared look for the app's modal dialogs: an icon, a title and a one-line explanation at the top, the fields in
/// <see cref="Body"/>, an inline error under the fields, and the primary action and Cancel at the bottom right.
/// </summary>
internal abstract class DialogBase : Form
{
    /// <summary>Width of the content column; fields, hints and choice tiles use it.</summary>
    protected const int ContentWidth = 440;

    /// <summary>The dialog's fields, top to bottom (see <see cref="AddField"/>).</summary>
    protected readonly FlowLayoutPanel Body;
    protected readonly KitButton Ok;
    private readonly DialogNotice _notice;
    private readonly Form? _anchor;

    protected DialogBase(string title, string okText = "OK", string? heading = null, string? subtitle = null, string? glyph = null)
    {
        Text = title;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        ForeColor = Theme.Text;
        Icon = IconFactory.Create(Theme.Accent);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        ShowInTaskbar = true;
        TopMost = true;
        Padding = Padding.Empty;
        _anchor = ActiveForm; // the window that opened the dialog (null from the tray); see CenterOnAnchor

        Body = Flow(FlowDirection.TopDown);
        Body.MinimumSize = new Size(ContentWidth, 0);
        _notice = new DialogNotice(ContentWidth);

        var content = Flow(FlowDirection.TopDown);
        content.Padding = new Padding(28, 24, 28, 22);
        content.Controls.Add(Header(heading ?? title, subtitle, glyph));
        content.Controls.Add(Body);
        content.Controls.Add(_notice);

        Ok = Kit.Button(okText, (_, _) => OnOk(), ButtonKind.Primary);
        var cancel = Kit.Button("Cancel", (_, _) => { DialogResult = DialogResult.Cancel; Close(); });
        var footer = new DialogFooter { Dock = DockStyle.Fill };
        footer.Controls.Add(Ok, 1, 0);
        footer.Controls.Add(cancel, 2, 0);

        var root = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Surface,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            Location = Point.Empty,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(content, 0, 0);
        root.Controls.Add(footer, 0, 1);
        Controls.Add(root);

        AcceptButton = Ok;
        CancelButton = cancel;
        HandleCreated += (_, _) => Theme.ApplyTitleBar(this);
        Load += (_, _) => Theme.Style(this, Theme.Surface);
    }

    protected abstract void OnOk();

    protected void Done()
    {
        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>Adds a label above <paramref name="field"/> and an optional one-line hint under it.</summary>
    protected void AddField(string label, Control field, string? hint = null)
    {
        Body.Controls.Add(FieldLabel(label));
        field.AccessibleName ??= label.TrimEnd(':');
        field.Margin = new Padding(0, 0, 0, hint is null ? 14 : 4);
        Body.Controls.Add(field);
        if (hint is not null) AddHint(hint);
    }

    /// <summary>A short grey line under the previous field.</summary>
    protected void AddHint(string text)
    {
        var hint = Kit.Muted(text, ContentWidth);
        hint.Margin = new Padding(0, 0, 0, 14);
        Body.Controls.Add(hint);
    }

    protected static Label FieldLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(ContentWidth, 0),
        Font = Theme.Body,
        ForeColor = Theme.Mix(Theme.Text, Theme.Muted, 0.3f),
        BackColor = Color.Transparent,
        Margin = new Padding(0, 0, 0, 5),
        UseMnemonic = false,
    };

    /// <summary>Stacks radio tiles in one group (checking one unchecks the others).</summary>
    protected static FlowLayoutPanel Choices(params ChoiceTile[] tiles)
    {
        var group = Flow(FlowDirection.TopDown);
        group.Margin = new Padding(0, 0, 0, 14);
        group.Controls.AddRange(tiles);
        if (tiles.Length > 0) tiles[^1].Margin = Padding.Empty;
        return group;
    }

    /// <summary>Shows a validation message under the fields and puts the cursor in <paramref name="focus"/>.</summary>
    protected void ShowError(string message, Control? focus = null)
    {
        _notice.ShowMessage(message);
        if (focus is null || !focus.CanFocus) return;
        focus.Focus();
        if (focus is TextBox box) box.SelectAll();
    }

    protected void ClearError() => _notice.Visible = false;

    protected override void OnLoad(EventArgs e)
    {
        // The last field rests on the content padding, so every dialog has the same space above the buttons.
        if (Body.Controls.Count > 0)
        {
            var last = Body.Controls[Body.Controls.Count - 1];
            last.Margin = new Padding(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
        }
        base.OnLoad(e);
        CenterOnAnchor();
    }

    /// <summary>Centres the dialog over the window that opened it while that window is on screen; otherwise CenterScreen applies.</summary>
    private void CenterOnAnchor()
    {
        if (_anchor is null || _anchor == this || _anchor.IsDisposed || !_anchor.Visible ||
            _anchor.WindowState == FormWindowState.Minimized) return;
        var area = Screen.FromControl(_anchor).WorkingArea;
        var x = _anchor.Left + (_anchor.Width - Width) / 2;
        var y = _anchor.Top + (_anchor.Height - Height) / 2;
        Location = new Point(
            Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - Width)),
            Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - Height)));
    }

    private static FlowLayoutPanel Flow(FlowDirection direction) => new()
    {
        FlowDirection = direction,
        WrapContents = false,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        BackColor = Theme.Surface,
        Margin = Padding.Empty,
        Padding = Padding.Empty,
    };

    private static Control Header(string heading, string? subtitle, string? glyph)
    {
        var textWidth = ContentWidth - (glyph is null ? 0 : 54);
        var text = Flow(FlowDirection.TopDown);
        text.Controls.Add(new Label
        {
            Text = heading,
            AutoSize = true,
            MaximumSize = new Size(textWidth, 0),
            Font = Theme.Section,
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            Margin = new Padding(0, glyph is null ? 0 : 1, 0, 0),
            UseMnemonic = false,
        });
        if (!string.IsNullOrEmpty(subtitle))
            text.Controls.Add(new Label
            {
                Text = subtitle,
                AutoSize = true,
                MaximumSize = new Size(textWidth, 0),
                Font = Theme.Body,
                ForeColor = Theme.Muted,
                BackColor = Color.Transparent,
                Margin = new Padding(0, 4, 0, 0),
                UseMnemonic = false,
            });

        var header = Flow(FlowDirection.LeftToRight);
        header.Margin = new Padding(0, 0, 0, 20);
        if (glyph is not null) header.Controls.Add(new GlyphTile(glyph));
        header.Controls.Add(text);
        return header;
    }

    /// <summary>A radio option drawn as a tile: title, optional tag and a short description. Tiles that share a parent form one group.</summary>
    protected sealed class ChoiceTile : RadioButton, IThemed
    {
        private const int TextLeft = 44, PadX = 14, PadY = 11;
        private readonly string _description;
        private readonly string? _tag;
        private readonly int _titleHeight;
        private bool _hover;

        public ChoiceTile(string title, string description, string? tag = null)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            AutoSize = false;
            UseMnemonic = false;
            Text = title;
            _description = description;
            _tag = tag;
            Font = Theme.Strong;
            Cursor = Cursors.Hand;
            AccessibleDescription = description;
            Margin = new Padding(0, 0, 0, 8);
            _titleHeight = TextRenderer.MeasureText("Ag", Theme.Strong).Height;
            var descriptionHeight = TextRenderer.MeasureText(description, Theme.Small, new Size(ContentWidth - TextLeft - PadX, 0),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
            Size = new Size(ContentWidth, PadY + _titleHeight + 2 + descriptionHeight + PadY);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent?.BackColor ?? Theme.Surface);
            Theme.Smooth(g);
            var on = Checked;
            var accent = Enabled ? Theme.Accent : Theme.Muted;

            var inset = on ? 0.75f : 0.5f;
            using (var path = Theme.RoundRect(new RectangleF(inset, inset, Width - 1f - inset * 2, Height - 1f - inset * 2), 8))
            {
                var fill = on ? Theme.Mix(Theme.Surface, Theme.Accent, Theme.Dark ? 0.10f : 0.05f)
                    : _hover && Enabled ? Theme.SurfaceAlt : Theme.Surface;
                var border = on ? accent : _hover && Enabled ? Theme.Mix(Theme.Border, Theme.Muted, 0.35f) : Theme.Border;
                using var brush = new SolidBrush(fill);
                using var pen = new Pen(border, on ? 1.5f : 1f);
                g.FillPath(brush, path);
                g.DrawPath(pen, path);
            }

            // Radio mark (Windows 11 style): ring when off, filled accent circle with a centre dot when on.
            var mark = new RectangleF(PadX, PadY + (_titleHeight - 18) / 2f, 18, 18);
            if (on)
            {
                using var outer = new SolidBrush(accent);
                using var inner = new SolidBrush(Theme.OnAccent);
                g.FillEllipse(outer, mark);
                g.FillEllipse(inner, RectangleF.Inflate(mark, -5f, -5f));
            }
            else
            {
                using var ring = new Pen(Theme.Dark ? Theme.Muted : Theme.Mix(Theme.Border, Theme.Muted, 0.55f), 1.2f);
                g.DrawEllipse(ring, RectangleF.Inflate(mark, -0.6f, -0.6f));
            }

            var textColor = Enabled ? Theme.Text : Theme.Muted;
            var textWidth = Width - TextLeft - PadX;
            TextRenderer.DrawText(g, Text, Theme.Strong, new Rectangle(TextLeft, PadY, textWidth, _titleHeight), textColor,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
            if (!string.IsNullOrEmpty(_tag))
                DrawTag(g, TextLeft + TextRenderer.MeasureText(Text, Theme.Strong).Width + 2);
            var descriptionTop = PadY + _titleHeight + 2;
            TextRenderer.DrawText(g, _description, Theme.Small, new Rectangle(TextLeft, descriptionTop, textWidth, Height - descriptionTop),
                Theme.Muted, TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);

            if (Focused && ShowFocusCues)
            {
                using var focus = new Pen(Color.FromArgb(150, Theme.Accent), 1.5f);
                using var ring = Theme.RoundRect(new RectangleF(3.5f, 3.5f, Width - 8f, Height - 8f), 6);
                g.DrawPath(focus, ring);
            }
        }

        /// <summary>Small accent pill after the title ("Recommended").</summary>
        private void DrawTag(Graphics g, int x)
        {
            var size = TextRenderer.MeasureText(_tag, Theme.Small);
            var pill = new Rectangle(x, PadY + (_titleHeight - 18) / 2, size.Width + 8, 18);
            using (var path = Theme.RoundRect(pill, 9))
            using (var brush = new SolidBrush(Color.FromArgb(Theme.Dark ? 48 : 26, Theme.Accent)))
                g.FillPath(brush, path);
            TextRenderer.DrawText(g, _tag, Theme.Small, pill, Theme.Dark ? Theme.Accent : Theme.Mix(Theme.Accent, Color.Black, 0.2f),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>Accent tile with an icon, shown left of the dialog title.</summary>
    private sealed class GlyphTile : Control, IThemed
    {
        private readonly string _glyph;

        public GlyphTile(string glyph)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            _glyph = glyph;
            Size = new Size(40, 40);
            Margin = new Padding(0, 2, 14, 0);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent?.BackColor ?? Theme.Surface);
            Theme.Smooth(g);
            using (var path = Theme.RoundRect(new RectangleF(0, 0, Width - 1, Height - 1), 10))
            using (var fill = new SolidBrush(Theme.AccentSoft))
                g.FillPath(fill, path);
            using var icon = Theme.Icon(15f);
            TextRenderer.DrawText(g, _glyph, icon, ClientRectangle, Theme.Accent,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    /// <summary>Inline error under the fields: tinted rounded box with a warning icon and wrapped text.</summary>
    private sealed class DialogNotice : Control, IThemed
    {
        private const int IconLeft = 12, TextLeft = 38, PadRight = 12, PadY = 9, MinHeight = 38;
        private int _textHeight;

        public DialogNotice(int width)
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            Font = Theme.Body;
            AccessibleRole = AccessibleRole.Alert;
            Size = new Size(width, MinHeight);
            Margin = new Padding(0, 14, 0, 0);
            Visible = false;
        }

        public void ShowMessage(string message)
        {
            Text = message;
            AccessibleName = message;
            _textHeight = TextRenderer.MeasureText(message, Font, new Size(Width - TextLeft - PadRight, 0),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
            Height = Math.Max(MinHeight, _textHeight + PadY * 2);
            Visible = true;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent?.BackColor ?? Theme.Surface);
            Theme.Smooth(g);
            var tone = Theme.Danger;
            using (var path = Theme.RoundRect(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 7))
            using (var fill = new SolidBrush(Color.FromArgb(Theme.Dark ? 36 : 18, tone)))
            using (var pen = new Pen(Color.FromArgb(Theme.Dark ? 110 : 80, tone)))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }

            var top = Math.Max(PadY, (Height - _textHeight) / 2);
            var line = TextRenderer.MeasureText("Ag", Font).Height;
            using (var icon = Theme.Icon(11f))
                TextRenderer.DrawText(g, Theme.GlyphWarning, icon, new Rectangle(IconLeft, top, 18, line), tone,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(TextLeft, top, Width - TextLeft - PadRight, Height - top), Theme.Text,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>Button bar at the bottom: slightly darker than the content, with a hairline on top. Buttons sit right.</summary>
    private sealed class DialogFooter : TableLayoutPanel, IThemed
    {
        public DialogFooter()
        {
            ColumnCount = 3;
            RowCount = 1;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            BackColor = Theme.Window;
            Margin = Padding.Empty;
            Padding = new Padding(28, 12, 20, 12); // + the buttons' own 8 px right margin = 28 px, like the content
            DoubleBuffered = true;
            ResizeRedraw = true;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, 0, 0, Width, 0);
        }
    }
}

internal sealed class AddProviderDialog : DialogBase
{
    private readonly ComboBox _preset = Kit.Combo(ContentWidth);
    private readonly TextBox _name = Kit.TextBox(width: ContentWidth);
    private readonly TextBox _key = Kit.TextBox(width: ContentWidth, password: true);
    private readonly LinkLabel _notes = new()
    {
        AutoSize = true,
        MaximumSize = new Size(ContentWidth, 0),
        Font = Theme.Small,
        ForeColor = Theme.Muted,
        BackColor = Color.Transparent,
        LinkColor = Theme.Accent,
        ActiveLinkColor = Theme.AccentHover,
        VisitedLinkColor = Theme.Accent,
        LinkBehavior = LinkBehavior.HoverUnderline,
        UseMnemonic = false,
        Margin = new Padding(0, 6, 0, 14),
    };

    public AddProviderDialog() : base("Add provider", "Add provider", "Add a provider",
        "Pick a template and paste your API key. You can change everything later.", Theme.GlyphProviders)
    {
        foreach (var p in Presets.All) _preset.Items.Add(p);
        _preset.AccessibleName = "Template";
        _preset.Margin = Padding.Empty;
        Body.Controls.Add(FieldLabel("Template"));
        Body.Controls.Add(_preset);
        // Room for two lines of notes plus the key link, so the dialog keeps its size when the template changes.
        _notes.MinimumSize = new Size(0, TextRenderer.MeasureText("Ag", Theme.Small).Height * 3);
        Body.Controls.Add(_notes);
        AddField("Display name", _name);
        AddField("API key", _key, "Optional. Saved encrypted in the key vault.");

        _preset.SelectedIndexChanged += (_, _) =>
        {
            if (_preset.SelectedItem is ProviderPreset p)
            {
                _name.Text = p.Name;
                ShowNotes(p);
            }
        };
        _notes.LinkClicked += (_, e) =>
        {
            if (e.Link?.LinkData is not string url) return;
            try { Ui.OpenUrl(url); }
            catch (Exception ex) { Ui.Error(this, ex); }
        };
        _preset.SelectedIndex = 1;
    }

    public ProviderPreset Preset => (ProviderPreset)_preset.SelectedItem!;
    public string ProviderName => _name.Text.Trim();
    public string ApiKey => _key.Text.Trim();

    /// <summary>The template's notes, plus a clickable "Get a key" address when the template has one.</summary>
    private void ShowNotes(ProviderPreset p)
    {
        var text = p.KeyPage.Length > 0 ? $"{p.Notes}\nGet a key: {p.KeyPage}" : p.Notes;
        _notes.Text = text;
        _notes.Links.Clear();
        if (p.KeyPage.Length > 0) _notes.Links.Add(text.Length - p.KeyPage.Length, p.KeyPage.Length, p.KeyPage);
    }

    protected override void OnOk()
    {
        if (ProviderName.Length == 0) { ShowError("Enter a display name.", _name); return; }
        Done();
    }
}

internal sealed class NewProfileDialog : DialogBase
{
    private readonly TextBox _name = Kit.TextBox("New profile", ContentWidth);
    private readonly ChoiceTile _official = new("Claude account", "Sign in with claude.ai, for example a second account.");
    private readonly ChoiceTile _thirdParty = new("Other providers (3P)", "No sign-in. Runs on ModelHop gateway.") { Checked = true };
    private readonly ComboBox _provider = Kit.Combo(ContentWidth);
    private const string FollowTray = "Follow the provider selected in the tray";

    public NewProfileDialog(IEnumerable<ProviderConfig> providers) : base("New Claude Desktop profile", "Create profile",
        "New Desktop profile", "Each profile has its own sessions, settings and sign-in. Several can be open at the same time.",
        Theme.GlyphDesktop)
    {
        AddField("Profile name", _name);
        Body.Controls.Add(FieldLabel("Type"));
        Body.Controls.Add(Choices(_official, _thirdParty));
        _provider.Items.Add(FollowTray);
        foreach (var p in providers) _provider.Items.Add(p);
        _provider.SelectedIndex = 0;
        AddField("Provider", _provider, "Only for 3P profiles.");
        _thirdParty.CheckedChanged += (_, _) => _provider.Enabled = _thirdParty.Checked;
        ActiveControl = _name;
    }

    public string ProfileName => _name.Text.Trim();
    public DesktopMode Mode => _thirdParty.Checked ? DesktopMode.ThirdParty : DesktopMode.Official;
    public string? ProviderId => Mode == DesktopMode.ThirdParty && _provider.SelectedItem is ProviderConfig p ? p.Id : null;

    protected override void OnOk()
    {
        if (ProfileName.Length == 0) { ShowError("Enter a profile name.", _name); return; }
        Done();
    }
}

internal sealed class TextPromptDialog : DialogBase
{
    private readonly TextBox _box;

    public TextPromptDialog(string title, string label, string initial = "") : base(title)
    {
        _box = Kit.TextBox(initial, ContentWidth);
        AddField(label, _box);
        ActiveControl = _box;
    }

    public string Value => _box.Text.Trim();

    protected override void OnOk()
    {
        if (Value.Length == 0) { ShowError("This cannot be empty.", _box); return; }
        Done();
    }
}

/// <summary>A small window that stays up while a long task runs and shows what it is doing. It closes by itself.</summary>
internal sealed class ProgressDialog : Form
{
    private readonly Label _status = new()
    {
        Text = "Starting…", AutoSize = false, AutoEllipsis = true, UseMnemonic = false, Font = Theme.Body,
        Location = new Point(24, 22), Size = new Size(420, 40),
    };
    private Exception? _error;
    private bool _done;

    private ProgressDialog(string title, Func<IProgress<string>, Task> work)
    {
        Text = title;
        Font = Theme.Body;
        BackColor = Theme.Surface;
        ForeColor = Theme.Text;
        Icon = IconFactory.Create(Theme.Accent);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ControlBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ClientSize = new Size(468, 104);
        _status.ForeColor = Theme.Text;
        Controls.Add(_status);
        Controls.Add(new ProgressBar
        {
            Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30, Location = new Point(24, 70), Size = new Size(420, 8),
        });
        HandleCreated += (_, _) => Theme.ApplyTitleBar(this);
        Shown += async (_, _) =>
        {
            try { await work(new Progress<string>(text => { if (!IsDisposed) _status.Text = text; })); }
            catch (Exception ex) { _error = ex; }
            _done = true;
            Close();
        };
        FormClosing += (_, e) => e.Cancel = !_done; // half a copy helps nobody
    }

    /// <summary>Runs <paramref name="work"/> behind the window; what it throws is thrown again here.</summary>
    public static void Run(IWin32Window? owner, string title, Func<IProgress<string>, Task> work)
    {
        using var dialog = new ProgressDialog(title, work);
        dialog.ShowDialog(owner);
        if (dialog._error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(dialog._error).Throw();
    }
}
