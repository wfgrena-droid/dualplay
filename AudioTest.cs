using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace DualPlay;

internal static class AudioTest
{
    internal static async void PlayChild(Application app, string folder)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        using var child = StartFixture(folder);
        File.WriteAllText(Path.Combine(folder, "child-pid.txt"), child.Id.ToString());
        await child.WaitForExitAsync();
        app.Shutdown(child.ExitCode);
    }

    internal static void Play(Application app, string folder)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        MediaPlayer? player = null;
        string? command = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) =>
        {
            string word;
            try { word = File.ReadAllText(Path.Combine(folder, "command.txt")); }
            catch (IOException) { return; }
            if (word == command) return;
            command = word;
            player?.Close();
            if (word == "stop") { timer.Stop(); app.Shutdown(); return; }
            if (word == "silent") return;
            player = new MediaPlayer();
            player.MediaEnded += (_, _) => { player.Position = TimeSpan.Zero; player.Play(); };
            player.MediaOpened += (_, _) => player.Play();
            player.Open(new Uri(Path.Combine(folder, "test-tone.wav")));
        };
        timer.Start();
    }

    internal static async Task Run(Application app, string folder)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Directory.CreateDirectory(folder);
        var report = new Dictionary<string, object>();
        var routing = new AudioRouting(Path.Combine(folder, "restore.json"));
        Process? fixture = null;
        Process? parent = null;
        Process? competing = null;
        string? competitorCommand = null;
        int code = 0;
        var request = new AudioRouting.Request(false, false, "", "", 0, 0);
        string Command = Path.Combine(folder, "command.txt");
        try
        {
            WriteTone(Path.Combine(folder, "test-tone.wav"));
            File.WriteAllText(Command, "start");
            string childPidPath = Path.Combine(folder, "child-pid.txt");
            if (File.Exists(childPidPath)) File.Delete(childPidPath);
            parent = StartFixture(folder, "--audio-tree-fixture");
            for (int i = 0; i < 30 && !File.Exists(childPidPath); i++) await Task.Delay(150);
            fixture = Process.GetProcessById(int.Parse(File.ReadAllText(childPidPath)));
            var initial = await Wait(routing, request, fixture.Id, null, 30);
            var baseline = RouteValue(fixture.Id, 0);
            var baselineMedia = RouteValue(fixture.Id, 1);
            var devices = initial.Items.Where(item => item.Kind == 0).ToArray();
            string origin = initial.Items.First(item => item.Pid == fixture.Id && item.Active != 0 && item.Peak > 0).Endpoint;
            report["initialOutput"] = Title(devices, origin);
            var razer = devices.FirstOrDefault(device => device.Title.Contains("Razer", StringComparison.OrdinalIgnoreCase));
            var tv = devices.FirstOrDefault(device => device.Title.Contains("SAMSUNG", StringComparison.OrdinalIgnoreCase) ||
                device.Title.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
            if (razer.Id is null || tv.Id is null || razer.Id == tv.Id)
                throw new InvalidOperationException("TV and Razer endpoints are not both available.");
            var results = new List<object>();
            report["routes"] = results;
            foreach (var (output, mode) in new[] { (razer, 1), (tv, 0) })
            {
                var profile = new AudioPreferences { User = razer.Id, Viewer = tv.Id, Mode = mode, Automatic = mode == 0 };
                request = AudioRouting.ForProfile(profile, modeActive: true, sourcePid: fixture.Id);
                var assigned = routing.Scan(request);
                string preference = RouteValue(fixture.Id, 1);
                if (!string.Equals(preference, output.Id, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Windows rejected routing to {output.Title}. {assigned.Status}");
                File.WriteAllText(Command, "play-" + mode);
                var active = await Wait(routing, request, fixture.Id, output.Id, 35);
                var session = active.Items.First(item => item.Pid == fixture.Id && item.Active != 0 && item.Peak > 0 && item.Endpoint == output.Id);
                results.Add(new { mode, automatic = profile.Automatic, output = output.Title, actual = Title(devices, session.Endpoint), session.Peak });
                if (mode == 0)
                {
                    if (Native.MuteSession(session.Endpoint, session.Id) < 0)
                        throw new InvalidOperationException("Could not mute the test stream.");
                    var observed = routing.Scan(request).Items.Single(item => item.Id == session.Id);
                    Native.RestoreAudio();
                    var audible = await Wait(routing, request, fixture.Id, output.Id, 20);
                    report["muteRestored"] = observed.Muted != 0 && audible.Items.Any(item => item.Id == session.Id && item.Muted == 0);
                    if (!(bool)report["muteRestored"]) throw new InvalidOperationException("Mute state did not recover.");
                }
            }
            var userProfile = new AudioPreferences { User = razer.Id, Viewer = tv.Id, Mode = 1 };
            request = AudioRouting.ForProfile(userProfile, modeActive: true, sourcePid: fixture.Id);
            routing.Scan(request);
            File.WriteAllText(Command, "play-mirror");
            _ = await Wait(routing, request, fixture.Id, razer.Id, 35);
            var both = new AudioPreferences { User = razer.Id, Viewer = tv.Id, Mode = 2, SecondaryVolume = 70 };
            request = AudioRouting.ForProfile(both, modeActive: true, sourcePid: parent.Id);
            var bothStatus = routing.Scan(request);
            report["bothRequest"] = bothStatus.Status;
            var native = new Native.Audio[256];
            int samples = 0, highestQueue = 0, peak = 0, queued = 0, dropped = 0, starved = 0, status = 0;
            bool outputMeasured = false;
            for (int i = 0; i < 80; i++)
            {
                await Task.Delay(200);
                status = Native.MirrorStatus(out peak, out queued, out dropped, out starved);
                if (status < 0) throw new InvalidOperationException($"Mirror service failed: 0x{status:X8}.");
                if (status == 1 && peak > 0) samples++;
                highestQueue = Math.Max(highestQueue, queued);
                int count = Native.GetAudio(native, native.Length);
                outputMeasured |= native.Take(Math.Max(0, count)).Any(item =>
                    item.Pid == Environment.ProcessId && item.Kind == 1 && item.Endpoint == tv.Id && item.Peak > 0);
            }
            report["mirror"] = new { status, samples, outputMeasured, childProcessSource = fixture.Id != parent.Id,
                queueMs = highestQueue * 1000d / 44100, dropped, starved };
            if (samples == 0 || !outputMeasured) throw new InvalidOperationException("The selected process was not measured on both physical endpoints.");
            Native.MirrorGain(0);
            float directPeak = 0, copyPeak = 0;
            for (int i = 0; i < 6; i++)
            {
                await Task.Delay(150);
                if (i < 2) continue;
                int audioCount = Native.GetAudio(native, native.Length);
                var activeAudio = native.Take(Math.Max(0, audioCount)).Where(item => item.Kind == 1).ToArray();
                directPeak = Math.Max(directPeak, activeAudio.Where(item => item.Pid == fixture.Id &&
                    item.Endpoint == razer.Id).Select(item => item.Peak).DefaultIfEmpty().Max());
                copyPeak = Math.Max(copyPeak, activeAudio.Where(item => item.Pid == Environment.ProcessId &&
                    item.Endpoint == tv.Id).Select(item => item.Peak).DefaultIfEmpty().Max());
            }
            report["secondaryVolumeIndependent"] = directPeak > .00002 && copyPeak <= .00002;
            report["silentCopyPeaks"] = new { directPeak, copyPeak };
            if (!(bool)report["secondaryVolumeIndependent"]) throw new InvalidOperationException("Secondary gain affected the wrong stream.");
            Native.MirrorGain(70);

            // Exercise the same source with the opposite device roles. The direct Windows stream stays put.
            var reverse = new AudioPreferences { User = tv.Id, Viewer = razer.Id, Mode = 2, SecondaryVolume = 70 };
            var reverseRequest = AudioRouting.ForProfile(reverse, modeActive: true, sourcePid: parent.Id);
            routing.Scan(reverseRequest);
            await Task.Delay(750);
            var reverseSample = routing.Scan(reverseRequest);
            report["reverseBoth"] = reverseSample.Items.Any(item => item.Pid == fixture.Id &&
                item.Endpoint == razer.Id && item.Peak > 0) &&
                reverseSample.Items.Any(item => item.Pid == Environment.ProcessId && item.Endpoint == tv.Id && item.Peak > 0);
            if (!(bool)report["reverseBoth"]) throw new InvalidOperationException("Reversing roles lost one output.");
            routing.Scan(request);

            var competingFolder = Path.Combine(folder, "independent-source");
            Directory.CreateDirectory(competingFolder);
            WriteTone(Path.Combine(competingFolder, "test-tone.wav"));
            competitorCommand = Path.Combine(competingFolder, "command.txt");
            File.WriteAllText(competitorCommand, "start");
            competing = StartFixture(competingFolder);
            File.WriteAllText(Command, "silent");
            var otherSignal = await Wait(new AudioRouting(Path.Combine(folder, "observer.json")), request with { Enabled = false }, competing.Id, null, 35);
            float otherPeak = otherSignal.Items.Where(item => item.Pid == competing.Id).Max(item => item.Peak);
            await Task.Delay(450);
            int residual = 0;
            for (int i = 0; i < 6; i++)
            {
                await Task.Delay(150);
                status = Native.MirrorStatus(out peak, out _, out _, out _);
                residual = Math.Max(peak, residual);
            }
            report["isolationLevels"] = new { residualPcm16 = residual, independentSignalPcm16 = otherPeak * 32768 };
            report["unselectedSourceExcluded"] = status == 1 && residual <= 2 && otherPeak * 32768 >= 20;
            if (!(bool)report["unselectedSourceExcluded"])
                throw new InvalidOperationException($"An independent process was picked up or the mirror stopped ({status}, {peak}).");
            Native.MirrorAudio(0, "", 0);
            report["mirrorStopped"] = Native.MirrorStatus(out _, out _, out _, out _) == 0;
            routing.Stop();
            report["originalRestored"] = RouteValue(fixture.Id, 0) == baseline && RouteValue(fixture.Id, 1) == baselineMedia;
            if (!(bool)report["originalRestored"]) throw new InvalidOperationException("Audio assignments were not restored.");
        }
        catch (Exception ex) { report["failure"] = ex.ToString(); code = 1; }
        finally
        {
            Native.MirrorAudio(0, "", 0);
            Native.RestoreAudio();
            routing.Stop();
            File.WriteAllText(Command, "stop");
            if (competitorCommand is not null) File.WriteAllText(competitorCommand, "stop");
            competing?.Dispose();
            fixture?.Dispose();
            parent?.Dispose();
            File.WriteAllText(Path.Combine(folder, "audio-report.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            app.Shutdown(code);
        }
    }

    private static Process StartFixture(string folder, string command = "--audio-fixture")
    {
        var arguments = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        arguments.ArgumentList.Add(command);
        arguments.ArgumentList.Add(folder);
        return Process.Start(arguments) ?? throw new InvalidOperationException("No audio fixture process.");
    }

    private static async Task<AudioRouting.Snapshot> Wait(AudioRouting routing, AudioRouting.Request request, int pid, string? endpoint, int attempts)
    {
        for (int i = 0; i < attempts; i++)
        {
            await Task.Delay(170);
            var snapshot = routing.Scan(request);
            if (snapshot.Items.Any(item => item.Pid == pid && item.Active != 0 && item.Peak > 0 &&
                (endpoint is null || item.Endpoint == endpoint))) return snapshot;
        }
        throw new InvalidOperationException("No measured audio signal on the requested device.");
    }

    private static string Title(Native.Audio[] devices, string id) => devices.FirstOrDefault(device => device.Id == id).Name ?? id;
    private static string RouteValue(int pid, int role)
    {
        var buffer = new StringBuilder(512);
        int status = Native.GetAudioRoute(pid, role, buffer, buffer.Capacity);
        if (status < 0) throw new InvalidOperationException($"Audio policy read failed: 0x{status:X8}.");
        return buffer.ToString();
    }

    private static void WriteTone(string path)
    {
        const int rate = 48000, samples = rate * 4;
        using var writer = new BinaryWriter(File.Create(path), Encoding.ASCII);
        writer.Write("RIFF"u8); writer.Write(36 + samples * 2); writer.Write("WAVEfmt "u8);
        writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(rate);
        writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(samples * 2);
        for (int i = 0; i < samples; i++)
        {
            double fade = Math.Min(1, Math.Min(i, samples - i - 1) / 1600d);
            writer.Write((short)(Math.Sin(i * (Math.Tau * 440 / rate)) * 220 * fade));
        }
    }
}
