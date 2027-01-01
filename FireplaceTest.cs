using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using Drawing = System.Drawing;

namespace DualPlay;

internal static class FireplaceTest
{
    internal static async Task Run(Application app, string folder)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Directory.CreateDirectory(folder);
        var settings = new Settings();
        var displays = new DisplayManager(settings);
        var projection = new ProjectionManager(displays, settings);
        using var process = Process.GetCurrentProcess();
        int exitCode = 0;
        object report;
        try
        {
            displays.Refresh();
            var main = displays.Main ?? throw new InvalidOperationException("No primary display.");
            var other = displays.Displays.First(display => display.Active != 0 && display.Primary == 0);
            settings.Monitor = main.Id;
            settings.Tv = other.Id;
            settings.Background = ViewerBackground.Black;
            projection.Synchronize();
            var baseline = await CpuLoad(process, 3000);
            settings.Background = ViewerBackground.Fireplace;
            projection.Synchronize();
            var player = projection.FireplacePlayer ?? throw new InvalidOperationException("Fireplace was not created.");
            for (int i = 0; i < 20 && !player.Loaded && player.Error is null; i++) await Task.Delay(350);
            if (!player.Loaded) throw new InvalidOperationException(player.Error ?? "Media open timed out.");
            nint hwnd = player.Handle;
            Native.GetWindowRect(hwnd, out var bounds);
            if (bounds.Left != other.X || bounds.Top != other.Y ||
                bounds.Right != other.X + other.Width || bounds.Bottom != other.Y + other.Height)
                throw new InvalidOperationException($"Fireplace bounds {bounds.Left}/{bounds.Top}/{bounds.Right}/{bounds.Bottom}, expected {other.X}/{other.Y}/{other.Width}/{other.Height}.");
            await Task.Delay(650);
            var first = ReadScreen(other, Path.Combine(folder, "fireplace.jpg"));
            player.SeekNearEnd();
            var load = await CpuLoad(process, 6000);
            var second = ReadScreen(other);
            if (first == second || player.Loops < 1 || player.Position <= TimeSpan.Zero)
                throw new InvalidOperationException("The viewer did not show an advancing loop.");
            int loops = player.Loops;
            int bufferedLoops = player.BufferedLoops;
            var position = player.Position.TotalSeconds;
            string decoder = player.Decoder;
            projection.SetSource(WindowSource.Monitor);
            projection.SetRequested(true);
            bool releasedForCapture = projection.FireplacePlayer is null && !Native.IsWindow(hwnd);
            projection.SetRequested(false);
            bool resumed = projection.FireplacePlayer is not null;
            settings.Mode = Mode.Monitor;
            nint resumedWindow = projection.FireplacePlayer?.Handle ?? 0;
            projection.Synchronize();
            bool releasedForSingleMode = projection.FireplacePlayer is null && resumedWindow != 0 && !Native.IsWindow(resumedWindow);
            if (!releasedForCapture || !resumed || !releasedForSingleMode)
                throw new InvalidOperationException("Fireplace lifetime did not follow projection or viewer state.");
            report = new { viewer = other.Title, other.Width, other.Height, loops, bufferedLoops, position, decoder, baseline, load,
                releasedForCapture, resumed, releasedForSingleMode };
        }
        catch (Exception ex) { exitCode = 1; report = new { error = ex.ToString(), status = projection.FireplaceStatus }; }
        finally { projection.EmergencyStop(); }
        File.WriteAllText(Path.Combine(folder, "fireplace.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        app.Shutdown(exitCode);
    }

    private static async Task<double> CpuLoad(Process process, int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        var start = process.TotalProcessorTime;
        await Task.Delay(milliseconds);
        process.Refresh();
        return Math.Round((process.TotalProcessorTime - start).TotalMilliseconds * 100 /
            (clock.Elapsed.TotalMilliseconds * Environment.ProcessorCount), 3);
    }

    private static int ReadScreen(Native.Display display, string? save = null)
    {
        using var image = new Drawing.Bitmap(display.Width, display.Height);
        using (var graphics = Drawing.Graphics.FromImage(image))
            graphics.CopyFromScreen(display.X, display.Y, 0, 0, image.Size);
        var hash = new HashCode();
        bool lit = false;
        for (int y = image.Height / 4; y < image.Height * 3 / 4; y += 41)
        for (int x = image.Width / 4; x < image.Width * 3 / 4; x += 41)
        {
            var color = image.GetPixel(x, y);
            lit |= color.R > 100 && color.R > color.B + 35;
            hash.Add(color.ToArgb());
        }
        if (!lit) throw new InvalidOperationException("The viewer did not show the fire.");
        if (save is not null) image.Save(save, Drawing.Imaging.ImageFormat.Jpeg);
        return hash.ToHashCode();
    }
}
