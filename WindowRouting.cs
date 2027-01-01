using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;

namespace DualPlay;

internal sealed class WindowRouting : IDisposable
{
    private const uint Foreground = 3;
    private const uint ObjectShow = 0x8002;
    private const int NoActivate = 0x10, NoZOrder = 0x4, AsyncWindowPos = 0x4000;
    private delegate void EventCallback(nint hook, uint type, nint hwnd, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint first, uint last, nint module, EventCallback callback,
        uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flag);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder text, int limit);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);

    private readonly Dictionary<nint, long> seen = [];
    private readonly EventCallback callback;
    private readonly Dispatcher dispatcher;
    private readonly Action<nint, bool> changed;
    private readonly nint foregroundHook, showHook;
    private ParkedWindow? parked;
    private bool disposed;

    private sealed record ParkedWindow(WindowSource Source, Native.Rect Before, bool Maximized);
    internal nint LastApplication { get; private set; }
    internal bool IsParked => parked is not null;

    internal WindowRouting(Dispatcher dispatcher, Action<nint, bool> changed)
    {
        this.dispatcher = dispatcher;
        this.changed = changed;
        callback = OnEvent;
        foregroundHook = SetWinEventHook(Foreground, Foreground, 0, callback, 0, 0, 0);
        showHook = SetWinEventHook(ObjectShow, ObjectShow, 0, callback, 0, 0, 2);
    }

    private void OnEvent(nint hook, uint type, nint hwnd, int objectId, int childId, uint thread, uint time)
    {
        if (hwnd == 0 || objectId != 0 || childId != 0 || GetAncestor(hwnd, 2) != hwnd) return;
        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (disposed) return;
            if (type == Foreground)
            {
                if (Eligible(hwnd)) LastApplication = hwnd;
                changed(hwnd, true);
            }
            else if (Eligible(hwnd)) changed(hwnd, false);
        });
    }

    internal static bool Eligible(nint hwnd)
    {
        if (hwnd == 0 || !Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd) || hwnd == GetShellWindow() ||
            GetAncestor(hwnd, 2) != hwnd || GetWindow(hwnd, 4) != 0 || GetWindowTextLength(hwnd) == 0 ||
            (GetWindowLongPtr(hwnd, -20).ToInt64() & 0x08000080) != 0 ||
            Native.GetWindowThreadProcessId(hwnd, out int pid) == 0 || pid == Environment.ProcessId ||
            (DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0)) return false;
        var name = new StringBuilder(128);
        GetClassName(hwnd, name, name.Capacity);
        if (name.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
        string process = Native.ProcessName(pid);
        return process is not ("SystemSettings" or "StartMenuExperienceHost" or "ShellExperienceHost" or "SearchHost" or "LockApp");
    }

    internal void OnViewer(nint hwnd, Native.Display primary, Native.Display viewer)
    {
        if (parked?.Source.Handle == hwnd || !Eligible(hwnd) || Native.MonitorFromWindow(hwnd, 0) != Native.Monitor(viewer)) return;
        long now = Environment.TickCount64;
        if (seen.TryGetValue(hwnd, out long previous) && now - previous < 3000) return;
        if (seen.Count >= 256) seen.Clear();
        seen[hwnd] = now;
        Move(hwnd, primary);
    }

    internal bool Move(nint hwnd, Native.Display target)
    {
        if (!Eligible(hwnd) || !Native.GetWindowRect(hwnd, out var rect)) return false;
        if (Native.MonitorFromWindow(hwnd, 0) == Native.Monitor(target)) return true;
        bool maximized = IsZoomed(hwnd);
        if (maximized) Native.ShowWindowAsync(hwnd, 4);
        int width = Math.Min(rect.Right - rect.Left, target.Width);
        int height = Math.Min(rect.Bottom - rect.Top, target.Height);
        bool moved = Native.SetWindowPos(hwnd, 0, target.X + (target.Width - width) / 2,
            target.Y + (target.Height - height) / 2, width, height, NoActivate | NoZOrder | AsyncWindowPos);
        if (maximized) Native.ShowWindowAsync(hwnd, 3);
        return moved;
    }

    internal bool Park(WindowSource source, Native.Display viewer)
    {
        if (parked is not null || !source.IsSameWindow || !Eligible(source.Handle) || !Native.GetWindowRect(source.Handle, out var before))
            return false;
        parked = new(source, before, IsZoomed(source.Handle));
        if (Move(source.Handle, viewer)) return true;
        parked = null;
        return false;
    }

    internal bool Unpark(Native.Display? primary)
    {
        var entry = parked;
        parked = null;
        if (entry is null || !entry.Source.IsSameWindow) return false;
        nint hwnd = entry.Source.Handle;
        if (Native.IsIconic(hwnd) || IsZoomed(hwnd)) Native.ShowWindowAsync(hwnd, 4);
        var before = entry.Before;
        bool moved;
        if (primary is { } display)
        {
            int w = Math.Clamp(before.Right - before.Left, 1, display.Width);
            int h = Math.Clamp(before.Bottom - before.Top, 1, display.Height);
            int x = Math.Clamp(before.Left, display.X, display.X + display.Width - w);
            int y = Math.Clamp(before.Top, display.Y, display.Y + display.Height - h);
            moved = Native.SetWindowPos(hwnd, 0, x, y, w, h, NoActivate | NoZOrder | AsyncWindowPos);
        }
        else
        {
            moved = Native.SetWindowPos(hwnd, 0, before.Left, before.Top, before.Right - before.Left, before.Bottom - before.Top,
                NoActivate | NoZOrder | AsyncWindowPos);
        }
        if (entry.Maximized) Native.ShowWindowAsync(hwnd, 3);
        if (!moved && entry.Source.IsSameWindow) parked = entry;
        return moved;
    }

    public void Dispose()
    {
        disposed = true;
        if (foregroundHook != 0) UnhookWinEvent(foregroundHook);
        if (showHook != 0) UnhookWinEvent(showHook);
    }
}
