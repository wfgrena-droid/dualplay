using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DualPlay;

internal static class SelfTest
{
    internal static async Task Run(Application app, string report, bool testModes)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var checks = new Dictionary<string, object>();
        Window? source = null;
        int exitCode = 0;
        try
        {
            checks["hotkeys"] = HotkeySet.Defaults().Select(binding =>
            {
                Require(HotkeySet.TryParse(binding, out var gesture), $"Invalid default shortcut: {binding}");
                return gesture;
            }).Distinct().Count();
            Require((int)checks["hotkeys"] == 8 && !HotkeySet.TryParse("Ctrl+Ctrl+X", out _) &&
                !HotkeySet.TryParse("B", out _) && !HotkeySet.TryParse("Ctrl+Alt+Bogus", out _), "Hotkey validation.");
            checks["modeMapping"] = Enum.GetValues<Mode>().All(mode => mode.Label().Length > 0) &&
                Mode.MonitorWithTv.IsShared() && !Mode.Tv.IsShared() && Mode.TvWithMonitor.PrimaryIsTv();

            var oldBindings = HotkeySet.Defaults()[..7];
            oldBindings[4] = "Ctrl+Alt+D";
            var migrated = HotkeySet.Upgrade(oldBindings);
            Require(migrated.Length == 8 && migrated[..7].SequenceEqual(oldBindings) && migrated[7] != oldBindings[4],
                "Existing hotkey assignments must survive upgrading.");
            string[] occupied = ["Ctrl+Alt+D", "Ctrl+Alt+5", "Ctrl+Alt+6", "Ctrl+Alt+7", "Ctrl+Alt+8", "Ctrl+Alt+9", "Ctrl+Alt+0"];
            var crowdedMigration = HotkeySet.Upgrade(occupied);
            Require(crowdedMigration[..7].SequenceEqual(occupied) && !occupied.Contains(crowdedMigration[7]),
                "Migration must preserve prior custom bindings even when the numeric alternatives are used.");
            var recovery = new DisplayRecovery();
            long now = 0;
            Mode? Observe(string? primary, bool tv, bool monitor, bool extended = false, bool allowed = true) =>
                recovery.Observe(Mode.TvWithMonitor, "tv", "monitor", primary, tv, monitor, extended, allowed, now += 2000);
            Require(Observe("tv", false, true) is null && Observe("tv", false, true, allowed: false) is null &&
                Observe("tv", false, true) == Mode.Monitor && Observe("tv", false, true) is null,
                "Loss must be confirmed and applied once, with a fullscreen guard.");
            Require(Observe("monitor", true, true, true) is null && Observe("monitor", true, true, true) is null,
                "A reconnect handled by Windows needs no topology write.");
            Require(Observe("monitor", true, false) is null && Observe("tv", true, false) is null &&
                Observe("tv", true, false) is null, "Respect failover already performed by Windows.");
            Require(Observe("tv", true, true) is null && Observe("tv", true, true) == Mode.TvWithMonitor &&
                Observe("tv", true, true) is null, "Restore an inactive peer once, with the current primary.");
            checks["displayRecoveryPolicy"] = true;

            var displayBuffer = new Native.Display[32];
            int displays = Native.GetDisplays(displayBuffer, displayBuffer.Length);
            Require(displays > 0, $"Display enumeration: {displays}");
            checks["displays"] = displayBuffer.Take(displays).Select(display => new
            {
                display.Title, display.Active, display.Available, display.Width, display.Height, display.Hz, display.Primary
            }).ToArray();

            if (testModes)
            {
                TestDisplayModes(displayBuffer.Take(displays).ToArray(), checks);
                return;
            }

            var audioBuffer = new Native.Audio[256];
            int audio = Native.GetAudio(audioBuffer, audioBuffer.Length);
            Require(audio >= 0, $"Core Audio enumeration: 0x{audio:X8}");
            checks["audioDevices"] = audioBuffer.Take(audio).Count(item => item.Kind == 0);
            checks["audioSessions"] = audioBuffer.Take(audio).Count(item => item.Kind == 1);

            var main = displayBuffer.Take(displays).First(display => display.Primary != 0);
            var border = new Border { Background = Brushes.DarkMagenta };
            source = new Window
            {
                Title = Locale.Text("DualPlay · Capture test", "DualPlay · проверка захвата"), Width = 390, Height = 300,
                Left = 18, Top = 18, Content = border, ShowInTaskbar = false, ShowActivated = false,
                WindowStyle = WindowStyle.ToolWindow
            };
            source.Show();
            await source.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            nint hwnd = new WindowInteropHelper(source).Handle;
            var viewer = displayBuffer.Take(displays).FirstOrDefault(display => display.Active != 0 && display.Primary == 0);
            var destination = viewer.Id is null ? main : viewer;
            int x = destination.X + Math.Max(410, destination.Width - 440);
            int y = destination.Y + 50;
            int black = Native.Project(0, 0, 60, x, y, 360, 240);
            Require(black == 0 && Native.ProjectionStats().State == 1, $"Black projector: 0x{black:X8}");
            checks["blackProjector"] = true;
            int result = Native.Project(hwnd, 0, 60, x, y, 360, 240);
            Require(result == 0, $"WGC initialization: 0x{result:X8}");
            await WaitForFrame(border, stats => stats.Displayed > 0);
            var first = Native.ProjectionStats();
            checks["capture"] = new { first.Captured, first.Displayed, first.Width, first.Height };
            source.Width = 440;
            source.Height = 335;
            await WaitForFrame(border, stats => stats.Width != first.Width && stats.Height != first.Height);
            var resized = Native.ProjectionStats();
            checks["resize"] = new { resized.Width, resized.Height };
            source.Close();
            source = null;
            for (int attempt = 0; attempt < 30 && Native.ProjectionStats().State != 3; attempt++)
                await Task.Delay(100);
            Require(Native.ProjectionStats().State == 3, "Closed-window callback did not reach black state.");
            checks["closedWindowBlack"] = true;

            // Exercise the real WPF window and tray paths without writing user settings.
            var uiSettings = new Settings { Monitor = main.Id, CloseToTray = false, AutoDisplay = false };
            var window = new MainWindow(uiSettings, visualTest: true) { ShowActivated = false };
            window.Show();
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Require(window.IsLoaded, "Main window did not load.");
            checks["mainWindow"] = true;
            window.Close();
        }
        catch (Exception error) { checks["failure"] = error.ToString(); exitCode = 1; }
        finally
        {
            Native.StopProjection();
            source?.Close();
            File.WriteAllText(report, JsonSerializer.Serialize(checks, new JsonSerializerOptions { WriteIndented = true }));
            app.Shutdown(exitCode);
        }
    }

    private static void TestDisplayModes(Native.Display[] connected, Dictionary<string, object> checks)
    {
        var tv = connected.Single(display => display.Active != 0 && display.Technology == 5);
        var monitor = connected.Single(display => display.Active != 0 && display.Technology == 10);
        var modes = new List<object>();
        checks["transitions"] = modes;
        var known = connected.ToDictionary(d => d.Id, d => (Display: d, Color: ReadColor(d.Id)));
        try
        {
            for (int repeat = 1; repeat <= 2; repeat++)
            foreach (var mode in Enum.GetValues<Mode>())
            {
                var main = mode.PrimaryIsTv() ? tv : monitor;
                var viewer = mode.PrimaryIsTv() ? monitor : tv;
                int status = Native.ApplyDisplays(main.Id, mode.IsShared() ? viewer.Id : "");
                var buffer = new Native.Display[32];
                int count = Native.GetDisplays(buffer, buffer.Length);
                var active = buffer.Take(Math.Max(0, count)).Where(item => item.Active != 0).Select(item => new
                {
                    item.Title, item.Width, item.Height, item.Hz, item.Primary,
                    color = ReadColor(item.Id),
                    sameTiming = known.TryGetValue(item.Id, out var prior) && item.Width == prior.Display.Width &&
                        item.Height == prior.Display.Height && Math.Abs(item.Hz - prior.Display.Hz) < .1,
                    sameColor = known.TryGetValue(item.Id, out prior) && ReadColor(item.Id) == prior.Color
                }).ToArray();
                modes.Add(new { repeat, mode = mode.ToString(), status, active });
                Require(status == 0, $"Display transition {mode}: {status}");
                Require(active.All(item => item.sameTiming), $"Windows changed the display timing in {mode}.");
            }
        }
        finally
        {
            int restored = Native.RestoreDisplays();
            checks["restoreStatus"] = restored;
            var buffer = new Native.Display[32];
            int count = Native.GetDisplays(buffer, buffer.Length);
            var active = buffer.Take(Math.Max(0, count)).Where(display => display.Active != 0).ToArray();
            checks["restoredDisplays"] = active.Select(d => new { d.Title, d.Width, d.Height, d.Hz, d.Primary }).ToArray();
            Require(restored == 0 && active.Length == connected.Count(d => d.Active != 0) &&
                active.All(d => connected.Any(before => before.Id == d.Id && before.Primary == d.Primary &&
                    before.Width == d.Width && before.Height == d.Height && before.X == d.X && before.Y == d.Y &&
                    Math.Abs(before.Hz - d.Hz) < 0.1)), "Original configuration was not restored.");
        }
    }

    private static string ReadColor(string id) => Native.GetDisplayColor(id, out int mode, out int depth, out int encoding) != 0
        ? $"{mode}/{depth}/{encoding}" : "unavailable";
    private static async Task WaitForFrame(Border content, Func<Native.Stats, bool> condition)
    {
        for (int i = 0; i < 40; i++)
        {
            content.Background = i % 2 == 0 ? Brushes.Teal : Brushes.DarkMagenta;
            await Task.Delay(100);
            var stats = Native.ProjectionStats();
            if (condition(stats)) return;
            Require(stats.Error == 0, $"Rendering failure 0x{stats.Error:X8}");
        }
        throw new InvalidOperationException("No expected WGC frame arrived.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
