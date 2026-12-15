using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PolymarketBot.Services;

/// <summary>
/// Baseline gate: does the bot beat a random entry of the same month and the same
/// holding time? The journal is a list of survivors — anyone can find a rule that
/// fitted it. A real edge has to survive that comparison, so when the closed trades
/// over the window are no better than random entries on the same price path, new
/// live entries are blocked instead of being repeated.
/// </summary>
public sealed class BaselineGate
{
    public const int PriceHistoryRetentionDays = 45;

    public sealed record Trip(
        string ConditionId, string Side, double EntryTs, double HoldSeconds, double EntryPrice,
        double ExitPrice, double Shares, double SizeUsd, double ExitTs);

    private readonly string _dataDir;
    private readonly ILogger _log;
    private readonly int _minTrips;
    private readonly double _windowDays;

    public BaselineGate(string dataDir, ILogger<BaselineGate> log, int minTrips = 18, double windowDays = 30.0)
    {
        _dataDir = dataDir;
        _log = log;
        _minTrips = Math.Max(1, minTrips);
        _windowDays = Math.Max(1.0, windowDays);
    }

    public bool Blocked { get; private set; }

    /// <summary>Minimum closed trips the gate needs before it will judge an edge.</summary>
    public int MinTrips => _minTrips;
    public string Reason { get; private set; } = "";

    public void RecordPrice(string conditionId, double yesPrice, double nowSeconds)
    {
        if (string.IsNullOrEmpty(conditionId) || yesPrice <= 0 || yesPrice >= 1) return;
        try
        {
            Directory.CreateDirectory(_dataDir);
            var record = new { ts = nowSeconds, cid = conditionId, yes = yesPrice };
            File.AppendAllText(Path.Combine(_dataDir, "price-history.jsonl"),
                JsonSerializer.Serialize(record) + Environment.NewLine);
        }
        catch (Exception ex) { _log.LogDebug("Price history not written: {Err}", ex.Message); }
    }

    /// <summary>
    /// Record one observed price per scanned market. Call this BEFORE any estimate or
    /// eligibility gate: a closed trip needs a price path even when its market's estimate
    /// was rejected, its position is already held, or the cycle could not afford it.
    /// </summary>
    public void RecordScan(IEnumerable<(string ConditionId, double YesPrice)> markets, double nowSeconds)
    {
        foreach (var (conditionId, yesPrice) in markets)
            RecordPrice(conditionId, yesPrice, nowSeconds);
    }

    public void Evaluate(double nowSeconds, double roundTripFeeRate = 0)
    {
        try
        {
            var trips = LoadTrips(nowSeconds);
            var history = LoadHistory(nowSeconds);
            var stats = Analyse(trips, history, roundTripFeeRate);
            if (trips.Count < _minTrips)
            {
                Blocked = false;
                Reason = $"only {trips.Count} closed trades in {_windowDays:F0}d (need {_minTrips})";
                _log.LogInformation("Baseline gate: {Reason}", Reason);
                return;
            }

            // Too few priced trips cannot prove an edge over a random entry, and a sample
            // that cannot be compared must not unlock live entries.
            if (stats.Count < _minTrips)
            {
                Blocked = true;
                Reason = $"only {stats.Count} of {trips.Count} closed trades have a price path (need {_minTrips}) - cannot prove an edge over random entry";
                _log.LogWarning("BASELINE GATE: {Reason}; new live entries blocked", Reason);
                return;
            }

            Blocked = ShouldBlock(stats, out var rule);
            Reason = string.Create(CultureInfo.InvariantCulture,
                $"bot {stats.BotMean:+0.000;-0.000} vs random {stats.RandomMean:+0.000;-0.000} USD/trade, paired {stats.PairedDiff:+0.000;-0.000} vs fee ${stats.MeanFeeUsd:0.000} over {stats.Count} paired trips, t {stats.TStat:0.00} (need {MinPairedT:0.0}), sub-periods [{string.Join(", ", stats.SubPeriodMeans.Select(m => m.ToString("+0.000;-0.000", CultureInfo.InvariantCulture)))}]");
            if (Blocked)
                _log.LogWarning("BASELINE GATE: no proven edge over random entry - {Rule}; {Reason}; new live entries blocked", rule, Reason);
            else
                // Say what the relaxed gate actually checked: a positive paired edge,
                // not a fee-clearing or statistically significant one.
                _log.LogInformation("Baseline gate: positive paired edge, thresholds relaxed - {Reason}", Reason);
        }
        catch (Exception ex)
        {
            Blocked = false;
            Reason = $"gate failed open: {ex.Message}";
            _log.LogWarning("Baseline gate error, continuing: {Err}", ex.Message);
        }
    }

    /// <summary>
    /// Paired t-stat the journal must reach before entries unlock. Relaxed to 0 on
    /// 2026-12-13 by an explicit owner decision: the gate now only refuses a
    /// negative paired mean, so it no longer asks for statistical significance.
    /// </summary>
    public const double MinPairedT = 0.0;

    /// <summary>Contiguous time buckets the paired trips are split into.</summary>
    public const int SubPeriods = 3;

    /// <summary>Fewest paired trips a sub-period needs before its sign means anything.</summary>
    public const int MinTripsPerSubPeriod = 3;

    public sealed record EdgeStats(
        double BotMean,
        double RandomMean,
        int Count,
        double PairedDiff,
        double MeanFeeUsd,
        double TStat,
        IReadOnlyList<double> SubPeriodMeans,
        int SmallestSubPeriod);

    /// <summary>
    /// Relaxed on 2026-12-13 by an explicit owner decision: the paired edge must be
    /// positive but need not clear the round-trip taker fee, the t-stat floor is zero,
    /// and the sign may flip in a minority of sub-periods. The gate now refuses only
    /// an edge that is negative overall or negative in most of the sample.
    /// </summary>
    public static bool ShouldBlock(EdgeStats stats, out string reason)
    {
        if (stats.Count < MinTripsPerSubPeriod * SubPeriods)
        {
            reason = $"only {stats.Count} paired trips (need {MinTripsPerSubPeriod * SubPeriods} across {SubPeriods} sub-periods)";
            return true;
        }
        if (stats.PairedDiff <= 1e-9)
        {
            reason = string.Create(CultureInfo.InvariantCulture,
                $"paired {stats.PairedDiff:+0.000;-0.000} USD/trip is not positive (fee ${stats.MeanFeeUsd:0.000} no longer applies)");
            return true;
        }
        if (stats.TStat < MinPairedT - 1e-9)
        {
            reason = string.Create(CultureInfo.InvariantCulture,
                $"paired t-stat {stats.TStat:0.00} over {stats.Count} trips (need {MinPairedT:0.0})");
            return true;
        }
        if (stats.SubPeriodMeans.Count < SubPeriods)
        {
            reason = $"only {stats.SubPeriodMeans.Count} sub-periods could be measured (need {SubPeriods})";
            return true;
        }
        if (stats.SmallestSubPeriod < MinTripsPerSubPeriod)
        {
            reason = $"a sub-period holds only {stats.SmallestSubPeriod} trips (need {MinTripsPerSubPeriod})";
            return true;
        }
        var weakest = stats.SubPeriodMeans.Min();
        if (weakest <= 0 && stats.SubPeriodMeans.All(mean => mean <= 0))
        {
            reason = string.Create(CultureInfo.InvariantCulture,
                $"every sub-period mean is negative (worst {weakest:+0.000;-0.000} USD/trip); a single negative third no longer blocks");
            return true;
        }
        reason = "";
        return false;
    }

    /// <summary>Sample t-stat of the paired differences; a zero spread counts as proof only when positive.</summary>
    public static double TStat(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return 0;
        var mean = values.Average();
        if (values.Count == 1) return mean > 0 ? double.PositiveInfinity : 0;
        var variance = values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1);
        var sd = Math.Sqrt(variance);
        if (sd <= 1e-12) return mean > 0 ? double.PositiveInfinity : 0;
        return mean / (sd / Math.Sqrt(values.Count));
    }

    /// <summary>Mean of each contiguous time bucket, oldest first; remainder goes to the later buckets.</summary>
    public static List<double> SubPeriodAverages(IReadOnlyList<double> timeOrdered)
    {
        var means = new List<double>();
        var n = timeOrdered.Count;
        for (var k = 0; k < SubPeriods; k++)
        {
            var start = k * n / SubPeriods;
            var end = (k + 1) * n / SubPeriods;
            if (end <= start) continue;
            var sum = 0.0;
            for (var i = start; i < end; i++) sum += timeOrdered[i];
            means.Add(sum / (end - start));
        }
        return means;
    }

    private List<Trip> LoadTrips(double nowSeconds)
    {
        var path = Path.Combine(_dataDir, "trades.jsonl");
        var trips = new List<Trip>();
        if (!File.Exists(path)) return trips;
        var open = new Dictionary<(string Cid, string Side), (double Ts, double Price, double Shares, double Size)>();
        var cutoff = nowSeconds - _windowDays * 86400.0;
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonElement row;
            try { row = JsonDocument.Parse(line).RootElement; }
            catch { continue; }
            var cid = Str(row, "condition_id");
            var side = Str(row, "side");
            if (cid.Length == 0 || side.Length == 0) continue;
            var action = Str(row, "action");
            var price = Num(row, "price");
            var shares = Num(row, "shares");
            var size = Num(row, "size_usd");
            var ts = Num(row, "timestamp");
            var key = (cid, side);
            if (action == "BUY")
            {
                open[key] = (ts, price, shares, size);
            }
            else if (open.Remove(key, out var entry) && ts >= cutoff)
            {
                // Prices in the journal are the price of the side held, so the PnL of a
                // NO position is (exit - entry) x shares, exactly like a YES one.
                trips.Add(new Trip(cid, side, entry.Ts, ts - entry.Ts, entry.Price, price,
                    Math.Min(entry.Shares, shares), entry.Size, ts));
            }
        }
        return trips;
    }

    private Dictionary<string, List<(double Ts, double Price)>> LoadHistory(double nowSeconds)
    {
        var path = Path.Combine(_dataDir, "price-history.jsonl");
        var history = new Dictionary<string, List<(double Ts, double Price)>>();
        if (!File.Exists(path)) return history;
        var cutoff = nowSeconds - (PriceHistoryRetentionDays + 40) * 86400.0;
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonElement row;
            try { row = JsonDocument.Parse(line).RootElement; }
            catch { continue; }
            var cid = Str(row, "cid");
            var ts = Num(row, "ts");
            var yes = Num(row, "yes");
            if (cid.Length == 0 || ts < cutoff) continue;
            if (!history.TryGetValue(cid, out var list)) history[cid] = list = new();
            list.Add((ts, yes));
        }
        foreach (var list in history.Values) list.Sort((a, b) => a.Ts.CompareTo(b.Ts));
        return history;
    }

    /// <summary>
    /// Mean PnL per trade of the bot vs a random entry on the same price path with
    /// the same holding time, inside the same calendar month. Kept as a five-tuple
    /// for callers that only need the means; the full statistics come from Analyse.
    /// </summary>
    public static (double BotMean, double RandomMean, int Count, double PairedDiff, double MeanFeeUsd) Compare(
        IReadOnlyList<Trip> trips,
        IReadOnlyDictionary<string, List<(double Ts, double Price)>> history,
        double roundTripFeeRate = 0,
        int samples = 10, int seed = 7)
    {
        var stats = Analyse(trips, history, roundTripFeeRate, samples, seed);
        return (stats.BotMean, stats.RandomMean, stats.Count, stats.PairedDiff, stats.MeanFeeUsd);
    }

    /// <summary>
    /// Same paired comparison, plus the statistics the gate now judges on: the paired
    /// t-stat and the mean of each contiguous time bucket of the paired differences,
    /// oldest first. Pure and deterministic for a given seed.
    /// </summary>
    public static EdgeStats Analyse(
        IReadOnlyList<Trip> trips,
        IReadOnlyDictionary<string, List<(double Ts, double Price)>> history,
        double roundTripFeeRate = 0,
        int samples = 10, int seed = 7)
    {
        var none = new EdgeStats(0, 0, 0, 0, 0, 0, Array.Empty<double>(), 0);
        if (trips.Count == 0) return none;
        var rng = new Random(seed);
        var bot = new List<double>();
        var random = new List<double>();
        var fees = new List<double>();
        var closedAt = new List<double>();
        foreach (var trip in trips)
        {
            if (!history.TryGetValue(trip.ConditionId, out var path) || path.Count < 2) continue;
            var month = DateTimeOffset.FromUnixTimeSeconds((long)trip.EntryTs);
            var monthStart = new DateTimeOffset(month.Year, month.Month, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            var monthEnd = new DateTimeOffset(month.Year, month.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1).ToUnixTimeSeconds();
            var picks = new List<double>();
            for (var i = 0; i < samples; i++)
            {
                var start = monthStart + rng.NextDouble() * (monthEnd - monthStart);
                var exit = start + trip.HoldSeconds;
                // A fill lands after a delay, not at the quoted instant.
                var pIn = PriceAt(path, start + FeeCurve.FillDelaySeconds);
                var pOut = PriceAt(path, exit + FeeCurve.FillDelaySeconds);
                if (pIn is null || pOut is null) continue;
                picks.Add(pOut.Value - pIn.Value);
            }
            if (picks.Count == 0) continue;
            // The recorded path is the YES price, while the journal prices the side held.
            // A NO trip gains when YES falls, so the random move is flipped for NO before
            // the two are averaged together; only the same trips enter both means.
            var sign = string.Equals(trip.Side, "NO", StringComparison.OrdinalIgnoreCase) ? -1.0 : 1.0;
            bot.Add((trip.ExitPrice - trip.EntryPrice) * trip.Shares);
            random.Add(sign * picks.Average() * trip.Shares);
            // Polymarket charges shares * rate * p * (1 - p) per leg, so the fee is
            // priced at each fill, not on the notional.
            fees.Add(FeeCurve.RoundTrip(trip.Shares, trip.EntryPrice, trip.ExitPrice, roundTripFeeRate));
            closedAt.Add(trip.ExitTs);
        }
        if (bot.Count == 0) return none;
        var order = Enumerable.Range(0, bot.Count).OrderBy(i => closedAt[i]).ToArray();
        var pairedInTime = new List<double>(bot.Count);
        foreach (var i in order) pairedInTime.Add(bot[i] - random[i]);
        var means = SubPeriodAverages(pairedInTime);
        var smallest = int.MaxValue;
        for (var k = 0; k < SubPeriods; k++)
        {
            var start = k * bot.Count / SubPeriods;
            var end = (k + 1) * bot.Count / SubPeriods;
            if (end > start) smallest = Math.Min(smallest, end - start);
        }
        return new EdgeStats(
            bot.Average(),
            random.Average(),
            bot.Count,
            pairedInTime.Average(),
            fees.Average(),
            TStat(pairedInTime),
            means,
            smallest == int.MaxValue ? 0 : smallest);
    }

    private static double? PriceAt(List<(double Ts, double Price)> path, double ts)
    {
        var lo = 0;
        var hi = path.Count - 1;
        double? best = null;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (path[mid].Ts <= ts) { best = path[mid].Price; lo = mid + 1; }
            else hi = mid - 1;
        }
        return best;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
}
