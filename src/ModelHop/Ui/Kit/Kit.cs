namespace ModelHop.Ui;

/// <summary>
/// Building blocks for pages. Typical page:
/// <code>
/// var page = Kit.Page(this, "Providers", "Model providers and their API keys");
/// page.Controls.Add(new Card("Connection", "Where requests go").Add(form));
/// page.Controls.Add(Kit.Columns(cardA, cardB));
/// </code>
/// </summary>
internal static class Kit
{
    /// <summary>Adds a scrolling page body with a title and subtitle to <paramref name="owner"/>; add cards to the result.</summary>
    public static PageHost Page(Control owner, string title, string subtitle)
    {
        var host = new PageHost();
        // UseMnemonic off: a title such as "Rules & plugins" keeps its "&".
        host.Controls.Add(new Label { Text = title, UseMnemonic = false, AutoSize = true, Font = Theme.Title, ForeColor = Theme.Text, BackColor = Theme.Window, Margin = new Padding(0, 0, 0, 2) });
        host.Controls.Add(new Label
        {
            Text = subtitle, UseMnemonic = false, AutoSize = true, MaximumSize = new Size(900, 0), Font = Theme.Body, ForeColor = Theme.Muted,
            BackColor = Theme.Window, Margin = new Padding(0, 0, 0, 18),
        });
        owner.BackColor = Theme.Window;
        owner.Controls.Add(host);
        return host;
    }

    /// <summary>Equal-width columns of cards (dashboard rows). Stretched to the page width by <see cref="PageHost"/>.</summary>
    public static TableLayoutPanel Columns(params Control[] cells)
    {
        var t = new TableLayoutPanel
        {
            ColumnCount = cells.Length,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Window,
            Margin = Padding.Empty,
        };
        for (var i = 0; i < cells.Length; i++)
        {
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / cells.Length));
            cells[i].Dock = DockStyle.Fill;
            cells[i].Margin = new Padding(i == 0 ? 0 : 8, 0, i == cells.Length - 1 ? 0 : 8, 16);
            t.Controls.Add(cells[i], i, 0);
        }
        return t;
    }

    public static FlowLayoutPanel Row(params Control[] controls)
    {
        var p = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = new Padding(0, 2, 0, 2),
            BackColor = Color.Transparent,
        };
        p.Controls.AddRange(controls);
        return p;
    }

    public static FlowLayoutPanel Stack(params Control[] controls)
    {
        var p = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            FlowDirection = FlowDirection.TopDown,
            Margin = Padding.Empty,
            BackColor = Color.Transparent,
        };
        p.Controls.AddRange(controls);
        return p;
    }

    public static KitButton Button(string text, EventHandler onClick, ButtonKind kind = ButtonKind.Secondary, string? glyph = null)
    {
        var b = new KitButton { Text = text, Kind = kind, Glyph = glyph };
        b.Click += onClick;
        return b;
    }

    public static Label Label(string text, Font? font = null, Color? color = null, int maxWidth = 820) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(maxWidth, 0),
        Font = font ?? Theme.Body,
        ForeColor = color ?? Theme.Text,
        BackColor = Color.Transparent,
        Margin = new Padding(0, 4, 0, 4),
    };

    public static Label Muted(string text, int maxWidth = 820) => Label(text, Theme.Small, Theme.Muted, maxWidth);
    public static Label Strong(string text) => Label(text, Theme.Strong);
    public static Label Section(string text) => Label(text, Theme.Section);

    /// <summary>Label/field grid. Use <see cref="Field"/> to add rows.</summary>
    public static TableLayoutPanel Form(int fieldWidth = 460)
    {
        var t = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 2, 0, 2),
        };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, fieldWidth));
        return t;
    }

    public static void Field(TableLayoutPanel form, string label, Control field, string? hint = null)
    {
        var row = form.RowCount++;
        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(new Label
        {
            Text = label, AutoSize = true, Font = Theme.Body, ForeColor = Theme.Mix(Theme.Text, Theme.Muted, 0.3f),
            BackColor = Color.Transparent, Anchor = AnchorStyles.Left, Margin = new Padding(0, 8, 12, 4),
        }, 0, row);
        field.Margin = new Padding(0, 4, 0, 4);
        if (hint is null)
        {
            field.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            form.Controls.Add(field, 1, row);
            return;
        }
        var stack = Stack(field, Muted(hint, 460));
        form.Controls.Add(stack, 1, row);
    }

    /// <summary>Thin horizontal rule inside a card.</summary>
    public static Control Divider(int width = 820) => new Panel
    {
        Height = 1, Width = width, BackColor = Theme.Border, Margin = new Padding(0, 10, 0, 10),
    };

    /// <summary>Text box styled for the theme.</summary>
    public static TextBox TextBox(string text = "", int width = 420, bool password = false) => new()
    {
        Text = text, Width = width, Font = Theme.Body, UseSystemPasswordChar = password,
        BackColor = Theme.SurfaceAlt, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle,
    };

    public static ComboBox Combo(int width = 420, bool editable = false) => new()
    {
        Width = width, Font = Theme.Body, DropDownStyle = editable ? ComboBoxStyle.DropDown : ComboBoxStyle.DropDownList,
        FlatStyle = FlatStyle.Flat, BackColor = Theme.SurfaceAlt, ForeColor = Theme.Text,
    };
}
