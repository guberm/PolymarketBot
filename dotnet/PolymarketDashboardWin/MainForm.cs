using System.ComponentModel;
using System.Text.Json;

using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text;

namespace PolymarketDashboard;

/// <summary>Native WinForms shell — full port of the Electron dashboard layout:
/// header, 6 stat cards, left column (positions + charts + history + trades),
/// right column (attention, providers, risk, exits) and the live log.
/// All geometry comes from Theme tokens; splitters replace the HTML resizers.</summary>
public sealed class MainForm : Form
{
    private readonly DashboardSettings _settings;
    private readonly DataStore _store;
    private readonly BotProcessService _bot;
    private readonly NotificationCenter _notifications;

    private Panel _headerPanel = new();
    private TableLayoutPanel _statsPanel = new();
    private SplitContainer _mainSplit = new();

    // header
    private readonly Widgets.Badge _statusBadge = new();
    private readonly Widgets.Badge _haltedBadge = new();
    private readonly Label _dataDirLabel = new() { AutoSize = true, ForeColor = Theme.Text3 };
    private readonly Label _lastUpdated = new() { ForeColor = Theme.Text3, AutoSize = true };
    private readonly Widgets.FlatButton _langBtn;
    private readonly Widgets.FlatButton _themeBtn;
    private readonly Widgets.FlatButton _configBtn;
    private readonly Widgets.FlatButton _startStopBtn;

    // stats
    private readonly Widgets.StatCard[] _cards = new Widgets.StatCard[6];

    // left column
    private readonly DataGridView _positionsGrid = MakeGrid();
    private readonly Label _positionsCount = MakeCountBadge();
    private readonly Label _tradesCount = MakeCountBadge();
    private readonly FlowLayoutPanel _catFilters = new()
    {
        FlowDirection = FlowDirection.LeftToRight,
        WrapContents = false,
        AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Margin = new Padding(0),
        BackColor = Theme.Bg2,
    };
    private readonly LineChart _pnlChart = new();
    private readonly Label _pnlSummary = MakeSummary();
    private readonly DonutChart _catChart = new();
    private readonly Label _catSummary = MakeSummary();
    private readonly LineChart _historyChart = new();
    private readonly Label _historySummary = MakeSummary();
    private readonly DataGridView _tradesGrid = MakeGrid();
    private readonly Widgets.FlatButton[] _historyTabs = new Widgets.FlatButton[3];

    // right column
    private readonly FlowLayoutPanel _attentionList = MakeList();
    private readonly Label _attentionCount = MakeCountBadge();
    private readonly FlowLayoutPanel _providerList = MakeList();
    private readonly FlowLayoutPanel _riskList = MakeList();
    private readonly List<Widgets.RiskMeter> _riskMeters = new();
    private Action? _rightDashboardReflow;
    // true while a splitter is dragged: re-applying the stored fraction mid-drag snapped it back
    private readonly Dictionary<SplitContainer, (int Span, int Distance)> _splitSpans = new();
    private bool _draggingSplitter;
    private Button? _tilesBtn;
    private readonly Dictionary<string, Widgets.Card> _tiles = new();
    private readonly Dictionary<Widgets.Card, int> _tileRestore = new();
    private readonly FlowLayoutPanel _exitList = MakeList();
    private readonly RichTextBox _logBox = new()
    {
        Dock = DockStyle.Fill,
        ReadOnly = true,
        BackColor = Theme.Bg1,
        BorderStyle = BorderStyle.None,
        Font = Theme.MonoSmall,
        WordWrap = false,
        ScrollBars = RichTextBoxScrollBars.Both,
        DetectUrls = false,
    };
    private readonly CheckBox _autoscroll = new() { Text = I18n.T("autoScroll"), AutoSize = true, Checked = true, ForeColor = Theme.Text3 };

    // state
    private JsonElement? _portfolio;
    private List<JsonElement> _trades = new();
    private List<JsonElement> _estimates = new();
    private List<JsonElement> _pendingOrders = new();
    private List<Dictionary<string, object>> _equityHistory = new();
    private List<DashboardModel.LogEntry> _logEntries = new();
    private JsonElement _config;
    private string _historyMode = "equity";
    private readonly HashSet<string> _hiddenCategories = new();
    private readonly Dictionary<string, string> _catColorCache = new();
    private int _catColorIdx;
    private long _logClearedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private bool _botRunning;
    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 8000 };
    private readonly List<Action> _restyle = new();
    private readonly List<Action> _retranslate = new();
    private readonly HashSet<string> _hiddenTiles = new(StringComparer.Ordinal);
    /// <summary>Minimize-to-tray preference (dashboard-settings.json `minimize-to-tray`,
    /// checkbox in ⚙ Настройки). Off = the window minimizes to the taskbar as usual.</summary>
    private bool _minimizeToTray = true;

    public MainForm()
    {
        // без этого форма не масштабирует вёрстку при 125%/150% DPI — шрифты растут,
        // панели остаются пиксельными и содержимое (в первую очередь тулбар) обрезается
        AutoScaleMode = AutoScaleMode.Font;
        AutoScaleDimensions = new SizeF(96F, 96F);

        var repoRoot = DataStore.FindBotRoot(AppContext.BaseDirectory);
        if (repoRoot.Length == 0)
        {
            // portable launch outside any repo: prefer a remembered data dir,
            // then the known repo location — never a blank dashboard
            repoRoot = DataStore.DefaultBotRoot;
        }
        _settings = DashboardSettings.Load(repoRoot);
        _store = new DataStore();
        _config = _store.ReadConfig();
        _bot = new BotProcessService(_store);
        _notifications = new NotificationCenter(_settings);

        Text = "Polymarket Bot Dashboard";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); // exe icon (app.ico)
        InitTrayIcon();
        MinimumSize = new Size(1280, 720);
        Size = new Size(1680, 980);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Bg;
        Font = Theme.Ui;
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.R && !e.Control && !e.Shift && ActiveControl is not TextBox && ActiveControl is not ComboBox)
                RefreshAll();
        };

        _historyMode = _settings.GetStr("history-mode", "equity");
        I18n.Lang = _settings.GetStr("lang") ?? _settings.GetStr("language", "ru");
        Theme.Apply(_settings.GetStr("theme", "dark") == "light");
        _minimizeToTray = _settings.GetBool("minimize-to-tray", true);
        _autoscroll.Text = I18n.T("autoScroll");

        BuildHeader();
        BuildStats();
        BuildMainSplit();

        _langBtn = Widgets.MakeButton(I18n.Lang == "ru" ? "EN" : "RU", ToggleLanguage, "ghost");
        _themeBtn = Widgets.MakeButton(Theme.IsLight ? "🌙" : "☀", ToggleTheme, "ghost");
        _tilesBtn = Widgets.MakeButton("▦ " + I18n.T("tilesBtn"), OpenTileLayout, "ghost");
        _configBtn = Widgets.MakeButton(I18n.T("configBtn"), OpenConfig, "secondary");
        _startStopBtn = Widgets.MakeButton(_botRunning ? I18n.T("stopBtn") : I18n.T("startBtn"), StartStopClicked,
            _botRunning ? "danger" : "success");
        // re-add header controls now that buttons exist
        _headerRight.Controls.Clear();
        _headerRight.Controls.AddRange([_lastUpdated, _langBtn, _tilesBtn, _themeBtn, _notifications.Bell, _configBtn, _startStopBtn]);
        _retranslate.Add(() =>
        {
            _tilesBtn.Text = "\u25A6 " + I18n.T("tilesBtn");
            _configBtn.Text = I18n.T("configBtn");
            _startStopBtn.Text = _botRunning ? I18n.T("stopBtn") : I18n.T("startBtn");
        });
        _lastUpdated.SizeChanged += (_, _) => PositionHeaderRight();
        PositionHeaderRight();

        // dock order (reverse of add order): header topmost, stats below, split fills
        Controls.Add(_mainSplit);
        Controls.Add(_statsPanel);
        Controls.Add(_headerPanel);

        Load += async (_, _) =>
        {
            _store.SetDataDir(Path.Combine(_settings.RepoRoot, "data"));
            _dataDirLabel.Text = _store.DataDir;
            // Hidden tiles are persisted in dashboard-settings.json. Apply them at startup too;
            // previously only the Tiles dialog applied them, so restart revived stale empty panes.
            ApplyTileVisibility();
            WireEvents();
            Theme.ApplyScrollbars(this);
            EnableDoubleBuffer(this);
            LogWindowState("load");
            LogWindowState(_minimizeToTray ? "tray:on" : "tray:off");
            _providerList.Resize += (_, _) => LayoutProviderRows();
            ClampToScreen();
            // a second launch of the exe asks this instance to come back from the tray
            // (the listener runs on a background thread, so marshal to the UI thread)
            SingleInstance.Listen(() =>
            {
                try { BeginInvoke(RestoreFromTray); } catch { /* shutting down */ }
            });
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => ClampToScreen();
            // кламп только по завершении перемещения/ресайза — иначе он дерётся с драгом
            ResizeEnd += (_, _) => ClampToScreen();
            await RefreshAll();
            _refreshTimer.Start();
        };
    }

    // ── header ─────────────────────────────────────────────────────────
    private readonly Panel _headerRight = new() { Dock = DockStyle.Right, BackColor = Theme.Bg1, Height = Theme.HeaderH };

    private void BuildHeader()
    {
        var header = new Panel { Dock = DockStyle.Top, Height = Theme.HeaderH, BackColor = Theme.Bg1, Padding = new Padding(Theme.PadM, Theme.PadS, Theme.PadM, Theme.PadS) };
        _headerPanel = header;

        _statusBadge.Set(I18n.T("statusStopped"), Theme.Text2, Theme.Bg3);
        _haltedBadge.Set(I18n.T("statusHalted"), Theme.Amber, Theme.Amber2);
        _haltedBadge.Visible = false;
        _retranslate.Add(() =>
        {
            _haltedBadge.Set(I18n.T("statusHalted"), Theme.Amber, Theme.Amber2);
            _autoscroll.Text = I18n.T("autoScroll");
        });

        var leftFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoScroll = false,
            BackColor = Theme.Bg1,
        };
        foreach (var c in new Control[]
                 {
                     MakePadded(_statusBadge), MakePadded(_haltedBadge), MakePadded(_dataDirLabel),
                     MakePadded(Widgets.MakeButton("📁", () => BrowseDataDir(), "ghost")),
                 })
            leftFlow.Controls.Add(c);

        header.Controls.Add(leftFlow);
        header.Controls.Add(_headerRight);

        void FitHeader()
        {
            var tallest = leftFlow.Controls.Cast<Control>()
                .Concat(_headerRight.Controls.Cast<Control>())
                .Select(c => c.Height + c.Margin.Vertical)
                .DefaultIfEmpty(0).Max();
            var want = Math.Max(Theme.HeaderH, tallest + header.Padding.Vertical + 2);
            if (header.Height != want) header.Height = want;
        }
        header.SizeChanged += (_, _) => FitHeader();
        _restyle.Add(FitHeader);
        FitHeader();
        _restyle.Add(() => header.BackColor = Theme.Bg1);
    }

    private static Control MakePadded(Control c)
    {
        c.Margin = new Padding(0, 0, Theme.BtnGap, 0);
        return c;
    }



    private void PositionHeaderRight()
    {
        // right-aligned row that never overflows: when the header is narrow the least important
        // controls (timestamp, language) hide first, while Start/Stop and Config keep the edge
        var host = _headerRight.Parent;
        var left = host?.Controls.OfType<FlowLayoutPanel>().FirstOrDefault();
        var pad = Theme.PadM * 2;
        var available = host is null
            ? int.MaxValue
            : Math.Max(120, host.ClientSize.Width - pad - (left?.PreferredSize.Width ?? 0) - Theme.BtnGap);
        var total = _headerRight.Controls.Cast<Control>().Sum(c => c.Width + Theme.BtnGap);
        if (total > available)
        {
            var x = available;
            for (var i = _headerRight.Controls.Count - 1; i >= 0; i--)
            {
                var c = _headerRight.Controls[i];
                x -= c.Width;
                c.Visible = x >= 0;
                c.Location = new Point(Math.Max(0, x), 0);
                x -= Theme.BtnGap;
            }
            _headerRight.Width = available + Theme.PadM;
        }
        else
        {
            var x = 0;
            foreach (Control c in _headerRight.Controls)
            {
                c.Visible = true;
                c.Location = new Point(x, 0);
                x += c.Width + Theme.BtnGap;
            }
            _headerRight.Width = x + Theme.PadM;
        }
    }

    private void BuildStats()
    {
        var stats = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            // strip height follows the real fonts (title + big value + sub + bar + padding);
            // fixed numbers left the big value box shorter than its own line height at 125%
            Height = Theme.PadXs + Theme.UiSmall.Height + 6 + Theme.UiBig.Height + 10 +
                     Theme.MonoTiny.Height + 10 + 6 + Theme.PadM,
            ColumnCount = 6,
            RowCount = 1,
            BackColor = Theme.Bg,
            Padding = new Padding(Theme.PadM, Theme.PadS, Theme.PadM, 0),
            Margin = new Padding(0),
        };
        for (var i = 0; i < 6; i++)
        {
            stats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 6));
            _cards[i] = new Widgets.StatCard { Dock = DockStyle.Fill, Margin = new Padding(0, 0, Theme.CardGap, Theme.CardGap) };
            stats.Controls.Add(_cards[i], i, 0);
        }
        stats.RowStyles.Clear();
        stats.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        // every card gets the same margin, so all six cells are exactly the same width; the
        // table already splits 100%/6, and setting explicit widths widened the last one
        for (var i = 0; i < 6; i++)
            _cards[i].Margin = new Padding(0, 0, Theme.CardGap, Theme.CardGap);
        _statsPanel = stats;
        _restyle.Add(() => stats.BackColor = Theme.Bg);
    }

    // ── main split: left / right columns ───────────────────────────────
    private void BuildMainSplit()
    {
        const int minLeftWidth = 600;
        const int minRightWidth = 650;
        var main = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            SplitterWidth = Theme.Splitter,
            FixedPanel = FixedPanel.None,
            BackColor = Theme.Bg,
        };

        BuildLeftColumn(main.Panel1);
        BuildRightColumn(main.Panel2);

        _mainSplit = main;
        void ClampMainDivider()
        {
            if (main.Width < minLeftWidth + minRightWidth + main.SplitterWidth) return;
            var distance = Math.Clamp(main.SplitterDistance, minLeftWidth, main.Width - minRightWidth - main.SplitterWidth);
            if (main.SplitterDistance != distance) main.SplitterDistance = distance;
        }
        main.SplitterMoving += (_, _) => ClampMainDivider();
        main.SplitterMoved += (_, _) =>
        {
            ClampMainDivider();
            _settings.Set("panel-left-w", JsonSerializer.SerializeToNode((int)main.SplitterDistance));
            _settings.Save();
        };

        // Restore the saved width only when it leaves room for the complete sidebar grid.
        var savedW = _settings.GetInt("panel-left-w", 0);
        Load += (_, _) =>
        {
            if (savedW > 600 && main.Width >= minLeftWidth + minRightWidth + main.SplitterWidth)
                main.SplitterDistance = Math.Clamp(savedW, minLeftWidth,
                    main.Width - minRightWidth - main.SplitterWidth);
            ClampMainDivider();
        };
        SizeChanged += (_, _) => ClampMainDivider();
    }

    private void BuildLeftColumn(Control parentPanel)
    {
        var left = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterWidth = Theme.Splitter,
            FixedPanel = FixedPanel.None,
            BackColor = Theme.Bg,
        };

        // positions card
        left.Panel1.Controls.Add(BuildPositionsCard());

        // bottom stack: charts row / history / trades
        var bottom = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterWidth = Theme.Splitter,
            FixedPanel = FixedPanel.None,
            BackColor = Theme.Bg,
        };

        var chartsRow = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Vertical,
            SplitterWidth = Theme.Splitter,
            BackColor = Theme.Bg,
        };
        var pnlCard = new Widgets.Card(I18n.T("cumulativePnl")) { Dock = DockStyle.Fill };
        RegisterTile("pnl", pnlCard);
        _retranslate.Add(() => pnlCard.SetTitle(I18n.T("cumulativePnl")));
        _pnlChart.Dock = DockStyle.Fill;
        pnlCard.Body.Controls.Add(_pnlChart);
        _pnlSummary.Dock = DockStyle.Bottom;
        _pnlSummary.Height = 18;
        pnlCard.Body.Controls.Add(_pnlSummary);
        chartsRow.Panel1.Controls.Add(pnlCard);
        var catCard = new Widgets.Card(I18n.T("exposureByCategory")) { Dock = DockStyle.Fill };
        RegisterTile("category", catCard);
        _retranslate.Add(() => catCard.SetTitle(I18n.T("exposureByCategory")));
        _catChart.Dock = DockStyle.Fill;
        catCard.Body.Controls.Add(_catChart);
        _catSummary.Dock = DockStyle.Bottom;
        _catSummary.Height = 18;
        catCard.Body.Controls.Add(_catSummary);
        chartsRow.Panel2.Controls.Add(catCard);
        bottom.Panel1.Controls.Add(chartsRow);

        var histTrades = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterWidth = Theme.Splitter,
            BackColor = Theme.Bg,
        };
        var historyCard = new Widgets.Card(I18n.T("portfolioHistory")) { Dock = DockStyle.Fill };
        RegisterTile("history", historyCard);
        // the three tabs need the header row for themselves: with the title alongside them the
        // header wrapped to 56px and left the chart a 17px body
        historyCard.SetTitle("");
        BuildHistoryTabs(historyCard);
        _historyChart.Dock = DockStyle.Fill;
        _historySummary.Dock = DockStyle.Bottom;
        _historySummary.Height = 18;
        historyCard.Body.Controls.Add(_historyChart);
        historyCard.Body.Controls.Add(_historySummary);
        histTrades.Panel1.Controls.Add(historyCard);

        var tradesCard = new Widgets.Card(I18n.T("tradeHistory")) { Dock = DockStyle.Fill };
        RegisterTile("trades", tradesCard);
        _retranslate.Add(() => tradesCard.SetTitle(I18n.T("tradeHistory")));
        _tradesCount.Text = "0";
        tradesCard.Header.Controls.Add(_tradesCount);
        PositionHeaderRow(tradesCard, _tradesCount, new Panel { Width = 0, Height = 0, BackColor = Theme.Bg2 });
        BuildTradesGrid(tradesCard);
        histTrades.Panel2.Controls.Add(tradesCard);
        bottom.Panel2.Controls.Add(histTrades);

        left.Panel2.Controls.Add(bottom);

        parentPanel.Controls.Add(left);

        // persistence: fractions, not pixels — pixel distances restored into a smaller window
        // pushed the history card past the bottom edge
        left.SplitterMoving += (_, _) => _draggingSplitter = true;
        left.SplitterMoved += (_, _) => { _draggingSplitter = false; _settings.Set("panel-positions-h", JsonSerializer.SerializeToNode(left.SplitterDistance)); _settings.Save(); Remember(left); };
        bottom.SplitterMoving += (_, _) => _draggingSplitter = true;
        bottom.SplitterMoved += (_, _) => { _draggingSplitter = false; SaveFraction("panel-charts-frac", bottom.SplitterDistance, bottom.Height); Remember(bottom); };
        histTrades.SplitterMoving += (_, _) => _draggingSplitter = true;
        histTrades.SplitterMoved += (_, _) => { _draggingSplitter = false; SaveFraction("panel-history-frac", histTrades.SplitterDistance, histTrades.Height); Remember(histTrades); };
        chartsRow.SplitterMoving += (_, _) => _draggingSplitter = true;
        chartsRow.SplitterMoved += (_, _) => { _draggingSplitter = false; SaveFraction("panel-chart-left-frac", chartsRow.SplitterDistance, chartsRow.Width); Remember(chartsRow); };
        // sizes are restored once (Load/Shown) and only scaled on window resize — see below

        void SaveFraction(string key, int distance, int total)
        {
            if (total <= 0) return;
            _settings.Set(key, JsonSerializer.SerializeToNode(Math.Round(distance / (double)total, 4)));
            _settings.Save();   // without this the drag was lost on restart
        }

        // The splitter is the user's control: sizes are restored once at startup, then only
        // scaled proportionally when the window resizes. Re-deriving them from a stored fraction
        // on every SizeChanged is what made a drag snap back (and the chart appear to move the
        // opposite way).
        static int Span(SplitContainer split) =>
            split.Orientation == Orientation.Vertical ? split.Width : split.Height;

        void Remember(SplitContainer split) =>
            _splitSpans[split] = (Span(split), split.SplitterDistance);

        void ApplyPanelFractions()
        {
            void Place(string key, SplitContainer split, double def, int min, int tail)
            {
                var span = Span(split);
                if (span < min + tail) return;
                var frac = _settings.GetDouble(key, def);
                split.SplitterDistance = Math.Clamp((int)Math.Round(span * frac), min, span - tail);
                Remember(split);
            }

            // Restore individual panel fractions only after visibility is applied (Load). The
            // nested chart split is collapsed when both chart tiles are hidden; setting its
            // SplitterDistance afterwards silently uncollapses the unused chart area again.
            if (_tiles.TryGetValue("pnl", out var pnl) && _tiles.TryGetValue("category", out var category) &&
                !pnl.Visible && !category.Visible)
            {
                Place("panel-positions-frac", left, 0.34, 200, 420);
                Place("panel-charts-frac", bottom, 0.52, 200, 300);
                Place("panel-history-frac", histTrades, 0.45, 150, 190);
                Place("panel-chart-left-frac", chartsRow, 0.55, 150, 170);
                if (chartsRow.Parent is SplitterPanel chartPanel && chartPanel.Parent is SplitContainer chartSplit &&
                    chartSplit.Parent is SplitterPanel outerPanel && outerPanel.Parent is SplitContainer outer &&
                    ReferenceEquals(outer.Panel1, outerPanel))
                    outer.Panel1Collapsed = true;
            }
            else
            {
                var positionsPx = _settings.GetInt("panel-positions-h", 0);
                if (positionsPx >= 160) left.SplitterDistance = Math.Clamp(positionsPx, 200, Math.Max(200, left.Height - 420));
                Place("panel-charts-frac", bottom, 0.52, 200, 300);
                Place("panel-history-frac", histTrades, 0.45, 150, 190);
                Place("panel-chart-left-frac", chartsRow, 0.55, 150, 170);
            }
        }

        void ScalePanelFractions()
        {
            if (_draggingSplitter) return;
            foreach (var (split, state) in _splitSpans.ToList())
            {
                var span = Span(split);
                if (span < 80 || state.Span <= 0) continue;
                if (Math.Abs(span - state.Span) < 4) continue;
                var ratio = span / (double)state.Span;
                split.SplitterDistance = Math.Clamp((int)Math.Round(state.Distance * ratio), 40, Math.Max(40, span - 40));
                Remember(split);
            }
        }

        Resize += (_, _) => ScalePanelFractions();
        Load += (_, _) =>
        {
            ApplyTileVisibility();
            ApplyPanelFractions();
        };
        // Load handlers elsewhere (main-column saved width) may resize splitters after this
        // pane's handler. Re-apply persisted visibility at the final shown layout boundary.
        Shown += (_, _) =>
        {
            ApplyTileVisibility();
            ApplyPanelFractions();
            DumpUiState();
        };

    }

    /// <summary>Distributes width across the visible columns so the sum fits the grid: the first
    /// column keeps a share, the rest get their widest cell, then everything scales down if needed.</summary>
    private static void FitColumns(DataGridView grid, double firstShare)
    {
        if (grid.Columns.Count == 0) return;
        var visible = grid.Columns.Cast<DataGridViewColumn>().Where(col => col.Visible).ToList();
        if (visible.Count == 0) return;
        var available = grid.ClientSize.Width - SystemInformation.VerticalScrollBarWidth;
        if (available < 120) return;
        var font = grid.ColumnHeadersDefaultCellStyle.Font ?? grid.Font;

        int Need(DataGridViewColumn col)
        {
            var need = Math.Max(col.HeaderText.Contains('$') ? 58 : 40,
                TextRenderer.MeasureText(col.HeaderText, font).Width + 8);
            foreach (DataGridViewRow row in grid.Rows.Cast<DataGridViewRow>().Take(20))
            {
                var text = row.Cells[col.Index].FormattedValue?.ToString();
                if (string.IsNullOrEmpty(text)) continue;
                need = Math.Max(need, TextRenderer.MeasureText(text, grid.Font).Width + 14);
            }
            return need;
        }

        var others = visible.Skip(1).ToList();
        if (others.Count == 0) { visible[0].Width = available; return; }
        var needOthers = others.Sum(Need);
        var first = Math.Max(110, (int)(available * firstShare));
        if (first + needOthers > available) first = Math.Max(90, available - needOthers);
        visible[0].Width = first;
        var spare = Math.Max(0, available - first - needOthers);
        foreach (var col in others) col.Width = Need(col) + spare / others.Count;

        var total = visible.Sum(col => col.Width);
        if (total > available)
        {
            var scale = available / (double)total;
            foreach (var col in visible) col.Width = Math.Max(28, (int)(col.Width * scale));
        }
    }

    /// <summary>Writes the real window geometry next to the data dir so a UI report can be
    /// matched against the screen the dashboard actually runs on.</summary>
    private void DumpUiState()
    {
        try
        {
            var lines = new List<string>
            {
                $"form={Width}x{Height} client={ClientSize.Width}x{ClientSize.Height} dpi={DeviceDpi}",
                $"cards={( _cards[0] is null ? "-" : $"{_cards[0].Width}x{_cards[0].Height} at {_cards[0].Left},{_cards[0].Top}")}",
                $"_statsPanel={( _statsPanel is null ? "-" : $"{_statsPanel.Width}x{_statsPanel.Height} at {_statsPanel.Left},{_statsPanel.Top}")}",
            };
            for (var index = 0; index < _cards.Length; index++)
                if (_cards[index] is { } card)
                    lines.Add($"card[{index}]={card.Width}x{card.Height} at {card.Left},{card.Top} visible={card.Visible}");
            foreach (var pair in _tiles)
            {
                var card = pair.Value;
                lines.Add($"tile[{pair.Key}]={card.Width}x{card.Height} at {card.Left},{card.Top} left={card.Left} visible={card.Visible}");
            }
            var splits = new List<string>();
            void Walk(Control parent)
            {
                foreach (Control child in parent.Controls)
                {
                    if (child is SplitContainer sc)
                        splits.Add($"{sc.Orientation}:{sc.Width}x{sc.Height} split={sc.SplitterDistance}");
                    Walk(child);
                }
            }
            Walk(this);
            lines.Add("splitters=" + string.Join(" | ", splits));
            if (_mainSplit is { } main)
                lines.Add($"mainSplit={main.Width}x{main.Height} split={main.SplitterDistance}");
            File.WriteAllLines(Path.Combine(_store.DataDir, "ui-diag.txt"), lines);
        }
        catch { /* diagnostics must never break the UI */ }
    }

    /// <summary>Registers a card as a movable/visible tile and wires its expand toggle.</summary>
    private void RegisterTile(string key, Widgets.Card card)
    {
        _tiles[key] = card;
        card.TileResizeRequested += ToggleTileSize;
    }

    /// <summary>Double-click on a card header gives it the whole pane; a second double-click restores.</summary>
    private void ToggleTileSize(Widgets.Card card)
    {
        SplitterPanel? panel = null;
        for (Control? parent = card.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is SplitterPanel splitterPanel) { panel = splitterPanel; break; }
        }
        if (panel?.Parent is not SplitContainer split) return;


        var span = split.Orientation == Orientation.Vertical ? split.Width : split.Height;
        if (_tileRestore.TryGetValue(card, out var previous))
        {
            split.SplitterDistance = Math.Clamp(previous, 60, Math.Max(60, span - 60));
            _tileRestore.Remove(card);
        }
        else
        {
            _tileRestore[card] = split.SplitterDistance;
            var first = ReferenceEquals(split.Panel1, panel);
            split.SplitterDistance = first ? Math.Max(120, span - 60) : 60;
        }
    }

    /// <summary>Hides or shows one tile and re-flows. Keeps an explicit hidden set:
    /// Control.Visible is EFFECTIVE visibility, so once a tile sits in a collapsed pane it
    /// always reads false and could never be shown again.</summary>
    internal void SetTileHidden(string key, bool hidden)
    {
        if (!_tiles.TryGetValue(key, out var card)) return;
        if (hidden) _hiddenTiles.Add(key); else _hiddenTiles.Remove(key);
        card.Visible = !hidden;
        _rightDashboardReflow?.Invoke();
    }

    /// <summary>Applies the saved tile visibility ("tiles-hidden" holds the hidden keys).</summary>
    private void ApplyTileVisibility()
    {
        _hiddenTiles.Clear();
        foreach (var key in _settings.GetStringList("tiles-hidden")) _hiddenTiles.Add(key);
        foreach (var (key, card) in _tiles) card.Visible = !_hiddenTiles.Contains(key);
        foreach (var (key, card) in _tiles)
        {
            var hiddenNow = _hiddenTiles.Contains(key);
            Control? parent = card.Parent;
            if (parent is SplitterPanel panel && panel.Parent is SplitContainer split)
            {
                if (ReferenceEquals(split.Panel1, panel)) split.Panel1Collapsed = hiddenNow;
                else split.Panel2Collapsed = hiddenNow;
            }
            else if (parent is TableLayoutPanel table)
            {
                var position = table.GetPositionFromControl(card);
                if (position.Row >= 0 && position.Row < table.RowStyles.Count)
                    table.RowStyles[position.Row] = hiddenNow
                        ? new RowStyle(SizeType.Absolute, 0)
                        : new RowStyle(SizeType.Percent, 100f / Math.Max(1, table.RowCount));
            }
            else if (parent is Panel panelHost && panelHost.Parent is SplitContainer splitHost)
            {
                if (ReferenceEquals(splitHost.Panel1, panelHost)) splitHost.Panel1Collapsed = hiddenNow;
                else if (ReferenceEquals(splitHost.Panel2, panelHost)) splitHost.Panel2Collapsed = hiddenNow;
            }
        }
        // The chart split itself collapses hidden pnl/category panels above. When BOTH are
        // hidden, collapse the chart stack's parent pane too; otherwise its old splitter size
        // remains as a blank band between Open Positions and Trade History.
        if (_tiles.TryGetValue("pnl", out var pnlCard) && _tiles.TryGetValue("category", out var categoryCard) &&
            pnlCard.Parent is SplitterPanel chartPanel && chartPanel.Parent is SplitContainer chartSplit &&
            chartSplit.Parent is SplitterPanel chartStackPanel && chartStackPanel.Parent is SplitContainer chartStack &&
            ReferenceEquals(chartStack.Panel1, chartStackPanel))
            chartStack.Panel1Collapsed = _hiddenTiles.Contains("pnl") && _hiddenTiles.Contains("category");

        ReflowTileHosts();
        _rightDashboardReflow?.Invoke();
        PerformLayout();
    }

    /// <summary>After a tile is hidden its siblings must take the freed space: hidden rows and
    /// columns collapse to zero and the remaining ones share the host evenly.</summary>
    private void ReflowTileHosts()
    {
        var hosts = _tiles.Values.Select(card => card.Parent).OfType<TableLayoutPanel>().Distinct().ToList();
        foreach (var host in hosts)
        {
            if (host.RowCount <= 0) continue;
            var liveRows = new HashSet<int>();
            var liveCols = new HashSet<int>();
            foreach (Control child in host.Controls)
            {
                var position = host.GetPositionFromControl(child);
                if (position.Row < 0 || !child.Visible) continue;
                liveRows.Add(position.Row);
                liveCols.Add(position.Column);
            }
            if (liveRows.Count == 0) continue;

            // A card alone in a row still lands in its own column, so the stack alternated
            // between x=0 and x=<column gap> — the ragged left edge. If no row has two live
            // cards, collapse the host to a single column.
            var perRow = host.Controls.Cast<Control>()
                .Where(c => c.Visible)
                .Select(c => host.GetPositionFromControl(c).Row)
                .GroupBy(r => r)
                .Select(g => g.Count())
                .DefaultIfEmpty(1).Max();
            var columns = perRow > 1 ? host.ColumnCount : 1;

            host.SuspendLayout();
            if (columns == 1)
            {
                // run every time: the first pass may find the host already single-column, and a
                // card left in cell (1,row) still carried that column's x offset
                foreach (Control child in host.Controls)
                {
                    var cell = host.GetPositionFromControl(child);
                    if (cell.Row < 0) continue;
                    host.SetColumnSpan(child, 1);
                    if (cell.Column != 0) host.SetCellPosition(child, new TableLayoutPanelCellPosition(0, cell.Row));
                }
            }
            if (host.ColumnCount != columns)
            {
                // a child left in column 1 kept that cell's x offset, so the stack alternated
                // between x=0 and x=<gap>; move every card to the single column
                foreach (Control child in host.Controls)
                {
                    host.SetColumnSpan(child, 1);
                    var cell = host.GetPositionFromControl(child);
                    if (cell.Row >= 0) host.SetCellPosition(child, new TableLayoutPanelCellPosition(0, cell.Row));
                }
                host.ColumnCount = columns;
                host.ColumnStyles.Clear();
                for (var c = 0; c < columns; c++) host.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            }
            while (host.RowStyles.Count < host.RowCount) host.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            while (host.ColumnStyles.Count < host.ColumnCount) host.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            // Stacked cards get the height their content actually needs and the leftover goes
            // to the busiest card. Equal or weighted rows left the one-line alert card mostly
            // empty — the "hole" between tiles the owner kept seeing.
            int Natural(Control card)
            {
                var height = Theme.UiSmall.Height + Theme.PadS * 2;
                foreach (var body in card.Controls.OfType<Control>())
                {
                    var rows = body.Controls.Cast<Control>().Count(c => c.Visible);
                    if (rows == 0) continue;
                    var rowHeight = body.Controls.Cast<Control>().Where(c => c.Visible)
                        .Max(c => Math.Max(c.MinimumSize.Height, c.Height));
                    height += rows * Math.Max(rowHeight, Theme.UiSmall.Height + 4);
                }
                return Math.Max(46, height);
            }

            var naturals = new Dictionary<int, int>();
            foreach (var r in liveRows)
            {
                var card = host.Controls.Cast<Control>().FirstOrDefault(c =>
                    c.Visible && host.GetPositionFromControl(c).Row == r);
                naturals[r] = card is null ? 60 : Natural(card);
            }

            var gapTotal = liveRows.Count * Theme.CardGap;
            var free = host.ClientSize.Height - gapTotal - naturals.Values.Sum();
            var likely = naturals.Count > 0 ? naturals.MaxBy(kv => kv.Value).Key : -1;
            for (var r = 0; r < host.RowCount; r++)
            {
                if (!liveRows.Contains(r)) { host.RowStyles[r] = new RowStyle(SizeType.Absolute, 0f); continue; }
                if (columns > 1)
                {
                    // side-by-side cards: equal halves fill the width, so equal rows are right
                    host.RowStyles[r] = new RowStyle(SizeType.Percent, 100f);
                    continue;
                }
                var want = naturals[r];
                if (r == likely && free > 0) want += free / Math.Max(1, naturals.Count);
                if (free < 0 && r == likely) want = Math.Max(46, want + free);
                host.RowStyles[r] = new RowStyle(SizeType.Absolute, want);
            }

            for (var c = 0; c < host.ColumnCount; c++)
                host.ColumnStyles[c] = liveCols.Contains(c)
                    ? new ColumnStyle(SizeType.Percent, 100f)
                    : new ColumnStyle(SizeType.Absolute, 0f);
            host.ResumeLayout(true);
        }
    }

    private void OpenTileLayout()
    {
        var tiles = _tiles.Select(pair => (pair.Key, Title: pair.Value.Title, Visible: pair.Value.Visible)).ToList();
        var hidden = _tiles.Where(pair => !pair.Value.Visible).Select(pair => pair.Key).ToList();
        using var dialog = new TileLayoutDialog(tiles, hidden);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        _settings.Set("tiles-hidden", JsonSerializer.SerializeToNode(dialog.SelectedHidden().ToArray()));
        _settings.Save();
        ApplyTileVisibility();
    }

    private void BuildHistoryTabs(Widgets.Card card)
    {
        var modes = new[] { ("equity", "historyEquity"), ("drawdown", "historyDrawdown"), ("api", "historyApi") };
        var tabs = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            // Anchor=Right on a zero-size parent threw inside DefaultLayout.ComputeAnchoredBounds
            // (the dashboard then failed to open); a right dock lays out once the parent exists
            Dock = DockStyle.Right,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Theme.Bg2,
            Margin = new Padding(0),
        };
        for (var i = 0; i < modes.Length; i++)
        {
            var mode = modes[i].Item1;
            var tab = Widgets.MakeButton(I18n.T(modes[i].Item2), () =>
            {
                _historyMode = mode;
                _settings.Set("history-mode", JsonSerializer.SerializeToNode(mode));
                _settings.Save();
                SyncHistoryTabs();
                RenderHistoryChart();
            }, mode == _historyMode ? "accent" : "ghost");
            tab.AutoSize = false;
            tab.MinimumSize = new Size(0, 24);
            tab.Size = new Size(86, 24);
            _historyTabs[i] = tab;
            tabs.Controls.Add(tab);
        }
        card.Header.Controls.Add(tabs);
        var tabButtons = tabs.Controls.OfType<Widgets.FlatButton>().ToList();
        _retranslate.Add(() =>
        {
            for (var i = 0; i < modes.Length && i < tabButtons.Count; i++) tabButtons[i].Text = I18n.T(modes[i].Item2);
        });
        void LayoutHistoryTabs()
        {
            var rightAligned = card.Header.Width - tabs.Width - Theme.PadM;
            if (rightAligned > card._titleLabel.Right + Theme.PadS)
            {
                // fits beside the title
                card.Header.Height = 30;
                tabs.Location = new Point(rightAligned, Math.Max(0, (card.Header.Height - tabs.Height) / 2));
            }
            else
            {
                // narrow panel: second header row instead of overlapping the title
                card.Header.Height = 56;
                tabs.Location = new Point(card.Header.Width - tabs.Width - Theme.PadM, 30);
            }
        }
        card.Header.Resize += (_, _) => LayoutHistoryTabs();
        card._titleLabel.SizeChanged += (_, _) => LayoutHistoryTabs();
        LayoutHistoryTabs();
        SyncHistoryTabs();
    }

    private void SyncHistoryTabs()
    {
        var modes = new[] { "equity", "drawdown", "api" };
        for (var i = 0; i < _historyTabs.Length; i++)
        {
            var active = modes[i] == _historyMode;
            _historyTabs[i].Accent = active;
            _historyTabs[i].Ghost = !active;
            _historyTabs[i].ForeColor = active ? Theme.Blue : Theme.Text2;
            _historyTabs[i].Invalidate();
        }
    }

    private void BuildTradesGrid(Widgets.Card card)
    {
        _tradesGrid.Dock = DockStyle.Fill;
        var cols = new[]
        {
            (I18n.T("colTime"), typeof(string), 74), (I18n.T("colAction"), typeof(string), 54),
            (I18n.T("colSide"), typeof(string), 44), (I18n.T("colMarket"), typeof(string), 190),
            (I18n.T("colPrice"), typeof(double), 54), (I18n.T("colSize"), typeof(double), 54),
            (I18n.T("colKelly"), typeof(double), 48), (I18n.T("colExit"), typeof(string), 66),
        };
        var tradesColKeys = new[] { "colTime", "colAction", "colSide", "colMarket", "colPrice", "colSize", "colKelly", "colExit" };
        _retranslate.Add(() =>
        {
            for (var i = 0; i < tradesColKeys.Length && i < _tradesGrid.Columns.Count; i++)
                _tradesGrid.Columns[i].HeaderText = I18n.T(tradesColKeys[i]);
        });
        foreach (var (name, type, weight) in cols)
        {
            var col = _tradesGrid.Columns.Add(name, name);
            _tradesGrid.Columns[col].ValueType = type;
            _tradesGrid.Columns[col].SortMode = DataGridViewColumnSortMode.Automatic;
            _tradesGrid.Columns[col].FillWeight = weight;
            _tradesGrid.Columns[col].MinimumWidth = 30;
        }
        // The time cell shows only HH:mm:ss, so the grid's own text sort put trades
        // from different days in the wrong order. Every row carries its epoch
        // timestamp in Tag, and the time column is ordered by that number instead.
        _tradesGrid.SortCompare += (_, e) =>
        {
            if (e.Column.Index != 0) return;
            if (_tradesGrid.Rows[e.RowIndex1].Tag is not double left ||
                _tradesGrid.Rows[e.RowIndex2].Tag is not double right) return;
            e.SortResult = left.CompareTo(right);
            e.Handled = true;
        };
        _tradesGrid.ColumnHeaderMouseClick += (_, e) =>
        {
            if (e.ColumnIndex < 0 || e.ColumnIndex >= _tradesGrid.Columns.Count) return;
            var columnName = _tradesGrid.Columns[e.ColumnIndex].Name;
            _settings.Set("trades-sort-col", JsonSerializer.SerializeToNode(columnName));
            BeginInvoke(() =>
            {
                _settings.Set("trades-sort-dir", JsonSerializer.SerializeToNode(_tradesGrid.SortOrder.ToString()));
                _settings.Save();
            });
        };
        _tradesGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
        _tradesGrid.ScrollBars = ScrollBars.Vertical;
        _tradesGrid.RowTemplate.Height = 24;
        void FitTradeColumns() => FitColumns(_tradesGrid, 0.40);
        _tradesGrid.SizeChanged += (_, _) => FitTradeColumns();
        FitTradeColumns();
        StyleGrid(_tradesGrid);
        card.Body.Controls.Add(_tradesGrid);
    }

    private void BuildRightColumn(Control parentPanel)
    {
        const int minimumLogHeight = 135;
        // Every tile sits in its own splitter so each one resizes on its own:
        //   right      = [tiles | log]
        //   tilesHost  = [status row | content row]
        //   statusRow  = [attention | providers]
        //   contentRow = [risk | exit]
        var right = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterWidth = Theme.Splitter,
            FixedPanel = FixedPanel.None,
            BackColor = Theme.Bg,
        };
        var tilesHost = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = Theme.Splitter, FixedPanel = FixedPanel.None, BackColor = Theme.Bg };
        var statusRow = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterWidth = Theme.Splitter, FixedPanel = FixedPanel.None, BackColor = Theme.Bg };
        var contentRow = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, SplitterWidth = Theme.Splitter, FixedPanel = FixedPanel.None, BackColor = Theme.Bg };

        var attentionCard = new Widgets.Card(I18n.T("attentionTitle")) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, Theme.CardGap, Theme.CardGap) };
        RegisterTile("attention", attentionCard);
        _retranslate.Add(() => attentionCard.SetTitle(I18n.T("attentionTitle")));
        _attentionCount.Text = "0";
        attentionCard.Header.Controls.Add(_attentionCount);
        void LayoutAttentionCount()
        {
            _attentionCount.Location = new Point(
                Math.Min(attentionCard.Header.Width - _attentionCount.Width - Theme.PadS,
                         attentionCard._titleLabel.Right + Theme.PadS),
                Theme.PadXs + 3);
        }
        attentionCard.Header.Resize += (_, _) => LayoutAttentionCount();
        _attentionCount.TextChanged += (_, _) => LayoutAttentionCount();
        LayoutAttentionCount();
        attentionCard.Body.Controls.Add(_attentionList);

        var providersCard = new Widgets.Card(I18n.T("providerHealth")) { Dock = DockStyle.Fill, Margin = new Padding(Theme.CardGap, 0, 0, Theme.CardGap) };
        RegisterTile("providers", providersCard);
        _retranslate.Add(() => providersCard.SetTitle(I18n.T("providerHealth")));
        providersCard.Body.Controls.Add(_providerList);

        var riskCard = new Widgets.Card(I18n.T("riskLimits")) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, Theme.CardGap, 0) };
        RegisterTile("risk", riskCard);
        _retranslate.Add(() => riskCard.SetTitle(I18n.T("riskLimits")));
        var riskGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, BackColor = Theme.Bg2, Padding = Padding.Empty, Margin = Padding.Empty };
        for (var i = 0; i < 6; i++)
        {
            // Percent rows: the risk tile is user-resizable, and fixed 42px rows escaped the card
            // as soon as the user shrank it. Proportional rows always stay inside.
            var meter = new Widgets.RiskMeter { Dock = DockStyle.Fill, MinimumSize = new Size(0, 18), Margin = new Padding(Theme.PadS, 2, Theme.PadS, 2) };
            _riskMeters.Add(meter);
            riskGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / 6f));
            riskGrid.Controls.Add(meter, 0, i);
        }
        riskCard.Body.Controls.Add(riskGrid);

        var exitCard = new Widgets.Card(I18n.T("exitBreakdown")) { Dock = DockStyle.Fill, Margin = new Padding(Theme.CardGap, 0, 0, 0) };
        RegisterTile("exit", exitCard);
        _retranslate.Add(() => exitCard.SetTitle(I18n.T("exitBreakdown")));
        _exitList.SizeChanged += (_, _) => FitListRows(_exitList);
        exitCard.Body.Controls.Add(_exitList);
        statusRow.Panel1.Controls.Add(attentionCard);
        statusRow.Panel2.Controls.Add(providersCard);
        contentRow.Panel1.Controls.Add(riskCard);
        contentRow.Panel2.Controls.Add(exitCard);
        tilesHost.Panel1.Controls.Add(statusRow);
        tilesHost.Panel2.Controls.Add(contentRow);

        var statusCards = new[] { (Key: "attention", Card: attentionCard), (Key: "providers", Card: providersCard) };
        var contentCards = new[] { (Key: "risk", Card: riskCard), (Key: "exit", Card: exitCard) };
        bool TileVisible(string key, Widgets.Card card) => !_hiddenTiles.Contains(key);

        static int Axis(SplitContainer split) =>
            split.Orientation == Orientation.Vertical ? split.Width : split.Height;

        // a hidden tile hands its space to its sibling instead of leaving a hole
        void ApplyCollapse()
        {
            var statusVisible = statusCards.Count(item => TileVisible(item.Key, item.Card));
            var contentVisible = contentCards.Count(item => TileVisible(item.Key, item.Card));
            tilesHost.Panel1Collapsed = statusVisible == 0;
            tilesHost.Panel2Collapsed = contentVisible == 0;
            if (statusVisible > 0)
            {
                statusRow.Panel1Collapsed = !TileVisible("attention", attentionCard);
                statusRow.Panel2Collapsed = !TileVisible("providers", providersCard);
            }
            if (contentVisible > 0)
            {
                contentRow.Panel1Collapsed = !TileVisible("risk", riskCard);
                contentRow.Panel2Collapsed = !TileVisible("exit", exitCard);
            }
            right.Panel1Collapsed = statusVisible == 0 && contentVisible == 0;
        }

        void ClampSplit(SplitContainer split, int head, int tail)
        {
            var span = Axis(split);
            if (span < head + tail + split.SplitterWidth) return;
            var clamped = Math.Clamp(split.SplitterDistance, head, span - tail - split.SplitterWidth);
            if (clamped != split.SplitterDistance) split.SplitterDistance = clamped;
        }

        void ReflowRight()
        {
            ApplyCollapse();
            if (_draggingSplitter) return;
            if (!tilesHost.Panel1Collapsed && !tilesHost.Panel2Collapsed) ClampSplit(tilesHost, 90, 120);
            if (!statusRow.Panel1Collapsed && !statusRow.Panel2Collapsed) ClampSplit(statusRow, 140, 140);
            if (!contentRow.Panel1Collapsed && !contentRow.Panel2Collapsed) ClampSplit(contentRow, 140, 140);
            if (!right.Panel1Collapsed && !right.Panel2Collapsed) ClampSplit(right, 90, minimumLogHeight);
        }
        _rightDashboardReflow = ReflowRight;

        void WireSplit(string key, SplitContainer split)
        {
            split.SplitterMoving += (_, _) => _draggingSplitter = true;
            split.SplitterMoved += (_, _) =>
            {
                _draggingSplitter = false;
                var span = Axis(split);
                if (span > 0)
                {
                    _settings.Set(key, JsonSerializer.SerializeToNode(Math.Round(split.SplitterDistance / (double)span, 4)));
                    _settings.Save();
                }
                if (span > 0) _splitSpans[split] = (span, split.SplitterDistance);
            };
        }
        WireSplit("panel-upper-frac", right);
        WireSplit("panel-statuscontent-frac", tilesHost);
        WireSplit("panel-status-frac", statusRow);
        WireSplit("panel-content-frac", contentRow);
        right.SizeChanged += (_, _) => ReflowRight();
        ReflowRight();
        var logCard = new Widgets.Card(I18n.T("liveLog")) { Dock = DockStyle.Fill };
        RegisterTile("log", logCard);
        _retranslate.Add(() => logCard.SetTitle(I18n.T("liveLog")));
        var logControls = new FlowLayoutPanel
        {
            // right-to-left flow hugs the right edge and wraps instead of
            // overflowing when the right column is narrow
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = true,
            AutoSize = false,
            BackColor = Theme.Bg2,
            Margin = new Padding(0),
        };
        _autoscroll.Margin = new Padding(0, 6, Theme.BtnGap, 0);
        logControls.Controls.Add(Widgets.MakeButton(I18n.T("clearBtn"), ClearLog, "ghost"));
        logControls.Controls.Add(Widgets.MakeButton(I18n.T("copyBtn"), CopyLog, "ghost"));
        logControls.Controls.Add(Widgets.MakeButton(I18n.T("exportBtn"), ExportLog, "ghost"));
        logControls.Controls.Add(Widgets.MakeButton(I18n.T("folderBtn"), () => BotProcessService.OpenInExplorer(_store.DataDir), "ghost"));
        logControls.Controls.Add(_autoscroll);
        logCard.Header.Controls.Add(logControls);
        var logBtns = logControls.Controls.OfType<Widgets.FlatButton>().ToList();
        var fullTexts = logBtns.Select(b => b.Text).ToList();
        var icons = new[] { "✕", "⎘", "⬇", "📂" };
        var logBtnKeys = new[] { "clearBtn", "copyBtn", "exportBtn", "folderBtn" };
        _retranslate.Add(() =>
        {
            for (var i = 0; i < logBtnKeys.Length && i < fullTexts.Count; i++) fullTexts[i] = I18n.T(logBtnKeys[i]);
            LayoutLogControls();
        });
        void LayoutLogControls()
        {
            // measure the title text directly — Dock=Left AutoSize width lags
            // behind during layout, and a stale Right value overlaps the controls
            var titleW = TextRenderer.MeasureText(logCard._titleLabel.Text, logCard._titleLabel.Font).Width;
            var left = Math.Max(Theme.PadM + titleW + Theme.PadS, Theme.PadM);
            var width = logCard.Header.Width - left - Theme.PadS;
            if (width < 140)
            {
                left = Theme.PadM;
                width = logCard.Header.Width - left - Theme.PadS;
            }
            width = Math.Max(1, width);
            var narrow = width < 460;
            logCard.Header.Height = narrow ? 58 : 30; // second control row when narrow
            logControls.SetBounds(left, 0, width, logCard.Header.Height);
            for (var i = 0; i < logBtns.Count; i++)
            {
                if (narrow)
                {
                    logBtns[i].AutoSize = false;
                    logBtns[i].MinimumSize = new Size(30, 26);
                    logBtns[i].Size = new Size(34, 26);
                    logBtns[i].Text = icons[i];
                }
                else if (logBtns[i].Text != fullTexts[i])
                {
                    logBtns[i].AutoSize = true;
                    logBtns[i].Text = fullTexts[i];
                }
            }
        }
        logCard.Header.Resize += (_, _) => LayoutLogControls();
        LayoutLogControls();
        logCard.Body.Controls.Add(_logBox);
        right.Panel2.Controls.Add(logCard);

        right.Panel1.Controls.Add(tilesHost);
        parentPanel.Controls.Add(right);

        // Restore once, after ApplyTileVisibility() has collapsed the hidden tiles (Load order),
        // then let the shared resize pass scale the rest.
        Load += (_, _) =>
        {
            void Restore(string key, SplitContainer split, double def, int head, int tail)
            {
                if (split.Panel1Collapsed || split.Panel2Collapsed) return;
                var span = Axis(split);
                if (span < head + tail + split.SplitterWidth) return;
                var frac = _settings.GetDouble(key, def);
                split.SplitterDistance = Math.Clamp((int)Math.Round(span * frac), head, span - tail - split.SplitterWidth);
                _splitSpans[split] = (span, split.SplitterDistance);
            }
            ReflowRight();
            Restore("panel-statuscontent-frac", tilesHost, 0.42, 90, 120);
            Restore("panel-status-frac", statusRow, 0.5, 140, 140);
            Restore("panel-content-frac", contentRow, 0.5, 140, 140);
            Restore("panel-upper-frac", right, 0.58, 90, minimumLogHeight);
        };
    }

    private Control BuildPositionsCard()
    {
        var card = new Widgets.Card(I18n.T("openPositions")) { Dock = DockStyle.Fill };
        _retranslate.Add(() => card.SetTitle(I18n.T("openPositions")));
        _positionsCount.Text = "0";
        card.Header.Controls.Add(_positionsCount);
        card.Header.Controls.Add(_catFilters);
        PositionHeaderRow(card, _positionsCount, _catFilters);

        // 9 columns instead of 13: the full set needs ~1130px and the pane has ~540, which is what
        // produced the horizontal scrollbar and elided cells. Fair/cost/category/age live in the
        // position details dialog.
        var cols = new[]
        {
            (I18n.T("colMarket"), typeof(string), 240), (I18n.T("colSide"), typeof(string), 46),
            (I18n.T("colEntry"), typeof(double), 56), (I18n.T("colCurrent"), typeof(double), 64),
            (I18n.T("colShares"), typeof(double), 56), (I18n.T("colValue"), typeof(double), 70),
            (I18n.T("colPnlUsd"), typeof(double), 64), (I18n.T("colPnlPct"), typeof(double), 58),
            (I18n.T("colEdge"), typeof(double), 54),
        };
        var posColKeys = new[] { "colMarket", "colSide", "colEntry", "colCurrent", "colShares", "colValue", "colPnlUsd", "colPnlPct", "colEdge" };
        _retranslate.Add(() =>
        {
            for (var i = 0; i < posColKeys.Length && i < _positionsGrid.Columns.Count; i++)
                _positionsGrid.Columns[i].HeaderText = I18n.T(posColKeys[i]);
        });
        foreach (var (name, type, width) in cols)
        {
            var idx = _positionsGrid.Columns.Add(name, name);
            var col = _positionsGrid.Columns[idx];
            col.ValueType = type;
            col.SortMode = DataGridViewColumnSortMode.Automatic;
            col.Width = width;
            // fill the pane instead of overflowing it: the 13 columns are wider than the card at 1536px
            col.FillWeight = width;
            col.MinimumWidth = 30;
            col.DefaultCellStyle.Alignment = type == typeof(string)
                ? DataGridViewContentAlignment.MiddleLeft
                : DataGridViewContentAlignment.MiddleRight;
        }
        void FitPositionColumns()
        {
            // below 460px the entry/current/shares/edge columns collapse into "…"; the details
            // dialog still has the full row
            var narrow = _positionsGrid.ClientSize.Width < 460;
            foreach (var index in new[] { 2, 3, 4, 8 })
                if (index < _positionsGrid.Columns.Count) _positionsGrid.Columns[index].Visible = !narrow;
            FitColumns(_positionsGrid, 0.42);
        }
        _positionsGrid.SizeChanged += (_, _) => FitPositionColumns();
        FitPositionColumns();

        _positionsGrid.CellClick += PositionsGrid_CellClick;
        _positionsGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
        _positionsGrid.ScrollBars = ScrollBars.Vertical;
        _positionsGrid.RowTemplate.Height = 24;
        StyleGrid(_positionsGrid);

        card.Body.Controls.Add(_positionsGrid);
        return card;
    }

    /// <summary>Places header widgets after the title: count badge, then trailing
    /// widget (filters / tabs / controls) right-aligned — no overlap by design.</summary>
    private static void PositionHeaderRow(Widgets.Card card, Control count, Control trailing)
    {
        void Layout()
        {
            count.Location = new Point(card._titleLabel.Right + Theme.PadS, Theme.PadXs + 3);
            if (trailing.Height > card.Header.Height) trailing.Height = card.Header.Height;
            trailing.Location = new Point(card.Header.Width - trailing.Width - Theme.PadM,
                Math.Max(0, (card.Header.Height - trailing.Height) / 2));
        }
        card.Header.Resize += (_, _) => Layout();
        count.TextChanged += (_, _) => Layout();
        card._titleLabel.SizeChanged += (_, _) => Layout();
        Layout();
    }

    private static DataGridView MakeGrid() => new()
    {
        Dock = DockStyle.Fill,
        AllowUserToAddRows = false,
        AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false,
        ReadOnly = true,
        RowHeadersVisible = false,
        SelectionMode = DataGridViewSelectionMode.CellSelect,
        MultiSelect = false,
        BackgroundColor = Theme.Bg2,
        BorderStyle = BorderStyle.None,
        EnableHeadersVisualStyles = false,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None,
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
    };

    private static void StyleGrid(DataGridView grid)
    {
        grid.ColumnHeadersDefaultCellStyle.BackColor = Theme.Bg3;
        grid.ColumnHeadersDefaultCellStyle.ForeColor = Theme.Text2;
        grid.ColumnHeadersDefaultCellStyle.Font = Theme.UiSmall;
        grid.DefaultCellStyle.BackColor = Theme.Bg2;
        grid.DefaultCellStyle.ForeColor = Theme.Text;
        grid.DefaultCellStyle.Font = Theme.MonoSmall;
        grid.DefaultCellStyle.SelectionBackColor = Theme.Blue2;
        grid.DefaultCellStyle.SelectionForeColor = Theme.Text;
        grid.GridColor = Theme.Border;
        grid.RowHeadersDefaultCellStyle.BackColor = Theme.Bg2;
    }

    private static Label MakeSummary() => new()
    {
        Font = Theme.UiSmall,
        ForeColor = Theme.Text3,
        AutoSize = false,
        Height = 18,
        TextAlign = ContentAlignment.MiddleLeft,
        Padding = new Padding(Theme.PadM, 0, 0, 0),
    };

    private static Label MakeCountBadge() => new()
    {
        UseMnemonic = false,
        Font = Theme.UiSmall,
        ForeColor = Theme.Text,
        BackColor = Theme.Blue2,
        AutoSize = true,
        Padding = new Padding(6, 2, 6, 2),
        TextAlign = ContentAlignment.MiddleCenter,
    };

    private static FlowLayoutPanel MakeList() => new()
    {
        Dock = DockStyle.Fill,
        FlowDirection = FlowDirection.TopDown,
        WrapContents = false,
        AutoScroll = true,
        BackColor = Theme.Bg2,
    };

    private string GetCatColor(string cat)
    {
        if (!_catColorCache.TryGetValue(cat, out var color))
        {
            color = Theme.CatPalette[_catColorIdx++ % Theme.CatPalette.Length];
            _catColorCache[cat] = color;
        }
        return color;
    }

    // ── data wiring ────────────────────────────────────────────────────
    private void WireEvents()
    {
        _refreshTimer.Tick += async (_, _) => await RefreshAll();
        _logFlush.Tick += (_, _) => FlushLogQueue();
        _refreshDebounce.Tick += async (_, _) =>
        {
            _refreshDebounce.Stop();
            await RefreshAll();
        };
        _store.FileChanged += _ => SafeRefresh();
        _store.BotOutput += entry => BeginInvoke(() => AppendLogEntry(entry));
        _bot.BotOutput += entry => BeginInvoke(() => AppendLogEntry(entry));
        _bot.BotStopped += code => BeginInvoke(() =>
        {
            _botRunning = false;
            UpdateBotStatusBadge();
            var message = I18n.Tf("botStopped", code);
            AppendLogEntry(new DashboardModel.LogEntry(DateTimeOffset.UtcNow.ToString("o"), "WARNING", message,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            _notifications.Add(new DashboardModel.Notification("lifecycle",
                code is 0 or -1 ? "info" : "warning", DateTimeOffset.UtcNow.ToString("o"), message, "", false));
        });
    }

    // The bot writes portfolio/trades/logs continuously, so FileChanged fires many times a
    // second; each refresh re-reads and repaints everything. Coalesce bursts into one render.
    private readonly System.Windows.Forms.Timer _refreshDebounce = new() { Interval = 400 };

    private void SafeRefresh()
    {
        _refreshDebounce.Stop();
        _refreshDebounce.Start();
    }

    private string? _lastRenderSig;
    private string? _providerSig, _exitSig, _attentionSig;
    private string? _providerOrder;

    /// <summary>Вписывает окно в рабочую область экрана — при смене разрешения
    /// панель больше не остаётся за краем экрана.</summary>
    /// <summary>Диагностика положения окна: пишем в файл, чтобы по факту видеть,
    /// что происходит на втором мониторе (из SSH сессию пользователя не видно).</summary>
    private void LogWindowState(string tag)
    {
        try
        {
            var wa = Screen.FromControl(this).WorkingArea;
            var screen = Screen.FromControl(this);
            var line = $"[{DateTime.Now:HH:mm:ss}] {tag} state={WindowState} bounds={Bounds} " +
                       $"screen={screen.Bounds} work={wa} primary={screen.Primary} dpi={DeviceDpi} " +
                       $"autoscale={AutoScaleFactor} minimum={MinimumSize}\n";
            File.AppendAllText(@"C:\Users\Public\pmb-window-diag.txt", line);
        }
        catch { /* diagnostics is best-effort */ }
    }

    /// <summary>Audit modes set this so a small session-0 desktop does not resize the form.</summary>
    internal static bool SkipAutoClamp;

    private void ClampToScreen()
    {
        if (SkipAutoClamp) return;
        var wa = Screen.FromControl(this).WorkingArea;
        if (wa.Width < MinimumSize.Width) MinimumSize = new Size(wa.Width, MinimumSize.Height);
        if (wa.Height < MinimumSize.Height) MinimumSize = new Size(MinimumSize.Width, wa.Height);
        var w = Math.Min(Width, wa.Width);
        var h = Math.Min(Height, wa.Height);
        var x = Math.Min(Math.Max(Location.X, wa.X), wa.X + wa.Width - w);
        var y = Math.Min(Math.Max(Location.Y, wa.Y), wa.Y + wa.Height - h);
        if (Width != w || Height != h || Location != new Point(x, y))
        {
            LogWindowState("clamp:before");
            SetBounds(x, y, w, h);
            LogWindowState("clamp:after");
        }
    }

    /// <summary>Двойная буферизация: убирает мерцание при каждой перерисовке
    /// (главный источник «всё мигает на каждом шаге» в WinForms).</summary>
    /// <summary>Выравнивает строки провайдеров по текущей ширине панели (вызывается
    /// и из рендера, и из Resize — одинарная подписка, без накопления хендлеров).</summary>
    private void LayoutProviderRows()
    {
        foreach (Control row in _providerList.Controls.OfType<Panel>())
        {
            if (row.Controls.Count < 4) continue;
            row.Width = Math.Max(80, _providerList.ClientSize.Width - Theme.PadS * 2);
            var name = row.Controls[0];
            var state = row.Controls[2];
            var prob = row.Controls[3];
            name.Width = Math.Max(60, row.Width - 170);
            state.Left = Math.Max(name.Right + 2, Math.Max(0, row.Width - 150));
            prob.Left = Math.Max(state.Right + 2, row.Width - 60);
        }
    }

    private static void EnableDoubleBuffer(Control root)
    {
        var prop = typeof(Control).GetProperty("DoubleBuffered",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (root is DataGridView or RichTextBox or FlowLayoutPanel or Label or Panel || root is TableLayoutPanel)
            prop?.SetValue(root, true, null);
        foreach (Control c in root.Controls) EnableDoubleBuffer(c);
    }

    public async Task RefreshAll()
    {
        try
        {
            // Stamp FIRST: re-reading 2000 trades + 2000 estimates and re-rendering cost ~550ms,
            // and the file watcher fires far more often than the data changes.
            var sig = _store.DataStamp() + "|" + I18n.Lang;
            if (sig == _lastRenderSig)
            {
                _lastUpdated.Text = I18n.Tf("updatedAt", DateTime.Now.ToLongTimeString());
                return;
            }
            _lastRenderSig = sig;

            _config = _store.ReadConfig();
            _portfolio = _store.ReadPortfolio();
            if (_portfolio.HasValue) _store.RecordHistory(_portfolio);
            _trades = _store.ReadTrades();
            _estimates = _store.ReadEstimates();
            _pendingOrders = _store.ReadPendingOrders();
            _equityHistory = _store.ReadEquityHistory();
            RenderStats();
            RenderCategoryFilters();
            RenderPositions();
            RenderRiskMeters();
            RenderExitBreakdown();
            RenderAttention();
            RenderProviderHealth();
            RenderCharts();
            RenderTrades();
            _lastUpdated.Text = I18n.Tf("updatedAt", DateTime.Now.ToLongTimeString());
        }
        catch { /* mid-write retries on the next tick */ }
        await Task.CompletedTask;
    }

    // ── stats ──────────────────────────────────────────────────────────
    private void RenderStats()
    {
        if (!_portfolio.HasValue) return;
        var p = _portfolio.Value;
        var bankroll = DashboardModel.Num(p, "bankroll");
        var initial = DashboardModel.Num(p, "initial_bankroll");
        double totalExposure = 0, unrealPnl = 0;
        var posCount = 0;
        if (DashboardModel.TryGet(p, "positions", out var positions) && positions.ValueKind == JsonValueKind.Array)
        {
            foreach (var pos in positions.EnumerateArray())
            {
                posCount++;
                totalExposure += DashboardModel.Num(pos, "shares") * DashboardModel.Num(pos, "current_price");
                unrealPnl += DashboardModel.Num(pos, "unrealized_pnl");
            }
        }
        var portVal = bankroll + totalExposure;
        var realized = DashboardModel.Num(p, "total_realized_pnl");
        var hwm = DashboardModel.Num(p, "high_water_mark");
        var totalTrades = (int)DashboardModel.Num(p, "total_trades");
        var isHalted = DashboardModel.TryGet(p, "is_halted", out var h) && h.ValueKind == JsonValueKind.True;
        var (won, closed) = DashboardModel.ComputeWinRate(_trades);
        var winRate = closed > 0 ? (double)won / closed : 0;

        var ddPct = hwm > 0 ? (hwm - portVal) / hwm * 100 : 0;

        _cards[0].Set(I18n.T("freeCash"), I18n.FmtUsd(bankroll),
            bankroll < 1 ? Theme.Red : bankroll < 5 ? Theme.Amber : Theme.Text,
            I18n.Tf("subInitial", I18n.FmtUsd(initial)),
            initial > 0 ? bankroll / initial : 0, Theme.Green);
        _cards[1].Set(I18n.T("portfolioValue"), I18n.FmtUsd(portVal), Theme.Text,
            I18n.Tf("subDeployed", I18n.FmtUsd(totalExposure)),
            portVal > 0 ? totalExposure / portVal : 0, Theme.Blue);
        _cards[2].Set(I18n.T("realizedPnl"), I18n.FmtSignedUsd(realized),
            realized > 0 ? Theme.Green : realized < 0 ? Theme.Red : Theme.Text,
            I18n.Tf("subTrades", totalTrades), 0, Theme.Green);
        _cards[3].Set(I18n.T("unrealizedPnl"), I18n.FmtSignedUsd(unrealPnl),
            unrealPnl > 0 ? Theme.Green : unrealPnl < 0 ? Theme.Red : Theme.Text,
            I18n.Tf("subOpen", posCount), 0, Theme.Blue);
        _cards[4].Set(I18n.T("drawdown"), $"{ddPct:0.0}%",
            ddPct > 30 ? Theme.Red : ddPct > 15 ? Theme.Amber : Theme.Text,
            I18n.Tf("subHwm", I18n.FmtUsd(hwm)),
            Math.Clamp(ddPct / 50, 0, 1),
            ddPct < 15 ? Theme.Green : ddPct < 30 ? Theme.Amber : Theme.Red);
        _cards[5].Set(I18n.T("winRate"), closed > 0 ? $"{winRate * 100:0.0}%" : "—",
            winRate >= 0.5 ? Theme.Green : winRate >= 0.35 ? Theme.Amber : closed > 0 ? Theme.Red : Theme.Text,
            I18n.Tf("subClosed", won, closed), winRate, Theme.Green);

        _haltedBadge.Visible = isHalted;
    }

    // ── positions ──────────────────────────────────────────────────────
    private void RenderCategoryFilters()
    {
        _catFilters.Controls.Clear();
        if (!_portfolio.HasValue ||
            !(DashboardModel.TryGet(_portfolio.Value, "positions", out var positions) && positions.ValueKind == JsonValueKind.Array))
            return;
        var cats = positions.EnumerateArray()
            .Select(p => DashboardModel.Str(p, "category") is { Length: > 0 } c ? c : "other")
            .Distinct().ToList();
        foreach (var cat in cats)
        {
            var color = GetCatColor(cat);
            var off = _hiddenCategories.Contains(cat);
            var pill = Widgets.MakeButton(cat, () =>
            {
                if (_hiddenCategories.Contains(cat)) _hiddenCategories.Remove(cat);
                else _hiddenCategories.Add(cat);
                RenderCategoryFilters();
                RenderPositions();
            }, "ghost");
            pill.AutoSize = false;
            pill.MinimumSize = new Size(0, 24);
            pill.Size = new Size(TextRenderer.MeasureText(cat, Theme.UiSmall).Width + 26, 24);
            pill.ForeColor = off ? Theme.Text3 : Theme.Text;
            pill.Margin = new Padding(0, 0, Theme.BtnGap, 0);
            pill.Paint += (_, e) =>
            {
                using var b = new SolidBrush(Theme.FromHex(color));
                e.Graphics.FillEllipse(b, 6, pill.Height / 2 - 3, 6, 6);
            };
            _catFilters.Controls.Add(pill);
        }
        _catFilters.Height = 24;
        _catFilters.Width = _catFilters.Controls.OfType<Control>().Sum(c => c.Width + c.Margin.Horizontal);
    }

    private void RenderPositions()
    {
        GridRebind(_positionsGrid, () =>
        {
            _positionsGrid.Rows.Clear();
        var countLabel = _positionsCount;
        if (!_portfolio.HasValue ||
            !(DashboardModel.TryGet(_portfolio.Value, "positions", out var positions) && positions.ValueKind == JsonValueKind.Array) ||
            positions.GetArrayLength() == 0)
        {
            if (countLabel != null) countLabel.Text = "0";
            _positionsGrid.Rows.Add(I18n.T("emptyPositions"));
            return;
        }

        var list = positions.EnumerateArray()
            .Where(p => !_hiddenCategories.Contains(DashboardModel.Str(p, "category") is { Length: > 0 } c ? c : "other"))
            .ToList();
        if (countLabel != null)
            countLabel.Text = list.Count + (_hiddenCategories.Count > 0 ? $" ({positions.GetArrayLength()} total)" : "");

        foreach (var p in list)
        {
            var side = DashboardModel.Str(p, "side");
            var entry = DashboardModel.Num(p, "entry_price");
            var current = DashboardModel.Num(p, "current_price");
            var fair = DashboardModel.NumOrNull(p, "fair_estimate_at_entry");
            var shares = DashboardModel.Num(p, "shares");
            var cost = DashboardModel.Num(p, "size_usd");
            var curVal = shares * current;
            var pnl = DashboardModel.Num(p, "unrealized_pnl");
            var pnlPct = entry > 0 ? (current - entry) / entry : 0;
            double? edge = fair is > 0 ? (side == "YES" ? fair.Value - current : 1 - fair.Value - current) : null;

            var row = _positionsGrid.Rows.Add(
                DashboardModel.Str(p, "question"),
                side,
                entry.ToString("0.00", CultureInfo.CurrentCulture),
                current.ToString("0.00", CultureInfo.CurrentCulture),
                shares.ToString("0.00", CultureInfo.CurrentCulture),
                I18n.FmtUsd(curVal),
                I18n.FmtSignedUsd(pnl), I18n.FmtPct2(pnlPct),
                edge == null ? "—" : $"{edge.Value * 100:0.0}%");
            var cells = _positionsGrid.Rows[row].Cells;
            cells[1].Style.ForeColor = side == "YES" ? Theme.Green : Theme.Blue;
            cells[6].Style.ForeColor = pnl > 0 ? Theme.Green : pnl < 0 ? Theme.Red : Theme.Text;
            cells[7].Style.ForeColor = pnlPct > 0 ? Theme.Green : pnlPct < 0 ? Theme.Red : Theme.Text;
            cells[8].Style.ForeColor = edge == null ? Theme.Text3 : edge >= 0 ? Theme.Green : Theme.Red;
        }
        FitColumns(_positionsGrid, 0.42);
        });
    }

    private void PositionsGrid_CellClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.ColumnIndex != 0 || e.RowIndex < 0 || !_portfolio.HasValue) return;
        if (DashboardModel.TryGet(_portfolio.Value, "positions", out var positions) && positions.ValueKind == JsonValueKind.Array)
        {
            var question = _positionsGrid.Rows[e.RowIndex].Cells[0].Value?.ToString() ?? "";
            foreach (var pos in positions.EnumerateArray())
                if (DashboardModel.Str(pos, "question").StartsWith(question[..Math.Min(question.Length, 40)]))
                {
                    using var dlg = new PositionDialog(pos);
                    dlg.ShowDialog(this);
                    return;
                }
        }
    }

    private static string Truncate(string s, int n) => s.Length > n ? s[..n] + "..." : s;

    // ── risk meters ────────────────────────────────────────────────────
        /// <summary>Переприсоединяет строки таблицы без сброса скролла и выделения —
    /// иначе при каждом refresh грид улетает в начало и «прыгает».</summary>
    private static void GridRebind(DataGridView grid, Action fill)
    {
        var top = grid.FirstDisplayedScrollingRowIndex;
        var sel = grid.SelectedRows.Count > 0 ? grid.SelectedRows[0].Index : -1;
        grid.SuspendLayout();
        fill();
        grid.ResumeLayout();
        if (top >= 0 && top < grid.RowCount) grid.FirstDisplayedScrollingRowIndex = top;
        if (sel >= 0 && sel < grid.Rows.Count) grid.Rows[sel].Selected = true;
    }

    private void RenderRiskMeters()
    {
        if (!_portfolio.HasValue)
        {
            foreach (var m in _riskMeters) m.Set(I18n.T("emptyWaiting"), "", Theme.Text3, 0, false);
            return;
        }
        var p = _portfolio.Value;
        var bankroll = DashboardModel.Num(p, "bankroll");
        double totalExposure = 0, deployed = 0;
        double maxPos = 0;
        var catExp = new Dictionary<string, double>();
        var eventExp = new Dictionary<string, double>(StringComparer.CurrentCultureIgnoreCase);
        var posCount = 0;
        if (DashboardModel.TryGet(p, "positions", out var positions) && positions.ValueKind == JsonValueKind.Array)
        {
            foreach (var pos in positions.EnumerateArray())
            {
                posCount++;
                var size = DashboardModel.Num(pos, "size_usd");
                deployed += size;
                totalExposure += DashboardModel.Num(pos, "shares") * DashboardModel.Num(pos, "current_price");
                maxPos = Math.Max(maxPos, size);
                var cat = DashboardModel.Str(pos, "category") is { Length: > 0 } c ? c : "other";
                catExp[cat] = catExp.GetValueOrDefault(cat) + size;
                var ev = DashboardModel.Str(pos, "event_title").Trim();
                if (ev.Length > 0) eventExp[ev] = eventExp.GetValueOrDefault(ev) + size;
            }
        }
        var portVal = bankroll + totalExposure;
        var maxCategory = catExp.Count > 0 ? catExp.Values.Max() : 0;
        var maxEvent = eventExp.Count > 0 ? eventExp.Values.Max() : 0;
        var hwm = DashboardModel.Num(p, "high_water_mark");
        var drawdown = hwm > 0 ? Math.Max(0, (hwm - portVal) / hwm) : 0;
        var dailyStart = DashboardModel.Num(p, "daily_start_value");
        var dailyLoss = dailyStart > 0 ? Math.Max(0, (dailyStart - portVal) / dailyStart) : 0;

        var liveSafe = Bool("live_trading") && !Bool("allow_unsafe_risk");
        double GetLimit(string key, double def, double cap) =>
            DashboardModel.TryGet(_config, key, out var el) && el.ValueKind == JsonValueKind.Number
                ? liveSafe ? Math.Min(el.GetDouble(), cap) : el.GetDouble() : def;
        var totalLimit = GetLimit("max_total_exposure_pct", 1, 0.90);
        var positionLimit = GetLimit("max_position_pct", 0.15, 0.15);
        var dailyLimit = GetLimit("daily_stop_loss_pct", 0.20, 0.25);
        var drawdownLimit = GetLimit("max_drawdown_pct", 0.50, 0.60);
        var categoryLimit = Num("max_category_exposure_pct", 0.80);
        var eventLimit = Num("max_event_exposure_pct", 0.30);

        string Pct(double value, double limit, int digits = 1) =>
            $"{value * 100:0.#}% / {limit * 100:0}%";

        var meters = new (string Label, double Val, double? Limit, string Text)[]
        {
            (I18n.T("riskTotalExposure"), portVal > 0 ? deployed / portVal : 0, totalLimit, Pct(portVal > 0 ? deployed / portVal : 0, totalLimit, 0)),
            (I18n.T("riskLargestPos"), portVal > 0 ? maxPos / portVal : 0, positionLimit, Pct(portVal > 0 ? maxPos / portVal : 0, positionLimit)),
            (I18n.T("riskLargestCategory"), portVal > 0 ? maxCategory / portVal : 0, categoryLimit, Pct(portVal > 0 ? maxCategory / portVal : 0, categoryLimit)),
            (I18n.T("riskLargestEvent"), portVal > 0 ? maxEvent / portVal : 0, eventLimit, Pct(portVal > 0 ? maxEvent / portVal : 0, eventLimit)),
            (I18n.T("riskDailyLoss"), dailyLoss, dailyLimit, Pct(dailyLoss, dailyLimit)),
            (I18n.T("riskMaxDD"), drawdown, drawdownLimit, Pct(drawdown, drawdownLimit)),
        };

        // Keep six primary risk limits; put them on six spacious rows rather than squeezing
        // eight meters into a short card. Cash and position count already appear elsewhere.
        for (var i = 0; i < _riskMeters.Count; i++) _riskMeters[i].Visible = i < meters.Length;

        for (var i = 0; i < meters.Length && i < _riskMeters.Count; i++)
        {
            var (label, val, limit, text) = meters[i];
            var frac = limit.HasValue ? val / limit.Value : val;
            var valColor = limit.HasValue
                ? frac > 0.85 ? Theme.Red : frac > 0.6 ? Theme.Amber : Theme.Green
                : Theme.Text;
            _riskMeters[i].Set(label, text, valColor, Math.Clamp(frac, 0, 1), limit.HasValue);
        }

        bool Bool(string key) => DashboardModel.TryGet(_config, key, out var el) && el.ValueKind == JsonValueKind.True;
        double Num(string key, double def) => DashboardModel.TryGet(_config, key, out var el) && el.ValueKind == JsonValueKind.Number
            ? el.GetDouble() : def;
    }

    // ── exit breakdown ─────────────────────────────────────────────────
    private void RenderExitBreakdown()
    {
        var sellsAll = _trades
            .Where(t => DashboardModel.Str(t, "action") == "SELL" && DashboardModel.Str(t, "exit_reason").Length > 0)
            .ToList();
        var exitSig = JsonSerializer.Serialize(new { n = sellsAll.Count, I18n.Lang,
            reasons = sellsAll.GroupBy(t => DashboardModel.Str(t, "exit_reason")).ToDictionary(g => g.Key, g => g.Count()) });
        if (exitSig == _exitSig && _exitList.Controls.Count > 0) return;
        _exitSig = exitSig;
        var exitScroll = _exitList.AutoScrollPosition;
        _exitList.SuspendLayout();
        _exitList.Controls.Clear();
        var sells = _trades
            .Where(t => DashboardModel.Str(t, "action") == "SELL" && DashboardModel.Str(t, "exit_reason").Length > 0)
            .ToList();
        if (sells.Count == 0)
        {
            var emptyExit = new Label
            {
                Text = I18n.T("emptyNoTrades"),
                ForeColor = Theme.Text3,
                AutoSize = false,
                AutoEllipsis = true,
                Margin = new Padding(Theme.PadM),
            };
            emptyExit.Size = TextRenderer.MeasureText(emptyExit.Text, emptyExit.Font, new Size(460, int.MaxValue));
            _exitList.Controls.Add(emptyExit);
            return;
        }
        var counts = sells.GroupBy(t => DashboardModel.Str(t, "exit_reason"))
            .OrderByDescending(g => g.Count()).ToList();
        // share the card height: six fixed 34px rows overflowed a 166px body
        var exitBody = Math.Max(0, _exitList.ClientSize.Height);
        var exitRowHeight = counts.Count > 0 && exitBody > 0
            ? Math.Clamp(exitBody / counts.Count - 4, 22, 34)
            : 30;
        foreach (var g in counts)
        {
            var reason = g.Key;
            var count = g.Count();
            var pct = count / (double)sells.Count;
            var row = new ExitRow(reason, count, pct)
            {
                Height = exitRowHeight,
                Margin = new Padding(Theme.PadS, 2, Theme.PadS, 2)
            };
            _exitList.Controls.Add(row);
        }
        _exitList.ResumeLayout();
        _exitList.AutoScrollPosition = new Point(Math.Abs(exitScroll.X), Math.Abs(exitScroll.Y));
    }

    /// <summary>Keeps list rows inside the card body when the panel changes height after a render.</summary>
    private static void FitListRows(FlowLayoutPanel list)
    {
        var rows = list.Controls.Cast<Control>().Where(control => control is Panel).ToList();
        if (rows.Count == 0) return;
        var height = Math.Clamp(list.ClientSize.Height / rows.Count - 4, 22, 34);
        foreach (var row in rows) row.Height = height;
    }

    private sealed class ExitRow : Panel
    {
        public ExitRow(string reason, int count, double pct)
        {
            Height = 30;
            Width = 320;
            BackColor = Theme.Bg2;
            ParentChanged += (_, _) => Stretch();
            Resize += (_, _) => Invalidate();
            var label = new Label
            {
                Text = I18n.ExitLabel(reason),
                Font = Theme.UiSmall,
                ForeColor = Theme.Text2,
                AutoSize = false,
                AutoEllipsis = true,
                Location = new Point(0, 0),
                Size = new Size(100, 16),
            };
            var countLabel = new Label
            {
                Text = count.ToString(),
                Font = Theme.MonoSmall,
                ForeColor = Theme.Text,
                AutoSize = true,
                Location = new Point(104, 0),
            };
            var pctLabel = new Label
            {
                Text = $"{pct * 100:0}%",
                Font = Theme.MonoSmall,
                ForeColor = Theme.Text,
                AutoSize = true,
                Location = new Point(134, 0),
            };
            Controls.AddRange([label, countLabel, pctLabel]);
            Resize += (_, _) =>
            {
                if (Width < 175)
                {
                    // compact: "n (pct%)" in one label, reason label shrinks first
                    countLabel.Text = $"{count} ({pct * 100:0}%)";
                    label.Width = Math.Max(30, Width - countLabel.Width - 8);
                    countLabel.Location = new Point(label.Right + 2, 0);
                    pctLabel.Visible = false;
                }
                else
                {
                    countLabel.Text = count.ToString();
                    countLabel.Location = new Point(104, 0);
                    pctLabel.Visible = true;
                    pctLabel.Location = new Point(134, 0);
                }
                Invalidate();
            };
            Paint += (_, e) =>
            {
                var track = new Rectangle(pctLabel.Right + Theme.PadS, 11, Math.Max(10, Width - pctLabel.Right - Theme.PadS * 2), 6);
                using var trackBrush = new SolidBrush(Theme.Bg3);
                e.Graphics.FillRectangle(trackBrush, track);
                var fillW = (int)(track.Width * Math.Clamp(pct, 0, 1));
                using var fillBrush = new SolidBrush(Theme.FromHex(I18n.ExitColor(reason)));
                e.Graphics.FillRectangle(fillBrush, track.X, track.Y, fillW, track.Height);
            };
        }

        private void Stretch()
        {
            if (Parent is { } p)
            {
                Width = Math.Max(120, p.ClientSize.Width - Theme.PadS * 2);
                p.Resize -= OnParentResize;
                p.Resize += OnParentResize;
                Invalidate();
            }
        }

        private void OnParentResize(object? sender, EventArgs e) => Stretch();
    }

    // ── attention ──────────────────────────────────────────────────────
    private void RenderAttention()
    {
        var items = DashboardModel.BuildAttention(_portfolio, _pendingOrders, _logEntries, _config);
        var attSig = JsonSerializer.Serialize(new { I18n.Lang, items = items.Select(i => new { i.Code, i.Severity, i.Title, i.Detail }) });
        if (attSig == _attentionSig && _attentionList.Controls.Count > 0) return;
        _attentionSig = attSig;
        var attScroll = _attentionList.AutoScrollPosition;
        _attentionCount.Text = items.Count.ToString();
        _attentionCount.BackColor = items.Any(x => x.Severity == "critical") ? Theme.Red2
            : items.Count > 0 ? Theme.Amber2 : Theme.Green2;
        _attentionList.SuspendLayout();
        _attentionList.Controls.Clear();
        if (items.Count == 0)
        {
            var emptyAttention = new Label
            {
                Text = "✓ " + I18n.T("allClear"),
                ForeColor = Theme.Green,
                AutoSize = false,
                AutoEllipsis = true,
                Margin = new Padding(Theme.PadM),
            };
            emptyAttention.Size = TextRenderer.MeasureText(emptyAttention.Text, emptyAttention.Font, new Size(460, int.MaxValue));
            _attentionList.Controls.Add(emptyAttention);
            _attentionList.ResumeLayout();
            _attentionList.AutoScrollPosition = new Point(Math.Abs(attScroll.X), Math.Abs(attScroll.Y));
            return;
        }
        foreach (var item in items)
        {
            var color = item.Severity == "critical" ? Theme.Red : item.Severity == "warning" ? Theme.Amber : Theme.Blue;
            var row = new AttentionRow(item, color) { Margin = new Padding(Theme.PadS, 0, Theme.PadS, Theme.PadS) };
            _attentionList.Controls.Add(row);
        }
        _attentionList.ResumeLayout();
        _attentionList.AutoScrollPosition = new Point(Math.Abs(attScroll.X), Math.Abs(attScroll.Y));
    }

    private sealed class AttentionRow : Panel
    {
        public AttentionRow(DashboardModel.AttentionItem item, Color color)
        {
            Width = 320;
            BackColor = Theme.Bg2;
            ParentChanged += (_, _) => Stretch();
            var title = new Label
            {
                Text = I18n.AttentionTitle(item.Code) is { Length: > 0 } t ? t : item.Title,
                Font = Theme.UiBold,
                ForeColor = Theme.Text,
                AutoSize = false,
                AutoEllipsis = true,
                MaximumSize = new Size(300, 0),
                Location = new Point(16, 0),
            };
            title.Size = TextRenderer.MeasureText(title.Text, title.Font, new Size(300, int.MaxValue));
            var detail = new Label
            {
                Text = item.Detail,
                Font = Theme.UiSmall,
                ForeColor = Theme.Text2,
                AutoSize = false,
                MaximumSize = new Size(300, 0),
                Location = new Point(16, title.Bottom),
            };
            // the detail label had no explicit width, so it hard-clipped at the Label default 100px
            detail.Width = 300;
            detail.Size = TextRenderer.MeasureText(detail.Text, detail.Font, new Size(300, int.MaxValue));
            Controls.Add(title);
            Controls.Add(detail);
            Height = detail.Bottom + Theme.PadXs;
            Width = 320;
            Paint += (_, e) =>
            {
                using var b = new SolidBrush(color);
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.FillEllipse(b, 4, 4, 8, 8);
            };
        }

        private void Stretch()
        {
            if (Parent is { } p)
            {
                Width = Math.Max(120, p.ClientSize.Width - Theme.PadS * 2);
                var textWidth = Math.Max(60, Width - 18);
                Label? titleL = null, detailL = null;
                foreach (Control c in Controls)
                {
                    if (c is Label l)
                    {
                        l.Width = textWidth;
                        l.Height = TextRenderer.MeasureText(l.Text, l.Font,
                            new Size(textWidth, int.MaxValue), TextFormatFlags.WordBreak).Height + 2;
                        l.Left = 16;
                        if (titleL == null) titleL = l; else detailL = l;
                    }
                }
                if (titleL != null && detailL != null) detailL.Top = titleL.Bottom + 2;
                p.Resize -= OnParentResize;
                p.Resize += OnParentResize;
                Height = Controls.OfType<Label>().Max(l => l.Bottom) + Theme.PadXs;
            }
        }

        private void OnParentResize(object? sender, EventArgs e) => Stretch();
    }

    // ── provider health ────────────────────────────────────────────────
    private void RenderProviderHealth()
    {
        var rows = DashboardModel.BuildProviderHealth(_estimates, _logEntries, _config);
        var configured = rows.Where(r => r.Configured || r.Enabled).ToList();
        var visible = configured.Count > 0 ? configured : rows;
        var provSig = JsonSerializer.Serialize(new { I18n.Lang,
            rows = visible.Select(r => new { r.Provider, r.Degraded, r.Configured, r.Enabled, r.LastProbability, r.SampleCount, r.Brier, r.Weight }) });
        var order = string.Join(",", visible.Select(r => r.Provider));
        var panels = _providerList.Controls.OfType<Panel>().ToList();
        var rebuild = order != _providerOrder || panels.Count != visible.Count;
        var provScroll = _providerList.AutoScrollPosition;
        if (!rebuild)
        {
            for (var i = 0; i < visible.Count; i++)
            {
                var row = visible[i];
                var state = row.Degraded ? I18n.T("degraded")
                    : row.Configured ? I18n.T("configured")
                    : row.Enabled ? I18n.T("noKey") : I18n.T("off");
                var latest = row.LastProbability == null ? "—" : $"{row.LastProbability * 100:0.0}%";
                var minSamples = Num("calibration_min_samples", 20);
                var samples = Bool("calibration_weighting_enabled") ? $"n={row.SampleCount}/{minSamples}" : $"n={row.SampleCount}";
                var calibration = row.Brier == null ? samples : $"{samples} · Brier {row.Brier:0.000}";
                var weight = row.Weight == null ? "" : $" · w {row.Weight * 100:0}%";
                var ctl = panels[i].Controls;
                if (ctl.Count < 4) { rebuild = true; break; }
                ctl[0].Text = DashboardModel.ProviderNames.GetValueOrDefault(row.Provider, row.Provider);
                ctl[1].Text = calibration + weight;
                ctl[2].Text = state;
                ctl[2].ForeColor = row.Degraded ? Theme.Red : row.Configured ? Theme.Green : Theme.Text3;
                ctl[3].Text = latest;
            }
            if (!rebuild) { _providerSig = provSig; return; }
        }
        _providerOrder = order;
        _providerSig = provSig;
        _providerList.SuspendLayout();
        _providerList.Controls.Clear();
        // Keep every enabled provider reachable in the scrollable compact status card.
        var shown = visible;
        const int rowHeight = 36;
        foreach (var row in shown)
        {
            var state = row.Degraded ? I18n.T("degraded")
                : row.Configured ? I18n.T("configured")
                : row.Enabled ? I18n.T("noKey") : I18n.T("off");
            var stateColor = row.Degraded ? Theme.Red : row.Configured ? Theme.Green : Theme.Text3;
            var latest = row.LastProbability == null ? "—" : $"{row.LastProbability * 100:0.0}%";
            var minSamples = Num("calibration_min_samples", 20);
            var samples = Bool("calibration_weighting_enabled") ? $"n={row.SampleCount}/{minSamples}" : $"n={row.SampleCount}";
            var calibration = row.Brier == null ? samples : $"{samples} · Brier {row.Brier:0.000}";
            var weight = row.Weight == null ? "" : $" · w {row.Weight * 100:0}%";

            var panel = new Panel { Height = rowHeight, Width = Math.Max(120, _providerList.ClientSize.Width - SystemInformation.VerticalScrollBarWidth), Margin = new Padding(Theme.PadS, 1, Theme.PadS, 1), BackColor = Theme.Bg2 };
            var name = new Label
            {
                Text = DashboardModel.ProviderNames.GetValueOrDefault(row.Provider, row.Provider),
                Font = Theme.UiBold,
                ForeColor = Theme.Text,
                AutoSize = false,
                AutoEllipsis = true,
                Size = new Size(Math.Max(60, panel.Width - 170), 16),
                Location = new Point(0, 0),
            };
            var sub = new Label
            {
                Text = calibration + weight,
                Font = Theme.MonoTiny,
                ForeColor = Theme.Text3,
                AutoSize = true,
                Location = new Point(0, name.Bottom),
            };
            var stateLabel = new Label
            {
                Text = state,
                Font = Theme.UiSmall,
                ForeColor = stateColor,
                AutoSize = true,
                Location = new Point(panel.Width - 150, 2),
            };
            var probLabel = new Label
            {
                Text = latest,
                Font = Theme.MonoTiny,
                ForeColor = Theme.Text,
                AutoSize = true,
                Location = new Point(panel.Width - 60, 3),
            };
            panel.Controls.AddRange([name, sub, stateLabel, probLabel]);
            _providerList.Controls.Add(panel);
        }

        LayoutProviderRows();

        bool Bool(string key) => DashboardModel.TryGet(_config, key, out var el) && el.ValueKind == JsonValueKind.True;
        double Num(string key, double def) => DashboardModel.TryGet(_config, key, out var el) && el.ValueKind == JsonValueKind.Number
            ? el.GetDouble() : def;
        _providerList.ResumeLayout();
        _providerList.AutoScrollPosition = new Point(Math.Abs(provScroll.X), Math.Abs(provScroll.Y));
    }

    // ── charts ─────────────────────────────────────────────────────────
    private void RenderCharts()
    {
        RenderPnlChart();
        RenderCatChart();
        RenderHistoryChart();
    }

    private void RenderPnlChart()
    {
        var points = DashboardModel.BuildPnlTimeline(_trades);
        var labels = points.Select(p => I18n.FmtTimeShort(p.Ts)).ToArray();
        var data = points.Select(p => Math.Round(p.Pnl, 2)).ToArray();
        var finalVal = data.Length > 0 ? data[^1] : 0;
        var lineHex = finalVal >= 0 ? "#10b981" : "#ef4444";
        _pnlChart.SetSeries(data, labels, lineHex, "", "$", "", 0, false);
        _pnlSummary.Text = points.Count > 0
            ? I18n.Tf("pnlSummary", I18n.FmtSignedUsd(finalVal), points.Count)
            : I18n.T("pnlNoCloses");
    }

    private void RenderCatChart()
    {
        var entries = new List<(string, double, string)>();
        var summary = new List<string>();
        if (_portfolio.HasValue && DashboardModel.TryGet(_portfolio.Value, "positions", out var positions) &&
            positions.ValueKind == JsonValueKind.Array && positions.GetArrayLength() > 0)
        {
            var catMap = new Dictionary<string, double>();
            foreach (var p in positions.EnumerateArray())
            {
                var cat = DashboardModel.Str(p, "category") is { Length: > 0 } c ? c : "other";
                catMap[cat] = catMap.GetValueOrDefault(cat) + DashboardModel.Num(p, "shares") * DashboardModel.Num(p, "current_price");
            }
            entries = catMap.OrderByDescending(kv => kv.Value)
                .Select(kv => (kv.Key, Math.Round(kv.Value, 2), GetCatColor(kv.Key)))
                .ToList();
            summary.AddRange(entries.Select(e => $"{e.Item1}: {I18n.FmtUsd(e.Item2)}"));
        }
        _catChart.SetEntries(entries);
        _catSummary.Text = summary.Count > 0 ? string.Join("; ", summary) : I18n.T("catEmpty");
    }

    private void RenderHistoryChart()
    {
        var points = _equityHistory.TakeLast(500).ToList();
        var series = DashboardModel.BuildHistorySeries(points, _historyMode);
        var labels = points
            .Select(p => p.TryGetValue("timestamp", out var ts) && Convert.ToDouble(ts) > 0
                ? I18n.FmtTime(Convert.ToDouble(ts), I18n.Lang) : "")
            .ToArray();
        double? min = null, max = null;
        if (series.Mode == "equity" && series.Values.Length > 0)
        {
            var low = series.Values.Min();
            var high = series.Values.Max();
            var padding = Math.Max(Math.Max((high - low) * 0.15, Math.Abs(high) * 0.005), 0.05);
            min = low - padding;
            max = high + padding;
        }
        _historyChart.SetSeries(series.Values, labels, series.Color, series.Background,
            series.Prefix, series.Suffix, series.Decimals, series.BeginAtZero, min, max, series.Label);

        var last = points.LastOrDefault();
        var latest = series.Values.Length > 0 ? series.Values[^1] : 0;
        _historySummary.Text = last != null
            ? $"{series.Label}: {series.Prefix}{latest.ToString($"N{series.Decimals}", CultureInfo.CurrentCulture)}{series.Suffix} · {points.Count} {I18n.T("pointsWord")} · {I18n.T("apiTotal")}: {I18n.FmtUsd(last.TryGetValue("total_api_cost", out var t) ? Convert.ToDouble(t) : 0)}"
            : I18n.T("historyWaiting");
    }

    // ── trades ─────────────────────────────────────────────────────────
    private void RenderTrades()
    {
        GridRebind(_tradesGrid, () =>
        {
        // a refill drops the grid's sort; remember it and restore after
        var savedColumn = _settings.GetStr("trades-sort-col");
        var sortColumn = _tradesGrid.SortedColumn?.Name
                         ?? (savedColumn is { Length: > 0 } ? savedColumn : null);
        var sortDir = _tradesGrid.SortOrder == SortOrder.Descending ? ListSortDirection.Descending
            : _tradesGrid.SortOrder == SortOrder.Ascending ? ListSortDirection.Ascending
            : _settings.GetStr("trades-sort-dir") == "Descending" ? ListSortDirection.Descending : ListSortDirection.Ascending;
        _tradesGrid.Rows.Clear();
        var countLabel = _tradesCount;
        if (_trades.Count == 0)
        {
            if (countLabel != null) countLabel.Text = "0";
            _tradesGrid.Rows.Add(I18n.T("emptyTrades"));
            return;
        }
        if (countLabel != null) countLabel.Text = _trades.Count.ToString();
        // Order by the numeric timestamp: Str() gave the epoch as text, so "999..." sorted
        // after "1000..." and the list was not newest-first.
        var sorted = _trades
            .OrderByDescending(t => DashboardModel.Num(t, "timestamp"))
            .Take(500);
        foreach (var t in sorted)
        {
            var action = DashboardModel.Str(t, "action");
            var side = DashboardModel.Str(t, "side");
            var exit = DashboardModel.Str(t, "exit_reason");
            var kelly = DashboardModel.NumOrNull(t, "kelly_at_entry");
            var row = _tradesGrid.Rows.Add(
                DashboardModel.TryGet(t, "timestamp", out var ts)
                    ? (ts.ValueKind == JsonValueKind.Number ? I18n.FmtTime(ts.GetDouble(), I18n.Lang) : ts.GetString() ?? "")
                    : "",
                action, side,
                DashboardModel.Str(t, "question"),
                DashboardModel.Num(t, "price").ToString("0.00", CultureInfo.CurrentCulture),
                I18n.FmtUsd(DashboardModel.Num(t, "size_usd")),
                kelly is > 0 ? $"{kelly * 100:0.0}%" : "—",
                exit.Length > 0 ? exit.Replace('_', ' ') : "—");
            _tradesGrid.Rows[row].Tag = DashboardModel.Num(t, "timestamp");
            var cells = _tradesGrid.Rows[row].Cells;
            cells[1].Style.ForeColor = action == "BUY" ? Theme.Green : Theme.Amber;
            cells[2].Style.ForeColor = side == "YES" ? Theme.Green : Theme.Blue;
            cells[7].Style.ForeColor = exit.Length > 0 ? Theme.FromHex(I18n.ExitColor(exit)) : Theme.Text3;
        }
        FitColumns(_tradesGrid, 0.40);
        if (sortColumn is not null && _tradesGrid.Columns.Contains(sortColumn) && _tradesGrid.Rows.Count > 0)
            _tradesGrid.Sort(_tradesGrid.Columns[sortColumn], sortDir);
        });
    }

    // ── log ────────────────────────────────────────────────────────────
    // Log lines arrive in bursts; appending each one straight into the RichTextBox made the UI
    // stutter whenever the bot was chatty. They are queued and flushed on a timer instead.
    private readonly System.Windows.Forms.Timer _logFlush = new() { Interval = 250 };
    private readonly Queue<DashboardModel.LogEntry> _pendingLog = new();

    private void AppendLogEntry(DashboardModel.LogEntry entry)
    {
        if (DashboardModel.AsTime(entry.Timestamp) <= _logClearedAt) return;
        _logEntries.Add(entry);
        if (_logEntries.Count > 500) _logEntries.RemoveAt(0);
        var notification = DashboardModel.NotificationFromLog(entry);
        if (notification != null) _notifications.Add(notification);
        _pendingLog.Enqueue(entry);
        if (!_logFlush.Enabled) _logFlush.Start();
    }

    private void FlushLogQueue()
    {
        var budget = 40;                       // cap per tick so a huge backlog cannot freeze a frame
        while (budget-- > 0 && _pendingLog.Count > 0) AppendLogLine(_pendingLog.Dequeue());
        if (_pendingLog.Count == 0) _logFlush.Stop();
    }

    private void AppendLogLine(DashboardModel.LogEntry entry)
    {
        var cleaned = DashboardModel.CleanLogMessage(entry.Message);
        var ts = I18n.FmtClock(entry.Timestamp);
        var level = (entry.Level.Length > 8 ? entry.Level[..8] : entry.Level).ToUpperInvariant().PadRight(8);
        var color = entry.Level.ToUpperInvariant() switch
        {
            "ERROR" or "CRITICAL" => Theme.Red,
            "WARNING" => Theme.Amber,
            "DEBUG" or "TRACE" => Theme.Text3,
            _ => Theme.Text2,
        };
        _logBox.SelectionStart = _logBox.TextLength;
        _logBox.SelectionLength = 0;
        _logBox.SelectionColor = Theme.Text3;
        _logBox.AppendText($"{ts}  ");
        _logBox.SelectionColor = color;
        _logBox.AppendText($"{level}  ");
        _logBox.SelectionColor = Theme.Text;
        _logBox.AppendText(cleaned + Environment.NewLine);
        if (_logBox.TextLength > 400_000)
        {
            _logBox.Text = _logBox.Text[^300_000..];
        }
        if (_autoscroll.Checked)
        {
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }
    }

    private void ExportLog()
    {
        using var dlg = new SaveFileDialog { DefaultExt = "txt", Filter = "Log Files (*.txt;*.log)|*.txt;*.log|All Files (*.*)|*.*" };
        dlg.FileName = $"bot-log-{DateTimeOffset.UtcNow:yyyy-MM-dd_HH-mm-ss}.txt";
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        File.WriteAllText(dlg.FileName, DashboardModel.FormatLogText(_logEntries), new UTF8Encoding(false));
    }

    private void CopyLog()
    {
        try
        {
            Clipboard.SetText(DashboardModel.FormatLogText(_logEntries));
            _logBox.SelectionStart = _logBox.TextLength;
        }
        catch { /* clipboard can be locked by another process */ }
    }

    private void ClearLog()
    {
        _logClearedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _logEntries.Clear();
        _logBox.Clear();
    }

    // ── header actions ─────────────────────────────────────────────────
    private void UpdateBotStatusBadge()
    {
        if (_botRunning)
        {
            _statusBadge.Set(I18n.T("statusRunning"), Theme.Green, Theme.Green2);
            _startStopBtn.Text = I18n.T("stopBtn");
            _startStopBtn.Success = false;
            _startStopBtn.Danger = true;
            _startStopBtn.ForeColor = Theme.Red;
        }
        else
        {
            _statusBadge.Set(I18n.T("statusStopped"), Theme.Text2, Theme.Bg3);
            _startStopBtn.Text = I18n.T("startBtn");
            _startStopBtn.Danger = false;
            _startStopBtn.Success = true;
            _startStopBtn.ForeColor = Theme.Green;
        }
        _startStopBtn.Invalidate();
    }

    private async void StartStopClicked()
    {
        if (_botRunning)
        {
            if (MessageBox.Show(this, I18n.T("stopRunningBot"), Text, MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question) != DialogResult.Yes) return;
            await _bot.StopAsync();
            _botRunning = false;
            UpdateBotStatusBadge();
            return;
        }
        try
        {
            _config = _store.ReadConfig();
            using var dlg = new StartDialog(_config, _settings);
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            _settings.Set("bot-mode", JsonSerializer.SerializeToNode(dlg.Mode));
            _settings.Set("bot-verbose", JsonSerializer.SerializeToNode(dlg.Verbose));
            _settings.Set("bot-console", JsonSerializer.SerializeToNode(dlg.ConsoleFlag));
            _settings.Save();

            var pid = _bot.Start(dlg.Mode, dlg.Verbose, dlg.ConsoleFlag, _config);
            _botRunning = true;
            UpdateBotStatusBadge();
            ClearLog();
            var message = I18n.Tf("botStarted", pid, dlg.Mode);
            AppendLogEntry(new DashboardModel.LogEntry(DateTimeOffset.UtcNow.ToString("o"), "INFO", message,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            _notifications.Add(new DashboardModel.Notification("lifecycle", "info",
                DateTimeOffset.UtcNow.ToString("o"), message, "", false));
        }
        catch (Exception ex)
        {
            var message = I18n.Tf("startError", ex.Message);
            _notifications.Add(new DashboardModel.Notification("error", "critical",
                DateTimeOffset.UtcNow.ToString("o"), message, "", false));
            MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OpenConfig()
    {
        _config = _store.ReadConfig();
        using var dlg = new ConfigDialog(_config, _store, _settings);
        dlg.ShowDialog(this);
        _config = _store.ReadConfig();
        // the settings dialog owns the minimize-to-tray checkbox: re-read the saved preference
        // and apply it now (the dialog's own Close() does not report DialogResult.OK, so the
        // old `== DialogResult.OK && dlg.Saved` test never fired)
        ApplyTraySetting(_settings.GetBool("minimize-to-tray", true));
        if (dlg.Saved) SafeRefresh();
    }

    private void BrowseDataDir()
    {
        using var dlg = new FolderBrowserDialog { Description = "Select bot data directory (e.g. polymarket_bot/data)" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _store.SetDataDir(dlg.SelectedPath);
        _dataDirLabel.Text = _store.DataDir;
        SafeRefresh();
    }

    private void ToggleLanguage()
    {
        I18n.Lang = I18n.Lang == "ru" ? "en" : "ru";
        // Write BOTH keys: the native UI reads "lang", the Electron UI reads "language".
        // Writing only "lang" left the two dashboards disagreeing about the language.
        _settings.Set("lang", JsonSerializer.SerializeToNode(I18n.Lang));
        _settings.Set("language", JsonSerializer.SerializeToNode(I18n.Lang));
        _settings.Save();
        _langBtn.Text = I18n.Lang == "ru" ? "EN" : "RU";
        // Re-translate in place. Application.Restart() is unreliable when the dashboard was
        // spawned as a scheduled task / dashboard child, and it takes the bot child with it.
        foreach (var action in _retranslate) action();
        RefreshAll();
    }

    private void ToggleTheme()
    {
        Theme.Apply(!Theme.IsLight);
        _settings.Set("theme", JsonSerializer.SerializeToNode(Theme.IsLight ? "light" : "dark"));
        _settings.Save();
        _themeBtn.Text = Theme.IsLight ? "🌙" : "☀";
        ApplyThemeRecursive(this);
        foreach (var action in _restyle) action();
        Theme.ApplyScrollbars(this);
        Invalidate(true);
    }

    private static void ApplyThemeRecursive(Control control)
    {
        foreach (Control c in control.Controls)
        {
            if (c is Widgets.Card card)
            {
                card.BackColor = Theme.Bg2;
                ApplyThemeRecursive(card);
                continue;
            }
            if (c is DataGridView grid)
            {
                StyleGrid(grid);
                continue;
            }
            if (c is RichTextBox rtb)
            {
                rtb.BackColor = Theme.IsLight ? Color.White : Theme.Bg1;
                continue;
            }
            if (c is LineChart or DonutChart)
            {
                c.BackColor = Theme.Bg2;
                continue;
            }
            Theme.Style(c); // inputs/checks don't inherit the ambient palette
            if (c is SplitContainer || c is TableLayoutPanel || c is FlowLayoutPanel)
            {
                c.BackColor = Theme.Bg;
            }
            ApplyThemeRecursive(c);
        }
    }

    private NotifyIcon? _tray;
    private bool _trayHintShown;

    private void InitTrayIcon()
    {
        _tray = new NotifyIcon
        {
            Icon = Icon,
            Text = I18n.T("trayTitle"),
            Visible = _minimizeToTray,
        };
        // a tray-only app needs its own way back and its own way out
        var menu = new ContextMenuStrip { BackColor = Theme.Bg3, ForeColor = Theme.Text, ShowImageMargin = false };
        var showItem = new ToolStripMenuItem(I18n.T("trayShow"));
        showItem.Click += (_, _) => RestoreFromTray();
        var exitItem = new ToolStripMenuItem(I18n.T("trayExit"));
        exitItem.Click += (_, _) => Close();
        menu.Items.Add(showItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);
        menu.Opening += (_, _) =>
        {
            showItem.Text = I18n.T("trayShow");
            exitItem.Text = I18n.T("trayExit");
        };
        _tray.ContextMenuStrip = menu;
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) RestoreFromTray();
        };
        _tray.DoubleClick += (_, _) => RestoreFromTray();
        _tray.Disposed += (_, _) => _tray = null;
        Resize += (_, _) =>
        {
            // only when the user asked for it: otherwise the window minimizes to the taskbar
            if (!_minimizeToTray) return;
            if (WindowState != FormWindowState.Minimized || !Visible) return;
            Hide();
            LogWindowState("tray:hide");
            if (_trayHintShown) return;
            _trayHintShown = true;
            _tray?.ShowBalloonTip(2500, I18n.T("trayTitle"), I18n.T("trayHint"), ToolTipIcon.Info);
        };
    }

    /// <summary>Bring the window back from the tray (click on the icon, tray menu, or a second
    /// launch of the exe). Safe to call from any state.</summary>
    private void RestoreFromTray()
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
        LogWindowState("tray:restore");
    }

    /// <summary>Apply the `minimize-to-tray` preference (settings checkbox) without a restart.</summary>
    private void ApplyTraySetting(bool minimizeToTray)
    {
        _minimizeToTray = minimizeToTray;
        if (_tray is not null) _tray.Visible = minimizeToTray;
        // unchecking it while the window sits in the tray must bring the window back,
        // otherwise the UI would be unreachable
        if (!minimizeToTray && !Visible) RestoreFromTray();
    }

    private const int WM_EXITSIZEMOVE = 0x0232;
    private const int WM_GETMINMAXINFO = 0x0024;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WinPoint { public int X, Y; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public WinPoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        // конец перетаскивания/ресайза: WinForms ResizeEnd при move не срабатывает —
        // окно, утащенное на меньший монитор, оставалось больше экрана и обрезалось
        if (m.Msg == WM_EXITSIZEMOVE && WindowState == FormWindowState.Normal) ClampToScreen();
        if (m.Msg == WM_GETMINMAXINFO)
        {
            // смешанный DPI: WinForms-максимизация на втором мониторе вылезает за
            // рабочую область (19px сверху/слева) — задаём границы явно по монитору окна
            var scr = Screen.FromHandle(Handle);
            var wa = scr.WorkingArea;
            var mon = scr.Bounds;
            var mmi = (MinMaxInfo)System.Runtime.InteropServices.Marshal.PtrToStructure(
                m.LParam, typeof(MinMaxInfo))!;
            mmi.MaxSize.X = wa.Width;
            mmi.MaxSize.Y = wa.Height;
            mmi.MaxPosition.X = wa.Left - mon.Left;
            mmi.MaxPosition.Y = wa.Top - mon.Top;
            System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, m.LParam, false);
            LogWindowState("minmaxinfo");
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _tray?.Dispose();
        _refreshTimer.Stop();
        _store.Dispose();
        _notifications.Dispose();
        _settings.Save();
        base.OnFormClosing(e);
    }
}

/// <summary>End of file.</summary>
// (settings root accessor removed — DashboardSettings.RepoRoot is authoritative)
