using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace DualPlay;

internal static class WindowTest
{
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Native.Point point);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, nuint extra);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Native.Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Native.Point point);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);

    internal static async Task Run(Application app, string folder)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Directory.CreateDirectory(folder);
        var report = new Dictionary<string, object>();
        var displays = new Native.Display[32];
        int count = Native.GetDisplays(displays, displays.Length);
        var two = displays.Take(Math.Max(0, count)).Where(display => display.Active != 0).ToArray();
        MainWindow? window = null;
        GetCursorPos(out var cursor);
        int code = 0;
        try
        {
            Require(two.Length == 2, "Two active displays are necessary for the window test.");
            var primary = two.Single(display => display.Primary != 0);
            var secondary = two.Single(display => display.Primary == 0);
            var settings = new Settings { AutoDisplay = false, CloseToTray = false, Monitor = two.Single(display => display.Technology == 10).Id,
                Tv = two.Single(display => display.Technology == 5).Id };
            window = new MainWindow(settings, visualTest: true) { ShowActivated = true, Topmost = true };
            window.Show();
            window.Activate();
            nint hwnd = new WindowInteropHelper(window).Handle;
            WindowPlacementStore.Restore(hwnd, null);
            await Pause(window);
            var shell = (FrameworkElement)window.FindName("Shell");
            if (Native.GetForegroundWindow() != hwnd)
                Click(shell.PointToScreen(new Point(shell.ActualWidth * .38, 21)));
            await Pause(window);
            Require(Native.GetForegroundWindow() == hwnd, "Test app could not take foreground.");
            var scroll = (ScrollViewer)window.FindName("HomeScroll");
            Require(scroll.ScrollableHeight <= 1, $"Home overflows at default size: {scroll.ScrollableHeight}");
            report["homeDefault"] = new { scroll.ScrollableHeight, dpi = GetDpiForWindow(hwnd), window.ActualWidth, window.ActualHeight };
            Save(window, folder, "01-normal");

            Point caption = shell.PointToScreen(new Point(shell.ActualWidth * .38, 21));
            Require(Hit(hwnd, caption) == 2, "Free header is not HTCAPTION.");
            var max = (Button)window.FindName("MaximizeButton");
            Point maxPoint = Center(max);
            nint maxHit = Hit(hwnd, maxPoint);
            Require(maxHit == 9, $"Maximize button reports hit {maxHit} instead of HTMAXBUTTON for Windows Snap.");
            SetCursorPos((int)maxPoint.X, (int)maxPoint.Y);
            await Task.Delay(1300);
            Save(window, folder, "02-snap-hover");

            var before = Bounds(hwnd);
            await Drag(caption, new Point(caption.X - 45, caption.Y + 25));
            await Pause(window);
            var moved = Bounds(hwnd);
            Require(Math.Abs(moved.Left - before.Left) >= 20 || Math.Abs(moved.Top - before.Top) >= 20, "Dragging the caption did not move the window.");
            report["drag"] = true;

            int inset = (int)Math.Round(GetDpiForWindow(hwnd) / 96d * 4);
            var corner = new Point(moved.Right - inset, moved.Top + inset);
            Require(Hit(hwnd, corner) == 14, "Resize corner did not report HTTOPRIGHT.");
            await Drag(corner, new Point(corner.X - 100, corner.Y + 75));
            await Pause(window);
            Require(Bounds(hwnd).Right - Bounds(hwnd).Left <= moved.Right - moved.Left - 30, "Corner dragging did not resize the window.");
            report["resize"] = true;

            Click(Center((Button)window.FindName("MinimizeButton")));
            await Pause(window);
            Require(Native.IsIconic(hwnd), "Minimize control did not minimize.");
            SystemCommands.RestoreWindow(window);
            await Pause(window);
            Require(!Native.IsIconic(hwnd), "Could not restore a minimized window.");
            report["minimizeRestore"] = true;

            Click(Center(max));
            await Pause(window);
            Require(window.WindowState == WindowState.Maximized, "Maximize button did not maximize.");
            VerifyWorkArea(hwnd, shell);
            Save(window, folder, "03-primary-maximized");
            Click(Center(max));
            await Pause(window);
            Require(window.WindowState == WindowState.Normal, "Caption restore button did not restore.");

            caption = shell.PointToScreen(new Point(shell.ActualWidth * .38, 21));
            Click(caption);
            await Task.Delay(78);
            Click(caption);
            await Pause(window);
            Require(window.WindowState == WindowState.Maximized, "Caption double click did not maximize.");
            caption = shell.PointToScreen(new Point(shell.ActualWidth * .38, 21));
            Click(caption);
            await Task.Delay(78);
            Click(caption);
            await Pause(window);
            Require(window.WindowState == WindowState.Normal, "Caption double click did not restore.");
            report["doubleClickAndCaptionButtons"] = true;

            nint initialMonitor = Native.MonitorFromWindow(hwnd, 2);
            WinMove(secondary.X >= primary.X ? (byte)0x27 : (byte)0x25);
            await Pause(window);
            Require(Native.MonitorFromWindow(hwnd, 2) != initialMonitor, "Win+Shift+arrow did not move the test window.");
            report["winShiftMove"] = new { changed = true, dpi = GetDpiForWindow(hwnd) };
            Require(scroll.ScrollableHeight <= 1, $"Home overflows after monitor move: {scroll.ScrollableHeight}");
            Save(window, folder, "04-secondary-normal");

            Click(Center(max));
            await Pause(window);
            Require(window.WindowState == WindowState.Maximized, "Maximize on second display failed.");
            VerifyWorkArea(hwnd, shell);
            Save(window, folder, "05-secondary-maximized");
            report["maximizeBothWorkAreas"] = true;
            nint maximizedMonitor = Native.MonitorFromWindow(hwnd, 2);
            WinMove(secondary.X >= primary.X ? (byte)0x25 : (byte)0x27);
            await Pause(window);
            Require(window.WindowState == WindowState.Maximized && Native.MonitorFromWindow(hwnd, 2) != maximizedMonitor,
                "A maximized window could not travel via Win+Shift+arrow.");
            VerifyWorkArea(hwnd, shell);
            report["maximizedWinShiftMove"] = true;
            Click(Center(max));
            await Pause(window);

            var otherScreen = Forms.Screen.FromHandle(hwnd);
            var originalScreen = Forms.Screen.AllScreens.First(screen => screen.DeviceName != otherScreen.DeviceName);
            caption = shell.PointToScreen(new Point(shell.ActualWidth * .38, 21));
            await Drag(caption, new Point(originalScreen.WorkingArea.Left + originalScreen.WorkingArea.Width * .5,
                originalScreen.WorkingArea.Top + originalScreen.WorkingArea.Height * .35));
            await Pause(window);
            Require(Forms.Screen.FromHandle(hwnd).DeviceName == originalScreen.DeviceName, "Mouse drag did not move the window back.");
            report["mouseMoveBetweenDisplays"] = true;

            var primaryHandle = Native.Monitor(primary);
            if (Native.MonitorFromWindow(hwnd, 2) == primaryHandle)
            {
                WinMove(secondary.X >= primary.X ? (byte)0x27 : (byte)0x25);
                await Pause(window);
            }
            Require(Native.MonitorFromWindow(hwnd, 2) != primaryHandle, "Test window must begin on the display being disconnected.");
            int result = Native.ApplyDisplays(primary.Id, "");
            Require(result == 0, $"Logical disconnect failed: {result}");
            await Pause(window, 1550);
            Require(Forms.Screen.AllScreens.Length == 1, "Windows retained the other display in the active topology.");
            var work = Forms.Screen.FromHandle(hwnd).WorkingArea;
            var recovered = Bounds(hwnd);
            Require(recovered.Top >= work.Top && recovered.Top + 48 <= work.Bottom && recovered.Left >= work.Left &&
                recovered.Right <= work.Right + 1, "Window caption is not reachable after removing its display.");
            var offRole = (TextBlock)window.FindName(secondary.Technology == 10 ? "MonitorRole" : "TvRole");
            for (int attempt = 0; attempt < 12 && offRole.Text != Locale.Text("Off", "Отключён"); attempt++)
                await Pause(window, 250);
            Require(offRole.Text == Locale.Text("Off", "Отключён"), $"Disconnected display reported «{offRole.Text}».");

            report["logicalDisconnectRecovery"] = true;
            Save(window, folder, "06-one-display");

            var observed = WindowPlacementStore.Observe(hwnd);
            Require(observed is not null, "Normal bounds were not recorded.");
            WindowPlacementStore.Restore(hwnd, observed! with { Display = "missing-display", Left = -25000, Top = -30000 });
            await Pause(window);
            recovered = Bounds(hwnd);
            Require(recovered.Top >= work.Top && recovered.Left >= work.Left && recovered.Right <= work.Right + 1,
                "Invalid saved coordinates were not repaired.");
            report["invalidSavedPlacement"] = true;
            var saved = WindowPlacementStore.Observe(hwnd) ?? throw new InvalidOperationException("No normal window bounds.");
            string path = Path.Combine(folder, "placement-test.json");
            WindowPlacementStore.Save(saved, path);
            Click(Center((Button)window.FindName("CloseButton")));
            await Pause(window);
            Require(!Native.IsWindow(hwnd), "Close button did not close the test window.");
            report["close"] = true;
            window = new MainWindow(settings, visualTest: true) { ShowActivated = false };
            window.Show();
            hwnd = new WindowInteropHelper(window).Handle;
            WindowPlacementStore.Restore(hwnd, WindowPlacementStore.Load(path));
            await Pause(window);
            var reloaded = WindowPlacementStore.Observe(hwnd);
            Require(reloaded is not null && saved.Display == reloaded.Display && Math.Abs(saved.Width - reloaded.Width) < 1 &&
                Math.Abs(saved.Height - reloaded.Height) < 1 && Math.Abs(saved.Left - reloaded.Left) < 1 &&
                Math.Abs(saved.Top - reloaded.Top) < 1, $"Saved bounds did not round-trip: {saved} / {reloaded}");
            report["savedPlacementRoundTrip"] = true;
        }
        catch (Exception ex) { report["failure"] = ex.ToString(); code = 1; }
        finally
        {
            if (window?.IsLoaded == true) window.Close();
            int restored = Native.RestoreDisplays();
            var after = new Native.Display[32];
            int finalCount = Native.GetDisplays(after, after.Length);
            bool original = finalCount > 0 && after.Take(finalCount).Count(d => d.Active != 0) == two.Length &&
                two.All(prior => after.Take(finalCount).Any(d => d.Id == prior.Id && d.Active == prior.Active &&
                d.Primary == prior.Primary && d.Width == prior.Width && d.Height == prior.Height &&
                d.X == prior.X && d.Y == prior.Y && Math.Abs(d.Hz - prior.Hz) < .1));
            report["restored"] = restored == 0 && original;
            if (restored != 0 || !original) code = 1;
            SetCursorPos(cursor.X, cursor.Y);
            File.WriteAllText(Path.Combine(folder, "window-report.json"),
                JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            app.Shutdown(code);
        }
    }

    private static nint Hit(nint hwnd, Point point) =>
        SendMessage(hwnd, 0x0084, 0, (nint)((ushort)(int)point.X | ((uint)(ushort)(int)point.Y << 16)));
    private static Point Center(FrameworkElement element) => element.PointToScreen(new Point(element.ActualWidth / 2, element.ActualHeight / 2));
    private static Native.Rect Bounds(nint hwnd)
    {
        Require(Native.GetWindowRect(hwnd, out var rect), "Could not read real window bounds.");
        return rect;
    }

    private static async Task Pause(Window window, int delay = 450)
    {
        await Task.Delay(delay);
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
    }

    private static void Click(Point point)
    {
        SetCursorPos((int)point.X, (int)point.Y);
        mouse_event(2, 0, 0, 0, 0);
        mouse_event(4, 0, 0, 0, 0);
    }

    private static async Task Drag(Point start, Point end)
    {
        SetCursorPos((int)start.X, (int)start.Y);
        await Task.Delay(65);
        mouse_event(2, 0, 0, 0, 0);
        try
        {
            for (int step = 1; step <= 16; step++)
            {
                SetCursorPos((int)(start.X + (end.X - start.X) * step / 16),
                    (int)(start.Y + (end.Y - start.Y) * step / 16));
                await Task.Delay(32);
            }
        }
        finally { mouse_event(4, 0, 0, 0, 0); }
    }

    private static void WinMove(byte arrow)
    {
        keybd_event(0x5B, 0, 1, 0);
        keybd_event(0x10, 0, 0, 0);
        keybd_event(arrow, 0, 1, 0);
        keybd_event(arrow, 0, 3, 0);
        keybd_event(0x10, 0, 2, 0);
        keybd_event(0x5B, 0, 3, 0);
    }

    private static void VerifyWorkArea(nint hwnd, FrameworkElement shell)
    {
        var work = Forms.Screen.FromHandle(hwnd).WorkingArea;
        Require(GetClientRect(hwnd, out var rect), "Could not read maximized client bounds.");
        var point = new Native.Point();
        Require(ClientToScreen(hwnd, ref point), "Could not map maximized client bounds.");
        // The invisible resize frame may sit outside the work area on a maximized Windows window.
        Require(point.Y >= work.Top - 32 && point.Y + rect.Bottom <= work.Bottom + 32,
            $"Maximized window overlaps the taskbar. Client Y={point.Y}–{point.Y + rect.Bottom}; work={work.Top}–{work.Bottom}.");
        var top = shell.PointToScreen(new Point());
        var bottom = shell.PointToScreen(new Point(shell.ActualWidth, shell.ActualHeight));
        Require(top.X >= work.Left - 1 && top.Y >= work.Top - 1 && bottom.X <= work.Right + 1 &&
            bottom.Y <= work.Bottom + 1, $"Maximized content {top}–{bottom} extends outside {work}.");
    }

    private static void Save(Window window, string folder, string name)
    {
        nint hwnd = new WindowInteropHelper(window).Handle;
        Require(Native.GetForegroundWindow() == hwnd, "Refusing to capture another foreground window.");
        var bounds = Bounds(hwnd);
        var rect = Drawing.Rectangle.Intersect(Drawing.Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom),
            Forms.Screen.FromHandle(hwnd).Bounds);
        using var bitmap = new Drawing.Bitmap(rect.Width, rect.Height);
        using var graphics = Drawing.Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(rect.Location, Drawing.Point.Empty, rect.Size);
        bitmap.Save(Path.Combine(folder, name + ".png"), Drawing.Imaging.ImageFormat.Png);
    }

    private static void Require(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }
}
