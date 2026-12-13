namespace PolymarketBot.Models;

public sealed class Trade
{
    public required string TradeId { get; init; }
    public required string ConditionId { get; init; }
    public required string Question { get; init; }
    public Side Side { get; init; }
    public TradeAction Action { get; init; }
    public double Price { get; init; }
    public double SizeUsd { get; init; }
    public double Shares { get; init; }
    public double Timestamp { get; init; }
    public string? OrderId { get; init; }
    public bool IsPaper { get; init; } = true;
    public string Rationale { get; init; } = "";
    public double EdgeAtEntry { get; init; }
    public double KellyAtEntry { get; init; }
    public string ExitReason { get; init; } = "";
    public double QuotedVwap { get; init; }
    public double SlippageBps { get; init; }
    public string FillStatus { get; init; } = "";
    public double FeeUsd { get; init; }
    /// <summary>Entry price of the shares this exit closed (weighted average of the position).</summary>
    public double MatchedEntryPrice { get; init; }
    /// <summary>Entry taker fee for those shares; with ExitFeeUsd it makes TripFeeUsd.</summary>
    public double EntryFeeUsd { get; init; }
    public double ExitFeeUsd { get; init; }
    /// <summary>Both fees together, so net_pnl_usd can be checked against them.</summary>
    public double TripFeeUsd { get; init; }
    /// <summary>(exit - entry) * shares, before any fee.</summary>
    public double GrossPnlUsd { get; init; }
    /// <summary>gross_pnl_usd minus trip_fee_usd.</summary>
    public double NetPnlUsd { get; init; }
    /// <summary>False on recovered or partial records, so a zero net is not read as a real break-even.</summary>
    public bool PnlKnown { get; init; }
}
