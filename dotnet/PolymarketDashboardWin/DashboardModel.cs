using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PolymarketDashboard;

/// <summary>Faithful C# port of dashboard/dashboard-model.js and the renderer-side
/// math (win rate, cumulative PnL timeline, category colors). Logic identical —
/// see dashboard/test-dashboard-model.js for the behavioral contract.</summary>
public static class DashboardModel
{
    public static readonly string[] Providers =
    {
        "anthropic", "openai", "gemini", "openrouter", "azure_openai", "jev", "custom",
    };

    public static readonly Dictionary<string, string> ProviderNames = new()
    {
        ["jev"] = "Jev (custom OpenAI-compatible)",
        ["custom"] = "Custom (OpenAI-compatible)",
        ["anthropic"] = "Anthropic (Claude)",
        ["openai"] = "OpenAI",
        ["gemini"] = "Google Gemini",
        ["openrouter"] = "OpenRouter",
        ["azure_openai"] = "Azure OpenAI",
    };

    // ── time ───────────────────────────────────────────────────────────
    private static readonly Regex FractionTrim = new(@"(\.\d{3})\d+");

    public static long AsTime(object? value)
    {
        if (value == null) return 0;
        if (value is JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Number)
            {
                var d = el.GetDouble();
                return d > 1e12 ? (long)d : (long)(d * 1000);
            }
            if (el.ValueKind != JsonValueKind.String) return 0;
            value = el.GetString();
        }
        if (value is IConvertible && value is not string)
        {
            var d = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            return d > 1e12 ? (long)d : (long)(d * 1000);
        }
        var s = FractionTrim.Replace(value?.ToString() ?? "", "$1");
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dto)
            ? dto.ToUnixTimeMilliseconds() : 0;
    }

    // ── providers / network ────────────────────────────────────────────
    public static List<string> ConfiguredProviders(JsonElement config)
    {
        var result = new List<string>();
        foreach (var p in Providers)
        {
            if (TryGet(config, $"{p}_enabled", out var en) && en.ValueKind == JsonValueKind.False) continue;
            if (!TryGet(config, $"{p}_api_key", out var key) || string.IsNullOrEmpty(key.GetString())) continue;
            if (p == "azure_openai" &&
                (!TryGet(config, "azure_openai_deployment", out var dep) || string.IsNullOrEmpty(dep.GetString()))) continue;
            result.Add(p);
        }
        return result;
    }

    public static bool TryGet(JsonElement obj, string key, out JsonElement value)
    {
        value = default;
        return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out value);
    }

    public static string ConnectionMode(JsonElement config)
    {
        string mode;
        if (TryGet(config, "network_mode", out var nm) && nm.ValueKind == JsonValueKind.String)
            mode = nm.GetString() ?? "";
        else
            mode = TryGet(config, "proxy_enabled", out var pe) && pe.ValueKind == JsonValueKind.True ? "proxy" : "direct";
        mode = mode.ToLowerInvariant();
        if (mode is not ("direct" or "proxy" or "wireguard" or "openvpn"))
            throw new InvalidOperationException($"Unsupported network mode: {mode}");
        return mode;
    }

    public static string ToWslPath(string value)
    {
        var m = Regex.Match(value ?? "", @"^([a-z]):[\\/](.*)$", RegexOptions.IgnoreCase);
        if (!m.Success) throw new InvalidOperationException("VPN launch requires an absolute Windows path");
        return $"/mnt/{m.Groups[1].Value.ToLowerInvariant()}/{m.Groups[2].Value.Replace('\\', '/')}";
    }

    public sealed record VpnLaunch(string Distro, string ScriptPath);

    public static (string FileName, string Args) BuildVpnLaunch(
        VpnLaunch vpn, string configPath, string dataDir, string root, string mode, bool verbose, bool console)
    {
        var args = $"-d {vpn.Distro} -u root -- bash {Quote(ToWslPath(vpn.ScriptPath))} " +
                   $"--config {Quote(ToWslPath(configPath))} --data {Quote(ToWslPath(dataDir))} " +
                   $"--root {Quote(ToWslPath(root))} --mode {(mode == "dotnet" ? "dotnet" : "python")}";
        if (verbose) args += " --verbose";
        if (console) args += " --console";
        return ("wsl.exe", args);
    }

    public static string Quote(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";

    /// <summary>Proxy env (HTTP_PROXY etc.) — identical rules to buildBotEnvironment.</summary>
    public static string BuildProxyUrl(JsonElement config)
    {
        string proxy;
        if (TryGet(config, "proxy_host", out var hostEl) && !string.IsNullOrWhiteSpace(hostEl.GetString()))
        {
            var protocol = ((TryGet(config, "proxy_type", out var pt) ? pt.GetString() : null) ?? "http")
                .ToLowerInvariant().TrimEnd(':');
            if (protocol is not ("http" or "https")) throw new InvalidOperationException("Proxy URL must use HTTP or HTTPS");
            var host = (hostEl.GetString() ?? "").Trim();
            var port = TryGet(config, "proxy_port", out var pp) ? pp.ToString() : "";
            if (!string.IsNullOrEmpty(port) &&
                (!Regex.IsMatch(port, @"^\d+$") || long.Parse(port) is < 1 or > 65535))
                throw new InvalidOperationException("Proxy port must be between 1 and 65535");
            var hostPart = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
            proxy = $"{protocol}://{hostPart}{(string.IsNullOrEmpty(port) ? "" : ":" + port)}";
        }
        else
        {
            proxy = (TryGet(config, "proxy_url", out var pu) ? pu.GetString() : null) ?? "";
        }
        if (!proxy.StartsWith("http://") && !proxy.StartsWith("https://"))
            throw new InvalidOperationException("Proxy URL is required and must be valid");
        // inject credentials
        var user = TryGet(config, "proxy_username", out var uu) ? uu.GetString() ?? "" : "";
        var pass = TryGet(config, "proxy_password", out var up) ? up.GetString() ?? "" : "";
        if (user != "" || pass != "")
        {
            var schemeEnd = proxy.IndexOf("://", StringComparison.Ordinal) + 3;
            proxy = proxy[..schemeEnd] + Uri.EscapeDataString(user) + ":" + Uri.EscapeDataString(pass) + "@" + proxy[schemeEnd..];
        }
        return proxy;
    }

    // ── attention ──────────────────────────────────────────────────────
    public sealed record AttentionItem(string Code, string Severity, string Title, string Detail);

    public static List<AttentionItem> BuildAttention(
        JsonElement? portfolio, List<JsonElement> pendingOrders, List<LogEntry> logs, JsonElement config, long? now = null)
    {
        var items = new List<AttentionItem>();
        var nowMs = now ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (portfolio.HasValue && TryGet(portfolio.Value, "is_halted", out var h) && h.ValueKind == JsonValueKind.True)
            items.Add(new AttentionItem("halted", "critical", "Trading halted",
                "A portfolio risk limit stopped new trading."));

        foreach (var order in pendingOrders)
        {
            var id = TryGet(order, "intent_id", out var ii) ? ii.GetString()
                : TryGet(order, "order_id", out var oi) ? oi.GetString()
                : TryGet(order, "condition_id", out var ci) ? ci.GetString() : "unknown";
            items.Add(new AttentionItem("pending_order", "critical", "Order needs reconciliation",
                $"Pending live order {id}."));
        }

        var maxAge = TryGet(config, "max_quote_age_seconds", out var ma) && ma.ValueKind == JsonValueKind.Number
            ? ma.GetDouble() : 15;
        if (portfolio.HasValue && TryGet(portfolio.Value, "positions", out var positions) &&
            positions.ValueKind == JsonValueKind.Array)
        {
            foreach (var pos in positions.EnumerateArray())
            {
                var reasons = new List<string>();
                var failures = TryGet(pos, "quote_failures", out var qf) && qf.ValueKind == JsonValueKind.Number ? qf.GetDouble() : 0;
                if (failures > 0) reasons.Add($"{failures} quote failures");
                var age = TryGet(pos, "quote_age_seconds", out var qa) && qa.ValueKind == JsonValueKind.Number ? qa.GetDouble() : 0;
                if (age > maxAge) reasons.Add($"quote age {age:0.0}s");
                var depthComplete = !TryGet(pos, "book_depth_complete", out var bd) || bd.ValueKind != JsonValueKind.False;
                var liqPrice = TryGet(pos, "liquidation_limit_price", out var lp) && lp.ValueKind == JsonValueKind.Number ? lp.GetDouble() : 0;
                if (!depthComplete || liqPrice <= 0) reasons.Add("liquidation depth unavailable");
                if (reasons.Count > 0)
                    items.Add(new AttentionItem("quote_health", "warning",
                        TryGet(pos, "question", out var q) ? q.GetString() ?? "Position quote degraded" : "Position quote degraded",
                        string.Join(", ", reasons) + "."));
            }
        }

        var dailyCost = portfolio.HasValue && TryGet(portfolio.Value, "daily_api_cost", out var dc) && dc.ValueKind == JsonValueKind.Number ? dc.GetDouble() : 0;
        var dailyBudget = TryGet(config, "max_daily_api_cost_usd", out var db) && db.ValueKind == JsonValueKind.Number ? db.GetDouble() : 0;
        var costTrackingOff = TryGet(config, "llm_cost_tracking_enabled", out var lt) && lt.ValueKind == JsonValueKind.False;
        if (!costTrackingOff && dailyBudget > 0 && dailyCost >= dailyBudget * 0.8)
            items.Add(new AttentionItem("api_budget", dailyCost >= dailyBudget ? "critical" : "warning",
                "API budget nearly exhausted",
                $"${dailyCost:0.00} of ${dailyBudget:0.00} used today."));

        var recent = logs.Where(l => nowMs - l.TimestampMs <= 60 * 60 * 1000).ToList();
        var errors = recent.Where(l => l.Level is "ERROR" or "CRITICAL").ToList();
        if (errors.Count > 0)
        {
            var last = errors[^1];
            items.Add(new AttentionItem("recent_error",
                last.Level == "CRITICAL" ? "critical" : "warning",
                $"{errors.Count} recent error{(errors.Count == 1 ? "" : "s")}",
                last.Message.Length > 180 ? last.Message[..180] : last.Message));
        }
        var rateLimits = recent.Where(l => Regex.IsMatch(l.Message, @"\b429\b|rate.?limit", RegexOptions.IgnoreCase)).ToList();
        if (rateLimits.Count > 0)
            items.Add(new AttentionItem("rate_limit", "warning", "Provider rate limiting",
                $"{rateLimits.Count} rate-limit event{(rateLimits.Count == 1 ? "" : "s")} in the last hour."));

        return items;
    }

    // ── calibration / provider health ──────────────────────────────────
    public static Dictionary<string, double> CalibrationWeights(
        Dictionary<string, (int Count, double Sse)> stats, List<string> providers, JsonElement config)
    {
        var minSamples = TryGet(config, "calibration_min_samples", out var ms) && ms.ValueKind == JsonValueKind.Number
            ? ms.GetDouble() : 20;
        bool weightingOn = TryGet(config, "calibration_weighting_enabled", out var we) && we.ValueKind == JsonValueKind.True;
        if (!weightingOn || providers.Count == 0 || providers.Any(p => !stats.TryGetValue(p, out var s0) || s0.Count < minSamples))
            return new();

        if (providers.Count == 1) return new() { [providers[0]] = 1 };

        var inverse = providers.ToDictionary(
            p => p, p => 1 / Math.Max(stats[p].Sse / stats[p].Count, 0.01));
        var inverseTotal = inverse.Values.Sum();
        var equal = 1.0 / providers.Count;
        var shrinkage = Math.Clamp(
            TryGet(config, "calibration_shrinkage", out var sh) && sh.ValueKind == JsonValueKind.Number ? sh.GetDouble() : 0.25,
            0, 1);
        var desired = providers.ToDictionary(
            p => p, p => shrinkage * equal + (1 - shrinkage) * inverse[p] / inverseTotal);
        var cap = Math.Max(equal, Math.Clamp(
            TryGet(config, "calibration_max_provider_weight", out var cw) && cw.ValueKind == JsonValueKind.Number ? cw.GetDouble() : 0.5,
            0, 1));

        var fixedSet = new HashSet<string>();
        while (true)
        {
            var remaining = providers.Where(p => !fixedSet.Contains(p)).ToList();
            var mass = 1 - cap * fixedSet.Count;
            var scale = mass / remaining.Sum(p => desired[p]);
            var newlyFixed = remaining.Where(p => desired[p] * scale > cap).ToList();
            if (newlyFixed.Count == 0)
                return providers.ToDictionary(p => p,
                    p => fixedSet.Contains(p) ? cap : desired[p] * scale);
            foreach (var p in newlyFixed) fixedSet.Add(p);
        }
    }

    public sealed record ProviderRow(
        string Provider, bool Enabled, bool Configured, bool Degraded,
        double? LastProbability, long LastTimestamp, int SampleCount, double? Brier, double? Weight);

    public static List<ProviderRow> BuildProviderHealth(
        List<JsonElement> estimates, List<LogEntry> logs, JsonElement config, long? now = null)
    {
        var outcomes = new Dictionary<string, double>();
        foreach (var row in estimates)
        {
            if (!(TryGet(row, "record_type", out var rt) && rt.ValueKind == JsonValueKind.String && rt.GetString() == "resolution"))
                continue;
            if (TryGet(row, "actual_outcome", out var ao) && ao.ValueKind == JsonValueKind.Number)
                outcomes[TryGet(row, "condition_id", out var cid) ? cid.GetString() ?? "" : ""] = ao.GetDouble();
        }

        var stats = new Dictionary<string, (int, double)>();
        var latest = new Dictionary<string, (long Ts, double P)>();
        foreach (var row in estimates)
        {
            if (TryGet(row, "record_type", out var rt2) && rt2.ValueKind == JsonValueKind.String && rt2.GetString() != "evaluation")
                continue;
            if (!TryGet(row, "provider_estimates", out var pe) || pe.ValueKind != JsonValueKind.Object) continue;
            var rowTs = TryGet(row, "timestamp", out var ts) ? AsTime(ts.ValueKind == JsonValueKind.Number ? ts : (object?)ts.GetString()) : 0;
            foreach (var prop in pe.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Number) continue;
                var probability = prop.Value.GetDouble();
                if (!latest.TryGetValue(prop.Name, out var cur) || rowTs >= cur.Ts)
                    latest[prop.Name] = (rowTs, probability);
                if (!outcomes.TryGetValue(TryGet(row, "condition_id", out var cid2) ? cid2.GetString() ?? "" : "", out var outcome))
                    continue;
                if (!stats.ContainsKey(prop.Name)) stats[prop.Name] = (0, 0);
                var (c, sse) = stats[prop.Name];
                stats[prop.Name] = (c + 1, sse + (probability - outcome) * (probability - outcome));
            }
        }

        var configured = ConfiguredProviders(config);
        var weights = CalibrationWeights(stats, configured, config);
        var nowMs = now ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var recentLogs = logs.Where(l => nowMs - l.TimestampMs <= 60 * 60 * 1000).ToList();

        var rows = new List<ProviderRow>();
        foreach (var provider in Providers)
        {
            var degraded = recentLogs.Any(l =>
                Regex.IsMatch(l.Message, provider.Replace("_", "[ _-]?"), RegexOptions.IgnoreCase) &&
                Regex.IsMatch(l.Message, @"\b429\b|rate.?limit|circuit.?open|failed|error", RegexOptions.IgnoreCase));
            bool enabled = !(TryGet(config, $"{provider}_enabled", out var en) && en.ValueKind == JsonValueKind.False);
            bool isConfigured = configured.Contains(provider);
            stats.TryGetValue(provider, out var st);
            double? brier = st.Item1 > 0 ? st.Item2 / st.Item1 : null;
            weights.TryGetValue(provider, out var weight);
            var lastProb = latest.TryGetValue(provider, out var lat) ? lat.P : (double?)null;
            latest.TryGetValue(provider, out var latStamp);
            rows.Add(new ProviderRow(provider, enabled, isConfigured, degraded,
                lastProb, latStamp.Ts, st.Item1, brier, isConfigured && weights.Count > 0 && weight != 0 ? weight : null));
        }
        return rows;
    }

    // ── history ────────────────────────────────────────────────────────
    public static Dictionary<string, object>? BuildHistoryPoint(JsonElement? portfolio)
    {
        if (!portfolio.HasValue) return null;
        var p = portfolio.Value;
        double liquidation = 0;
        if (TryGet(p, "positions", out var positions) && positions.ValueKind == JsonValueKind.Array)
        {
            foreach (var pos in positions.EnumerateArray())
            {
                if (TryGet(pos, "book_depth_complete", out var bd) && bd.ValueKind == JsonValueKind.False) continue;
                double price = TryGet(pos, "liquidation_limit_price", out var lp) && lp.ValueKind == JsonValueKind.Number && lp.GetDouble() != 0
                    ? lp.GetDouble()
                    : TryGet(pos, "current_price", out var cp) && cp.ValueKind == JsonValueKind.Number ? cp.GetDouble() : 0;
                var shares = TryGet(pos, "shares", out var sh) && sh.ValueKind == JsonValueKind.Number ? sh.GetDouble() : 0;
                liquidation += shares * price;
            }
        }
        var bankroll = TryGet(p, "bankroll", out var b) && b.ValueKind == JsonValueKind.Number ? b.GetDouble() : 0;
        var equity = bankroll + liquidation;
        var high = TryGet(p, "high_water_mark", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetDouble() : 0;
        return new Dictionary<string, object>
        {
            ["timestamp"] = TryGet(p, "last_updated", out var lu) && lu.ValueKind == JsonValueKind.Number
                ? lu.GetDouble()
                : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["equity"] = equity,
            ["bankroll"] = bankroll,
            ["liquidation"] = liquidation,
            ["drawdown"] = high > 0 ? Math.Max(0, (high - equity) / high) : 0,
            ["daily_api_cost"] = TryGet(p, "daily_api_cost", out var dc) && dc.ValueKind == JsonValueKind.Number ? dc.GetDouble() : 0,
            ["total_api_cost"] = TryGet(p, "total_api_cost", out var tc) && tc.ValueKind == JsonValueKind.Number ? tc.GetDouble() : 0,
        };
    }

    public sealed record HistorySeries(
        string Mode, string Label, string Color, string Background, int Decimals, string Prefix, string Suffix,
        bool BeginAtZero, double[] Values);

    public static HistorySeries BuildHistorySeries(List<Dictionary<string, object>> points, string requestedMode)
    {
        var mode = requestedMode is "equity" or "drawdown" or "api" ? requestedMode : "equity";
        double[] values = mode switch
        {
            "drawdown" => points.Select(p => Math.Round(AsDict(p, "drawdown") * 100, 6)).ToArray(),
            "api" => points.Select(p => AsDict(p, "daily_api_cost")).ToArray(),
            _ => points.Select(p => AsDict(p, "equity")).ToArray(),
        };
        return mode switch
        {
            "drawdown" => new HistorySeries(mode, "Drawdown (%)", "#ef4444", "rgba(239,68,68,.10)", 1, "", "%", true, values),
            "api" => new HistorySeries(mode, "API today ($)", "#8b5cf6", "rgba(139,92,246,.10)", 3, "$", "", true, values),
            _ => new HistorySeries(mode, "Equity ($)", "#10b981", "rgba(16,185,129,.10)", 2, "$", "", false, values),
        };
    }

    private static double AsDict(Dictionary<string, object> d, string key) =>
        d.TryGetValue(key, out var v) && v is IConvertible c ? c.ToDouble(CultureInfo.InvariantCulture) : 0;

    public static int ClampPaneSize(int value, int min, int max)
    {
        max = Math.Max(min, max);
        return Math.Clamp(value, min, max);
    }

    // ── log parsing ────────────────────────────────────────────────────
    public sealed record LogEntry(string Timestamp, string Level, string Message, long TimestampMs);

    private static readonly Regex ConsoleLine = new(
        @"^\[(\d{2}):(\d{2}):(\d{2})\]\s+(trce|dbug|info|warn|fail|crit):\s+\S+\[\d+\]\s+(.*)$", RegexOptions.IgnoreCase);
    private static readonly Dictionary<string, string> LevelMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["trce"] = "TRACE", ["dbug"] = "DEBUG", ["info"] = "INFORMATION",
        ["warn"] = "WARNING", ["fail"] = "ERROR", ["crit"] = "CRITICAL",
    };

    public static (List<LogEntry> Entries, string Remaining) ParseProcessLogChunk(
        string buffer, string chunk, string fallbackLevel = "INFO", string? fallbackTimestamp = null)
    {
        var fbTs = fallbackTimestamp ?? DateTimeOffset.UtcNow.ToString("o");
        var lines = (buffer + (chunk ?? "")).Split(["\r\n", "\n"], StringSplitOptions.None);
        var remaining = lines[^1];
        var entries = new List<LogEntry>();
        foreach (var raw in lines[..^1])
        {
            var line = raw.Trim('\uFEFF');
            if (string.IsNullOrWhiteSpace(line)) continue;
            LogEntry? entry = null;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("message", out var msgEl))
                {
                    var ts = root.TryGetProperty("timestamp", out var t) && t.ValueKind == JsonValueKind.String
                        ? t.GetString()! : fbTs;
                    var level = root.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.String
                        ? l.GetString()! : fallbackLevel;
                    entry = new LogEntry(ts, level, msgEl.GetString() ?? "", AsTime(ts));
                }
            }
            catch (JsonException) { /* plain line */ }

            if (entry == null)
            {
                var m = ConsoleLine.Match(line);
                if (m.Success)
                {
                    // console lines carry time-of-day only; anchor to the fallback timestamp
                    if (DateTimeOffset.TryParse(fbTs, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var baseTs))
                    {
                        var anchored = new DateTimeOffset(baseTs.ToOffset(TimeSpan.Zero).DateTime,
                            new TimeSpan(baseTs.Offset.Hours, baseTs.Offset.Minutes, 0));
                        anchored = new DateTimeOffset(
                            anchored.Year, anchored.Month, anchored.Day,
                            int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value),
                            baseTs.Offset);
                        var ts = anchored.ToString("o");
                        entry = new LogEntry(ts, LevelMap.GetValueOrDefault(m.Groups[4].Value, "INFORMATION"),
                            m.Groups[5].Value.Trim(), AsTime(ts));
                    }
                    else
                        entry = new LogEntry(fbTs, LevelMap.GetValueOrDefault(m.Groups[4].Value, "INFORMATION"),
                            m.Groups[5].Value.Trim(), AsTime(fbTs));
                }
                else
                    entry = new LogEntry(fbTs, fallbackLevel, line.Trim(), AsTime(fbTs));
            }
            entries.Add(entry);
        }
        return (entries, remaining);
    }

    public static string CleanLogMessage(string message)
    {
        var ansi = new Regex(@"\x1B\[[0-?]*[ -/]*[@-~]");
        return ansi.Replace(message ?? "", "").Trim();
    }

    public static List<LogEntry> DedupeLogs(IEnumerable<LogEntry> entries)
    {
        var seen = new Dictionary<string, List<long>>();
        var result = new List<LogEntry>();
        foreach (var entry in entries)
        {
            var level = entry.Level.ToUpperInvariant() switch
            {
                "INFORMATION" => "INFO",
                "WARNING" => "WARN",
                var l => l,
            };
            var key = $"{level}\0{CleanLogMessage(entry.Message)}";
            var ts = entry.TimestampMs;
            if (!seen.TryGetValue(key, out var prior))
                seen[key] = prior = new();
            if (prior.Any(v => ts != 0 && v != 0 ? Math.Abs(ts - v) <= 2000 : ts == v)) continue;
            prior.Add(ts);
            result.Add(entry);
        }
        return result;
    }

    public static string FormatLogText(IEnumerable<LogEntry> entries) =>
        string.Join("\n", DedupeLogs(entries)
            .OrderBy(e => e.TimestampMs)
            .Select(e => $"{e.Timestamp}\t{e.Level.ToUpperInvariant(),-8}\t{CleanLogMessage(e.Message)}"));

    // ── notifications ──────────────────────────────────────────────────
    public sealed record Notification(string Kind, string Severity, string Timestamp, string Detail, string Id, bool Read);

    public static Notification? NotificationFromLog(LogEntry entry)
    {
        var detail = CleanLogMessage(entry.Message);
        if (detail.Length > 240) detail = detail[..240];
        if (detail.Length == 0) return null;
        var timestamp = string.IsNullOrEmpty(entry.Timestamp) ? DateTimeOffset.UtcNow.ToString("o") : entry.Timestamp;
        var level = entry.Level.ToUpperInvariant();

        var walletFlow = Regex.Match(detail, @"Wallet-flow shadow:\s*(\d+)\s+trades\b", RegexOptions.IgnoreCase);
        if (walletFlow.Success && long.Parse(walletFlow.Groups[1].Value) > 0)
            return new Notification("wallet_flow", "info", timestamp, detail, "", false);
        if (level is "ERROR" or "CRITICAL" ||
            Regex.IsMatch(detail, @"\b(?:ERROR|FAILED|FAILURE):|has no Internet access|bot was not started", RegexOptions.IgnoreCase))
            return new Notification("error", "critical", timestamp, detail, "", false);
        if (Regex.IsMatch(detail, @"\b(TRADE OK|BUY FILLED|SELL FILLED|POSITION (?:CLOSED|RESOLVED)|RESOLVED_(?:WON|LOST))\b", RegexOptions.IgnoreCase))
            return new Notification("trade", "success", timestamp, detail, "", false);
        if (Regex.IsMatch(detail, @"\[VPN\].*(TUNNEL READY|CONNECTED)|KILL SWITCH ACTIVE", RegexOptions.IgnoreCase))
            return new Notification("vpn", "success", timestamp, detail, "", false);
        if (Regex.IsMatch(detail, @"\b(HALT(?:ED)?|DEAD|RISK BLOCKED|PORTFOLIO DEAD|REFUSING TO START)\b", RegexOptions.IgnoreCase))
            return new Notification("risk", "warning", timestamp, detail, "", false);
        return null;
    }

    public static List<Notification> AppendNotification(List<Notification> items, Notification notification, int limit = 100)
    {
        if (string.IsNullOrEmpty(notification.Id)) return items;
        if (items.Any(i => i.Id == notification.Id)) return items;
        var result = new List<Notification> { notification with { Read = notification.Read } };
        result.AddRange(items);
        return result.Take(Math.Max(1, limit)).ToList();
    }

    public static List<Notification> MarkNotificationRead(List<Notification> items, string id) =>
        items.Select(i => i.Id == id ? i with { Read = true } : i).ToList();

    public static List<Notification> MarkAllNotificationsRead(List<Notification> items) =>
        items.Select(i => i.Read ? i : i with { Read = true }).ToList();

    public static int UnreadNotificationCount(List<Notification> items) => items.Count(i => !i.Read);

    // ── renderer math ──────────────────────────────────────────────────
    public static (int Won, int Total) ComputeWinRate(List<JsonElement> trades)
    {
        var queues = new Dictionary<string, List<double>>();
        int won = 0, total = 0;
        foreach (var t in trades.OrderBy(t => Num(t, "timestamp")))
        {
            var key = $"{Str(t, "condition_id")}:{Str(t, "side")}";
            var action = Str(t, "action");
            if (action == "BUY")
            {
                if (!queues.TryGetValue(key, out var q)) queues[key] = q = new();
                q.Add(Num(t, "size_usd"));
            }
            else if (action == "SELL")
            {
                var cost = queues.TryGetValue(key, out var q) ? q.Sum() : 0;
                var exit = Str(t, "exit_reason");
                var isWin = exit == "resolved_won" || exit == "take_profit" || Num(t, "size_usd") > cost;
                if (isWin) won++;
                total++;
                queues.Remove(key);
            }
        }
        return (won, total);
    }

    public sealed record PnlPoint(long Ts, double Pnl);

    public static List<PnlPoint> BuildPnlTimeline(List<JsonElement> trades)
    {
        if (trades.Count == 0) return new();
        var queues = new Dictionary<string, List<double>>();
        var points = new List<PnlPoint>();
        double cumPnl = 0;
        foreach (var t in trades.OrderBy(t => Num(t, "timestamp")))
        {
            var key = $"{Str(t, "condition_id")}:{Str(t, "side")}";
            var action = Str(t, "action");
            if (action == "BUY")
            {
                if (!queues.TryGetValue(key, out var q)) queues[key] = q = new();
                q.Add(Num(t, "size_usd"));
            }
            else if (action == "SELL")
            {
                var cost = queues.TryGetValue(key, out var q) ? q.Sum() : 0;
                var exit = Str(t, "exit_reason");
                double tradePnl;
                if (exit == "resolved_won") tradePnl = Num(t, "shares") - cost;
                else if (exit == "resolved_lost") tradePnl = -cost;
                else tradePnl = Num(t, "size_usd") - cost;
                cumPnl += tradePnl;
                points.Add(new PnlPoint((long)Num(t, "timestamp"), cumPnl));
                queues.Remove(key);
            }
        }
        return points;
    }

    private static readonly string[] CatPalette = Theme.CatPalette;
    private static readonly Dictionary<string, string> CatColorCache = new();
    private static int _catColorIdx;

    public static string GetCatColor(string cat)
    {
        if (!CatColorCache.TryGetValue(cat, out var color))
        {
            color = CatPalette[_catColorIdx++ % CatPalette.Length];
            CatColorCache[cat] = color;
        }
        return color;
    }

    // ── json helpers ───────────────────────────────────────────────────
    public static string Str(JsonElement el, string key) =>
        TryGet(el, key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    public static double Num(JsonElement el, string key) =>
        TryGet(el, key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    public static double? NumOrNull(JsonElement el, string key) =>
        TryGet(el, key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}
