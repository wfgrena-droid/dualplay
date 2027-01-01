using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using Drawing = System.Drawing;

namespace DualPlay;

internal static class FireplaceStabilityTest
{
    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint flags);

    internal static async Task Run(Application app, string folder, int seconds)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Directory.CreateDirectory(folder);
        var settings = new Settings();
        var displays = new DisplayManager(settings);
        var projection = new ProjectionManager(displays, settings);
        using var process = Process.GetCurrentProcess();
        using var csv = new StreamWriter(Path.Combine(folder, "fireplace-memory.csv")) { AutoFlush = true };
        int exitCode = 0;
        csv.WriteLine("utc,phase,variant,elapsed,position,loops,decoder,audioOut,peakViewer,peakOther,privateBytes,workingSet,localVideoBytes,sharedVideoBytes,cpuSeconds,blackSample,error");
        try
        {
            if (seconds >= 3900) SetThreadExecutionState(0x80000003);
            displays.Refresh();
            var main = displays.Main ?? throw new InvalidOperationException("No primary display.");
            var other = displays.Displays.First(display => display.Active != 0 && display.Primary == 0);
            settings.Monitor = main.Id;
            settings.Tv = other.Id;
            settings.Background = ViewerBackground.None;
            projection.SetSource(WindowSource.Monitor);
            string endpoint = "";
            if (Environment.GetEnvironmentVariable("DUALPLAY_TEST_FIREPLACE_AUDIO") == "1")
            {
                var outputs = new Native.Audio[256];
                int found = Native.GetAudio(outputs, outputs.Length);
                var viewer = outputs.Take(Math.Max(0, found)).FirstOrDefault(item => item.Kind == 0 &&
                    item.Title.Contains("SAMSUNG", StringComparison.OrdinalIgnoreCase));
                if (viewer.Id is null) throw new InvalidOperationException("Samsung sound endpoint is unavailable.");
                endpoint = viewer.Id;
                settings.AudioForMode().Viewer = endpoint;
                settings.FireplaceSound = true;
                settings.FireplaceVolume = 55;
            }
            Sample("baseline", 0);
            int switches = Environment.GetEnvironmentVariable("DUALPLAY_TEST_SEAMS_ONLY") == "1" ? 0 : 21;
            for (int i = 1; i <= switches; i++)
            {
                settings.Background = i % 2 == 0 ? ViewerBackground.FireplaceNewYear : ViewerBackground.Fireplace;
                projection.Synchronize();
                var player = await Open();
                await Task.Delay(350);
                Sample("switch", i);
                if (endpoint.Length != 0 && Peaks().other > .001)
                    throw new InvalidOperationException("Fireplace audio was measured on a second output.");
                if (player.Decoder != "d3d11va")
                    throw new InvalidOperationException("Direct3D 11 hardware decoding was not active.");
            }
            for (int cycle = 1; cycle < switches; cycle++)
            {
                settings.Background = cycle % 2 == 0 ? ViewerBackground.FireplaceNewYear : ViewerBackground.Fireplace;
                projection.Synchronize();
                _ = await Open();
                projection.SetRequested(true);
                if (projection.FireplacePlayer is not null) throw new InvalidOperationException("Fireplace remained open during capture.");
                await Task.Delay(180);
                Sample("capture", cycle);
                projection.SetRequested(false);
                _ = await Open();
                settings.Mode = Mode.Monitor;
                projection.Synchronize();
                if (projection.FireplacePlayer is not null) throw new InvalidOperationException("Fireplace remained open in single-display mode.");
                await Task.Delay(450);
                Sample("single", cycle);
                settings.Mode = Mode.MonitorWithTv;
            }
            foreach (var variant in new[] { ViewerBackground.Fireplace, ViewerBackground.FireplaceNewYear })
            {
                settings.Background = variant;
                projection.Synchronize();
                var movie = await Open();
                if (endpoint.Length != 0)
                {
                    for (int i = 0; i < 15 && Peaks().viewer <= 0.00005; i++) await Task.Delay(200);
                    var peaks = Peaks();
                    if (peaks.viewer <= 0.00005 || peaks.other > .001)
                        throw new InvalidOperationException($"Unexpected fireplace audio peaks: {peaks.viewer}/{peaks.other}.");
                }
                for (int loop = 1; loop <= 3; loop++)
                {
                    movie.SeekNearEnd();
                    await Task.Delay(600);
                    var seam = Stopwatch.StartNew();
                    int black = 0;
                    while (seam.ElapsedMilliseconds < 3000)
                    {
                        if (BlackSample()) black++;
                        await Task.Delay(70);
                    }
                    Sample("forced-seam", loop, black);
                }
                settings.Background = ViewerBackground.None;
                projection.Synchronize();
                Sample("stopped-after-seams", 0);
                settings.Background = variant;
                projection.Synchronize();
                movie = await Open();
                var timer = Stopwatch.StartNew();
                while (timer.Elapsed.TotalSeconds < seconds)
                {
                    await Task.Delay(1000);
                    Sample("continuous", (int)timer.Elapsed.TotalSeconds, BlackSample() ? 1 : 0);
                    if (movie.Error is { } error) throw new InvalidOperationException(error);
                }
                if (seconds >= 3900 && movie.Loops < (variant == ViewerBackground.Fireplace ? 3 : 6))
                    throw new InvalidOperationException("The continuous run produced fewer complete loops than expected.");
                settings.Background = ViewerBackground.None;
                projection.Synchronize();
                await Task.Delay(1500);
                Sample("stopped", seconds);
            }
            await Task.Delay(15000);
            Sample("idle", 0);

            async Task<Fireplace> Open()
            {
                var movie = projection.FireplacePlayer ?? throw new InvalidOperationException("No active fireplace.");
                for (int i = 0; i < 35 && !movie.Loaded && movie.Error is null; i++) await Task.Delay(200);
                if (!movie.Loaded) throw new InvalidOperationException(movie.Error ?? "Playback startup timed out.");
                return movie;
            }

            bool BlackSample()
            {
                using var image = new Drawing.Bitmap(32, 32);
                using (var graphics = Drawing.Graphics.FromImage(image))
                    graphics.CopyFromScreen(other.X + other.Width / 2 - 16, other.Y + other.Height * 2 / 3 - 16, 0, 0, image.Size);
                for (int y = 0; y < 32; y += 4)
                for (int x = 0; x < 32; x += 4)
                {
                    var color = image.GetPixel(x, y);
                    if (color.R > 12 || color.G > 12 || color.B > 12) return false;
                }
                return true;
            }

            (float viewer, float other) Peaks()
            {
                if (endpoint.Length == 0) return default;
                var outputs = new Native.Audio[256];
                int count = Native.GetAudio(outputs, outputs.Length);
                float viewer = 0, other = 0;
                foreach (var item in outputs.Take(Math.Max(0, count)))
                {
                    if (item.Kind != 1 || item.Pid != Environment.ProcessId || item.Active == 0) continue;
                    if (string.Equals(item.Endpoint, endpoint, StringComparison.OrdinalIgnoreCase))
                        viewer = Math.Max(viewer, item.Peak);
                    else other = Math.Max(other, item.Peak);
                }
                return (viewer, other);
            }

            void Sample(string phase, int elapsed, int black = 0)
            {
                var movie = projection.FireplacePlayer;
                process.Refresh();
                var memory = Native.GetVideoMemory(Native.Monitor(main));
                var peaks = Peaks();
                csv.WriteLine(FormattableString.Invariant(
                    $"{DateTimeOffset.UtcNow:O},{phase},{settings.Background},{elapsed},{movie?.Position.TotalSeconds:F3},{movie?.Loops},{movie?.Decoder},{movie?.AudioOutput},{peaks.viewer:F5},{peaks.other:F5},{process.PrivateMemorySize64},{process.WorkingSet64},{memory.LocalUsage},{memory.NonLocalUsage},{process.TotalProcessorTime.TotalSeconds:F3},{black},0x{memory.Error:X8}"));
            }
        }
        catch (Exception ex)
        {
            exitCode = 1;
            File.WriteAllText(Path.Combine(folder, "failure.txt"), ex.ToString());
        }
        finally
        {
            projection.EmergencyStop();
            if (seconds >= 3900) SetThreadExecutionState(0x80000000);
            File.WriteAllText(Path.Combine(folder, "exit.txt"), exitCode.ToString());
            app.Shutdown(exitCode);
        }
    }
}
