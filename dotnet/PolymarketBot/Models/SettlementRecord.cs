namespace PolymarketBot.Models;

/// <summary>
/// One immutable row of the settlement ledger. Written once when a held market
/// resolves, it keeps every number that produced the payout together with the
/// exchange payload the verdict came from, so the credit can be re-derived
/// later without trusting the portfolio snapshot alone.
/// </summary>
public sealed class SettlementRecord
{
    public required string SettlementId { get; init; }
    public required string ConditionId { get; init; }
    public string Question { get; init; } = "";
    public string Side { get; init; } = "";
    public string WinningSide { get; init; } = "";
    public bool Won { get; init; }
    public double Shares { get; init; }
    public double EntryPrice { get; init; }
    public double SizeUsd { get; init; }
    public double SettlementPrice { get; init; }
    public double PayoutUsd { get; init; }
    public double PnlUsd { get; init; }
    public double Timestamp { get; init; }
    public string Source { get; init; } = "";
    public string ResolutionRaw { get; init; } = "";
}
