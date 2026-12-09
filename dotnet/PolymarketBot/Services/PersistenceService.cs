using System.Text.Json;
using System.Text.Json.Serialization;
using PolymarketBot.Models;

namespace PolymarketBot.Services;

public static class PersistenceService
{
    private const string PortfolioFile = "portfolio.json";
    private const string TradesFile = "trades.jsonl";
    private const string EstimatesFile = "estimates.jsonl";
    private const string ResolutionWatchlistFile = "resolution-watchlist.json";
    private const string HeldChecksFile = "held-resolution-checks.json";
    private const string SettlementsFile = "settlements.jsonl";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private static readonly JsonSerializerOptions JsonLineOpts = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public static void SaveSnapshot(PortfolioSnapshot snapshot, string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, PortfolioFile);
        var tmp = path + ".tmp";
        var json = JsonSerializer.Serialize(snapshot, JsonOpts);
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    public static PortfolioSnapshot? LoadSnapshot(string dataDir)
    {
        var path = Path.Combine(dataDir, PortfolioFile);
        if (!File.Exists(path)) return null;

        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<PortfolioSnapshot>(json, JsonOpts);
    }

    public static void AppendTrade(Trade trade, string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, TradesFile);
        var line = JsonSerializer.Serialize(trade, JsonLineOpts);
        File.AppendAllText(path, line + Environment.NewLine);
    }

    public static void AppendEstimateEvaluation(
        MarketInfo market,
        Estimate estimate,
        Signal? signal,
        string provider,
        string decision,
        string reason,
        string dataDir,
        object? kalshiReference = null,
        bool trackWatch = true,
        string runId = "",
        string cycleId = "",
        object? walletFlowReference = null)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, EstimatesFile);
        var now = DateTimeOffset.UtcNow;
        var record = new
        {
            JournalSchemaVersion = 2,
            RecordType = "evaluation",
            Implementation = "dotnet",
            RunId = runId,
            CycleId = cycleId,
            Timestamp = now.ToUnixTimeMilliseconds() / 1000.0,
            ConditionId = market.ConditionId,
            market.Question,
            market.Category,
            market.EventTitle,
            Provider = provider,
            FairProbability = estimate.FairProbability,
            RawEstimates = estimate.RawEstimates,
            estimate.Confidence,
            estimate.ApiCostUsd,
            estimate.DurationSeconds,
            estimate.ProviderEstimates,
            estimate.ProviderModels,
            estimate.ReasoningSummary,
            estimate.InputTokensUsed,
            estimate.OutputTokensUsed,
            estimate.PromptVersion,
            estimate.PromptSha256,
            MarketYesPrice = market.OutcomeYesPrice,
            MarketNoPrice = market.OutcomeNoPrice,
            market.Liquidity,
            market.Volume,
            Volume_24hr = market.Volume24Hr,
            market.BestBid,
            market.BestAsk,
            market.Spread,
            market.EndDate,
            TimeToResolutionHours = HoursUntil(market.EndDate, now),
            Side = signal?.Side.ToString() ?? "",
            ExecutionVwap = signal?.ExecutionPrice ?? 0,
            LimitPrice = signal?.LimitPrice ?? 0,
            QuoteAgeSeconds = signal?.QuoteAgeSeconds ?? 0,
            Edge = signal?.Edge ?? 0,
            PositionSizeUsd = signal?.PositionSizeUsd ?? 0,
            Decision = decision,
            Reason = reason,
            Kalshi = kalshiReference,
            WalletFlow = walletFlowReference,
        };
        File.AppendAllText(path, JsonSerializer.Serialize(record, JsonLineOpts) + Environment.NewLine);
        if (trackWatch) TrackResolution(market, dataDir);
    }

    private static double? HoursUntil(string endDate, DateTimeOffset now)
    {
        if (!DateTimeOffset.TryParse(endDate, out var end)) return null;
        return Math.Max(0, (end - now).TotalHours);
    }

    public static void AppendEstimateResolution(
        string conditionId, double actualOutcome, string dataDir, bool removeWatch = true)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, EstimatesFile);
        var record = new
        {
            RecordType = "resolution",
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            ConditionId = conditionId,
            ActualOutcome = actualOutcome,
        };
        File.AppendAllText(path, JsonSerializer.Serialize(record, JsonLineOpts) + Environment.NewLine);
        if (removeWatch) RemoveResolutionWatch(conditionId, dataDir);
    }

    public static List<string> GetResolutionCandidates(string dataDir, int limit)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        return LoadResolutionWatchlist(dataDir).Values
            .Where(item => item.NextCheckAt <= now)
            .OrderBy(item => item.NextCheckAt)
            .Take(Math.Max(0, limit))
            .Select(item => item.ConditionId)
            .ToList();
    }

    public static void DeferResolutionCheck(string conditionId, string dataDir, double hours)
        => UpdateResolutionWatchlist([conditionId], [], dataDir, hours);

    public static void UpdateResolutionWatchlist(
        IEnumerable<string> deferIds, IEnumerable<string> removeIds, string dataDir, double hours)
    {
        var watch = LoadResolutionWatchlist(dataDir);
        var changed = false;
        var nextCheck = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 + Math.Max(.1, hours) * 3600;
        foreach (var conditionId in deferIds)
        {
            if (!watch.TryGetValue(conditionId, out var item)) continue;
            item.NextCheckAt = nextCheck;
            changed = true;
        }
        foreach (var conditionId in removeIds)
            changed = watch.Remove(conditionId) || changed;
        if (changed) SaveResolutionWatchlist(watch, dataDir);
    }

    /// <summary>
    /// Held positions get the same defer-and-retry discipline as the evaluation
    /// watchlist. A near-zero-priced position can sit unresolved for weeks, and
    /// re-asking the exchange for every such position on every cycle spends a
    /// request per position per cycle for nothing. Only entries whose next check
    /// is due come back, oldest request first and capped, so a book larger than
    /// the cap still checks every position over successive cycles.
    /// </summary>
    public static List<string> GetDueHeldResolutionChecks(
        IEnumerable<string> conditionIds, string dataDir, int limit)
    {
        var state = LoadHeldChecks(dataDir);
        var now = NowSec();
        return conditionIds
            .Distinct()
            .Select(id => (Id: id, Next: state.TryGetValue(id, out var item) ? item.NextCheckAt : 0.0))
            .Where(entry => entry.Next <= now)
            .OrderBy(entry => entry.Next)
            .ThenBy(entry => entry.Id, StringComparer.Ordinal)
            .Take(Math.Max(0, limit))
            .Select(entry => entry.Id)
            .ToList();
    }

    /// <summary>Push a held position's next resolution check out by <paramref name="minutes"/>.</summary>
    public static void DeferHeldResolutionCheck(string conditionId, string dataDir, double minutes)
    {
        var state = LoadHeldChecks(dataDir);
        var attempts = state.TryGetValue(conditionId, out var item) ? item.Attempts + 1 : 1;
        state[conditionId] = new HeldCheckItem
        {
            ConditionId = conditionId,
            Attempts = attempts,
            NextCheckAt = NowSec() + Math.Max(.1, minutes) * 60,
        };
        SaveHeldChecks(state, dataDir);
    }

    /// <summary>Drop a held position's check state once the market resolved.</summary>
    public static void ClearHeldResolutionCheck(string conditionId, string dataDir)
    {
        var state = LoadHeldChecks(dataDir);
        if (state.Remove(conditionId)) SaveHeldChecks(state, dataDir);
    }

    /// <summary>
    /// Append one settlement to the immutable ledger. The row carries both the
    /// numbers that were credited and the exchange payload they came from.
    /// </summary>
    public static void AppendSettlement(SettlementRecord settlement, string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, SettlementsFile);
        File.AppendAllText(path, JsonSerializer.Serialize(settlement, JsonLineOpts) + Environment.NewLine);
    }

    private static Dictionary<string, HeldCheckItem> LoadHeldChecks(string dataDir)
    {
        var path = Path.Combine(dataDir, HeldChecksFile);
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, HeldCheckItem>>(File.ReadAllText(path), JsonOpts) ?? []
                : [];
        }
        catch (Exception) { return []; }
    }

    private static void SaveHeldChecks(Dictionary<string, HeldCheckItem> state, string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, HeldChecksFile);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOpts));
        File.Move(tmp, path, true);
    }

    private static double NowSec() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private sealed class HeldCheckItem
    {
        public string ConditionId { get; init; } = "";
        public int Attempts { get; set; }
        public double NextCheckAt { get; set; }
    }

    private static void TrackResolution(MarketInfo market, string dataDir)
        => TrackResolutions([market], dataDir);

    public static void TrackResolutions(IEnumerable<MarketInfo> markets, string dataDir)
    {
        var watch = LoadResolutionWatchlist(dataDir);
        var changed = false;
        foreach (var market in markets)
        {
            if (watch.ContainsKey(market.ConditionId)) continue;
            var nextCheck = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            if (DateTimeOffset.TryParse(market.EndDate, out var end))
                nextCheck = Math.Max(nextCheck, end.ToUnixTimeMilliseconds() / 1000.0);
            watch[market.ConditionId] = new ResolutionWatchItem
            {
                ConditionId = market.ConditionId,
                Question = market.Question,
                EndDate = market.EndDate,
                NextCheckAt = nextCheck,
            };
            changed = true;
        }
        if (changed) SaveResolutionWatchlist(watch, dataDir);
    }

    private static void RemoveResolutionWatch(string conditionId, string dataDir)
        => UpdateResolutionWatchlist([], [conditionId], dataDir, 0);

    private static Dictionary<string, ResolutionWatchItem> LoadResolutionWatchlist(string dataDir)
    {
        var path = Path.Combine(dataDir, ResolutionWatchlistFile);
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, ResolutionWatchItem>>(File.ReadAllText(path), JsonOpts) ?? []
                : [];
        }
        catch (Exception) { return []; }
    }

    private static void SaveResolutionWatchlist(Dictionary<string, ResolutionWatchItem> watch, string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, ResolutionWatchlistFile);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(watch, JsonOpts));
        File.Move(tmp, path, true);
    }

    private sealed class ResolutionWatchItem
    {
        public string ConditionId { get; init; } = "";
        public string Question { get; init; } = "";
        public string EndDate { get; init; } = "";
        public double NextCheckAt { get; set; }
    }
}
