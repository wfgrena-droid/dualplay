using System;
using System.IO;
using System.Text;

namespace DualPlay;

internal sealed class ProjectionManager(DisplayManager displays, Settings settings)
{
    internal WindowSource Source { get; private set; } = WindowSource.Black;
    internal bool Requested { get; private set; }
    internal int LastError { get; private set; }
    private ProjectionTarget? current;
    internal Fireplace? FireplacePlayer { get; private set; }
    internal string FireplaceStatus { get; private set; } = "";
    private int observedSession;
    private static readonly string CaptureLog = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DualPlay", "capture-sessions.log");
    private bool recoveryAttempted;
    private bool mirrorFallback;
    internal bool UsingDuplication { get; private set; }
    internal bool NeedsStatusTick => FireplacePlayer is not null;
    private int permissionRevision;
    internal Native.Stats Stats { get; private set; }

    private sealed record ProjectionTarget(string Id, int X, int Y, int Width, int Height, nint Window, nint Monitor,
        int Fps, int ViewerHz, string Wallpaper, ViewerBackground? Fireplace, bool ShowBorder, int PermissionRevision, bool Duplication);

    internal void OnBorderPermissionChanged() => permissionRevision++;
    internal void SetSource(WindowSource window)
    {
        if (Source == window) return;
        Source = window;
        mirrorFallback = false;
        recoveryAttempted = false;
        Synchronize();
    }

    internal void SetRequested(bool enabled)
    {
        Requested = enabled;
        mirrorFallback = false;

        recoveryAttempted = false;
        Synchronize();
    }

    internal void Suspend()
    {
        Native.StopProjection();
        UsingDuplication = false;
        FireplacePlayer?.Dispose();
        FireplacePlayer = null;
        FireplaceStatus = "";
        observedSession = 0;
        current = null;
        Stats = default;
    }

    internal void Synchronize()
    {
        if (displays.Viewer is not { } viewer)
        {
            LastError = 0;
            if (current is not null) Suspend();
            return;
        }
        nint source = Requested && Source.IsSameWindow ? Source.Handle : 0;
        nint monitor = Requested && Source.IsDisplay && displays.Main is { } primary ? Native.Monitor(primary) : 0;
        if (source == 0 && monitor == 0 && settings.Background == ViewerBackground.None)
        {
            LastError = 0;
            if (current is not null) Suspend();
            return;
        }
        int refresh = viewer.Hz > 0 ? (int)Math.Round(viewer.Hz) : 60;
        int fps = settings.Fps == 0 ? refresh : Math.Min(settings.Fps, refresh);
        ViewerBackground? fire = source == 0 && monitor == 0 &&
            settings.Background is ViewerBackground.Fireplace or ViewerBackground.FireplaceNewYear ? settings.Background : null;
        bool duplication = monitor != 0 && Source.Kind == SourceKind.Mirror && settings.MirrorDuplication && !mirrorFallback;
        if (duplication && settings.ShowCaptureBorder)
        {
            duplication = false;

        }
        if (duplication && Native.GetDisplayColor(viewer.Id, out int color, out _, out _) != 0 && color == 2)
        {
            duplication = false;

        }
        var target = new ProjectionTarget(viewer.Id, viewer.X, viewer.Y, viewer.Width, viewer.Height, source, monitor,
            fps, refresh, ResolveBackground(viewer), fire, settings.ShowCaptureBorder, permissionRevision, duplication);
        if (target == current)
        {
            FireplacePlayer?.UpdateAudio(FireplaceEndpoint(), settings.FireplaceVolume);
            return;
        }
        bool capturing = source != 0 || monitor != 0;
        int permission = capturing ? Native.BorderAccess(0) : 0;
        bool borderless = capturing && !target.ShowBorder && permission == 3;
        Suspend();
        if (fire is { } variant)
        {
            FireplacePlayer = new Fireplace(viewer, variant, FireplaceEndpoint(), settings.FireplaceVolume);
            FireplaceStatus = Locale.Text("Loading fireplace…", "Камин загружается…");
            LastError = 0;
            current = target;
            return;
        }
        LastError = duplication
            ? Native.ProjectMirror(target.Monitor, target.Fps, target.ViewerHz, target.X, target.Y, target.Width, target.Height)
            : 0;
        UsingDuplication = duplication && LastError == 0;
        if (duplication && !UsingDuplication)
        {

            mirrorFallback = true;
            target = target with { Duplication = false };
        }
        if (!UsingDuplication)
            LastError = Native.ProjectWithRefresh(target.Window, target.Monitor, target.Fps, target.ViewerHz, target.X, target.Y,
                target.Width, target.Height, target.Wallpaper, borderless ? 1 : 0);
        if (capturing)
        {
            observedSession = Native.GetProjectionQuality().Session;
            var border = Native.CaptureBorderDetails();
            LogCapture($"create source={Source.Kind} backend={(UsingDuplication ? "DXGI" : "WGC")} permission={permission} configuredBorder={target.ShowBorder} " +
                $"requestedBorderless={borderless} session={observedSession} property={Native.SessionBorder()} " +
                $"set=0x{border.SetResult:X8} retryWithBorder=0x{border.FallbackCause:X8} error=0x{LastError:X8}");
        }
        if (LastError != 0)
            Native.ProjectConfigured(0, 0, target.Fps, target.X, target.Y, target.Width, target.Height, target.Wallpaper, 0);
        current = target;
    }

    private string FireplaceEndpoint() => settings.FireplaceSound ? settings.AudioForMode().Viewer : "";

    internal void RefreshFireplaceAudio() =>
        FireplacePlayer?.UpdateAudio(FireplaceEndpoint(), settings.FireplaceVolume);

    private string ResolveBackground(Native.Display viewer)
    {
        if (settings.Background is ViewerBackground.Black or ViewerBackground.Fireplace or ViewerBackground.FireplaceNewYear) return "";
        if (settings.Background == ViewerBackground.Image) return settings.BackgroundImage;
        var display = settings.Background == ViewerBackground.PrimaryWallpaper && displays.Main is { } main ? main : viewer;
        var path = new StringBuilder(32768);
        return Native.Wallpaper(display.Id, display.X, display.Y, path, path.Capacity) != 0 ? path.ToString() : "";
    }

    internal void UpdateStats()
    {
        Stats = Native.ProjectionStats();
        if (FireplacePlayer is { } player)
        {
            Stats = new Native.Stats { State = 1 };
            FireplaceStatus = player.Error ?? (player.Loaded ? Locale.Text("Fireplace is playing.", "Камин воспроизводится.") : Locale.Text("Loading fireplace…", "Камин загружается…"));
        }
        if (observedSession != 0 && Stats.State is 3 or 4)
        {
            LogCapture($"ended source={Source.Kind} session={observedSession} state={Stats.State} error=0x{Stats.Error:X8}");
            observedSession = 0;
        }
        if (Stats.State == 4 && UsingDuplication)
        {

            mirrorFallback = true;
            Suspend();
            Synchronize();
            return;
        }
        if ((Stats.State == 4 || Stats.State == 3 && Source.IsDisplay) && !recoveryAttempted)
        {
            recoveryAttempted = true;
            Suspend();
            Synchronize();
            return;
        }
        // WGC's Close event is authoritative: a reused HWND is never a new capture source.
        if (Stats.State == 3 && Source.Kind == SourceKind.Window)
        {
            Requested = false;
            SetSource(WindowSource.Black);
        }
    }

    internal static void LogCapture(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CaptureLog)!);
            if (new FileInfo(CaptureLog) is { Exists: true, Length: > 262144 })
                File.Move(CaptureLog, CaptureLog + ".previous", overwrite: true);
            File.AppendAllText(CaptureLog, $"{DateTimeOffset.UtcNow:O} pid={Environment.ProcessId} {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal void EmergencyStop()
    {
        Requested = false;
        LastError = 0;
        Suspend();
    }
}
