using PolymarketBot.Models;

namespace PolymarketBot.Services;

public sealed class PaperTrader : ITrader
{
    public Task<Trade?> ExecuteAsync(Signal signal, Portfolio portfolio, CancellationToken ct = default)
    {
        var market = signal.Market;
        var price = signal.ExecutionPrice;
        var sizeUsd = signal.PositionSizeUsd;
        var shares = price > 0 ? sizeUsd / price : 0.0;
        var tokenId = signal.Side == Side.YES ? market.TokenIdYes : market.TokenIdNo;

        var position = new Position
        {
            ConditionId = market.ConditionId,
            Question = market.Question,
            Side = signal.Side,
            TokenId = tokenId,
            EntryPrice = price,
            SizeUsd = sizeUsd,
            Shares = shares,
            CurrentPrice = price,
            UnrealizedPnl = 0.0,
            Category = market.Category,
            EventTitle = market.EventTitle,
            FairEstimateAtEntry = signal.Estimate.FairProbability,
            LiquidationLimitPrice = signal.LimitPrice,
            QuoteAgeSeconds = signal.QuoteAgeSeconds,
        };
        portfolio.OpenPosition(position);

        var trade = new Trade
        {
            TradeId = Guid.NewGuid().ToString(),
            ConditionId = market.ConditionId,
            Question = market.Question,
            Side = signal.Side,
            Action = TradeAction.BUY,
            Price = price,
            SizeUsd = sizeUsd,
            Shares = shares,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            IsPaper = true,
            Rationale = signal.Estimate.ReasoningSummary,
            EdgeAtEntry = signal.Edge,
            KellyAtEntry = signal.KellyFraction,
            QuotedVwap = signal.ExecutionPrice,
            FillStatus = "MATCHED",
        };

        return Task.FromResult<Trade?>(trade);
    }

    public Task<Trade?> ExecuteSellAsync(ExitSignal exitSignal, Portfolio portfolio, CancellationToken ct = default)
    {
        var pos = exitSignal.Position;
        if (!pos.BookDepthComplete || pos.LiquidationLimitPrice <= 0)
            return Task.FromResult<Trade?>(null);
        var matchedEntryPrice = pos.EntryPrice;
        var matchedShares = pos.Shares;
        var pnl = portfolio.ClosePosition(pos.ConditionId, exitSignal.CurrentPrice);
        // Paper fills pay no fee, so gross and net are equal and the fee fields stay zero.
        var trip = TripEconomics.Compute(matchedEntryPrice, exitSignal.CurrentPrice, matchedShares, 0);

        var trade = new Trade
        {
            TradeId = Guid.NewGuid().ToString(),
            ConditionId = pos.ConditionId,
            Question = pos.Question,
            Side = pos.Side,
            Action = TradeAction.SELL,
            Price = exitSignal.CurrentPrice,
            SizeUsd = pos.SizeUsd,
            Shares = pos.Shares,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            IsPaper = true,
            Rationale = $"Exit: {exitSignal.ExitReason}",
            ExitReason = exitSignal.ExitReason,
            QuotedVwap = exitSignal.CurrentPrice,
            FillStatus = "MATCHED",
            MatchedEntryPrice = matchedEntryPrice,
            GrossPnlUsd = trip.GrossPnlUsd,
            NetPnlUsd = trip.NetPnlUsd,
            PnlKnown = true,
        };

        return Task.FromResult<Trade?>(trade);
    }

    public Task<Trade?> ExecuteTopupAndSellAsync(TopupCandidate candidate, Portfolio portfolio, CancellationToken ct = default)
    {
        var pos = candidate.Position;
        var price = candidate.SellVwap;

        // Step 1: simulate BUY 5 tokens
        portfolio.AddToPosition(pos.ConditionId, candidate.TokensToBuy, candidate.TopupCost);
        pos.BookDepthComplete = true;
        pos.LiquidationLimitPrice = candidate.SellLimitPrice;

        // Step 2: simulate SELL all tokens
        var exitSignal = new ExitSignal
        {
            Position = pos,
            ExitReason = candidate.ExitReason,
            CurrentPrice = price,
            UnrealizedPnl = pos.Shares * (price - pos.EntryPrice),
            PnlPct = pos.EntryPrice > 0 ? (price - pos.EntryPrice) / pos.EntryPrice : 0.0,
        };
        return ExecuteSellAsync(exitSignal, portfolio, ct);
    }
}
