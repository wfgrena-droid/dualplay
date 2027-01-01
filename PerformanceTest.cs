using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DualPlay;

internal static class PerformanceTest
{
    internal static async Task Run(Application app, string report, string renderer)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var samples = new List<object>();
        Window? source = null;
        Exception? error = null;
        try
        {
            if (renderer is not ("current" or "none"))
                NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), (name, _, _) =>
                    name == "DualPlay.Native.dll" ? NativeLibrary.Load(renderer) : 0);
            var displays = new Native.Display[32];
            int count = Native.GetDisplays(displays, displays.Length);
            var main = displays.Take(Math.Max(0, count)).First(display => display.Primary != 0 && display.Active != 0);
            var viewer = displays.Take(Math.Max(0, count)).First(display => display.Primary == 0 && display.Active != 0);
            var fill = new SolidColorBrush(Colors.SteelBlue);
            source = new Window { Title = Locale.Text("DualPlay · Performance test", "DualPlay · проверка производительности"), Content = new Border { Background = fill },
                Width = 390, Height = 260, Left = 25, Top = 30, ShowActivated = false, Topmost = true, ShowInTaskbar = false };
            source.Show();
            nint hwnd = new WindowInteropHelper(source).Handle;
            await Task.Delay(350);
            using var process = Process.GetCurrentProcess();
            int[] targets = renderer == "none" ? [0, 0, 0] : [60, 60, 60, 30, 120];
            for (int run = 0; run < targets.Length; run++)
            {
                int fps = targets[run];
                if (fps != 0)
                {
                    int result = Native.Project(hwnd, 0, fps, viewer.X + 32, viewer.Y + 32, 1280, 720);
                    if (result != 0) throw new InvalidOperationException($"Capture initialization 0x{result:X8}.");
                }
                var dispatcher = new List<double>(400);
                var reads = new List<double>(400);
                var composition = new List<double>(500);
                long lastFrame = 0, lastTick = Stopwatch.GetTimestamp();
                TimeSpan? previousRendering = null;
                uint index = 0;
                EventHandler animate = (_, args) =>
                {
                    if (args is RenderingEventArgs frame)
                    {
                        if (previousRendering == frame.RenderingTime) return;
                        previousRendering = frame.RenderingTime;
                    }
                    long now = Stopwatch.GetTimestamp();
                    if (lastFrame != 0) composition.Add(Stopwatch.GetElapsedTime(lastFrame, now).TotalMilliseconds);
                    lastFrame = now;
                    fill.Color = Color.FromRgb((byte)(++index * 17), 96, 165);
                };
                var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(20) };
                timer.Tick += (_, _) =>
                {
                    long now = Stopwatch.GetTimestamp();
                    dispatcher.Add(Stopwatch.GetElapsedTime(lastTick, now).TotalMilliseconds);
                    lastTick = now;
                    if (fps == 0) return;
                    _ = Native.ProjectionStats();
                    reads.Add(Stopwatch.GetElapsedTime(now).TotalMilliseconds);
                };
                CompositionTarget.Rendering += animate;
                timer.Start();
                await Task.Delay(350);
                dispatcher.Clear(); reads.Clear(); composition.Clear();
                var start = Stopwatch.GetTimestamp();
                var startedUtc = DateTime.UtcNow;
                var startCpu = process.TotalProcessorTime;
                var initialAllocation = GC.GetTotalAllocatedBytes();
                var initial = Native.ProjectionStats();
                try { await Task.Delay(TimeSpan.FromSeconds(24)); }
                finally { timer.Stop(); CompositionTarget.Rendering -= animate; }
                var final = Native.ProjectionStats();
                var quality = renderer == "current" ? Native.GetProjectionQuality() : (Native.ProjectionQuality?)null;
                double duration = Stopwatch.GetElapsedTime(start).TotalSeconds;
                process.Refresh();
                samples.Add(new
                {
                    run, fps, startedUtc, duration, captured = final.Captured - initial.Captured,
                    displayed = final.Displayed - initial.Displayed, skipped = final.Skipped - initial.Skipped,
                    backlog = quality?.Backlog, busy = quality?.Busy, direct = quality?.Direct, repeatedTimestamp = quality?.RepeatedTimestamp,
                    dispatcher = Metrics(dispatcher), statsRead = Metrics(reads), rendering = Metrics(composition),
                    singleCoreCpuPercent = (process.TotalProcessorTime - startCpu).TotalSeconds / duration * 100,
                    workingSetMiB = process.WorkingSet64 / 1048576d,
                    managedAllocations = GC.GetTotalAllocatedBytes() - initialAllocation
                });
                Native.StopProjection();
            }
        }
        catch (Exception ex) { error = ex; }
        finally
        {
            Native.StopProjection();
            source?.Close();
            File.WriteAllText(report, JsonSerializer.Serialize(new { renderer, samples, failure = error?.ToString() },
                new JsonSerializerOptions { WriteIndented = true }));
            app.Shutdown(error is null ? 0 : 1);
        }
    }

    private static object Metrics(List<double> values)
    {
        values.Sort();
        int count = values.Count;
        double Low(double part) => count == 0 ? 0 : 1000 / values.TakeLast(Math.Max(1, (int)Math.Ceiling(count * part))).Average();
        return new { count = values.Count,
            meanMs = count == 0 ? 0 : values.Average(),
            p95Ms = values.Count == 0 ? 0 : values[(values.Count - 1) * 95 / 100],
            p99Ms = count == 0 ? 0 : values[(count - 1) * 99 / 100],
            fpsAverage = count == 0 ? 0 : 1000 / values.Average(),
            low1Fps = Low(.01), low01Fps = Low(.001),
            maxMs = values.Count == 0 ? 0 : values[^1] };
    }
}
