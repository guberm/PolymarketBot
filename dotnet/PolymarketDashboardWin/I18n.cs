using System.Globalization;
namespace PolymarketDashboard;

/// <summary>RU/EN strings — port of TRANS in dashboard/renderer.js.</summary>
public static class I18n
{
    public static string Lang = "ru"; // overwritten from settings at boot

    private static Dictionary<string, string> Cur => Lang == "en" ? En : Ru;

    public static string T(string key) => Cur.TryGetValue(key, out var v) ? v : En.GetValueOrDefault(key, key);

    public static string Tf(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, T(key), args);

    private static readonly Dictionary<string, string> Ru = new()
    {
        ["statusStopped"] = "ОСТАНОВЛЕН", ["statusRunning"] = "РАБОТАЕТ", ["statusHalted"] = "ЗАМОРОЖЕН",
        ["configBtn"] = "⚙ Настройки", ["startBtn"] = "▶ Запуск", ["stopBtn"] = "■ Стоп",
        ["notificationsTitle"] = "Уведомления", ["markAllRead"] = "Прочитать все",
        ["emptyNotifications"] = "Уведомлений пока нет", ["markRead"] = "Отметить прочитанным", ["readNotification"] = "Прочитано",
        ["notificationBell"] = "Уведомления: {0} непрочитанных",
        ["notificationTrade"] = "Сделка выполнена", ["notificationVpn"] = "VPN подключён",
        ["notificationRisk"] = "Контроль риска", ["notificationError"] = "Ошибка",
        ["notificationLifecycle"] = "Состояние бота", ["notificationWalletFlow"] = "Поток кошельков", ["notificationInfo"] = "Событие",
        ["updatedAt"] = "обновлено {0}",
        ["trayTitle"] = "Дашборд Polymarket Bot", ["trayShow"] = "Открыть", ["trayExit"] = "Выход",
        ["trayHint"] = "Свёрнуто в трей. Клик по иконке — открыть.",
        ["freeCash"] = "СВОБОДНЫЕ СРЕДСТВА", ["portfolioValue"] = "СТОИМОСТЬ ПОРТФЕЛЯ",
        ["realizedPnl"] = "РЕАЛИЗОВАННАЯ П/У", ["unrealizedPnl"] = "НЕРЕАЛИЗОВАННАЯ П/У",
        ["drawdown"] = "ПРОСАДКА", ["winRate"] = "ДОЛЯ ПОБЕД",
        ["subInitial"] = "нач. {0}", ["subDeployed"] = "{0} в позициях", ["subTrades"] = "{0} сделок всего",
        ["subOpen"] = "{0} открыто", ["subHwm"] = "пик {0}", ["subClosed"] = "{0} / {1} закрыто",
        ["openPositions"] = "ОТКРЫТЫЕ ПОЗИЦИИ", ["tradeHistory"] = "ИСТОРИЯ СДЕЛОК",
        ["cumulativePnl"] = "П/У НАКОПЛЕННО", ["exposureByCategory"] = "ПОЗИЦИИ: КАТЕГОРИИ",
        ["riskLimits"] = "ЛИМИТЫ РИСКА", ["exitBreakdown"] = "ПРИЧИНЫ ВЫХОДА", ["liveLog"] = "ЖУРНАЛ",
        ["portfolioHistory"] = "ИСТОРИЯ ПОРТФЕЛЯ", ["historyEquity"] = "Капитал",
        ["historyDrawdown"] = "Просадка", ["historyApi"] = "API сегодня", ["attentionTitle"] = "ТРЕБУЕТ ВНИМАНИЯ",
        ["providerHealth"] = "AI-ПРОВАЙДЕРЫ", ["positionDetails"] = "ДЕТАЛИ ПОЗИЦИИ",
        ["liveWarningTitle"] = "LIVE: реальные денежные ордера",
        ["liveConfirm"] = "Я понимаю, что бот будет размещать реальные ордера",
        ["autoScroll"] = "авто-прокрутка", ["folderBtn"] = "📂 папка", ["exportBtn"] = "⬇ экспорт",
        ["copyBtn"] = "⎘ копировать", ["clearBtn"] = "✕ очистить",
        ["tilesBtn"] = "Плитки", ["tilesTitle"] = "Плитки дашборда", ["tilesHint"] = "Сними галочку, чтобы убрать плитку. Двойной клик по заголовку разворачивает плитку в её панели.", ["cancelBtn"] = "Отмена",
        ["configTitle"] = "⚙ Настройки", ["saveBtn"] = "💾 Сохранить", ["browseBtn"] = "Обзор", ["dataDirLabel"] = "Папка данных: ",
        ["startModalTitle"] = "▶ Запуск бота", ["implLabel"] = "Реализация", ["flagsLabel"] = "Флаги", ["launchBtn"] = "▶ Запустить",
        ["colMarket"] = "РЫНОК", ["colSide"] = "СТОРОНА", ["colEntry"] = "ВХОД", ["colCurrent"] = "ТЕКУЩАЯ",
        ["colFair"] = "ОЦ. СТОИМ.", ["colShares"] = "ТОКЕНЫ", ["colCost"] = "ЗАТРАТЫ", ["colValue"] = "СТОИМОСТЬ",
        ["colPnlUsd"] = "П/У $", ["colPnlPct"] = "П/У %", ["colEdge"] = "ПРЕИМУЩ.", ["colCategory"] = "КАТЕГОРИЯ", ["colAge"] = "ВОЗРАСТ",
        ["colTime"] = "ВРЕМЯ", ["colAction"] = "ДЕЙСТВИЕ", ["colPrice"] = "ЦЕНА", ["colSize"] = "ОБЪЁМ",
        ["colKelly"] = "КЕЛЛИ", ["colExit"] = "ВЫХОД", ["colPaper"] = "ТЕСТ",
        ["emptyPositions"] = "Нет открытых позиций", ["emptyTrades"] = "Сделок пока нет",
        ["emptyWaiting"] = "Ожидание...", ["emptyNoTrades"] = "Нет завершённых сделок",
        ["noData"] = "Нет данных — ожидание portfolio.json",
        ["riskTotalExposure"] = "Общие позиции", ["riskLargestPos"] = "Крупнейшая позиция",
        ["riskLargestCategory"] = "Крупнейшая категория", ["riskLargestEvent"] = "Крупнейшее событие",
        ["riskDailyLoss"] = "Дневные убытки", ["riskMaxDD"] = "Макс. просадка",
        ["riskFreeCash"] = "Свободные средства", ["riskPositions"] = "Открытых позиций",
        ["exitStopLoss"] = "Стоп-лосс", ["exitTakeProfit"] = "Тейк-профит", ["exitEdgeGone"] = "Грань ушла",
        ["exitResolvedWon"] = "Победа", ["exitResolvedLost"] = "Поражение",
        ["exitTopUpSell"] = "Топап-продажа", ["exitReestimate"] = "Переоценка",
        ["botStarted"] = "Бот запущен (PID {0}, режим: {1})", ["botStopped"] = "Бот завершён (код {0})",
        ["startError"] = "Ошибка запуска: {0}",
        ["allClear"] = "Критичных сигналов нет",
        ["attentionHalted"] = "Торговля остановлена", ["attentionPendingOrder"] = "Ордер требует сверки",
        ["attentionQuoteHealth"] = "Проблема котировки", ["attentionApiBudget"] = "API-бюджет почти исчерпан",
        ["attentionRecentError"] = "Недавние ошибки", ["attentionRateLimit"] = "Ограничение частоты API",
        ["attnDetailHalted"] = "Лимит риска остановил новые сделки.", ["attnDetailPending"] = "Ордер {0} ещё в работе.",
        // shortcut: no Russian plural forms — "{0} сбоев" reads wrong for 1, upgrade when it matters
        ["attnQuoteFailures"] = "{0} сбоев котировки", ["attnQuoteAge"] = "котировка {0:0.0}s",
        ["attnLiqDepth"] = "нет глубины ликвидации", ["attnQuoteDegraded"] = "Котировка позиции деградировала",
        ["attnApiUsed"] = "{0} из {1} за сегодня.", ["attnRecentErrors"] = "{0} недавних ошибок",
        ["attnRateLimits"] = "{0} событий лимита за час",
        ["configured"] = "настроен", ["noKey"] = "нет ключа", ["off"] = "выкл.", ["degraded"] = "сбой",
        ["pointsWord"] = "точек", ["closesWord"] = "закрытий", ["apiTotal"] = "API всего",
        ["historyWaiting"] = "История появится после первого обновления portfolio.json.",
        ["pnlSummary"] = "Накопленная реализованная прибыль или убыток: {0}, {1} закрытий.",
        ["pnlNoCloses"] = "Закрытых сделок пока нет.",
        ["catEmpty"] = "Открытых позиций нет.",
        ["providerSelectTitle"] = "Провайдер (один)", ["queryAllProviders"] = "Опросить все провайдеры",
        ["browse"] = "Выбрать", ["loadModels"] = "↺ Load",
        ["liveConfirmTitle"] = "⚠️  LIVE TRADING will place REAL orders with REAL money.\n\nAre you sure?",
        ["stopRunningBot"] = "Stop the running bot?",
        ["savedStatus"] = "Настройки сохранены", ["fixNumeric"] = "Исправьте некорректное числовое значение",
        ["signalsNeedAttention"] = "{0} сигналов требуют внимания",
        ["errRecentOne"] = "{0} недавняя ошибка", ["errRecentMany"] = "{0} недавних ошибок",
        ["impPython"] = "Python", ["impDotnet"] = ".NET",
        ["posMarket"] = "Market", ["posEvent"] = "Event", ["posCategory"] = "Category", ["posSide"] = "Side",
        ["posEntryCurrent"] = "Entry / current", ["posFairEdge"] = "Fair / edge",
        ["posShares"] = "Shares", ["posCostValue"] = "Cost / market value", ["posLiquidation"] = "Liquidation value",
        ["posUnrealized"] = "Unrealized P&L", ["posQuoteHealth"] = "Quote health", ["posOpened"] = "Opened",
        ["posOrderId"] = "Order ID", ["posUnavailable"] = "Unavailable", ["posDepthOk"] = "depth OK",
        ["posDepthIncomplete"] = "incomplete depth",
    };

    private static readonly Dictionary<string, string> En = new()
    {
        ["statusStopped"] = "STOPPED", ["statusRunning"] = "RUNNING", ["statusHalted"] = "HALTED",
        ["configBtn"] = "⚙ Config", ["startBtn"] = "▶ Start Bot", ["stopBtn"] = "■ Stop Bot",
        ["notificationsTitle"] = "Notifications", ["markAllRead"] = "Mark all as read",
        ["emptyNotifications"] = "No notifications yet", ["markRead"] = "Mark as read", ["readNotification"] = "Read",
        ["notificationBell"] = "Notifications: {0} unread",
        ["notificationTrade"] = "Trade completed", ["notificationVpn"] = "VPN connected",
        ["notificationRisk"] = "Risk control", ["notificationError"] = "Error",
        ["notificationLifecycle"] = "Bot status", ["notificationWalletFlow"] = "Wallet flow", ["notificationInfo"] = "Event",
        ["updatedAt"] = "updated {0}",
        ["trayTitle"] = "Polymarket Bot Dashboard", ["trayShow"] = "Open", ["trayExit"] = "Exit",
        ["trayHint"] = "Minimized to tray. Click the icon to reopen.",
        ["freeCash"] = "FREE CASH", ["portfolioValue"] = "PORTFOLIO VALUE",
        ["realizedPnl"] = "REALIZED P&L", ["unrealizedPnl"] = "UNREALIZED P&L",
        ["drawdown"] = "DRAWDOWN", ["winRate"] = "WIN RATE",
        ["subInitial"] = "initial {0}", ["subDeployed"] = "{0} deployed", ["subTrades"] = "{0} total trades",
        ["subOpen"] = "{0} open", ["subHwm"] = "hwm {0}", ["subClosed"] = "{0} / {1} closed",
        ["openPositions"] = "OPEN POSITIONS", ["tradeHistory"] = "TRADE HISTORY",
        ["cumulativePnl"] = "CUMULATIVE P&L", ["exposureByCategory"] = "EXPOSURE BY CATEGORY",
        ["riskLimits"] = "RISK LIMITS", ["exitBreakdown"] = "EXIT BREAKDOWN", ["liveLog"] = "LIVE LOG",
        ["portfolioHistory"] = "PORTFOLIO HISTORY", ["historyEquity"] = "Equity",
        ["historyDrawdown"] = "Drawdown", ["historyApi"] = "API today", ["attentionTitle"] = "NEEDS ATTENTION",
        ["providerHealth"] = "AI PROVIDERS", ["positionDetails"] = "POSITION DETAILS",
        ["liveWarningTitle"] = "LIVE: real-money orders",
        ["liveConfirm"] = "I understand that the bot will place real-money orders",
        ["autoScroll"] = "auto-scroll", ["folderBtn"] = "📂 folder", ["exportBtn"] = "⬇ export",
        ["copyBtn"] = "⎘ copy", ["clearBtn"] = "✕ clear",
        ["tilesBtn"] = "Tiles", ["tilesTitle"] = "Dashboard tiles", ["tilesHint"] = "Uncheck to hide a tile. Double-click its header to expand it inside its pane.", ["cancelBtn"] = "Cancel",
        ["configTitle"] = "⚙ Configuration", ["saveBtn"] = "💾 Save", ["browseBtn"] = "Browse", ["dataDirLabel"] = "Data dir: ",
        ["startModalTitle"] = "▶ Start Bot", ["implLabel"] = "Implementation", ["flagsLabel"] = "Flags", ["launchBtn"] = "▶ Launch",
        ["colMarket"] = "MARKET", ["colSide"] = "SIDE", ["colEntry"] = "ENTRY", ["colCurrent"] = "CURRENT",
        ["colFair"] = "FAIR EST.", ["colShares"] = "SHARES", ["colCost"] = "COST", ["colValue"] = "VALUE",
        ["colPnlUsd"] = "P&L $", ["colPnlPct"] = "P&L %", ["colEdge"] = "EDGE", ["colCategory"] = "CATEGORY", ["colAge"] = "AGE",
        ["colTime"] = "TIME", ["colAction"] = "ACTION", ["colPrice"] = "PRICE", ["colSize"] = "SIZE",
        ["colKelly"] = "KELLY", ["colExit"] = "EXIT", ["colPaper"] = "PAPER",
        ["emptyPositions"] = "No open positions", ["emptyTrades"] = "No trades yet",
        ["emptyWaiting"] = "Waiting...", ["emptyNoTrades"] = "No closed trades yet",
        ["noData"] = "No data — waiting for portfolio.json",
        ["riskTotalExposure"] = "Total Exposure", ["riskLargestPos"] = "Largest Position",
        ["riskLargestCategory"] = "Largest Category", ["riskLargestEvent"] = "Largest Event",
        ["riskDailyLoss"] = "Daily P&L Loss", ["riskMaxDD"] = "Max Drawdown",
        ["riskFreeCash"] = "Free Cash", ["riskPositions"] = "Positions Open",
        ["exitStopLoss"] = "stop loss", ["exitTakeProfit"] = "take profit", ["exitEdgeGone"] = "edge gone",
        ["exitResolvedWon"] = "resolved won", ["exitResolvedLost"] = "resolved lost",
        ["exitTopUpSell"] = "top up sell", ["exitReestimate"] = "reestimate exit",
        ["botStarted"] = "Bot started (PID {0}, mode: {1})", ["botStopped"] = "Bot process exited (code {0})",
        ["startError"] = "Failed to start: {0}",
        ["allClear"] = "All clear",
        ["attentionHalted"] = "Trading halted", ["attentionPendingOrder"] = "Order needs reconciliation",
        ["attentionQuoteHealth"] = "Position quote degraded", ["attentionApiBudget"] = "API budget nearly exhausted",
        ["attentionRecentError"] = "Recent errors", ["attentionRateLimit"] = "Provider rate limiting",
        ["attnDetailHalted"] = "A portfolio risk limit stopped new trading.", ["attnDetailPending"] = "Pending live order {0}.",
        ["attnQuoteFailures"] = "{0} quote failures", ["attnQuoteAge"] = "quote age {0:0.0}s",
        ["attnLiqDepth"] = "liquidation depth unavailable", ["attnQuoteDegraded"] = "Position quote degraded",
        ["attnApiUsed"] = "{0} of {1} used today.", ["attnRecentErrors"] = "{0} recent errors",
        ["attnRateLimits"] = "{0} rate-limit events in the last hour",
        ["configured"] = "configured", ["noKey"] = "no key", ["off"] = "off", ["degraded"] = "degraded",
        ["pointsWord"] = "points", ["closesWord"] = "closes", ["apiTotal"] = "API total",
        ["historyWaiting"] = "History starts after the first portfolio.json update.",
        ["pnlSummary"] = "Cumulative realized profit or loss: {0}, {1} closes.",
        ["pnlNoCloses"] = "No closed trades yet.",
        ["catEmpty"] = "No open positions.",
        ["providerSelectTitle"] = "Active Provider (single mode)", ["queryAllProviders"] = "Query All Providers",
        ["browse"] = "Browse", ["loadModels"] = "↺ Load",
        ["liveConfirmTitle"] = "⚠️  LIVE TRADING will place REAL orders with REAL money.\n\nAre you sure?",
        ["stopRunningBot"] = "Stop the running bot?",
        ["savedStatus"] = "Settings saved", ["fixNumeric"] = "Fix the invalid numeric value",
        ["signalsNeedAttention"] = "{0} items need attention",
        ["errRecentOne"] = "{0} recent error", ["errRecentMany"] = "{0} recent errors",
        ["impPython"] = "Python", ["impDotnet"] = ".NET",
        ["posMarket"] = "Market", ["posEvent"] = "Event", ["posCategory"] = "Category", ["posSide"] = "Side",
        ["posEntryCurrent"] = "Entry / current", ["posFairEdge"] = "Fair / edge",
        ["posShares"] = "Shares", ["posCostValue"] = "Cost / market value", ["posLiquidation"] = "Liquidation value",
        ["posUnrealized"] = "Unrealized P&L", ["posQuoteHealth"] = "Quote health", ["posOpened"] = "Opened",
        ["posOrderId"] = "Order ID", ["posUnavailable"] = "Unavailable", ["posDepthOk"] = "depth OK",
        ["posDepthIncomplete"] = "incomplete depth",
    };

    // Formatting helpers shared with renderer.js
    public static string FmtSignedUsd(double v) => v >= 0 ? $"+${v:0.00}" : $"-${Math.Abs(v):0.00}";
    public static string FmtUsd(double v) => $"${v:0.00}";
    public static string FmtPct2(double v) => $"{(v >= 0 ? "+" : "")}{v * 100:0.0}%";

    public static string FmtAge(double ts)
    {
        var s = (long)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts);
        if (s < 3600) return $"{s / 60}m";
        if (s < 86400) return $"{s / 3600}h";
        return $"{s / 86400}d";
    }

    public static string FmtTime(double ts, string lang)
    {
        var culture = lang == "ru" ? "ru-RU" : "en-US";
        return DateTimeOffset.FromUnixTimeSeconds((long)ts)
            .LocalDateTime.ToString("MMM d, HH:mm", new CultureInfo(culture));
    }

    public static string FmtTimeShort(double ts) =>
        DateTimeOffset.FromUnixTimeSeconds((long)ts).LocalDateTime.ToString("MMM d");

    public static string FmtClock(string iso)
    {
        if (long.TryParse(iso, out _))
            return DateTimeOffset.FromUnixTimeSeconds(long.Parse(iso)).LocalDateTime.ToString("HH:mm:ss");
        return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dto)
            ? dto.LocalDateTime.ToString("HH:mm:ss") : iso;
    }

    public static string ExitLabel(string reason) => reason switch
    {
        "stop_loss" => T("exitStopLoss"),
        "take_profit" => T("exitTakeProfit"),
        "edge_gone" => T("exitEdgeGone"),
        "resolved_won" => T("exitResolvedWon"),
        "resolved_lost" => T("exitResolvedLost"),
        "top_up_sell" => T("exitTopUpSell"),
        "reestimate_exit" => T("exitReestimate"),
        _ => reason.Replace('_', ' '),
    };

    public static string ExitColor(string reason) => reason switch
    {
        "stop_loss" => "#ef4444",
        "take_profit" => "#10b981",
        "edge_gone" => "#f59e0b",
        "resolved_won" => "#06b6d4",
        "resolved_lost" => "#ef4444",
        "top_up_sell" => "#8b5cf6",
        "reestimate_exit" => "#f59e0b",
        _ => "#4a5f7a",
    };

    public static string AttentionTitle(string code) => code switch
    {
        "halted" => T("attentionHalted"),
        "pending_order" => T("attentionPendingOrder"),
        "quote_health" => T("attentionQuoteHealth"),
        "api_budget" => T("attentionApiBudget"),
        "recent_error" => T("attentionRecentError"),
        "rate_limit" => T("attentionRateLimit"),
        _ => code,
    };

    public static string NotificationTitle(string kind) => kind switch
    {
        "trade" => T("notificationTrade"),
        "vpn" => T("notificationVpn"),
        "risk" => T("notificationRisk"),
        "error" => T("notificationError"),
        "lifecycle" => T("notificationLifecycle"),
        "wallet_flow" => T("notificationWalletFlow"),
        _ => T("notificationInfo"),
    };
}
