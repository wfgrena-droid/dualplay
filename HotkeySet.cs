using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace DualPlay;

internal sealed class HotkeySet : IDisposable
{
    internal const int First = 400;
    internal const int SwitchDisplay = 7;
    private const int AlreadyRegistered = 1409;
    private const string DefaultDisplayBinding = "Ctrl+Alt+D";
    private static readonly string[] DisplayFallbacks = ["Ctrl+Alt+5", "Ctrl+Alt+6", "Ctrl+Alt+7", "Ctrl+Alt+8", "Ctrl+Alt+9", "Ctrl+Alt+0"];
    private readonly HwndSource receiver;
    private readonly Action<int> dispatch;
    private readonly Action<string> trace;
    private readonly Dictionary<int, (uint Modifiers, uint Key)> registered = [];
    internal string? DisplaySwitchBinding { get; private set; }
    internal string? RegistrationNotice { get; private set; }
    internal bool IsRegistered(int action) => registered.ContainsKey(First + action);

    internal HotkeySet(Action<int> dispatch, Action<string> trace)
    {
        this.dispatch = dispatch;
        this.trace = trace;
        receiver = new HwndSource(new HwndSourceParameters("DualPlay.Hotkeys")
        {
            ParentWindow = new nint(-3), WindowStyle = 0, Width = 0, Height = 0
        });
        receiver.AddHook(Receive);
    }

    internal static string[] Defaults() => ["Ctrl+Alt+1", "Ctrl+Alt+2", "Ctrl+Alt+3", "Ctrl+Alt+4", "Ctrl+Alt+B", "Ctrl+Alt+S", "Ctrl+Alt+Esc", DefaultDisplayBinding];

    internal static string[] Upgrade(string[]? bindings)
    {
        if (bindings?.Length == 8) return bindings;
        if (bindings?.Length != 7) return Defaults();
        string[] candidates = [DefaultDisplayBinding, ..DisplayFallbacks, "Ctrl+Shift+F10", "Ctrl+Shift+F11"];
        foreach (var key in candidates)
        {
            TryParse(key, out var gesture);
            if (!bindings.Any(binding => TryParse(binding, out var existing) && existing == gesture))
                return [..bindings, key];
        }
        return Defaults();
    }

    private nint Receive(nint hwnd, int message, nint id, nint payload, ref bool handled)
    {
        if (message != 0x0312 || !registered.TryGetValue(id.ToInt32(), out var gesture)) return 0;
        uint packed = unchecked((uint)payload.ToInt64());
        if ((packed & 0xF) != gesture.Modifiers || packed >> 16 != gesture.Key) return 0;
        int action = id.ToInt32() - First;
        trace((Locale.IsRussian ? $"Получено HWND=0x{hwnd:X} ID={id} MOD=0x{gesture.Modifiers:X} VK=0x{gesture.Key:X}" : $"Received HWND=0x{hwnd:X} ID={id} MOD=0x{gesture.Modifiers:X} VK=0x{gesture.Key:X}"));
        handled = true;
        dispatch(action);
        return 0;
    }

    internal static bool TryParse(string text, out (uint Modifiers, uint Key) gesture)
    {
        gesture = default;
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return false;
        uint modifiers = 0;
        foreach (var part in parts[..^1])
        {
            uint bit = part.ToUpperInvariant() switch { "ALT" => 1u, "CTRL" or "CONTROL" => 2u, "SHIFT" => 4u, "WIN" => 8u, _ => 0u };
            if (bit == 0 || (modifiers & bit) != 0) return false;
            modifiers |= bit;
        }
        var name = parts[^1].ToUpperInvariant();
        if (name.Length == 1 && (char.IsAsciiLetterOrDigit(name[0])))
        {
            gesture = (modifiers, name[0]);
            return true;
        }
        if (name == "ESC") name = "ESCAPE";
        if (!Enum.TryParse<Key>(name, true, out var key)) return false;
        if (key is Key.Escape or Key.Space or Key.Tab or Key.Home or Key.End or Key.Insert or Key.Delete
            || key is >= Key.F1 and <= Key.F24)
        {
            gesture = (modifiers, (uint)KeyInterop.VirtualKeyFromKey(key));
            return gesture.Key != 0;
        }
        return false;
    }

    internal string? Register(string[] bindings, bool keepAvailable = false)
    {
        var gestures = new (uint Modifiers, uint Key)[8];
        if (bindings.Length != gestures.Length) return Locale.Text("Some shortcuts are missing.", "Не заданы все сочетания.");
        for (int i = 0; i < gestures.Length; i++)
            if (!TryParse(bindings[i], out gestures[i])) return (Locale.IsRussian ? $"Проверьте сочетание «{bindings[i]}»." : $"Check the {bindings[i]} shortcut.");
        if (gestures.Distinct().Count() != gestures.Length) return Locale.Text("Two actions share the same shortcut.", "Двум действиям назначено одинаковое сочетание.");
        Unregister();
        DisplaySwitchBinding = null;
        RegistrationNotice = null;
        var conflicts = new List<string>();
        // Register emergency stop first. A conflict stays visible and tray stop remains available.
        foreach (int i in new[] {6, 7, 0, 1, 2, 3, 4, 5})
        {
            int id = First + i;
            int error = RegisterOne(id, bindings[i], gestures[i]);
            if (i == SwitchDisplay)
            {
                if (error == 0) DisplaySwitchBinding = bindings[i];
                else if (error == AlreadyRegistered && gestures[i] == (3u, 0x44u))
                {
                    foreach (var fallback in DisplayFallbacks)
                    {
                        TryParse(fallback, out var gesture);
                        if (gestures.Contains(gesture) || RegisterOne(id, fallback, gesture) != 0) continue;
                        DisplaySwitchBinding = fallback;
                        RegistrationNotice = (Locale.IsRussian ? $"{bindings[i]} занято. Смена основного дисплея работает через {fallback}." : $"{bindings[i]} is in use. Switch the primary display with {fallback}.");
                        error = 0;
                        break;
                    }
                }
            }
            if (error != 0) conflicts.Add($"{bindings[i]} ({error})");
        }
        if (conflicts.Count == 0) return null;
        if (!keepAvailable) Unregister();
        return (Locale.IsRussian ? $"Windows отклонила сочетания: {string.Join(", ", conflicts)}." : $"Windows rejected the shortcuts: {string.Join(", ", conflicts)}.");
    }

    private int RegisterOne(int id, string binding, (uint Modifiers, uint Key) gesture)
    {
        bool added = Native.RegisterHotKey(receiver.Handle, id, gesture.Modifiers | 0x4000, gesture.Key);
        int error = added ? 0 : Marshal.GetLastWin32Error();
        trace((Locale.IsRussian ? $"Регистрация {binding} HWND=0x{receiver.Handle:X} ID={id} MOD=0x{(gesture.Modifiers | 0x4000):X} VK=0x{gesture.Key:X} Win32={error}" : $"Register {binding} HWND=0x{receiver.Handle:X} ID={id} MOD=0x{(gesture.Modifiers | 0x4000):X} VK=0x{gesture.Key:X} Win32={error}"));
        if (added) registered.Add(id, gesture);
        return added ? 0 : error == 0 ? 1 : error;
    }

    public void Dispose()
    {
        Unregister();
        receiver.Dispose();
    }

    private void Unregister()
    {
        foreach (int id in registered.Keys) Native.UnregisterHotKey(receiver.Handle, id);
        registered.Clear();
    }
}
