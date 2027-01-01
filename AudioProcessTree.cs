using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace DualPlay;

internal sealed class AudioProcessTree
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Entry
    {
        internal uint Size, Usage, Pid;
        internal nuint Heap;
        internal uint Module, Threads, Parent;
        internal int Priority;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Executable;
    }

    [DllImport("kernel32.dll")] private static extern nint CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32First(nint snapshot, ref Entry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32Next(nint snapshot, ref Entry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);

    private readonly Dictionary<int, int> parents = [];
    internal int Root { get; }

    internal AudioProcessTree(int pid, string executable)
    {
        Root = pid;
        nint snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == -1) return;
        try
        {
            var entry = new Entry { Size = (uint)Marshal.SizeOf<Entry>() };
            if (!Process32First(snapshot, ref entry)) return;
            do { parents[(int)entry.Pid] = (int)entry.Parent; } while (Process32Next(snapshot, ref entry));
        }
        finally { CloseHandle(snapshot); }

        for (int depth = 0; depth < 32 && parents.TryGetValue(Root, out int parent) && parent > 0 && parent != Root && parent != Environment.ProcessId; depth++)
        {
            if (!string.Equals(AudioRouting.ProcessPath(parent), executable, StringComparison.OrdinalIgnoreCase)) break;
            Root = parent;
        }
    }

    internal bool Contains(int pid)
    {
        for (int depth = 0; depth < 32 && pid > 0; depth++)
        {
            if (pid == Root) return true;
            if (!parents.TryGetValue(pid, out pid)) return false;
        }
        return false;
    }
}
