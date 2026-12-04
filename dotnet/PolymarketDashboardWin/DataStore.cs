using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PolymarketDashboard;

/// <summary>Data-directory services: file resolution, JSON readers, watchers,
/// dashboard-history recording and the pmb-native.out tail (native launches
/// write there, not through spawn) — port of main.js data plumbing.</summary>
public sealed class DataStore : IDisposable
{
    public string DataDir { get; private set; } = "";
    public string BotRoot => Path.GetDirectoryName(DataDir) ?? "";
    public string ConfigPath => Path.Combine(BotRoot, "polymarket_bot_config.json");

    private readonly Dictionary<string, FileSystemWatcher> _watchers = new();
    private readonly System.Windows.Forms.Timer _nativeTailTimer = new() { Interval = 2000 };
    private long _nativeLogPos = -1;
    private string _nativeLogBuffer = "";
    private readonly Dictionary<string, DateTime> _watchDebounce = new();

    public DataStore()
    {
        _nativeTailTimer.Tick += (_, _) => TailNativeLog();
    }

    public event Action<string>? FileChanged;          // file name
    public event Action<DashboardModel.LogEntry>? BotOutput;
    public event Action<int>? BotStoppedNative;        // exit code (process we spawned)

    public string LogFile => Path.Combine(DataDir, "bot.log");
    public string PortfolioFile => Path.Combine(DataDir, "portfolio.json");
    public string TradesFile => Path.Combine(DataDir, "trades.jsonl");
    public string EstimatesFile => Path.Combine(DataDir, "estimates.jsonl");
    public string PendingOrdersFile => Path.Combine(DataDir, "pending-orders.json");
    public string HistoryFile => Path.Combine(DataDir, "dashboard-history.jsonl");

    public void SetDataDir(string dir)
    {
        DataDir = dir;
        SetupFileWatchers();
        SeedNativeLog();
    }

    public static string FindDataDir(string startDir) => Path.Combine(FindBotRoot(startDir), "data");

    /// <summary>Known bot repo location — portable exe launches (e.g. from
    /// Downloads) have no repo in their parent chain and fall back to this.</summary>
    public static readonly string DefaultBotRoot =
        @"C:\Users\michael.guber\Desktop\my repos\polymarket_bot";

    /// <summary>Walks up until a directory that holds the bot config or a
    /// live data dir — the native dashboard may run from bin/ or repo root.
    /// Returns "" when nothing is found (caller decides on the fallback).</summary>
    public static string FindBotRoot(string startDir)
    {
        for (var d = new DirectoryInfo(startDir); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "polymarket_bot_config.json"))) return d.FullName;
            if (File.Exists(Path.Combine(d.FullName, "data", "portfolio.json"))) return d.FullName;
        }
        if (File.Exists(Path.Combine(DefaultBotRoot, "polymarket_bot_config.json"))) return DefaultBotRoot;
        // Portable drop beside the bot repo (Downloads\PolymarketDashboard next to
        // Downloads\PolymarketBot): the hardcoded DefaultBotRoot is the work PC path and
        // does not exist on every machine, which left the dashboard blank.
        for (var d = new DirectoryInfo(startDir); d?.Parent is not null; d = d.Parent)
        {
            string[] siblings;
            try { siblings = Directory.GetDirectories(d.Parent.FullName); }
            catch { continue; }
            foreach (var sibling in siblings)
            {
                if (string.Equals(sibling, d.FullName, StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(Path.Combine(sibling, "polymarket_bot_config.json"))) return sibling;
                if (File.Exists(Path.Combine(sibling, "data", "portfolio.json"))) return sibling;
            }
        }
        return "";
    }

    // ── readers ────────────────────────────────────────────────────────
    /// <summary>Cheap change stamp: file times and sizes instead of serialising every record.
    /// The old JSON signature walked 2000 trades and 2000 estimates on every watcher event.</summary>
    public string DataStamp()
    {
        static string One(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? $"{info.LastWriteTimeUtc.Ticks}:{info.Length}" : "-";
            }
            catch { return "?"; }
        }

        return string.Join('|', One(PortfolioFile), One(TradesFile), One(EstimatesFile),
            One(PendingOrdersFile), One(HistoryFile));
    }

    public JsonElement? ReadPortfolio() => Json.ReadFile(PortfolioFile);
    public List<JsonElement> ReadTrades() => Json.ReadLines(TradesFile, 2000);
    public List<JsonElement> ReadEstimates() => Json.ReadLines(EstimatesFile, 2000);
    public List<DashboardModel.LogEntry> ReadLogs(int n)
    {
        var lines = Json.ReadLines(LogFile, n);
        return lines.Select(ToLogEntry).ToList();
    }

    public List<JsonElement> ReadPendingOrders()
    {
        var value = Json.ReadFile(PendingOrdersFile);
        if (value is not { } el || el.ValueKind != JsonValueKind.Object) return new();
        return el.EnumerateObject().Select(p => p.Value.Clone()).ToList();
    }

    public List<Dictionary<string, object>> ReadEquityHistory()
    {
        var lines = Json.ReadLines(HistoryFile, 2000);
        var result = new List<Dictionary<string, object>>();
        foreach (var el in lines)
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var dict = new Dictionary<string, object>();
            foreach (var prop in el.EnumerateObject())
            {
                object? v = prop.Value.ValueKind switch
                {
                    JsonValueKind.Number => prop.Value.GetDouble(),
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null,
                };
                if (v != null) dict[prop.Name] = v;
            }
            result.Add(dict);
        }
        return result;
    }

    public JsonElement ReadConfig() => Json.ReadFile(ConfigPath) ?? JsonSerializer.SerializeToElement(new { });

    public void WriteConfig(JsonNode cfg) => Json.WriteFile(ConfigPath, cfg);

    private static DashboardModel.LogEntry ToLogEntry(JsonElement el) =>
        DashboardModel.TryGet(el, "message", out _)
            ? new DashboardModel.LogEntry(
                DashboardModel.TryGet(el, "timestamp", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : DateTimeOffset.UtcNow.ToString("o"),
                DashboardModel.TryGet(el, "level", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()! : "INFO",
                DashboardModel.TryGet(el, "message", out var m) ? m.GetString() ?? "" : "",
                DashboardModel.AsTime(DashboardModel.TryGet(el, "timestamp", out var t2) && t2.ValueKind == JsonValueKind.String ? t2.GetString() : DateTimeOffset.UtcNow.ToString("o")))
            : new DashboardModel.LogEntry(
                DashboardModel.TryGet(el, "timestamp", out var t3) && t3.ValueKind == JsonValueKind.String ? t3.GetString()! : DateTimeOffset.UtcNow.ToString("o"),
                DashboardModel.TryGet(el, "level", out var l2) && l2.ValueKind == JsonValueKind.String ? l2.GetString()! : "INFO",
                el.ToString(),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    // ── history recording (dedupe by timestamp, like main.js) ──────────
    public void RecordHistory(JsonElement? portfolio)
    {
        var point = DashboardModel.BuildHistoryPoint(portfolio);
        if (point == null) return;
        try
        {
            long lastTs = 0;
            if (File.Exists(HistoryFile))
            {
                var last = Json.ReadLines(HistoryFile, 1);
                if (last.Count == 1 && DashboardModel.TryGet(last[0], "timestamp", out var ts) && ts.ValueKind == JsonValueKind.Number)
                    lastTs = (long)ts.GetDouble();
            }
            var timestamp = Convert.ToDouble(point["timestamp"]);
            if (lastTs == (long)timestamp) return;
            Directory.CreateDirectory(DataDir);
            var json = JsonSerializer.Serialize(point,
                new JsonSerializerOptions { WriteIndented = false });
            File.AppendAllText(HistoryFile, json + "\n", new UTF8Encoding(false));
        }
        catch { /* best effort */ }
    }

    // ── file watchers (debounced 300ms) ────────────────────────────────
    private static readonly string[] WatchedFiles =
    {
        "portfolio.json", "trades.jsonl", "bot.log", "estimates.jsonl", "pending-orders.json",
    };

    private void SetupFileWatchers()
    {
        foreach (var w in _watchers.Values) { try { w.Dispose(); } catch { } }
        _watchers.Clear();

        foreach (var file in WatchedFiles)
        {
            var full = Path.Combine(DataDir, file);
            var dir = Path.GetDirectoryName(full);
            if (dir is null || !Directory.Exists(dir)) continue;
            try
            {
                var w = new FileSystemWatcher(dir) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName, EnableRaisingEvents = true };
                w.Changed += (_, e) => OnWatchEvent(file, e.Name ?? file);
                w.Created += (_, e) => OnWatchEvent(file, e.Name ?? file);
                w.Renamed += (_, e) => OnWatchEvent(file, e.Name ?? file);
                _watchers[file] = w;
            }
            catch { /* watching is best-effort */ }
        }
    }

    private void OnWatchEvent(string file, string changed)
    {
        if (!string.Equals(changed, file, StringComparison.OrdinalIgnoreCase) &&
            !changed.StartsWith(Path.GetFileNameWithoutExtension(file), StringComparison.OrdinalIgnoreCase)) return;
        lock (_watchDebounce)
        {
            var now = DateTime.UtcNow;
            if (_watchDebounce.TryGetValue(file, out var last) && (now - last).TotalMilliseconds < 300) return;
            _watchDebounce[file] = now;
        }
        FileChanged?.Invoke(file);
    }

    // ── pmb-native.out tail ────────────────────────────────────────────
    private static readonly string NativeLogPath = @"C:\Users\Public\pmb-native.out";

    private void SeedNativeLog()
    {
        _nativeLogPos = -1; // seed on next tick
        if (!_nativeTailTimer.Enabled) _nativeTailTimer.Start();
    }

    private void TailNativeLog()
    {
        try
        {
            if (!File.Exists(NativeLogPath)) return;
            var size = new FileInfo(NativeLogPath).Length;
            if (_nativeLogPos < 0)
            {
                // First tick: show only the recent tail — the file holds every past run.
                foreach (var line in ReadLastLines(NativeLogPath, 50))
                {
                    if (line.StartsWith("{\"timestamp\"")) continue;
                    DashboardModel.LogEntry entry;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var p = doc.RootElement;
                        if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("message", out _))
                            entry = new DashboardModel.LogEntry(
                                p.TryGetProperty("timestamp", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : DateTimeOffset.UtcNow.ToString("o"),
                                p.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()! : "INFO",
                                p.TryGetProperty("message", out var m) ? m.GetString() ?? "" : line,
                                0);
                        else entry = new DashboardModel.LogEntry(DateTimeOffset.UtcNow.ToString("o"), "INFO", line, 0);
                    }
                    catch (JsonException) { entry = new DashboardModel.LogEntry(DateTimeOffset.UtcNow.ToString("o"), "INFO", line, 0); }
                    BotOutput?.Invoke(entry);
                }
                _nativeLogPos = size;
                return;
            }
            if (size < _nativeLogPos) { _nativeLogPos = 0; _nativeLogBuffer = ""; } // truncated/restarted
            var toRead = (int)Math.Min(size - _nativeLogPos, 200_000);
            if (toRead <= 0) return;
            using var fs = new FileStream(NativeLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(_nativeLogPos, SeekOrigin.Begin);
            var chunk = new byte[toRead];
            var read = fs.Read(chunk, 0, toRead);
            _nativeLogPos += read;
            var text = Encoding.UTF8.GetString(chunk, 0, read).Replace("\0", "");
            if (text.Length == 0) return;
            var (entries, remaining) = DashboardModel.ParseProcessLogChunk(_nativeLogBuffer, text, "INFO");
            _nativeLogBuffer = remaining;
            // skip bot.log JSON records that a redirect may have dropped in here
            foreach (var e in entries.Where(e => !e.Message.StartsWith("{\"timestamp\"")))
                BotOutput?.Invoke(e);
        }
        catch (IOException) { /* file held mid-write — next tick retries */ }
        catch { /* guard the timer */ }
    }

    public static List<string> ReadLastLines(string path, int n)
    {
        var result = new List<string>();
        try
        {
            if (!File.Exists(path)) return result;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                result.Add(line);
                if (result.Count > n) result.RemoveAt(0);
            }
        }
        catch { /* best effort */ }
        return result;
    }

    public void Dispose()
    {
        foreach (var w in _watchers.Values) { try { w.Dispose(); } catch { } }
        _watchers.Clear();
        _nativeTailTimer.Stop();
        _nativeTailTimer.Dispose();
    }
}
