using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;

namespace DualPlay;

public partial class App : Application
{
    private Mutex? singleInstance;
    private EventWaitHandle? showRequest;
    private RegisteredWaitHandle? showRegistration;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string? languageOverride = e.Args.FirstOrDefault(arg => arg is "--language=en" or "--language=ru");
        string[] args = e.Args.Where(arg => arg != languageOverride).ToArray();
        Locale.Language = languageOverride is null ? Settings.Load().Language : languageOverride[^2..];
        if (args.Length == 3 && args[0] == "--fireplace-stability" && int.TryParse(args[2], out int seconds))
        {
            _ = FireplaceStabilityTest.Run(this, args[1], Math.Clamp(seconds, 5, 7200));
            return;
        }
        if (args.Length == 2 && args[0] == "--fireplace-test")
        {
            _ = FireplaceTest.Run(this, args[1]);
            return;
        }
        if (args.Length == 2 && args[0] == "--package-check")
        {
            _ = PackageCaptureTest.Run(this, args[1]);
            return;
        }
        if (args.Length == 2 && args[0] == "--audio-fixture")
        {
            AudioTest.Play(this, args[1]);
            return;
        }
        if (args.Length == 2 && args[0] == "--audio-tree-fixture")
        {
            AudioTest.PlayChild(this, args[1]);
            return;
        }
        if (args.Length == 3 && args[0] == "--firefox-audio-test")
        {
            _ = FirefoxAudioTest.Run(this, args[1], args[2]);
            return;
        }
        if (args.Length == 2 && args[0] == "--audio-test")
        {
            _ = AudioTest.Run(this, args[1]);
            return;
        }
        if (args.Length == 3 && args[0] == "--perf-test")
        {
            _ = PerformanceTest.Run(this, args[1], args[2]);
            return;
        }
        if (args.Length == 2 && args[0] == "--workspace-test")
        {
            _ = WorkspaceTest.Run(this, args[1]);
            return;
        }
        if (args.Length == 3 && args[0] == "--cursor-guard" && int.TryParse(args[1], out int parent))
        {
            CursorLimit.Guard(parent, args[2]);
            Shutdown();
            return;
        }
        if (args.Length == 2 && args[0] == "--window-test")
        {
            _ = WindowTest.Run(this, args[1]);
            return;
        }
        if (args.Length == 2 && args[0] == "--visual-test")
        {
            _ = VisualTest.Run(this, args[1]);
            return;
        }
        if (args.Length == 2 && args[0] is "--self-test" or "--test-display-modes")
        {
            _ = SelfTest.Run(this, args[1], args[0] == "--test-display-modes");
            return;
        }
        showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DualPlay.ShowWindow");
        singleInstance = new Mutex(true, @"Local\DualPlay.Application.0.1", out bool owns);
        if (!owns)
        {
            showRequest.Set();
            Shutdown();
            return;
        }
        DispatcherUnhandledException += (_, failure) =>
        {
            try { Native.ProbeViewer(0); Native.StopProjection(); Native.RestoreAudio(); Native.RestoreDisplays(); } catch { }
            DesktopTheme.ShowMessage((Locale.IsRussian ? $"Работа DualPlay прервана.\n{failure.Exception.Message}" : $"DualPlay stopped unexpectedly.\n{failure.Exception.Message}"));
            failure.Handled = true;
            Shutdown(1);
        };
        var settings = Settings.Load();
        var window = new MainWindow(settings);
        MainWindow = window;
        showRegistration = ThreadPool.RegisterWaitForSingleObject(showRequest,
            (_, _) => Dispatcher.BeginInvoke(new Action(window.ShowMain)), null, Timeout.Infinite, false);
        if (settings.StartInTray) window.StartHidden();
        else window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        showRegistration?.Unregister(null);
        showRequest?.Dispose();
        singleInstance?.Dispose();
        base.OnExit(e);
    }
}
