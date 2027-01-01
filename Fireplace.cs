using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DualPlay;

internal sealed class Fireplace : IDisposable
{
    private readonly Window window;
    private readonly DispatcherTimer monitor;
    private readonly string path;
    private nint player;
    private bool disposed;
    private string endpoint;
    private int volume;
    private long lastAdvance, retryAt;
    private double lastPosition, resumePosition;
    private int failures;

    internal nint Handle { get; }
    internal TimeSpan Position => TimeSpan.FromSeconds(Math.Max(0, lastPosition));
    internal int Loops { get; private set; }
    internal int BufferedLoops => 0;
    internal bool Loaded { get; private set; }
    internal string? Error { get; private set; }
    internal string Decoder => Read("hwdec-current") ?? "";
    internal string AudioOutput => Read("current-ao") ?? "";

    internal static string MediaFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DualPlay Media");

    internal Fireplace(Native.Display viewer, ViewerBackground variant, string endpoint, int volume)
    {
        this.endpoint = endpoint;
        this.volume = volume;
        string name = variant == ViewerBackground.FireplaceNewYear ? "fireplace-new-year.mp4" : "fireplace.mp4";
        path = Path.Combine(MediaFolder, name);
        if (!File.Exists(path)) path = Path.Combine(AppContext.BaseDirectory, "media", name);
        window = new Window
        {
            Background = Brushes.Black, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, ShowActivated = false, Title = Locale.Text("DualPlay · Fireplace", "DualPlay · Камин"), Topmost = true,
            Focusable = false, WindowStartupLocation = WindowStartupLocation.Manual
        };
        Handle = new WindowInteropHelper(window).EnsureHandle();
        Native.MarkViewerWindow(Handle);
        window.Show();
        Place();
        window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(Place));
        void Place()
        {
            if (!disposed)
                Native.SetWindowPos(Handle, new nint(-1), viewer.X, viewer.Y, viewer.Width, viewer.Height, 0x0010);
        }
        monitor = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        monitor.Tick += Tick;
        Open();
        monitor.Start();
    }

    private void Open()
    {
        try
        {
            if (!File.Exists(path)) throw new IOException(Locale.Text("The video is missing from the DualPlay Media folder.", "Подготовленное видео отсутствует в папке DualPlay Media."));
            player = Mpv.Create();
            if (player == 0) throw new InvalidOperationException(Locale.Text("Could not create the video player.", "Не удалось создать проигрыватель."));
            Option("config", "no");
            if (Environment.GetEnvironmentVariable("DUALPLAY_TEST_MPV_LOG") is { Length: > 0 } logs)
                Option("log-file", Path.Combine(logs, Path.GetFileNameWithoutExtension(path) + ".log"));
            Option("load-scripts", "no");
            Option("autoload-files", "no");
            Option("osc", "no");
            Option("input-default-bindings", "no");
            Option("input-cursor", "no");
            Option("wid", Handle.ToInt64().ToString(CultureInfo.InvariantCulture));
            Option("vo", "gpu");
            Option("gpu-context", "d3d11");
            Option("hwdec", "d3d11va");
            Option("loop-file", "inf");
            Option("keep-open", "yes");
            Option("gapless-audio", "yes");
            Option("demuxer-max-bytes", "32MiB");
            Option("demuxer-max-back-bytes", "8MiB");
            Option("ao", "wasapi");
            Option("audio-fallback-to-null", "yes");
            Option("audio-client-name", "DualPlay Fireplace");
            Option("aid", endpoint.Length == 0 ? "no" : "auto");
            if (endpoint.Length != 0) Option("audio-device", DeviceName(endpoint));
            Option("volume", volume.ToString(CultureInfo.InvariantCulture));
            if (resumePosition > 0) Option("start", resumePosition.ToString("F3", CultureInfo.InvariantCulture));
            Check(Mpv.Initialize(player));
            Command("loadfile", path);
            lastAdvance = Environment.TickCount64;
            lastPosition = resumePosition;
            Error = null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or DllNotFoundException or
            EntryPointNotFoundException or BadImageFormatException)
        {
            Retry(ex.Message);
        }
    }

    private void Tick(object? sender, EventArgs e)
    {
        long now = Environment.TickCount64;
        if (player == 0)
        {
            if (now >= retryAt) Open();
            return;
        }
        if (double.TryParse(Read("time-pos"), NumberStyles.Float, CultureInfo.InvariantCulture, out double position) &&
            Math.Abs(position - lastPosition) > .005)
        {
            if (Loaded && position + 2 < lastPosition) Loops++;
            Loaded = true;
            failures = 0;
            lastAdvance = now;
            lastPosition = position;
            return;
        }
        if (now - lastAdvance > 8000) Retry(Locale.Text("Playback stalled. Reconnecting…", "Воспроизведение остановилось. Повторное подключение…"));
    }

    internal void UpdateAudio(string newEndpoint, int newVolume)
    {
        newVolume = Math.Clamp(newVolume, 0, 100);
        if (endpoint == newEndpoint)
        {
            if (volume != newVolume && player != 0)
                Mpv.Set(player, "volume", newVolume.ToString(CultureInfo.InvariantCulture));
            volume = newVolume;
            return;
        }
        endpoint = newEndpoint;
        volume = newVolume;
        if (player == 0) return;
        Mpv.Set(player, "aid", "no");
        if (endpoint.Length != 0 && Mpv.Set(player, "audio-device", DeviceName(endpoint)) >= 0)
            Mpv.Set(player, "aid", "auto");
    }

    internal void SeekNearEnd()
    {
        if (double.TryParse(Read("duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out double duration))
            Command("seek", Math.Max(0, duration - 2).ToString("F3", CultureInfo.InvariantCulture), "absolute+exact");
    }

    private static string DeviceName(string id) => "wasapi/" + id;
    private string? Read(string key)
    {
        if (player == 0) return null;
        nint result = Mpv.Get(player, key);
        if (result == 0) return null;
        try { return Marshal.PtrToStringUTF8(result); }
        finally { Mpv.Free(result); }
    }

    private void Option(string key, string value) => Check(Mpv.Option(player, key, value));
    private static void Check(int result)
    {
        if (result < 0) throw new InvalidOperationException((Locale.IsRussian ? $"Проигрыватель вернул код {result}." : $"The player returned code {result}."));
    }

    private void Command(params string[] args)
    {
        nint memory = Marshal.AllocHGlobal((args.Length + 1) * IntPtr.Size);
        var strings = new nint[args.Length];
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                strings[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
                Marshal.WriteIntPtr(memory, i * IntPtr.Size, strings[i]);
            }
            Marshal.WriteIntPtr(memory, args.Length * IntPtr.Size, 0);
            Check(Mpv.Command(player, 0, memory));
        }
        finally
        {
            foreach (nint arg in strings) Marshal.FreeCoTaskMem(arg);
            Marshal.FreeHGlobal(memory);
        }
    }

    private void Retry(string reason)
    {
        resumePosition = lastPosition;
        ClosePlayer();
        Error = reason;
        retryAt = Environment.TickCount64 + Math.Min(30, 2 << Math.Min(failures++, 4)) * 1000;
    }

    private void ClosePlayer()
    {
        Loaded = false;
        if (player == 0) return;
        nint handle = player;
        player = 0;
        Mpv.Destroy(handle);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        monitor.Stop();
        monitor.Tick -= Tick;
        ClosePlayer();
        window.Close();
    }

    private static class Mpv
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint CreatePlayer();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int InitializePlayer(nint player);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Release(nint pointer);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int StringOption(nint player,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string key, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint ReadProperty(nint player,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int RunCommand(nint player, ulong id, nint args);

        private sealed record Functions(CreatePlayer Create, InitializePlayer Initialize, Release Destroy,
            Release Free, StringOption Option, StringOption Set, ReadProperty Get, RunCommand Command);
        private static Functions? api;
        private static Functions Api => api ??= Load();
        internal static CreatePlayer Create => Api.Create;
        internal static InitializePlayer Initialize => Api.Initialize;
        internal static Release Destroy => Api.Destroy;
        internal static Release Free => Api.Free;
        internal static StringOption Option => Api.Option;
        internal static StringOption Set => Api.Set;
        internal static ReadProperty Get => Api.Get;
        internal static RunCommand Command => Api.Command;

        private static Functions Load()
        {
            string external = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "mpv.net", "libmpv-2.dll");
            string bundled = Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll");
            if (!NativeLibrary.TryLoad(bundled, out nint library) && !NativeLibrary.TryLoad(external, out library))
                throw new DllNotFoundException(Locale.Text("Video backgrounds require mpv.net.", "Для видеозаставок требуется установленный mpv.net."));
            try
            {
                return new(Bind<CreatePlayer>("mpv_create"), Bind<InitializePlayer>("mpv_initialize"),
                    Bind<Release>("mpv_terminate_destroy"), Bind<Release>("mpv_free"), Bind<StringOption>("mpv_set_option_string"),
                    Bind<StringOption>("mpv_set_property_string"), Bind<ReadProperty>("mpv_get_property_string"),
                    Bind<RunCommand>("mpv_command_async"));
            }
            catch { NativeLibrary.Free(library); throw; }
            T Bind<T>(string name) where T : Delegate =>
                Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
        }
    }
}
