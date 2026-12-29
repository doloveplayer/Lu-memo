using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using LuMemo.App.Services;

namespace LuMemo.App;

public partial class App : Application
{
    private WorkspaceController? _controller;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Avoid initializing heavy Direct3D9 GPU shader compiler DLLs (igc64/nvd3dumx)
        // for a minimalist 2D desktop sticky-note UI — dramatically cuts startup latency & RAM.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                if (_controller != null)
                {
                    string logPath = Path.Combine(_controller.Store.Paths.RecoveryDirectory, "ui-error.log");
                    File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {args.Exception}\n\n");
                }
            }
            catch { }

            MessageBox.Show(
                $"界面操作遇到意外异常（已记录到 recovery/ui-error.log，您的笔记数据未受影响）：\n{args.Exception.Message}",
                "Lu-memo",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            args.Handled = true;
        };

        base.OnStartup(e);

        string? customWorkspace = null;
        bool benchmarkStartup = false;
        string? benchmarkOutputPath = null;
        bool openInitialNote = true;

        for (int i = 0; i < e.Args.Length; i++)
        {
            switch (e.Args[i])
            {
                case "--workspace" when i + 1 < e.Args.Length:
                    customWorkspace = e.Args[++i];
                    break;
                case "--benchmark-startup":
                    benchmarkStartup = true;
                    break;
                case "--benchmark-out" when i + 1 < e.Args.Length:
                    benchmarkOutputPath = e.Args[++i];
                    break;
                case "--docked-only":
                    openInitialNote = false;
                    break;
            }
        }

        string workspaceDir = ResolveWorkspaceDirectory(customWorkspace);
        _controller = new WorkspaceController(workspaceDir);

        if (benchmarkStartup)
        {
            Dispatcher.BeginInvoke(() =>
            {
                using var proc = Process.GetCurrentProcess();
                double elapsedMs = Math.Max(1, (DateTime.Now - proc.StartTime).TotalMilliseconds);
                double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
                double privMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
                string line = $"STARTUP_MS={elapsedMs:F0};WORKING_SET_MB={wsMb:F2};PRIVATE_MB={privMb:F2}";
                if (!string.IsNullOrWhiteSpace(benchmarkOutputPath))
                    File.WriteAllText(benchmarkOutputPath, line);
                _controller.ExitApplication();
            }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        _controller.StartUi(openInitialNote: openInitialNote);
    }

    private static string ResolveWorkspaceDirectory(string? cliOverride)
    {
        if (!string.IsNullOrWhiteSpace(cliOverride))
            return cliOverride;

        // Portable-first: if a WorkNotes directory sits next to LuMemo.exe, use it directly.
        string portableCandidate = Path.Combine(AppContext.BaseDirectory, "WorkNotes");
        if (Directory.Exists(portableCandidate))
            return portableCandidate;

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LuMemo");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _controller?.Dispose();
        base.OnExit(e);
    }
}
