using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PolymarketDashboard;

/// <summary>Bot lifecycle — port of main.js start-bot/stop-bot:
/// VPN (wireguard/openvpn via WSL + vpn-runner.sh), dotnet (watchdog-first,
/// pre-compiled exe preference), python; bot.log rotation before spawn;
/// stdout/stderr parsing into log entries; native stop via schtasks/taskkill.</summary>
public sealed class BotProcessService
{
    private readonly DataStore _store;
    private Process? _botProcess;
    private DashboardModel.VpnLaunch? _activeVpn;

    public event Action<DashboardModel.LogEntry>? BotOutput;
    public event Action<int>? BotStopped; // exit code, null → -1

    public bool IsRunning => _botProcess is { } p && !p.HasExited;

    public BotProcessService(DataStore store) => _store = store;

    public (bool Running, int? Pid) Status() => (IsRunning, _botProcess?.Id);

    public (string Pid, string Mode)? StartFromWatchdog(JsonElement config)
    {
        var watchdogExe = Path.Combine(_store.BotRoot, "scripts", "WatchdogWin", "bin", "Release", "net8.0", "win-x64", "publish", "PMBWatchdog.exe");
        var watchdogOn = !DashboardModel.TryGet(config, "watchdog_enabled", out var we) || we.ValueKind != JsonValueKind.False;
        if (!watchdogOn) return null;
        Process.Start(new ProcessStartInfo(watchdogExe) { UseShellExecute = true, CreateNoWindow = true });
        return ("0", "watchdog");
    }

    /// <summary>Returns pid string ("0" for native watchdog launch) or throws with the error message.</summary>
    public string Start(string mode, bool verbose, bool console, JsonElement config)
    {
        if (IsRunning) throw new InvalidOperationException("Already running");

        var root = _store.BotRoot;
        var network = DashboardModel.ConnectionMode(config);
        string cmd, args = "", cwd = root;
        bool useShell = true;

        if (network is "wireguard" or "openvpn")
        {
            var scriptPath = Path.Combine(AppContext.BaseDirectory, "vpn-runner.sh");
            var vpn = new DashboardModel.VpnLaunch(
                DashboardModel.TryGet(config, "vpn_wsl_distro", out var d) ? d.GetString() ?? "Ubuntu" : "Ubuntu",
                scriptPath);
            var (fileName, vpnArgs) = DashboardModel.BuildVpnLaunch(
                vpn, _store.ConfigPath, _store.DataDir, root, mode, verbose, console);
            cmd = fileName;
            args = vpnArgs;
            useShell = false;
            _activeVpn = vpn;
        }
        else if (mode == "dotnet")
        {
            // watchdog_enabled in the bot config makes the watchdog optional:
            // false → spawn the bot directly below, no guardian.
            var watchdogOn = !DashboardModel.TryGet(config, "watchdog_enabled", out var we) || we.ValueKind != JsonValueKind.False;
            if (watchdogOn)
            {
                var watchdogExe = Path.Combine(root, "scripts", "WatchdogWin", "bin", "Release", "net8.0", "win-x64", "publish", "PMBWatchdog.exe");
                // Native launch: spawn the watchdog exe directly (scheduled-task /Run is
                // account-bound and fails with Access denied from another user session).
                // The watchdog itself checks dotnet: alive → it just waits; dead → starts
                // the bot detached (proxy env composed from polymarket_bot_config.json)
                // and auto-restarts it on death. The dashboard only views the log.
                Process.Start(new ProcessStartInfo(watchdogExe) { UseShellExecute = true, CreateNoWindow = true });
                return "0";
            }

            var projDir = Path.Combine(root, "dotnet", "PolymarketBot");
            var extraArgs = new List<string>();
            if (verbose) extraArgs.Add("--verbose");
            if (console) extraArgs.Add("--console");

            // Prefer running the pre-compiled binary directly to avoid recompilation
            // locking PolymarketBot.exe while a previous instance is still running.
            var exeCandidates = new[]
            {
                Path.Combine(projDir, "bin", "Release", "net8.0", "PolymarketBot.exe"),
                Path.Combine(projDir, "bin", "Debug", "net8.0", "PolymarketBot.exe"),
            };
            var existingExe = exeCandidates.FirstOrDefault(File.Exists);
            if (existingExe is not null)
            {
                cmd = existingExe;
                args = string.Join(" ", extraArgs.Select(DashboardModel.Quote));
                cwd = projDir;
                useShell = false; // direct exe path — shell:true would split at spaces in path
            }
            else
            {
                // First-ever run — must compile. Pass extra args after '--'.
                cmd = "dotnet";
                args = extraArgs.Count > 0 ? "run -- " + string.Join(" ", extraArgs.Select(DashboardModel.Quote)) : "run";
                cwd = projDir;
            }
        }
        else
        {
            cmd = "python";
            var pyArgs = new List<string> { "main.py" };
            if (verbose) pyArgs.Add("--verbose");
            if (console) pyArgs.Add("--console");
            args = string.Join(" ", pyArgs.Select(DashboardModel.Quote));
            cwd = Path.Combine(root, "python");
        }

        // Rotate previous bot.log → bot-TIMESTAMP.log so each session is isolated
        try
        {
            var logFile = _store.LogFile;
            if (File.Exists(logFile) && new FileInfo(logFile).Length > 0)
            {
                var ts = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd_HH-mm-ss");
                File.Move(logFile, Path.Combine(_store.DataDir, $"bot-{ts}.log"));
            }
        }
        catch { /* rotation is best-effort */ }

        var env = BuildBotEnvironment(config);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = cmd,
                Arguments = args,
                WorkingDirectory = cwd,
                UseShellExecute = useShell,
                CreateNoWindow = true,
                RedirectStandardOutput = !useShell,
                RedirectStandardError = !useShell,
            };
            if (!useShell)
            {
                foreach (var (key, value) in env) psi.Environment[key] = value;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
            }
            _botProcess = Process.Start(psi)!;
            _activeVpn = network is "wireguard" or "openvpn"
                ? new DashboardModel.VpnLaunch(
                    DashboardModel.TryGet(config, "vpn_wsl_distro", out var d2) ? d2.GetString() ?? "Ubuntu" : "Ubuntu",
                    Path.Combine(AppContext.BaseDirectory, "vpn-runner.sh"))
                : null;

            if (!useShell)
            {
                _botProcess.OutputDataReceived += (_, e) => Forward(e.Data, "INFO");
                _botProcess.ErrorDataReceived += (_, e) => Forward(e.Data, "WARNING");
                _botProcess.BeginOutputReadLine();
                _botProcess.BeginErrorReadLine();
            }
            _botProcess.Exited += (_, _) => OnBotExited();
            _botProcess.EnableRaisingEvents = true;
            return _botProcess.Id.ToString();
        }
        catch
        {
            _botProcess = null;
            _activeVpn = null;
            throw;
        }
    }

    private string? _outBuffer;
    private string? _errBuffer;

    private void Forward(string? data, string level)
    {
        if (data == null) return;
        var buffer = level == "INFO" ? _outBuffer : _errBuffer;
        var (entries, remaining) = DashboardModel.ParseProcessLogChunk(buffer ?? "", data + "\n", level);
        if (level == "INFO") _outBuffer = remaining; else _errBuffer = remaining;
        // spawn-streamed output feeds the UI here; native tail covers file-backed runs.
        foreach (var entry in entries)
            BotOutput?.Invoke(entry);
    }

    private void OnBotExited()
    {
        var code = 0;
        try { code = _botProcess?.ExitCode ?? 0; } catch { code = -1; }
        _botProcess = null;
        _activeVpn = null;
        BotStopped?.Invoke(code);
        BotStoppedNative?.Invoke(code);
    }

    public async Task StopAsync()
    {
        // Native stop: end the watchdog task (so it does not revive the bot), then
        // kill any running bot processes.
        try
        {
            using var p = Process.Start(new ProcessStartInfo("schtasks", "/End /TN PMBWatchdogExe")
            { UseShellExecute = false, CreateNoWindow = true });
            p?.WaitForExit(3000);
        }
        catch { }
        try
        {
            using var p = Process.Start(new ProcessStartInfo("taskkill", "/F /IM dotnet.exe")
            { UseShellExecute = false, CreateNoWindow = true });
            p?.WaitForExit(3000);
        }
        catch { }
        _botProcess = null;

        if (_activeVpn is { } vpn)
        {
            _activeVpn = null;
            try
            {
                var stopArgs = $"-d {vpn.Distro} -u root -- bash {DashboardModel.Quote(DashboardModel.ToWslPath(vpn.ScriptPath))} --stop --data {DashboardModel.Quote(DashboardModel.ToWslPath(_store.DataDir))}";
                using var stopper = Process.Start(new ProcessStartInfo("wsl.exe", stopArgs)
                { UseShellExecute = false, CreateNoWindow = true });
                var done = stopper is null;
                if (stopper is not null)
                {
                    var wait = Task.Run(() => stopper.WaitForExit(10000));
                    done = await Task.WhenAny(wait, Task.Delay(10000)) == wait;
                    if (!done) { try { stopper.Kill(); } catch { } }
                }
            }
            catch { /* VPN stop is best-effort */ }
        }
        else if (_botProcess is { } bp && !bp.HasExited)
        {
            try { bp.Kill(); } catch { }
        }
        await Task.CompletedTask;
    }

    public Dictionary<string, string> BuildBotEnvironment(JsonElement config)
    {
        var env = new Dictionary<string, string>();
        if (DashboardModel.ConnectionMode(config) != "proxy") return env;
        var proxy = DashboardModel.BuildProxyUrl(config);
        foreach (var key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
            env[key] = proxy;
        if (DashboardModel.TryGet(config, "proxy_bypass", out var pb) && !string.IsNullOrWhiteSpace(pb.GetString()))
        {
            var bypass = pb.GetString()!.Trim();
            env["NO_PROXY"] = bypass;
            env["no_proxy"] = bypass;
        }
        return env;
    }

    public static void OpenInExplorer(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); }
        catch { /* ignore */ }
    }
}
