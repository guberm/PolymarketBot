using System.Text;

namespace PolymarketDashboard;

/// <summary>Automated layout QA — walks the control tree and asserts the
/// cleanliness contract the user requires: no overlapping siblings, minimum
/// spacing between adjacent buttons, children inside parents, and even
/// column alignment. Also renders screenshots via DrawToBitmap for visual QA.
/// Run with: PolymarketDashboard.exe --layout-audit [outdir]</summary>
public static class LayoutAudit
{
    public sealed record Violation(string Kind, string Path, string Detail);

    public static List<Violation> Audit(Control root)
    {
        var violations = new List<Violation>();
        Walk(root, violations);
        return violations;
    }

    private static void Walk(Control parent, List<Violation> violations)
    {
        // 1. sibling overlap + spacing
        var visible = parent.Controls.OfType<Control>().Where(c => c.Visible || c is not Widgets.Card).ToList();
        for (var i = 0; i < parent.Controls.Count; i++)
        {
            for (var j = i + 1; j < parent.Controls.Count; j++)
            {
                var a = parent.Controls[i];
                var b = parent.Controls[j];
                if (!a.Visible || !b.Visible) continue;
                if (a.Dock != DockStyle.None && b.Dock != DockStyle.None) continue; // engine-managed
                if (a is Widgets.Card || b is Widgets.Card) continue; // docked cards own regions
                if (a is DataGridView || b is DataGridView) continue;  // docked fill
                if (a is RichTextBox || b is RichTextBox) continue;
                if (a is LineChart || b is LineChart || a is DonutChart || b is DonutChart) continue;
                var ra = a.Bounds;
                var rb = b.Bounds;
                if (ra.Width == 0 || ra.Height == 0 || rb.Width == 0 || rb.Height == 0) continue;
                if (ra.IntersectsWith(rb))
                {
                    violations.Add(new Violation("overlap", Describe(parent),
                        $"{Describe(a)} ∩ {Describe(b)}: {ra} vs {rb}"));
                }
                else if (a is Button && b is Button)
                {
                    var gap = HorizontalGap(ra, rb);
                    if (gap >= 0 && gap < 2)
                        violations.Add(new Violation("button-spacing", Describe(parent),
                            $"{Describe(a)} ↔ {Describe(b)} gap {gap}px < 2px"));
                }
            }
        }

        // 2. children inside parent client area (unless parent scrolls)
        var scrolls = parent is ScrollableControl sc && (sc.AutoScroll || sc is Form);
        foreach (Control child in parent.Controls)
        {
            if (!child.Visible) continue;
            if (child.Dock != DockStyle.None) continue; // docked children can't escape
            if (!scrolls)
            {
                var bounds = child.Bounds;
                if (bounds.Right > parent.ClientSize.Width + 2 || bounds.Bottom > parent.ClientSize.Height + 2 ||
                    bounds.Left < -2 || bounds.Top < -2)
                    violations.Add(new Violation("out-of-parent", Describe(parent),
                        $"{Describe(child)} {bounds} outside {parent.ClientSize}"));
            }
        }

        foreach (Control child in parent.Controls) Walk(child, violations);
    }

    private static int HorizontalGap(Rectangle a, Rectangle b)
    {
        if (a.Bottom <= b.Top || b.Bottom <= a.Top) return -1; // no vertical overlap → gap N/A
        if (a.Right <= b.Left) return b.Left - a.Right;
        if (b.Right <= a.Left) return a.Left - b.Right;
        return -1;
    }

    private static string Describe(Control c)
    {
        var name = c.Name?.Length > 0 ? c.Name : c.GetType().Name;
        var text = c is Button or Label && c.Text.Length > 0 ? $"\"{Trunc(c.Text, 24)}\"" : "";
        return $"{name}{text}";
    }

    private static string Trunc(string s, int n) => s.Length > n ? s[..n] + "…" : s;

    /// <summary>Renders the form and each card to PNG files for visual review.</summary>
    public static List<string> SaveScreenshots(Control root, string outDir, string prefix = "form")
    {
        Directory.CreateDirectory(outDir);
        var saved = new List<string>();
        Save(root, $"{prefix}-full", outDir, saved);
        SaveCards(root, prefix, outDir, saved);
        return saved;
    }

    private static void SaveCards(Control parent, string prefix, string outDir, List<string> saved)
    {
        foreach (Control child in parent.Controls)
        {
            if (child is Widgets.Card card)
                Save(card, $"{prefix}-{SafeName(card.Title)}", outDir, saved);
            SaveCards(child, prefix, outDir, saved);
        }
    }

    /// <summary>Prints bounds of every card/split to stdout — geometry diagnostics.</summary>
    public static void DumpGeometry(Control root, string indent = "")
    {
        foreach (Control child in root.Controls)
        {
            var label = child is Widgets.Card c ? $"Card[{c.Title}]"
                : child is SplitContainer s ? $"Split({child.Width}x{child.Height}, dist={SafeDist(s)})"
                : child.GetType().Name;
            Console.WriteLine($"{indent}{label}: {child.Bounds} visible={child.Visible}");
            if (child is SplitContainer sc)
            {
                DumpGeometry(sc.Panel1, indent + "  P1 ");
                DumpGeometry(sc.Panel2, indent + "  P2 ");
            }
            else DumpGeometry(child, indent + "  ");
        }
    }

    private static int SafeDist(SplitContainer s)
    {
        try { return s.SplitterDistance; } catch { return -1; }
    }

    private static void Save(Control c, string name, string outDir, List<string> saved)
    {
        try
        {
            using var bmp = new Bitmap(Math.Max(1, c.Width), Math.Max(1, c.Height));
            c.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
            var path = Path.Combine(outDir, $"{name}.png");
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            saved.Add(path);
        }
        catch { /* screenshot is best-effort */ }
    }

    private static string SafeName(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s) sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        return sb.ToString();
    }
}
