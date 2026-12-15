using Microsoft.Extensions.Logging;
using PolymarketBot;
using PolymarketBot.Models;
using PolymarketBot.Services;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

static void Near(double expected, double actual, double tolerance = 1e-9)
{
    if (Math.Abs(expected - actual) > tolerance)
        throw new Exception($"Expected {expected}, got {actual}");
}

using var signalLoggerFactory = LoggerFactory.Create(_ => { });
var uncertaintyPortfolio = new Portfolio(new BotConfig
{
    InitialBankroll = 100,
    MinEdge = .05,
    EntryPriceBuffer = 0,
    UncertaintyEdgeMultiplier = 1,
}, signalLoggerFactory.CreateLogger<Portfolio>());
var uncertaintyMarket = new MarketInfo
{
    ConditionId = "uncertain", Question = "Uncertain?", Slug = "uncertain",
    TokenIdYes = "yes", TokenIdNo = "no", OutcomeYesPrice = .50, OutcomeNoPrice = .50,
};
var uncertaintyEstimate = new Estimate
{
    MarketConditionId = "uncertain", Question = "Uncertain?", FairProbability = .60,
    RawEstimates = [.53, .67], Confidence = .07,
};
if (uncertaintyPortfolio.GenerateSignal(uncertaintyMarket, uncertaintyEstimate) is not null)
    throw new Exception("Edge smaller than estimate uncertainty must be rejected");
var conservativePortfolio = new Portfolio(new BotConfig
{
    InitialBankroll = 100,
    MinEdge = .05,
    EntryPriceBuffer = 0,
    UncertaintyEdgeMultiplier = 1,
    KellyFraction = 1,
    MaxPositionPct = 1,
}, signalLoggerFactory.CreateLogger<Portfolio>());
var conservativeEstimate = new Estimate
{
    MarketConditionId = "uncertain", Question = "Uncertain?", FairProbability = .80,
    RawEstimates = [.75, .85], Confidence = .05,
};
var conservativeSignal = conservativePortfolio.GenerateSignal(uncertaintyMarket, conservativeEstimate)
    ?? throw new Exception("Conservative edge should still produce a signal");
Near(.25, conservativeSignal.Edge);
Near(50, conservativeSignal.PositionSizeUsd);

var buy = ExecutionPricing.CalculateBuy(
    [new BookLevel(0.50, 10), new BookLevel(0.40, 10)], 6.0);
if (!buy.Complete) throw new Exception("Expected complete BUY quote");
Near(14.0, buy.FilledQuantity);
Near(6.0 / 14.0, buy.Vwap);
Near(0.50, buy.WorstPrice);

var smtpPlanMethod = typeof(Notifier).GetMethod("ConnectionAttempts", BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new Exception("SMTP fallback connection plan is missing");
var smtpPlan = (Array)(smtpPlanMethod.Invoke(null, ["auto", 587, true, null])
    ?? throw new Exception("SMTP fallback connection plan returned null"));
if (smtpPlan.Length != 2) throw new Exception("SMTP 587 plan should include one fallback");
var smtpFallback = smtpPlan.GetValue(1)!;
if ((int)smtpFallback.GetType().GetField("Item1")!.GetValue(smtpFallback)! != 465 ||
    !(bool)smtpFallback.GetType().GetField("Item2")!.GetValue(smtpFallback)!)
    throw new Exception("SMTP fallback should use port 465 with implicit TLS");
var cachedSmtpPlan = (Array)smtpPlanMethod.Invoke(null, ["auto", 587, true, 465])!;
var cachedSmtpFirst = cachedSmtpPlan.GetValue(0)!;
if ((int)cachedSmtpFirst.GetType().GetField("Item1")!.GetValue(cachedSmtpFirst)! != 465)
    throw new Exception("SMTP auto mode should reuse the successful port first for the rest of the session");
var forcedSslPlan = (Array)smtpPlanMethod.Invoke(null, ["ssl", 587, true, null])!;
if (forcedSslPlan.Length != 1 ||
    (int)forcedSslPlan.GetValue(0)!.GetType().GetField("Item1")!.GetValue(forcedSslPlan.GetValue(0)!)! != 465)
    throw new Exception("Explicit SMTP SSL mode should only use port 465");
var smtpTimeout = typeof(Notifier).GetField("SmtpTimeoutMs", BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new Exception("SMTP timeout constant is missing");
if ((int)smtpTimeout.GetRawConstantValue()! != 15000)
    throw new Exception("SMTP timeout should be 15 seconds");
var smtpCapabilitiesMethod = typeof(Notifier).GetMethod("CapabilitiesForSend", BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new Exception("SMTP send capability filter is missing");
var smtpCapabilities = MailKit.Net.Smtp.SmtpCapabilities.Chunking | MailKit.Net.Smtp.SmtpCapabilities.Pipelining;
var filteredCapabilities = (MailKit.Net.Smtp.SmtpCapabilities)smtpCapabilitiesMethod.Invoke(null, [smtpCapabilities])!;
if (filteredCapabilities.HasFlag(MailKit.Net.Smtp.SmtpCapabilities.Chunking) ||
    !filteredCapabilities.HasFlag(MailKit.Net.Smtp.SmtpCapabilities.Pipelining))
    throw new Exception("SMTP should disable CHUNKING while preserving other server capabilities");
var createSmtpMessageMethod = typeof(Notifier).GetMethod("CreateMessage", BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new Exception("SMTP message compatibility builder is missing");
var smtpMessage = (MimeKit.MimeMessage)createSmtpMessageMethod.Invoke(null,
    ["from@example.com", "to@example.com", "Subject", "<b>Hello</b>"])!;
if (smtpMessage.Body is not MimeKit.TextPart { IsHtml: true } smtpText || smtpText.Text != "<b>Hello</b>")
    throw new Exception("SMTP messages should use a single HTML body without multipart wrapping");
if (smtpText.ContentTransferEncoding != MimeKit.ContentEncoding.Base64)
    throw new Exception("HTML email must be base64-wrapped to stay within SMTP line-length limits");

var thin = ExecutionPricing.CalculateBuy([new BookLevel(0.40, 10)], 10.0);
if (thin.Complete) throw new Exception("Expected insufficient BUY depth");
Near(4.0, thin.FilledValue);

var sell = ExecutionPricing.CalculateSell(
    [new BookLevel(0.50, 10), new BookLevel(0.60, 10)], 15.0);
if (!sell.Complete) throw new Exception("Expected complete SELL quote");
Near(8.5, sell.FilledValue);
Near(8.5 / 15.0, sell.Vwap);
Near(0.50, sell.WorstPrice);

var buyShares = ExecutionPricing.CalculateBuyShares(
    [new BookLevel(0.50, 3), new BookLevel(0.60, 4)], 5);
if (!buyShares.Complete) throw new Exception("Expected complete token-denominated BUY quote");
Near(2.7, buyShares.FilledValue);
Near(0.54, buyShares.Vwap);
Near(0.60, buyShares.WorstPrice);

using var loggerFactory = LoggerFactory.Create(_ => { });
var config = new BotConfig
{
    InitialBankroll = 100.0,
    DailyStopLossPct = 0.20,
    MaxDrawdownPct = 0.90,
};
var portfolio = new Portfolio(config, loggerFactory.CreateLogger<Portfolio>());
portfolio.SyncBalance(50.0);

// The taker fee is paid in cash, so charging it must lower the bankroll and must
// never take it below zero; the journal records the same fee per trade (FeeUsd).
var feePortfolio = new Portfolio(config, loggerFactory.CreateLogger<Portfolio>());
feePortfolio.SyncBalance(5.0);
feePortfolio.ChargeFee(0.25);
if (Math.Abs(feePortfolio.Bankroll - 4.75) > 1e-9)
    throw new Exception($"ChargeFee must subtract 0.25 from 5.00, got {feePortfolio.Bankroll}");
feePortfolio.ChargeFee(-1);
if (Math.Abs(feePortfolio.Bankroll - 4.75) > 1e-9)
    throw new Exception("ChargeFee must ignore a non-positive fee");

// A 2% edge cannot pay a 4.32%/side taker fee, so the effective floor must be
// at least the configured MinEdge and, once a fee is known, at least 2*fee + 0.5pp.
if (feePortfolio.EffectiveMinEdge < config.MinEdge - 1e-12)
    throw new Exception("EffectiveMinEdge must never fall below the configured MinEdge");
if (feePortfolio.EffectiveMinEdge < 2.0 * ClobApiClient.FeeRate + 0.005 - 1e-12)
    throw new Exception("EffectiveMinEdge must cover the round-trip taker fee");

// Baseline gate: the bot's PnL over a trip must be priced from the journal, a random
// entry must be taken on the SAME side path, and only trips that own a price path may
// enter either mean, so the two averages describe the same trades.
var gateHistory = new Dictionary<string, List<(double Ts, double Price)>>
{
    // Every hour of November 2023, so every random entry in the month has a price.
    ["g"] = Enumerable.Range(0, 720).Select(i => (1_698_796_800.0 + i * 3600.0, 0.30 + 0.001 * (i % 5))).ToList(),
    ["rise"] = Enumerable.Range(0, 720).Select(i => (1_698_796_800.0 + i * 3600.0, 0.20 + 0.0005 * i)).ToList(),
};
var gateTrips = new List<BaselineGate.Trip>
{
    new("g", "YES", 1_700_000_100.0, 7200, 0.30, 0.32, 10, 3, 1_700_007_300.0),
};
var (gateBotMean, gateRandomMean, gateCount, _, gateFee) = BaselineGate.Compare(gateTrips, gateHistory, 0.0864);
if (gateCount != 1 || Math.Abs(gateBotMean - 0.2) > 1e-9)
    throw new Exception($"BaselineGate must price the trip as (0.32-0.30)*10 = 0.2, got {gateBotMean} x {gateCount}");
if (double.IsNaN(gateRandomMean))
    throw new Exception("BaselineGate random mean must stay a number when the path is short");
// The gate prices the fee with Polymarket's curve at each fill, not on the notional.
var expectedGateFee = FeeCurve.RoundTrip(10, 0.30, 0.32, 0.0864);
if (Math.Abs(gateFee - expectedGateFee) > 1e-12)
    throw new Exception($"BaselineGate must price the round-trip fee with the curve, got {gateFee} vs {expectedGateFee}");
if (Math.Abs(gateFee - 0.0864 * 3) < 1e-4)
    throw new Exception("the gate must no longer reproduce the flat notional fee");
if (BaselineGate.Compare(Array.Empty<BaselineGate.Trip>(), gateHistory).Count != 0)
    throw new Exception("BaselineGate must report zero trips for an empty journal");

// A NO trip gains when YES falls, so its random entry must be flipped onto the NO side;
// pricing it off the raw YES move read a losing path as a profitable baseline.
var noTrips = new List<BaselineGate.Trip>
{
    new("rise", "NO", 1_700_000_100.0, 7200, 0.80, 0.70, 10, 3, 1_700_007_300.0),
};
var (noBot, noRandom, noCount, _, _) = BaselineGate.Compare(noTrips, gateHistory);
if (noCount != 1 || Math.Abs(noBot + 1.0) > 1e-9)
    throw new Exception($"NO trip must price as (0.70-0.80)*10 = -1.0, got {noBot} x {noCount}");
if (noRandom >= 0)
    throw new Exception($"NO random baseline must follow the NO side, got {noRandom} on a rising YES path");

// A trip with no recorded path cannot be benchmarked, so it must leave both means alone.
var mixedTrips = new List<BaselineGate.Trip>
{
    new("g", "YES", 1_700_000_100.0, 7200, 0.30, 0.32, 10, 3, 1_700_007_300.0),
    new("nohist", "YES", 1_700_000_100.0, 7200, 0.40, 0.90, 100, 30, 1_700_007_300.0),
};
var (mixedBot, _, mixedCount, _, _) = BaselineGate.Compare(mixedTrips, gateHistory);
if (mixedCount != 1 || Math.Abs(mixedBot - 0.2) > 1e-9)
    throw new Exception($"a trip without a price path must not enter the bot mean, got {mixedBot} x {mixedCount}");

// Relaxed on 2026-12-13: the gate only refuses a non-positive paired edge, a
// negative t-stat, or a sample that is negative in every sub-period. An edge below
// the round-trip fee no longer blocks, so pin exactly that relaxation.
var passStats = new BaselineGate.EdgeStats(0.5, 0.05, 9, 0.4, 0.31, 8.0, new[] { 0.4, 0.4, 0.4 }, 3);
if (BaselineGate.ShouldBlock(passStats, out var passReason))
    throw new Exception($"a positive paired edge at t 8 with a steady sign must pass, got '{passReason}'");
var belowFee = passStats with { PairedDiff = 0.01, MeanFeeUsd = 0.31, TStat = 0.1 };
if (BaselineGate.ShouldBlock(belowFee, out var relaxedReason))
    throw new Exception($"an edge below the fee must no longer block the gate, got '{relaxedReason}'");
var noEdge = passStats with { PairedDiff = 0.0 };
if (!BaselineGate.ShouldBlock(noEdge, out var feeReason) || !feeReason.Contains("is not positive"))
    throw new Exception($"a zero paired edge must block on the fee clause, got '{feeReason}'");
var thinT = passStats with { TStat = -1.0 };
if (!BaselineGate.ShouldBlock(thinT, out var tReason) || !tReason.Contains("t-stat"))
    throw new Exception($"a negative paired t-stat must block, got '{tReason}'");
var signFlip = passStats with { SubPeriodMeans = new[] { -0.9, -0.7, -0.3 } };
if (!BaselineGate.ShouldBlock(signFlip, out var signReason) || !signReason.Contains("every sub-period mean is negative"))
    throw new Exception($"a sample negative in every sub-period must block, got '{signReason}'");
var mixedSign = passStats with { SubPeriodMeans = new[] { 0.9, -0.7, 0.3 } };
if (BaselineGate.ShouldBlock(mixedSign, out var mixedReason))
    throw new Exception($"a single negative sub-period must no longer block, got '{mixedReason}'");
var fewInBucket = passStats with { SmallestSubPeriod = 2 };
if (!BaselineGate.ShouldBlock(fewInBucket, out var sizeReason) || !sizeReason.Contains("a sub-period holds only"))
    throw new Exception($"a sub-period with 2 trips must block, got '{sizeReason}'");
var tinySample = passStats with { Count = 8 };
if (!BaselineGate.ShouldBlock(tinySample, out var countReason) || !countReason.Contains("paired trips"))
    throw new Exception($"8 paired trips cannot fill 3 sub-periods of 3, got '{countReason}'");

// Fees follow Polymarket's published curve (shares * rate * p * (1 - p)), not the
// notional: pin the doc's own table, the symmetry, and the round-trip split.
if (Math.Abs(FeeCurve.Fee(100, 0.50, 0.05) - 1.25) > 1e-9)
    throw new Exception("FeeCurve must charge 1.25 USDC for 100 shares at 50c, rate 0.05");
if (Math.Abs(FeeCurve.Fee(100, 0.30, 0.05) - FeeCurve.Fee(100, 0.70, 0.05)) > 1e-9)
    throw new Exception("FeeCurve must be symmetric around 50c");
if (FeeCurve.Fee(100, 0.50, 0.0) != 0)
    throw new Exception("a fee-free market must charge nothing");
var curveTrip = FeeCurve.RoundTrip(10, 0.30, 0.32, 0.0864);
if (Math.Abs(curveTrip - (FeeCurve.Fee(10, 0.30, 0.0432) + FeeCurve.Fee(10, 0.32, 0.0432))) > 1e-12)
    throw new Exception("RoundTrip must price each leg at its own fill");
if (curveTrip >= 0.0864 * 3 - 1e-6)
    throw new Exception("the curve must not reproduce the flat notional fee");
if (Math.Abs(FeeCurve.FillDelaySeconds - 0.25) > 1e-12)
    throw new Exception("fills are modelled 250 ms after the quote");

// The statistics come from the paired differences themselves, so pin the arithmetic.
Near(2.0 * Math.Sqrt(3.0), BaselineGate.TStat([1.0, 2.0, 3.0]));
var thirdMeans = BaselineGate.SubPeriodAverages([1.0, 2.0, 3.0, 4.0, 5.0, 6.0]);
if (thirdMeans.Count != 3) throw new Exception($"6 values must split into 3 sub-periods, got {thirdMeans.Count}");
Near(1.5, thirdMeans[0]);
Near(3.5, thirdMeans[1]);
Near(5.5, thirdMeans[2]);
var seventeen = BaselineGate.SubPeriodAverages(Enumerable.Range(0, 17).Select(i => (double)i).ToList());
if (seventeen.Count != 3) throw new Exception($"17 trips must split into 3 sub-periods, got {seventeen.Count}");
Near(2.0, seventeen[0]);
Near(7.5, seventeen[1]);
Near(13.5, seventeen[2]);

// Analyse splits the paired trips by exit time, so the sub-period means are in time order.
var orderedTrips = Enumerable.Range(0, 6).Select(i => new BaselineGate.Trip(
    "rise", "YES", 1_700_000_000.0 + i * 86400, 3600, 0.20, 0.21, 10, 3,
    1_700_003_600.0 + i * 86400)).ToList();
var orderedStats = BaselineGate.Analyse(orderedTrips, gateHistory);
if (orderedStats.Count != 6 || orderedStats.SubPeriodMeans.Count != 3 || double.IsNaN(orderedStats.TStat))
    throw new Exception($"Analyse must pair 6 trips into 3 sub-periods with a t-stat, got {orderedStats.Count} / {orderedStats.SubPeriodMeans.Count} / {orderedStats.TStat}");

// The coverage floor is 18 paired trips: the live journal holds 27 closed trades
// and only 18 of them have a price path, so the gate must judge those 18 rather
// than refuse for coverage alone.
var floorDir = Path.Combine(Path.GetTempPath(), "hermes-floor-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(floorDir);
if (new BaselineGate(floorDir, loggerFactory.CreateLogger<BaselineGate>()).MinTrips != 18)
    throw new Exception("BaselineGate must need 18 paired trips, not 20");
Directory.Delete(floorDir, true);

// A journal whose trips mostly have no price path cannot prove an edge over random
// entry, so the gate must keep entries blocked rather than fail open on the subset.
var gateDir = Path.Combine(Path.GetTempPath(), "hermes-gate-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(gateDir);
var gateNow = 1_700_000_000.0;
var gateJournal = new List<string>();
for (var i = 0; i < 2; i++)
{
    gateJournal.Add("{\"condition_id\":\"m" + i + "\",\"side\":\"NO\",\"action\":\"BUY\",\"price\":0.4,\"shares\":10,\"size_usd\":4,\"timestamp\":" + (gateNow - 7200) + "}");
    gateJournal.Add("{\"condition_id\":\"m" + i + "\",\"side\":\"NO\",\"action\":\"SELL\",\"price\":0.3,\"shares\":10,\"size_usd\":3,\"timestamp\":" + (gateNow - 3600) + "}");
}
File.WriteAllLines(Path.Combine(gateDir, "trades.jsonl"), gateJournal);
var fewPairedGate = new BaselineGate(gateDir, loggerFactory.CreateLogger<BaselineGate>(), minTrips: 2);
fewPairedGate.Evaluate(gateNow, 0.0864);
if (!fewPairedGate.Blocked || !fewPairedGate.Reason.Contains("price path"))
    throw new Exception($"a journal without price paths must stay blocked, got {fewPairedGate.Blocked} / {fewPairedGate.Reason}");
Directory.Delete(gateDir, true);

// Every scanned market gets a price point, whatever happens to its estimate: the
// scan-level recorder runs before any estimate or eligibility gate, so a market
// whose estimates are all rejected or whose position is already held still has a
// path when its closed trip needs pricing.
var scanDir = Path.Combine(Path.GetTempPath(), "hermes-scan-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(scanDir);
var scanGate = new BaselineGate(scanDir, loggerFactory.CreateLogger<BaselineGate>(), minTrips: 2);
scanGate.RecordScan(new[] { ("rejected", 0.42), ("held", 0.61), ("", 0.5), ("bad", 1.0) }, 1_700_000_000.0);
scanGate.RecordScan(new[] { ("rejected", 0.47), ("held", 0.58) }, 1_700_000_600.0);
var scanPoints = File.ReadAllLines(Path.Combine(scanDir, "price-history.jsonl"))
    .Select(line => JsonDocument.Parse(line).RootElement)
    .GroupBy(row => row.GetProperty("cid").GetString()!)
    .ToDictionary(group => group.Key, group => group.Select(row => row.GetProperty("yes").GetDouble()).ToList());
if (scanPoints.Count != 2)
    throw new Exception($"scan-level recording must write every scanned market, got {scanPoints.Count} markets");
if (scanPoints["rejected"].Count != 2 || scanPoints["rejected"][1] != 0.47)
    throw new Exception($"a market with a rejected estimate must still record each scan, got {string.Join(',', scanPoints["rejected"])}");
if (scanPoints["held"].Count != 2)
    throw new Exception($"a held market must still record each scan, got {scanPoints["held"].Count} points");
Directory.Delete(scanDir, true);

// The journal records a trip both ways: gross PnL from the two fills, both taker
// fees and the net that remains, so a gross row is never read as a net one.
var tripEcon = TripEconomics.Compute(0.4, 0.3, 10, 0.0432);
Near(-1.0, tripEcon.GrossPnlUsd);
Near(0.1728, tripEcon.EntryFeeUsd);
Near(0.1296, tripEcon.ExitFeeUsd);
Near(0.3024, tripEcon.TripFeeUsd);
Near(-1.3024, tripEcon.NetPnlUsd);
var feeDir = Path.Combine(Path.GetTempPath(), "hermes-fee-" + Guid.NewGuid().ToString("N"));
PersistenceService.AppendTrade(new Trade
{
    TradeId = "fee-journal", ConditionId = "fee-market", Question = "Fee?",
    Side = Side.NO, Action = TradeAction.SELL, Price = 0.3, SizeUsd = 3, Shares = 10,
    Timestamp = 1_700_000_000.0, IsPaper = false, ExitReason = "stop_loss",
    FeeUsd = tripEcon.ExitFeeUsd, MatchedEntryPrice = 0.4,
    EntryFeeUsd = tripEcon.EntryFeeUsd, ExitFeeUsd = tripEcon.ExitFeeUsd,
    TripFeeUsd = tripEcon.TripFeeUsd, GrossPnlUsd = tripEcon.GrossPnlUsd,
    NetPnlUsd = tripEcon.NetPnlUsd, PnlKnown = true,
}, feeDir);
var feeLine = File.ReadAllLines(Path.Combine(feeDir, "trades.jsonl")).Single();
using (var feeDoc = JsonDocument.Parse(feeLine))
{
    var feeRoot = feeDoc.RootElement;
    Near(-1.0, feeRoot.GetProperty("gross_pnl_usd").GetDouble(), 1e-6);
    Near(0.3024, feeRoot.GetProperty("trip_fee_usd").GetDouble(), 1e-6);
    Near(-1.3024, feeRoot.GetProperty("net_pnl_usd").GetDouble(), 1e-6);
    Near(0.4, feeRoot.GetProperty("matched_entry_price").GetDouble());
    if (!feeRoot.GetProperty("pnl_known").GetBoolean())
        throw new Exception("a journaled trip must flag that its net PnL is known");
    var grossMinusFees = feeRoot.GetProperty("gross_pnl_usd").GetDouble()
        - feeRoot.GetProperty("trip_fee_usd").GetDouble();
    Near(feeRoot.GetProperty("net_pnl_usd").GetDouble(), grossMinusFees, 1e-9);
}
Directory.Delete(feeDir, true);


// Calibration weights must not be fitted on the newest slice of the journal: with
// 10 records and a 20% holdout only 8 may reach the weights.
var calDir = Path.Combine(Path.GetTempPath(), "hermes-cal-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(calDir);
var calPath = Path.Combine(calDir, "estimates.jsonl");
var calLines = new List<string>();
for (var i = 0; i < 10; i++)
{
    calLines.Add("{\"record_type\":\"evaluation\",\"timestamp\":" + (1000 + i) + ",\"condition_id\":\"c" + i + "\",\"provider_estimates\":{\"a\":0.5}}");
    calLines.Add("{\"record_type\":\"resolution\",\"condition_id\":\"c" + i + "\",\"actual_outcome\":1.0}");
}
File.WriteAllLines(calPath, calLines);
var calStats = CalibrationWeights.Load(calPath, 0.2);
Directory.Delete(calDir, true);
if (!calStats.TryGetValue("a", out var calSample) || calSample.Count != 8)
    throw new Exception($"CalibrationWeights must fit 8 of 10 rows with a 20% holdout, got {calSample.Count}");

// Pre-registration: the first run records the thresholds, an unchanged run keeps
// them, and a moved threshold is counted as a variant.
var preDir = Path.Combine(Path.GetTempPath(), "hermes-pre-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(preDir);
var preLogger = loggerFactory.CreateLogger("prereg");
var preA = new Preregistration.Thresholds(0.09, 0.15, 0.15, 1.0, 0.2, 0.5, 0.3, 0.8, 8, 0.2, 0.95);
var preFirst = Preregistration.Check(preDir, preA, "test", preLogger);
var preSame = Preregistration.Check(preDir, preA, "test", preLogger);
var preMoved = Preregistration.Check(preDir, preA with { MinEdge = 0.10 }, "test", preLogger);
Directory.Delete(preDir, true);
if (preFirst.Changed || preSame.Changed)
    throw new Exception("Preregistration must not report a change for identical thresholds");
if (!preMoved.Changed || preMoved.Variants != 1)
    throw new Exception($"Preregistration must count a moved threshold as variant 1, got {preMoved.Variants}");
portfolio.Positions.Add(new Position
{
    ConditionId = "market-1",
    Question = "Test",
    Side = Side.YES,
    TokenId = "token-1",
    EntryPrice = 0.50,
    SizeUsd = 50.0,
    Shares = 100.0,
    CurrentPrice = 0.20,
    UnrealizedPnl = -30.0,
    Category = "test",
});
Near(20.0, portfolio.LiquidationValue());
Near(70.0, portfolio.Equity());
if (portfolio.CheckPortfolioRisk())
    throw new Exception("Expected daily stop-loss to use liquidation equity");

var recoveredPortfolio = new Portfolio(new BotConfig
{
    DailyStopLossPct = 1.0,
    MaxDrawdownPct = 0.99,
}, loggerFactory.CreateLogger<Portfolio>(), new PortfolioSnapshot
{
    Bankroll = 0.50,
    InitialBankroll = 10.0,
    HighWaterMark = 6.50,
    DailyStartValue = 6.50,
    IsHalted = true,
    Positions =
    [
        new Position
        {
            ConditionId = "recovery-market",
            Question = "Recovery test",
            Side = Side.YES,
            TokenId = "recovery-token",
            EntryPrice = 0.50,
            SizeUsd = 5.0,
            Shares = 10.0,
            CurrentPrice = 0.60,
        },
    ],
});
if (!recoveredPortfolio.CheckPortfolioRisk() || recoveredPortfolio.IsHalted)
    throw new Exception("A healthy refreshed portfolio should clear a persisted halt");

if (KalshiShadow.MatchScore(
        "Will Bitcoin exceed $150,000 in 2026?", "Bitcoin above $150,000 in 2026") <= 0.5)
    throw new Exception("Expected matching Kalshi market");
Near(0, KalshiShadow.MatchScore(
    "Will Bitcoin exceed $150,000 in 2026?", "Bitcoin above $100,000 in 2026"));

var walletConditionId = "0x" + new string('a', 64);
var walletMarket = new MarketInfo { ConditionId = walletConditionId, Question = "Wallet flow?", Slug = "wallet-flow",
    TokenIdYes = "yes", TokenIdNo = "no", OutcomeYesPrice = .5, OutcomeNoPrice = .5 };
using (var walletHttp = new HttpClient(new CheckedResponseHandler($$"""
{"data":[
  {"condition_id":"{{walletConditionId}}","proxy_wallet":"wallet-a","side":"BUY","outcome":"YES","size":10,"price":0.6,"timestamp":900},
  {"condition_id":"{{walletConditionId}}","proxy_wallet":"wallet-a","side":"BUY","outcome":"NO","size":20,"price":0.4,"timestamp":901},
  {"condition_id":"{{walletConditionId}}","proxy_wallet":"wallet-b","side":"SELL","outcome":"YES","size":5,"price":0.5,"timestamp":902},
  {"condition_id":"{{walletConditionId}}","proxy_wallet":"wallet-c","side":"SELL","outcome":"NO","size":4,"price":0.25,"timestamp":903}
]}
""", request =>
{
    if (request.RequestUri!.AbsolutePath != "/v2/trades")
        throw new Exception($"Wallet flow must call the retired-safe v2 endpoint, got {request.RequestUri}");
    if (!request.RequestUri.Query.Contains("condition=", StringComparison.Ordinal))
        throw new Exception("Wallet flow must filter by condition id on v2");
})))
{
    var walletFlow = new WalletFlowShadow(new BotConfig
    {
        WalletFlowWindowMinutes = 10,
        WalletFlowTradesLimit = 123,
        WalletFlowLargeTradeUsd = 5,
    }, walletHttp, loggerFactory.CreateLogger<WalletFlowShadow>(), () => DateTimeOffset.FromUnixTimeSeconds(1000));
    var flow = await walletFlow.LookupAsync(walletMarket) ?? throw new Exception("Wallet flow aggregation returned null");
    if (flow.TradeCount != 4 || flow.WalletCount != 3 || flow.LargeTradeCount != 2)
        throw new Exception("Wallet flow counts are incorrect");
    Near(17.5, flow.GrossVolumeUsd);
    Near(7, flow.YesDirectionVolumeUsd);
    Near(10.5, flow.NoDirectionVolumeUsd);
    Near(-.2, flow.FlowImbalance);
    Near(.8, flow.TopWalletShare);
    Near(.8, flow.LargeTradeShare);
    var serializedFlow = JsonSerializer.Serialize(flow);
    if (serializedFlow.Contains("wallet-a") || serializedFlow.Contains("proxyWallet"))
        throw new Exception("Wallet identifiers leaked from aggregate metrics");
}
using (var failingWalletHttp = new HttpClient(new ThrowingResponseHandler()))
{
    var walletFlow = new WalletFlowShadow(new BotConfig(), failingWalletHttp,
        loggerFactory.CreateLogger<WalletFlowShadow>(), () => DateTimeOffset.FromUnixTimeSeconds(1000));
    if (await walletFlow.LookupAsync(walletMarket) is not null)
        throw new Exception("Wallet flow network failures must fail open");
}

// Websocket book store: a fresh snapshot is used, a stale one is refused, and price_change
// deltas add, replace and remove levels.
{
    var bookClock = 1_000_000L;
    var bookStream = new BookStream(loggerFactory.CreateLogger<BookStream>(), () => bookClock);
    bookStream.ApplyBook("token-1", [new BookLevel(0.40, 10)], [new BookLevel(0.60, 5)], bookClock);
    if (!bookStream.TryGetFresh("token-1", 5, out var liveBids, out var liveAsks, out var liveAge))
        throw new Exception("A just-applied book must be fresh");
    if (liveBids.Count != 1 || liveAsks.Count != 1 || liveAge > 1e-9)
        throw new Exception("Book snapshot was not stored as sent");

    bookClock += 6_000;
    if (bookStream.TryGetFresh("token-1", 5, out _, out _, out var staleAge) || Math.Abs(staleAge - 6) > 1e-9)
        throw new Exception("A 6 second old book must be refused by a 5 second limit");

    bookStream.ApplyChange("token-1", isBid: true, price: 0.42, size: 7);
    bookStream.ApplyChange("token-1", isBid: true, price: 0.40, size: 0);
    if (!bookStream.TryGetFresh("token-1", 5, out var changedBids, out _, out _))
        throw new Exception("A price_change delta must refresh the book");
    if (changedBids.Count != 1 || Math.Abs(changedBids[0].Price - 0.42) > 1e-9)
        throw new Exception("Price change delta must add the new level and drop the zeroed one");
    await bookStream.DisposeAsync();
}

using (var golden = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden_execution.json"))))
foreach (var vector in golden.RootElement.EnumerateArray())
{
    var levels = vector.GetProperty("levels").EnumerateArray()
        .Select(level => new BookLevel(level[0].GetDouble(), level[1].GetDouble())).ToList();
    var quote = vector.GetProperty("kind").GetString() == "buy_usd"
        ? ExecutionPricing.CalculateBuy(levels, vector.GetProperty("requested").GetDouble())
        : ExecutionPricing.CalculateSell(levels, vector.GetProperty("requested").GetDouble());
    if (quote.Complete != vector.GetProperty("complete").GetBoolean()) throw new Exception("Golden completeness mismatch");
    Near(vector.GetProperty("filled_quantity").GetDouble(), quote.FilledQuantity);
    Near(vector.GetProperty("filled_value").GetDouble(), quote.FilledValue);
    Near(vector.GetProperty("vwap").GetDouble(), quote.Vwap);
    Near(vector.GetProperty("worst_price").GetDouble(), quote.WorstPrice);
}

var partial = OrderReconciliation.Parse("""{"status":"live","size_matched":"4","price":"0.55"}""", "BUY", 0.6);
Near(4, partial.Shares);
Near(2.2, partial.Value);
Near(7000, RetryPolicy.DelayMilliseconds("7", 0));
Near(4000, RetryPolicy.DelayMilliseconds(null, 2));
Near(60000, RetryPolicy.DelayMilliseconds("999", 0));
Near(5, ApiPricing.Calculate("a=1/2,b=3/4", "b", 1_000_000, 500_000));
var calibrationWeights = CalibrationWeights.Calculate(new Dictionary<string, ProviderCalibrationStats>
{
    ["good"] = new(40, 2), ["bad"] = new(40, 12),
}, ["good", "bad"], 40, .25, .65);
if (calibrationWeights["good"] <= calibrationWeights["bad"] || calibrationWeights["good"] > .65)
    throw new Exception("Calibration weighting gate/shrink/cap failed");
Near(1, calibrationWeights.Values.Sum());
if (CalibrationWeights.Calculate(new Dictionary<string, ProviderCalibrationStats>
    { ["good"] = new(40, 2) }, ["good", "missing"], 40, .25, .65).Count != 0)
    throw new Exception("Calibration weighting should stay gated without enough samples");

var gracePortfolio = new Portfolio(new BotConfig
    { InitialBankroll = .98, QuoteFailureGraceCycles = 3, StaleQuoteHaircutPct = .25 },
    loggerFactory.CreateLogger<Portfolio>());
gracePortfolio.Positions.Add(new Position { ConditionId = "g", Question = "g", Side = Side.YES,
    TokenId = "g", EntryPrice = .5, SizeUsd = 5, Shares = 10, CurrentPrice = .4, Category = "x" });
gracePortfolio.UpdatePositionQuotes(new Dictionary<string, ExecutionQuote>());
Near(.3, gracePortfolio.Positions[0].CurrentPrice);
if (gracePortfolio.GenerateExitSignals().Count != 0)
    throw new Exception("Fallback quote valuation must not create an executable exit signal");
gracePortfolio.UpdatePositionQuotes(new Dictionary<string, ExecutionQuote>());
gracePortfolio.UpdatePositionQuotes(new Dictionary<string, ExecutionQuote>());
// Grace exhausted: held at the haircut value forever — never zeroed, never deferred.
Near(.3, gracePortfolio.Positions[0].CurrentPrice);
if (gracePortfolio.GenerateExitSignals().Count != 0)
    throw new Exception("Haircut-held position must not create an executable exit signal");
if (!gracePortfolio.CheckPortfolioRisk() || gracePortfolio.IsHalted)
    throw new Exception("Quote outage must not halt the portfolio");

var freshExitPortfolio = new Portfolio(new BotConfig(), loggerFactory.CreateLogger<Portfolio>());
freshExitPortfolio.Positions.Add(new Position { ConditionId = "f", Question = "f", Side = Side.YES,
    TokenId = "f", EntryPrice = .5, SizeUsd = 5, Shares = 10, CurrentPrice = .4, Category = "x" });
freshExitPortfolio.UpdatePositionQuotes(new Dictionary<string, ExecutionQuote>
    { ["f"] = new(10, 10, 3, .3, .3, true) });
if (freshExitPortfolio.GenerateExitSignals() is not [{ ExitReason: "stop_loss" }])
    throw new Exception("Fresh executable loss quote should create a stop-loss signal");

var partialPortfolio = new Portfolio(new BotConfig { InitialBankroll = 10 }, loggerFactory.CreateLogger<Portfolio>());
partialPortfolio.Positions.Add(new Position { ConditionId = "p", Question = "p", Side = Side.YES,
    TokenId = "p", EntryPrice = .5, SizeUsd = 5, Shares = 10, CurrentPrice = .6, Category = "x" });
Near(.4, partialPortfolio.ReducePosition("p", 4, .6));
Near(12.4, partialPortfolio.Bankroll);
Near(6, partialPortfolio.Positions[0].Shares);
Near(3, partialPortfolio.Positions[0].SizeUsd);

var lockDir = Path.Combine(Path.GetTempPath(), $"polymarket-selftest-{Guid.NewGuid()}");
using (var first = new InstanceLock(lockDir))
using (var second = new InstanceLock(lockDir))
{
    if (!first.Acquire() || second.Acquire()) throw new Exception("Instance lock failed");
}
Directory.Delete(lockDir, true);

// PID-reuse guard: a foreign live pid recorded in the lock must be treated as a
// stale owner, otherwise a recycled pid blocks startup forever (WSL orphans).
if (OperatingSystem.IsLinux())
{
    var reuseDir = Path.Combine(Path.GetTempPath(), $"polymarket-selftest-{Guid.NewGuid()}");
    Directory.CreateDirectory(reuseDir);
    var foreign = System.Diagnostics.Process.Start("sleep", "60")!;
    try
    {
        File.WriteAllText(Path.Combine(reuseDir, "bot.lock"), $$"""{"pid":{{foreign.Id}}}""");
        using var recovered = new InstanceLock(reuseDir);
        if (!recovered.Acquire()) throw new Exception("Instance lock must recover from a reused pid");
    }
    finally
    {
        foreign.Kill(); foreign.Dispose();
        Directory.Delete(reuseDir, true);
    }
}

var watchDir = Path.Combine(Path.GetTempPath(), $"polymarket-watch-{Guid.NewGuid()}");
var contextMarket = new MarketInfo { ConditionId = "context", Question = "context", Slug = "",
    TokenIdYes = "y", TokenIdNo = "n", OutcomeYesPrice = .5, OutcomeNoPrice = .5,
    Liquidity = 12_345, Volume = 67_890, Volume24Hr = 2_345,
    BestBid = .49, BestAsk = .51, Spread = .02,
    EndDate = DateTimeOffset.UtcNow.AddHours(6).ToString("o") };
var watchEstimate = new Estimate { MarketConditionId = "watch", Question = "watch",
    FairProbability = .5, RawEstimates = [.5], ReasoningSummary = "base-rate evidence",
    InputTokensUsed = 123, OutputTokensUsed = 45,
    PromptVersion = "probability-v1", PromptSha256 = new string('a', 64),
    ProviderModels = new Dictionary<string, string> { ["openai"] = "gpt-test" } };
PersistenceService.AppendEstimateEvaluation(contextMarket, watchEstimate, null, "test", "skip", "test", watchDir,
    trackWatch: false, runId: "run-test", cycleId: "run-test:7",
    walletFlowReference: new { TradeCount = 2, FlowImbalance = .25 });
using (var evaluation = JsonDocument.Parse(File.ReadLines(Path.Combine(watchDir, "estimates.jsonl")).First()))
{
    var root = evaluation.RootElement;
    if (root.GetProperty("journal_schema_version").GetInt32() != 2 ||
        root.GetProperty("implementation").GetString() != "dotnet" ||
        root.GetProperty("run_id").GetString() != "run-test" ||
        root.GetProperty("cycle_id").GetString() != "run-test:7" ||
        root.GetProperty("reasoning_summary").GetString() != "base-rate evidence" ||
        root.GetProperty("input_tokens_used").GetInt32() != 123 ||
        root.GetProperty("output_tokens_used").GetInt32() != 45 ||
        root.GetProperty("prompt_version").GetString() != "probability-v1" ||
        root.GetProperty("prompt_sha256").GetString() != new string('a', 64) ||
        root.GetProperty("provider_models").GetProperty("openai").GetString() != "gpt-test" ||
        root.GetProperty("wallet_flow").GetProperty("trade_count").GetInt32() != 2)
        throw new Exception("Decision provenance was not persisted");
    Near(12_345, root.GetProperty("liquidity").GetDouble());
    Near(2_345, root.GetProperty("volume_24hr").GetDouble());
    Near(.02, root.GetProperty("spread").GetDouble());
    var remaining = root.GetProperty("time_to_resolution_hours").GetDouble();
    if (remaining is < 5.9 or > 6.1) throw new Exception("Time-to-resolution context was not persisted");
}
var watchMarket = new MarketInfo { ConditionId = "watch", Question = "watch", Slug = "",
    TokenIdYes = "y", TokenIdNo = "n", OutcomeYesPrice = .5, OutcomeNoPrice = .5,
    EndDate = "2020-01-01T00:00:00Z" };
PersistenceService.AppendEstimateEvaluation(watchMarket, watchEstimate, null, "test", "skip", "test", watchDir);
if (!PersistenceService.GetResolutionCandidates(watchDir, 10).Contains("watch"))
    throw new Exception("Resolution watchlist failed");
PersistenceService.AppendEstimateResolution("watch", 1, watchDir);
if (PersistenceService.GetResolutionCandidates(watchDir, 10).Count != 0)
    throw new Exception("Resolution watchlist removal failed");
var secondWatchMarket = new MarketInfo { ConditionId = "watch-2", Question = "watch-2", Slug = "",
    TokenIdYes = "y", TokenIdNo = "n", OutcomeYesPrice = .5, OutcomeNoPrice = .5,
    EndDate = "2020-01-01T00:00:00Z" };
PersistenceService.TrackResolutions([watchMarket, secondWatchMarket], watchDir);
PersistenceService.UpdateResolutionWatchlist(["watch"], ["watch-2"], watchDir, 1);
if (PersistenceService.GetResolutionCandidates(watchDir, 10).Count != 0)
    throw new Exception("Batched resolution watchlist update failed");
Directory.Delete(watchDir, true);

// Held-position resolution scheduling: ask only about the entries whose check is
// due, oldest first and capped, and drop a deferred one until its next check.
var heldDir = Path.Combine(Path.GetTempPath(), $"polymarket-held-{Guid.NewGuid()}");
Directory.CreateDirectory(heldDir);
var dueFresh = PersistenceService.GetDueHeldResolutionChecks(["a", "b", "c"], heldDir, 2);
if (dueFresh.Count != 2 || dueFresh[0] != "a" || dueFresh[1] != "b")
    throw new Exception($"Held resolution checks must be capped and ordered, got [{string.Join(",", dueFresh)}]");
PersistenceService.DeferHeldResolutionCheck("a", heldDir, 60);
var dueAfterDefer = PersistenceService.GetDueHeldResolutionChecks(["a", "b", "c"], heldDir, 10);
if (dueAfterDefer.Contains("a"))
    throw new Exception("A deferred held check must not be due before its next check");
if (!dueAfterDefer.Contains("b") || !dueAfterDefer.Contains("c"))
    throw new Exception("Held checks without state must stay due");
using (var heldState = JsonDocument.Parse(File.ReadAllText(Path.Combine(heldDir, "held-resolution-checks.json"))))
{
    var entry = heldState.RootElement.GetProperty("a");
    if (entry.GetProperty("attempts").GetInt32() != 1)
        throw new Exception("Deferring a held check must count the attempt");
    var remaining = entry.GetProperty("next_check_at").GetDouble() - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    if (remaining is < 3590 or > 3610)
        throw new Exception($"Deferred held check must land ~60 min out, got {remaining:F0}s");
}
PersistenceService.ClearHeldResolutionCheck("a", heldDir);
if (!PersistenceService.GetDueHeldResolutionChecks(["a"], heldDir, 10).Contains("a"))
    throw new Exception("Clearing a held check must make it due again");

// The settlement ledger is append-only and keeps the numbers next to the payload
// they came from.
PersistenceService.AppendSettlement(new SettlementRecord
{
    SettlementId = "s-1", ConditionId = "c-1", Question = "Q?", Side = "NO", WinningSide = "NO",
    Won = true, Shares = 5, EntryPrice = .2, SizeUsd = 1.0, SettlementPrice = 1.0,
    PayoutUsd = 5, PnlUsd = 4, Timestamp = 123.5, Source = "test-source", ResolutionRaw = "{\"closed\":true}",
}, heldDir);
PersistenceService.AppendSettlement(new SettlementRecord { SettlementId = "s-2", ConditionId = "c-2" }, heldDir);
var settlementLines = File.ReadAllLines(Path.Combine(heldDir, "settlements.jsonl"));
if (settlementLines.Length != 2)
    throw new Exception($"Settlement ledger must append one row per settlement, got {settlementLines.Length}");
using (var settlement = JsonDocument.Parse(settlementLines[0]))
{
    var root = settlement.RootElement;
    if (root.GetProperty("settlement_id").GetString() != "s-1" ||
        root.GetProperty("condition_id").GetString() != "c-1" ||
        root.GetProperty("winning_side").GetString() != "NO" ||
        !root.GetProperty("won").GetBoolean() ||
        root.GetProperty("source").GetString() != "test-source" ||
        root.GetProperty("resolution_raw").GetString() != "{\"closed\":true}" ||
        root.GetProperty("payout_usd").GetDouble() != 5 ||
        root.GetProperty("pnl_usd").GetDouble() != 4)
        throw new Exception("Settlement ledger row lost its evidence");
}
Directory.Delete(heldDir, true);

var journalDir = Path.Combine(Path.GetTempPath(), $"polymarket-journal-{Guid.NewGuid()}");
var journal = new OrderJournal(journalDir);
var intentId = journal.Begin(new PendingOrderRecord { Kind = "BUY", ConditionId = "c", Side = "YES" });
journal.Submitted(intentId, "order-1");
journal.Filled(intentId, new OrderFill("MATCHED", 2, 1, .5));
var pendingOrders = new OrderJournal(journalDir).Pending();
if (pendingOrders.Count != 1 || pendingOrders[0].OrderId != "order-1")
    throw new Exception("Pending order journal failed");
Near(2, pendingOrders[0].FillShares);
var appliedPortfolio = new Portfolio(new BotConfig { InitialBankroll = 10 }, loggerFactory.CreateLogger<Portfolio>());
appliedPortfolio.MarkOrderApplied("order-1");
PersistenceService.SaveSnapshot(appliedPortfolio.Snapshot(), journalDir);
var resumedPortfolio = new Portfolio(new BotConfig { InitialBankroll = 10 }, loggerFactory.CreateLogger<Portfolio>(),
    PersistenceService.LoadSnapshot(journalDir));
if (!resumedPortfolio.HasAppliedOrder("order-1")) throw new Exception("Applied order id was not persisted");
journal.Complete(intentId);
if (journal.Pending().Count != 0) throw new Exception("Pending order completion failed");
Directory.Delete(journalDir, true);

using (var geoblockHttp = new HttpClient(new StaticResponseHandler(
    """{"blocked":true,"country":"US","region":"NY"}""")))
{
    var geoblock = await TradingSafety.CheckGeoblockAsync(geoblockHttp);
    if (!geoblock.Blocked || geoblock.Country != "US") throw new Exception("Geoblock startup check failed");
}
var rejectedJournalDir = Path.Combine(Path.GetTempPath(), $"polymarket-rejected-{Guid.NewGuid()}");
var rejectedJournal = new OrderJournal(rejectedJournalDir);
var rejectedIntent = rejectedJournal.Begin(new PendingOrderRecord { Kind = "BUY", ConditionId = "c", Side = "YES" });
try
{
    TradingSafety.HandleDefinitiveRejection(rejectedJournal, rejectedIntent,
        new ClobOrderRejectedException(System.Net.HttpStatusCode.Forbidden, "Trading restricted in your region"));
    throw new Exception("Forbidden order rejection should stop trading");
}
catch (TradingBlockedException) { }
if (rejectedJournal.Pending().Count != 0) throw new Exception("Rejected order intent was not removed");
var badRequestIntent = rejectedJournal.Begin(new PendingOrderRecord { Kind = "BUY", ConditionId = "c", Side = "YES" });
TradingSafety.HandleDefinitiveRejection(rejectedJournal, badRequestIntent,
    new ClobOrderRejectedException(System.Net.HttpStatusCode.BadRequest, "invalid order"));
if (rejectedJournal.Pending().Count != 0) throw new Exception("Definitive 400 intent was not removed");
Directory.Delete(rejectedJournalDir, true);

var clobCapture = new ClobV2CaptureHandler();
using (var clobHttp = new HttpClient(clobCapture))
{
    var clob = new ClobApiClient(new BotConfig
    {
        ClobHost = "https://clob.test",
        PolymarketPrivateKey = "0xac0974bec39a17e36ba4a6b4d238ff944bacb478cbed5efcae784d7bf4f2ff80",
        PolymarketChainId = 137,
        PolymarketSignatureType = 1,
        PolymarketApiKey = "owner",
        PolymarketApiSecret = "dGVzdA==",
        PolymarketApiPassphrase = "pass",
        ExchangeAddress = "0xE111180000d2663C0091e4f400237545B87B996B",
        NegRiskExchangeAddress = "0xe2222d279d744050d28e00520010520000310F59",
    }, clobHttp, loggerFactory.CreateLogger<ClobApiClient>());
    if (await clob.PostMarketBuyOrderAsync("1234", 3, .5, CancellationToken.None) is null)
        throw new Exception("V2 order request was not posted");
}
using (var body = JsonDocument.Parse(clobCapture.OrderBody ?? throw new Exception("Order body was not captured")))
{
    var order = body.RootElement.GetProperty("order");
    foreach (var field in new[] { "timestamp", "metadata", "builder" })
        if (!order.TryGetProperty(field, out _)) throw new Exception($"V2 order field missing: {field}");
    foreach (var legacy in new[] { "taker", "nonce", "feeRateBps" })
        if (order.TryGetProperty(legacy, out _)) throw new Exception($"Legacy V1 order field remains: {legacy}");
    if (!body.RootElement.TryGetProperty("postOnly", out var postOnly) || postOnly.GetBoolean())
        throw new Exception("V2 postOnly=false missing");
    if (!body.RootElement.TryGetProperty("deferExec", out var deferExec) || deferExec.GetBoolean())
        throw new Exception("V2 deferExec=false missing");
    var signature = order.GetProperty("signature").GetString() ?? "";
    if (signature.Length != 132)
        throw new Exception("V2 POLY_PROXY signature is not a 65-byte EIP-712 signature");
}

var invalidJsonConfig = new BotConfig
{
    AiProvider = "openai",
    OpenAiApiKey = "test",
    EnsembleSize = 1,
    ApiPricing = "openai=1/2",
};
using var invalidJsonHttp = new HttpClient(new StaticResponseHandler(
    """{"choices":[{"message":{"content":"not json"}}],"usage":{"prompt_tokens":1000000,"completion_tokens":500000}}"""));
var invalidJsonEstimator = new Estimator(invalidJsonConfig, invalidJsonHttp,
    loggerFactory.CreateLogger<Estimator>());
if (await invalidJsonEstimator.EstimateAsync(watchMarket) is not null)
    throw new Exception("Invalid model JSON should not produce an estimate");
Near(2, invalidJsonEstimator.LastApiCostUsd);

using var outOfRangeHttp = new HttpClient(new StaticResponseHandler(
    """{"choices":[{"message":{"content":"{\"probability\":70,\"reasoning\":\"percent\"}"}}],"usage":{"prompt_tokens":1,"completion_tokens":1}}"""));
var outOfRangeEstimator = new Estimator(invalidJsonConfig, outOfRangeHttp,
    loggerFactory.CreateLogger<Estimator>());
if (await outOfRangeEstimator.EstimateAsync(watchMarket) is not null)
    throw new Exception("Out-of-range model probability should be rejected");

// One surviving estimate out of a configured ensemble is not a consensus. It must
// never be traded as if confidence were 1.0 — that subtracted 100pp from every
// edge (fair 34% vs market 34% logged as edge=-102%) instead of skipping.
using (var singleShotHttp = new HttpClient(new SingleShotResponseHandler(
    """{"choices":[{"message":{"content":"{\"probability\":0.34,\"reasoning\":\"only provider left\"}"}}],"usage":{"prompt_tokens":1,"completion_tokens":1}}""")))
{
    var singleEstimator = new Estimator(new BotConfig
    {
        AiProvider = "openai", OpenAiApiKey = "test", EnsembleSize = 3,
        UncertaintyEdgeMultiplier = 1,
    }, singleShotHttp, loggerFactory.CreateLogger<Estimator>());
    if (await singleEstimator.EstimateAsync(watchMarket) is not null)
        throw new Exception("A single usable estimate must not become a tradeable consensus");
    if (singleEstimator.LastRejectedReason != "single_estimate")
        throw new Exception($"Single estimate rejection reason missing: {singleEstimator.LastRejectedReason}");
    if (singleEstimator.LastRejectedEstimate?.RawEstimates.Count != 1)
        throw new Exception("Single estimate must stay in the calibration journal");
}

var formatCapture = new RequestCaptureHandler();
Estimate? formatEstimate;
using (var formatHttp = new HttpClient(formatCapture))
{
    var formatEstimator = new Estimator(invalidJsonConfig, formatHttp,
        loggerFactory.CreateLogger<Estimator>());
    formatEstimate = await formatEstimator.EstimateAsync(watchMarket);
    if (formatEstimate is null)
        throw new Exception("Structured-output request did not produce an estimate");
}
using (var requestBody = JsonDocument.Parse(formatCapture.RequestBody
    ?? throw new Exception("Estimator request body was not captured")))
{
    if (requestBody.RootElement.GetProperty("response_format").GetProperty("type").GetString() != "json_object")
        throw new Exception("OpenAI-compatible request must require JSON output");
    var messages = requestBody.RootElement.GetProperty("messages");
    var prompt = messages[0].GetProperty("content").GetString() + "\n\n" +
        messages[1].GetProperty("content").GetString();
    var expectedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt))).ToLowerInvariant();
    if (formatEstimate.PromptVersion != "probability-v2" ||
        formatEstimate.PromptSha256 != expectedHash ||
        formatEstimate.ProviderModels.GetValueOrDefault("openai") != invalidJsonConfig.OpenAiModel)
        throw new Exception("Estimator prompt/model provenance is incomplete");
}

var geminiFormatCapture = new RequestCaptureHandler();
using (var formatHttp = new HttpClient(geminiFormatCapture))
{
    var formatEstimator = new Estimator(new BotConfig
    {
        AiProvider = "gemini", GeminiApiKey = "test", EnsembleSize = 1,
    }, formatHttp, loggerFactory.CreateLogger<Estimator>());
    if (await formatEstimator.EstimateAsync(watchMarket) is null)
        throw new Exception("Gemini structured-output request did not produce an estimate");
}
using (var requestBody = JsonDocument.Parse(geminiFormatCapture.RequestBody
    ?? throw new Exception("Gemini request body was not captured")))
{
    var generation = requestBody.RootElement.GetProperty("generationConfig");
    if (generation.GetProperty("responseMimeType").GetString() != "application/json" ||
        generation.GetProperty("responseSchema").GetProperty("required")[0].GetString() != "probability")
        throw new Exception("Gemini request must require the probability JSON schema");
}

var failingProvider = new StatusResponseHandler(HttpStatusCode.InternalServerError);
using (var failingHttp = new HttpClient(failingProvider))
{
    var circuitEstimator = new Estimator(invalidJsonConfig, failingHttp,
        loggerFactory.CreateLogger<Estimator>());
    for (var attempt = 0; attempt < 4; attempt++)
        if (await circuitEstimator.EstimateAsync(watchMarket) is not null)
            throw new Exception("Failed provider unexpectedly produced an estimate");
}
if (failingProvider.RequestCount != 3)
    throw new Exception($"Provider circuit should open after 3 failures, got {failingProvider.RequestCount} requests");

using (var logBuffer = new MemoryStream())
using (var logWriter = new StreamWriter(logBuffer, System.Text.Encoding.UTF8, leaveOpen: true) { AutoFlush = true })
using (var structuredLoggerFactory = LoggerFactory.Create(builder =>
    builder.AddProvider(new JsonFileLoggerProvider(logWriter))))
{
    var structuredLog = structuredLoggerFactory.CreateLogger("selftest");
    using (structuredLog.BeginScope(new Dictionary<string, object?> { ["run_id"] = "run-1" }))
        structuredLog.LogInformation("Cycle {Cycle} complete", 7);
    logWriter.Flush();
    logBuffer.Position = 0;
    using var logJson = JsonDocument.Parse(new StreamReader(logBuffer).ReadToEnd());
    var properties = logJson.RootElement.GetProperty("properties");
    if (properties.GetProperty("run_id").GetString() != "run-1" ||
        properties.GetProperty("Cycle").GetInt32() != 7)
        throw new Exception("Structured logger dropped scope or message properties");
}
var untrackedEstimator = new Estimator(new BotConfig
{
    AiProvider = "openai", OpenAiApiKey = "test", EnsembleSize = 1,
    ApiPricing = "openai=1/2", LlmCostTrackingEnabled = false,
}, new HttpClient(new StaticResponseHandler(
    """{"choices":[{"message":{"content":"not json"}}],"usage":{"prompt_tokens":1000000,"completion_tokens":500000}}""")),
    loggerFactory.CreateLogger<Estimator>());
if (await untrackedEstimator.EstimateAsync(watchMarket) is not null || untrackedEstimator.LastApiCostUsd != 0)
    throw new Exception("Disabled LLM cost tracking still recorded spend");

Near(.6, WeatherEstimator.ProbabilityForRange([79.4, 79.6, 80.4, 81.4, 81.6], 80, 81));
Near(2.0 / 3, WeatherEstimator.ProbabilityForRange([72.4, 73.4, 73.6], null, 73));
Near(2.0 / 3, WeatherEstimator.ProbabilityForRange([91.4, 91.6, 92.4], 92, null));

var weatherDay = DateOnly.FromDateTime(DateTime.UtcNow);
var weatherMarket = new MarketInfo
{
    ConditionId = "weather", Question = $"Will the highest temperature in NYC be between 80-81°F on {weatherDay:MMMM d}?",
    Slug = "nyc-temperature", TokenIdYes = "yes", TokenIdNo = "no", OutcomeYesPrice = .5, OutcomeNoPrice = .5,
    Category = "weather", EventTitle = "NYC daily temperature",
    Description = "https://www.weather.gov/wrh/timeseries?site=klga",
    EndDate = weatherDay.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).ToString("o"),
};
var weatherHandler = new WeatherMergeHandler();
using (var weatherHttp = new HttpClient(weatherHandler))
{
    var weatherEstimator = new Estimator(new BotConfig
    {
        AiProvider = "openai", OpenAiApiKey = "test", EnsembleSize = 1,
        WeatherEstimatorEnabled = true,
    }, weatherHttp, loggerFactory.CreateLogger<Estimator>());
    var weatherEstimate = await weatherEstimator.EstimateAsync(weatherMarket)
        ?? throw new Exception("Weather-enabled estimator returned no result");
    if (!weatherEstimate.ProviderEstimates.ContainsKey(WeatherEstimator.ProviderName) ||
        weatherEstimate.ProviderModels.GetValueOrDefault(WeatherEstimator.ProviderName) != WeatherEstimator.ModelName)
        throw new Exception("Weather estimate was not merged with provider provenance");
    if (!weatherHandler.SawTimezoneAuto)
        throw new Exception("Weather estimator must request local-day aggregation with timezone=auto");
}

var concurrentHandler = new ConcurrentResponseHandler();
using var concurrentHttp = new HttpClient(concurrentHandler);
var concurrentEstimator = new Estimator(new BotConfig
{
    MultiProvider = true,
    EnsembleSize = 2,
    OpenAiApiKey = "test",
    GeminiApiKey = "test",
}, concurrentHttp, loggerFactory.CreateLogger<Estimator>());
if (await concurrentEstimator.EstimateAsync(watchMarket) is null)
    throw new Exception("Concurrent estimator returned no result");
if (concurrentHandler.MaxActive < 2)
    throw new Exception("Provider requests did not overlap");

var bookHandler = new BookResponseHandler();
using var bookHttp = new HttpClient(bookHandler);
var quoteScanner = new MarketScanner(new BotConfig { ClobHost = "https://clob.test" }, bookHttp,
    loggerFactory.CreateLogger<MarketScanner>());
var quotePositions = Enumerable.Range(0, 3).Select(i => new Position
{
    ConditionId = $"q{i}", Question = "q", Side = Side.YES, TokenId = $"t{i}", EntryPrice = .5,
    SizeUsd = 5, Shares = 10, CurrentPrice = .4, Category = "x",
}).ToList();
if ((await quoteScanner.GetSellQuotesAsync(quotePositions)).Count != 3 || bookHandler.MaxActive < 2)
    throw new Exception("Position quote requests did not overlap");
if ((await quoteScanner.CheckMarketResolutionsAsync(["a", "b", "c"])).Count != 3 || bookHandler.MaxActive < 2)
    throw new Exception("Resolution requests did not overlap");

var eventPortfolio = new Portfolio(new BotConfig
{
    InitialBankroll = 100, MaxEventExposurePct = .30,
    MaxCategoryExposurePct = 1, MaxTotalExposurePct = 1,
}, loggerFactory.CreateLogger<Portfolio>());
eventPortfolio.OpenPosition(new Position
{
    ConditionId = "held", Question = "held", Side = Side.YES, TokenId = "held",
    EntryPrice = .5, SizeUsd = 20, Shares = 40, CurrentPrice = .5,
    Category = "politics", EventTitle = "Election 2028",
});
var eventMarket = new MarketInfo
{
    ConditionId = "new", Question = "new", Slug = "", TokenIdYes = "yes", TokenIdNo = "no",
    OutcomeYesPrice = .5, OutcomeNoPrice = .5, Category = "politics", EventTitle = " election 2028 ",
};
var eventSignal = new Signal
{
    Market = eventMarket, Estimate = watchEstimate, Side = Side.YES, Edge = .2,
    MarketPrice = .5, ExecutionPrice = .5, KellyFraction = .1, PositionSizeUsd = 15, ExpectedValue = 3,
};
if (eventPortfolio.CheckRisk(eventSignal)) throw new Exception("Correlated event exposure was not blocked");
var unrelatedSignal = new Signal
{
    Market = new MarketInfo
    {
        ConditionId = "other", Question = "other", Slug = "", TokenIdYes = "yes", TokenIdNo = "no",
        OutcomeYesPrice = .5, OutcomeNoPrice = .5, Category = "politics", EventTitle = "Different event",
    },
    Estimate = watchEstimate, Side = Side.YES, Edge = .2, MarketPrice = .5,
    ExecutionPrice = .5, KellyFraction = .1, PositionSizeUsd = 15, ExpectedValue = 3,
};
if (!eventPortfolio.CheckRisk(unrelatedSignal)) throw new Exception("Different event was incorrectly blocked");

// External-close accounting: unresolved intent + vanished tokens must NOT write a realized loss.
var externalPortfolio = new Portfolio(new BotConfig { InitialBankroll = 10 }, loggerFactory.CreateLogger<Portfolio>());
externalPortfolio.OpenPosition(new Position
{
    ConditionId = "manual-sell", Question = "Manual sell", Side = Side.NO, TokenId = "tok-manual",
    EntryPrice = .76, SizeUsd = 4.15, Shares = 5.46, CurrentPrice = .92, UnrealizedPnl = .87, Category = "x",
});
var pnlBeforeExternal = externalPortfolio.TotalRealizedPnl;
var bankrollBeforeExternal = externalPortfolio.Bankroll;
externalPortfolio.CloseExternalPosition("manual-sell");
if (externalPortfolio.Positions.Count != 0) throw new Exception("External close should remove the position");
if (Math.Abs(externalPortfolio.TotalRealizedPnl - pnlBeforeExternal) > 1e-9)
    throw new Exception("External close must not write a realized loss");
if (Math.Abs(externalPortfolio.Bankroll - bankrollBeforeExternal) > 1e-9)
    throw new Exception("External close must not adjust bankroll directly");

var ghostPortfolio = new Portfolio(new BotConfig { InitialBankroll = 10 }, loggerFactory.CreateLogger<Portfolio>());
ghostPortfolio.OpenPosition(new Position
{
    ConditionId = "true-ghost", Question = "True ghost", Side = Side.NO, TokenId = "tok-ghost",
    EntryPrice = .5, SizeUsd = 5, Shares = 10, CurrentPrice = .4, UnrealizedPnl = -1, Category = "x",
});
ghostPortfolio.RemoveGhostPosition("true-ghost");
if (Math.Abs(ghostPortfolio.TotalRealizedPnl - (-5)) > 1e-9)
    throw new Exception("Ghost removal must still write the full cost-basis loss");

// Lost-response SELL recovery: a resting order must be swept, tokens-held means
// no fill, the intent closes and the bot resumes.
var recoveryDir = Path.Combine(Path.GetTempPath(), $"polymarket-recovery-{Guid.NewGuid()}");
Directory.CreateDirectory(recoveryDir);
var recoveryPortfolio = new Portfolio(new BotConfig { InitialBankroll = 10 }, loggerFactory.CreateLogger<Portfolio>());
recoveryPortfolio.OpenPosition(new Position
{
    ConditionId = "rec", Question = "Rec", Side = Side.NO, TokenId = "tok-rec",
    EntryPrice = .47, SizeUsd = 4.50, Shares = 9.58, CurrentPrice = .973, UnrealizedPnl = .48, Category = "x",
});
File.WriteAllText(Path.Combine(recoveryDir, "pending-orders.json"),
    "{\"intent-1\":{\"intent_id\":\"intent-1\",\"kind\":\"SELL\",\"condition_id\":\"rec\",\"side\":\"NO\",\"token_id\":\"tok-rec\",\"requested\":9.58,\"limit_price\":0.973,\"created_at\":1}}");
var recoveryHandler = new LostResponseOrderHandler();
using (var recoveryHttp = new HttpClient(recoveryHandler))
{
    var recClob = new ClobApiClient(new BotConfig
    {
        ClobHost = "https://clob.test",
        PolymarketPrivateKey = "0xac0974bec39a17e36ba4a6b4d238ff944bacb478cbed5efcae784d7bf4f2ff80",
        PolymarketChainId = 137,
        PolymarketSignatureType = 1,
        PolymarketApiKey = "owner",
        PolymarketApiSecret = "dGVzdA==",
        PolymarketApiPassphrase = "pass",
    }, recoveryHttp, loggerFactory.CreateLogger<ClobApiClient>());
    var recTrader = new LiveTrader(recClob, loggerFactory.CreateLogger<LiveTrader>(), recoveryDir);
    if (!await recTrader.RecoverPendingOrdersAsync(recoveryPortfolio, recoveryDir, CancellationToken.None))
        throw new Exception("Recovery must resolve a lost-response SELL with tokens held after sweeping resting orders");
    if (new OrderJournal(recoveryDir).Pending().Count != 0)
        throw new Exception("Recovered intent was not closed");
    if (recoveryPortfolio.Positions.Count != 1)
        throw new Exception("Tokens-held recovery must keep the tracked position");
    if (!recoveryHandler.Cancelled) throw new Exception("Resting order was not cancelled");
}
Directory.Delete(recoveryDir, true);

// Transport circuit breaker across restarts: run 1 fails a SELL POST (unknown
// outcome); run 2 recovers the intent, retries the exit and fails again — the
// breaker opens and persists; run 3 loads it and refuses without POSTing.
var breakerDir = Path.Combine(Path.GetTempPath(), $"polymarket-breaker-{Guid.NewGuid()}");
Directory.CreateDirectory(breakerDir);
var breakerHandler = new TransportFailureOrderHandler();
using (var breakerHttp = new HttpClient(breakerHandler))
{
    LiveTrader MakeBreakerTrader() => new(
        new ClobApiClient(new BotConfig
        {
            ClobHost = "https://clob.test",
            PolymarketPrivateKey = "0xac0974bec39a17e36ba4a6b4d238ff944bacb478cbed5efcae784d7bf4f2ff80",
            PolymarketChainId = 137,
            PolymarketSignatureType = 1,
            PolymarketApiKey = "owner",
            PolymarketApiSecret = "dGVzdA==",
            PolymarketApiPassphrase = "pass",
        }, breakerHttp, loggerFactory.CreateLogger<ClobApiClient>()),
        loggerFactory.CreateLogger<LiveTrader>(), breakerDir);
    var breakerPortfolio = new Portfolio(new BotConfig { InitialBankroll = 10 }, loggerFactory.CreateLogger<Portfolio>());
    breakerPortfolio.OpenPosition(new Position
    {
        ConditionId = "brk", Question = "Brk", Side = Side.NO, TokenId = "tok-brk",
        EntryPrice = .5, SizeUsd = 5, Shares = 10, CurrentPrice = .92,
        UnrealizedPnl = .42, Category = "x", LiquidationLimitPrice = .92,
    });
    ExitSignal BrkSignal() => new()
    {
        Position = breakerPortfolio.Positions[0], ExitReason = "take_profit",
        CurrentPrice = .92, UnrealizedPnl = .42, PnlPct = .42 / 5,
    };

    var traderA = MakeBreakerTrader();
    if (await traderA.ExecuteSellAsync(BrkSignal(), breakerPortfolio) is not null)
        throw new Exception("Run 1 unknown-outcome SELL must not return a trade");
    if (traderA.IsDegraded) throw new Exception("Breaker must stay closed after run 1's single unknown outcome");

    var traderB = MakeBreakerTrader(); // fresh instance = restart
    if (!await traderB.RecoverPendingOrdersAsync(breakerPortfolio, breakerDir, CancellationToken.None))
        throw new Exception("Recovery of run 1's lost-response intent must close it and resume");
    if (await traderB.ExecuteSellAsync(BrkSignal(), breakerPortfolio) is not null)
        throw new Exception("Run 2 retry SELL must not return a trade");
    if (!traderB.IsDegraded)
        throw new Exception("Circuit breaker must open after run 2's retry also returned an unknown outcome");

    var traderC = MakeBreakerTrader(); // restart again
    if (!traderC.IsDegraded) throw new Exception("Open breaker must survive a restart via transport-breaker.json");
    var postsAfterTwo = breakerHandler.OrderPosts;
    if (await traderC.ExecuteSellAsync(BrkSignal(), breakerPortfolio) is not null)
        throw new Exception("Breaker-open SELL must be refused");
    if (breakerHandler.OrderPosts != postsAfterTwo)
        throw new Exception("Breaker-open SELL must not touch the transport");
    if (new OrderJournal(breakerDir).Pending().Count != 1)
        throw new Exception("Run 2's unknown-outcome intent must remain pending for recovery");
}
Directory.Delete(breakerDir, true);

// ── TradeAnalysis.StableConsensus: UNSTABLE provider excluded from consensus ──
{
    var scored = new List<(string Provider, double Mean)>
    {
        ("anthropic", 0.04), ("azure_openai", 0.39), ("custom", 0.20), ("jev", 0.05),
    };
    var history = new Dictionary<string, List<double>>
    {
        ["custom"] = new() { 0.39, 0.22, 0.39, 0.20 },
        ["anthropic"] = new() { 0.04, 0.05, 0.04, 0.05 },
    };
    var (consensus, excluded) = TradeAnalysis.StableConsensus(scored, history);
    if (excluded.Count != 1 || !excluded[0].StartsWith("custom"))
        throw new Exception("StableConsensus exclusion failed");
    if (consensus.Count != 3 || consensus.Any(c => c.Provider == "custom"))
        throw new Exception("StableConsensus kept an unstable provider");
    var allUnstable = new Dictionary<string, List<double>>();
    foreach (var k in scored.Select(s => s.Provider)) allUnstable[k] = new() { 0.1, 0.9, 0.1, 0.9 };
    var (cons2, ex2) = TradeAnalysis.StableConsensus(scored, allUnstable);
    if (cons2.Count != 4 || ex2.Count != 0)
        throw new Exception("StableConsensus degenerate fallback failed");
}

// ── TradeAnalysis: echo / independent / unstable classification + verdicts ──
{
    var estimates = new Dictionary<string, double>
    {
        ["anthropic"] = 0.04, ["azure_openai"] = 0.39, ["custom"] = 0.20, ["jev"] = 0.05,
    };
    var history = new Dictionary<string, List<double>>
    {
        ["custom"] = new() { 0.39, 0.22, 0.39, 0.20 },
        ["anthropic"] = new() { 0.04, 0.05, 0.04, 0.05 },
    };
    var (providers, verdicts) = TradeAnalysis.Analyze(0.385, estimates, history, 78_582, 18_156);
    var byName = providers.ToDictionary(p => p.Provider);
    if (byName["azure_openai"].Classification != "ECHO")
        throw new Exception("TradeAnalysis echo classification failed");
    if (byName["anthropic"].Classification != "INDEPENDENT" || byName["jev"].Classification != "INDEPENDENT")
        throw new Exception("TradeAnalysis independent classification failed");
    if (!byName["custom"].Classification.StartsWith("UNSTABLE"))
        throw new Exception("TradeAnalysis unstable classification failed");
    if (!verdicts.Any(v => v.Contains("PRIOR_VS_MARKET")))
        throw new Exception("TradeAnalysis PRIOR_VS_MARKET verdict failed");
    if (verdicts.Any(v => v.Contains("THIN_MARKET")))
        throw new Exception("TradeAnalysis thin-market false positive (volume is deep)");
    if (!verdicts.Any(v => v.Contains("UNSTABLE: custom")))
        throw new Exception("TradeAnalysis unstable verdict failed");
}

// ── ResearchJudge: verdict parsing ─────────────────────────────────────────
{
    var ok = ResearchJudge.ParseVerdict("{\"verdict\":\"DENY\",\"confidence\":0.9,\"reason\":\"event already happened\"}", 8);
    if (ok.Verdict != "DENY" || Math.Abs(ok.Confidence - 0.9) > 1e-9 || ok.NewsCount != 8)
        throw new Exception("ResearchJudge DENY parse failed");
    var confirm = ResearchJudge.ParseVerdict("Sure! {\"verdict\":\"CONFIRM\",\"confidence\":0.7,\"reason\":\"news supports\"}", 5);
    if (confirm.Verdict != "CONFIRM") throw new Exception("ResearchJudge CONFIRM parse (embedded prose) failed");
    var unclear = ResearchJudge.ParseVerdict("I cannot answer in JSON.", 3);
    if (unclear.Verdict != "UNCLEAR") throw new Exception("ResearchJudge garbage fallback failed");
    var badverdict = ResearchJudge.ParseVerdict("{\"verdict\":\"MAYBE\",\"confidence\":2.0,\"reason\":\"x\"}", 2);
    if (badverdict.Verdict != "UNCLEAR" || Math.Abs(badverdict.Confidence - 1.0) > 1e-9)
        throw new Exception("ResearchJudge invalid-verdict clamping failed");

    // A "not enough balance / allowance" rejection carries the exchange's own balance:
    // cycle 17 sized four $1.91-1.98 orders against $1.896 and every one was rejected.
    var rejection = new ClobOrderRejectedException(System.Net.HttpStatusCode.BadRequest,
        "{\"error\":\"not enough balance / allowance: the balance is not enough -\\u003e " +
        "balance: 1896223, order amount: 1911280\"}");
    if (rejection.ExchangeBalanceUsd is not { } exchangeBalance ||
        Math.Abs(exchangeBalance - 1.896223) > 1e-9)
        throw new Exception($"CLOB rejection must expose the exchange balance, got {rejection.ExchangeBalanceUsd}");
    var noBalanceRejection = new ClobOrderRejectedException(System.Net.HttpStatusCode.BadRequest,
        "{\"error\":\"something else entirely\"}");
    if (noBalanceRejection.ExchangeBalanceUsd is not null)
        throw new Exception("CLOB rejection without a balance must not invent one");

    // The price rounds up to the tick, so the token count must be capped to the
    // cash: 5.02 tokens at 0.378 costs $1.8976 against a $1.8963 balance.
    var cappedTaker = ClobApiClient.ClampTakerToCash(5_020_000, 378, 1000, 1.8963);
    if (cappedTaker != 5_010_000)
        throw new Exception($"ClampTakerToCash must cap 5.02 tokens to 5.01, got {cappedTaker}");
    if (cappedTaker * 378 / 1000 > 1_896_300)
        throw new Exception("Clamped order still costs more than the balance");
    if (ClobApiClient.ClampTakerToCash(3_000_000, 378, 1000, 1.8963) != 3_000_000)
        throw new Exception("ClampTakerToCash must not enlarge an affordable order");

    // Order sizes must floor to cents: cycle 79's "balance: 1489223, order amount:
    // 1489400" came from Math.Round(1.489223, 2) = 1.49, which the CLOB rejected.
    if (Math.Abs(Portfolio.FloorToCents(1.489223) - 1.48) > 1e-9)
        throw new Exception($"FloorToCents(1.489223) should be 1.48, got {Portfolio.FloorToCents(1.489223)}");
    if (Portfolio.FloorToCents(1.489223) > 1.489223)
        throw new Exception("FloorToCents must never exceed its input");

    // Fee-enabled markets also reject when the cash does not cover the taker fee:
    // "balance: 4861373, order amount: 4860000, fee estimate: 29160" (Variational,
    // cycle 2). The fee rate is learned from that rejection and reserved in sizes.
    var feeBody = "{\"error\":\"not enough balance / allowance: the balance is not enough " +
                  "to cover the fee estimate -\\u003e balance: 4861373, order amount: 4860000, " +
                  "fee estimate: 29160, required total: 4889160\"}";
    var feeRate = ClobApiClient.ParseFeeRate(feeBody);
    if (Math.Abs(feeRate - 0.006) > 1e-9)
        throw new Exception($"ParseFeeRate should read 29160/4860000 = 0.006, got {feeRate}");
    if (ClobApiClient.ParseFeeRate("{\"error\":\"something else\"}") != 0)
        throw new Exception("ParseFeeRate must return 0 when no fee estimate is reported");
    if (Math.Abs((4.861373 / (1.0 + feeRate)) - 4.832) > 0.0005)
        throw new Exception("A fee-aware size must leave room for the 0.6% taker fee");

    // The judge must read the side price and the side fair on the same scale: a NO
    // entry at 0.17 next to a YES fair of 61.7% let it reason about a 15% YES market
    // and call a NO buy "supporting" numbers it had never been given.
    var judgeMarket = new MarketInfo
    {
        ConditionId = "judge", Question = "judge?", Slug = "judge",
        TokenIdYes = "y", TokenIdNo = "n", OutcomeYesPrice = .15, OutcomeNoPrice = .85,
    };
    var judgePrompt = (string)typeof(ResearchJudge)
        .GetMethod("BuildJudgePrompt", BindingFlags.NonPublic | BindingFlags.Static)!
        .Invoke(null, [judgeMarket, .17, .6167, "NO", new List<NewsItem>(), null])!;
    if (!judgePrompt.Contains($"fair for NO: {(1 - .6167):P1}") ||
        !judgePrompt.Contains("Market prices: YES") ||
        !judgePrompt.Contains("Our fair probabilities: YES"))
        throw new Exception("ResearchJudge prompt mixes the NO price with the YES fair");
    if (!judgePrompt.Contains("buying NO is a loss"))
        throw new Exception("ResearchJudge prompt does not explain a resolved YES against a NO buy");

    // A ranking from October cannot settle a question that resolves on December 31:
    // the "already happened" rule only applies to markets resolving within a week.
    var farPrompt = (string)typeof(ResearchJudge)
        .GetMethod("BuildJudgePrompt", BindingFlags.NonPublic | BindingFlags.Static)!
        .Invoke(null, [judgeMarket, .17, .6167, "NO", new List<NewsItem>(), 60.0])!;
    if (farPrompt.Contains("buying NO is a loss") || farPrompt.Contains("so the event already happened settles"))
        throw new Exception("a far market must not get the already-happened rule");
    if (!farPrompt.Contains("still in the future") || !farPrompt.Contains("stale evidence"))
        throw new Exception("a far market must be told its outcome is in the future and stale news is weak");
    var nearPrompt = (string)typeof(ResearchJudge)
        .GetMethod("BuildJudgePrompt", BindingFlags.NonPublic | BindingFlags.Static)!
        .Invoke(null, [judgeMarket, .17, .6167, "NO", new List<NewsItem>(), 2.0])!;
    if (!nearPrompt.Contains("buying NO is a loss") || nearPrompt.Contains("still in the future"))
        throw new Exception("a near market must keep the already-happened rule");
    if (ResearchJudge.DaysToResolution("2027-01-31") is not { } farDays || farDays < 30)
        throw new Exception($"an end date 30+ days out must read as far away, got {ResearchJudge.DaysToResolution("2027-01-31")}");
    if (ResearchJudge.DaysToResolution("") is not null)
        throw new Exception("an unknown end date must stay unknown");

    // The judge was re-asked up to 49 times about one market in a day: a cached
    // verdict answers for six hours, expires after it, and a DENY keeps blocking.
    var cacheDir = Path.Combine(Path.GetTempPath(), "hermes-verdict-" + Guid.NewGuid().ToString("N"));
    var cache = new ResearchVerdictCache(Path.Combine(cacheDir, "research-verdicts.json"), 6.0);
    if (cache.TryGet("m|NO", 1_700_000_000.0) is not null)
        throw new Exception("an empty verdict cache must miss");
    cache.Store("m|NO", new ResearchVerdict("DENY", 0.82, "event already happened", 7), 1_700_000_000.0);
    var hit = cache.TryGet("m|NO", 1_700_000_000.0 + 5 * 3600);
    if (hit is not { Verdict: "DENY" } || hit.NewsCount != 7)
        throw new Exception($"a five-hour-old DENY must be served from the cache, got {hit?.Verdict}");
    if (cache.TryGet("m|NO", 1_700_000_000.0 + 7 * 3600) is not null)
        throw new Exception("a verdict older than six hours must not be served");
    if (cache.TryGet("m|YES", 1_700_000_000.0) is not null)
        throw new Exception("the cache must key on the side, not only the market");
    cache.Store("m|NO", new ResearchVerdict("CONFIRM", 0.6, "news supports it", 4), 1_700_000_000.0 + 3600);
    if (cache.TryGet("m|NO", 1_700_000_000.0 + 3600) is not { Verdict: "CONFIRM" })
        throw new Exception("a newer verdict must replace the older one");
    var reloaded = new ResearchVerdictCache(Path.Combine(cacheDir, "research-verdicts.json"), 6.0);
    if (reloaded.TryGet("m|NO", 1_700_000_000.0 + 3600) is not { Verdict: "CONFIRM" })
        throw new Exception("a verdict must survive a restart on disk");
    Directory.Delete(cacheDir, true);
}

// End-to-end paper cycle: Gamma scan -> CLOB book -> estimate -> buy -> resolution -> restart.
// Only the HTTP layer is faked; the scanner, estimator, portfolio, paper trader and
// persistence are the production classes.
{
    var e2eDir = Path.Combine(Path.GetTempPath(), $"hermes-e2e-{Guid.NewGuid():N}");
    var e2eCondition = "0x" + new string('a', 64);
    var e2eHandler = new E2eHandler { ConditionId = e2eCondition };
    using var e2eHttp = new HttpClient(e2eHandler);
    var e2eConfig = new BotConfig
    {
        DataDir = e2eDir, InitialBankroll = 1000, AiProvider = "openai",
        OpenAiApiKey = "e2e-test-key", OpenAiApiHost = "https://e2e.test",
        GammaApiHost = "https://e2e.test", ClobHost = "https://e2e.test",
        EnsembleSize = 1, MultiProvider = false, AnthropicEnabled = false,
        GeminiEnabled = false, OpenRouterEnabled = false, AzureOpenAiEnabled = false,
        JevEnabled = false, CustomEnabled = false, MinEdge = 0.05,
        KellyFraction = 0.15, MaxPositionPct = 0.15, ResearchJudgeEnabled = false,
        KalshiShadowEnabled = false, WalletFlowShadowEnabled = false, BookStreamEnabled = false,
    };
    var e2eScanner = new MarketScanner(e2eConfig, e2eHttp, loggerFactory.CreateLogger<MarketScanner>());
    var e2eMarkets = await e2eScanner.ScanAsync();
    if (e2eMarkets.Count != 1 || e2eMarkets[0].ConditionId != e2eCondition)
        throw new Exception($"E2E scan must return the one staged market, got {e2eMarkets.Count}");
    var e2eMarket = e2eMarkets[0];

    var e2eEstimator = new Estimator(e2eConfig, e2eHttp, loggerFactory.CreateLogger<Estimator>());
    var e2eEstimate = await e2eEstimator.EstimateAsync(e2eMarket);
    if (e2eEstimate is null || Math.Abs(e2eEstimate.FairProbability - 0.80) > 1e-9)
        throw new Exception($"E2E estimate must read 0.80 from the model reply, got {e2eEstimate?.FairProbability}");

    var e2ePortfolio = new Portfolio(e2eConfig, loggerFactory.CreateLogger<Portfolio>());
    var e2eSignal = e2ePortfolio.GenerateSignal(e2eMarket, e2eEstimate);
    if (e2eSignal is null || e2eSignal.Side != Side.YES)
        throw new Exception("E2E: fair 0.80 vs YES 0.45 must produce a YES signal");
    var e2eQuote = await e2eScanner.GetBuyQuoteAsync(e2eMarket.TokenIdYes, e2eSignal.PositionSizeUsd);
    if (e2eQuote is null)
        throw new Exception("E2E: the staged CLOB book must return a quote");
    var e2eFill = e2eQuote.Value;
    if (!e2eFill.Complete || Math.Abs(e2eFill.Vwap - 0.46) > 1e-9)
        throw new Exception($"E2E book quote must fill at the 0.46 ask, got {e2eFill.Vwap} complete={e2eFill.Complete}");
    var e2eRepriced = e2ePortfolio.RepriceSignal(e2eSignal, e2eFill.Vwap, e2eFill.WorstPrice, e2eFill.AgeSeconds);
    if (e2eRepriced is null)
        throw new Exception("E2E: the repriced signal must exist");
    if (e2eRepriced.Edge <= e2eConfig.MinEdge || !e2ePortfolio.CheckRisk(e2eRepriced))
        throw new Exception("E2E: the repriced signal must pass the risk gate");
    var e2eTrade = await new PaperTrader().ExecuteAsync(e2eRepriced, e2ePortfolio);
    if (e2eTrade is null)
        throw new Exception("E2E: paper trader must return a trade");
    if (!e2eTrade.IsPaper || e2eTrade.Shares <= 0)
        throw new Exception("E2E: paper trader must open a position without exchange access");
    if (Math.Abs(e2ePortfolio.Bankroll - (1000 - e2eTrade.SizeUsd)) > 1e-6)
        throw new Exception($"E2E bankroll must drop by the trade size, got {e2ePortfolio.Bankroll}");
    PersistenceService.AppendTrade(e2eTrade, e2eDir);
    PersistenceService.AppendEstimateEvaluation(e2eMarket, e2eEstimate, e2eRepriced,
        "openai", "buy", "edge", e2eDir);

    e2eHandler.Closed = true;
    var e2eResolutions = await e2eScanner.CheckMarketResolutionsAsync([e2eCondition]);
    if (e2eResolutions[e2eCondition] is not { } e2eResolution
        || !e2eResolution.TryGetValue("winning_side", out var e2eWinner) || e2eWinner != "YES")
        throw new Exception("E2E resolution must report the staged YES winner");
    var e2ePosition = e2ePortfolio.Positions[0];
    var e2ePnl = e2ePortfolio.ResolvePosition(e2eCondition, e2ePosition.Side == Side.YES);
    if (Math.Abs(e2ePnl - (e2ePosition.Shares - e2ePosition.SizeUsd)) > 1e-6 || e2ePortfolio.Positions.Count != 0)
        throw new Exception($"E2E resolution payout must equal shares minus cost, got {e2ePnl}");
    PersistenceService.AppendTrade(new Trade
    {
        TradeId = "e2e-exit", ConditionId = e2eCondition, Question = e2ePosition.Question,
        Side = e2ePosition.Side, Action = TradeAction.SELL, Price = 1.0,
        SizeUsd = e2ePosition.SizeUsd, Shares = e2ePosition.Shares, Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        IsPaper = true, Rationale = "Market resolved: WON", ExitReason = "resolved_won",
    }, e2eDir);
    PersistenceService.SaveSnapshot(e2ePortfolio.Snapshot(), e2eDir);

    var e2eSnapshot = PersistenceService.LoadSnapshot(e2eDir);
    if (e2eSnapshot is null) throw new Exception("E2E restart must find the saved snapshot");
    var e2eRestarted = new Portfolio(e2eConfig, loggerFactory.CreateLogger<Portfolio>(), e2eSnapshot);
    if (e2eRestarted.Positions.Count != 0
        || Math.Abs(e2eRestarted.Bankroll - e2ePortfolio.Bankroll) > 1e-6
        || Math.Abs(e2eRestarted.TotalRealizedPnl - e2ePnl) > 1e-6)
        throw new Exception("E2E restart must restore the post-resolution bankroll and PnL");
    var e2eTrades = File.ReadAllLines(Path.Combine(e2eDir, "trades.jsonl"));
    var e2eEstimates = File.ReadAllLines(Path.Combine(e2eDir, "estimates.jsonl"));
    if (e2eTrades.Length != 2 || !e2eTrades[0].Contains("\"action\":\"BUY\"") && !e2eTrades[0].Contains("\"action\": \"BUY\"")
        || e2eEstimates.Length != 1)
        throw new Exception($"E2E journal files must hold 2 trades and 1 estimate, got {e2eTrades.Length}/{e2eEstimates.Length}");
    Directory.Delete(e2eDir, true);
}

Console.WriteLine("Self-tests passed");

sealed class StaticResponseHandler(string body) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
}

// Answers the first ensemble call and fails the rest: this is the production case
// where a multi-provider cycle loses providers and only one estimate survives.
sealed class SingleShotResponseHandler(string body) : HttpMessageHandler
{
    private int _calls;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(Interlocked.Increment(ref _calls) == 1
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
            : new HttpResponseMessage(HttpStatusCode.InternalServerError));
}

// Fails the self-test when the request does not look the way the live API requires.
sealed class CheckedResponseHandler(string body, Action<HttpRequestMessage> check) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        check(request);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}

// Serves the endpoints touched while recovering a lost-response SELL intent:
// on-chain balance probes, open-order sweep and order cancellation.
sealed class LostResponseOrderHandler : HttpMessageHandler
{
    public bool Cancelled { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/balance-allowance/update") return Json("{}");
        if (path == "/balance-allowance") return Json("""{"balance":"9580000"}""");
        if (path == "/data/orders")
            return Json("""{"data":[{"id":"resting-1","status":"LIVE","side":"SELL"}],"next_cursor":"LTE="}""");
        if (path == "/order" && request.Method == HttpMethod.Delete)
        {
            Cancelled = true;
            return Json("""{"canceled":"resting-1"}""");
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static Task<HttpResponseMessage> Json(string body) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
    });
}

// Simulates the ~60s transport hang: every POST /order dies with no response.
sealed class TransportFailureOrderHandler : HttpMessageHandler
{
    public int OrderPosts { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.AbsolutePath == "/order" && request.Method == HttpMethod.Post)
        {
            OrderPosts++;
            throw new HttpRequestException("simulated 60s transport hang");
        }
        if (request.RequestUri!.AbsolutePath == "/balance-allowance")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"balance":"10000000"}""", System.Text.Encoding.UTF8, "application/json")
            });
        if (request.RequestUri!.AbsolutePath == "/data/orders")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[],"next_cursor":"LTE="}""", System.Text.Encoding.UTF8, "application/json")
            });
        if (request.RequestUri!.AbsolutePath == "/balance-allowance/update")
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

sealed class WeatherMergeHandler : HttpMessageHandler
{
    public bool SawTimezoneAuto { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.Host.Equals("ensemble-api.open-meteo.com", StringComparison.OrdinalIgnoreCase))
            SawTimezoneAuto = request.RequestUri.Query.Contains("timezone=auto", StringComparison.OrdinalIgnoreCase);
        var body = request.RequestUri!.Host.Equals("ensemble-api.open-meteo.com", StringComparison.OrdinalIgnoreCase)
            ? """{"daily":{"temperature_2m_max_member01":[79.4],"temperature_2m_max_member02":[79.6],"temperature_2m_max_member03":[80.1],"temperature_2m_max_member04":[80.4],"temperature_2m_max_member05":[81.1],"temperature_2m_max_member06":[81.4],"temperature_2m_max_member07":[81.6],"temperature_2m_max_member08":[82.0],"temperature_2m_max_member09":[82.4],"temperature_2m_max_member10":[78.0]}}"""
            : """{"choices":[{"message":{"content":"{\"probability\":0.5,\"reasoning\":\"ai\"}"}}],"usage":{"prompt_tokens":2,"completion_tokens":1}}""";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}

sealed class ThrowingResponseHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => throw new HttpRequestException("offline");
}

sealed class RequestCaptureHandler : HttpMessageHandler
{
    public string? RequestBody { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
        var response = request.RequestUri!.AbsoluteUri.Contains("generateContent")
            ? """{"candidates":[{"content":{"parts":[{"text":"{\"probability\":0.5}"}]}}],"usageMetadata":{"promptTokenCount":1,"candidatesTokenCount":1}}"""
            : """{"choices":[{"message":{"content":"{\"probability\":0.5}"}}],"usage":{"prompt_tokens":1,"completion_tokens":1}}""";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(response)
        };
    }
}

sealed class StatusResponseHandler(HttpStatusCode statusCode) : HttpMessageHandler
{
    public int RequestCount { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestCount++;
        return Task.FromResult(new HttpResponseMessage(statusCode) { Content = new StringContent("{}") });
    }
}

sealed class ClobV2CaptureHandler : HttpMessageHandler
{
    public string? OrderBody { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/tick-size") return Json("{\"minimum_tick_size\":\"0.01\"}");
        if (path == "/neg-risk") return Json("{\"neg_risk\":false}");
        if (path == "/order")
        {
            OrderBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return Json("{\"orderID\":\"order-v2\",\"status\":\"live\"}");
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
    };
}

sealed class ConcurrentResponseHandler : HttpMessageHandler
{
    private int _active;
    public int MaxActive { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var active = Interlocked.Increment(ref _active);
        MaxActive = Math.Max(MaxActive, active);
        await Task.Delay(40, cancellationToken);
        Interlocked.Decrement(ref _active);
        var body = request.RequestUri!.AbsoluteUri.Contains("generateContent")
            ? """{"candidates":[{"content":{"parts":[{"text":"{\"probability\":0.5}"}]}}],"usageMetadata":{"promptTokenCount":1,"candidatesTokenCount":1}}"""
            : """{"choices":[{"message":{"content":"{\"probability\":0.5}"}}],"usage":{"prompt_tokens":1,"completion_tokens":1}}""";
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
    }
}

sealed class BookResponseHandler : HttpMessageHandler
{
    private int _active;
    public int MaxActive { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var active = Interlocked.Increment(ref _active);
        MaxActive = Math.Max(MaxActive, active);
        await Task.Delay(40, cancellationToken);
        Interlocked.Decrement(ref _active);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"bids":[{"price":"0.5","size":"100"}],"asks":[],"timestamp":"0"}"""),
        };
    }
}

// Routes the production endpoints for the end-to-end paper cycle.
sealed class E2eHandler : HttpMessageHandler
{
    public required string ConditionId { get; init; }
    public bool Closed { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!.ToString();
        if (uri.Contains("/events"))
        {
            var endDate = DateTimeOffset.UtcNow.AddDays(20).ToString("yyyy-MM-ddTHH:mm:ssZ");
            var market = new Dictionary<string, object?>
            {
                ["conditionId"] = ConditionId,
                ["question"] = "Will the Fed leave rates unchanged in March 2026?",
                ["description"] = "Resolves YES if the target range is unchanged after the meeting.",
                ["outcomes"] = "[\"Yes\",\"No\"]",
                ["outcomePrices"] = "[\"0.45\",\"0.55\"]",
                ["clobTokenIds"] = "[\"tok-yes-e2e\",\"tok-no-e2e\"]",
                ["liquidity"] = 50_000, ["volume"] = 200_000, ["volume24hr"] = 50_000,
                ["bestBid"] = 0.44, ["bestAsk"] = 0.46, ["endDate"] = endDate,
                ["active"] = true, ["closed"] = false,
            };
            var events = new[] { new Dictionary<string, object?>
            {
                ["title"] = "Fed decision in March 2026",
                ["slug"] = "fed-decision-in-march-2026",
                ["description"] = "Fed interest-rate decision",
                ["markets"] = new[] { market },
            } };
            return Json(System.Text.Json.JsonSerializer.Serialize(events));
        }
        if (uri.Contains("/book"))
        {
            var book = new Dictionary<string, object?>
            {
                ["bids"] = new[] { new Dictionary<string, object?> { ["price"] = "0.44", ["size"] = "500" } },
                ["asks"] = new[]
                {
                    new Dictionary<string, object?> { ["price"] = "0.46", ["size"] = "500" },
                    new Dictionary<string, object?> { ["price"] = "0.47", ["size"] = "1000" },
                },
                ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(),
            };
            return Json(System.Text.Json.JsonSerializer.Serialize(book));
        }
        if (uri.Contains("/v1/chat/completions"))
        {
            var content = System.Text.Json.JsonSerializer.Serialize(new
            {
                probability = 0.80, reasoning = "Polymarket prices an unchanged Fed.",
            });
            var reply = new
            {
                choices = new[] { new { message = new { content } } },
                usage = new { prompt_tokens = 120, completion_tokens = 40 },
            };
            return Json(System.Text.Json.JsonSerializer.Serialize(reply));
        }
        if (uri.Contains("/markets/"))
        {
            var payload = Closed
                ? new Dictionary<string, object?>
                {
                    ["closed"] = true,
                    ["tokens"] = new object[]
                    {
                        new Dictionary<string, object?> { ["outcome"] = "Yes", ["winner"] = true, ["token_id"] = "tok-yes-e2e" },
                        new Dictionary<string, object?> { ["outcome"] = "No", ["winner"] = false, ["token_id"] = "tok-no-e2e" },
                    },
                }
                : new Dictionary<string, object?> { ["closed"] = false, ["tokens"] = Array.Empty<object>() };
            return Json(System.Text.Json.JsonSerializer.Serialize(payload));
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private static Task<HttpResponseMessage> Json(string body)
        => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
}
