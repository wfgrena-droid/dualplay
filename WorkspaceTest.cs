using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;

namespace DualPlay;

internal static class WorkspaceTest
{
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out Native.Rect rect);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(nint dc, int x, int y);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Native.Point point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Native.Point point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flag);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, nuint extra);

    internal static async Task Run(Application app, string folder)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Directory.CreateDirectory(folder);
        var report = new Dictionary<string, object>();
        var displays = new Native.Display[32];
        int count = Native.GetDisplays(displays, displays.Length);
        var before = displays.Take(Math.Max(0, count)).Where(display => display.Active != 0).ToArray();
        using var route = new WindowRouting(app.Dispatcher, (_, _) => { });
        Process? firefox = null;
        Window? cover = null;
        MainWindow? controller = null;
        WindowSource? source = null;
        Native.Display? currentMain = null;
        int code = 0;
        GetCursorPos(out var pointer);
        try
        {
            Require(before.Length == 2, "Two active displays are required.");
            string executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Mozilla Firefox", "firefox.exe");
            Require(File.Exists(executable), "Firefox executable is missing.");
            string profile = Directory.CreateDirectory(Path.Combine(folder, "firefox-" + Guid.NewGuid().ToString("N"))).FullName;
            File.WriteAllText(Path.Combine(profile, "user.js"), """
                user_pref("browser.shell.checkDefaultBrowser", false);
                user_pref("browser.aboutwelcome.enabled", false);
                user_pref("browser.startup.homepage_override.mstone", "ignore");
                user_pref("browser.sessionstore.resume_from_crash", false);
                user_pref("browser.newtabpage.enabled", false);
                user_pref("datareporting.healthreport.uploadEnabled", false);
                user_pref("toolkit.telemetry.enabled", false);
                """);
            string animation = Path.Combine(folder, "animation.html");
            File.WriteAllText(animation, """
                <!doctype html><meta charset="utf-8"><title>DualPlay QA Motion</title>
                <style>body{background:#203444;color:white;font:48px system-ui}#box{margin:40px;width:50vw;height:60vh}</style>
                <div id="box"></div><div id="count"></div><script>
                const box=document.querySelector('#box'), count=document.querySelector('#count');
                let n=0;setInterval(()=>{box.style.backgroundColor='hsl('+(n*31%360)+' 85% 50%)';count.textContent=++n},65)
                </script>
                """);
            var launch = new ProcessStartInfo(executable) { UseShellExecute = false };
            foreach (string arg in new[] { "-no-remote", "-new-instance", "-profile", profile, new Uri(animation).AbsoluteUri })
                launch.ArgumentList.Add(arg);
            firefox = Process.Start(launch);
            for (int attempt = 0; attempt < 120 && source is null; attempt++)
            {
                source = Native.Windows().FirstOrDefault(window => window.Title.Contains("DualPlay QA Motion", StringComparison.Ordinal) &&
                    Native.WindowClass(window.Handle) == "MozillaWindowClass");
                if (source is null) await Task.Delay(150);
            }
            Require(source?.IsSameWindow == true, "Temporary Firefox window did not appear.");
            var running = source!;
            report["firefoxSeparateProfile"] = true;
            report["installerPackageCapability"] = Native.BorderAccess(0);
            var results = new List<object>();
            report["modes"] = results;
            controller = new MainWindow(new Settings { CloseToTray = false, AutoDisplay = false,
                Tv = before.Single(d => d.Technology == 5).Id, Monitor = before.Single(d => d.Technology == 10).Id,
                Background = ViewerBackground.Black }, visualTest: true) { ShowActivated = false };
            controller.Show();
            var controllerHandle = new WindowInteropHelper(controller).Handle;

            foreach (var original in before)
            {
                var other = before.Single(display => display.Id != original.Id);
                Native.SetWindowPos(controllerHandle, 0, other.X + 55, other.Y + 50, 900, 600, 0x0014);
                var button = (System.Windows.Controls.Button)controller.FindName(original.Technology == 5 ? "TvWithMonitorButton" : "MonitorWithTvButton");
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await Task.Delay(810);
                int total = Native.GetDisplays(displays, displays.Length);
                var main = displays.Take(total).Single(d => d.Id == original.Id);
                var viewer = displays.Take(total).Single(d => d.Id == other.Id);
                var location = Native.MonitorFromWindow(controllerHandle, 2);
                Require(main.Primary != 0 && Native.Monitor(main) == location,
                    $"Mode change did not move DualPlay to {main.Title}. Windows primary={main.Primary}, target={Native.Monitor(main)}, actual={location}.");
                currentMain = main;
                var wallpaper = new StringBuilder(32768);
                int wallpaperFound = Native.Wallpaper(viewer.Id, viewer.X, viewer.Y, wallpaper, wallpaper.Capacity);
                string demo = Path.Combine(folder, "wallpaper.bmp");
                using (var picture = new System.Drawing.Bitmap(16, 16))
                {
                    using var graphics = System.Drawing.Graphics.FromImage(picture);
                    graphics.Clear(System.Drawing.Color.FromArgb(29, 90, 153));
                    picture.Save(demo);
                }

                nint foreground = Native.GetForegroundWindow();
                Require(Native.ProjectConfigured(0, 0, 60, viewer.X, viewer.Y, viewer.Width, viewer.Height, demo, 0) == 0, "Wallpaper projector failed.");
                await Task.Delay(300);
                var dc = GetDC(0);
                uint pixel = GetPixel(dc, viewer.X + viewer.Width / 2, viewer.Y + viewer.Height / 2);
                ReleaseDC(0, dc);
                Require(pixel == 0x995A1D, $"Wallpaper pixel mismatch: {pixel:X}.");
                Require(Native.GetForegroundWindow() == foreground, "Projector changed the foreground window.");
                Native.StopProjection();

                Require(Native.SetWindowPos(running.Handle, 0, viewer.X + 80, viewer.Y + 80, 660, 430, 0x0014), "Could not position Firefox on viewer.");
                await Task.Delay(350);
                route.OnViewer(running.Handle, main, viewer);
                await Task.Delay(550);
                Require(Native.MonitorFromWindow(running.Handle, 0) == Native.Monitor(main), "Firefox was not returned to the primary display.");
                Native.ShowWindowAsync(running.Handle, 9);
                Native.SetWindowPos(running.Handle, -1, 0, 0, 0, 0, 0x0013);
                await Task.Delay(300);
                if (Native.GetForegroundWindow() != running.Handle && Native.GetWindowRect(running.Handle, out var browserBounds))
                {
                    var point = new Native.Point { X = browserBounds.Left + 125, Y = browserBounds.Bottom - 70 };
                    if (GetAncestor(WindowFromPoint(point), 2) == running.Handle)
                    {
                        SetCursorPos(point.X, point.Y);
                        mouse_event(2, 0, 0, 0, 0);
                        mouse_event(4, 0, 0, 0, 0);
                    }
                }
                await Task.Delay(250);

                using (var limit = new CursorLimit())
                {
                    GetClipCursor(out var clipBefore);
                    for (int attempt = 0; attempt < 8; attempt++)
                    {
                        limit.Refresh(true, running.Handle, main);
                        await Task.Delay(100);
                    }
                    GetClipCursor(out var clipAfter);
                    var work = WindowPlacementStore.WorkingArea(Native.Monitor(main));
                    bool applied = work is { } area && Same(area, clipAfter) && !Same(clipBefore, clipAfter);
                    limit.Release();
                    GetClipCursor(out var released);
                    report["cursor"] = new { applied, released = Same(clipBefore, released) };
                    Require(applied && Same(clipBefore, released), "Cursor clip or release did not behave as expected.");
                }

                Require(Native.ProjectConfigured(running.Handle, 0, 60, viewer.X, viewer.Y, viewer.Width, viewer.Height, demo, 0) == 0,
                    "Firefox capture failed.");
                int normal = await Frames();
                for (int attempt = 0; normal < 5 && attempt < 3; attempt++) normal += await Frames();
                var diagnostics = Native.ProjectionStats();
                if (normal < 5)
                {
                    using var picture = new System.Drawing.Bitmap(viewer.Width, viewer.Height);
                    using var graphics = System.Drawing.Graphics.FromImage(picture);
                    graphics.CopyFromScreen(viewer.X, viewer.Y, 0, 0, picture.Size);
                    picture.Save(Path.Combine(folder, "capture-diagnostic.png"));
                }
                Native.SetWindowPos(running.Handle, -2, 0, 0, 0, 0, 0x0013);
                cover = new Window { Title = Locale.Text("DualPlay · Occlusion test", "DualPlay · проверка перекрытия"), Width = 1000, Height = 680, Topmost = true,
                    ShowInTaskbar = false, Content = new System.Windows.Controls.Border { Background = System.Windows.Media.Brushes.SteelBlue } };
                cover.Show();
                Native.GetWindowRect(running.Handle, out var browser);
                Native.SetWindowPos(new WindowInteropHelper(cover).Handle, 0, browser.Left - 15, browser.Top - 15,
                    browser.Right - browser.Left + 30, browser.Bottom - browser.Top + 30, 0x0014);
                int covered = await Frames();
                cover.Close();
                cover = null;

                Require(route.Park(running, viewer), "Could not park Firefox.");
                await Task.Delay(400);
                bool moved = Native.MonitorFromWindow(running.Handle, 0) == Native.Monitor(viewer);
                int parked = await Frames();
                route.Unpark(main);
                await Task.Delay(450);
                bool restored = Native.MonitorFromWindow(running.Handle, 0) == Native.Monitor(main);

                Native.ShowWindowAsync(running.Handle, 6);
                await Task.Delay(350);
                int minimized = await Frames();
                bool minimizedState = Native.ProjectionStats().State == 5;
                Native.ShowWindowAsync(running.Handle, 9);
                await Frames();
                keybd_event(0x5B, 0, 0, 0);
                keybd_event(0x44, 0, 0, 0);
                keybd_event(0x44, 0, 2, 0);
                keybd_event(0x5B, 0, 2, 0);
                int winD;
                try { winD = await Frames(); }
                finally
                {
                    keybd_event(0x5B, 0, 0, 0);
                    keybd_event(0x44, 0, 0, 0);
                    keybd_event(0x44, 0, 2, 0);
                    keybd_event(0x5B, 0, 2, 0);
                }
                Native.StopProjection();
                Require(Native.ProjectConfigured(0, Native.Monitor(main), 60, viewer.X, viewer.Y, viewer.Width, viewer.Height, demo, 0) == 0,
                    "Display capture failed.");
                int wholeDisplay = await Frames();
                Native.StopProjection();
                Require(wholeDisplay > 0 && restored && moved, "Display capture or browser return failed.");
                results.Add(new { Main = main.Title, Viewer = viewer.Title, main.Hz, ViewerHz = viewer.Hz,
                    Wallpaper = wallpaperFound != 0, normal, covered, parked, moved, restored, minimized, minimizedState, winD, wholeDisplay,
                    diagnostic = new { diagnostics.State, diagnostics.Captured, diagnostics.Displayed, diagnostics.Error } });
            }
        }
        catch (Exception ex) { report["failure"] = ex.ToString(); code = 1; }
        finally
        {
            Native.StopProjection();
            cover?.Close();
            route.Unpark(currentMain);
            if (source?.IsSameWindow == true) PostMessage(source.Handle, 0x0010, 0, 0);
            firefox?.Dispose();
            controller?.Close();
            int error = Native.RestoreDisplays();
            int after = Native.GetDisplays(displays, displays.Length);
            report["restored"] = error == 0 && before.All(old => displays.Take(Math.Max(0, after)).Any(now =>
                now.Id == old.Id && now.Active == old.Active && now.Primary == old.Primary && now.X == old.X && now.Y == old.Y &&
                now.Width == old.Width && now.Height == old.Height && Math.Abs(now.Hz - old.Hz) < .1));
            SetCursorPos(pointer.X, pointer.Y);
            File.WriteAllText(Path.Combine(folder, "workspace-report.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            app.Shutdown(code);
        }
    }

    private static bool Same(Native.Rect a, Native.Rect b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    private static async Task<int> Frames()
    {
        int initial = Native.ProjectionStats().Displayed;
        for (int i = 0; i < 10; ++i)
        {
            await Task.Delay(120);
            _ = Native.ProjectionStats();
        }
        return Native.ProjectionStats().Displayed - initial;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
