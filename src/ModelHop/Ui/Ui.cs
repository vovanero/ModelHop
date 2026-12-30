using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace ModelHop.Ui;

internal static class Ui
{
    public static Font Base => Theme.Body;
    public static Font Bold => Theme.Strong;
    public static Font Title => Theme.Title;
    public static Font Mono => Theme.Mono;
    public static Color Muted => Theme.Muted;
    public static Color Good => Theme.Success;
    public static Color Warn => Theme.Warning;
    public static Color Bad => Theme.Danger;

    public static Label Text(string text, Font? font = null, Color? color = null, int maxWidth = 760) => new()
    {
        Text = text,
        AutoSize = true,
        MaximumSize = new Size(maxWidth, 0),
        Font = font ?? Base,
        ForeColor = color ?? Theme.Text,
        BackColor = Color.Transparent,
        Margin = new Padding(0, 4, 3, 4),
    };

    public static Label Heading(string text) => Text(text, Title, null);
    public static Label Hint(string text, int maxWidth = 760) => Text(text, Base, Muted, maxWidth);

    public static KitButton Button(string text, EventHandler onClick, bool primary = false) =>
        Kit.Button(text, onClick, primary ? ButtonKind.Primary : ButtonKind.Secondary);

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

    /// <summary>Vertical stack that fills the page, scrolls, and stretches cards to the page width.</summary>
    public static FlowLayoutPanel Stack() => new PageHost();

    /// <summary>Two-column label/field grid.</summary>
    public static TableLayoutPanel Form(int fieldWidth = 520)
    {
        var t = new TableLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            Margin = new Padding(0, 4, 0, 4),
            BackColor = Color.Transparent,
        };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, fieldWidth));
        return t;
    }

    public static void AddRow(TableLayoutPanel t, string label, Control field)
    {
        var row = t.RowCount++;
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var l = Text(label);
        l.Anchor = AnchorStyles.Left;
        t.Controls.Add(l, 0, row);
        field.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        field.Margin = new Padding(3, 3, 3, 3);
        t.Controls.Add(field, 1, row);
    }

    /// <summary>A titled card (kept under the old name so existing pages use the new look).</summary>
    public static Card Group(string title, Control content, int width = 800)
    {
        var card = new Card(title);
        content.Dock = DockStyle.None;
        content.BackColor = Color.Transparent;
        card.Add(content);
        return card;
    }

    public static TextBox Box(string text = "", int width = 500, bool password = false) => Kit.TextBox(text, width, password);

    /// <summary>Set at start: every error shown to the person also goes to the log.</summary>
    public static Action<string>? ErrorShown;

    public static void Error(IWin32Window? owner, Exception ex) => Error(owner, ex.Message);

    public static void Error(IWin32Window? owner, string message)
    {
        ErrorShown?.Invoke(message);
        MessageBox.Show(owner, message, "ModelHop", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    public static void Info(IWin32Window? owner, string message) =>
        MessageBox.Show(owner, message, "ModelHop", MessageBoxButtons.OK, MessageBoxIcon.Information);

    public static bool Confirm(IWin32Window? owner, string message) =>
        MessageBox.Show(owner, message, "ModelHop", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

    public static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    public static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    public static string FormatTokens(long n) => n switch
    {
        >= 1_000_000 => $"{n / 1_000_000.0:0.0}M",
        >= 1_000 => $"{n / 1_000.0:0.0}K",
        _ => n.ToString(),
    };
}

/// <summary>
/// Search-as-you-type for long model lists: every typed word must appear somewhere in the id
/// ("kimi" finds "anthropic/moonshotai/kimi-k2"), best matches first.
/// </summary>
internal static class ComboSearch
{
    public static void Attach(ComboBox box, Func<IReadOnlyList<string>> source)
    {
        box.AutoCompleteMode = AutoCompleteMode.None;
        box.MaxDropDownItems = 20;
        var typing = false;
        box.TextUpdate += (_, _) =>
        {
            typing = true; // the list opens from here too, and must keep what was typed for
            try { Fill(box, source(), box.Text, keepOpen: true); }
            finally { typing = false; }
        };
        // Opened with the arrow or F4: every model. A list narrowed down to the name already in the box looked empty.
        box.DropDown += (_, _) => { if (!typing) Fill(box, source(), "", keepOpen: false); };
    }

    private static void Fill(ComboBox box, IReadOnlyList<string> all, string query, bool keepOpen)
    {
        if (all.Count == 0) return;
        var text = box.Text;
        var caret = box.SelectionStart;
        var terms = query.ToLowerInvariant().Split(new[] { ' ', '/' }, StringSplitOptions.RemoveEmptyEntries);
        var matches = (terms.Length == 0
                ? all.OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                : all.Where(m => terms.All(t => m.Contains(t, StringComparison.OrdinalIgnoreCase)))
                    .OrderBy(m => Rank(m, terms))
                    .ThenBy(m => m.Contains(":free", StringComparison.OrdinalIgnoreCase))
                    .ThenBy(m => m.Length)
                    .ThenBy(m => m, StringComparer.OrdinalIgnoreCase))
            .Take(2000)
            .Cast<object>()
            .ToArray();

        box.BeginUpdate();
        box.Items.Clear();
        box.Items.AddRange(matches);
        box.EndUpdate();
        if (keepOpen)
        {
            box.DroppedDown = matches.Length > 0;
            Cursor.Current = Cursors.Default;
            box.Text = text;
            box.SelectionStart = Math.Min(caret, text.Length);
            box.SelectionLength = 0;
        }
    }

    /// <summary>0 = model name starts with the first word, 1 = name contains it, 2 = only the vendor path does.</summary>
    private static int Rank(string model, string[] terms)
    {
        if (terms.Length == 0) return 0;
        var name = model.Contains('/') ? model[(model.LastIndexOf('/') + 1)..] : model;
        if (name.StartsWith(terms[0], StringComparison.OrdinalIgnoreCase)) return 0;
        return name.Contains(terms[0], StringComparison.OrdinalIgnoreCase) ? 1 : 2;
    }
}

/// <summary>Draws the tray icon: a rounded square in a status colour with a letter.</summary>
internal static class IconFactory
{
    private static readonly Dictionary<string, Icon> Cache = new();

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    public static Icon Create(Color color, string letter = "M")
    {
        var key = color.ToArgb() + letter;
        if (Cache.TryGetValue(key, out var cached)) return cached;
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var path = new GraphicsPath();
            const int r = 9;
            path.AddArc(1, 1, r * 2, r * 2, 180, 90);
            path.AddArc(30 - r * 2, 1, r * 2, r * 2, 270, 90);
            path.AddArc(30 - r * 2, 30 - r * 2, r * 2, r * 2, 0, 90);
            path.AddArc(1, 30 - r * 2, r * 2, r * 2, 90, 90);
            path.CloseFigure();
            using var fill = new SolidBrush(color);
            g.FillPath(fill, path);
            using var font = new Font("Segoe UI Semibold", 15f, FontStyle.Bold, GraphicsUnit.Pixel);
            var size = g.MeasureString(letter, font);
            g.DrawString(letter, font, Brushes.White, (32 - size.Width) / 2 + 0.5f, (32 - size.Height) / 2 + 0.5f);
        }
        var handle = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(handle).Clone();
        DestroyIcon(handle);
        Cache[key] = icon;
        return icon;
    }
}
