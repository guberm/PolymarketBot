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

        var mainSplit = form.Controls.OfType<SplitContainer>()
            .FirstOrDefault(split => split.Orientation == Orientation.Vertical);
        var rightSplit = mainSplit?.Panel2.Controls.OfType<SplitContainer>()
            .FirstOrDefault(split => split.Orientation == Orientation.Horizontal);
        var tilesField = typeof(MainForm).GetField("_tiles",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (rightSplit is null || tilesField?.GetValue(form) is not IDictionary<string, Widgets.Card> dashboardTiles)
        {
            problems++;
            sb.AppendLine("RIGHT_DASHBOARD_MISSING: expected right section splitter and registered tiles");
        }
        else
        {
            var minLogHeight = height <= 750 ? 120 : 180;
            // The right tiles are user-resizable now, so a tall status row is the user's choice,
            // not a defect. The honest gate is a sliver: a visible tile too small to read.
            foreach (var key in new[] { "attention", "providers", "risk", "exit" })
            {
                if (!dashboardTiles.TryGetValue(key, out var tile))
                {
                    problems++;
                    sb.AppendLine($"RIGHT_TILE_MISSING[{key}]");
                    continue;
                }
                if (tile.Visible && (tile.Height < 60 || tile.Width < 120))
                {
                    problems++;
                    sb.AppendLine($"RIGHT_TILE_SLIVER[{key}]: {tile.Width}x{tile.Height} (resize it or hide it)");
                }
            }
            if (dashboardTiles.TryGetValue("log", out var liveLog) && liveLog.Height < minLogHeight)
            {
                problems++;
                sb.AppendLine($"LIVE_LOG_TOO_SHORT: {liveLog.Height}px < {minLogHeight}px");
            }

            var reflowField = typeof(MainForm).GetField("_rightDashboardReflow",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var reflow = reflowField?.GetValue(form) as Action;
            var rightTileKeys = new[] { "attention", "providers", "risk", "exit" };
            if (reflow is null || rightTileKeys.Any(key => !dashboardTiles.ContainsKey(key)))
            {
                problems++;
                sb.AppendLine("RIGHT_TILE_REFLOW_MISSING: no reflow callback or registered right cards");
            }
            else
            {
                var rightTiles = rightTileKeys.ToDictionary(key => key, key => dashboardTiles[key]);
                var setHidden = typeof(MainForm).GetMethod("SetTileHidden",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                void Hide(string key, bool hidden) => setHidden?.Invoke(form, new object[] { key, hidden });
                try
                {
                    foreach (var key in rightTileKeys) Hide(key, false);
                    reflow();
                    foreach (var (key, card) in rightTiles)
                    {
                        Hide(key, true);
                        reflow();
                        // Each tile owns a SplitterPanel now: hiding it must collapse that pane so
                        // the sibling takes the space. There is no grid cell to release any more.
                        SplitterPanel? pane = null;
                        SplitContainer? owner = null;
                        for (Control? c = card.Parent; c is not null; c = c.Parent)
                            if (c is SplitterPanel sp && sp.Parent is SplitContainer sc) { pane = sp; owner = sc; break; }
                        var collapsed = owner is not null && pane is not null &&
                            (ReferenceEquals(owner.Panel1, pane) ? owner.Panel1Collapsed : owner.Panel2Collapsed);
                        if (!collapsed)
                        {
                            problems++;
                            sb.AppendLine($"RIGHT_TILE_HIDE_GAP[{key}]: hidden tile kept its space (owner={owner?.Orientation.ToString() ?? "none"}, collapsed=False)");
                        }
                        Hide(key, false);
                        reflow();
                    }
                    foreach (var (key, card) in rightTiles)
                    {
                        if (card.Width <= 0 || card.Height <= 0)
                        {
                            problems++;
                            sb.AppendLine($"RIGHT_TILE_EMPTY[{key}]: {card.Width}x{card.Height} with every tile shown");
                        }
                    }
                }
                finally
                {
                    typeof(MainForm).GetMethod("ApplyTileVisibility",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.Invoke(form, null);
                    reflow();
                    form.PerformLayout();
                    Application.DoEvents();
                }
            }
            sb.AppendLine($"right_dashboard client={rightSplit.Width}x{rightSplit.Height} upper={rightSplit.Panel1.Height} log={rightSplit.Panel2.Height}");
            // Each right tile must own a splitter so it can be resized on its own.
            foreach (var key in new[] { "attention", "providers", "risk", "exit" })
            {
                if (!dashboardTiles.TryGetValue(key, out var card)) continue;
                SplitContainer? owner = null;
                for (Control? c = card.Parent; c is not null; c = c.Parent)
                    if (c is SplitContainer sc) { owner = sc; break; }
                if (owner is null)
                {
                    problems++;
                    sb.AppendLine($"RIGHT_TILE_NO_SPLIT[{key}]: tile is not inside a SplitContainer, so it cannot be resized on its own");
                    continue;
                }
                var span = owner.Orientation == Orientation.Vertical ? owner.Width : owner.Height;
                sb.AppendLine($"right_tile[{key}] visible={card.Visible} parent={card.Parent?.GetType().Name ?? "none"} split={owner.Orientation} span={span} split_at={owner.SplitterDistance} bounds={card.Bounds}");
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
                // A hidden tile is a layout choice: its geometry is stale and flagging it is noise.
                if (!c.Visible) goto Emit;
                if (c is ScrollBar) goto Emit;
                if (c is FlowLayoutPanel { Controls.Count: 0 }) goto Emit;
                // hidden tiles are a layout choice, not a defect

                // an empty label legitimately measures 0 until it has text — not a defect
                var emptyLabel = c is Label { Text.Length: 0 };
                if (!emptyLabel && (c.Width <= 0 || c.Height <= 0)) flags.Add("zero");
                var parentBounds = parent is ScrollableControl { AutoScroll: true } scrollParent
                    ? scrollParent.DisplayRectangle
                    : new Rectangle(Point.Empty, parent.ClientSize);
                if (c.Right > parentBounds.Width + 1 || c.Bottom > parentBounds.Height + 1 ||
                    c.Left < -1 || c.Top < -1)
                    flags.Add($"escapes parent {parentBounds.Width}x{parentBounds.Height}");
                if (c is ScrollableControl { AutoScroll: false } sc && sc.DisplayRectangle.Height > sc.ClientSize.Height + 2)
                    flags.Add($"content {sc.DisplayRectangle.Height} > client {sc.ClientSize.Height}");
                if (c.Bottom + absTop > formClient.Height + 1)
                    flags.Add($"below viewport (bottom {c.Bottom + absTop} > {formClient.Height})");
                // ellipsis is the intended rendering for a constrained label; only a hard clip (AutoEllipsis off) is a defect
                if (c is Label { AutoEllipsis: false } lbl && lbl.Text.Length > 0 &&
                    TextRenderer.MeasureText(lbl.Text, lbl.Font).Width > lbl.Width + 2)
                    flags.Add($"text clipped (\"{lbl.Text}\")");
                if (c is SplitContainer mainSplit && ReferenceEquals(parent, form) &&
                    mainSplit.Orientation == Orientation.Vertical && mainSplit.Panel2.ClientSize.Width < 650)
                    flags.Add($"risk sidebar too narrow ({mainSplit.Panel2.ClientSize.Width}px < 650px)");
                // the risk tile is user-resizable: only a sliver row is a defect
                if (c is Widgets.RiskMeter && c.Height < 18)
                    flags.Add($"risk text/bar row too short ({c.Height}px < 18px)");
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
            if (parent is TableLayoutPanel riskGrid && riskGrid.Controls.OfType<Widgets.RiskMeter>().Count() == 6)
            {
                var meters = riskGrid.Controls.OfType<Widgets.RiskMeter>()
                    .OrderBy(m => m.Top).ToList();
                for (var i = 1; i < meters.Count; i++)
                {
                    var overlap = meters[i - 1].Bottom - meters[i].Top;
                    if (overlap > 0)
                    {
                        problems++;
                        sb.AppendLine($"RISK_METER_OVERLAP: row[{i - 1}] bottom={meters[i - 1].Bottom} " +
                                      $"row[{i}] top={meters[i].Top} overlap={overlap}px");
                    }
                }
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
            if (ReferenceEquals(split, rightSplit))
            {
                // the right-dashboard divider is held at its minimum-log boundary by MainForm, so a probe move is not meaningful
                sb.AppendLine($"splitter[{i}] {split.Orientation} span={span} before={before} managed by min-log clamp (movement not asserted)");
                continue;
            }
            var target = Math.Clamp(before + 40, 40, Math.Max(40, span - 40));
            // A live vertical SplitContainer imposes MainForm's 600px left-pane minimum.
            // Probe a valid one-pixel move instead of flagging the correctly clamped divider.
            if (split.Orientation == Orientation.Vertical && ReferenceEquals(split, form.Controls.OfType<SplitContainer>().FirstOrDefault()))
                target = Math.Clamp(before + 1, 600, span - 650 - split.SplitterWidth);
            var priorPanel1Collapsed = split.Panel1Collapsed;
            var priorPanel2Collapsed = split.Panel2Collapsed;
            if (split.Orientation == Orientation.Horizontal && split.Parent is SplitterPanel parentPane &&
                parentPane.Parent is SplitContainer owner && ReferenceEquals(owner.Panel2, parentPane) &&
                ReferenceEquals(split, owner.Panel2.Controls.OfType<SplitContainer>().FirstOrDefault()))
                split.Panel1Collapsed = false;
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
            split.SplitterDistance = before;
            if (split.Panel1Collapsed != priorPanel1Collapsed) split.Panel1Collapsed = priorPanel1Collapsed;
            if (split.Panel2Collapsed != priorPanel2Collapsed) split.Panel2Collapsed = priorPanel2Collapsed;
        }

        sb.AppendLine($"refresh_ms_avg={sw.ElapsedMilliseconds / (double)runs:F1} over {runs} runs");
        sb.Insert(0, $"problems={problems}\n");
        File.WriteAllText(outPath, sb.ToString());
        form.Close();
        Console.WriteLine($"problems={problems} report={outPath}");
        return 0;
    }
}
