using System.Drawing;

namespace PolymarketDashboard;

/// <summary>Design-system contract for the native dashboard.
/// Tokens mirror dashboard/styles.css (dark + light) on the 8px grid.
/// Every layout metric must come from here — no magic numbers in forms.</summary>
public static class Theme
{
    // 8px spacing grid
    public const int PadXs = 4;
    public const int PadS = 8;
    public const int PadM = 12;
    public const int PadL = 16;
    public const int CardGap = 8;       // distance between cards / buttons
    public const int BtnGap = 6;        // minimum distance between adjacent buttons
    public const int ControlH = 30;     // standard button height
    public const int InputH = 26;       // standard input height
    public const int CardPad = 10;      // padding inside a card
    public const int HeaderH = 46;
    public const int StatsH = 106;
    public const int Splitter = 6;      // splitter width, same as .rh

    public static Font Ui = new("Segoe UI", 9F);
    public static Font UiBold = new("Segoe UI", 9F, FontStyle.Bold);
    public static Font UiSmall = new("Segoe UI", 8F);
    public static Font UiTitle = new("Segoe UI", 9.5F, FontStyle.Bold);
    public static Font UiBig = new("Segoe UI", 15F, FontStyle.Bold);
    public static Font Mono = new("Consolas", 9F);
    public static Font MonoSmall = new("Consolas", 8.5F);
    public static Font MonoTiny = new("Consolas", 8F);

    // Palette — dark defaults, light overrides via Light()
    // Dark palette lifted ~+12 brightness — pure #0a0e1a read as "too dark"
    public static Color Bg = Color.FromArgb(22, 28, 44);
    public static Color Bg1 = Color.FromArgb(28, 35, 55);
    public static Color Bg2 = Color.FromArgb(34, 43, 66);
    public static Color Bg3 = Color.FromArgb(42, 52, 79);
    public static Color Border = Color.FromArgb(52, 66, 96);
    public static Color Border2 = Color.FromArgb(62, 78, 112);
    public static Color Text = Color.FromArgb(212, 223, 240);
    public static Color Text2 = Color.FromArgb(150, 166, 188);
    public static Color Text3 = Color.FromArgb(118, 136, 160);
    public static Color Green = Color.FromArgb(16, 185, 129);
    public static Color Green2 = Color.FromArgb(6, 95, 70);
    public static Color Red = Color.FromArgb(239, 68, 68);
    public static Color Red2 = Color.FromArgb(127, 29, 29);
    public static Color Amber = Color.FromArgb(245, 158, 11);
    public static Color Amber2 = Color.FromArgb(120, 53, 15);
    public static Color Blue = Color.FromArgb(59, 130, 246);
    public static Color Blue2 = Color.FromArgb(30, 58, 95);
    public static Color Purple = Color.FromArgb(139, 92, 246);
    public static Color Cyan = Color.FromArgb(6, 182, 212);

    public static bool IsLight;

    public static void Apply(bool light)
    {
        IsLight = light;
        if (!light) return;
        Bg = Color.FromArgb(240, 242, 245);
        Bg1 = Color.White;
        Bg2 = Color.FromArgb(248, 249, 252);
        Bg3 = Color.FromArgb(237, 240, 247);
        Border = Color.FromArgb(220, 227, 239);
        Border2 = Color.FromArgb(200, 209, 224);
        Text = Color.FromArgb(26, 34, 53);
        Text2 = Color.FromArgb(74, 95, 122);
        Text3 = Color.FromArgb(136, 152, 170);
        Green2 = Color.FromArgb(209, 250, 229);
        Red2 = Color.FromArgb(254, 226, 226);
        Amber2 = Color.FromArgb(254, 243, 199);
        Blue2 = Color.FromArgb(219, 234, 254);
    }

    /// <summary>Inputs and check controls do not inherit the ambient palette —
    /// without this they render white-on-dark / black-on-dark. Call after creation.</summary>
    public static void Style(Control c)
    {
        switch (c)
        {
            case TextBox tb:
                tb.BackColor = Bg3;
                tb.ForeColor = Text;
                tb.BorderStyle = BorderStyle.FixedSingle;
                break;
            case ComboBox cb:
                cb.BackColor = Bg3;
                cb.ForeColor = Text;
                cb.FlatStyle = FlatStyle.Flat;
                break;
            case CheckBox or RadioButton:
                c.ForeColor = Text;
                break;
        }
    }

    // ── dark scrollbars: WinForms scrollbars are always system-light; the
    // uxtheme "DarkMode_Explorer" variant themes them on Win10 1809+ ──
    [System.Runtime.InteropServices.DllImport("uxtheme.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hWnd, string? subAppName, string? subIdList);

    /// <summary>Themes scrollbars of scrollable controls to match the current
    /// palette. Re-apply after handle recreation and on theme switch.</summary>
    public static void ApplyScrollbars(Control root)
    {
        var theme = IsLight ? "Explorer" : "DarkMode_Explorer";
        ApplyRecursive(root, theme);
    }

    private static void ApplyRecursive(Control root, string theme)
    {
        foreach (Control c in root.Controls)
        {
            if (c is DataGridView or RichTextBox)
            {
                void Apply(object? s, EventArgs e) => SetWindowTheme(c.Handle, theme, null);
                c.HandleCreated += Apply;
                if (c.IsHandleCreated) Apply(null, EventArgs.Empty);
            }
            else if (c is ScrollableControl sc2 && sc2.AutoScroll)
            {
                void Apply(object? s, EventArgs e) => SetWindowTheme(c.Handle, theme, null);
                c.HandleCreated += Apply;
                if (c.IsHandleCreated) Apply(null, EventArgs.Empty);
            }
            ApplyRecursive(c, theme);
        }
    }

    public static readonly string[] CatPalette =
    {
        "#3b82f6","#10b981","#f59e0b","#ef4444","#8b5cf6",
        "#06b6d4","#f97316","#ec4899","#6366f1","#84cc16",
    };

    public static Color FromHex(string hex)
    {
        hex = hex.TrimStart('#');
        return Color.FromArgb(
            Convert.ToInt32(hex[..2], 16),
            Convert.ToInt32(hex[2..4], 16),
            Convert.ToInt32(hex[4..6], 16));
    }
}
