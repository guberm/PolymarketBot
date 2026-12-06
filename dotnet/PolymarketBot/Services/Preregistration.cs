using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PolymarketBot.Services;

/// <summary>
/// Pre-registration: the thresholds are written down before the data arrives, and a
/// change to any of them is recorded with a variant count. Without that, a threshold
/// moved after a bad run is indistinguishable from one that was always there, and a
/// journal that has seen many variants needs a stricter bar than a fresh one.
/// </summary>
public static class Preregistration
{
    public sealed record Thresholds(
        double MinEdge, double KellyFraction, double MaxPositionPct, double MaxTotalExposurePct,
        double DailyStopLossPct, double MaxDrawdownPct, double MaxEventExposurePct,
        double MaxCategoryExposurePct, int MaxConcurrentPositions, double PositionStopLossPct,
        double TakeProfitPrice);

    public static (Thresholds Current, int Variants, bool Changed) Check(
        string dataDir, Thresholds current, string version, ILogger log)
    {
        var file = Path.Combine(dataDir, "preregistration.json");
        try
        {
            if (!File.Exists(file))
            {
                var first = new { registered_at = DateTimeOffset.UtcNow, version, variants = 0, thresholds = current };
                File.WriteAllText(file, JsonSerializer.Serialize(first, JsonLineOpts));
                log.LogInformation("Pre-registration written: thresholds fixed before the next run ({File})", file);
                return (current, 0, false);
            }

            var stored = JsonDocument.Parse(File.ReadAllText(file).TrimStart('\uFEFF')).RootElement;
            var variants = stored.TryGetProperty("variants", out var v) && v.ValueKind == JsonValueKind.Number
                ? v.GetInt32() : 0;
            var thresholds = stored.TryGetProperty("thresholds", out var t) ? t : default;
            var previous = new Thresholds(
                Num(thresholds, "MinEdge"), Num(thresholds, "KellyFraction"),
                Num(thresholds, "MaxPositionPct"), Num(thresholds, "MaxTotalExposurePct"),
                Num(thresholds, "DailyStopLossPct"), Num(thresholds, "MaxDrawdownPct"),
                Num(thresholds, "MaxEventExposurePct"), Num(thresholds, "MaxCategoryExposurePct"),
                (int)Num(thresholds, "MaxConcurrentPositions"), Num(thresholds, "PositionStopLossPct"),
                Num(thresholds, "TakeProfitPrice"));

            var changed = !Same(previous, current);
            if (!changed)
            {
                log.LogInformation("Pre-registration intact: {Variants} variant(s) recorded before this run", variants);
                return (current, variants, false);
            }

            variants++;
            var updated = new
            {
                registered_at = stored.TryGetProperty("registered_at", out var at) ? at.GetString() : null,
                version, variants, thresholds = current,
                last_change = new { at = DateTimeOffset.UtcNow, from = previous },
            };
            File.WriteAllText(file, JsonSerializer.Serialize(updated, JsonLineOpts));
            log.LogWarning(
                "PRE-REGISTRATION CHANGED: variant #{N} — thresholds differ from the registered ones; " +
                "the journal has now seen {N} threshold set(s), so require a stricter edge",
                variants);
            return (current, variants, true);
        }
        catch (Exception ex)
        {
            log.LogWarning("Pre-registration check failed, continuing: {Err}", ex.Message);
            return (current, 0, false);
        }
    }

    private static bool Same(Thresholds a, Thresholds b) =>
        Math.Abs(a.MinEdge - b.MinEdge) < 1e-9 && Math.Abs(a.KellyFraction - b.KellyFraction) < 1e-9 &&
        Math.Abs(a.MaxPositionPct - b.MaxPositionPct) < 1e-9 &&
        Math.Abs(a.MaxTotalExposurePct - b.MaxTotalExposurePct) < 1e-9 &&
        Math.Abs(a.DailyStopLossPct - b.DailyStopLossPct) < 1e-9 &&
        Math.Abs(a.MaxDrawdownPct - b.MaxDrawdownPct) < 1e-9 &&
        Math.Abs(a.MaxEventExposurePct - b.MaxEventExposurePct) < 1e-9 &&
        Math.Abs(a.MaxCategoryExposurePct - b.MaxCategoryExposurePct) < 1e-9 &&
        a.MaxConcurrentPositions == b.MaxConcurrentPositions &&
        Math.Abs(a.PositionStopLossPct - b.PositionStopLossPct) < 1e-9 &&
        Math.Abs(a.TakeProfitPrice - b.TakeProfitPrice) < 1e-9;

    private static double Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble() : 0;

    private static readonly JsonSerializerOptions JsonLineOpts = new() { WriteIndented = true };
}
