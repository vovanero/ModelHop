using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ModelHop.Ui;

/// <summary>Colours, fonts and drawing helpers shared by every screen. Light and dark palettes.</summary>
internal static class Theme
{
    public static bool Dark { get; private set; }

    // ---- palette (set by Apply(dark)) ----
    public static Color Window { get; private set; }      // page background
    public static Color Sidebar { get; private set; }     // navigation background
    public static Color Surface { get; private set; }     // cards
    public static Color SurfaceAlt { get; private set; }  // inputs, table header, hover
    public static Color Border { get; private set; }
    public static Color Text { get; private set; }
    public static Color Muted { get; private set; }
    public static Color Accent { get; private set; }
    public static Color AccentHover { get; private set; }
    public static Color AccentSoft { get; private set; }  // selected nav, soft fills
    public static Color OnAccent { get; private set; }    // text on accent
    public static Color Success { get; private set; }
    public static Color Warning { get; private set; }
    public static Color Danger { get; private set; }
    public static Color Info { get; private set; }

    // ---- fonts ----
    public static readonly string UiFamily = PickFamily("Segoe UI Variable Text", "Segoe UI");
    public static readonly string DisplayFamily = PickFamily("Segoe UI Variable Display", "Segoe UI Semibold", "Segoe UI");
    public static readonly string IconFamily = PickFamily("Segoe Fluent Icons", "Segoe MDL2 Assets");
    public static readonly string MonoFamily = PickFamily("Cascadia Mono", "Consolas");

    public static readonly Font Body = new(UiFamily, 9.75f);
    public static readonly Font Small = new(UiFamily, 8.75f);
    public static readonly Font Strong = new(UiFamily, 9.75f, FontStyle.Bold);
    public static readonly Font Section = new(DisplayFamily, 11.5f, FontStyle.Bold);
    public static readonly Font Title = new(DisplayFamily, 18f, FontStyle.Bold);
    public static readonly Font Stat = new(DisplayFamily, 20f, FontStyle.Bold);
    public static readonly Font Mono = new(MonoFamily, 9f);
    public static Font Icon(float size = 11f) => new(IconFamily, size);

    // ---- common glyphs (Segoe Fluent Icons / MDL2 Assets) ----
    public const string GlyphHome = "", GlyphProviders = "", GlyphDesktop = "", GlyphCode = "",
        GlyphTraffic = "", GlyphPrivacy = "", GlyphSettings = "", GlyphPlay = "", GlyphStop = "",
        GlyphAdd = "", GlyphDelete = "", GlyphFolder = "", GlyphRefresh = "", GlyphCheck = "",
        GlyphWarning = "", GlyphKey = "", GlyphLink = "", GlyphCopy = "", GlyphSave = "",
        GlyphSearch = "", GlyphTerminal = "", GlyphShortcut = "", GlyphMore = "", GlyphShield = "",
        GlyphLock = "", GlyphUnlock = "", GlyphGateway = "", GlyphSparkle = "", GlyphDownload = "";

    public const string GlyphLog = "\uE9D9";
    public const string GlyphRules = "";
    public const string GlyphPerson = "\uE77B", GlyphWork = "\uE821", GlyphSwitch = "\uE8AB", GlyphOpened = "\uE70D", GlyphClosed = "\uE76C";

    static Theme() => Apply(false); // light until Program applies the configured theme

    public static bool ResolveDark(Core.ThemePreference mode) => mode switch
    {
        Core.ThemePreference.Dark => true,
        Core.ThemePreference.Light => false,
        _ => SystemUsesDark(),
    };

    public static bool SystemUsesDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    /// <summary>Native control colours (combo boxes, scrollbars, number boxes). Call once, before the first window is created.</summary>
    public static void ApplyNativeColorMode()
    {
#pragma warning disable WFO5001 // experimental WinForms dark mode
        Application.SetColorMode(Dark ? SystemColorMode.Dark : SystemColorMode.Classic);
#pragma warning restore WFO5001
    }

    public static void Apply(bool dark)
    {
        Dark = dark;
        if (dark)
        {
            Window = Color.FromArgb(24, 24, 27);
            Sidebar = Color.FromArgb(18, 18, 20);
            Surface = Color.FromArgb(32, 32, 36);
            SurfaceAlt = Color.FromArgb(42, 42, 47);
            Border = Color.FromArgb(56, 56, 62);
            Text = Color.FromArgb(244, 244, 245);
            Muted = Color.FromArgb(161, 161, 170);
            Accent = Color.FromArgb(157, 140, 245);
            AccentHover = Color.FromArgb(173, 158, 248);
            AccentSoft = Color.FromArgb(48, 157, 140, 245);
            OnAccent = Color.FromArgb(24, 24, 27);
            Success = Color.FromArgb(74, 222, 128);
            Warning = Color.FromArgb(251, 191, 36);
            Danger = Color.FromArgb(248, 113, 113);
            Info = Color.FromArgb(96, 165, 250);
        }
        else
        {
            Window = Color.FromArgb(246, 246, 248);
            Sidebar = Color.FromArgb(239, 239, 242);
            Surface = Color.White;
            SurfaceAlt = Color.FromArgb(244, 244, 246);
            Border = Color.FromArgb(226, 226, 232);
            Text = Color.FromArgb(24, 24, 27);
            Muted = Color.FromArgb(113, 113, 122);
            Accent = Color.FromArgb(104, 81, 214);
            AccentHover = Color.FromArgb(88, 66, 190);
            AccentSoft = Color.FromArgb(36, 104, 81, 214);
            OnAccent = Color.White;
            Success = Color.FromArgb(22, 163, 74);
            Warning = Color.FromArgb(202, 138, 4);
            Danger = Color.FromArgb(220, 38, 38);
            Info = Color.FromArgb(37, 99, 235);
        }
    }

    /// <summary>Tone colour used by badges, status dots and stat tiles.</summary>
    public static Color ToneColor(Tone tone) => tone switch
    {
        Tone.Success => Success,
        Tone.Warning => Warning,
        Tone.Danger => Danger,
        Tone.Info => Info,
        Tone.Accent => Accent,
        _ => Muted,
    };

    /// <summary>First opaque background up the parent chain (rows and stacks are often transparent).</summary>
    public static Color BackOf(Control control, Color? fallback = null)
    {
        for (var p = control.Parent; p is not null; p = p.Parent)
            if (p.BackColor.A == 255) return p.BackColor;
        return fallback ?? Surface;
    }

    public static Color Mix(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    public static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Max(1f, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void Smooth(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
    }

    /// <summary>
    /// Colours standard WinForms controls inside <paramref name="root"/> (kit controls paint themselves).
    /// Inputs get SurfaceAlt, everything else the background of the card or page they sit on.
    /// </summary>
    public static void Style(Control root, Color? background = null)
    {
        var bg = background ?? root.BackColor;
        foreach (Control c in root.Controls)
        {
            switch (c)
            {
                case Card card:
                    Style(card, Surface);
                    continue;
                case IThemed:
                    continue;
                case TextBox or ComboBox or NumericUpDown or ListBox or CheckedListBox:
                    c.BackColor = SurfaceAlt;
                    c.ForeColor = Text;
                    if (c is ComboBox cb) cb.FlatStyle = FlatStyle.Flat;
                    if (c is TextBox tb) tb.BorderStyle = BorderStyle.FixedSingle;
                    if (c is ListBox lb) lb.BorderStyle = BorderStyle.None;
                    break;
                case ListView lv:
                    lv.BackColor = Surface;
                    lv.ForeColor = Text;
                    lv.BorderStyle = BorderStyle.None;
                    break;
                case Label or CheckBox or RadioButton:
                    c.BackColor = Color.Transparent;
                    if (c.ForeColor == SystemColors.ControlText || c.ForeColor == Color.Black || c.ForeColor == Color.White ||
                        c.ForeColor == Color.FromArgb(24, 24, 27) || c.ForeColor == Color.FromArgb(244, 244, 245))
                        c.ForeColor = Text;
                    break;
                default:
                    c.BackColor = bg;
                    c.ForeColor = Text;
                    break;
            }
            if (c.HasChildren) Style(c, c is TextBox or ComboBox ? SurfaceAlt : bg);
        }
    }

    // ---- dark title bar / scrollbars (Windows 10 1809+) ----
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? app, string? idList);

    public static void ApplyTitleBar(Form form)
    {
        try
        {
            var on = Dark ? 1 : 0;
            DwmSetWindowAttribute(form.Handle, 20, ref on, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            var corner = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(form.Handle, 33, ref corner, sizeof(int));
        }
        catch { /* older Windows */ }
    }

    /// <summary>Dark scrollbars for scrollable native controls.</summary>
    public static void DarkScrollbars(Control c)
    {
        if (!Dark) return;
        try { SetWindowTheme(c.Handle, "DarkMode_Explorer", null); } catch { }
    }

    private static string PickFamily(params string[] names)
    {
        using var installed = new InstalledFontCollection();
        foreach (var n in names)
            if (installed.Families.Any(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase))) return n;
        return names[^1];
    }
}

public enum Tone { Neutral, Success, Warning, Danger, Info, Accent }

/// <summary>Marker for kit controls that paint themselves (Theme.Style leaves them alone).</summary>
internal interface IThemed { }
