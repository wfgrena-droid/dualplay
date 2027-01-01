using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DualPlay;

internal sealed record SavedWindow(string Display, double Left, double Top, double Width, double Height, bool Maximized);

internal static class WindowPlacementStore
{
    internal const double StandardWidth = 1000;
    internal const double StandardHeight = 724;
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DualPlay", "window.json");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public Native.Rect Screen, Work;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    private delegate bool MonitorCallback(nint monitor, nint dc, nint bounds, nint data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Native.Point Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack;
    }

    internal static bool SetMaximizedBounds(nint hwnd, nint address, double minWidth, double minHeight)
    {
        nint target = Native.MonitorFromWindow(hwnd, 2);
        if (address == 0 || !TryMonitor(target, out var monitor)) return false;
        var limits = Marshal.PtrToStructure<MinMaxInfo>(address);
        limits.MaxPosition.X = monitor.Work.Left - monitor.Screen.Left;
        limits.MaxPosition.Y = monitor.Work.Top - monitor.Screen.Top;
        limits.MaxSize.X = monitor.Work.Right - monitor.Work.Left;
        limits.MaxSize.Y = monitor.Work.Bottom - monitor.Work.Top;
        double scale = MonitorScale(target);
        limits.MinTrack.X = Math.Max(limits.MinTrack.X, Pixels(minWidth, scale));
        limits.MinTrack.Y = Math.Max(limits.MinTrack.Y, Pixels(minHeight, scale));
        Marshal.StructureToPtr(limits, address, false);
        return true;
    }

    internal static Native.Rect? WorkingArea(nint monitor) => TryMonitor(monitor, out var info) ? info.Work : null;

    internal static void MoveTo(nint hwnd, Native.Display display, SavedWindow? saved)
    {
        nint target = Native.Monitor(display);
        if (target == 0 || target == Native.MonitorFromWindow(hwnd, 2)) return;
        if (!TryMonitor(target, out var info)) return;
        saved = Observe(hwnd) ?? saved;
        var scale = MonitorScale(target);
        int workWidth = info.Work.Right - info.Work.Left;
        int workHeight = info.Work.Bottom - info.Work.Top;
        int width = Math.Clamp(Pixels(saved?.Width ?? StandardWidth, scale), Math.Min(Pixels(580, scale), workWidth), workWidth);
        int height = Math.Clamp(Pixels(saved?.Height ?? StandardHeight, scale), Math.Min(Pixels(450, scale), workHeight), workHeight);
        int x = Math.Clamp(saved is null ? (workWidth - width) / 2 : Pixels(saved.Left, scale), 0, workWidth - width);
        int y = Math.Clamp(saved is null ? (workHeight - height) / 2 : Pixels(saved.Top, scale), 0, workHeight - height);
        Move(hwnd, info.Work.Left + x, info.Work.Top + y, width, height);
    }

    internal static SavedWindow? Load(string? path = null)
    {
        path ??= FilePath;
        try
        {
            var saved = JsonSerializer.Deserialize<SavedWindow>(File.ReadAllText(path));
            if (saved is { Display.Length: > 0, Width: >= 100 and < 12000, Height: >= 100 and < 12000 } &&
                double.IsFinite(saved.Left) && double.IsFinite(saved.Top))
                return saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    internal static void Save(SavedWindow saved, string? path = null)
    {
        path ??= FilePath;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(saved));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static SavedWindow? Observe(nint hwnd)
    {
        if (hwnd == 0 || !Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd) || IsZoomed(hwnd) ||
            !Native.GetWindowRect(hwnd, out var rect) || !TryMonitor(Native.MonitorFromWindow(hwnd, 2), out var monitor))
            return null;
        double scale = Math.Max(96, GetDpiForWindow(hwnd)) / 96d;
        return new(monitor.Device, (rect.Left - monitor.Work.Left) / scale, (rect.Top - monitor.Work.Top) / scale,
            (rect.Right - rect.Left) / scale, (rect.Bottom - rect.Top) / scale, false);
    }

    internal static void Restore(nint hwnd, SavedWindow? saved)
    {
        nint target = FindDisplay(saved?.Display);
        bool originalMonitor = target != 0;
        if (target == 0) target = Native.MonitorFromPoint(new Native.Point(), 1);
        if (!TryMonitor(target, out var monitor)) return;
        double scale = MonitorScale(target);
        var work = monitor.Work;
        int availableWidth = work.Right - work.Left;
        int availableHeight = work.Bottom - work.Top;
        int width = Math.Clamp(Pixels(saved?.Width ?? StandardWidth, scale), Math.Min(Pixels(580, scale), availableWidth), availableWidth);
        int height = Math.Clamp(Pixels(saved?.Height ?? StandardHeight, scale), Math.Min(Pixels(450, scale), availableHeight), availableHeight);
        bool fits = originalMonitor && saved is not null &&
            saved.Left >= 0 && saved.Top >= 0 &&
            saved.Left * scale + width <= availableWidth && saved.Top * scale + height <= availableHeight;
        int x = fits ? work.Left + Pixels(saved!.Left, scale) : work.Left + (availableWidth - width) / 2;
        int y = fits ? work.Top + Pixels(saved!.Top, scale) : work.Top + (availableHeight - height) / 2;
        Move(hwnd, x, y, width, height);
    }

    internal static void EnsureAccessible(nint hwnd)
    {
        if (hwnd == 0 || Native.IsIconic(hwnd) || IsZoomed(hwnd) || !Native.IsWindowVisible(hwnd) ||
            !Native.GetWindowRect(hwnd, out var rect)) return;
        nint nearest = Native.MonitorFromWindow(hwnd, 2);
        if (!TryMonitor(nearest, out var monitor)) return;
        var work = monitor.Work;
        double scale = MonitorScale(nearest);
        // Keep placement dictated by Windows if the full caption can be reached.
        // Reposition orphaned windows even if a small part of their body still intersects a monitor.
        bool reachable = rect.Top >= work.Top && rect.Top + Pixels(50, scale) <= work.Bottom &&
            rect.Right <= work.Right && rect.Left >= work.Left;
        if (reachable) return;
        int width = Math.Min(rect.Right - rect.Left, work.Right - work.Left);
        int height = Math.Min(rect.Bottom - rect.Top, work.Bottom - work.Top);
        int x = Math.Clamp(rect.Left, work.Left, work.Right - width);
        int y = Math.Clamp(rect.Top, work.Top, work.Bottom - height);
        Move(hwnd, x, y, width, height);
    }

    private static int Pixels(double dips, double scale) => (int)Math.Round(dips * scale);
    private static double MonitorScale(nint monitor) =>
        GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi >= 96 ? dpi / 96d : 1;

    private static bool TryMonitor(nint handle, out MonitorInfo info)
    {
        info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return handle != 0 && GetMonitorInfo(handle, ref info) && info.Work.Right > info.Work.Left && info.Work.Bottom > info.Work.Top;
    }

    private static nint FindDisplay(string? device)
    {
        if (string.IsNullOrEmpty(device)) return 0;
        nint result = 0;
        EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            if (!TryMonitor(monitor, out var info) || !string.Equals(info.Device, device, StringComparison.OrdinalIgnoreCase))
                return true;
            result = monitor;
            return false;
        }, 0);
        return result;
    }

    private static void Move(nint hwnd, int x, int y, int width, int height) =>
        Native.SetWindowPos(hwnd, 0, x, y, width, height, 0x0004 | 0x0010);
}
