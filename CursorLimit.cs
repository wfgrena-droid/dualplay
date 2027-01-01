using System;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;

namespace DualPlay;

internal sealed class CursorLimit : IDisposable
{
    [DllImport("user32.dll")] private static extern bool GetClipCursor(out Native.Rect rect);
    [DllImport("user32.dll")] private static extern bool ClipCursor(ref Native.Rect rect);
    [DllImport("user32.dll", EntryPoint = "ClipCursor")] private static extern bool ResetCursor(nint unused);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    private MemoryMappedFile? mapping;
    private MemoryMappedViewAccessor? state;
    private EventWaitHandle? ready;
    private EventWaitHandle? stopped;
    private Process? guard;
    private Native.Rect? owned;

    internal void Refresh(bool enabled, nint foreground, Native.Display? primary)
    {
        if (!enabled || foreground == 0 || primary is not { } display ||
            Native.MonitorFromWindow(foreground, 0) != Native.Monitor(display) ||
            !Native.GetWindowRect(foreground, out var window) ||
            (window.Left <= display.X && window.Top <= display.Y &&
            window.Right >= display.X + display.Width && window.Bottom >= display.Y + display.Height))
        {
            Release();
            return;
        }

        if (WindowPlacementStore.WorkingArea(Native.Monitor(display)) is not { } work ||
            !GetClipCursor(out var clip)) return;
        if (owned is { } held)
        {
            if (!Same(held, clip)) { owned = null; state?.Write(0, 0); return; }
            if (Same(work, held) && guard is { HasExited: false }) return;
            Release();
            if (!GetClipCursor(out clip)) return;
        }
        int x = GetSystemMetrics(76), y = GetSystemMetrics(77);
        Native.Rect desktop = new() { Left = x, Top = y, Right = x + GetSystemMetrics(78), Bottom = y + GetSystemMetrics(79) };
        if (!Same(clip, desktop) || !Ready()) return; // A game or another application owns the clip.
        state!.Write(4, work.Left);
        state.Write(8, work.Top);
        state.Write(12, work.Right);
        state.Write(16, work.Bottom);
        state.Write(0, 1);
        if (ClipCursor(ref work)) owned = work;
        else state.Write(0, 0);
    }

    private bool Ready()
    {
        if (guard is { HasExited: false }) return ready!.WaitOne(0);
        DisposeGuard();
        try
        {
            string key = @"Local\DualPlay.Cursor." + Guid.NewGuid().ToString("N");
            mapping = MemoryMappedFile.CreateNew(key, 20);
            state = mapping.CreateViewAccessor();
            ready = new EventWaitHandle(false, EventResetMode.ManualReset, key + ".ready");
            stopped = new EventWaitHandle(false, EventResetMode.ManualReset, key + ".stop");
            var arguments = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            arguments.ArgumentList.Add("--cursor-guard");
            arguments.ArgumentList.Add(Environment.ProcessId.ToString());
            arguments.ArgumentList.Add(key);
            guard = Process.Start(arguments);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or System.IO.IOException or UnauthorizedAccessException)
        { DisposeGuard(); }
        return guard is { HasExited: false } && ready!.WaitOne(0);
    }

    internal void Release()
    {
        if (owned is { } held && GetClipCursor(out var current) && Same(held, current)) ResetCursor(0);
        owned = null;
        state?.Write(0, 0);
    }

    public void Dispose()
    {
        Release();
        DisposeGuard();
    }

    private void DisposeGuard()
    {
        stopped?.Set();
        ready?.Dispose();
        stopped?.Dispose();
        state?.Dispose();
        mapping?.Dispose();
        guard?.Dispose();
        ready = null; stopped = null; state = null; mapping = null; guard = null;
    }

    internal static void Guard(int pid, string key)
    {
        if (!key.StartsWith(@"Local\DualPlay.Cursor.", StringComparison.Ordinal)) return;
        try
        {
            using var parent = Process.GetProcessById(pid);
            using var file = MemoryMappedFile.OpenExisting(key, MemoryMappedFileRights.Read);
            using var view = file.CreateViewAccessor(0, 20, MemoryMappedFileAccess.Read);
            using var ready = EventWaitHandle.OpenExisting(key + ".ready");
            using var stop = EventWaitHandle.OpenExisting(key + ".stop");
            ready.Set();
            while (!parent.WaitForExit(200))
            {
                if (stop.WaitOne(0)) return;
            }
            if (view.ReadInt32(0) == 1 && GetClipCursor(out var clip) &&
                Same(clip, new Native.Rect { Left = view.ReadInt32(4), Top = view.ReadInt32(8), Right = view.ReadInt32(12), Bottom = view.ReadInt32(16) }))
                ResetCursor(0);
        }
        catch (Exception ex) when (ex is ArgumentException or System.IO.IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException) { }
    }

    private static bool Same(Native.Rect a, Native.Rect b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;
}
