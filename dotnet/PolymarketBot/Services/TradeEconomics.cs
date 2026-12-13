namespace PolymarketBot.Services;

/// <summary>
/// Trip economics for the journal: the gross PnL from the two fills, both taker
/// fees, and the net that is actually left. Every part is recorded, so a gross
/// number can never be read as a net one, and the fee a trade paid is visible
/// without recomputing it from a rate that may have changed since.
/// </summary>
public readonly record struct TripEconomics(
    double GrossPnlUsd,
    double EntryFeeUsd,
    double ExitFeeUsd,
    double TripFeeUsd,
    double NetPnlUsd)
{
    public static TripEconomics Compute(double entryPrice, double exitPrice, double shares, double feeRate)
    {
        var rate = Math.Max(0, feeRate);
        var gross = (exitPrice - entryPrice) * shares;
        var entryFee = rate * entryPrice * shares;
        var exitFee = rate * exitPrice * shares;
        var tripFee = entryFee + exitFee;
        return new TripEconomics(gross, entryFee, exitFee, tripFee, gross - tripFee);
    }
}
