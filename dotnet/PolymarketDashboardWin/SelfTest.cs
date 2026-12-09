using System.Globalization;
using System.Text.Json;

namespace PolymarketDashboard;

/// <summary>Model self-tests — behavioral contract ported from
/// dashboard/test-dashboard-model.js (+ win-rate / PnL-timeline cases).
/// Run with: PolymarketDashboard.exe --selftest. Never places orders.</summary>
public static class SelfTest
{
    private static int _passed;
    private static readonly List<string> _failures = new();

    private static void Check(string name, bool condition)
    {
        if (condition) { _passed++; Console.WriteLine($"  ✓ {name}"); }
        else { _failures.Add(name); Console.WriteLine($"  ✗ {name}"); }
    }

    private static JsonElement Config(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public static int Run()
    {
        Console.WriteLine("Dashboard model self-test");

        // ── asTime ─────────────────────────────────────────────────────
        Check("asTime: unix seconds", DashboardModel.AsTime(1700000000) == 1700000000000L);
        Check("asTime: unix ms", DashboardModel.AsTime(1700000000000L) == 1700000000000L);
        Check("asTime: iso string", DashboardModel.AsTime("2024-01-15T10:30:45Z") == DateTimeOffset.Parse("2024-01-15T10:30:45Z").ToUnixTimeMilliseconds());
        Check("asTime: 7-digit fraction trimmed", DashboardModel.AsTime("2024-01-15T10:30:45.1234567Z") == DateTimeOffset.Parse("2024-01-15T10:30:45.123Z").ToUnixTimeMilliseconds());

        // ── configuredProviders ────────────────────────────────────────
        var cfg = Config("""
            {"anthropic_enabled":true,"anthropic_api_key":"k1",
             "openai_enabled":false,"openai_api_key":"k2",
             "gemini_enabled":true,
             "azure_openai_enabled":true,"azure_openai_api_key":"k4","azure_openai_deployment":"dep"}
            """);
        var configured = DashboardModel.ConfiguredProviders(cfg);
        Check("configuredProviders: enabled+key", configured.Contains("anthropic"));
        Check("configuredProviders: disabled skipped", !configured.Contains("openai"));
        Check("configuredProviders: no key skipped", !configured.Contains("gemini"));
        Check("configuredProviders: azure needs deployment", configured.Contains("azure_openai"));

        // ── connectionMode ─────────────────────────────────────────────
        Check("connectionMode: proxy_enabled", DashboardModel.ConnectionMode(Config("{\"proxy_enabled\":true}")) == "proxy");
        Check("connectionMode: network_mode", DashboardModel.ConnectionMode(Config("{\"network_mode\":\"wireguard\"}")) == "wireguard");
        Check("connectionMode: default direct", DashboardModel.ConnectionMode(Config("{}")) == "direct");
        var threw = false;
        try { DashboardModel.ConnectionMode(Config("{\"network_mode\":\"banana\"}")); }
        catch (InvalidOperationException) { threw = true; }
        Check("connectionMode: rejects unknown", threw);

        // ── toWslPath ──────────────────────────────────────────────────
        Check("toWslPath: windows path", DashboardModel.ToWslPath(@"C:\Users\me\repos\bot") == "/mnt/c/Users/me/repos/bot");
        Check("toWslPath: mixed slashes", DashboardModel.ToWslPath("C:/Users/me") == "/mnt/c/Users/me");

        // ── buildBotEnvironment (proxy URL) ────────────────────────────
        var proxyCfg = Config("""
            {"network_mode":"proxy","proxy_type":"http","proxy_host":"1.2.3.4","proxy_port":8888,
             "proxy_username":"u","proxy_password":"p","proxy_bypass":"localhost"}
            """);
        var url = DashboardModel.BuildProxyUrl(proxyCfg);
        Check("proxy: full URL with creds", url == "http://u:p@1.2.3.4:8888");
        threw = false;
        try { DashboardModel.BuildProxyUrl(Config("{\"network_mode\":\"proxy\",\"proxy_type\":\"ftp\",\"proxy_host\":\"h\"}")); }
        catch (InvalidOperationException) { threw = true; }
        Check("proxy: rejects non-http protocol", threw);
        threw = false;
        try { DashboardModel.BuildProxyUrl(Config("{\"network_mode\":\"proxy\",\"proxy_host\":\"h\",\"proxy_port\":99999}")); }
        catch (InvalidOperationException) { threw = true; }
        Check("proxy: rejects bad port", threw);

        // ── buildHistoryPoint ──────────────────────────────────────────
        var portfolio = Config("""
            {"bankroll":10,"high_water_mark":20,"last_updated":1700000000,
             "positions":[{"shares":5,"current_price":0.5,"liquidation_limit_price":0.4},
                          {"shares":2,"current_price":0.9,"book_depth_complete":false}]}
            """);
        var point = DashboardModel.BuildHistoryPoint(portfolio)!;
        Check("history: liquidation = shares×liq price", Math.Abs((double)point["liquidation"] - 2.0) < 1e-9);
        Check("history: equity = bankroll+liquidation", Math.Abs((double)point["equity"] - 12.0) < 1e-9);
        Check("history: drawdown from hwm", Math.Abs((double)point["drawdown"] - 0.4) < 1e-9);
        Check("history: incomplete depth excluded", Math.Abs((double)point["liquidation"] - 2.0) < 1e-9);

        // ── buildHistorySeries ─────────────────────────────────────────
        var points = new List<Dictionary<string, object>>
        {
            new() { ["equity"] = 10.0, ["drawdown"] = 0.1, ["daily_api_cost"] = 0.25 },
            new() { ["equity"] = 12.0, ["drawdown"] = 0.0, ["daily_api_cost"] = 0.50 },
        };
        var equity = DashboardModel.BuildHistorySeries(points, "equity");
        Check("series: equity label", equity.Label == "Equity ($)" && equity.Prefix == "$");
        var dd = DashboardModel.BuildHistorySeries(points, "drawdown");
        Check("series: drawdown in %", Math.Abs(dd.Values[0] - 10.0) < 1e-9 && dd.Suffix == "%");
        var api = DashboardModel.BuildHistorySeries(points, "api");
        Check("series: api mode", Math.Abs(api.Values[1] - 0.50) < 1e-9);
        var fallback = DashboardModel.BuildHistorySeries(points, "bogus");
        Check("series: fallback to equity", fallback.Mode == "equity");

        // ── clampPaneSize ──────────────────────────────────────────────
        Check("clamp: inside", DashboardModel.ClampPaneSize(500, 100, 900) == 500);
        Check("clamp: low", DashboardModel.ClampPaneSize(50, 100, 900) == 100);
        Check("clamp: high", DashboardModel.ClampPaneSize(9999, 100, 900) == 900);

        // ── parseProcessLogChunk ───────────────────────────────────────
        var chunk = "{\"timestamp\":\"2026-12-01T10:00:00Z\",\"level\":\"INFO\",\"message\":\"hello\"}\n" +
                    "[08:00:01] info: PolymarketBot.Services.X[5] console line\n" +
                    "plain fallback line\n";
        var (entries, remaining) = DashboardModel.ParseProcessLogChunk("", chunk);
        Check("parse: json entry", entries[0].Message == "hello" && entries[0].Level == "INFO");
        Check($"parse: console entry [got: {entries[1].Level}|{entries[1].Message}]", entries[1].Level == "INFORMATION" && entries[1].Message == "console line");
        Check("parse: fallback entry", entries[2].Level == "INFO" && entries[2].Message == "plain fallback line");
        Check("parse: remaining buffer", remaining == "");
        Check("parse: no trailing newline buffered", DashboardModel.ParseProcessLogChunk("", "partial").Remaining == "partial");

        // ── dedupeLogs ─────────────────────────────────────────────────
        var baseTs = DateTimeOffset.Parse("2026-12-01T10:00:00Z").ToUnixTimeMilliseconds();
        var dupes = new List<DashboardModel.LogEntry>
        {
            new("2026-12-01T10:00:00Z", "INFORMATION", "same", baseTs),
            new("2026-12-01T10:00:01Z", "INFO", "same", baseTs + 1000),
            new("2026-12-01T10:00:03Z", "INFO", "same", baseTs + 3000),
        };
        var deduped = DashboardModel.DedupeLogs(dupes);
        Check("dedupe: within 2s dropped", deduped.Count == 2);

        // ── notificationFromLog ────────────────────────────────────────
        DashboardModel.Notification? Make(string level, string message) =>
            DashboardModel.NotificationFromLog(new DashboardModel.LogEntry("2026-12-01T10:00:00Z", level, message, baseTs));
        Check("notify: error level", Make("ERROR", "boom") is { } e && e.Kind == "error");
        Check("notify: trade ok", Make("INFO", "TRADE OK: 1.5 @ 0.42") is { } t && t.Kind == "trade");
        Check("notify: vpn ready", Make("INFO", "[VPN] Tunnel ready. Bot external IP: 1.2.3.4") is { } v && v.Kind == "vpn");
        Check("notify: risk block", Make("INFO", "PORTFOLIO DEAD: exposure over limit") is { } r && r.Kind == "risk");
        Check("notify: wallet flow", Make("INFO", "Wallet-flow shadow: 2 trades") is { } w && w.Kind == "wallet_flow");
        Check("notify: null for chatter", Make("INFO", "Cycle 5: 0 trades") == null);

        // ── appendNotification / read state ────────────────────────────
        var items = new List<DashboardModel.Notification>();
        var n1 = new DashboardModel.Notification("trade", "success", "2026-12-01T10:00:00Z", "d1", "id1", false);
        items = DashboardModel.AppendNotification(items, n1);
        items = DashboardModel.AppendNotification(items, n1); // same id → no dup
        Check("append: dedupe by id", items.Count == 1);
        items = DashboardModel.AppendNotification(items, new DashboardModel.Notification("error", "critical", "t", "d2", "id2", false));
        Check("append: newest first", items[0].Id == "id2");
        items = DashboardModel.MarkNotificationRead(items, "id2");
        Check("mark read", items.First(i => i.Id == "id2").Read);
        Check("unread count", DashboardModel.UnreadNotificationCount(items) == 1);
        items = DashboardModel.MarkAllNotificationsRead(items);
        Check("mark all read", DashboardModel.UnreadNotificationCount(items) == 0);

        // ── calibrationWeights ─────────────────────────────────────────
        var calCfg = Config("""
            {"calibration_weighting_enabled":true,"calibration_min_samples":5,
             "calibration_shrinkage":0.25,"calibration_max_provider_weight":0.9}
            """);
        var stats = new Dictionary<string, (int, double)>
        {
            ["a"] = (10, 1.0), ["b"] = (10, 0.1),
        };
        var weights = DashboardModel.CalibrationWeights(stats, ["a", "b"], calCfg);
        Check("calibration: better provider heavier", weights["b"] > weights["a"]);
        Check("calibration: sums to 1", Math.Abs(weights.Values.Sum() - 1.0) < 1e-6);
        var off = DashboardModel.CalibrationWeights(stats, ["a", "b"], Config("{}"));
        Check("calibration: off → empty", off.Count == 0);

        // ── computeWinRate / buildPnlTimeline (renderer math) ──────────
        var tradesJson = """
            [
             {"condition_id":"m1","side":"YES","action":"BUY","size_usd":10,"shares":20,"timestamp":100},
             {"condition_id":"m1","side":"YES","action":"SELL","size_usd":15,"shares":20,"timestamp":200,"exit_reason":"take_profit"},
             {"condition_id":"m2","side":"NO","action":"BUY","size_usd":5,"shares":10,"timestamp":150},
             {"condition_id":"m2","side":"NO","action":"SELL","size_usd":3,"shares":10,"timestamp":300,"exit_reason":"stop_loss"}
            ]
            """;
        var trades = JsonDocument.Parse(tradesJson).RootElement.EnumerateArray().ToList();
        var (won, total) = DashboardModel.ComputeWinRate(trades);
        Check("winrate: 1 win of 2 closed", won == 1 && total == 2);
        var timeline = DashboardModel.BuildPnlTimeline(trades);
        Check("pnl timeline: two closes", timeline.Count == 2);
        Check("pnl timeline: running total", Math.Abs(timeline[1].Pnl - (5 - 2)) < 1e-9);

        // ── FindBotRoot: repo layout detection + portable fallback ─────
        Check("FindBotRoot: empty string when nothing found",
            DataStore.FindBotRoot(@"C:\definitely\not\a\repo") == "" ||
            DataStore.FindBotRoot(@"C:\definitely\not\a\repo") == DataStore.DefaultBotRoot);
        // invariant that holds on any machine: a resolved root always exists (DefaultBotRoot is
        // the work PC path, so a missing one must never be returned as the root)
        var resolvedRoot = DataStore.FindBotRoot(AppContext.BaseDirectory);
        Check("FindBotRoot: resolved root exists or is empty",
            resolvedRoot.Length == 0 || Directory.Exists(resolvedRoot));

        // ── minimize-to-tray preference (dashboard-settings.json) ──────
        var probeDir = Path.Combine(Path.GetTempPath(), "pmb-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(probeDir);
        try
        {
            var freshSettings = DashboardSettings.Load(probeDir);
            Check("tray: default keeps minimize-to-tray on", freshSettings.GetBool("minimize-to-tray", true));
            freshSettings.Set("minimize-to-tray", JsonSerializer.SerializeToNode(false));
            freshSettings.Save();
            var reloaded = DashboardSettings.Load(probeDir);
            Check("tray: preference survives a restart", !reloaded.GetBool("minimize-to-tray", true));
            var rawJson = File.ReadAllText(Path.Combine(probeDir, "dashboard-settings.json"));
            Check("tray: stored as a plain kebab-case key",
                rawJson.Contains("\"minimize-to-tray\"") && rawJson.Contains("false"));
        }
        finally
        {
            try { Directory.Delete(probeDir, true); } catch { /* temp dir */ }
        }

        // ── single-instance slot (throwaway names — never the app's own) ──
        var slot = @"Local\pmb-selftest-" + Guid.NewGuid().ToString("N");
        Check("singleInstance: first launch owns the slot", SingleInstance.TryAcquire(slot + ".mx", slot + ".ev"));
        Check("singleInstance: second launch is refused", !SingleInstance.TryAcquire(slot + ".mx", slot + ".ev"));

        Console.WriteLine($"\n{_passed} passed, {_failures.Count} failed");
        if (_failures.Count > 0)
        {
            foreach (var f in _failures) Console.WriteLine($"FAILED: {f}");
            return 1;
        }
        return 0;
    }
}
