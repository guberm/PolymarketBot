using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PolymarketDashboard;

/// <summary>File-backed UI settings (dashboard-settings.json) — same keys as Electron.</summary>
public sealed class DashboardSettings
{
    private string _settingsPath = "dashboard-settings.json";

    private JsonObject _data = new();

    /// <summary>Repository root (bot root) discovered at boot — data dir is root\data.</summary>
    public string RepoRoot { get; private set; } = "";

    public static DashboardSettings Load(string repoRoot)
    {
        var path = Path.Combine(repoRoot, "dashboard-settings.json");
        var s = new DashboardSettings { _settingsPath = path, RepoRoot = repoRoot };
        try
        {
            if (File.Exists(path))
            {
                var node = JsonNode.Parse(File.ReadAllText(path));
                if (node is JsonObject o) s._data = o;
            }
        }
        catch { /* fresh settings on parse failure */ }
        return s;
    }

    public string? GetStr(string key) =>
        (_data[key] as JsonValue)?.GetValue<string>();

    public string GetStr(string key, string def) => GetStr(key) ?? def;

    public bool GetBool(string key, bool def)
    {
        if (_data[key] is not JsonValue v) return def;
        try { return v.GetValue<bool>(); }
        catch { return def; }
    }

    /// <summary>String list read (a JSON array, or a JSON string holding one).</summary>
    public List<string> GetStringList(string key)
    {
        try
        {
            if (_data[key] is JsonArray array)
                return array.OfType<JsonValue>().Select(v => v.GetValue<string>()).ToList();
            if (_data[key] is JsonValue value && value.TryGetValue<string>(out var raw) && raw.Length > 0)
                return System.Text.Json.JsonSerializer.Deserialize<string[]>(raw)?.ToList() ?? new();
        }
        catch { /* corrupt setting */ }
        return new();
    }

    /// <summary>Numeric read for values stored as JSON numbers (fractions, sizes).</summary>
    public double GetDouble(string key, double def)
    {
        if (_data[key] is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return parsed;
        }
        return def;
    }

    public int GetInt(string key, int def)
    {
        if (_data[key] is not JsonValue v) return def;
        try { return v.GetValue<int>(); }
        catch { return def; }
    }

    public List<DashboardModel.Notification> GetNotifications()
    {
        if (_data["notifications"] is not JsonArray arr) return new();
        var result = new List<DashboardModel.Notification>();
        foreach (var item in arr.OfType<JsonObject>())
        {
            var id = item["id"] is JsonValue idv ? idv.GetValue<string>() : null;
            var detail = item["detail"] is JsonValue dv ? dv.GetValue<string>() : null;
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(detail)) continue;
            result.Add(new DashboardModel.Notification(
                item["kind"] is JsonValue kv ? kv.GetValue<string>() : "info",
                item["severity"] is JsonValue sv ? sv.GetValue<string>() : "info",
                item["timestamp"] is JsonValue tv ? tv.GetValue<string>() : "",
                detail, id,
                item["read"] is JsonValue rv && rv.TryGetValue<bool>(out var read) && read));
        }
        return result.Take(100).ToList();
    }

    public void Set(string key, JsonNode? value)
    {
        if (value == null) _data.Remove(key); else _data[key] = value;
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(_settingsPath, _data.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false)); // no BOM — Windows PowerShell rule
        }
        catch { /* settings are best-effort */ }
    }
}

/// <summary>Small JSON file helpers shared across the app.</summary>
public static class Json
{
    public static JsonElement? ReadFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.Clone();
        }
        catch { return null; }
    }

    public static List<JsonElement> ReadLines(string path, int max)
    {
        var result = new List<JsonElement>();
        try
        {
            if (!File.Exists(path)) return result;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                JsonElement el;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    el = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    // non-JSON line → wrap like main.js readLines fallback
                    var wrapped = JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["timestamp"] = DateTimeOffset.UtcNow.ToString("o"),
                        ["level"] = "INFO",
                        ["message"] = line,
                    });
                    using var doc = JsonDocument.Parse(wrapped);
                    el = doc.RootElement.Clone();
                }
                result.Add(el);
            }
            if (result.Count > max) result = result.Skip(result.Count - max).ToList();
        }
        catch { /* mid-write retries on next tick */ }
        return result;
    }

    public static void WriteFile(string path, JsonNode node)
    {
        File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false)); // no BOM
    }
}
