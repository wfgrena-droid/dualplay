using System;
using System.Collections.Generic;
using System.Linq;

namespace DualPlay;

internal sealed class DisplayManager(Settings settings)
{
    internal IReadOnlyList<Native.Display> Displays { get; private set; } = [];
    internal Native.Display? Main => Displays.FirstOrDefault(display => display.Active != 0 && display.Primary != 0) is { Id: not null } primary ? primary : null;
    internal Native.Display? Viewer
    {
        get
        {
            if (!settings.Mode.IsShared()) return null;
            var (primary, viewer) = Roles(settings.Mode);
            return Main?.Id == primary && ById(viewer) is { Active: not 0, Primary: 0 } display ? display : null;
        }
    }

    internal int Refresh()
    {
        var buffer = new Native.Display[32];
        int count = Native.GetDisplays(buffer, buffer.Length);
        if (count < 0) return count;
        Displays = buffer.Take(count).ToArray();
        return 0;
    }

    internal bool AssignDefaults()
    {
        // A DisplayPort display and an HDMI display match this machine's connection.
        // On other setups avoid guessing roles from a generic display number.
        var dp = Displays.Where(display => display.Technology == 10).ToArray();
        var hdmi = Displays.Where(display => display.Technology == 5).ToArray();
        bool setMonitor = settings.Monitor.Length == 0 && dp.Length == 1 && settings.Tv != dp[0].Id;
        if (setMonitor) settings.Monitor = dp[0].Id;
        bool setTv = settings.Tv.Length == 0 && hdmi.Length == 1 && settings.Monitor != hdmi[0].Id;
        if (setTv) settings.Tv = hdmi[0].Id;
        return setMonitor || setTv;
    }

    internal Native.Display? ById(string id) =>
        Displays.FirstOrDefault(display => string.Equals(display.Id, id, StringComparison.OrdinalIgnoreCase)) is { Id: not null } result ? result : null;

    internal (string Main, string Viewer) Roles(Mode mode)
    {
        string main = mode.PrimaryIsTv() ? settings.Tv : settings.Monitor;
        string second = mode.IsShared() ? mode.PrimaryIsTv() ? settings.Monitor : settings.Tv : "";
        return (main, second);
    }

    internal bool CanApply(Mode mode)
    {
        var (main, viewer) = Roles(mode);
        return ById(main) is { Available: not 0 } &&
            (!mode.IsShared() || (main != viewer && ById(viewer) is { Available: not 0 }));
    }

    internal bool IsApplied(Mode mode)
    {
        var (main, viewer) = Roles(mode);
        if (Main?.Id != main) return false;
        int active = Displays.Count(display => display.Active != 0);
        return mode.IsShared()
            ? active == 2 && ById(viewer) is { Active: not 0, Primary: 0 }
            : active == 1;
    }

    internal int Apply(Mode mode)
    {
        if (!CanApply(mode)) return 1168;
        var (primary, viewer) = Roles(mode);
        int result = Native.ApplyDisplays(primary, viewer);
        Refresh();
        return result;
    }
}
