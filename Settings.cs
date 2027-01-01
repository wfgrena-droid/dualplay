using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace DualPlay;

internal enum Mode { Tv, Monitor, MonitorWithTv, TvWithMonitor }
internal enum ViewerBackground { ViewerWallpaper, PrimaryWallpaper, Image, Black, Fireplace, None, FireplaceNewYear }

internal static class Modes
{
    internal static bool IsShared(this Mode mode) => mode is Mode.MonitorWithTv or Mode.TvWithMonitor;
    internal static bool PrimaryIsTv(this Mode mode) => mode is Mode.Tv or Mode.TvWithMonitor;
    internal static string Label(this Mode mode) => mode switch
    {
        Mode.Tv => Locale.Text("TV only", "Только телевизор"),
        Mode.Monitor => Locale.Text("Monitor only", "Только монитор"),
        Mode.MonitorWithTv => Locale.Text("Monitor primary · TV for viewer", "Монитор основной · ТВ зрителя"),
        Mode.TvWithMonitor => Locale.Text("TV primary · monitor for viewer", "ТВ основной · монитор зрителя"),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}

internal sealed class AudioPreferences
{
    public string User { get; set; } = "";
    public string Viewer { get; set; } = "";
    public int Mode { get; set; }
    public bool Automatic { get; set; }
    public bool RouteOtherApps { get; set; }
    public int SecondaryVolume { get; set; } = 100;
    public string SourceApplication { get; set; } = "";
}

internal sealed class Settings
{
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DualPlay");
    private static readonly string Pathname = Path.Combine(Folder, "settings.json");

    public string Language { get; set; } = "en";
    public string Tv { get; set; } = "";
    public string Monitor { get; set; } = "";
    public Mode Mode { get; set; } = Mode.MonitorWithTv;
    public bool ModeSelected { get; set; }
    public bool AutoDisplay { get; set; } = true;
    public bool DisplayTrace { get; set; }
    public bool StartInTray { get; set; }
    public bool CloseToTray { get; set; } = true;
    public int Fps { get; set; } = 60;
    public bool GamePriority { get; set; } = true;
    public bool MirrorDuplication { get; set; }
    public ViewerBackground Background { get; set; }
    public bool FireplaceSound { get; set; }
    public int FireplaceVolume { get; set; } = 65;
    public string BackgroundImage { get; set; } = "";
    public bool ShowCaptureBorder { get; set; }
    public bool BorderAccessRequested { get; set; }
    public bool MoveViewerWindows { get; set; } = true;
    public bool LimitCursor { get; set; }
    public Dictionary<Mode, AudioPreferences> Audio { get; set; } = new();
    public string[] Hotkeys { get; set; } = HotkeySet.Defaults();

    internal AudioPreferences AudioForMode()
    {
        if (!Audio.TryGetValue(Mode, out var preferences))
        {
            var otherMode = Mode == Mode.MonitorWithTv ? Mode.TvWithMonitor : Mode.MonitorWithTv;
            Audio.TryGetValue(otherMode, out var other);
            Audio[Mode] = preferences = new AudioPreferences
            {
                User = Mode.IsShared() ? other?.User ?? "" : "",
                Viewer = Mode.IsShared() ? other?.Viewer ?? "" : ""
            };
        }
        return preferences;
    }

    internal static Settings Load()
    {
        try
        {
            var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Pathname)) ?? new();
            settings.Language = settings.Language == "ru" ? "ru" : "en";
            settings.FireplaceVolume = Math.Clamp(settings.FireplaceVolume, 0, 100);
            if (!Enum.IsDefined(settings.Mode)) settings.Mode = Mode.MonitorWithTv;
            if (settings.Fps is not (0 or 30 or 60 or 120 or 180)) settings.Fps = 60;
            settings.Audio ??= new();
            settings.Hotkeys = HotkeySet.Upgrade(settings.Hotkeys);
            return settings;
        }
        catch (IOException) { return new(); }
        catch (UnauthorizedAccessException) { return new(); }
        catch (JsonException) { return new(); }
    }

    internal void Save()
    {
        Directory.CreateDirectory(Folder);
        var temporary = Pathname + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, Pathname, overwrite: true);
    }
}
