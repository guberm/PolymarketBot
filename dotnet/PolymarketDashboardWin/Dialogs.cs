using System.Globalization;
using System.Text.Json;

namespace PolymarketDashboard;

/// <summary>Start-bot dialog — port of the start modal: implementation radio,
/// --verbose/--console flags, LIVE warning with risk summary and confirm gate.</summary>
public sealed class StartDialog : Form
{
    public string Mode = "dotnet";
    public bool Verbose;
    public bool ConsoleFlag;
    public bool Confirmed;

    private readonly DarkControls.DarkToggle _rbDotnet = new() { Text = I18n.T("impDotnet") };
    private readonly DarkControls.DarkToggle _rbPython = new() { Text = I18n.T("impPython") };
    private readonly DarkControls.DarkToggle _optVerbose = new() { Text = "--verbose" };
    private readonly DarkControls.DarkToggle _optConsole = new() { Text = "--console" };
    private readonly Panel _liveWarning;
    private readonly Label _riskSummary;
    private readonly DarkControls.DarkToggle _liveConfirm = new() { Text = I18n.T("liveConfirm") };
    private readonly Widgets.FlatButton _confirm;
    private readonly JsonElement _config;

    public StartDialog(JsonElement config, DashboardSettings settings)
    {
        _config = config;
        Text = I18n.T("startModalTitle");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(430, 320);
        BackColor = Theme.Bg1;
        Font = Theme.Ui;
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };

        var implLabel = new Label { Text = I18n.T("implLabel"), Location = new Point(Theme.PadM, Theme.PadM), AutoSize = true, ForeColor = Theme.Text2 };
        _rbPython.Location = new Point(Theme.PadM, implLabel.Bottom + 4);
        _rbDotnet.Location = new Point(_rbPython.Right + Theme.PadL, _rbPython.Top);
        _rbDotnet.Checked = settings.GetStr("bot-mode", "dotnet") != "python";
        _rbPython.Checked = !_rbDotnet.Checked;
        // exclusive pair
        _rbDotnet.CheckedChanged += (_, _) => { if (_rbDotnet.Checked) _rbPython.Checked = false; };
        _rbPython.CheckedChanged += (_, _) => { if (_rbPython.Checked) _rbDotnet.Checked = false; };
        Theme.Style(_rbPython);
        Theme.Style(_rbDotnet);

        var flagsLabel = new Label { Text = I18n.T("flagsLabel"), Location = new Point(Theme.PadM, _rbPython.Bottom + Theme.PadM), AutoSize = true, ForeColor = Theme.Text2 };
        _optVerbose.Location = new Point(Theme.PadM, flagsLabel.Bottom + 4);
        _optConsole.Location = new Point(_optVerbose.Right + Theme.PadL, _optVerbose.Top);
        Theme.Style(_optVerbose);
        Theme.Style(_optConsole);

        _liveWarning = new Panel
        {
            Location = new Point(Theme.PadM, _optConsole.Bottom + Theme.PadM),
            Size = new Size(ClientSize.Width - Theme.PadM * 2, 108),
            BackColor = Theme.Amber2,
            Visible = false,
        };
        var warnTitle = new Label
        {
            Text = I18n.T("liveWarningTitle"),
            Font = Theme.UiBold,
            ForeColor = Theme.Amber,
            Location = new Point(Theme.PadS, Theme.PadXs),
            AutoSize = true,
        };
        _riskSummary = new Label
        {
            Font = Theme.MonoTiny,
            ForeColor = Theme.Text,
            Location = new Point(Theme.PadS, warnTitle.Bottom + 2),
            AutoSize = false,
            Size = new Size(_liveWarning.Width - Theme.PadS * 2, 30),
        };
        _liveConfirm.Location = new Point(Theme.PadS, _riskSummary.Bottom + 4);
        _liveConfirm.CheckedChanged += (_, _) => UpdateConfirmEnabled();
        _liveWarning.Controls.AddRange([warnTitle, _riskSummary, _liveConfirm]);

        _confirm = Widgets.MakeButton(I18n.T("launchBtn"), Confirm, "success");
        _confirm.Location = new Point(Theme.PadM, ClientSize.Height - _confirm.Height - Theme.PadM);
        _confirm.Size = new Size(ClientSize.Width - Theme.PadM * 2, Theme.ControlH);
        _confirm.AutoSize = false;

        var cancel = Widgets.MakeButton("✕", () => Close(), "ghost");
        cancel.Location = new Point(ClientSize.Width - cancel.Width - Theme.PadS, Theme.PadS);
        cancel.AutoSize = false;
        cancel.Size = new Size(34, 26);

        Controls.AddRange([implLabel, _rbPython, _rbDotnet, flagsLabel, _optVerbose, _optConsole, _liveWarning, _confirm, cancel]);

        UpdateLiveWarning();
        UpdateConfirmEnabled();
    }

    private void UpdateLiveWarning()
    {
        var live = DashboardModel.TryGet(_config, "live_trading", out var lt) && lt.ValueKind == JsonValueKind.True;
        _liveWarning.Visible = live;
        // shrink the dialog when the LIVE section is hidden — no dead space
        ClientSize = new Size(430, live ? 320 : 240);
        _confirm.Location = new Point(Theme.PadM, ClientSize.Height - _confirm.Height - Theme.PadM);
        _liveConfirm.Checked = false;
        if (live)
        {
            string Pct(string key, string def) =>
                $"{((DashboardModel.TryGet(_config, key, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetDouble() : double.Parse(def, CultureInfo.InvariantCulture)) * 100):0}%";
            var ru = I18n.Lang == "ru";
            _riskSummary.Text = ru
                ? $"Позиция {Pct("max_position_pct", "0.15")} · общий риск {Pct("max_total_exposure_pct", "1")} · дневной стоп {Pct("daily_stop_loss_pct", "0.2")} · просадка {Pct("max_drawdown_pct", "0.5")}"
                : $"Position {Pct("max_position_pct", "0.15")} · total exposure {Pct("max_total_exposure_pct", "1")} · daily stop {Pct("daily_stop_loss_pct", "0.2")} · drawdown {Pct("max_drawdown_pct", "0.5")}";
        }
        UpdateConfirmEnabled();
    }

    private void UpdateConfirmEnabled()
    {
        var live = _liveWarning.Visible;
        _confirm.Enabled = !live || _liveConfirm.Checked;
    }

    private void Confirm()
    {
        if (_liveWarning.Visible && !_liveConfirm.Checked) return;
        Mode = _rbDotnet.Checked ? "dotnet" : "python";
        Verbose = _optVerbose.Checked;
        ConsoleFlag = _optConsole.Checked;
        Confirmed = true;
        DialogResult = DialogResult.OK;
        Close();
    }
}

/// <summary>Position details dialog — port of showPositionDetails (13 rows).</summary>
public sealed class PositionDialog : Form
{
    public PositionDialog(JsonElement position)
    {
        Text = I18n.T("positionDetails");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(560, 460);
        BackColor = Theme.Bg1;
        Font = Theme.Ui;
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };

        double shares = DashboardModel.Num(position, "shares");
        double current = DashboardModel.Num(position, "current_price");
        double liquidation = shares * (DashboardModel.TryGet(position, "liquidation_limit_price", out var lp) && lp.ValueKind == JsonValueKind.Number ? lp.GetDouble() : 0);
        var fair = DashboardModel.NumOrNull(position, "fair_estimate_at_entry");
        double? edge = fair is > 0 ? FairEdge(position) : null;
        bool depthOk = !(DashboardModel.TryGet(position, "book_depth_complete", out var bd) && bd.ValueKind == JsonValueKind.False);

        var fairText = fair is > 0 ? fair.Value.ToString("0.0000", CultureInfo.CurrentCulture) : "—";
        var edgeText = edge == null ? "—" : I18n.FmtPct2(edge.Value);
        var rows = new (string, string)[]
        {
            (I18n.T("posMarket"), DashboardModel.Str(position, "question")),
            (I18n.T("posEvent"), DashboardModel.Str(position, "event_title") is { Length: > 0 } ev ? ev : "—"),
            (I18n.T("posCategory"), DashboardModel.Str(position, "category") is { Length: > 0 } cat ? cat : "other"),
            (I18n.T("posSide"), DashboardModel.Str(position, "side")),
            (I18n.T("posEntryCurrent"), $"{DashboardModel.Num(position, "entry_price"):0.0000} / {current:0.0000}"),
            (I18n.T("posFairEdge"), $"{fairText} / {edgeText}"),
            (I18n.T("posShares"), $"{shares:0.00}"),
            (I18n.T("posCostValue"), $"{I18n.FmtUsd(DashboardModel.Num(position, "size_usd"))} / {I18n.FmtUsd(shares * current)}"),
            (I18n.T("posLiquidation"), depthOk ? I18n.FmtUsd(liquidation != 0 ? liquidation : shares * current) : I18n.T("posUnavailable")),
            (I18n.T("posUnrealized"), I18n.FmtSignedUsd(DashboardModel.Num(position, "unrealized_pnl"))),
            (I18n.T("posQuoteHealth"), $"{DashboardModel.Num(position, "quote_age_seconds"):0.0}s · {DashboardModel.Num(position, "quote_failures"):0} failures · {(depthOk ? I18n.T("posDepthOk") : I18n.T("posDepthIncomplete"))}"),
            (I18n.T("posOpened"), DashboardModel.TryGet(position, "opened_at", out var oa) && oa.ValueKind == JsonValueKind.Number ? I18n.FmtTime(oa.GetDouble(), I18n.Lang) : "—"),
            (I18n.T("posOrderId"), DashboardModel.Str(position, "order_id") is { Length: > 0 } oid ? oid : "—"),
        };

        var grid = new TableLayoutPanel
        {
            Location = new Point(Theme.PadM, Theme.PadM),
            Size = new Size(ClientSize.Width - Theme.PadM * 2, ClientSize.Height - Theme.PadM * 2),
            ColumnCount = 2,
            AutoSize = false,
            BackColor = Theme.Bg1,
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var (label, value) in rows)
        {
            var l = new Label { Text = label, Font = Theme.UiSmall, ForeColor = Theme.Text2, AutoSize = true, Margin = new Padding(0, 4, Theme.PadS, 4) };
            // long values (market question, order id) used to run past the window edge
            var v = new Label
            {
                Text = value,
                Font = Theme.MonoSmall,
                ForeColor = Theme.Text,
                AutoSize = false,
                AutoEllipsis = true,
                Height = Theme.MonoSmall.Height + 4,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 4, 0, 4),
            };
            var tip = new ToolTip();
            tip.SetToolTip(v, value);
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(l, 0, grid.RowCount);
            grid.Controls.Add(v, 1, grid.RowCount);
            grid.RowCount++;
        }
        Controls.Add(grid);
    }

    private static double FairEdge(JsonElement position)
    {
        var fair = DashboardModel.Num(position, "fair_estimate_at_entry");
        var current = DashboardModel.Num(position, "current_price");
        return DashboardModel.Str(position, "side") == "YES"
            ? fair - current
            : 1 - fair - current;
    }
}
