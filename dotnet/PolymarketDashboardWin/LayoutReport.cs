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
        // SetBounds alone was clamped (the audit rendered at the session-0 screen size);
        // setting ClientSize directly gives the requested content size
        form.ClientSize = new Size(width, height);
        // docked children kept the pre-clamp width until the layout was forced
        form.PerformLayout();
        Application.DoEvents();
        form.PerformLayout();
        var sb = new StringBuilder();
        var problems = 0;
        sb.AppendLine($"form={form.Width}x{form.Height} client={form.ClientSize.Width}x{form.ClientSize.Height}");
        // Apply persisted tile visibility as the live UI does after the user clicks Tiles;
        // otherwise this report always audits the default all-visible layout.
        typeof(MainForm).GetMethod("ApplyTileVisibility",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.Invoke(form, null);
        form.PerformLayout();
        Application.DoEvents();
        var deadline = DateTime.UtcNow.AddMilliseconds(1200);
        while (DateTime.UtcNow < deadline) Application.DoEvents();

        // Regression gate: both chart tiles hidden must collapse the outer charts pane.
        var tileField = typeof(MainForm).GetField("_tiles",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (tileField?.GetValue(form) is IDictionary<string, Widgets.Card> tiles &&
            tiles.TryGetValue("pnl", out var pnl) && tiles.TryGetValue("category", out var category) &&
            !pnl.Visible && !category.Visible)
        {
            var ancestors = new HashSet<Control>();
            for (Control? c = pnl; c is not null; c = c.Parent) ancestors.Add(c);
            SplitContainer? chartSplit = null;
            for (Control? c = category; c is not null; c = c.Parent)
                if (c is SplitContainer candidate && ancestors.Contains(candidate)) { chartSplit = candidate; break; }
            if (chartSplit?.Parent is SplitterPanel innerPanel && innerPanel.Parent is SplitContainer outer &&
                ReferenceEquals(outer.Panel1, innerPanel) && !outer.Panel1Collapsed)
            {
                problems++;
                sb.AppendLine($"TILE_GAP: pnl/category hidden, but parent stack reserves {outer.Panel1.Height}px");
            }
        }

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
                var hiddenMark = c.Visible ? "" : " [hidden]";
                if (c is ScrollBar) goto Emit;
                if (c is FlowLayoutPanel { Controls.Count: 0 }) goto Emit;
                // hidden tiles are a layout choice, not a defect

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
                if (c is SplitContainer mainSplit && ReferenceEquals(parent, form) &&
                    mainSplit.Orientation == Orientation.Vertical && mainSplit.Panel2.ClientSize.Width < 650)
                    flags.Add($"risk sidebar too narrow ({mainSplit.Panel2.ClientSize.Width}px < 650px)");
                if (c is Widgets.RiskMeter && c.Height < 34)
                    flags.Add($"risk text/bar row too short ({c.Height}px < 34px)");
                if (c is DataGridView g && g.Columns.Count > 0)
                {
                    var total = g.Columns.Cast<DataGridViewColumn>().Where(col => col.Visible).Sum(col => col.Width);
                    if (total > g.ClientSize.Width) flags.Add($"columns {total} > client {g.ClientSize.Width}");
                }
            Emit:
                var extra = c is SplitContainer sp ? $" split={sp.SplitterDistance} of {(sp.Orientation == Orientation.Vertical ? sp.Width : sp.Height)}" : "";
                if (flags.Count > 0) problems++;
                sb.AppendLine($"{pad}{kind} {label} bounds={c.Left},{c.Top} {c.Width}x{c.Height}{extra}{hiddenMark}" +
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
        // every splitter must honour a move: nudge each one and confirm it stuck
        var splits = new List<SplitContainer>();
        void Collect(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                if (child is SplitContainer sc && sc.Panel1.Controls.Count + sc.Panel2.Controls.Count > 0) splits.Add(sc);
                Collect(child);
            }
        }
        Collect(form);
        // Regression gate: when both charts in the upper half of the lower stack are hidden,
        // their SplitContainer must not keep a full-height empty Panel1 (the visible "hole").
        foreach (var chartHost in splits.Where(sc => sc.Orientation == Orientation.Vertical &&
                     sc.Panel1Collapsed && sc.Panel2Collapsed))
        {
            if (chartHost.Parent is SplitterPanel chartPanel && chartPanel.Parent is SplitContainer stack &&
                ReferenceEquals(stack.Panel1, chartPanel) && !stack.Panel1Collapsed)
            {
                problems++;
                sb.AppendLine($"TILE_GAP: both chart tiles hidden but parent stack still reserves {chartHost.Height}px");
            }
        }
        for (var i = 0; i < splits.Count; i++)
        {
            var split = splits[i];
            var span = split.Orientation == Orientation.Vertical ? split.Width : split.Height;
            var before = split.SplitterDistance;
            var target = Math.Clamp(before + 40, 40, Math.Max(40, span - 40));
            split.SplitterDistance = target;
            Application.DoEvents();
            var after = split.SplitterDistance;
            var moved = after - before;
            // the target is already clamped to the pane, so the only failures are "did not reach it"
            // or "went the other way"; a small pane legitimately yields a small move
            var missedTarget = after != target;
            sb.AppendLine($"splitter[{i}] {split.Orientation} span={span} before={before} target={target} after={after} moved={moved}" +
                          (missedTarget ? "  << DID NOT REACH TARGET" : moved < 0 ? "  << MOVED BACKWARDS" : ""));
            if (missedTarget || moved < 0) problems++;
        }

        sb.AppendLine($"refresh_ms_avg={sw.ElapsedMilliseconds / (double)runs:F1} over {runs} runs");
        sb.Insert(0, $"problems={problems}\n");
        File.WriteAllText(outPath, sb.ToString());
        form.Close();
        Console.WriteLine($"problems={problems} report={outPath}");
        return 0;
    }
}
