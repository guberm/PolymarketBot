using System.Text;

namespace PolymarketDashboard;

/// <summary>
/// Measures the built form instead of guessing from screenshots: every control's bounds,
/// flagged when it escapes its parent or collapses, plus per-pane overflow of scrollables.
/// </summary>
internal static class LayoutReport
{
    public static int Run(string outPath, int width, int height)
    {
        MainForm.SkipAutoClamp = true;
        var form = new MainForm();
        form.Show();
        form.MinimumSize = Size.Empty;
        form.SetBounds(0, 0, width, height);
        var deadline = DateTime.UtcNow.AddMilliseconds(1200);
        while (DateTime.UtcNow < deadline) Application.DoEvents();

        var sb = new StringBuilder();
        sb.AppendLine($"form={form.Width}x{form.Height} client={form.ClientSize.Width}x{form.ClientSize.Height}");
        var problems = 0;

        var formClient = form.ClientSize;
        void Walk(Control parent, int depth, int absTop)
        {
            foreach (Control c in parent.Controls)
            {
                var childTop = absTop + c.Top;
                var pad = new string(' ', depth * 2);
                var kind = c.GetType().Name;
                var label = c is Widgets.Card card ? $"\"{card.Title}\"" : c.Text is { Length: > 0 } t ? $"\"{t}\"" : "";
                var flags = new List<string>();
                // framework scrollbars of a grid and empty flow panels are not defects
                if (!c.Visible) goto Emit;   // hidden controls are intentional, not defects
                if (c is ScrollBar) goto Emit;
                if (c is FlowLayoutPanel { Controls.Count: 0 }) goto Emit;
                if (!c.Visible) flags.Add("hidden");
                // an empty label legitimately measures 0 until it has text — not a defect
                var emptyLabel = c is Label { Text.Length: 0 };
                if (!emptyLabel && (c.Width <= 0 || c.Height <= 0)) flags.Add("zero");
                if (c.Right > parent.ClientSize.Width + 1 || c.Bottom > parent.ClientSize.Height + 1 ||
                    c.Left < -1 || c.Top < -1)
                    flags.Add($"escapes parent {parent.ClientSize.Width}x{parent.ClientSize.Height}");
                if (c is ScrollableControl { AutoScroll: false } sc && sc.DisplayRectangle.Height > sc.ClientSize.Height + 2)
                    flags.Add($"content {sc.DisplayRectangle.Height} > client {sc.ClientSize.Height}");
                if (c.Bottom + absTop > formClient.Height + 1)
                    flags.Add($"below viewport (bottom {c.Bottom + absTop} > {formClient.Height})");
                if (c is Label { AutoEllipsis: true } lbl && lbl.Text.Length > 0 &&
                    TextRenderer.MeasureText(lbl.Text, lbl.Font).Width > lbl.Width + 2)
                    flags.Add($"text elided (\"{lbl.Text}\")");
                if (c is DataGridView g && g.Columns.Count > 0)
                {
                    var total = g.Columns.Cast<DataGridViewColumn>().Where(col => col.Visible).Sum(col => col.Width);
                    if (total > g.ClientSize.Width) flags.Add($"columns {total} > client {g.ClientSize.Width}");
                }
            Emit:
                var extra = c is SplitContainer sp ? $" split={sp.SplitterDistance} of {(sp.Orientation == Orientation.Vertical ? sp.Width : sp.Height)}" : "";
                if (flags.Count > 0) problems++;
                sb.AppendLine($"{pad}{kind} {label} bounds={c.Left},{c.Top} {c.Width}x{c.Height}{extra}" +
                              (flags.Count > 0 ? "  << " + string.Join("; ", flags) : ""));
                Walk(c, depth + 1, childTop);
            }
        }

        Walk(form, 0, 0);

        // refresh cost: file-watcher bursts and the 8s timer both go through RefreshAll
        var sw = new System.Diagnostics.Stopwatch();
        var runs = 5;
        // clear the render signature so every run does the full work, not the early-out
        var sigField = typeof(MainForm).GetField("_lastRenderSig",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        sw.Start();
        for (var i = 0; i < runs; i++)
        {
            sigField?.SetValue(form, null);
            form.RefreshAll().GetAwaiter().GetResult();
        }
        sw.Stop();
        sb.AppendLine($"refresh_ms_avg={sw.ElapsedMilliseconds / (double)runs:F1} over {runs} runs");
        sb.Insert(0, $"problems={problems}\n");
        File.WriteAllText(outPath, sb.ToString());
        form.Close();
        Console.WriteLine($"problems={problems} report={outPath}");
        return 0;
    }
}
