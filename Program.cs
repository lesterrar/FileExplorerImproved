using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace FileExpImproved;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--bench")
        {
            // A WinExe has no console, so results go to the file named in args[2].
            string result = Bench(args[1]);
            File.WriteAllText(args.Length > 2 ? args[2] : Path.Combine(Path.GetTempPath(), "fe-bench.txt"), result);
            return;
        }
        // Some GPU drivers and remote sessions paint a blank window; software rendering is the fallback.
        if (Environment.GetEnvironmentVariable("FE_SOFTWARE_RENDER") == "1")
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        if (args.Length >= 2 && args[0] == "--selftest")
        {
            var testApp = new Application();
            var win = new MainWindow(null);
            win.Loaded += async (_, _) =>
            {
                await SelfTest.Run(win, args[1]);
                testApp.Shutdown();
            };
            testApp.Run(win);
            return;
        }
        var app = new Application();
        app.DispatcherUnhandledException += (_, e) =>
        {
            LogError(e.Exception);
            e.Handled = true; // keep the window alive; the log has the details
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogError(e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { LogError(e.Exception); e.SetObserved(); };
        app.Run(new MainWindow(args.Length > 0 ? args[0] : null));
    }

    /// Errors go to %TEMP%\fe-error.log so failures in background work are never silent.
    static void LogError(object ex)
    {
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "fe-error.log"),
                $"{DateTime.Now:G}\n{ex}\n\n");
        }
        catch (IOException) { }
    }

    /// Times one folder read, three runs, and prints the best run. Usage: FileExpImproved.exe --bench <folder>
    static string Bench(string folder)
    {
        long best = long.MaxValue;
        int count = 0;
        for (int run = 0; run < 3; run++)
        {
            var sw = Stopwatch.StartNew();
            count = Native.Enumerate(folder).Count();
            sw.Stop();
            best = Math.Min(best, sw.ElapsedMilliseconds);
        }
        // Same per-entry work the window does (icon and type lookup), to find failures outside the window.
        var sb = new System.Text.StringBuilder($"native enumerate: {count} entries, best of 3 = {best} ms\n");
        try
        {
            int shown = 0;
            foreach (var e in Native.Enumerate(folder))
            {
                bool isDir = (e.Attributes & Native.FILE_ATTRIBUTE_DIRECTORY) != 0;
                var (icon, type) = IconCache.Get(e.Name, isDir);
                if (shown++ < 3) sb.AppendLine($"  {e.Name} -> icon={icon != null} type='{type}'");
            }
            sb.AppendLine("icon lookup: ok");
        }
        catch (Exception ex)
        {
            sb.AppendLine("icon lookup failed: " + ex);
        }
        return sb.ToString();
    }
}
