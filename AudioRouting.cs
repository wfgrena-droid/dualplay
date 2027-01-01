using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace DualPlay;

internal sealed class AudioRouting
{
    internal sealed record Request(bool Enabled, bool OtherApps, string User, string Viewer, int SoundMode, int SourcePid,
        int Gain = 100, string SourceApplication = "");
    internal sealed record Snapshot(Native.Audio[] Items, IReadOnlySet<int> SourcePids, string Status);
    private sealed record Route(string App, int Role, string Original, string Applied);
    private readonly string journal;
    private readonly object gate = new();
    private readonly List<Route> changed;
    private readonly HashSet<string> skipped = new(StringComparer.OrdinalIgnoreCase);
    private Request? current;
    private (int Pid, string Endpoint) mirror;
    private long retryMirrorAt;
    private readonly HashSet<Route> recovery;
    internal volatile bool RecoveryPending;

    internal static Request ForProfile(AudioPreferences profile, bool modeActive, int sourcePid)
    {
        bool other = profile.Automatic && profile.RouteOtherApps && !string.IsNullOrEmpty(profile.User);
        bool source = (sourcePid != 0 || !string.IsNullOrEmpty(profile.SourceApplication)) &&
            (profile.Mode == 3 || !string.IsNullOrEmpty(profile.Mode is 1 or 2 ? profile.User : profile.Viewer));
        return new(modeActive && (other || source), other, profile.User, profile.Viewer, profile.Mode, sourcePid,
            profile.SecondaryVolume, profile.SourceApplication ?? "");
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();

    internal AudioRouting(string? journal = null)
    {
        this.journal = journal ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DualPlay", "audio-restore.json");
        try { changed = JsonSerializer.Deserialize<List<Route>>(File.ReadAllText(this.journal)) ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { changed = []; }
        recovery = changed.ToHashSet();
        RecoveryPending = recovery.Count != 0;
    }

    internal Snapshot Scan(Request desired)
    {
        lock (gate)
        {
            int com = CoInitializeEx(0, 0);
            try
            {
                var buffer = new Native.Audio[256];
                int count = Native.GetAudio(buffer, buffer.Length);
                if (count < 0)
                {
                    StopMirror();
                    return new([], new HashSet<int>(), Locale.Text("Audio devices are unavailable. Check the Windows volume mixer.", "Аудиоустройства недоступны. Проверьте микшер Windows."));
                }
                var items = buffer.Take(count).ToArray();
                var sessions = items.Where(item => item.Kind == 1 && item.Active != 0 && item.Pid != Environment.ProcessId).ToArray();
                var applications = sessions.Select(session => (session.Pid, App: ProcessPath(session.Pid)))
                    .Where(pair => pair.App is not null).Distinct().ToDictionary(pair => pair.Pid, pair => pair.App!);
                string? source = desired.SourceApplication.Length != 0 ? desired.SourceApplication :
                    desired.SourcePid == 0 ? null : ProcessPath(desired.SourcePid);
                int sourcePid = desired.SourcePid;
                if (desired.SourceApplication.Length != 0 && !Same(ProcessPath(sourcePid), source))
                    sourcePid = applications.FirstOrDefault(pair => Same(pair.Value, source)).Key;
                var tree = desired.Enabled && desired.SoundMode == 2 && source is not null
                    && sourcePid != 0 ? new AudioProcessTree(sourcePid, source) : null;
                var sourcePids = applications.Where(pair => tree?.Contains(pair.Key) ?? Same(pair.Value, source))
                    .Select(pair => pair.Key).ToHashSet();

                if (current is null || current with { Gain = desired.Gain } != desired)
                {
                    StopMirror();
                    recovery.UnionWith(changed.Where(route =>
                        !desired.Enabled || desired.SoundMode != 2 || !Same(route.App, source) ||
                        !Same(route.Applied, desired.User) && !Same(route.Applied, desired.Viewer)));
                    skipped.Clear();
                    current = desired;
                }
                if (recovery.Count != 0) Recover(applications, recovery.Contains);
                if (!desired.Enabled)
                    return new(items, sourcePids, Locale.Text("Automatic audio routing is off.", "Автоматическое распределение выключено."));

                var endpoints = items.Where(item => item.Kind == 0).Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                string output = desired.SoundMode == 0 ? desired.Viewer : desired.User;
                var selectedSessions = sessions.Where(item => sourcePids.Contains(item.Pid) && item.Muted == 0).ToArray();
                bool alreadyOnAssignedOutput = desired.SoundMode == 2 && selectedSessions.Length != 0 &&
                    selectedSessions.All(session => Same(session.Endpoint, desired.User) || Same(session.Endpoint, desired.Viewer));
                var targets = new Dictionary<string, (int Pid, string Endpoint)>(StringComparer.OrdinalIgnoreCase);
                foreach (var (pid, application) in applications)
                {
                    if (sourcePids.Contains(pid))
                    {
                        if (desired.SoundMode is 0 or 1 || desired.SoundMode == 2 && !alreadyOnAssignedOutput)
                            targets.TryAdd(application, (pid, output));
                    }
                    else if (desired.OtherApps && !Same(application, source) && (desired.SourcePid == 0 || source is not null))
                        targets.TryAdd(application, (pid, desired.User));
                }

                // Revert our previous override if its output vanished before choosing a fallback.
                Recover(applications, route => !endpoints.Contains(route.Applied));
                int confirmed = 0, pending = 0, unavailable = 0;
                foreach (var (application, target) in targets)
                {
                    if (!endpoints.Contains(target.Endpoint) || recovery.Any(route => Same(route.App, application)))
                    {
                        unavailable++;
                        continue;
                    }
                    if (!TryRoute(application, target.Pid, target.Endpoint))
                    {
                        unavailable++;
                        continue;
                    }
                    var appSessions = sessions.Where(session => applications.TryGetValue(session.Pid, out var owner) &&
                        Same(owner, application)).ToArray();
                    bool verified = appSessions.Length != 0 && appSessions.All(session => Same(session.Endpoint, target.Endpoint));
                    if (verified) confirmed++; else pending++;
                }

                string status = confirmed > 0 ? (Locale.IsRussian ? $"Фактический выход подтверждён для приложений: {confirmed}." : $"Audio output confirmed for {confirmed} app(s).") : Locale.Text("No audio routes confirmed yet.", "Подтверждённых назначений пока нет.");
                if (targets.Count == 0) status = Locale.Text("Waiting for active audio sessions.", "Ожидание активных аудиосессий.");
                if (pending > 0) status += (Locale.IsRussian ? $" Ожидается переход потока: {pending}. Если звук остался на старом выходе, перезапустите воспроизведение." : $"Waiting for audio to move: {pending}. If it stays on the previous output, restart playback.");
                if (unavailable > 0) status += (Locale.IsRussian ? $" Недоступно: {unavailable}. Можно открыть микшер Windows." : $"Unavailable: {unavailable}. You can open the Windows volume mixer.");
                var audible = sessions.Where(item => sourcePids.Contains(item.Pid) && item.Muted == 0)
                    .Select(item => items.FirstOrDefault(device => device.Kind == 0 && Same(device.Id, item.Endpoint)).Title)
                    .Distinct().ToArray();
                if (source is not null)
                    status += $" {Path.GetFileNameWithoutExtension(source)}: " +
                        (audible.Length == 0 ? Locale.Text("no active output found.", "активный выход не обнаружен.") : string.Join(", ", audible) + ".");
                if (desired.SoundMode == 2)
                    status += MirrorStatus(desired, tree, endpoints, selectedSessions);
                return new(items, sourcePids, status);
            }
            finally { RecoveryPending = recovery.Count != 0; if (com >= 0) CoUninitialize(); }
        }
    }

    internal void Stop()
    {
        lock (gate)
        {
            int com = CoInitializeEx(0, 0);
            try { StopMirror(); Recover(new Dictionary<int, string>(), null); recovery.UnionWith(changed); current = null; }
            finally { RecoveryPending = recovery.Count != 0; if (com >= 0) CoUninitialize(); }
        }
    }

    private string MirrorStatus(Request desired, AudioProcessTree? tree, HashSet<string> endpoints, Native.Audio[] sessions)
    {
        if (tree is null || Same(desired.User, desired.Viewer) || !endpoints.Contains(desired.User) ||
            !endpoints.Contains(desired.Viewer) || sessions.Length == 0 ||
            sessions.Any(session => !Same(session.Endpoint, desired.User) && !Same(session.Endpoint, desired.Viewer)))
        {
            StopMirror();
            return Locale.Text("Both outputs will play once the app plays on one of the selected devices.", " Звук «Обоим» ожидает, пока приложение заиграет на одном из двух выбранных устройств.");
        }
        bool userActive = sessions.Any(session => Same(session.Endpoint, desired.User));
        bool viewerActive = sessions.Any(session => Same(session.Endpoint, desired.Viewer));
        if (userActive && viewerActive)
        {
            StopMirror();
            return Locale.Text("Windows is already playing this app on both devices.", " Windows уже выводит звук приложения на оба устройства.");
        }
        string output = userActive ? desired.Viewer : desired.User;
        int state = Native.MirrorStatus(out _, out _, out _, out _);
        if (mirror != (tree.Root, output) || state < 0 && Environment.TickCount64 >= retryMirrorAt)
        {
            int result = Native.MirrorAudio(tree.Root, output, desired.Gain);
            mirror = (tree.Root, output);
            retryMirrorAt = Environment.TickCount64 + 4000;
            state = result;
        }
        Native.MirrorGain(desired.Gain);
        return state switch
        {
            1 => Locale.Text("App audio is playing on the second output.", " Звук приложения дублируется на второй выход."),
            0 => Locale.Text("Connecting the second audio stream.", " Подключаем второй поток."),
            _ => (Locale.IsRussian ? $" Второй поток остановлен Windows (0x{state:X8})." : $"Windows stopped the second audio stream (0x{state:X8})."),
        };
    }

    private void StopMirror()
    {
        if (mirror.Pid != 0) Native.MirrorAudio(0, "", 0);
        mirror = default;
    }

    private bool TryRoute(string application, int pid, string endpoint)
    {
        if (skipped.Contains(application)) return false;
        int first = changed.Count;
        for (int role = 0; role < 2; role++)
        {
            var existing = changed.FirstOrDefault(route => route.Role == role && Same(route.App, application));
            if (!Read(pid, role, out string original) || existing is not null && !Same(existing.Applied, original))
            {
                skipped.Add(application);
                Recover(new Dictionary<int, string> { [pid] = application }, route => Same(route.App, application));
                return false;
            }
            if (Same(endpoint, original)) continue;
            var next = new Route(application, role, original, endpoint);
            changed.Add(next);
            if (!SaveJournal() || Native.SetAudioRoute(pid, role, endpoint) < 0)
            {
                changed.Remove(next);
                SaveJournal();
                var newlyApplied = changed.Skip(first).ToHashSet();
                Recover(new Dictionary<int, string> { [pid] = application }, newlyApplied.Contains);
                skipped.Add(application);
                return false;
            }
        }
        return true;
    }

    private void Recover(Dictionary<int, string> live, Func<Route, bool>? match)
    {
        bool updated = false;
        foreach (var route in changed.ToArray())
        {
            if (match is not null && !match(route)) continue;
            int pid = live.FirstOrDefault(pair => Same(pair.Value, route.App)).Key;
            if (pid == 0) pid = FindProcess(route.App);
            if (pid == 0 || !Read(pid, route.Role, out string value)) continue;
            if (Same(value, route.Applied) && Native.SetAudioRoute(pid, route.Role, route.Original) < 0) continue;
            changed.Remove(route);
            recovery.Remove(route);
            updated = true;
        }
        if (updated) SaveJournal();
    }

    private bool SaveJournal()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
            string staging = journal + ".tmp";
            File.WriteAllText(staging, JsonSerializer.Serialize(changed));
            File.Move(staging, journal, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool Read(int pid, int role, out string device)
    {
        var buffer = new StringBuilder(512);
        int status = Native.GetAudioRoute(pid, role, buffer, buffer.Capacity);
        device = buffer.ToString();
        return status >= 0;
    }

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static string? ProcessPath(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.SessionId == 0 || process.ProcessName is "audiodg" or "System" or "svchost" or "ShellExperienceHost") return null;
            return process.MainModule?.FileName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        { return null; }
    }

    private static int FindProcess(string application)
    {
        int found = 0;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(application)))
        {
            using (process)
            {
                if (found == 0 && Same(ProcessPath(process.Id), application)) found = process.Id;
            }
        }
        return found;
    }
}
