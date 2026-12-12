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

    public BaselineGate(string dataDir, ILogger<BaselineGate> log, int minTrips = 20, double windowDays = 30.0)
    {
        _dataDir = dataDir;
        _log = log;
        _minTrips = Math.Max(1, minTrips);
        _windowDays = Math.Max(1.0, windowDays);
    }

    public bool Blocked { get; private set; }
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

    public void Evaluate(double nowSeconds, double roundTripFeeRate = 0)
    {
        try
        {
            var trips = LoadTrips(nowSeconds);
            var history = LoadHistory(nowSeconds);
            var (botMean, randomMean, pairedCount, pairedDiff, meanFeeUsd) = Compare(trips, history, roundTripFeeRate);
            if (trips.Count < _minTrips)
            {
                Blocked = false;
                Reason = $"only {trips.Count} closed trades in {_windowDays:F0}d (need {_minTrips})";
                _log.LogInformation("Baseline gate: {Reason}", Reason);
                return;
            }

            // Too few priced trips cannot prove an edge over a random entry, and a sample
            // that cannot be compared must not unlock live entries.
            if (pairedCount < _minTrips)
            {
                Blocked = true;
                Reason = $"only {pairedCount} of {trips.Count} closed trades have a price path (need {_minTrips}) - cannot prove an edge over random entry";
                _log.LogWarning("BASELINE GATE: {Reason}; new live entries blocked", Reason);
                return;
            }

            Blocked = ShouldBlock(botMean, pairedDiff, meanFeeUsd);
            Reason = string.Create(CultureInfo.InvariantCulture,
                $"bot {botMean:+0.000;-0.000} vs random {randomMean:+0.000;-0.000} USD/trade, paired {pairedDiff:+0.000;-0.000} vs fee ${meanFeeUsd:0.00} over {pairedCount} paired trips");
            if (Blocked)
                _log.LogWarning("BASELINE GATE: no net edge over random entry — {Reason}; new live entries blocked", Reason);
            else
                _log.LogInformation("Baseline gate: net edge over random entry after fees — {Reason}", Reason);
        }
        catch (Exception ex)
        {
            Blocked = false;
            Reason = $"gate failed open: {ex.Message}";
            _log.LogWarning("Baseline gate error, continuing: {Err}", ex.Message);
        }
    }

    /// <summary>
    /// A trip is only worth repeating when it beat a random entry on the SAME price path
    /// (paired, side-corrected) and its mean PnL still clears the round-trip taker fee.
    /// </summary>
    public static bool ShouldBlock(double botMean, double pairedDiff, double meanFeeUsd) =>
        pairedDiff <= 0 || botMean <= meanFeeUsd + 1e-9;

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
    /// the same holding time, inside the same calendar month. Pure and deterministic
    /// for a given seed, so the self-test can pin it.
    /// </summary>
    public static (double BotMean, double RandomMean, int Count, double PairedDiff, double MeanFeeUsd) Compare(
        IReadOnlyList<Trip> trips,
        IReadOnlyDictionary<string, List<(double Ts, double Price)>> history,
        double roundTripFeeRate = 0,
        int samples = 10, int seed = 7)
    {
        if (trips.Count == 0) return (0, 0, 0, 0, 0);
        var rng = new Random(seed);
        var bot = new List<double>();
        var random = new List<double>();
        var fees = new List<double>();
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
                var pIn = PriceAt(path, start);
                var pOut = PriceAt(path, exit);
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
            fees.Add(roundTripFeeRate * trip.SizeUsd);
        }
        if (bot.Count == 0) return (0, 0, 0, 0, 0);
        var paired = new List<double>(bot.Count);
        for (var i = 0; i < bot.Count; i++) paired.Add(bot[i] - random[i]);
        return (bot.Average(), random.Average(), bot.Count, paired.Average(), fees.Average());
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
