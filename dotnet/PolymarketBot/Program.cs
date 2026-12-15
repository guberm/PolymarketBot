using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using System.Net;
using PolymarketBot;
using PolymarketBot.Models;
using PolymarketBot.Services;

// ── Enable ANSI colors on Windows ──────────────────────────────
if (OperatingSystem.IsWindows())
{
    EnableAnsiColors();
}

static void EnableAnsiColors()
{
    const int STD_OUTPUT_HANDLE = -11;
    const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;

    var handle = GetStdHandle(STD_OUTPUT_HANDLE);
    if (GetConsoleMode(handle, out uint mode))
        SetConsoleMode(handle, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
}

[DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int nStdHandle);
[DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);
[DllImport("kernel32.dll")] static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

// ── Parse args ──────────────────────────────────────────────────

var verbose = args.Contains("--verbose") || args.Contains("-v");
var console_ = args.Contains("--console") || args.Contains("-c");
var runOnce = args.Contains("--once");

// ── Config ──────────────────────────────────────────────────────

var config = BotConfig.FromEnv();

// CLI args override env vars
static double? ParseDoubleArg(string[] a, string name)
{
    var idx = Array.IndexOf(a, name);
    return idx >= 0 && idx + 1 < a.Length && double.TryParse(a[idx + 1], out var v) ? v : null;
}

static int? ParseIntArg(string[] a, string name)
{
    var idx = Array.IndexOf(a, name);
    return idx >= 0 && idx + 1 < a.Length && int.TryParse(a[idx + 1], out var v) ? v : null;
}

if (ParseDoubleArg(args, "--max-position-pct") is { } maxPosPct)
    config.MaxPositionPct = maxPosPct;
if (ParseDoubleArg(args, "--max-total-exposure-pct") is { } maxExpPct)
    config.MaxTotalExposurePct = maxExpPct;
if (ParseDoubleArg(args, "--max-category-exposure-pct") is { } maxCatPct)
    config.MaxCategoryExposurePct = maxCatPct;
if (ParseDoubleArg(args, "--max-event-exposure-pct") is { } maxEventPct)
    config.MaxEventExposurePct = maxEventPct;
if (ParseDoubleArg(args, "--daily-stop-loss-pct") is { } dailySl)
    config.DailyStopLossPct = dailySl;
if (ParseDoubleArg(args, "--max-drawdown-pct") is { } maxDd)
    config.MaxDrawdownPct = maxDd;
if (ParseIntArg(args, "--max-concurrent-positions") is { } maxPos)
    config.MaxConcurrentPositions = maxPos;

static string Ts() => DateTime.Now.ToString("HH:mm:ss");

// ANSI color codes for console output
const string GREEN = "\x1b[1;32m";
const string RED = "\x1b[1;31m";
const string YELLOW = "\x1b[1;33m";
const string RESET = "\x1b[0m";

// Helper: Console.Write only if --console flag is set
void Con(string msg) { if (console_) Console.WriteLine($"[{Ts()}] {msg}"); }

// ── Logging ─────────────────────────────────────────────────────

Directory.CreateDirectory(config.DataDir);
using var instanceLock = new InstanceLock(config.DataDir);
if (!instanceLock.Acquire())
{
    // Takeover: a user-initiated start replaces the running instance.
    Console.Error.WriteLine($"Another bot instance owns {Path.Combine(config.DataDir, "bot.lock")} — killing it and taking over");
    if (!instanceLock.KillOwnerAndClear() || !instanceLock.Acquire())
    {
        Console.Error.WriteLine("Could not take over the bot lock; refusing to start (delete data/bot.lock manually)");
        return 2;
    }
    Console.Error.WriteLine("Previous instance killed — lock acquired");
}

// JSON file logger (matches Python's JsonFormatter → data/bot.log)
using var fileLogStream = new StreamWriter(
    new FileStream(
        Path.Combine(config.DataDir, "bot.log"),
        FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
    System.Text.Encoding.UTF8) { AutoFlush = true };

using var loggerFactory = LoggerFactory.Create(builder =>
{
    builder.SetMinimumLevel(verbose ? LogLevel.Debug : LogLevel.Information);
    builder.AddSimpleConsole(opts =>
    {
        opts.TimestampFormat = "[HH:mm:ss] ";
        opts.SingleLine = true;
    });
    builder.AddProvider(new JsonFileLoggerProvider(fileLogStream));
});

var log = loggerFactory.CreateLogger("bot.main");
var runId = Guid.NewGuid().ToString("N")[..12];
using var runLogScope = log.BeginScope(new Dictionary<string, object?> { ["run_id"] = runId });

ClobApiClient.LoadStoredFeeRate(config.DataDir, log);
var prereg = Preregistration.Check(config.DataDir, new Preregistration.Thresholds(
    config.MinEdge, config.KellyFraction, config.MaxPositionPct, config.MaxTotalExposurePct,
    config.DailyStopLossPct, config.MaxDrawdownPct, config.MaxEventExposurePct,
    config.MaxCategoryExposurePct, config.MaxConcurrentPositions, config.PositionStopLossPct,
    config.TakeProfitPrice), AppVersion.BotVersion, log);
var mode = config.LiveTrading ? "LIVE" : "PAPER";
log.LogInformation("Run {RunId} started", runId);
log.LogInformation(new string('=', 60));
log.LogInformation("Polymarket Bot (.NET) v{Version}", AppVersion.BotVersion);
log.LogInformation("Mode: {Mode} | Config bankroll: ${Bankroll:F2}", mode, config.InitialBankroll);
log.LogInformation("Min edge: {MinEdge:P1} (fee floor {Fee:P1}) + {Multiplier:G}x std | Max position: {MaxPos:P0}",
    EffectiveMinEdgePct(config), 2.0 * ClobApiClient.FeeRate + 0.005, config.UncertaintyEdgeMultiplier, EffectiveMaxPositionPct(config));
log.LogInformation("Scan interval: {Interval} min | Markets/cycle: {Markets}",
    config.ScanIntervalMinutes, config.MarketsPerCycle);
var _modeLabel = config.MultiProvider ? "multi" : config.AiProvider;
log.LogInformation("Ensemble: {Size}x [{Mode}]", config.EnsembleSize, _modeLabel);
log.LogInformation(new string('=', 60));

// ── Detailed config dump ─────────────────────────────────────────────────
{
    var enabledProviders = new System.Text.StringBuilder();
    if (config.AnthropicEnabled  && !string.IsNullOrEmpty(config.AnthropicApiKey))  enabledProviders.Append("anthropic ");
    if (config.OpenAiEnabled     && !string.IsNullOrEmpty(config.OpenAiApiKey))     enabledProviders.Append("openai ");
    if (config.GeminiEnabled     && !string.IsNullOrEmpty(config.GeminiApiKey))     enabledProviders.Append("gemini ");
    if (config.OpenRouterEnabled && !string.IsNullOrEmpty(config.OpenRouterApiKey)) enabledProviders.Append("openrouter ");
    if (config.AzureOpenAiEnabled && !string.IsNullOrEmpty(config.AzureOpenAiApiKey)
        && !string.IsNullOrEmpty(config.AzureOpenAiEndpoint)
        && !string.IsNullOrEmpty(config.AzureOpenAiDeployment))                     enabledProviders.Append("azure_openai ");
    var provStr = config.MultiProvider
        ? $"multi ({enabledProviders.ToString().Trim()})"
        : config.AiProvider;

    log.LogInformation("── AI ──────────────────────────────────────────────────────");
    log.LogInformation("  Provider:       {P}",  provStr);
    log.LogInformation("  Ensemble:       {N}x  temp={T}  max_std={S:P0}",
        config.EnsembleSize, config.EnsembleTemperature, config.MaxEstimateStd);
    if (config.LlmCostTrackingEnabled)
        log.LogInformation("  LLM costs:      on  cycle_budget=${Cycle:F2}  daily_budget=${Daily:F2}",
            config.MaxCycleApiCostUsd, config.MaxDailyApiCostUsd);
    else
        log.LogInformation("  LLM costs:      off (budgets disabled)");
    log.LogInformation("  Min edge:       {E:P1} (fee floor {Fee:P1})", EffectiveMinEdgePct(config), 2.0 * ClobApiClient.FeeRate + 0.005);
    log.LogInformation("  Uncertainty:    {M:G}x std dev", config.UncertaintyEdgeMultiplier);
    log.LogInformation("── RISK ─────────────────────────────────────────────────────");
    var effectiveKelly = EffectiveKellyFraction(config);
    var effectiveMaxPosition = EffectiveMaxPositionPct(config);
    var effectiveMaxExposure = EffectiveMaxExposurePct(config);
    var effectiveDailyStop = EffectiveDailyStopLossPct(config);
    var effectiveMaxDrawdown = EffectiveMaxDrawdownPct(config);
    log.LogInformation("  Max position:   {P:P0}  kelly={K:F2}",  effectiveMaxPosition, effectiveKelly);
    log.LogInformation("  Max exposure:   {E:P0}  max_positions={N}",  effectiveMaxExposure, config.MaxConcurrentPositions);
    log.LogInformation("  Category cap:   {C:P0}",  config.MaxCategoryExposurePct);
    log.LogInformation("  Event cap:      {E:P0}",  config.MaxEventExposurePct);
    log.LogInformation("  Daily SL:       {D:P0}  max_drawdown={M:P0}",  effectiveDailyStop, effectiveMaxDrawdown);
    if (config.LiveTrading && !config.AllowUnsafeRisk &&
        (effectiveKelly != config.KellyFraction ||
         effectiveMaxPosition != config.MaxPositionPct ||
         effectiveMaxExposure != config.MaxTotalExposurePct ||
         effectiveDailyStop != config.DailyStopLossPct ||
         effectiveMaxDrawdown != config.MaxDrawdownPct))
    {
        log.LogInformation(
            "  Guardrails:     active (configured kelly={K:F2}, pos={P:P0}, exp={E:P0}, daily={D:P0}, dd={M:P0})",
            config.KellyFraction, config.MaxPositionPct, config.MaxTotalExposurePct,
            config.DailyStopLossPct, config.MaxDrawdownPct);
    }
    log.LogInformation("── SCAN ─────────────────────────────────────────────────────");
    log.LogInformation("  Interval:       {I} min  markets/cycle={M}",  config.ScanIntervalMinutes, config.MarketsPerCycle);
    log.LogInformation("  Min liquidity:  ${L:N0}  min_volume_24h=${V:N0}",  config.MinLiquidity, config.MinVolume24Hr);
    log.LogInformation("  Min price:      {P:P0}  max_spread={S:P0}",  config.MinMarketPrice, config.MaxSpread);
    log.LogInformation("  Min TTR:        {H}h",  config.MinTimeToResolutionHours);
    log.LogInformation("  Quote safety:   grace={G} cycles  stale_haircut={H:P0}",
        config.QuoteFailureGraceCycles, config.StaleQuoteHaircutPct);
    log.LogInformation("  Resolution:     checks/cycle={C}  retry={R}h",
        config.ResolutionChecksPerCycle, config.ResolutionRetryHours);
    log.LogInformation("── EXITS ────────────────────────────────────────────────────");
    log.LogInformation("  Stop-loss:      {SL:P0}  take-profit={TP:P0}  edge_buf={EB:P0}",
        config.PositionStopLossPct, config.TakeProfitPrice, config.ExitEdgeBuffer);
    log.LogInformation("  Re-estimate:    threshold={T:P0}  size={N}",
        config.ReviewReestimateThresholdPct, config.ReviewEnsembleSize);
    log.LogInformation(new string('=', 60));
}

if (console_)
{
    Console.WriteLine($"\n{new string('=', 60)}");
    Console.WriteLine($"  POLYMARKET BOT (.NET) v{AppVersion.BotVersion} — {mode} MODE");
    Console.WriteLine(
        $"  Config bankroll: ${config.InitialBankroll:F2} | Min edge: {EffectiveMinEdgePct(config):P1} (fee floor {2.0 * ClobApiClient.FeeRate + 0.005:P1}) + {config.UncertaintyEdgeMultiplier:G}x std");
    Console.WriteLine($"  Risk: {EffectiveMaxPositionPct(config):P0}/pos, {EffectiveMaxExposurePct(config):P0}/total, {EffectiveDailyStopLossPct(config):P0}/daily-SL, dd={config.MaxDrawdownPct:P0}, kelly={config.KellyFraction:F2}");
    Console.WriteLine($"  Caps: event {config.MaxEventExposurePct:P0}, category {config.MaxCategoryExposurePct:P0}, max {config.MaxConcurrentPositions} positions");
    Console.WriteLine($"  Scan: every {config.ScanIntervalMinutes}min, {config.MarketsPerCycle} markets/cycle");
    var _ensLabel = config.MultiProvider ? $"multi x{config.EnsembleSize}" : config.AiProvider;
    Console.WriteLine($"  AI: {_ensLabel} | Funder: {Banner.ShortAddr(config.PolymarketFunderAddress)}");
    Console.WriteLine($"{new string('=', 60)}\n");
}

var _providerKey = config.AiProvider.ToLowerInvariant() switch
{
    "openai"       => config.OpenAiApiKey,
    "gemini"       => config.GeminiApiKey,
    "openrouter"   => config.OpenRouterApiKey,
    "azure_openai" => config.AzureOpenAiApiKey,
    _              => config.AnthropicApiKey,
};
if (string.IsNullOrEmpty(_providerKey))
{
    log.LogError("API key for provider '{Provider}' is not set in config", config.AiProvider);
    return 1;
}

// ── Load state ──────────────────────────────────────────────────

var snapshot = PersistenceService.LoadSnapshot(config.DataDir);
var portfolio = new Portfolio(config, loggerFactory.CreateLogger<Portfolio>(), snapshot);

if (snapshot is not null)
{
    // Clear a stale IsHalted flag if portfolio value is still healthy.
    // The bankroll-depleted halt is transient (positions will return USDC),
    // so don't carry it across restarts when portfolio_value > $1.
    if (portfolio.IsHalted && portfolio.Equity() >= 1.0)
    {
        portfolio.IsHalted = false;
        log.LogInformation("Cleared stale IsHalted flag (portfolio value ${Pv:F2} is healthy)",
            portfolio.Equity());
    }
    log.LogInformation("Resumed from saved state: ${Bankroll:F2} bankroll, {Positions} positions",
        portfolio.Bankroll, portfolio.Positions.Count);
    Con($"RESUME: ${portfolio.Bankroll:F2} bankroll, {portfolio.Positions.Count} positions, ${portfolio.TotalExposure():F2} exposure");
}
else
{
    log.LogInformation("Starting fresh");
    Con($"START: fresh portfolio, ${portfolio.Bankroll:F2} bankroll");
    // Persist initial state immediately so portfolio.json exists from the start
    PersistenceService.SaveSnapshot(portfolio.Snapshot(), config.DataDir);
}
var recheckPersistedHalt = snapshot is not null && portfolio.IsHalted && portfolio.Positions.Count > 0;

// ── Services ────────────────────────────────────────────────────

var httpHandler = new SocketsHttpHandler();
// gamma-api /events answers 406 "gzip_required" without Accept-Encoding.
httpHandler.AutomaticDecompression = System.Net.DecompressionMethods.GZip
    | System.Net.DecompressionMethods.Deflate
    | System.Net.DecompressionMethods.Brotli;
// Bridge proxy comes from the environment (HTTP_PROXY/HTTPS_PROXY — the dashboard
// composes them from the proxy fields in proxy mode).
var proxyEnv = Environment.GetEnvironmentVariable("HTTPS_PROXY")
    ?? Environment.GetEnvironmentVariable("HTTP_PROXY");
if (!string.IsNullOrEmpty(proxyEnv))
{
    var proxyUri = new Uri(proxyEnv);
    var webProxy = new WebProxy(proxyUri);
    if (!string.IsNullOrEmpty(proxyUri.UserInfo))
    {
        var sep = proxyUri.UserInfo.IndexOf(':');
        webProxy.Credentials = new NetworkCredential(
            sep < 0 ? proxyUri.UserInfo : proxyUri.UserInfo[..sep],
            sep < 0 ? "" : proxyUri.UserInfo[(sep + 1)..]);
    }
    httpHandler.Proxy = webProxy;
    log.LogInformation("All bot HTTP traffic via proxy {Host}:{Port} (from environment)", proxyUri.Host, proxyUri.Port);
}
using var httpClient = new HttpClient(httpHandler);
// gamma-api (istio-envoy) answers 406 to this client's HTTP/2 through a CONNECT
// proxy; HTTP/1.1 is accepted everywhere this bot talks to.
httpClient.DefaultRequestVersion = HttpVersion.Version11;
httpClient.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
// Geoblock probe on a separate client (same proxied handler) with a browser UA:
// Polymarket's geo service served a stale/misfiled region to the bot's own UA
// (observed live: curl→FI/18 while bot-UA→CA/ON in the same minute).
using var geoHttpClient = new HttpClient(httpHandler);
geoHttpClient.DefaultRequestVersion = HttpVersion.Version11;
geoHttpClient.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
geoHttpClient.Timeout = TimeSpan.FromSeconds(30);
geoHttpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
// Explicit UA: an empty User-Agent is a strong Cloudflare bot signal on
// gamma/clob endpoints and contributes to 406 WAF rejections.
httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("PolymarketBot/1.8.0 (github.com/guberm/PolymarketBot)");
httpClient.DefaultRequestHeaders.Add("Accept", "application/json");
using var cts = new CancellationTokenSource();

if (config.LiveTrading)
{
    // The geo-DB behind the geoblock endpoint occasionally misfiles our exit
    // IP (observed: Helsinki FI/18 read as Ontario CA/ON for ~30 minutes,
    // then self-corrected). Refuse only on two consecutive blocked readings;
    // single flaps log a warning and recheck.
    GeoblockStatus geoblock;
    var blockedStreak = 0;
    var netFailures = 0;
    while (true)
    {
        try
        {
            geoblock = await TradingSafety.CheckGeoblockAsync(geoHttpClient, cts.Token);
        }
        catch (Exception ex) when (++netFailures < 3 && !cts.Token.IsCancellationRequested)
        {
            log.LogWarning("Geoblock check failed ({Attempt}/3): {Error} — retrying in 5 s",
                netFailures, ex.Message);
            await Task.Delay(5000, cts.Token);
            continue;
        }
        catch (Exception ex)
        {
            log.LogCritical(ex, "Cannot verify Polymarket geoblock status; refusing live trading");
            return 3;
        }

        if (!geoblock.Blocked)
            break;

        // The geo service's record for our exit IP flaps between providers on a
        // minute scale (observed FI↔CA/ON alternating). Best-of-10: the first
        // unblocked reading wins; refuse only when every attempt says blocked
        // (a genuinely restricted exit IP).
        blockedStreak++;
        if (blockedStreak >= 10)
        {
            log.LogCritical("Polymarket live trading reports blocked in {Country}/{Region} on {Streak} consecutive checks; refusing to start",
                string.IsNullOrEmpty(geoblock.Country) ? "unknown" : geoblock.Country,
                string.IsNullOrEmpty(geoblock.Region) ? "unknown" : geoblock.Region,
                blockedStreak);
            return 3;
        }
        log.LogWarning("Geoblock reports blocked in {Country}/{Region} (attempt {Streak}/10) — geo-DB flap; rechecking in 3 s",
            string.IsNullOrEmpty(geoblock.Country) ? "unknown" : geoblock.Country,
            string.IsNullOrEmpty(geoblock.Region) ? "unknown" : geoblock.Region,
            blockedStreak);
        await Task.Delay(3000, cts.Token);
    }
    log.LogInformation("Polymarket geoblock check passed ({Country}/{Region})",
        geoblock.Country, geoblock.Region);
}

var scanner = new MarketScanner(config, httpClient, loggerFactory.CreateLogger<MarketScanner>(),
    config.BookStreamEnabled ? new BookStream(loggerFactory.CreateLogger<BookStream>()) : null);
var estimator = new Estimator(config, httpClient, loggerFactory.CreateLogger<Estimator>());
var researchJudge = new ResearchJudge(config, httpClient, estimator, loggerFactory.CreateLogger<ResearchJudge>());
var kalshiShadow = config.KalshiShadowEnabled
    ? new KalshiShadow(config, httpClient, loggerFactory.CreateLogger<KalshiShadow>())
    : null;
var walletFlowShadow = config.WalletFlowShadowEnabled
    ? new WalletFlowShadow(config, httpClient, loggerFactory.CreateLogger<WalletFlowShadow>())
    : null;
var notifier = new Notifier(config, loggerFactory.CreateLogger<Notifier>());
var baselineGate = new BaselineGate(config.DataDir, loggerFactory.CreateLogger<BaselineGate>());
// The thresholds were relaxed by an explicit owner decision, so say it on every start:
// a gate that quietly stopped asking for significance reads like a proven edge.
log.LogWarning(
    "Baseline gate RELAXED: needs {Trips}+ paired trips, no fee clearing, no t-stat, and a minority negative sub-period; only a non-positive edge blocks",
    baselineGate.MinTrips);

// ── Validate Anthropic API key ───────────────────────────────────

if (config.MultiProvider)
    log.LogInformation("Validating all configured providers...");
else
    log.LogInformation("Validating {Provider} API key...", config.AiProvider);

if (!await estimator.ValidateApiKeyAsync())
{
    if (config.MultiProvider)
    {
        log.LogError("All configured AI providers failed — no AI available. Exiting.");
        if (console_) Console.WriteLine($"[{Ts()}] {RED}ERROR: All AI providers failed. Check config.{RESET}");
    }
    else
    {
        log.LogError("{Provider} API key is invalid or unauthorized. Exiting.", config.AiProvider);
        if (console_) Console.WriteLine($"[{Ts()}] {RED}ERROR: {config.AiProvider} API key invalid. Check config.{RESET}");
    }
    return 1;
}

if (config.MultiProvider)
    log.LogInformation("Provider validation complete — at least one provider available.");
else
    log.LogInformation("{Provider} API key validated.", config.AiProvider);

// ── Graceful shutdown ───────────────────────────────────────────

ITrader trader;
ClobApiClient? clobClient = null;
LiveTrader? liveTrader = null;
if (config.LiveTrading)
{
    if (string.IsNullOrEmpty(config.PolymarketPrivateKey) && string.IsNullOrEmpty(config.PolymarketApiKey))
    {
        log.LogError("POLYMARKET_PRIVATE_KEY or POLYMARKET_API_KEY required for live trading");
        return 1;
    }
    clobClient = new ClobApiClient(config, httpClient, loggerFactory.CreateLogger<ClobApiClient>());
    await clobClient.InitializeAsync(cts.Token);
    Con("CLOB API credentials initialized");

    // Ensure CTF conditional token approvals for exchange contracts (required for SELL orders)
    var approvalsChecked = await clobClient.EnsureConditionalTokenApprovalsAsync(cts.Token);
    Con(approvalsChecked ? "CTF token approvals verified" : "CTF token approval check skipped");
    liveTrader = new LiveTrader(clobClient, loggerFactory.CreateLogger<LiveTrader>(), config.DataDir);
    trader = liveTrader;
    if (!await liveTrader.RecoverPendingOrdersAsync(portfolio, config.DataDir, cts.Token))
    {
        log.LogError("Pending live order recovery requires manual intervention; refusing to start");
        return 2;
    }

    // Sync bankroll from actual on-chain balance
    var initBal = await clobClient.GetBalanceAsync(cts.Token);
    if (initBal is not null)
    {
        portfolio.SyncBalance(initBal.Value);
        log.LogInformation("Initial USDC balance: ${Balance:F2}", initBal.Value);
        Con($"BALANCE: ${initBal.Value:F2} (on-chain)");
    }
}
else
{
    trader = new PaperTrader();
}

notifier.NotifyStarted(mode, portfolio.Bankroll, portfolio.Positions.Count);

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    log.LogInformation("Shutdown requested...");
    Con("SHUTDOWN requested (Ctrl+C)");
    cts.Cancel();
};

// ── Manual exit-all: market-sell every open position, save state, stop ──
if (args.Contains("--exit-all"))
{
    if (trader is not LiveTrader ltExit)
    {
        log.LogError("--exit-all requires live trading");
        return 4;
    }
    var toClose = portfolio.Positions.ToList();
    log.LogInformation("--exit-all: closing {Count} position(s)...", toClose.Count);
    var closed = 0;
    foreach (var pos in toClose)
    {
        var pnlPct = pos.EntryPrice > 0 ? pos.UnrealizedPnl / (pos.Shares * pos.EntryPrice) : 0.0;
        var es = new ExitSignal
        {
            Position = pos,
            ExitReason = "manual_exit",
            CurrentPrice = pos.CurrentPrice,
            UnrealizedPnl = pos.UnrealizedPnl,
            PnlPct = pnlPct,
        };
        var trade = await ltExit.ExecuteSellAsync(es, portfolio, cts.Token);
        if (trade is not null)
        {
            closed++;
            log.LogInformation("EXITED {Question}", pos.Question);
        }
        else
        {
            log.LogError("FAILED to exit {Question} — check pending-orders journal", pos.Question);
        }
    }
    PersistenceService.SaveSnapshot(portfolio.Snapshot(), config.DataDir);
    log.LogInformation("--exit-all done: {Closed}/{Total} closed. Bankroll ${Bankroll:F2}",
        closed, toClose.Count, portfolio.Bankroll);
    notifier.NotifyHalted($"Manual exit-all: {closed}/{toClose.Count} closed", portfolio);
    return closed == toClose.Count ? 0 : 5;
}

var cycle = 0;
var fatalExitCode = 0;

// ── Main loop ───────────────────────────────────────────────────

while (!cts.Token.IsCancellationRequested)
{
    cycle++;
    var cycleStarted = System.Diagnostics.Stopwatch.StartNew();
    using var cycleLogScope = log.BeginScope(new Dictionary<string, object?>
    {
        ["cycle_id"] = $"{runId}:{cycle}",
        ["cycle"] = cycle,
    });

    if (portfolio.IsHalted && !recheckPersistedHalt)
    {
        log.LogWarning("Portfolio halted — stopping");
        Con($"{RED}HALTED: portfolio risk limit reached, stopping bot{RESET}");
        notifier.NotifyHalted("Risk limit reached", portfolio);
        break;
    }
    if (portfolio.IsHalted)
        log.LogWarning("Persisted halt has open positions — refreshing quotes before risk recheck");

    // Daily reset
    var today = DateTimeOffset.UtcNow.Date.ToString("yyyy-MM-dd");
    if (today != portfolio.DailyTrackingDate)
    {
        portfolio.ResetDaily(today);
        PersistenceService.SaveSnapshot(portfolio.Snapshot(), config.DataDir);
        log.LogInformation("New day — daily start value reset to portfolio ${Value:F2}; daily API cost reset", portfolio.DailyStartValue);
        Con($"NEW DAY: daily PnL/API reset, start=${portfolio.DailyStartValue:F2}");
        notifier.NotifyDailyReset(portfolio);
    }

    log.LogInformation("--- Cycle {Cycle} ---", cycle);
    // Compare closed trades with a random entry of the same month before adding more.
    // The round-trip taker fee is charged against the same journal sizes, so a mean
    // edge that cannot pay it does not count as an edge.
    // The gate prices fees with Polymarket's published curve (0.05 is the top of the
    // schedule), not with the learned notional ratio: the ratio measures one observed
    // rejection at an unknown price, while the curve needs the fill price we have.
    baselineGate.Evaluate(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 2.0 * FeeCurve.DefaultRate);
    estimator.ResetCycle();
    var cycleApiCostStart = portfolio.TotalApiCost;

    // Sync on-chain USDC balance at start of each cycle (live trading only)
    if (trader is LiveTrader ltSync)
    {
        var cycleBal = await ltSync.GetBalanceAsync(cts.Token);
        if (cycleBal is not null)
            portfolio.SyncBalance(cycleBal.Value);
    }

    {
        var pvLog = portfolio.Equity();
        log.LogInformation(
            "Portfolio: ${Value:F2} (bankroll=${Bankroll:F2} + liquidation=${Liquidation:F2}) | {Positions} positions",
            pvLog, portfolio.Bankroll, portfolio.LiquidationValue(), portfolio.Positions.Count);
    }

    if (console_)
    {
        var pv = portfolio.Equity();
        Console.WriteLine($"\n{new string('\u2500', 60)}");
        Console.WriteLine($"[{Ts()}] CYCLE {cycle}");
        Console.WriteLine($"  Portfolio: ${pv:F2} (bankroll=${portfolio.Bankroll:F2} + liquidation=${portfolio.LiquidationValue():F2})");
        Console.WriteLine($"  Positions: {portfolio.Positions.Count} | API today: ${portfolio.DailyApiCost:F4} | total: ${portfolio.TotalApiCost:F4}");
        Console.WriteLine(new string('\u2500', 60));
    }

    // ── Position review phase ─────────────────────────────────
    if (config.EnablePositionReview && portfolio.Positions.Count > 0)
    {
        log.LogInformation("Reviewing {Count} open positions...", portfolio.Positions.Count);
        Con($"REVIEW: checking {portfolio.Positions.Count} positions...");

        var positionQuotes = await scanner.GetSellQuotesAsync(portfolio.Positions, cts.Token);
        portfolio.UpdatePositionQuotes(positionQuotes);
        var prices = portfolio.Positions
            .Where(pos => positionQuotes.ContainsKey(pos.TokenId))
            .ToDictionary(pos => pos.TokenId, pos => pos.CurrentPrice);

        // Ghost check: verify actual on-chain balances (live trading only)
        if (clobClient is not null && portfolio.Positions.Count > 0)
        {
            log.LogInformation("  Ghost check: verifying {Count} position balances...", portfolio.Positions.Count);
            var positionsToCheck = portfolio.Positions.ToList();
            foreach (var ghostPos in positionsToCheck)
            {
                var onChainBal = await clobClient.GetActualConditionalBalanceAsync(ghostPos.TokenId, cts.Token);
                if (onChainBal is not null && onChainBal.Value < 0.1)
                {
                    var pendingIntentForPosition = liveTrader?.HasPendingIntentFor(ghostPos.ConditionId) == true;
                    if (pendingIntentForPosition)
                    {
                        // An unresolved order intent exists for this position and its
                        // tokens are gone — the position was closed by the lost-response
                        // order or manually on the website. Bankroll is corrected by the
                        // on-chain sync; do NOT write a realized loss.
                        log.LogWarning(
                            "  EXTERNAL CLOSE: {Question} (tracked={Tracked:F2} tokens, on-chain={OnChain:F2}, unresolved order intent present) — removing position without writing a loss",
                            Truncate(ghostPos.Question, 50), ghostPos.Shares, onChainBal.Value);
                        if (console_) Con($"  {YELLOW}EXTERNAL CLOSE: {Truncate(ghostPos.Question, 50)}... (unresolved order intent; PnL not adjusted){RESET}");

                        portfolio.CloseExternalPosition(ghostPos.ConditionId);
                        var externalTrade = new PolymarketBot.Models.Trade
                        {
                            TradeId = Guid.NewGuid().ToString(),
                            ConditionId = ghostPos.ConditionId,
                            Question = ghostPos.Question,
                            Side = ghostPos.Side,
                            Action = PolymarketBot.Models.TradeAction.SELL,
                            Price = 0.0,
                            SizeUsd = 0.0,
                            Shares = ghostPos.Shares,
                            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                            IsPaper = false,
                            Rationale = "Position closed externally (bot POST lost or manual sell); bankroll corrected by on-chain sync",
                            ExitReason = "external_close",
                        };
                        PersistenceService.AppendTrade(externalTrade, config.DataDir);
                        PersistenceService.SaveSnapshot(portfolio.Snapshot(), config.DataDir);
                        notifier.NotifyExternalClose(ghostPos, portfolio);
                    }
                    else
                    {
                        log.LogWarning("  GHOST: {Question} (tracked={Tracked:F2} tokens, on-chain={OnChain:F2})",
                            Truncate(ghostPos.Question, 50), ghostPos.Shares, onChainBal.Value);
                        if (console_) Con($"  {YELLOW}GHOST: {Truncate(ghostPos.Question, 50)}... (no tokens, ${ghostPos.SizeUsd:F2} lost){RESET}");

                        var ghostLoss = ghostPos.SizeUsd;
                        var ghostPnl = portfolio.RemoveGhostPosition(ghostPos.ConditionId);

                        var ghostTrade = new PolymarketBot.Models.Trade
                        {
                            TradeId = Guid.NewGuid().ToString(),
                            ConditionId = ghostPos.ConditionId,
                            Question = ghostPos.Question,
                            Side = ghostPos.Side,
                            Action = PolymarketBot.Models.TradeAction.SELL,
                            Price = 0.0,
                            SizeUsd = ghostLoss,
                            Shares = ghostPos.Shares,
                            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                            IsPaper = false,
                            Rationale = "Ghost position: no on-chain tokens found",
                            ExitReason = "ghost",
                        };
                        PersistenceService.AppendTrade(ghostTrade, config.DataDir);
                        PersistenceService.SaveSnapshot(portfolio.Snapshot(), config.DataDir);
                        notifier.NotifyGhostRemoved(ghostPos, ghostLoss, portfolio);
                    }
                }
            }
        }

        // Tier 0: check for resolved markets
        // Include both unpriced tokens AND penny positions (CLOB often returns
        // residual sub-cent prices for resolved markets)
        var maybeResolved = portfolio.Positions
            .Where(p => !prices.ContainsKey(p.TokenId) ||
                        (prices.TryGetValue(p.TokenId, out var pr) && pr < 0.01))
            .ToList();
        // Same defer-and-retry discipline as the evaluation watchlist: a
        // near-zero-priced position can sit unresolved for weeks, so only the
        // positions whose check is due are asked about, oldest first and capped
        // per cycle. The rest keep their turn for a later cycle.
        var dueHeldIds = PersistenceService.GetDueHeldResolutionChecks(
            maybeResolved.Select(pos => pos.ConditionId), config.DataDir, config.ResolutionChecksPerCycle);
        var dueHeldSet = dueHeldIds.ToHashSet();
        var toCheck = maybeResolved.Where(pos => dueHeldSet.Contains(pos.ConditionId)).ToList();
        var resolvedCount = 0;
        if (toCheck.Count < maybeResolved.Count)
        {
            log.LogInformation("  Resolution checks deferred: {Deferred} of {Total} held positions on cooldown",
                maybeResolved.Count - toCheck.Count, maybeResolved.Count);
        }
        var heldResolutions = await scanner.CheckMarketResolutionsAsync(
            toCheck.Select(pos => pos.ConditionId), cts.Token);
        foreach (var pos in toCheck)
        {
            var resolution = heldResolutions.GetValueOrDefault(pos.ConditionId);
            if (resolution is null)
            {
                PersistenceService.DeferHeldResolutionCheck(
                    pos.ConditionId, config.DataDir, config.HeldResolutionRetryMinutes);
                continue;
            }

            var won = pos.Side.ToString() == resolution["winning_side"];

            // Auto-claim winning positions on-chain.
            // Never blocks resolution accounting — if the tx fails, balance sync
            // on the next cycle will still pick up the USDC once claimed manually.
            if (won && clobClient is not null && config.AutoClaim)
            {
                Con($"  CLAIM: submitting on-chain redemption for {Truncate(pos.Question, 45)}...");
                var txHash = await clobClient.RedeemWinningPositionAsync(
                    pos.ConditionId, pos.Side.ToString(), cts.Token);
                if (txHash is not null)
                {
                    log.LogInformation("  Auto-claim tx submitted: {Hash}", txHash);
                    Con($"  CLAIM tx: {txHash[..Math.Min(txHash.Length, 22)]}...");
                }
                else
                {
                    Con($"  {YELLOW}CLAIM FAILED — claim manually at polymarket.com{RESET}");
                }
            }

            var heldShares = pos.Shares;
            var entryPrice = pos.EntryPrice;
            var sizeUsd = pos.SizeUsd;
            var pnl = portfolio.ResolvePosition(pos.ConditionId, won);
            var result = won ? "WON" : "LOST";
            var payoutAmt = won ? heldShares : 0.0;
            resolvedCount++;
            PersistenceService.ClearHeldResolutionCheck(pos.ConditionId, config.DataDir);

            log.LogInformation("  RESOLVED ({Result}): {Question} payout=${Payout:F2}, PnL=${Pnl:+0.00;-0.00}",
                result, Truncate(pos.Question, 50), payoutAmt, pnl);
            if (console_)
            {
                var color = won ? GREEN : RED;
                Con($"  {color}RESOLVED ({result}): {Truncate(pos.Question, 50)}... PnL=${pnl:+0.00;-0.00}{RESET}");
            }

            var resolveTrade = new PolymarketBot.Models.Trade
            {
                TradeId = Guid.NewGuid().ToString(),
                ConditionId = pos.ConditionId,
                Question = pos.Question,
                Side = pos.Side,
                Action = PolymarketBot.Models.TradeAction.SELL,
                Price = won ? 1.0 : 0.0,
                SizeUsd = pos.SizeUsd,
                Shares = pos.Shares,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                IsPaper = !config.LiveTrading,
                Rationale = $"Market resolved: {result}",
                ExitReason = $"resolved_{result.ToLowerInvariant()}",
            };
            PersistenceService.AppendTrade(resolveTrade, config.DataDir);
            PersistenceService.AppendSettlement(new PolymarketBot.Models.SettlementRecord
            {
                SettlementId = Guid.NewGuid().ToString(),
                ConditionId = pos.ConditionId,
                Question = pos.Question,
                Side = pos.Side.ToString(),
                WinningSide = resolution.GetValueOrDefault("winning_side", ""),
                Won = won,
                Shares = heldShares,
                EntryPrice = entryPrice,
                SizeUsd = sizeUsd,
                SettlementPrice = won ? 1.0 : 0.0,
                PayoutUsd = payoutAmt,
                PnlUsd = pnl,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                Source = resolution.GetValueOrDefault("source", ""),
                ResolutionRaw = resolution.GetValueOrDefault("raw", ""),
            }, config.DataDir);
            PersistenceService.AppendEstimateResolution(
                pos.ConditionId,
                resolution["winning_side"] == "YES" ? 1.0 : 0.0,
                config.DataDir);
            PersistenceService.SaveSnapshot(portfolio.Snapshot(), config.DataDir);
            notifier.NotifyResolved(pos, won, pnl, portfolio);
        }

        if (resolvedCount > 0)
        {
            log.LogInformation("  {Count} market(s) resolved", resolvedCount);
            Con($"  {resolvedCount} market(s) resolved, bankroll now ${portfolio.Bankroll:F2}");
        }

        var pennyCount = portfolio.Positions.Count(p => p.CurrentPrice < 0.01);
        var tinyCount = portfolio.Positions.Count(p => p.CurrentPrice >= 0.01 && p.Shares < 5.0);
        var exitSignals = portfolio.GenerateExitSignals();
        var exitsThisCycle = 0;

        {
            var skipParts = new List<string>();
            if (pennyCount > 0) skipParts.Add($"{pennyCount} penny (price<$0.01)");
            if (tinyCount > 0) skipParts.Add($"{tinyCount} tiny (<5 tokens)");
            if (skipParts.Count > 0)
            {
                var skipMsg = string.Join(", ", skipParts);
                log.LogInformation("  Skipping unsellable: {Msg}", skipMsg);
                Con($"  {YELLOW}SKIP unsellable: {skipMsg}{RESET}");
            }
        }

        if (exitSignals.Count > 0)
        {
            log.LogInformation("  Found {Count} exit signals", exitSignals.Count);
            Con($"  Found {exitSignals.Count} exit signal(s)");
        }
        else
        {
            log.LogInformation("  No exit signals — all positions OK");
            Con($"  {GREEN}All positions OK, no exits needed{RESET}");
        }

        foreach (var es in exitSignals)
        {
            if (cts.Token.IsCancellationRequested || portfolio.IsHalted)
                break;

            if (es.ExitReason == "stop_loss" && config.StopLossRequiresNegativeEdge)
            {
                var reviewMarket = BuildReviewMarket(es.Position);
                log.LogInformation("  STOP-LOSS CHECK: re-estimating {Question} before selling",
                    Truncate(es.Position.Question, 50));
                var stopEstimate = await estimator.EstimateAsync(reviewMarket, cts.Token);
                if (config.LlmCostTrackingEnabled)
                    portfolio.RecordApiCostUsd(estimator.LastApiCostUsd);
                if (stopEstimate is not null)
                {
                    es.Position.FairEstimateAtEntry = stopEstimate.FairProbability;
                    var fairForSide = es.Position.Side == Side.YES
                        ? stopEstimate.FairProbability
                        : 1.0 - stopEstimate.FairProbability;
                    var remainingEdge = fairForSide - es.CurrentPrice;
                    if (remainingEdge > config.ExitEdgeBuffer)
                    {
                        log.LogInformation(
                            "  HOLD stop-loss: {Question} still has edge {Edge:P1} after re-estimate",
                            Truncate(es.Position.Question, 50), remainingEdge);
                        Con($"  HOLD stop-loss: {Truncate(es.Position.Question, 45)} edge still {remainingEdge:P1}");
                        PersistenceService.SaveSnapshot(portfolio.Snapshot(), config.DataDir);
                        continue;
                    }
                }
                else
                {
                    log.LogWarning("  STOP-LOSS CHECK failed: selling with rule-based stop-loss fallback");
                }
            }

            log.LogInformation(
                "  EXIT {Reason}: {Question} entry={Entry:F4} -> {Current:F4} (PnL={Pnl:+0.0%;-0.0%})",
                es.ExitReason, Truncate(es.Position.Question, 50), es.Position.EntryPrice, es.CurrentPrice, es.PnlPct);
            if (console_)
            {
                Con($"  EXIT ({es.ExitReason}): {Truncate(es.Position.Question, 50)}...");
                Con($"    {es.Position.EntryPrice:F4} -> {es.CurrentPrice:F4} PnL={es.PnlPct:+0.0%;-0.0%}");
            }

            if (liveTrader is { HasUncertainIntents: true } or { IsDegraded: true })
            {
                log.LogError("Skipping SELL — an earlier live order returned an unknown outcome; resolve pending-orders.json before continuing");
                Con($"{RED}SELL BLOCKED: unresolved live order intent; refusing to send new orders{RESET}");
                notifier.NotifySellFail(es.Position, es.ExitReason, "blocked: unresolved live order intent from a previous unknown-outcome POST");
                continue;
            }

            var sellTrade = await trader.ExecuteSellAsync(es, portfolio, cts.Token);
            if (sellTrade is not null)
            {
                // Re-sync on-chain USDC balance after sell to correct any partial-fill
                // accounting drift (portfolio may have credited more than was actually received).
                if (trader is LiveTrader ltSell)
                {
                    var sellBal = await ltSell.GetBalanceAsync(cts.Token);
                    if (sellBal is not null)
                    {
                        portfolio.SyncBalance(sellBal.Value);
                        log.LogInformation("On-chain USDC after sell: ${Balance:F2}", sellBal.Value);
                        Con($"    USDC after sell: ${sellBal.Value:F2}");
                    }
                }

                PersistenceService.SaveSnapshot(portfolio.Snapshot(), config.DataDir);
                PersistenceService.AppendTrade(sellTrade, config.DataDir);
                liveTrader?.ConfirmAppliedOrders(portfolio);
                exitsThisCycle++;
                notifier.NotifySell(sellTrade, es.ExitReason, es.PnlPct, portfolio);
                Con($"    {GREEN}SOLD OK{RESET}");
            }
            else
            {
                notifier.NotifySellFail(es.Position, es.ExitReason, "below CLOB minimum or order not filled");
                Con($"    {RED}SELL FAILED (min 5 tokens or order not filled){RESET}");
            }
        }

        // Tier 1.5: top-up-and-sell for tiny positions with exit signals
        var topupCandidates = portfolio.GenerateTopupCandidates();
        if (topupCandidates.Count > 0)
        {
            log.LogInformation("  Found {Count} topup candidate(s) (tiny positions with exit signals)", topupCandidates.Count);
            Con($"  Found {topupCandidates.Count} topup candidate(s) (buy 5 tokens -> sell all)");
        }

        foreach (var tc in topupCandidates)
        {
            if (cts.Token.IsCancellationRequested || portfolio.IsHalted)
                break;

            var topupQuotes = await scanner.GetTopupQuotesAsync(
                tc.Position.TokenId, tc.TokensToBuy, tc.Position.Shares + tc.TokensToBuy, cts.Token);
            if (topupQuotes is null || !topupQuotes.Value.Buy.Complete || !topupQuotes.Value.Sell.Complete)
            {
                log.LogInformation("  SKIP topup: fresh two-leg book depth unavailable for {Question}",
                    Truncate(tc.Position.Question, 40));
                continue;
            }
            tc.TopupCost = topupQuotes.Value.Buy.FilledValue;
            tc.RecoveryValue = topupQuotes.Value.Sell.FilledValue;
            tc.BuyVwap = topupQuotes.Value.Buy.Vwap;
            tc.BuyLimitPrice = topupQuotes.Value.Buy.WorstPrice;
            tc.SellVwap = topupQuotes.Value.Sell.Vwap;
            tc.SellLimitPrice = topupQuotes.Value.Sell.WorstPrice;

            if (tc.TopupCost > portfolio.Bankroll)
            {
                log.LogInformation(
                    "  SKIP topup: {Question} cost=${Cost:F2} > bankroll=${Bankroll:F2}",
                    Truncate(tc.Position.Question, 40), tc.TopupCost, portfolio.Bankroll);
                Con($"  {YELLOW}SKIP topup: can't afford ${tc.TopupCost:F2} (bankroll=${portfolio.Bankroll:F2}){RESET}");
                continue;
            }

            log.LogInformation(
                "  TOPUP+SELL ({Reason}): {Question} {Shares:F2} tokens, buy 5 more @ VWAP {Price:F4} (cost=${Cost:F2}, recover=${Recovery:F2})",
                tc.ExitReason, Truncate(tc.Position.Question, 40), tc.Position.Shares,
                tc.BuyVwap, tc.TopupCost, tc.RecoveryValue);
            if (console_)
            {
                Con($"  TOPUP ({tc.ExitReason}): {Truncate(tc.Position.Question, 40)}...");
                Con($"    {tc.Position.Shares:F2} tokens + buy 5 @ VWAP {tc.BuyVwap:F4} (cost=${tc.TopupCost:F2})");
            }

            if (liveTrader is { HasUncertainIntents: true } or { IsDegraded: true })
            {
                log.LogError("Skipping TOPUP+SELL — an earlier live order returned an unknown outcome; resolve pending-orders.json before continuing");
                Con($"{RED}TOPUP BLOCKED: unresolved live order intent; refusing to send new orders{RESET}");
                notifier.NotifyTopupSellFail(tc, "blocked: unresolved live order intent from a previous unknown-outcome POST");
                continue;
            }

            var topupTrade = await trader.ExecuteTopupAndSellAsync(tc, portfolio, cts.Token);
            if (topupTrade is not null)
            {
                if (trader is LiveTrader ltTopup)
                {
                    var topupBal = await ltTopup.GetBalanceAsync(cts.Token);
                    if (topupBal is not null)
                    {
                        portfolio.SyncBalance(topupBal.Value);
                        log.LogInformation("On-chain USDC after topup+sell: ${Balance:F2}", topupBal.Value);
                    }
                }

                exitsThisCycle++;
                notifier.NotifyTopupSell(topupTrade, tc, portfolio);
                Con($"    {GREEN}TOPUP+SELL OK (freed ${tc.RecoveryValue:F2}){RESET}");
            }
            else
            {
                notifier.NotifyTopupSellFail(tc, "order not filled");
                Con($"    {RED}TOPUP+SELL FAILED{RESET}");
            }
            PersistenceService.SaveSnapshot(portfolio.Snapshot(), config.DataDir);
            if (topupTrade is not null) PersistenceService.AppendTrade(topupTrade, config.DataDir);
            liveTrader?.ConfirmAppliedOrders(portfolio);
        }

        Con($"REVIEW: {exitsThisCycle} exits, bankroll=${portfolio.Bankroll:F2}, {portfolio.Positions.Count} positions remaining");
    }

    // Resolve calibration outcomes for evaluated markets we never bought.
    var heldConditionIds = portfolio.Positions.Select(position => position.ConditionId).ToHashSet();
    var resolutionCandidates = PersistenceService.GetResolutionCandidates(
        config.DataDir, config.ResolutionChecksPerCycle);
    var watchedIds = resolutionCandidates.Where(id => !heldConditionIds.Contains(id)).ToList();
    var watchedResolutions = await scanner.CheckMarketResolutionsAsync(watchedIds, cts.Token);
    var deferredIds = new List<string>();
    var resolvedIds = new List<string>();
    foreach (var conditionId in resolutionCandidates)
    {
        if (heldConditionIds.Contains(conditionId))
        {
            deferredIds.Add(conditionId);
            continue;
        }
        var watchedResolution = watchedResolutions.GetValueOrDefault(conditionId);
        if (watchedResolution is null)
        {
            deferredIds.Add(conditionId);
            continue;
        }
        PersistenceService.AppendEstimateResolution(conditionId,
            watchedResolution["winning_side"] == "YES" ? 1.0 : 0.0, config.DataDir, removeWatch: false);
        resolvedIds.Add(conditionId);
    }
    PersistenceService.UpdateResolutionWatchlist(
        deferredIds, resolvedIds, config.DataDir, config.ResolutionRetryHours);

    if (portfolio.Positions.Any(p => p.QuoteFailures > 0))
    {
        log.LogWarning("Frozen positions (no fresh quotes) held at haircut values; risk check and scan proceed");
        Con($"{YELLOW}RISK NOTE: unquoted positions held at haircut; scan continues{RESET}");
    }
    if (!portfolio.CheckPortfolioRisk())
    {
        log.LogWarning("Portfolio risk limit reached — stopping before market scan");
        Con($"{RED}HALTED: portfolio risk limit reached, stopping before scan{RESET}");
        PersistenceService.SaveSnapshot(portfolio.Snapshot(), config.DataDir);
        notifier.NotifyHalted("Portfolio risk limit reached", portfolio);
        break;
    }
    if (recheckPersistedHalt)
    {
        log.LogInformation("Persisted halt cleared after refreshed portfolio passed risk checks (value=${Value:F2})",
            portfolio.Equity());
        recheckPersistedHalt = false;
    }

    try
    {
        // Skip market scan entirely if bankroll can't fund the smallest possible
        // trade. Saves the ~15s Gamma API call when no trade is possible.
        var minPosPre = config.MaxPositionPct * portfolio.Bankroll;
        var minRequired = Math.Max(minPosPre, config.MinTradeUsd);
        var tradesThisCycle = 0;

        if (portfolio.Bankroll < minRequired)
        {
            log.LogInformation(
                "Bankroll ${Bankroll:F2} too low to trade (min ~${Min:F2}) — skipping scan",
                portfolio.Bankroll, minRequired);
            Con($"SCAN SKIP: bankroll ${portfolio.Bankroll:F2} < min ${minRequired:F2}");
        }
        else
        {

        if (liveTrader is { HasUncertainIntents: true } or { IsDegraded: true })
            log.LogWarning(
                "Market scan proceeds but all new evaluations will be skipped — an earlier live order returned an unknown outcome; resolve pending-orders.json");
        log.LogInformation("Scanning markets...");
        Con("SCAN: fetching markets...");
        var markets = await scanner.ScanAsync(cts.Token);
        // Record one observed YES price for EVERY scanned market, before any
        // eligibility or estimate gate. A market whose estimate was rejected, whose
        // position is already held, or that we could not afford still traded, and the
        // baseline comparison needs its path to price the closed trips.
        baselineGate.RecordScan(
            markets.Select(m => (m.ConditionId, m.OutcomeYesPrice)),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var eligible = markets.Take(config.MarketsPerCycle).ToList();
        if (kalshiShadow is not null)
            await kalshiShadow.RefreshAsync(cts.Token);

        Con($"SCAN: {markets.Count} total, evaluating top {eligible.Count}");

        // Pre-check: skip estimation entirely if exposure is at the limit
        // Use bankroll (free cash) as base, not portfolio value, to avoid false blocks
        // when most capital is locked in positions (matches documented behaviour).
        var pv = portfolio.Equity();
        var exposureRoom = config.MaxTotalExposurePct * pv - portfolio.TotalExposure();
        var minRealisticPosition = Math.Max(config.MinTradeUsd, config.MaxPositionPct * portfolio.Bankroll);
        // Also can't trade more than available cash
        exposureRoom = Math.Min(exposureRoom, portfolio.Bankroll);
        var atCapacity = exposureRoom < minRealisticPosition;
        if (atCapacity)
        {
            log.LogInformation(
                "Exposure near limit: room=${Room:F2} < min realistic position=${MinPos:F2} — skipping estimation to save API costs",
                exposureRoom, minRealisticPosition);
            Con($"EXPOSURE FULL: room=${exposureRoom:F2} < ${minRealisticPosition:F2}, skipping evaluations");
        }

        var evaluatedMarkets = new List<MarketInfo>();
        for (var i = 0; i < eligible.Count; i++)
        {
            var market = eligible[i];
            var idx = $"[{i + 1,2}/{eligible.Count}]";

            if (cts.Token.IsCancellationRequested || portfolio.IsHalted)
                break;

            if (portfolio.HasPosition(market.ConditionId))
            {
                log.LogInformation("  {Idx} SKIP (already held): {Question}", idx, Truncate(market.Question, 60));
                Con($"  {idx} SKIP (held): {Truncate(market.Question, 55)}");
                continue;
            }

            // Skip estimation entirely if at exposure limit (saves API costs)
            if (atCapacity)
                continue;

            // Deterministic guardrail: never pay for AI estimates while an earlier
            // live order has an unknown outcome (Reddit principle: LLM reasoning
            // inside deterministic guardrails).
            if (liveTrader is { HasUncertainIntents: true } or { IsDegraded: true })
            {
                if (i == 0)
                {
                    log.LogWarning("Skipping all new evaluations — unresolved live order intent; refusing to pay for AI estimates");
                    Con($"{YELLOW}EVAL SKIPPED: unresolved live order intent; not paying for AI estimates{RESET}");
                }
                break;
            }

            if (config.LlmCostTrackingEnabled)
            {
                var cycleApiCost = portfolio.TotalApiCost - cycleApiCostStart;
                var cycleApiBudget = config.MaxCycleApiCostUsd;
                var dailyApiBudget = config.MaxDailyApiCostUsd;
                if (cycleApiCost >= cycleApiBudget)
                {
                    log.LogInformation(
                        "  API cycle budget reached (${Cost:F4} >= ${Budget:F4}) — skipping remaining evaluations",
                        cycleApiCost, cycleApiBudget);
                    Con($"  API BUDGET: cycle ${cycleApiCost:F4}/${cycleApiBudget:F4}, skipping remaining evaluations");
                    break;
                }
                if (portfolio.DailyApiCost >= dailyApiBudget)
                {
                    log.LogInformation(
                        "  API daily budget reached (${Cost:F4} >= ${Budget:F4}) — skipping remaining evaluations",
                        portfolio.DailyApiCost, dailyApiBudget);
                    Con($"  API BUDGET: daily ${portfolio.DailyApiCost:F4}/${dailyApiBudget:F4}, skipping remaining evaluations");
                    break;
                }
            }

            // Skip estimation if we can't afford the CLOB minimum for either side.
            // Conservative pre-book affordability check; the fresh book is checked after AI.
            var bestPrice = Math.Min(market.OutcomeYesPrice, market.OutcomeNoPrice);
            var minClobCost = Math.Max(5.0 * Math.Min(bestPrice + config.EntryPriceBuffer, 0.99), 1.0);
            if (portfolio.Bankroll < minClobCost)
            {
                log.LogInformation(
                    "  {Idx} SKIP (can't afford CLOB min ${Min:F2}): {Question}",
                    idx, minClobCost, Truncate(market.Question, 50));
                Con($"  {idx} SKIP (need ${minClobCost:F2} for 5 tokens, have ${portfolio.Bankroll:F2})");
                continue;
            }

            // Estimate fair value
            log.LogInformation("  {Idx} Evaluating: {Question}...", idx, Truncate(market.Question, 60));
            Con($"  {idx} EVAL: {Truncate(market.Question, 55)}...");
            var estimate = await estimator.EstimateAsync(market, cts.Token);
            if (config.LlmCostTrackingEnabled)
                portfolio.RecordApiCostUsd(estimator.LastApiCostUsd);
            if (estimate is null)
            {
                // Record the low-confidence rejection so calibration can score even the
                // wildest provider divergences (e.g. unanchored providers) once resolved.
                var rejectReason = string.IsNullOrEmpty(estimator.LastRejectedReason)
                    ? "no_confidence"
                    : estimator.LastRejectedReason;
                if (estimator.LastRejectedEstimate is { } rejected)
                    PersistenceService.AppendEstimateEvaluation(market, rejected, null,
                        config.MultiProvider ? "multi" : config.AiProvider,
                        "skip", rejectReason, config.DataDir, null, trackWatch: false,
                        runId: runId, cycleId: $"{runId}:{cycle}");
                log.LogInformation("  {Idx} SKIP (no usable estimate: {Reason})", idx, rejectReason);
                Con($"  {idx} -> {YELLOW}SKIP (no usable estimate: {rejectReason}){RESET}");
                continue;
            }
            evaluatedMarkets.Add(market);

            // Track provider spend against API budgets without changing trading bankroll.
            object? kalshiReference = null;
            if (kalshiShadow is not null)
            {
                var lookup = await kalshiShadow.FindReferenceAsync(market, estimator, cts.Token);
                kalshiReference = lookup.Reference;
                if (config.LlmCostTrackingEnabled)
                    portfolio.RecordApiCostUsd(lookup.ApiCostUsd);
            }
            var walletFlowReference = walletFlowShadow is not null
                ? await walletFlowShadow.LookupAsync(market, cts.Token)
                : null;

            // Only halt if total portfolio value (not just free USDC) is depleted
            if (portfolio.Equity() < 1.0)
            {
                PersistenceService.AppendEstimateEvaluation(market, estimate, null,
                    config.MultiProvider ? "multi" : config.AiProvider,
                    "skip", "portfolio_dead", config.DataDir, kalshiReference, trackWatch: false,
                    runId: runId, cycleId: $"{runId}:{cycle}", walletFlowReference: walletFlowReference);
                log.LogWarning("Portfolio value < $1 — agent is dead");
                Con($"{RED}DEAD: portfolio value depleted{RESET}");
                portfolio.IsHalted = true;
                notifier.NotifyHalted("Portfolio value < $1 — agent is dead", portfolio);
                break;
            }

            // Generate signal
            var signal = portfolio.GenerateSignal(market, estimate);
            if (signal is null)
            {
                var (yesEdge, noEdge) = CalculateNetEdges(market, estimate.FairProbability, config.EntryPriceBuffer);
                var uncertainty = Math.Max(0, estimate.Confidence * config.UncertaintyEdgeMultiplier);
                var bestEdge = Math.Max(yesEdge, noEdge) - uncertainty;

                if (bestEdge > config.MinEdge)
                {
                    // Edge passed but the position is undersized — audit still, these
                    // are the near-misses calibration wants to see.
                    TradeAnalysis.LogAnalysis(log, market, estimate, config.DataDir);

                    // Edge exists but Kelly size is below 5-token CLOB minimum or MinTradeUsd
                    var tokenPrice = yesEdge >= noEdge
                        ? Math.Min(market.OutcomeYesPrice + config.EntryPriceBuffer, 0.99)
                        : Math.Min(market.OutcomeNoPrice + config.EntryPriceBuffer, 0.99);
                    var clobMin = Math.Round(5.0 * tokenPrice, 2);
                    var kellySide = yesEdge >= noEdge ? "YES" : "NO";
                    log.LogInformation(
                        "  {Idx} SKIP (Kelly size too small for {Side} edge={Edge:+0.0%}): need ${ClobMin:F2} min, bankroll=${Bankroll:F2}",
                        idx, kellySide, bestEdge, clobMin, portfolio.Bankroll);
                    Con($"  {idx} -> {estimate.FairProbability:P0} (edge={bestEdge:+0.0%}) {YELLOW}TOO SMALL: need ${clobMin:F2} min, have ${portfolio.Bankroll:F2}{RESET}");
                }
                else
                {
                    log.LogInformation(
                        "  {Idx} SKIP (no conservative edge): fair={Fair:P1} vs market={Market:P1} (edge={Edge:+0.0%;-0.0%} after {Uncertainty:P1} uncertainty, need>{Min:P0})",
                        idx, estimate.FairProbability, market.OutcomeYesPrice, bestEdge, uncertainty, config.MinEdge);
                    Con($"  {idx} -> {estimate.FairProbability:P0} (edge={bestEdge:+0.0%;-0.0%}) SKIP");
                }
                PersistenceService.AppendEstimateEvaluation(market, estimate, null,
                    config.MultiProvider ? "multi" : config.AiProvider,
                    "skip", bestEdge > config.MinEdge ? "kelly_or_clob_min" : "no_net_edge", config.DataDir, kalshiReference,
                    trackWatch: false, runId: runId, cycleId: $"{runId}:{cycle}", walletFlowReference: walletFlowReference);
                continue;
            }

            // Audit WHY the ensemble disagrees with the market before committing:
            // per-provider echo/independent/unstable classification + verdict.
            TradeAnalysis.LogAnalysis(log, market, estimate, config.DataDir);

            // AI estimation may take tens of seconds. Validate the candidate
            // against a fresh, full-size executable ask quote before risk/execution.
            var tokenId = signal.Side == Side.YES ? market.TokenIdYes : market.TokenIdNo;
            var maxBookAge = signal.MinSizeOverridden ? config.StaleBookOverrideAgeSeconds : (double?)null;
            var executionQuote = await scanner.GetBuyQuoteAsync(tokenId, signal.PositionSizeUsd, cts.Token, maxBookAge);
            if (!executionQuote.HasValue)
            {
                log.LogInformation("  {Idx} SKIP (fresh CLOB book unavailable)", idx);
                Con($"  {idx} -> {YELLOW}NO FRESH BOOK{RESET}");
                PersistenceService.AppendEstimateEvaluation(market, estimate, signal,
                    config.MultiProvider ? "multi" : config.AiProvider,
                    "skip", "no_fresh_book", config.DataDir, kalshiReference, trackWatch: false,
                    runId: runId, cycleId: $"{runId}:{cycle}", walletFlowReference: walletFlowReference);
                continue;
            }
            if (!executionQuote.Value.Complete)
            {
                log.LogInformation(
                    "  {Idx} SKIP (insufficient ask depth): requested=${Requested:F2}, available=${Available:F2}",
                    idx, signal.PositionSizeUsd, executionQuote.Value.FilledValue);
                Con($"  {idx} -> {YELLOW}THIN BOOK{RESET}");
                PersistenceService.AppendEstimateEvaluation(market, estimate, signal,
                    config.MultiProvider ? "multi" : config.AiProvider,
                    "skip", "insufficient_book_depth", config.DataDir, kalshiReference, trackWatch: false,
                    runId: runId, cycleId: $"{runId}:{cycle}", walletFlowReference: walletFlowReference);
                continue;
            }

            var repriced = portfolio.RepriceSignal(signal, executionQuote.Value.Vwap,
                executionQuote.Value.WorstPrice, executionQuote.Value.AgeSeconds);
            if (repriced is null)
            {
                log.LogInformation("  {Idx} SKIP (edge disappeared at VWAP {Vwap:F3})",
                    idx, executionQuote.Value.Vwap);
                Con($"  {idx} -> edge disappeared at book VWAP");
                PersistenceService.AppendEstimateEvaluation(market, estimate, signal,
                    config.MultiProvider ? "multi" : config.AiProvider,
                    "skip", "edge_disappeared_at_vwap", config.DataDir, kalshiReference, trackWatch: false,
                    runId: runId, cycleId: $"{runId}:{cycle}", walletFlowReference: walletFlowReference);
                continue;
            }
            signal = repriced;

            // Risk check
            if (!portfolio.CheckRisk(signal))
            {
                log.LogInformation(
                    "  {Idx} SKIP (risk limit): {Side} {Question} ${Size:F2}",
                    idx, signal.Side, Truncate(market.Question, 40), signal.PositionSizeUsd);
                Con($"  {idx} -> {estimate.FairProbability:P0} {YELLOW}RISK BLOCKED{RESET}");
                PersistenceService.AppendEstimateEvaluation(market, estimate, signal,
                    config.MultiProvider ? "multi" : config.AiProvider,
                    "skip", "risk_blocked", config.DataDir, kalshiReference, trackWatch: false,
                    runId: runId, cycleId: $"{runId}:{cycle}", walletFlowReference: walletFlowReference);
                continue;
            }

            // Research judge: news-based veto before execution (feature request).
            var researchVerdict = await researchJudge.EvaluateAsync(
                market, signal.ExecutionPrice, estimate.FairProbability, signal.Side.ToString(), cts.Token);
            if (researchVerdict is not null)
            {
                log.LogInformation(
                    "  {Idx} RESEARCH {Verdict} ({Conf:P0}, news={N}): {Reason}",
                    idx, researchVerdict.Verdict, researchVerdict.Confidence,
                    researchVerdict.NewsCount, researchVerdict.Reason);
                Con($"  {idx} RESEARCH: {researchVerdict.Verdict} — {researchVerdict.Reason}");
                if (researchVerdict.Verdict == "DENY")
                {
                    PersistenceService.AppendEstimateEvaluation(market, estimate, signal,
                        config.MultiProvider ? "multi" : config.AiProvider,
                        "skip", "research_denied", config.DataDir, kalshiReference, trackWatch: false,
                        runId: runId, cycleId: $"{runId}:{cycle}", walletFlowReference: walletFlowReference);
                    notifier.NotifyBuyFail(signal.Market, signal, $"research judge DENY: {researchVerdict.Reason}");
                    continue;
                }
            }

            // Execute
            log.LogInformation(
                "  {Idx} >>> BUYING {Side} {Question} ${Size:F2} @ book VWAP {Exec:F3} (limit {Limit:F3})",
                idx, signal.Side, Truncate(market.Question, 50), signal.PositionSizeUsd,
                signal.ExecutionPrice, signal.LimitPrice);
            if (console_)
            {
                Con($"  {idx} -> {estimate.FairProbability:P0} edge={signal.Edge:P1}");
                Con($"  {idx} >>> BUY {signal.Side} ${signal.PositionSizeUsd:F2} @ VWAP {signal.ExecutionPrice:F3}...");
            }

            if (baselineGate.Blocked)
            {
                log.LogWarning("  {Idx} SKIP (baseline gate): {Reason}", idx, baselineGate.Reason);
                Con($"{RED}{idx} SKIP (baseline gate): no edge over random entry{RESET}");
                notifier.NotifyBuyFail(signal.Market, signal, $"blocked: baseline gate - {baselineGate.Reason}");
                continue;
            }

            if (liveTrader is { HasUncertainIntents: true } or { IsDegraded: true })
            {
                log.LogError("Skipping BUY — an earlier live order returned an unknown outcome; resolve pending-orders.json before continuing");
                Con($"{RED}BUY BLOCKED: unresolved live order intent; refusing to send new orders{RESET}");
                notifier.NotifyBuyFail(signal.Market, signal, "blocked: unresolved live order intent from a previous unknown-outcome POST");
                continue;
            }

            var trade = await trader.ExecuteAsync(signal, portfolio, cts.Token);
            if (trade is not null)
            {
                // After a BUY, only sync DOWN if CLOB shows less than expected.
                // Don't sync UP — CLOB balance lags behind unsettled trades and
                // would undo the portfolio's correct internal deduction, causing overspend.
                if (trader is LiveTrader lt)
                {
                    var bal = await lt.GetBalanceAsync(cts.Token);
                    if (bal is not null)
                    {
                        Con($"  USDC balance: ${bal.Value:F2}");
                        if (bal.Value < portfolio.Bankroll - 0.001)
                        {
                            portfolio.SyncBalance(bal.Value);
                            log.LogInformation("On-chain USDC after trade: ${Balance:F2} (synced down)", bal.Value);
                        }
                        else
                        {
                            log.LogDebug("On-chain USDC after trade: ${Balance:F2} (skipping upward sync — CLOB lag)", bal.Value);
                        }
                    }
                }

                PersistenceService.SaveSnapshot(portfolio.Snapshot(), config.DataDir);
                PersistenceService.AppendTrade(trade, config.DataDir);
                liveTrader?.ConfirmAppliedOrders(portfolio);
                tradesThisCycle++;
                notifier.NotifyTrade(trade, signal, portfolio);

                log.LogInformation(
                    "  {Idx} TRADE OK: {Side} {Question} ${Size:F2} @ {Price:F3} (edge={Edge:P1}, EV=${EV:F2})",
                    idx, trade.Side, Truncate(market.Question, 50), trade.SizeUsd, trade.Price,
                    signal.Edge, signal.ExpectedValue);

                Con($"  {idx} {GREEN}TRADE OK{RESET} (EV=${signal.ExpectedValue:F2})");
                PersistenceService.AppendEstimateEvaluation(market, estimate, signal,
                    config.MultiProvider ? "multi" : config.AiProvider,
                    "buy", "executed", config.DataDir, kalshiReference, trackWatch: false,
                    runId: runId, cycleId: $"{runId}:{cycle}", walletFlowReference: walletFlowReference);
            }
            else
            {
                log.LogWarning("  {Idx} TRADE FAILED: order execution error", idx);
                notifier.NotifyBuyFail(market, signal, "order execution error");
                Con($"  {idx} {RED}TRADE FAILED{RESET}");
                PersistenceService.AppendEstimateEvaluation(market, estimate, signal,
                    config.MultiProvider ? "multi" : config.AiProvider,
                    "skip", "execution_failed", config.DataDir, kalshiReference, trackWatch: false,
                    runId: runId, cycleId: $"{runId}:{cycle}", walletFlowReference: walletFlowReference);
            }
        }

        PersistenceService.TrackResolutions(evaluatedMarkets, config.DataDir);
        } // end else (scan block)

        // Cycle summary
        log.LogInformation(
            "Cycle {Cycle}: {Trades} trades | Bankroll: ${Bankroll:F2} | Positions: {Positions} | " +
            "Exposure: ${Exposure:F2} | API today: ${DailyApiCost:F4} | API total: ${TotalApiCost:F4} | " +
            "Realized PnL: ${PnL:+0.00;-0.00} | Duration: {DurationMs}ms",
            cycle, tradesThisCycle, portfolio.Bankroll, portfolio.Positions.Count,
            portfolio.TotalExposure(), portfolio.DailyApiCost, portfolio.TotalApiCost, portfolio.TotalRealizedPnl,
            cycleStarted.ElapsedMilliseconds);

        if (console_)
        {
            var pvSummary = portfolio.Equity();
            Console.WriteLine($"\n[{Ts()}] SUMMARY: {tradesThisCycle} trades this cycle");
            Console.WriteLine($"  Portfolio: ${pvSummary:F2} | Bankroll: ${portfolio.Bankroll:F2} | Exposure: ${portfolio.TotalExposure():F2}");
            Console.WriteLine($"  Positions: {portfolio.Positions.Count} | API today: ${portfolio.DailyApiCost:F4} | total: ${portfolio.TotalApiCost:F4} | PnL: ${portfolio.TotalRealizedPnl:+0.00;-0.00}");
        }

        PersistenceService.SaveSnapshot(portfolio.Snapshot(), config.DataDir);

        if (runOnce)
        {
            log.LogInformation("Run-once complete — stopping after cycle {Cycle}", cycle);
            Con("ONCE: completed one cycle, stopping");
            break;
        }
    }
    catch (TradingBlockedException ex)
    {
        fatalExitCode = 3;
        log.LogCritical(ex, "Emergency stop after first definitive CLOB HTTP 403");
        Con($"{RED}EMERGENCY STOP: {ex.Message}{RESET}");
        notifier.NotifyError(cycle, ex);
        break;
    }
    catch (OperationCanceledException) when (cts.Token.IsCancellationRequested)
    {
        break;
    }
    catch (OperationCanceledException oce)
    {
        log.LogWarning(oce, "Cycle {Cycle} cancelled (network timeout?) — continuing", cycle);
        Con($"{RED}TIMEOUT: {oce.Message} — retrying next cycle{RESET}");
    }
    catch (Exception ex)
    {
        log.LogError(ex, "Cycle {Cycle} error", cycle);
        Con($"{RED}ERROR: {ex.Message}{RESET}");
        notifier.NotifyError(cycle, ex);
    }

    // Sleep in 1-second ticks for responsive shutdown
    if (!cts.Token.IsCancellationRequested)
    {
        log.LogInformation("Next scan in {Interval} min", config.ScanIntervalMinutes);
        Con($"WAIT: sleeping {config.ScanIntervalMinutes} min...");
        for (var i = 0; i < config.ScanIntervalMinutes * 60; i++)
        {
            if (cts.Token.IsCancellationRequested) break;
            try { await Task.Delay(1000, cts.Token); } catch (OperationCanceledException) { break; }
        }
    }
}

// ── Final save ──────────────────────────────────────────────────

PersistenceService.SaveSnapshot(portfolio.Snapshot(), config.DataDir);
notifier.NotifyStopped(portfolio);
log.LogInformation(
    "Bot stopped | Final bankroll: ${Bankroll:F2} | Total trades: {Trades} | " +
    "Total API cost: ${ApiCost:F4} | Realized PnL: ${PnL:+0.00;-0.00}",
    portfolio.Bankroll, portfolio.TotalTrades, portfolio.TotalApiCost, portfolio.TotalRealizedPnl);

if (console_)
{
    var pv = portfolio.Equity();
    Console.WriteLine($"\n{new string('=', 60)}");
    Console.WriteLine($"[{Ts()}] BOT STOPPED");
    Console.WriteLine($"  Final portfolio: ${pv:F2} | Bankroll: ${portfolio.Bankroll:F2}");
    Console.WriteLine($"  Total trades: {portfolio.TotalTrades} | API cost: ${portfolio.TotalApiCost:F4}");
    Console.WriteLine($"  Realized PnL: ${portfolio.TotalRealizedPnl:+0.00;-0.00}");
    Console.WriteLine(new string('=', 60));
}

return fatalExitCode;

static string Truncate(string s, int maxLen) => s.Length <= maxLen ? s : s[..maxLen] + "...";

static double EffectiveKellyFraction(BotConfig config) =>
    config.LiveTrading && !config.AllowUnsafeRisk ? Math.Min(config.KellyFraction, 0.50) : config.KellyFraction;

static double EffectiveMinEdgePct(BotConfig config) =>
    Math.Max(config.MinEdge, 2.0 * ClobApiClient.FeeRate + 0.005);

static double EffectiveMaxPositionPct(BotConfig config) =>
    config.LiveTrading && !config.AllowUnsafeRisk ? Math.Min(config.MaxPositionPct, 0.15) : config.MaxPositionPct;

static double EffectiveMaxExposurePct(BotConfig config) =>
    config.LiveTrading && !config.AllowUnsafeRisk ? Math.Min(config.MaxTotalExposurePct, 0.90) : config.MaxTotalExposurePct;

static double EffectiveDailyStopLossPct(BotConfig config) =>
    config.LiveTrading && !config.AllowUnsafeRisk ? Math.Min(config.DailyStopLossPct, 0.25) : config.DailyStopLossPct;

static double EffectiveMaxDrawdownPct(BotConfig config) =>
    config.LiveTrading && !config.AllowUnsafeRisk ? Math.Min(config.MaxDrawdownPct, 0.60) : config.MaxDrawdownPct;

static (double YesEdge, double NoEdge) CalculateNetEdges(MarketInfo market, double fairProbability, double entryBuffer)
{
    var yesExecutionPrice = Math.Min(market.OutcomeYesPrice + entryBuffer, 0.99);
    var noExecutionPrice = Math.Min(market.OutcomeNoPrice + entryBuffer, 0.99);
    return (
        fairProbability - yesExecutionPrice,
        (1.0 - fairProbability) - noExecutionPrice
    );
}

static MarketInfo BuildReviewMarket(Position pos)
{
    var yesPrice = pos.Side == Side.YES ? pos.CurrentPrice : 1.0 - pos.CurrentPrice;
    var noPrice = pos.Side == Side.NO ? pos.CurrentPrice : 1.0 - pos.CurrentPrice;
    yesPrice = Math.Clamp(yesPrice, 0.01, 0.99);
    noPrice = Math.Clamp(noPrice, 0.01, 0.99);

    return new MarketInfo
    {
        ConditionId = pos.ConditionId,
        Question = pos.Question,
        Slug = "",
        OutcomeYesPrice = yesPrice,
        OutcomeNoPrice = noPrice,
        TokenIdYes = pos.Side == Side.YES ? pos.TokenId : "",
        TokenIdNo = pos.Side == Side.NO ? pos.TokenId : "",
        Liquidity = 0,
        Volume = 0,
        Volume24Hr = 0,
        BestBid = 0,
        BestAsk = 0,
        Spread = 0,
        Category = pos.Category,
        EventTitle = string.IsNullOrWhiteSpace(pos.EventTitle) ? pos.Question : pos.EventTitle,
        Description = "Position review re-estimate before stop-loss exit.",
    };
}

// Single source of truth for the release version printed at startup; bump together with the git tag.
internal static class Banner
{
    public static string ShortAddr(string? addr) =>
        string.IsNullOrEmpty(addr) || addr.Length < 12 ? addr ?? "" : addr[..8] + "…" + addr[^6..];
}

internal static class AppVersion
{
    public const string BotVersion = "1.11.22";
}
