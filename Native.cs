using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace DualPlay;

internal static class Native
{
    private const string Library = "DualPlay.Native.dll";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct Display
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        public int Active, Available, X, Y, Width, Height, Primary, Technology;
        public double Hz;
        public readonly string Title => string.IsNullOrWhiteSpace(Name) ? Locale.Text("Windows display", "Дисплей Windows") : Name;
        public readonly string Details => Active != 0
            ? (Locale.IsRussian ? $"{Width} × {Height}  ·  {Hz:0.##} Гц  ·  ({X}, {Y})" : $"{Width} × {Height}  ·  {Hz:0.##} Hz  ·  ({X}, {Y})")
            : Locale.Text("Windows can see this display. It is off in the current mode.", "Дисплей доступен в Windows, но отключён в текущем режиме");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct Audio
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 384)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 192)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Endpoint;
        public int Pid, Kind, Active, Muted;
        public float Peak;
        public readonly string Title => string.IsNullOrWhiteSpace(Name) ? Locale.Text("Windows device", "Устройство Windows") : Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Stats
    {
        public int Width, Height, Captured, Displayed, Skipped, Error, State;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Point { public int X, Y; }

    [DllImport(Library, EntryPoint = "dp_displays")]
    internal static extern int GetDisplays([Out] Display[] displays, int capacity);
    [DllImport(Library, EntryPoint = "dp_apply_displays", CharSet = CharSet.Unicode)]
    internal static extern int ApplyDisplays(string primary, string viewer);
    [DllImport(Library, EntryPoint = "dp_display_color", CharSet = CharSet.Unicode)]
    internal static extern int GetDisplayColor(string id, out int mode, out int bits, out int encoding);
    [DllImport(Library, EntryPoint = "dp_restore_displays")]
    internal static extern int RestoreDisplays();
    [DllImport(Library, EntryPoint = "dp_project")]
    internal static extern int Project(nint source, nint monitor, int fps, int x, int y, int width, int height);
    [DllImport(Library, EntryPoint = "dp_project_configured", CharSet = CharSet.Unicode)]
    internal static extern int ProjectConfigured(nint source, nint monitor, int fps, int x, int y, int width, int height,
        string wallpaper, int borderless);
    [DllImport(Library, EntryPoint = "dp_project_refresh", CharSet = CharSet.Unicode)]
    internal static extern int ProjectWithRefresh(nint source, nint monitor, int fps, int refresh, int x, int y, int width, int height,
        string wallpaper, int borderless);
    [DllImport(Library, EntryPoint = "dp_project_mirror")]
    internal static extern int ProjectMirror(nint monitor, int fps, int refresh, int x, int y, int width, int height);
    [StructLayout(LayoutKind.Sequential)]
    internal struct VideoMemoryInfo
    {
        public ulong LocalUsage, LocalBudget, NonLocalUsage, NonLocalBudget;
        public int Error;
    }
    [DllImport(Library, EntryPoint = "dp_video_memory")]
    internal static extern VideoMemoryInfo GetVideoMemory(nint monitor);
    [StructLayout(LayoutKind.Sequential)]
    internal struct ProjectionCadence
    {
        public int Unique, Limited, IntervalStatus, RequestedFps, ViewerHz, Waitable;
        public long PreviousCapture, PreviousPresent;
    }
    [DllImport(Library, EntryPoint = "dp_projection_cadence")]
    internal static extern ProjectionCadence GetProjectionCadence();
    [StructLayout(LayoutKind.Sequential)]
    internal struct ViewerProbe { public uint Changed, Repeated, Missed; public int Error; public ulong AgeTicks; }
    [DllImport(Library, EntryPoint = "dp_viewer_probe")]
    internal static extern void ProbeViewer(nint monitor);
    [DllImport(Library, EntryPoint = "dp_viewer_probe_stats")]
    internal static extern ViewerProbe GetViewerProbe();
    [DllImport(Library, EntryPoint = "dp_border_access")]
    internal static extern int BorderAccess(int request);
    [DllImport(Library, EntryPoint = "dp_session_border")]
    internal static extern int SessionBorder();
    [StructLayout(LayoutKind.Sequential)]
    internal struct BorderDetails { public int Requested, SetResult, FallbackCause; }
    [DllImport(Library, EntryPoint = "dp_border_details")]
    internal static extern BorderDetails CaptureBorderDetails();
    [DllImport(Library, EntryPoint = "dp_wallpaper", CharSet = CharSet.Unicode)]
    internal static extern int Wallpaper(string monitor, int x, int y, StringBuilder path, int capacity);
    [DllImport(Library, EntryPoint = "dp_stop_projection")]
    internal static extern void StopProjection();
    [DllImport(Library, EntryPoint = "dp_projection_stats")]
    internal static extern Stats ProjectionStats();
    [StructLayout(LayoutKind.Sequential)]
    internal struct ProjectionQuality { public int Backlog, Busy, RepeatedTimestamp, Direct, Session; }
    [DllImport(Library, EntryPoint = "dp_projection_quality")]
    internal static extern ProjectionQuality GetProjectionQuality();
    [DllImport(Library, EntryPoint = "dp_audio_items")]
    internal static extern int GetAudio([Out] Audio[] audio, int capacity);
    [DllImport(Library, EntryPoint = "dp_audio_mirror", CharSet = CharSet.Unicode)]
    internal static extern int MirrorAudio(int pid, string endpoint, int gain);
    [DllImport(Library, EntryPoint = "dp_audio_mirror_gain")]
    internal static extern void MirrorGain(int gain);
    [DllImport(Library, EntryPoint = "dp_audio_mirror_status")]
    internal static extern int MirrorStatus(out int peak, out int queued, out int dropped, out int starved);
    [DllImport(Library, EntryPoint = "dp_audio_watch")]
    internal static extern int WatchAudio(nint hwnd);
    [DllImport(Library, EntryPoint = "dp_audio_devices")]
    internal static extern int GetAudioDevices([Out] Audio[] buffer, int capacity);
    [DllImport(Library, EntryPoint = "dp_route_get", CharSet = CharSet.Unicode)]
    internal static extern int GetAudioRoute(int pid, int role, StringBuilder endpoint, int capacity);
    [DllImport(Library, EntryPoint = "dp_route_set", CharSet = CharSet.Unicode)]
    internal static extern int SetAudioRoute(int pid, int role, string endpoint);
    [DllImport(Library, EntryPoint = "dp_mute_session", CharSet = CharSet.Unicode)]
    internal static extern int MuteSession(string endpoint, string identifier);
    [DllImport(Library, EntryPoint = "dp_restore_audio")]
    internal static extern void RestoreAudio();

    internal delegate bool EnumCallback(nint handle, nint parameter);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumCallback callback, nint parameter);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] internal static extern bool ShowWindowAsync(nint hwnd, int mode);
    [DllImport("user32.dll")] internal static extern nint MonitorFromPoint(Point point, int flags);
    [DllImport("user32.dll")] internal static extern nint MonitorFromWindow(nint hwnd, int flags);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] internal static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, int flags);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    internal static void MarkViewerWindow(nint hwnd) =>
        SetWindowLongPtr(hwnd, -20, GetWindowLongPtr(hwnd, -20) | 0x08000080);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder title, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder name, int max);
    [DllImport("user32.dll")] internal static extern int GetWindowThreadProcessId(nint hwnd, out int process);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    internal static extern bool UnregisterHotKey(nint hwnd, int id);


    internal static nint Monitor(Display display) => MonitorFromPoint(new Point { X = display.X, Y = display.Y }, 0);

    internal static string WindowClass(nint hwnd)
    {
        var buffer = new StringBuilder(128);
        GetClassName(hwnd, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    internal static IReadOnlyList<WindowSource> Windows()
    {
        var result = new List<WindowSource>();
        var title = new StringBuilder(512);
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || (GetWindowLongPtr(hwnd, -20).ToInt64() & 0x80) != 0)
                return true;
            if (DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;
            GetWindowThreadProcessId(hwnd, out int pid);
            if (pid == Environment.ProcessId || pid == 0 || GetWindowText(hwnd, title, title.Capacity) == 0)
                return true;
            if (WindowClass(hwnd).Contains("TaskbarPreview", StringComparison.OrdinalIgnoreCase)) return true;
            result.Add(new WindowSource(hwnd, pid, title.ToString(), SourceKind.Window));
            return true;
        }, 0);
        return result.OrderBy(window => window.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal static void MoveWindowToPrimary(nint hwnd, Display main)
    {
        if (MonitorFromWindow(hwnd, 2) == Monitor(main)) return;
        if (!GetWindowRect(hwnd, out var rect)) return;
        bool maximized = IsZoomed(hwnd);
        if (maximized) ShowWindowAsync(hwnd, 9);
        int x = main.X + Math.Max(0, (main.Width - (rect.Right - rect.Left)) / 2);
        int y = main.Y + Math.Max(0, (main.Height - (rect.Bottom - rect.Top)) / 2);
        SetWindowPos(hwnd, 0, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010);
        if (maximized) ShowWindowAsync(hwnd, 3);
    }

    internal static string ProcessName(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return process.ProcessName; }
        catch (ArgumentException) { return (Locale.IsRussian ? $"Процесс {pid}" : $"Process {pid}"); }
        catch (InvalidOperationException) { return (Locale.IsRussian ? $"Процесс {pid}" : $"Process {pid}"); }
        catch (System.ComponentModel.Win32Exception) { return (Locale.IsRussian ? $"Процесс {pid}" : $"Process {pid}"); }
    }
}

internal enum SourceKind { Black, Window, Monitor, Mirror }

internal sealed record WindowSource(nint Handle, int Pid, string Title, SourceKind Kind)
{
    internal static readonly WindowSource Black = new(0, 0, Locale.Text("Idle background", "Заставка ожидания"), SourceKind.Black);
    internal static readonly WindowSource Monitor = new(0, 0, Locale.Text("Entire primary display", "Весь основной экран"), SourceKind.Monitor);

    internal static readonly WindowSource Mirror = new(0, 0, Locale.Text("Game mirror", "Игровое зеркало"), SourceKind.Mirror);
    internal bool IsDisplay => Kind is SourceKind.Monitor or SourceKind.Mirror;

    internal bool IsSameWindow => Kind == SourceKind.Window && Native.IsWindow(Handle)
        && Native.GetWindowThreadProcessId(Handle, out int pid) != 0 && pid == Pid;
    public override string ToString() => Title;
}
