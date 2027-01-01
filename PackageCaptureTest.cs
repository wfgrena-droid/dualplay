using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Windows.ApplicationModel;

namespace DualPlay;

internal static class PackageCaptureTest
{
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out Native.Rect rect, int size);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(nint dc, int x, int y);

    internal static async Task Run(Application app, string folder)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Directory.CreateDirectory(folder);
        string reportPath = Path.Combine(folder, "package-report.json");
        var report = new Dictionary<string, object>();
        var status = new TextBlock { Margin = new Thickness(30), TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White };
        var source = new Window
        {
            Title = Locale.Text("DualPlay · Capture permission test", "DualPlay · проверка разрешения захвата"), Background = Brushes.DarkSlateBlue, Width = 390, Height = 248,
            Content = status, ShowInTaskbar = true, Topmost = true
        };
        int exitCode = 0;
        try
        {
            var startup = await StartupTask.GetAsync("DualPlayStartup");
            report["startupRegistration"] = startup.State.ToString();
            source.Show();
            source.Activate();
            nint hwnd = new WindowInteropHelper(source).Handle;
            await Task.Delay(350);
            int access = Native.BorderAccess(0);
            report["initialAccess"] = access;
            if (access is 1 or 4)
            {
                status.Text = Locale.Text("Approve borderless capture in the Windows permission prompt.", "Подтвердите разрешение Windows на захват без рамки.");
                access = Native.BorderAccess(1);
                report["requestedAccess"] = access;
                Write();
                for (int attempt = 0; access == 2 && attempt < 160; attempt++)
                {
                    await Task.Delay(400);
                    access = Native.BorderAccess(0);
                }
            }
            report["access"] = access;
            if (access != 3) throw new InvalidOperationException("Windows did not grant borderless access.");

            var displays = new Native.Display[32];
            int count = Native.GetDisplays(displays, displays.Length);
            var active = displays.Take(Math.Max(0, count)).Where(display => display.Active != 0).ToArray();
            if (active.Length != 2) throw new InvalidOperationException("Two active displays are required.");
            var cases = new List<object>();
            var moves = new List<object>();
            report["cases"] = cases;
            report["moves"] = moves;
            foreach (var display in active)
            {
                var other = active.Single(candidate => candidate.Id != display.Id);
                Native.SetWindowPos(hwnd, 0, display.X + display.Width / 4, display.Y + display.Height / 4,
                    Math.Min(display.Width / 2, 1000), Math.Min(display.Height / 2, 700), 0x0014);
                await Task.Delay(550);
                foreach (bool whole in new[] { false, true })
                {
                    Native.Rect edge = new() { Left = display.X, Top = display.Y, Right = display.X + display.Width,
                        Bottom = display.Y + display.Height };
                    if (!whole && DwmGetWindowAttribute(hwnd, 9, out edge, Marshal.SizeOf<Native.Rect>()) != 0)
                        Native.GetWindowRect(hwnd, out edge);
                    Native.StopProjection();
                    var baseline = EdgePixels(edge);
                    var with = await Capture(whole, display, other, hwnd, false);
                    var enabled = EdgePixels(edge);
                    Native.StopProjection();
                    await Task.Delay(180);
                    var without = await Capture(whole, display, other, hwnd, true);
                    var disabled = EdgePixels(edge);
                    int serial = Native.GetProjectionQuality().Session;
                    var transitions = new List<bool>();
                    for (int step = 0; step < 4; step++)
                    {
                        var where = step % 2 == 0 ? other : display;
                        Native.SetWindowPos(hwnd, 0, where.X + where.Width / 4, where.Y + where.Height / 4,
                            800 + step * 30, 550 + step * 25, 0x0014);
                        source.Activate();
                        await Task.Delay(280);
                        transitions.Add(Native.GetProjectionQuality().Session == serial && Native.SessionBorder() == 0);
                    }
                    moves.Add(new { display.Title, whole, unchanged = transitions });
                    Native.StopProjection();
                    int observed = 0;
                    int removed = 0;
                    for (int i = 0; i < enabled.Length; i++)
                    {
                        if (enabled[i] == baseline[i] || !IndicatorColor(enabled[i])) continue;
                        observed++;
                        if (!IndicatorColor(disabled[i])) removed++;
                    }
                    cases.Add(new { display.Title, whole, standard = with, borderless = without, observed, removed });
                    Write();
                    if (with.Frames <= 0 || without.Frames <= 0 || with.Required != 1 || without.Required != 0 ||
                        serial == 0 || transitions.Any(value => !value))
                        throw new InvalidOperationException("Capture or reported border state did not match.");
                }
                var repeated = new List<object>();
                var distinct = new HashSet<int>();
                for (int step = 0; step < 8; step++)
                {
                    bool whole = step % 2 == 0;
                    var observation = await Capture(whole, display, other, hwnd, true);
                    int serial = Native.GetProjectionQuality().Session;
                    var details = Native.CaptureBorderDetails();
                    if (observation.Required != 0 || observation.Frames <= 0 || serial == 0 || !distinct.Add(serial))
                        throw new InvalidOperationException("Borderless capture did not survive a source switch.");
                    repeated.Add(new { serial, whole, observation.Required, observation.Frames,
                        details.Requested, details.SetResult, details.FallbackCause });
                }
                report["switches-" + display.Title] = repeated;
                Native.StopProjection();
                Write();
            }
        }
        catch (Exception ex) { report["failure"] = ex.ToString(); exitCode = 1; }
        finally
        {
            Native.StopProjection();
            source.Close();
            Write();
            app.Shutdown(exitCode);
        }

        void Write() => File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed record Observation(int Required, int Frames);

    private static async Task<Observation> Capture(bool whole, Native.Display source, Native.Display viewer, nint window, bool borderless)
    {
        int result = Native.ProjectConfigured(whole ? 0 : window, whole ? Native.Monitor(source) : 0, 60,
            viewer.X + viewer.Width / 3, viewer.Y + viewer.Height / 3, 380, 240, "", borderless ? 1 : 0);
        if (result != 0) throw new InvalidOperationException($"Capture error 0x{result:X8}.");
        await Task.Delay(650);
        return new(Native.SessionBorder(), Native.ProjectionStats().Displayed);
    }

    private static bool IndicatorColor(uint value)
    {
        if (value == 0xFFFFFFFFu) return false;
        int red = (int)(value & 255), green = (int)(value >> 8 & 255), blue = (int)(value >> 16 & 255);
        return red > 170 && red > blue + 50 && red + 30 >= green;
    }

    private static uint[] EdgePixels(Native.Rect rect)
    {
        var colors = new List<uint>(700);
        nint dc = GetDC(0);
        try
        {
            for (int i = 1; i < 17; i++)
            for (int offset = -5; offset <= 5; offset++)
            {
                int x = rect.Left + (rect.Right - rect.Left) * i / 17;
                int y = rect.Top + (rect.Bottom - rect.Top) * i / 17;
                colors.Add(GetPixel(dc, x, rect.Top + offset));
                colors.Add(GetPixel(dc, x, rect.Bottom - 1 + offset));
                colors.Add(GetPixel(dc, rect.Left + offset, y));
                colors.Add(GetPixel(dc, rect.Right - 1 + offset, y));
            }
        }
        finally { ReleaseDC(0, dc); }
        return colors.ToArray();
    }
}
