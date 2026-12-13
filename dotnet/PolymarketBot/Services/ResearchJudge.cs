using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using PolymarketBot.Models;

namespace PolymarketBot.Services;

public sealed record NewsItem(string Title, string Source, string Published);
public sealed record ResearchVerdict(string Verdict, double Confidence, string Reason, int NewsCount);

/// <summary>
/// News-based research judge: before a BUY goes out, fetch recent news for the
/// market question and let an LLM judge whether the news supports the trade.
/// DENY blocks the order; UNCLEAR/CONFIRM let it through (fail-open).
/// </summary>
public sealed class ResearchJudge
{
    private const double CacheHours = 6.0;
    private const int NearResolutionDays = 7;

    private readonly HttpClient _http;
    private readonly Estimator _estimator;
    private readonly ILogger<ResearchJudge> _log;
    private readonly BotConfig _config;
    private ResearchVerdictCache? _verdictCache;

    private ResearchVerdictCache Cache =>
        _verdictCache ??= new ResearchVerdictCache(
            Path.Combine(_config.DataDir, "research-verdicts.json"), CacheHours);

    private ResearchVerdict? TryGetCached(string key)
    {
        var hit = Cache.TryGet(key, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (hit is null) return null;
        _log.LogInformation(
            "Research judge: cached {Verdict} ({Confidence:P0}, age {Age:F1}h) — {Reason}",
            hit.Verdict, hit.Confidence, hit.AgeHours, hit.Reason);
        return new ResearchVerdict(hit.Verdict, hit.Confidence, hit.Reason, hit.NewsCount);
    }

    public ResearchJudge(BotConfig config, HttpClient http, Estimator estimator, ILogger<ResearchJudge> log)
    {
        _config = config;
        _http = http;
        _estimator = estimator;
        _log = log;
    }

    public async Task<ResearchVerdict?> EvaluateAsync(
        MarketInfo market, double marketPrice, double fairEstimate, string side, CancellationToken ct = default)
    {
        if (!_config.ResearchJudgeEnabled) return null;
        var cacheKey = $"{market.ConditionId}|{side}";
        var cached = TryGetCached(cacheKey);
        if (cached is not null) return cached;
        try
        {
            var news = await FetchNewsAsync(market.Question, ct);
            if (news.Count == 0)
                return new ResearchVerdict("UNCLEAR", 0, "no recent news found for the market question", 0);

            var system = "You are a strict research judge for prediction-market trades. " +
                         "Answer ONLY with a single JSON object, no prose around it.";
            var user = BuildJudgePrompt(market, marketPrice, fairEstimate, side, news,
                DaysToResolution(market.EndDate));

            // One-shot call; must never hang the cycle (same discipline as estimates).
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var answer = await _estimator.CompleteOnceAsync(system, user, timeout.Token);
            if (string.IsNullOrWhiteSpace(answer))
                return new ResearchVerdict("UNCLEAR", 0, "research judge unavailable (provider error) — failing open", news.Count);

            var verdict = ParseVerdict(answer, news.Count);
            Cache.Store(cacheKey, verdict, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            _log.LogInformation("Research judge: {Verdict} ({Confidence:P0}) — {Reason}", verdict.Verdict, verdict.Confidence, verdict.Reason);
            return verdict;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ResearchVerdict("UNCLEAR", 0, "research judge timed out — failing open", 0);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Research judge error: {Err} — failing open", ex.Message);
            return new ResearchVerdict("UNCLEAR", 0, $"research judge error: {ex.Message}", 0);
        }
    }

    /// <summary>
    /// Days until the market resolves, or null when the end date is unknown. News
    /// that reports an event happening now only settles a question that resolves
    /// within a week; a ranking from October says nothing about December 31.
    /// </summary>
    public static double? DaysToResolution(string endDate)
    {
        if (!DateTimeOffset.TryParse(endDate, out var end)) return null;
        return (end - DateTimeOffset.UtcNow).TotalDays;
    }

    private async Task<List<NewsItem>> FetchNewsAsync(string question, CancellationToken ct)
    {
        var q = Uri.EscapeDataString(question.Length > 120 ? question[..120] : question);
        var url = $"https://news.google.com/rss/search?q={q}&hl=en-US&gl=US&ceid=US:en";
        var max = Math.Clamp(_config.ResearchMaxNews, 1, 15);
        var items = new List<NewsItem>();
        try
        {
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _log.LogWarning("Google News RSS returned {Status}", (int)resp.StatusCode);
                return items;
            }
            var xml = XDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            foreach (var item in xml.Descendants("item").Take(max))
            {
                var title = item.Element("title")?.Value ?? "";
                var pub = item.Element("pubDate")?.Value ?? "";
                var source = item.Element("source")?.Value ?? "";
                if (title.Length > 0) items.Add(new NewsItem(title, source, pub));
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning("News fetch failed: {Err}", ex.Message);
        }
        return items;
    }

    private static string BuildJudgePrompt(
        MarketInfo market, double marketPrice, double fairEstimate, string side, List<NewsItem> news,
        double? daysToResolution = null)
    {
        // The judge gets the price and the fair value on the SAME scale as the trade.
        // Passing the side price (0.15 for a NO entry) next to the YES fair (61.7%)
        // made the judge compare 0.15 with 0.617 and reason about a market that
        // does not exist (Clancy: "fair 10.3% versus the 67.7% market price").
        var sideFair = side == "YES" ? fairEstimate : 1.0 - fairEstimate;
        var yesPrice = market.OutcomeYesPrice;
        var noPrice = market.OutcomeNoPrice;
        var sb = new StringBuilder();
        sb.AppendLine($"Market question: {market.Question}");
        sb.AppendLine($"Market prices: YES {yesPrice:P1} / NO {noPrice:P1}");
        sb.AppendLine($"Our fair probabilities: YES {fairEstimate:P1} / NO {1.0 - fairEstimate:P1}");
        sb.AppendLine($"Our proposed trade: BUY {side} at {marketPrice:P1} (our ensemble fair for {side}: {sideFair:P1})");
        sb.AppendLine($"Today (UTC): {DateTime.UtcNow:yyyy-MM-dd}");
        sb.AppendLine("Recent news headlines:");
        for (var i = 0; i < news.Count; i++)
            sb.AppendLine($"{i + 1}. [{news[i].Source} | {news[i].Published}] {news[i].Title}");
        sb.AppendLine();
        sb.AppendLine("Instructions:");
        sb.AppendLine("- Base the verdict ONLY on the news items above. No outside knowledge.");
        sb.AppendLine("- Compare news against the side we are BUYING: DENY when the news contradicts it.");
        if (daysToResolution is { } days && days > NearResolutionDays)
        {
            sb.AppendLine($"- The question resolves in {days:F0} days, so its outcome is still in the future.");
            sb.AppendLine("- News reporting the event happening now cannot settle a future question:");
            sb.AppendLine("  weigh whether it raises the YES chance, never treat it as the outcome.");
            sb.AppendLine("- A ranking, poll or commentary older than two weeks is stale evidence for this");
            sb.AppendLine("  question: verdict = UNCLEAR unless the news is explicit and current.");
        }
        else
        {
            sb.AppendLine("- This market resolves within a week or has no known date, so news that the");
            sb.AppendLine("  event already happened settles it.");
            sb.AppendLine("- If the news shows the event already happened, the YES side is already true,");
            sb.AppendLine("  so buying NO is a loss: verdict = DENY.");
        }
        sb.AppendLine("- If the news supports our trade direction, verdict = CONFIRM.");
        sb.AppendLine("- If the news is silent or ambiguous on the question, verdict = UNCLEAR.");
        sb.AppendLine("- \"already held\" and duplicate coverage count as silence.");
        sb.AppendLine("Return strict JSON: {\"verdict\":\"CONFIRM|DENY|UNCLEAR\",\"confidence\":0.0,\"reason\":\"one sentence\"}");
        return sb.ToString();
    }

    public static ResearchVerdict ParseVerdict(string answer, int newsCount)
    {
        try
        {
            var start = answer.IndexOf('{');
            var end = answer.LastIndexOf('}');
            if (start < 0 || end <= start) return new ResearchVerdict("UNCLEAR", 0, "judge returned no JSON", newsCount);
            using var doc = JsonDocument.Parse(answer[start..(end + 1)]);
            var verdict = (doc.RootElement.TryGetProperty("verdict", out var v) ? v.GetString() : null)?.ToUpperInvariant() ?? "UNCLEAR";
            if (verdict is not ("CONFIRM" or "DENY" or "UNCLEAR")) verdict = "UNCLEAR";
            var confidence = doc.RootElement.TryGetProperty("confidence", out var c) && c.TryGetDouble(out var cd) ? cd : 0.5;
            var reason = doc.RootElement.TryGetProperty("reason", out var r) ? r.GetString() ?? "" : "";
            return new ResearchVerdict(verdict, Math.Clamp(confidence, 0, 1), reason, newsCount);
        }
        catch (Exception)
        {
            return new ResearchVerdict("UNCLEAR", 0, "judge JSON unparseable", newsCount);
        }
    }
}

/// <summary>
/// Verdict cache keyed by market and side. The judge was asked up to 49 times about
/// one market in a day, paying an LLM call for the same headlines; a cached verdict
/// lives six hours, survives a restart in data/research-verdicts.json, and a DENY
/// keeps blocking for as long as it lives.
/// </summary>
public sealed class ResearchVerdictCache
{
    public sealed record Hit(string Verdict, double Confidence, string Reason, int NewsCount, double AgeHours);

    private sealed record Entry(double Ts, string Verdict, double Confidence, string Reason, int NewsCount);

    private readonly string _path;
    private readonly double _ttlHours;
    private Dictionary<string, Entry>? _items;

    public ResearchVerdictCache(string path, double ttlHours = 6.0)
    {
        _path = path;
        _ttlHours = Math.Max(0.0, ttlHours);
    }

    public int Count => Load().Count;

    public Hit? TryGet(string key, double nowSeconds)
    {
        var items = Load();
        if (!items.TryGetValue(key, out var entry)) return null;
        var ageHours = (nowSeconds - entry.Ts) / 3600.0;
        if (ageHours < 0 || ageHours >= _ttlHours) return null;
        return new Hit(entry.Verdict, entry.Confidence, entry.Reason, entry.NewsCount, ageHours);
    }

    // A cache is an optimisation, not a record: a failed write must never stop a trade.
    public void Store(string key, ResearchVerdict verdict, double nowSeconds)
    {
        var items = Load();
        items[key] = new Entry(nowSeconds, verdict.Verdict, verdict.Confidence, verdict.Reason, verdict.NewsCount);
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(_path, JsonSerializer.Serialize(items));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private Dictionary<string, Entry> Load()
    {
        if (_items is not null) return _items;
        try
        {
            if (File.Exists(_path))
                _items = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(_path));
        }
        catch (Exception ex) when (ex is IOException or JsonException) { _items = null; }
        return _items ??= new Dictionary<string, Entry>();
    }
}
