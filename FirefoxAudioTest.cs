using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;

namespace DualPlay;

internal static class FirefoxAudioTest
{
    internal static async Task Run(Application app, string folder, string firefox)
    {
        firefox = Path.GetFullPath(firefox);
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Directory.CreateDirectory(folder);
        using var browser = Start();
        var results = new List<object>();
        using var self = Process.GetCurrentProcess();
        var routing = new AudioRouting(Path.Combine(folder, "restore.json"));
        var buffer = new Native.Audio[256];
        string? failure = null;
        WindowSource? browserWindow = null;
        try
        {
            for (int i = 0; i < 100 && browserWindow is null; i++)
            {
                await Task.Delay(150);
                browserWindow = Native.Windows().FirstOrDefault(candidate =>
                    candidate.Title.StartsWith("DualPlay audio verification", StringComparison.Ordinal) &&
                    string.Equals(AudioRouting.ProcessPath(candidate.Pid), firefox, StringComparison.OrdinalIgnoreCase));
            }
            if (browserWindow is null) throw new InvalidOperationException("Temporary Firefox never opened its test page.");
            nint hwnd = browserWindow.Handle;
            int browserPid = browserWindow.Pid;
            var screens = new Native.Display[32];
            int count = Native.GetDisplays(screens, screens.Length);
            var active = screens.Take(count).Where(screen => screen.Active != 0).OrderByDescending(screen => screen.Primary).ToArray();
            if (active.Length != 2) throw new InvalidOperationException("Two active displays are needed.");
            var outputs = Sample();
            var razer = outputs.Single(item => item.Kind == 0 && item.Title.Contains("Razer", StringComparison.OrdinalIgnoreCase));
            var samsung = outputs.First(item => item.Kind == 0 && item.Title.Contains("SAMSUNG", StringComparison.OrdinalIgnoreCase));
            for (int direction = 0; direction < 2; direction++)
            {
                var main = active[direction];
                var viewer = active[1 - direction];
                Native.MoveWindowToPrimary(hwnd, main);
                await Task.Delay(400);
                var profile = new AudioPreferences
                {
                    User = direction == 0 ? samsung.Id : razer.Id,
                    Viewer = direction == 0 ? razer.Id : samsung.Id,
                    Mode = 2,
                    SecondaryVolume = 65
                };
                var request = AudioRouting.ForProfile(profile, modeActive: true, sourcePid: browserPid);
                foreach (string backend in new[] { "window", "display", "mirror" })
                {
                    int hz = (int)Math.Round(viewer.Hz);
                    int start = backend == "mirror"
                        ? Native.ProjectMirror(Native.Monitor(main), 60, hz, viewer.X, viewer.Y, viewer.Width, viewer.Height)
                        : Native.ProjectWithRefresh(backend == "window" ? hwnd : 0, backend == "display" ? Native.Monitor(main) : 0,
                            60, hz, viewer.X, viewer.Y, viewer.Width, viewer.Height, "", 0);
                    if (start != 0) throw new InvalidOperationException($"Capture {backend} failed: 0x{start:X8}.");
                    float hdmi = 0, usb = 0;
                    var tree = new AudioProcessTree(browserPid, firefox);
                    for (int i = 0; i < 25; i++)
                    {
                        if (i % 5 == 0) routing.Scan(request);
                        await Task.Delay(170);
                        foreach (var channel in Sample().Where(item => item.Kind == 1 && (tree.Contains(item.Pid) || item.Pid == self.Id)))
                        {
                            if (channel.Endpoint == samsung.Id) hdmi = Math.Max(hdmi, channel.Peak);
                            if (channel.Endpoint == razer.Id) usb = Math.Max(usb, channel.Peak);
                        }
                    }
                    var stats = Native.ProjectionStats();
                    var audioState = Native.MirrorStatus(out _, out _, out var dropped, out var starved);
                    results.Add(new { source = main.Title, viewer = viewer.Title, backend, stats.Displayed, hdmi, usb, audioState, dropped, starved });
                    Native.StopProjection();
                    routing.Stop();
                    if (stats.Displayed == 0 || hdmi <= .00005 || usb <= .00005)
                        throw new InvalidOperationException($"Capture or audio was not detected with {backend} on {main.Title}.");
                }
            }
        }
        catch (Exception ex) { failure = ex.ToString(); }
        finally
        {
            Native.StopProjection();
            routing.Stop();
            if (browserWindow is { IsSameWindow: true })
            {
                using var owner = Process.GetProcessById(browserWindow.Pid);
                owner.CloseMainWindow();
            }
            if (!browser.HasExited) browser.CloseMainWindow();
            File.WriteAllText(Path.Combine(folder, "report.json"),
                JsonSerializer.Serialize(new { results, failure }, new JsonSerializerOptions { WriteIndented = true }));
            app.Shutdown(failure is null ? 0 : 1);
        }

        Native.Audio[] Sample()
        {
            int read = Native.GetAudio(buffer, buffer.Length);
            return buffer.Take(Math.Max(0, read)).ToArray();
        }

        Process Start()
        {
            var profile = Path.Combine(folder, "profile");
            Directory.CreateDirectory(profile);
            File.WriteAllText(Path.Combine(profile, "user.js"), """
                user_pref("browser.aboutwelcome.enabled", false);
                user_pref("browser.shell.checkDefaultBrowser", false);
                user_pref("datareporting.healthreport.uploadEnabled", false);
                user_pref("media.autoplay.default", 0);
                """);
            string page = Path.Combine(folder, "tone.html");
            File.WriteAllText(page, """
                <!doctype html><meta charset="utf-8"><title>DualPlay audio verification</title>
                <script>
                const audio = new AudioContext();
                const tone = audio.createOscillator(), gain = audio.createGain();
                tone.frequency.value = 440; gain.gain.value = 0.035;
                tone.connect(gain); gain.connect(audio.destination); tone.start();
                setInterval(() => {
                    audio.resume();
                    document.body.style.background = 'hsl(' + (Date.now() % 360) + ' 60% 30%)';
                }, 70);
                </script><body></body>
                """);
            var spec = new ProcessStartInfo(firefox) { UseShellExecute = false };
            foreach (string arg in new[] { "-no-remote", "-new-instance", "-profile", profile, new Uri(page).AbsoluteUri })
                spec.ArgumentList.Add(arg);
            return Process.Start(spec) ?? throw new InvalidOperationException("Could not start the temporary Firefox instance.");
        }
    }
}
