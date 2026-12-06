using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PolymarketBot.Services;

public readonly record struct ProviderCalibrationStats(int Count, double SquaredError);

public static class CalibrationWeights
{
    public static Dictionary<string, ProviderCalibrationStats> Load(
        string path, double holdoutFraction = 0.2, ILogger? log = null)
    {
        if (!File.Exists(path)) return [];
        var outcomes = new Dictionary<string, double>();
        var rows = new List<(double Ts, string Cid, Dictionary<string, double> Estimates)>();
        foreach (var line in File.ReadLines(path))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var cid = Text(root, "condition_id");
                if (Text(root, "record_type") == "resolution" &&
                    root.TryGetProperty("actual_outcome", out var actual))
                {
                    outcomes[cid] = actual.GetDouble();
                    continue;
                }
                if (Text(root, "record_type", "evaluation") != "evaluation" ||
                    !root.TryGetProperty("provider_estimates", out var providers) ||
                    providers.ValueKind != JsonValueKind.Object) continue;
                var ts = root.TryGetProperty("timestamp", out var t) && t.ValueKind == JsonValueKind.Number
                    ? t.GetDouble() : 0;
                var estimates = new Dictionary<string, double>();
                foreach (var provider in providers.EnumerateObject())
                    estimates[provider.Name] = provider.Value.GetDouble();
                rows.Add((ts, cid, estimates));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { }
        }

        var stats = new Dictionary<string, ProviderCalibrationStats>();
        if (rows.Count == 0) return stats;

        // Holdout: the newest slice of the recorded time span is never used to fit
        // the weights. Weights tuned on every resolution are weights that already
        // know the answer; keeping a deferred slice means the reported fit is not
        // the fit of the data it was chosen on.
        rows.Sort((a, b) => a.Ts.CompareTo(b.Ts));
        var fitCount = (int)Math.Round(rows.Count * (1 - Math.Clamp(holdoutFraction, 0, 0.8)));
        fitCount = Math.Clamp(fitCount, 0, rows.Count);
        var fitted = 0;
        for (var i = 0; i < fitCount; i++)
        {
            var (_, cid, estimates) = rows[i];
            if (!outcomes.TryGetValue(cid, out var outcome)) continue;
            fitted++;
            foreach (var (provider, probability) in estimates)
            {
                stats.TryGetValue(provider, out var current);
                stats[provider] = new ProviderCalibrationStats(
                    current.Count + 1, current.SquaredError + Math.Pow(probability - outcome, 2));
            }
        }
        log?.LogInformation(
            "Calibration weights: {Fitted} evaluations fitted, {Holdout} held out (newest {Pct:P0} of the span)",
            fitted, rows.Count - fitCount, Math.Clamp(holdoutFraction, 0, 0.8));

        return stats;
    }

    public static Dictionary<string, double> Calculate(
        IReadOnlyDictionary<string, ProviderCalibrationStats> stats,
        IReadOnlyList<string> providers, int minSamples, double shrinkage, double maxWeight)
    {
        if (providers.Count == 0 || providers.Any(p => !stats.TryGetValue(p, out var s) || s.Count < minSamples))
            return [];
        if (providers.Count == 1) return new() { [providers[0]] = 1 };

        var inverse = providers.ToDictionary(p => p,
            p => 1 / Math.Max(stats[p].SquaredError / stats[p].Count, .01));
        var inverseTotal = inverse.Values.Sum();
        var equal = 1.0 / providers.Count;
        shrinkage = Math.Clamp(shrinkage, 0, 1);
        var desired = providers.ToDictionary(p => p,
            p => shrinkage * equal + (1 - shrinkage) * inverse[p] / inverseTotal);
        var cap = Math.Max(equal, Math.Clamp(maxWeight, 0, 1));
        var fixedProviders = new HashSet<string>();
        while (true)
        {
            var remaining = providers.Where(p => !fixedProviders.Contains(p)).ToList();
            var mass = 1 - cap * fixedProviders.Count;
            var scale = mass / remaining.Sum(p => desired[p]);
            var newlyFixed = remaining.Where(p => desired[p] * scale > cap).ToList();
            if (newlyFixed.Count == 0)
                return providers.ToDictionary(p => p,
                    p => fixedProviders.Contains(p) ? cap : desired[p] * scale);
            foreach (var provider in newlyFixed) fixedProviders.Add(provider);
        }
    }

    private static string Text(JsonElement root, string name, string fallback = "")
        => root.TryGetProperty(name, out var value) ? value.GetString() ?? fallback : fallback;
}
