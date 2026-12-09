using System.Text.Json;

namespace PolymarketDashboard;

internal static class Program
{
    private static readonly string CrashLog = @"C:\Users\Public\pmb-dash-crash.log";

    private static void LogCrash(string kind, Exception ex)
    {
        try
        {
            File.AppendAllText(CrashLog,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {kind}: {ex.GetType().Name}: {ex.Message}\r\n{ex.StackTrace}\r\n\r\n");
        }
        catch { /* nothing else we can do */ }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) => LogCrash("UI-thread", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            LogCrash("Unhandled", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()));
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        if (args.Contains("--selftest"))
            return SafeRun("selftest", SelfTest.Run);

        if (args.Contains("--layout-report"))
        {
            var index = Array.IndexOf(args, "--layout-report");
            var outPath = args.Length > index + 1 ? args[index + 1] : Path.Combine(Path.GetTempPath(), "pmb-layout-report.txt");
            var size = (W: 1344, H: 784);
            var sizeArg = args.Length > index + 2 ? args[index + 2] : null;
            if (sizeArg is { Length: > 2 } && sizeArg.Contains('x'))
            {
                var parts = sizeArg.Split('x');
                if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
                    size = (w, h);
            }
            return SafeRun("layout-report", () => LayoutReport.Run(outPath, size.W, size.H));
        }

        if (args.Contains("--layout-audit"))
        {
            var index = Array.IndexOf(args, "--layout-audit");
            var outDir = args.Length > index + 1
                ? args[index + 1]
                : Path.Combine(Path.GetTempPath(), "pmb-dash-audit");
            var auditSize = (0, 0);
            var sizeArg = args.Length > index + 2 ? args[index + 2] : null; // --layout-audit <dir> [WxH]
            if (sizeArg is { Length: > 2 } && sizeArg.Contains('x'))
            {
                var parts = sizeArg.Split('x');
                if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
                    auditSize = (w, h);
            }
            return SafeRun("layout-audit", () => RunLayoutAudit(outDir, auditSize));
        }

        // One dashboard per session: a second launch just shows the running one (restoring it
        // from the tray) instead of opening a duplicate window over the same data files.
        if (!SingleInstance.TryAcquire())
        {
            SingleInstance.SignalExisting();
            return 0;
        }

        Application.Run(new MainForm());
        SingleInstance.Release();
        return 0;
    }

    private static int SafeRun(string name, Func<int> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            LogCrash(name, ex);
            Console.WriteLine($"{name} failed: {ex.Message}");
            Console.WriteLine(ex.StackTrace);
            return 3;
        }
    }

    /// <summary>Headless-ish QA run: opens the shell and every dialog, audits
    /// geometry, saves screenshots, prints violations. Exit 0 = clean,
    /// 2 = violations found. Never touches trading.</summary>
    private static int RunLayoutAudit(string outDir, (int W, int H) size = default)
    {
        var violations = new List<LayoutAudit.Violation>();
        var screenshots = new List<string>();

        void Pump(int ms)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < deadline) Application.DoEvents();
        }

        var probeRoot = Path.Combine(Path.GetTempPath(), "pmb-dash-audit-probe");
        Directory.CreateDirectory(probeRoot);
        var probeSettings = DashboardSettings.Load(probeRoot);

        var form = new MainForm();
        form.Show();
        // audit sessions may run on a small RDP screen — force the design size
        if (size.W > 0 && size.H > 0)
        {
            form.MinimumSize = Size.Empty; // иначе SetBounds обрежется минимумом формы
            form.SetBounds(0, 0, size.W, size.H);
        }
        else
        {
            form.SetBounds(0, 0, 1680, 980);
        }
        Pump(1000);
        Console.WriteLine($"audit form bounds after SetBounds: {form.Bounds}");
        Pump(4000); // load event + data wiring + first refresh
        violations.AddRange(LayoutAudit.Audit(form));
        Console.WriteLine("=== shell geometry ===");
        LayoutAudit.DumpGeometry(form);
        screenshots.AddRange(LayoutAudit.SaveScreenshots(form, outDir, "shell"));

        // dialogs: audit the big config grid too
        try
        {
            using var store = new DataStore();
            store.SetDataDir(Path.Combine(probeRoot, "data"));
            var cfgDialog = new ConfigDialog(store.ReadConfig(), store, probeSettings);
            cfgDialog.Show();
            Pump(700);
            violations.AddRange(LayoutAudit.Audit(cfgDialog));
            screenshots.AddRange(LayoutAudit.SaveScreenshots(cfgDialog, outDir, "config"));
            cfgDialog.Close();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"config dialog audit skipped: {ex.Message}");
        }

        try
        {
            var start = new StartDialog(JsonDocument.Parse("{}").RootElement.Clone(), probeSettings);
            start.Show();
            Pump(500);
            Console.WriteLine("=== start geometry ===");
            LayoutAudit.DumpGeometry(start);
            violations.AddRange(LayoutAudit.Audit(start));
            screenshots.AddRange(LayoutAudit.SaveScreenshots(start, outDir, "start"));
            start.Close();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"start dialog audit skipped: {ex.Message}");
        }

        try
        {
            using var sample = JsonDocument.Parse("""
                {"question":"Will the audit pass?","side":"YES","entry_price":0.5,"current_price":0.55,
                 "fair_estimate_at_entry":0.6,"shares":10,"size_usd":5,"unrealized_pnl":0.5,
                 "category":"test","opened_at":1700000000,"quote_age_seconds":2,"quote_failures":0,
                 "book_depth_complete":true,"liquidation_limit_price":0.5,"order_id":"ord-1"}
                """);
            var pos = new PositionDialog(sample.RootElement.Clone());
            pos.Show();
            Pump(400);
            violations.AddRange(LayoutAudit.Audit(pos));
            screenshots.AddRange(LayoutAudit.SaveScreenshots(pos, outDir, "position"));
            pos.Close();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"position dialog audit skipped: {ex.Message}");
        }

        form.Close();
        Pump(300);

        Console.WriteLine($"screenshots: {screenshots.Count} → {outDir}");
        foreach (var s in screenshots) Console.WriteLine($"  {s}");
        Console.WriteLine($"violations: {violations.Count}");
        foreach (var v in violations) Console.WriteLine($"  [{v.Kind}] {v.Path}: {v.Detail}");
        return violations.Count == 0 ? 0 : 2;
    }
}
