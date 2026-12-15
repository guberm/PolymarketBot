namespace PolymarketBot.Services;

/// <summary>
/// Polymarket's taker fee and fill delay, used by the backtest-side comparisons.
///
/// The fee is not a flat percentage of the notional: the protocol charges
/// <c>shares * rate * p * (1 - p)</c> per taker leg, so the same dollar fee is paid at
/// 30c and 70c and it peaks at 50c (docs.polymarket.com/trading/fees). Pricing the
/// notional instead overcharges near the extremes and undercharges near the middle.
/// Fills also land after a delay rather than at the quoted instant; the comparisons
/// use the recorded price path that much later.
/// </summary>
public static class FeeCurve
{
    /// <summary>Published taker fee rate by market category (docs, 2026-12).</summary>
    public static readonly IReadOnlyDictionary<string, double> CategoryRates = new Dictionary<string, double>
    {
        ["crypto_5m"] = 0.05,
        ["crypto"] = 0.01,
        ["sports"] = 0.05,
        ["finance"] = 0.05,
        ["tech"] = 0.05,
        ["politics_election"] = 0.05,
        ["politics"] = 0.01,
        ["economics"] = 0.01,
        ["culture"] = 0.01,
        ["weather"] = 0.01,
        ["mentions"] = 0.01,
        ["geopolitics"] = 0.0,
        ["combos"] = 0.05,
        ["other"] = 0.05,
    };

    public const double DefaultRate = 0.05;

    public const double MinFeeUsd = 0.00001;

    /// <summary>Assumed order-to-fill delay, matching the tick-level backtesters' 250 ms.</summary>
    public const double FillDelaySeconds = 0.25;

    /// <summary>Fee in USDC for one taker leg: shares * rate * p * (1 - p).</summary>
    public static double Fee(double shares, double price, double rate)
    {
        if (shares <= 0 || rate <= 0) return 0;
        var p = Math.Clamp(price, 0.0, 1.0);
        var raw = shares * rate * p * (1 - p);
        // Polymarket rounds to five decimals with a minimum of 0.00001 USDC.
        return raw > 0 ? Math.Max(Math.Round(raw, 5), MinFeeUsd) : 0;
    }

    /// <summary>Both legs at half the round-trip rate, each priced at its own fill.</summary>
    public static double RoundTrip(double shares, double entryPrice, double exitPrice, double roundTripRate)
    {
        var legRate = Math.Max(0, roundTripRate) / 2.0;
        return Fee(shares, entryPrice, legRate) + Fee(shares, exitPrice, legRate);
    }

    public static double CategoryRate(string category, bool election = false, bool cryptoFiveMinute = false)
    {
        var key = category is null ? string.Empty : category;
        key = key.Trim().ToLowerInvariant();
        if (key is "crypto" or "crypto_5m" && cryptoFiveMinute) return CategoryRates["crypto_5m"];
        if (key.StartsWith("politic") && election) return CategoryRates["politics_election"];
        return CategoryRates.TryGetValue(key, out var rate) ? rate : CategoryRates["other"];
    }
}
