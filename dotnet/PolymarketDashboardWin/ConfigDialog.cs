using System.Text.RegularExpressions;
using System.Text.Json;

using System.Globalization;

using System.Text.Json.Nodes;

namespace PolymarketDashboard;

/// <summary>Config editor — port of CONFIG_SCHEMA in renderer.js with the real
/// config keys (verified against dotnet/PolymarketBot/BotConfig.cs and
/// polymarket_bot_config.json.example). Same sections, field types, visibility
/// rules, email port auto-fill, live-trading confirm and number validation.</summary>
public sealed class ConfigDialog : Form
{
    public sealed record FieldDef(
        string Key, string LabelEn, string LabelRu, string Type,
        double? Step = null, string? Default = null,
        (string Value, string LabelEn)[]? Options = null,
        string? LoadFrom = null,
        string[]? NetworkModes = null,
        bool Danger = false);

    public sealed record SectionDef(string Section, string Ru, FieldDef[] Fields);

    private static FieldDef[] F(params FieldDef[] defs) => defs;

    public static readonly SectionDef[] Schema =
    [
        new("CORE", "ОСНОВНОЕ", F(
            new FieldDef("live_trading", "Live Trading", "Боевой режим", "bool", Danger: true),
            new FieldDef("initial_bankroll", "Initial Bankroll", "Начальный баланс", "number", 1))),
        new("AI PROVIDER", "ИИ ПРОВАЙДЕР", F(
            new FieldDef("ai_provider", "Active Provider (single mode)", "Провайдер (один)", "provider-select"),
            new FieldDef("multi_provider", "Query All Providers", "Опросить все провайдеры", "bool"))),
        new("ANTHROPIC", "ANTHROPIC", F(
            new FieldDef("anthropic_enabled", "Enabled", "Включён", "bool"),
            new FieldDef("anthropic_api_key", "API Key", "API ключ", "password"),
            new FieldDef("anthropic_api_host", "API Host", "API хост", "text"),
            new FieldDef("anthropic_model", "Model", "Модель", "model-select", LoadFrom: "anthropic"))),
        new("OPENAI", "OPENAI", F(
            new FieldDef("openai_enabled", "Enabled", "Включён", "bool"),
            new FieldDef("openai_api_key", "API Key", "API ключ", "password"),
            new FieldDef("openai_api_host", "API Host", "API хост", "text"),
            new FieldDef("openai_model", "Model", "Модель", "model-select", LoadFrom: "openai"))),
        new("GEMINI", "GEMINI", F(
            new FieldDef("gemini_enabled", "Enabled", "Включён", "bool"),
            new FieldDef("gemini_api_key", "API Key", "API ключ", "password"),
            new FieldDef("gemini_api_host", "API Host", "API хост", "text"),
            new FieldDef("gemini_model", "Model", "Модель", "model-select", LoadFrom: "gemini"))),
        new("OPENROUTER", "OPENROUTER", F(
            new FieldDef("openrouter_enabled", "Enabled", "Включён", "bool"),
            new FieldDef("openrouter_api_key", "API Key", "API ключ", "password"),
            new FieldDef("openrouter_api_host", "API Host", "API хост", "text"),
            new FieldDef("openrouter_model", "Model", "Модель", "model-select", LoadFrom: "openrouter"))),
        new("JEV", "JEV", F(
            new FieldDef("jev_enabled", "Enabled", "Включён", "bool"),
            new FieldDef("jev_api_key", "API Key", "API ключ", "password"),
            new FieldDef("jev_api_host", "API Host", "API хост", "text"),
            new FieldDef("jev_model", "Model", "Модель", "text"))),
        new("CUSTOM", "СВОЙ ПРОВАЙДЕР (OpenAI-совместимый)", F(
            new FieldDef("custom_enabled", "Enabled", "Включён", "bool"),
            new FieldDef("custom_api_key", "API Key", "API ключ", "password"),
            new FieldDef("custom_api_host", "API Host (base URL)", "Хост (base URL)", "text"),
            new FieldDef("custom_model", "Model", "Модель", "text"))),
        new("AZURE OPENAI", "AZURE OPENAI", F(
            new FieldDef("azure_openai_enabled", "Enabled", "Включён", "bool"),
            new FieldDef("azure_openai_api_key", "API Key", "API ключ", "password"),
            new FieldDef("azure_openai_endpoint", "Endpoint", "Эндпоинт", "text"),
            new FieldDef("azure_openai_deployment", "Deployment", "Деплоймент", "text"),
            new FieldDef("azure_openai_api_version", "API Version", "Версия API", "text"))),
        new("API KEYS", "API КЛЮЧИ", F(
            new FieldDef("polymarket_private_key", "PK Private Key", "Приватный ключ", "password"),
            new FieldDef("polymarket_funder_address", "Funder Address", "Адрес фондирования", "text"),
            new FieldDef("polymarket_api_key", "CLOB API Key", "CLOB API ключ", "password"),
            new FieldDef("polymarket_api_secret", "CLOB API Secret", "CLOB API секрет", "password"),
            new FieldDef("polymarket_api_passphrase", "CLOB Passphrase", "CLOB пароль", "password"),
            new FieldDef("polymarket_chain_id", "Chain ID", "Chain ID", "number", 1),
            new FieldDef("polymarket_signature_type", "Signature Type", "Тип подписи", "number", 1))),
        new("ENDPOINTS", "ЭНДПОИНТЫ", F(
            new FieldDef("gamma_api_host", "Gamma API Host", "Хост Gamma API", "text"),
            new FieldDef("clob_host", "CLOB Host", "Хост CLOB", "text"),
            new FieldDef("exchange_address", "Exchange Address", "Адрес биржи", "text"),
            new FieldDef("neg_risk_exchange_address", "Neg Risk Exchange", "Neg Risk адрес", "text"))),
        new("NETWORK", "СЕТЬ", F(
            new FieldDef("network_mode", "Bot Network", "Сеть бота", "select", Options:
            [
                ("direct", "Direct"), ("proxy", "HTTP/HTTPS proxy"),
                ("wireguard", "WireGuard (isolated)"), ("openvpn", "OpenVPN (isolated)"),
            ]),
            new FieldDef("vpn_config_path", "VPN Config File", "Файл конфигурации VPN", "file", NetworkModes: ["wireguard", "openvpn"]),
            new FieldDef("vpn_wsl_distro", "WSL Distribution", "Дистрибутив WSL", "text", Default: "Ubuntu", NetworkModes: ["wireguard", "openvpn"]),
            new FieldDef("wireguard_private_key", "WireGuard Private Key", "Приватный ключ WireGuard", "password", NetworkModes: ["wireguard"]),
            new FieldDef("wireguard_public_key", "WireGuard Public Key", "Публичный ключ WireGuard", "text", NetworkModes: ["wireguard"]),
            new FieldDef("openvpn_username", "Surfshark Service Username", "Сервисный логин Surfshark", "text", NetworkModes: ["openvpn"]),
            new FieldDef("openvpn_password", "Surfshark Service Password", "Сервисный пароль Surfshark", "password", NetworkModes: ["openvpn"]),
            new FieldDef("proxy_type", "Proxy Type", "Тип прокси", "select", Options: [("http", "HTTP"), ("https", "HTTPS")], NetworkModes: ["proxy"]),
            new FieldDef("proxy_host", "Host / IP", "Хост / IP", "text", NetworkModes: ["proxy"]),
            new FieldDef("proxy_port", "Port", "Порт", "number", 1, NetworkModes: ["proxy"]),
            new FieldDef("proxy_username", "Username (optional)", "Логин (необязательно)", "text", NetworkModes: ["proxy"]),
            new FieldDef("proxy_password", "Password (optional)", "Пароль (необязательно)", "password", NetworkModes: ["proxy"]),
            new FieldDef("proxy_bypass", "Bypass hosts (optional)", "Хосты без прокси (необязательно)", "text", NetworkModes: ["proxy"]))),
        new("SCANNING", "СКАНИРОВАНИЕ", F(
            new FieldDef("scan_interval_minutes", "Scan Interval (min)", "Интервал сканирования (мин)", "number", 1),
            new FieldDef("min_liquidity", "Min Liquidity ($)", "Мин. ликвидность ($)", "number", 100),
            new FieldDef("min_volume_24hr", "Min 24h Volume ($)", "Мин. объём 24ч ($)", "number", 100),
            new FieldDef("min_time_to_resolution_hours", "Min Time to Resolution (h)", "Мин. время до завершения (ч)", "number", 1),
            new FieldDef("min_market_price", "Min Market Price", "Мин. цена рынка", "number", 0.01),
            new FieldDef("markets_per_cycle", "Markets Per Cycle", "Рынков за цикл", "number", 1),
            new FieldDef("max_spread", "Max Spread", "Макс. спред", "number", 0.01),
            new FieldDef("max_quote_age_seconds", "Max Book Age (sec)", "Макс. возраст стакана (сек)", "number", 1),
            new FieldDef("quote_failure_grace_cycles", "Quote Failure Grace", "Grace при сбое стакана", "number", 1),
            new FieldDef("stale_quote_haircut_pct", "Stale Quote Haircut", "Дисконт старой цены", "number", 0.05),
            new FieldDef("resolution_checks_per_cycle", "Resolution Checks/Cycle", "Проверок исходов/цикл", "number", 1),
            new FieldDef("resolution_retry_hours", "Resolution Retry (hours)", "Повтор исхода (часы)", "number", 1))),
        new("ESTIMATION", "ОЦЕНКА", F(
            new FieldDef("llm_cost_tracking_enabled", "Track LLM Costs", "Отслеживать расходы LLM", "bool"),
            new FieldDef("ensemble_size", "Ensemble Size", "Размер ансамбля", "number", 1),
            new FieldDef("ensemble_temperature", "Temperature", "Температура", "number", 0.1),
            new FieldDef("custom_temperature", "Custom Temperature", "Температура custom", "number", 0.1),
            new FieldDef("weather_estimator_enabled", "Weather GFS Estimator", "Погодный провайдер (GFS)", "bool", Default: "false"),
            new FieldDef("max_estimate_tokens", "Max Tokens", "Макс. токенов", "number", 64),
            new FieldDef("max_estimate_std", "Max Std Dev", "Макс. разброс", "number", 0.01),
            new FieldDef("max_cycle_api_cost_usd", "Cycle API Budget $", "API бюджет цикла $", "number", 0.05),
            new FieldDef("max_daily_api_cost_usd", "Daily API Budget $", "API бюджет дня $", "number", 0.50),
            new FieldDef("api_pricing", "Provider Pricing $/MTok", "Тарифы провайдеров $/MTok", "text"),
            new FieldDef("calibration_weighting_enabled", "Calibration Weights", "Веса по калибровке", "bool"),
            new FieldDef("calibration_min_samples", "Calibration Min Samples", "Мин. исходов для весов", "number", 1),
            new FieldDef("calibration_shrinkage", "Calibration Shrinkage", "Сглаживание весов", "number", 0.05),
            new FieldDef("calibration_max_provider_weight", "Max Provider Weight", "Макс. вес провайдера", "number", 0.05))),
        new("KALSHI SHADOW", "KALSHI СРАВНЕНИЕ", F(
            new FieldDef("kalshi_shadow_enabled", "Enabled (read-only)", "Включено (только чтение)", "bool"),
            new FieldDef("kalshi_api_host", "API Host", "API хост", "text"),
            new FieldDef("kalshi_markets_limit", "Markets Per Snapshot", "Рынков в снимке", "number", 10),
            new FieldDef("kalshi_min_match_score", "Min Token Match", "Мин. текстовое совпадение", "number", 0.05),
            new FieldDef("kalshi_llm_same_threshold", "LLM Same Threshold", "LLM порог эквивалентности", "number", 0.05))),
        new("WALLET FLOW SHADOW", "ПОТОК КОШЕЛЬКОВ", F(
            new FieldDef("wallet_flow_shadow_enabled", "Enabled (read-only)", "Включено (только чтение)", "bool"),
            new FieldDef("wallet_flow_api_host", "API Host", "API хост", "text"),
            new FieldDef("wallet_flow_window_minutes", "Window (minutes)", "Окно (минуты)", "number", 5),
            new FieldDef("wallet_flow_trades_limit", "Trades Per Market", "Сделок на рынок", "number", 100),
            new FieldDef("wallet_flow_large_trade_usd", "Large Trade ($)", "Крупная сделка ($)", "number", 100))),
        new("SIZING & RISK", "РАЗМЕРЫ И РИСКИ", F(
            new FieldDef("kelly_fraction", "Kelly Fraction", "Доля Келли", "number", 0.05),
            new FieldDef("min_size_override_edge", "Min Size Override Edge", "Override минимума (edge)", "number", 0.05),
            new FieldDef("stale_book_override_age_seconds", "Override Stale Book (sec)", "Override: возраст книги (сек)", "number", 0.05),
            new FieldDef("min_edge", "Min Edge", "Мин. преимущество", "number", 0.01),
            new FieldDef("uncertainty_edge_multiplier", "Uncertainty × Std Dev", "Запас × разброс", "number", 0.1, Default: "1.0"),
            new FieldDef("min_trade_usd", "Min Trade ($)", "Мин. сделка ($)", "number", 0.1),
            new FieldDef("entry_price_buffer", "Entry Buffer", "Буфер входа", "number", 0.01),
            new FieldDef("max_live_order_bankroll_pct", "Max Live Order %", "Макс. live ордер %", "number", 0.05),
            new FieldDef("max_position_pct", "Max Position %", "Макс. позиция %", "number", 0.01),
            new FieldDef("max_total_exposure_pct", "Max Exposure %", "Макс. открытые %", "number", 0.05),
            new FieldDef("max_category_exposure_pct", "Max Category %", "Макс. категория %", "number", 0.05),
            new FieldDef("max_event_exposure_pct", "Max Event %", "Макс. событие %", "number", 0.05),
            new FieldDef("daily_stop_loss_pct", "Daily Stop-Loss %", "Дневной стоп-лосс %", "number", 0.01),
            new FieldDef("max_drawdown_pct", "Max Drawdown %", "Макс. просадка %", "number", 0.01),
            new FieldDef("max_concurrent_positions", "Max Positions", "Макс. позиций", "number", 1),
            new FieldDef("allow_unsafe_risk", "Allow Unsafe Risk", "Разрешить риск", "bool"))),
        new("EXIT RULES", "ПРАВИЛА ВЫХОДА", F(
            new FieldDef("enable_position_review", "Enable Position Review", "Мониторинг позиций", "bool"),
            new FieldDef("position_stop_loss_pct", "Position Stop-Loss %", "Стоп-лосс позиции %", "number", 0.01),
            new FieldDef("take_profit_price", "Take-Profit Price", "Цена тейк-профита", "number", 0.01),
            new FieldDef("exit_edge_buffer", "Edge-Gone Buffer", "Буфер выхода по грани", "number", 0.01),
            new FieldDef("review_reestimate_threshold_pct", "Re-estimate Threshold %", "Порог переоценки %", "number", 0.01),
            new FieldDef("review_ensemble_size", "Review Ensemble Size", "Ансамбль переоценки", "number", 1),
            new FieldDef("stop_loss_requires_negative_edge", "Confirm Stop-Loss", "Подтверждать стоп", "bool"))),
        new("EMAIL", "ПОЧТА", F(
            new FieldDef("email_enabled", "Email Enabled", "Email включён", "bool"),
            new FieldDef("email_smtp_host", "SMTP Host", "SMTP хост", "text"),
            new FieldDef("email_smtp_port", "Preferred SMTP Port", "Предпочитаемый SMTP порт", "number", 1),
            new FieldDef("email_security", "SMTP Security", "Защита SMTP", "select", Default: "auto", Options:
            [
                ("auto", "Auto (remember working port)"),
                ("starttls", "STARTTLS (port 587)"),
                ("ssl", "SSL / implicit TLS (port 465)"),
            ]),
            new FieldDef("email_user", "Email User", "Email адрес", "text"),
            new FieldDef("email_password", "Email Password", "Email пароль", "password"),
            new FieldDef("email_to", "Email To", "Получатель", "text"))),
        new("WATCHDOG", "ВОССТАНОВЛЕНИЕ", F(
            new FieldDef("watchdog_enabled", "Watchdog Enabled", "Смотрящий включён", "bool", Default: "true"))),
        new("RESEARCH JUDGE", "ИССЛЕДОВАТЕЛЬ", F(
            new FieldDef("research_judge_enabled", "Research Judge Enabled", "Судья новостей перед сделкой", "bool", Default: "true"),
            new FieldDef("research_max_news", "Max News Headlines", "Максимум новостей", "number", 1))),
    ];

    public static readonly Dictionary<string, string> ProviderNames = DashboardModel.ProviderNames;

    private static readonly Dictionary<string, string> ProviderKeyFieldsMap = new()
    {
        ["anthropic"] = "anthropic_api_key",
        ["openai"] = "openai_api_key",
        ["gemini"] = "gemini_api_key",
        ["openrouter"] = "openrouter_api_key",
        ["azure_openai"] = "azure_openai_api_key",
        ["jev"] = "jev_api_key",
        ["custom"] = "custom_api_key",
    };

    private static readonly Dictionary<string, string> ProviderHostFields = new()
    {
        ["openai"] = "openai_api_host",
        ["gemini"] = "gemini_api_host",
        ["openrouter"] = "openrouter_api_host",
        ["azure_openai"] = "azure_openai_endpoint",
        ["jev"] = "jev_api_host",
        ["custom"] = "custom_api_host",
    };

    private static readonly string[] AnthropicModels =
    [
        "claude-opus-4-6", "claude-sonnet-4-6", "claude-sonnet-4-20250514",
        "claude-haiku-4-5-20251001", "claude-3-7-sonnet-20250219",
        "claude-3-5-sonnet-20241022", "claude-3-5-haiku-20241022", "claude-3-opus-20240229",
    ];

    private readonly JsonElement _config;
    private readonly DataStore _store;
    private readonly Dictionary<string, Control> _inputs = new();
    private readonly List<(FieldDef Def, Control Group)> _fieldGroups = new();
    private readonly List<(SectionDef Section, Label Title)> _sectionTitles = new();
    private readonly DashboardSettings _settings;
    private TextBox? _portBox;
    private Panel _body = new();

    public bool Saved { get; private set; }

    public ConfigDialog(JsonElement config, DataStore store, DashboardSettings settings)
    {
        _config = config;
        _store = store;
        _settings = settings;

        Text = I18n.T("configTitle");
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(920, 600);
        Size = new Size(1060, 760);
        BackColor = Theme.Bg;
        Font = Theme.Ui;
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };

        var header = new Panel { Dock = DockStyle.Top, Height = 54, BackColor = Theme.Bg1, Padding = new Padding(Theme.PadM) };
        var title = new Label { Text = I18n.T("configTitle"), AutoSize = true, Font = Theme.UiTitle, ForeColor = Theme.Text };
        var saveBtn = Widgets.MakeButton(I18n.T("saveBtn"), Save, "success");
        var closeBtn = Widgets.MakeButton("✕", () => Close(), "ghost");
        header.Controls.Add(closeBtn);
        header.Controls.Add(saveBtn);
        header.Controls.Add(title);
        header.Resize += (_, _) =>
        {
            closeBtn.Location = new Point(header.Width - closeBtn.Width - Theme.PadM, Theme.PadS);
            saveBtn.Location = new Point(closeBtn.Left - saveBtn.Width - Theme.BtnGap, Theme.PadS);
        };
        // initial placement (Resize fires on Show anyway)
        closeBtn.Location = new Point(Width - closeBtn.Width - Theme.PadM - SystemInformation.VerticalScrollBarWidth, Theme.PadS);
        saveBtn.Location = new Point(closeBtn.Left - saveBtn.Width - Theme.BtnGap, Theme.PadS);
        title.Location = new Point(Theme.PadM, Theme.PadM - 2);

        var body = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Bg, Padding = new Padding(Theme.PadM) };
        _body = body;
        BuildForm(body);

        Controls.Add(body);
        Controls.Add(header);
    }

    private string Label(FieldDef f) => I18n.Lang == "ru" ? f.LabelRu : f.LabelEn;

    private void BuildForm(Panel body)
    {
        var y = Theme.PadS;
        foreach (var section in Schema)
        {
            var title = new Label
            {
                Text = I18n.Lang == "ru" && section.Ru.Length > 0 ? section.Ru : section.Section,
                Font = Theme.UiTitle, ForeColor = Theme.Blue, AutoSize = true,
                Location = new Point(0, y),
                Margin = new Padding(0),
            };
            body.Controls.Add(title);
            _sectionTitles.Add((section, title));
            y += title.Height + Theme.PadS;

            // 3-column grid of field groups
            var cols = 3;
            var groupWidth = (body.ClientSize.Width - body.Padding.Horizontal - (cols - 1) * Theme.CardGap) / cols;
            var colIdx = 0;
            var rowStartY = y;
            var rowH = 0;
            foreach (var f in section.Fields)
            {
                var group = BuildField(f, groupWidth);
                if (colIdx == cols) { colIdx = 0; rowStartY = y; rowH = 0; }
                group.Location = new Point(colIdx * (groupWidth + Theme.CardGap), rowStartY);
                body.Controls.Add(group);
                _fieldGroups.Add((f, group));
                rowH = Math.Max(rowH, group.Height);
                y = Math.Max(y, rowStartY + rowH);
                colIdx++;
                if (colIdx == cols) y += rowH + Theme.CardGap;
            }
            if (colIdx != cols) y += rowH + Theme.CardGap;
            y += Theme.PadL;
        }

        body.Resize += (_, _) => RelayoutGrid(body);
    }

    private void RelayoutGrid(Panel body)
    {
        const int cols = 3;
        var groupWidth = (body.ClientSize.Width - body.Padding.Horizontal - (cols - 1) * Theme.CardGap) / cols;
        var y = Theme.PadS;
        foreach (var (section, title) in _sectionTitles)
        {
            title.Location = new Point(0, y);
            y += title.Height + Theme.PadS;
            var colIdx = 0;
            var rowStartY = y;
            var rowH = 0;
            foreach (var (def, group) in _fieldGroups)
            {
                if (!ReferenceEquals(Schema.FirstOrDefault(s => s.Fields.Contains(def)), section)) continue;
                group.Width = groupWidth;
                foreach (Control child in group.Controls)
                {
                    var anchorRight = (child.Anchor & AnchorStyles.Right) != 0;
                    var anchorLeft = (child.Anchor & AnchorStyles.Left) != 0;
                    if (anchorRight && !anchorLeft)
                    {
                        child.Left = group.Width - child.Width - Theme.PadS;
                    }
                    else if (anchorRight && anchorLeft && child.Width > 0)
                    {
                        // leave room for same-row right-anchored companions (eye/load buttons)
                        var reserved = group.Width - Theme.PadS;
                        foreach (Control other in group.Controls)
                        {
                            if (other == child) continue;
                            var otherRightOnly = (other.Anchor & AnchorStyles.Right) != 0 &&
                                                 (other.Anchor & AnchorStyles.Left) == 0;
                            if (otherRightOnly && Math.Abs(other.Top - child.Top) < 8)
                                reserved = Math.Min(reserved, other.Left - Theme.BtnGap);
                        }
                        child.Width = Math.Max(40, reserved - child.Left);
                    }
                }
                if (colIdx == cols) { colIdx = 0; rowStartY = y; rowH = 0; }
                group.Location = new Point(colIdx * (groupWidth + Theme.CardGap), rowStartY);
                rowH = Math.Max(rowH, group.Height);
                y = Math.Max(y, rowStartY + rowH);
                colIdx++;
                if (colIdx == cols) y += rowH + Theme.CardGap;
            }
            if (colIdx != cols) y += rowH + Theme.CardGap;
            y += Theme.PadL;
        }
    }

    private Panel BuildField(FieldDef f, int width)
    {
        var group = new Panel
        {
            BackColor = Theme.Bg1,
            Width = Math.Max(width, 340),
            Height = 54,
            Margin = new Padding(0),
            Padding = new Padding(Theme.PadS),
            Tag = "field",
        };
        var label = new Label
        {
            Text = Label(f),
            Font = Theme.UiSmall,
            ForeColor = Theme.Text2,
            AutoSize = true,
            Location = new Point(Theme.PadS, Theme.PadXs + 1),
        };
        group.Controls.Add(label);
        var inputTop = label.Bottom + 3;
        var inputHeight = Theme.InputH;

        Control input;
        switch (f.Type)
        {
            case "bool":
            {
                group.Height = 46;
                var cb = new CheckBox
                {
                    AutoSize = true,
                    Location = new Point(340 - 24 - Theme.PadS, Theme.PadS + 2),
                    Anchor = AnchorStyles.Top | AnchorStyles.Right,
                    Checked = BoolVal(f),
                };
                if (f.Danger)
                    cb.CheckedChanged += (_, _) =>
                    {
                        if (cb.Checked)
                        {
                            var answer = MessageBox.Show(this, I18n.T("liveConfirmTitle"), "LIVE TRADING",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                            if (answer != DialogResult.Yes) cb.Checked = false;
                        }
                    };
                group.Controls.Add(cb);
                _inputs[f.Key] = cb;
                return group;
            }
            case "provider-select":
            {
                var combo = new ComboBox
                {
                    DropDownStyle = ComboBoxStyle.DropDownList,
                    Location = new Point(Theme.PadS, inputTop),
                    Width = 340 - Theme.PadS * 2,
                    Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                    Height = inputHeight,
                    Font = Theme.Ui,
                };
                foreach (var (key, name) in ProviderNames)
                    combo.Items.Add(new ComboItem(key, name));
                var current = StrVal(f) is { Length: > 0 } cur ? cur : "anthropic";
                var idx = combo.Items.OfType<ComboItem>().ToList().FindIndex(i => i.Key == current);
                combo.SelectedIndex = Math.Max(0, idx);
                group.Controls.Add(combo);
                _inputs[f.Key] = combo;
                return group;
            }
            case "select":
            {
                var combo = new ComboBox
                {
                    DropDownStyle = ComboBoxStyle.DropDownList,
                    Location = new Point(Theme.PadS, inputTop),
                    Width = 340 - Theme.PadS * 2,
                    Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                    Font = Theme.Ui,
                };
                foreach (var (value, labelEn) in f.Options ?? [])
                {
                    var display = f.Key == "network_mode" ? labelEn : value;
                    combo.Items.Add(new ComboItem(value, display));
                }
                var current = StrVal(f) is { Length: > 0 } cur2 ? cur2 : f.Default ?? (f.Options?.FirstOrDefault().Value ?? "");
                var idx = combo.Items.OfType<ComboItem>().ToList().FindIndex(i => i.Key == current);
                combo.SelectedIndex = Math.Max(0, idx);
                if (f.Key == "network_mode")
                    combo.SelectedIndexChanged += (_, _) => ApplyNetworkVisibility();
                if (f.Key == "email_security")
                {
                    combo.SelectedIndexChanged += (_, _) =>
                    {
                        var sel = ((ComboItem)combo.SelectedItem!).Key;
                        if (_portBox is { } port && !port.ReadOnly && _inputs.TryGetValue("email_smtp_port", out var existing) && existing == port)
                        {
                            if (sel == "starttls") port.Text = "587";
                            if (sel == "ssl") port.Text = "465";
                        }
                    };
                }
                group.Controls.Add(combo);
                _inputs[f.Key] = combo;
                return group;
            }
            case "file":
            {
                var tb = new TextBox
                {
                    Location = new Point(Theme.PadS, inputTop),
                    Width = 340 - Theme.PadS * 3 - 72,
                    Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                    Text = StrVal(f),
                    Font = Theme.Ui,
                };
                var browse = Widgets.MakeButton(I18n.T("browse"), () =>
                {
                    using var dlg = new OpenFileDialog { Title = "Select WireGuard or OpenVPN configuration" };
                    dlg.Filter = "VPN configurations (*.conf;*.ovpn)|*.conf;*.ovpn|All files (*.*)|*.*";
                    if (dlg.ShowDialog(this) == DialogResult.OK) tb.Text = dlg.FileName;
                });
                browse.Location = new Point(340 - browse.Width - Theme.PadS, inputTop - 2);
                browse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                group.Controls.Add(tb);
                group.Controls.Add(browse);
                _inputs[f.Key] = tb;
                return group;
            }
            case "model-select":
            {
                var combo = new ComboBox
                {
                    DropDownStyle = ComboBoxStyle.DropDown,
                    Location = new Point(Theme.PadS, inputTop),
                    Width = 340 - Theme.PadS * 3 - 72,
                    Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                    Font = Theme.Ui,
                    Text = StrVal(f),
                };
                var load = new Widgets.FlatButton { Text = I18n.T("loadModels"), Success = false, Secondary = true, ForeColor = Theme.Text };
                load.Click += async (_, _) =>
                {
                    load.Text = "⟳";
                    load.Enabled = false;
                    var provider = f.LoadFrom ?? ProviderOfCurrent();
                    try
                    {
                        var models = await FetchModels(provider);
                        if (models is { Count: > 0 })
                        {
                            combo.Items.Clear();
                            foreach (var m in models) combo.Items.Add(m);
                            if (combo.Text.Length > 0 && !models.Contains(combo.Text))
                                combo.Items.Insert(0, combo.Text);
                            load.Text = $"✓ {models.Count}";
                        }
                        else load.Text = "✗";
                    }
                    catch { load.Text = "✗"; }
                    var reset = new System.Windows.Forms.Timer { Interval = 2000 };
                    reset.Tick += (_, _) => { load.Text = I18n.T("loadModels"); load.Enabled = true; reset.Stop(); reset.Dispose(); };
                    reset.Start();
                };
                load.Location = new Point(340 - load.Width - Theme.PadS, inputTop - 2);
                load.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                group.Controls.Add(combo);
                group.Controls.Add(load);
                _inputs[f.Key] = combo;
                return group;
            }
            case "password":
            {
                var tb = new TextBox
                {
                    Location = new Point(Theme.PadS, inputTop),
                    Width = 340 - Theme.PadS * 3 - 34,
                    Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                    Font = Theme.Ui,
                    UseSystemPasswordChar = true,
                    Text = StrVal(f),
                };
                var eye = new Button
                {
                    Text = "👁",
                    Location = new Point(tb.Right + Theme.BtnGap, inputTop - 2),
                    Size = new Size(28, inputHeight),
                    FlatStyle = FlatStyle.Flat,
                    BackColor = Theme.Bg3,
                    ForeColor = Theme.Text2,
                };
                eye.FlatAppearance.BorderSize = 0;
                eye.Click += (_, _) =>
                {
                    tb.UseSystemPasswordChar = !tb.UseSystemPasswordChar;
                    eye.Text = tb.UseSystemPasswordChar ? "👁" : "🙈";
                };
                group.Controls.Add(tb);
                group.Controls.Add(eye);
                _inputs[f.Key] = tb;
                return group;
            }
            default: // text / number
            {
                var tb = new TextBox
                {
                    Location = new Point(Theme.PadS, inputTop),
                    Width = 340 - Theme.PadS * 2,
                    Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                    Font = Theme.Ui,
                    Text = StrVal(f),
                };
                if (f.Type == "number")
                {
                    if (f.Key == "email_smtp_port") _portBox = tb;
                    tb.KeyPress += (_, e) =>
                    {
                        // digits, sign, decimal point/comma — mirrors number input semantics
                        if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar) &&
                            e.KeyChar is not ('.' or ',' or '-'))
                            e.Handled = true;
                    };
                }
                group.Controls.Add(tb);
                _inputs[f.Key] = tb;
                return group;
            }
        }
    }

    private string ProviderOfCurrent() =>
        _inputs.TryGetValue("ai_provider", out var c) && c is ComboBox cb && cb.SelectedItem is ComboItem item
            ? item.Key : "anthropic";

    private async Task<List<string>?> FetchModels(string provider)
    {
        string? apiKey = null, host = null, deployment = null, apiVersion = null;
        if (ProviderKeyFieldsMap.TryGetValue(provider, out var keyField) && _inputs.TryGetValue(keyField, out var kf))
            apiKey = ((TextBox)kf).Text;
        if (ProviderHostFields.TryGetValue(provider, out var hostField) && _inputs.TryGetValue(hostField, out var hf))
            host = ((TextBox)hf).Text;
        if (_inputs.TryGetValue("azure_openai_deployment", out var dep)) deployment = ((TextBox)dep).Text;
        if (_inputs.TryGetValue("azure_openai_api_version", out var ver)) apiVersion = ((TextBox)ver).Text;

        try
        {
            if (provider == "anthropic")
                return [.. AnthropicModels];

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            if (provider == "openai" || provider == "openrouter")
            {
                var url = provider == "openai"
                    ? $"{(string.IsNullOrEmpty(host) ? "https://api.openai.com" : host.TrimEnd('/'))}/v1/models"
                    : "https://openrouter.ai/api/v1/models";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new("Bearer", apiKey);
                var resp = await http.SendAsync(req);
                if (!resp.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                var ids = doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                    ? data.EnumerateArray()
                        .Select(m => m.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "")
                        .Where(id => provider == "openai" ? Regex.IsMatch(id, @"^(gpt|o1|o3|o4)") : id.Length > 0)
                        .ToList()
                    : new List<string>();
                return ids;
            }
            if (provider == "gemini")
            {
                var url = $"https://generativelanguage.googleapis.com/v1beta/models?key={Uri.EscapeDataString(apiKey ?? "")}&pageSize=100";
                var resp = await http.GetStringAsync(url);
                using var doc = JsonDocument.Parse(resp);
                if (doc.RootElement.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
                    return models.EnumerateArray()
                        .Where(m => m.TryGetProperty("supportedGenerationMethods", out var sm) &&
                                   sm.ValueKind == JsonValueKind.Array &&
                                   sm.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "generateContent"))
                        .Select(m => (m.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "").Replace("models/", ""))
                        .OrderBy(x => x)
                        .ToList();
                return null;
            }
            if (provider == "azure_openai")
            {
                var endpoint = (host ?? "").TrimEnd('/');
                var version = string.IsNullOrEmpty(apiVersion) ? "2024-02-01" : apiVersion;
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{endpoint}/openai/deployments?api-version={version}");
                req.Headers.Add("api-key", apiKey ?? "");
                var resp = await http.SendAsync(req);
                if (!resp.IsSuccessStatusCode) return null;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array)
                    return value.EnumerateArray()
                        .Select(d => d.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "")
                        .ToList();
                return null;
            }
        }
        catch { return null; }
        return null;
    }

    private sealed record ComboItem(string Key, string Display)
    {
        public override string ToString() => Display;
    }

    private string StrVal(FieldDef f)
    {
        if (!DashboardModel.TryGet(_config, f.Key, out var el)) return f.Default ?? "";
        if (el.ValueKind == JsonValueKind.String) return el.GetString() ?? f.Default ?? "";
        if (el.ValueKind == JsonValueKind.Number) return el.GetRawText();
        if (el.ValueKind is JsonValueKind.True or JsonValueKind.False) return el.GetRawText();
        return f.Default ?? "";
    }

    private bool BoolVal(FieldDef f)
    {
        if (!DashboardModel.TryGet(_config, f.Key, out var el)) return f.Default == "true";
        return el.ValueKind == JsonValueKind.True ||
               (el.ValueKind == JsonValueKind.String && string.Equals(el.GetString(), "true", StringComparison.OrdinalIgnoreCase));
    }

    private void ApplyNetworkVisibility()
    {
        var mode = _inputs.TryGetValue("network_mode", out var c) && c is ComboBox cb && cb.SelectedItem is ComboItem item
            ? item.Key
            : DashboardModel.ConnectionMode(_config);
        foreach (var (def, group) in _fieldGroups)
        {
            if (def.NetworkModes is null) continue;
            group.Visible = def.NetworkModes.Contains(mode);
        }
    }

    private void Save()
    {
        var newConfig = JsonNode.Parse(_config.GetRawText()) as JsonObject ?? new JsonObject();
        string? invalid = null;
        Control? invalidControl = null;

        foreach (var (def, _) in _fieldGroups)
        {
            if (!_inputs.TryGetValue(def.Key, out var input)) continue;
            switch (input)
            {
                case CheckBox cb:
                    newConfig[def.Key] = cb.Checked;
                    break;
                case ComboBox combo:
                {
                    if (combo.DropDownStyle == ComboBoxStyle.DropDownList && combo.SelectedItem is ComboItem item)
                        newConfig[def.Key] = item.Key;
                    else
                        newConfig[def.Key] = combo.Text;
                    break;
                }
                case TextBox tb:
                {
                    if (def.Type == "number")
                    {
                        if (string.IsNullOrWhiteSpace(tb.Text))
                        {
                            newConfig.Remove(def.Key);
                            break;
                        }
                        var text = tb.Text.Replace(',', '.');
                        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                        {
                            invalid ??= def.Key;
                            invalidControl ??= tb;
                            break;
                        }
                        newConfig[def.Key] = value;
                    }
                    else
                    {
                        newConfig[def.Key] = tb.Text;
                    }
                    break;
                }
            }
        }

        if (invalid is not null)
        {
            invalidControl?.Focus();
            MessageBox.Show(this, I18n.T("fixNumeric"), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (newConfig.TryGetPropertyValue("email_security", out var secNode) &&
            secNode is JsonValue secVal && secVal.TryGetValue<string>(out var sec))
        {
            if (sec == "starttls")
            {
                newConfig["email_smtp_port"] = 587;
                newConfig["email_use_tls"] = true;
            }
            else if (sec == "ssl")
            {
                newConfig["email_smtp_port"] = 465;
                newConfig["email_use_tls"] = false;
            }
        }

        try
        {
            _store.WriteConfig(newConfig);
            Saved = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Save failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        RelayoutGrid(_body);
        ApplyNetworkVisibility();
    }
}
