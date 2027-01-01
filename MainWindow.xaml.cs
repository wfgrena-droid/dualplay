using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Path = System.Windows.Shapes.Path;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Windows.ApplicationModel;

namespace DualPlay;

public partial class MainWindow : Window
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly Settings settings;
    private readonly DisplayManager displays;
    private readonly ProjectionManager projection;
    private readonly DispatcherTimer displayEvents = new() { Interval = TimeSpan.FromMilliseconds(850) };
    private readonly DispatcherTimer displayConfirm = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private readonly DisplayRecovery displayRecovery = new();
    private readonly DispatcherTimer metrics = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer savePosition = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer feedbackTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer cursorTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly DispatcherTimer borderTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer modePlacement = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly CursorLimit cursor = new();
    private readonly AudioRouting audioRouting = new();
    private readonly DispatcherTimer audioTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private Task<AudioRouting.Snapshot>? pendingAudio;
    private bool audioRefreshQueued;
    private long nextBackgroundAudioScan;
    private bool automaticAudioWasActive;
    private readonly HashSet<string> autoMuted = [];
    private Native.Audio[] lastAudioItems = [];
    private Native.Audio[] displayedAudioItems = [];
    private string latestAudioStatus = Locale.Text("Audio outputs have not been checked.", "Аудиовыходы ещё не проверены.");
    private readonly Button[] modeButtons;
    private readonly Path[] modeChecks;
    private readonly bool visualTest;
    private readonly Forms.NotifyIcon tray;
    private readonly Forms.ContextMenuStrip trayMenu;
    private readonly Forms.ToolStripMenuItem trayProjection;
    private HotkeySet? hotkeys;
    private HwndSource? windowSource;
    private Native.Audio[] audioDevices = [];
    private bool ready, updating, exiting, projectionSuppressed;
    private bool compact;
    private nint previousFocus, windowMonitor;
    private int previousFocusPid;
    private bool switchingFocus;
    private string? lastLayout;
    private nint powerRegistration;
    private StartupTask? packageStartup;
    private bool packaged;
    private SavedWindow? lastWindow;
    private bool moveOnRestore;
    private bool maximized, maximizePressed;
    private WindowRouting? routing;
    private bool UiVisible => IsVisible && WindowState != WindowState.Minimized;
    private bool PrioritizeGame => settings.GamePriority && settings.ModeSelected && settings.Mode.IsShared();
    private static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");
    [DllImport("user32.dll")] private static extern nint RegisterPowerSettingNotification(nint window, in Guid setting, int flags);
    [DllImport("user32.dll")] private static extern bool UnregisterPowerSettingNotification(nint registration);

    private sealed record AudioChoice(string Application, string Label)
    {
        public override string ToString() => Label;
    }

    internal MainWindow(Settings settings, bool visualTest = false)
    {
        this.settings = settings;
        this.visualTest = visualTest;
        displays = new DisplayManager(settings);
        projection = new ProjectionManager(displays, settings);
        InitializeComponent();
        modeButtons = [OnlyTvButton, OnlyMonitorButton, MonitorWithTvButton, TvWithMonitorButton];
        modeChecks = [OnlyTvButtonCheck, OnlyMonitorButtonCheck, MonitorWithTvButtonCheck, TvWithMonitorButtonCheck];
        AutoDisplay.IsChecked = settings.AutoDisplay;
        DisplayTrace.IsChecked = settings.DisplayTrace;
        StartInTray.IsChecked = settings.StartInTray;
        LanguagePicker.SelectedIndex = settings.Language == "ru" ? 1 : 0;
        TrayOnClose.IsChecked = settings.CloseToTray;
        FpsPicker.SelectedItem = FpsPicker.Items.OfType<ComboBoxItem>().First(item => int.Parse((string)item.Tag, CultureInfo.InvariantCulture) == settings.Fps);
        BackgroundPicker.SelectedIndex = Enum.IsDefined(settings.Background) ? (int)settings.Background : 0;
        FireplaceSound.IsChecked = settings.FireplaceSound;
        FireplaceVolume.Value = settings.FireplaceVolume;
        UpdateFireplaceControls();
        AutoMoveWindows.IsChecked = settings.MoveViewerWindows;
        LimitCursor.IsChecked = settings.LimitCursor;
        ShowBorder.IsChecked = settings.ShowCaptureBorder;
        var menu = trayMenu = DesktopTheme.CreateTrayMenu();
        menu.Items.Add(Locale.Text("Open DualPlay", "Открыть DualPlay"), null, (_, _) => ShowMain());
        menu.Items.Add(new Forms.ToolStripSeparator());
        var trayModes = new Dictionary<Mode, Forms.ToolStripMenuItem>();
        foreach (var (mode, label) in new[] { (Mode.Monitor, Locale.Text("Monitor only", "Только монитор")), (Mode.Tv, Locale.Text("TV only", "Только телевизор")),
            (Mode.MonitorWithTv, Locale.Text("Play on monitor", "Игра на мониторе")), (Mode.TvWithMonitor, Locale.Text("Play on TV", "Игра на телевизоре")) })
        {
            var item = new Forms.ToolStripMenuItem(label, null, (_, _) => ApplyMode(mode));
            trayModes.Add(mode, item);
            menu.Items.Add(item);
        }
        var traySwap = new Forms.ToolStripMenuItem(Locale.Text("Switch primary display", "Сменить основной дисплей"), null, (_, _) => SwitchPrimary());
        menu.Items.Add(traySwap);
        menu.Items.Add(new Forms.ToolStripSeparator());
        trayProjection = new Forms.ToolStripMenuItem(Locale.Text("Start sharing", "Начать трансляцию"), null, (_, _) => ToggleProjection());
        menu.Items.Add(trayProjection);
        var trayStop = new Forms.ToolStripMenuItem(Locale.Text("Emergency stop", "Аварийная остановка"), null, (_, _) => EmergencyStop());
        menu.Items.Add(trayStop);
        menu.Items.Add(Locale.Text("Exit", "Выйти"), null, (_, _) => Exit());
        tray = new Forms.NotifyIcon { Icon = IconForTray(), Text = "DualPlay", ContextMenuStrip = menu, Visible = !visualTest };
        Drawing.Point trayAnchor = default;
        menu.Opened += (_, _) =>
        {
            PlaceTrayMenu(menu, trayAnchor);
            menu.BeginInvoke(new Action(() => { if (menu.Visible) PlaceTrayMenu(menu, trayAnchor); }));
        };
        tray.DoubleClick += (_, _) => ShowMain();
        menu.Opening += (_, _) =>
        {
            trayAnchor = Forms.Cursor.Position;
            foreach (var (mode, item) in trayModes)
            {
                item.Checked = displays.IsApplied(mode);
                item.ShortcutKeyDisplayString = RegisteredShortcut((int)mode);
            }
            traySwap.ShortcutKeyDisplayString = RegisteredShortcut(HotkeySet.SwitchDisplay);
            trayProjection.ShortcutKeyDisplayString = RegisteredShortcut(5);
            trayStop.ShortcutKeyDisplayString = RegisteredShortcut(6);
        };
        SourceInitialized += InitializeNative;
        Loaded += LoadedWindow;
        Closing += ClosingWindow;
        Closed += (_, _) => ShutdownResources();
        StateChanged += (_, _) => OnWindowState();
        IsVisibleChanged += (_, _) => UpdateAudioTimer();
        SizeChanged += (_, _) => UpdateDensity();
        SizeChanged += (_, _) => QueuePlacementSave();
        LocationChanged += (_, _) =>
        {
            QueuePlacementSave();
            if (!ready || exiting || windowSource is null) return;
            nint screen = Native.MonitorFromWindow(windowSource.Handle, 2);
            if (screen == windowMonitor) return;
            windowMonitor = screen;
            QueueDisplayCheck(Locale.Text("Window moved to another display.", "Окно переместилось на другой дисплей."));
        };
        SystemEvents.DisplaySettingsChanged += SystemDisplaysChanged;
        savePosition.Tick += (_, _) => { savePosition.Stop(); SaveWindowPlacement(); };
        feedbackTimer.Tick += (_, _) => { feedbackTimer.Stop(); Feedback.Visibility = Visibility.Collapsed; };
        displayEvents.Tick += (_, _) =>
        {
            displayEvents.Stop();
            WindowPlacementStore.EnsureAccessible(windowSource?.Handle ?? 0);
            RefreshDisplays(fromEvent: true);
            displayConfirm.Start();
        };
        displayConfirm.Tick += (_, _) =>
        {
            displayConfirm.Stop();
            RefreshDisplays(fromEvent: true);
        };
        metrics.Tick += (_, _) => UpdateProjection();
        Tabs.SelectionChanged += (_, e) =>
        {
            if (e.Source != Tabs || !ready) return;
            if (Tabs.SelectedItem == SettingsTab) UpdateProjection();
            if (Tabs.SelectedItem == AudioTab) { RenderAudio(lastAudioItems); PollAudio(force: true); }
            else
            {
                if (Tabs.SelectedItem == HomeTab) UpdateHomeAudio(lastAudioItems);
                UpdateAudioTimer();
            }
        };
        audioTimer.Tick += (_, _) => PollAudio();
        cursorTimer.Tick += (_, _) => RefreshCursor();
        borderTimer.Tick += (_, _) => ReadBorderAccess();
        modePlacement.Tick += (_, _) =>
        {
            modePlacement.Stop();
            if (!exiting && settings.ModeSelected)
            {
                displays.Refresh();
                MoveDualPlayToPrimary(settings.Mode);
            }
        };
    }

    private static void PlaceTrayMenu(Forms.ContextMenuStrip menu, Drawing.Point anchor)
    {
        // WinForms and the shell give physical screen coordinates in a per-monitor-aware process.
        var area = Forms.Screen.FromPoint(anchor).WorkingArea;
        int left = anchor.X + menu.Width <= area.Right ? anchor.X : anchor.X - menu.Width;
        int top = anchor.Y + menu.Height <= area.Bottom ? anchor.Y : anchor.Y - menu.Height;
        menu.Location = new Drawing.Point(
            Math.Clamp(left, area.Left, Math.Max(area.Left, area.Right - menu.Width)),
            Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - menu.Height)));
    }

    private void UpdateDensity()
    {
        bool useCompact = ActualHeight < 728;
        if (compact == useCompact) return;
        compact = useCompact;
        Resources["DisplayCardPadding"] = new Thickness(13, compact ? 4 : 7, 13, compact ? 4 : 7);
        Resources["DisplayIconPadding"] = new Thickness(16, compact ? 3 : 6, 16, compact ? 3 : 6);
        Resources["HomeTilePadding"] = new Thickness(12, compact ? 5 : 8, 12, compact ? 5 : 8);
    }

    private static Drawing.Icon IconForTray()
    {
        try { return Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? Drawing.SystemIcons.Application; }
        catch (ArgumentException) { return Drawing.SystemIcons.Application; }
    }

    private void LoadedWindow(object sender, RoutedEventArgs e) => InitializeSession();

    internal void StartHidden()
    {
        new WindowInteropHelper(this).EnsureHandle();
        InitializeSession();
    }

    private void InitializeSession()
    {
        if (ready) return;
        ready = true;
        RefreshDisplays();
        RefreshSources();
        UpdateHomeAudio(lastAudioItems);
        RefreshAudio();
        ReadBorderAccess();
        if (!visualTest && settings.ModeSelected && displays.CanApply(settings.Mode))
            ApplyMode(settings.Mode, saveChoice: false);
        UpdateProjection();
        if (!visualTest)
        {
            _ = ReadAutostart();
            if (IsVisible && lastWindow?.Maximized == true) SystemCommands.MaximizeWindow(this);
            WindowPlacementStore.EnsureAccessible(windowSource?.Handle ?? 0);
            if (settings.AutoDisplay) QueueDisplayCheck(Locale.Text("DualPlay startup", "Запуск DualPlay"));
        }
    }

    private void InitializeNative(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        DesktopTheme.ApplyFrame(handle);
        RefreshHotkeyRows();
        windowSource = HwndSource.FromHwnd(handle);
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 46,
            ResizeBorderThickness = new Thickness(7),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
        windowSource.AddHook(WindowMessage);
        if (visualTest) return;
        lastWindow = WindowPlacementStore.Load();
        WindowPlacementStore.Restore(handle, lastWindow);
        hotkeys = new HotkeySet(DispatchHotkey, TraceHotkey);
        routing = new WindowRouting(Dispatcher, OnOtherWindow);
        Native.WatchAudio(handle);
        powerRegistration = RegisterPowerSettingNotification(handle, ConsoleDisplayState, 0);
        HotkeyHint.Text = HotkeyStatus(hotkeys.Register(settings.Hotkeys, keepAvailable: true));
        RefreshHotkeyRows();
    }

    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int maxHit = 9;
        if (message == 0x0024 && WindowPlacementStore.SetMaximizedBounds(hwnd, lParam, MinWidth, MinHeight))
        {
            handled = true;
            return 0;
        }
        if (ready && message == 0x0084 && IsOverMaximize(lParam))
        {
            handled = true;
            return maxHit;
        }
        if (message == 0x00A0) // WM_NCMOUSEMOVE: keep default non-client processing for Windows Snap.
            MaximizeButton.Tag = wParam == maxHit ? maximizePressed ? "Pressed" : "Hover" : null;
        if (message is 0x02A2 or 0x0200 or 0x001F)
        {
            maximizePressed = false;
            MaximizeButton.Tag = null;
        }
        if (message == 0x00A1 && wParam == maxHit)
        {
            maximizePressed = true;
            MaximizeButton.Tag = "Pressed";
            handled = true;
        }
        if (message == 0x00A2 && maximizePressed)
        {
            maximizePressed = false;
            MaximizeButton.Tag = null;
            if (IsOverMaximize(lParam)) ToggleMaximize();
            handled = true;
        }
        if (!ready || exiting) return 0;
        if (message == 0x8000 + 40)
        {
            PollAudio(force: true);
            QueueDisplayCheck(Locale.Text("Audio output changed", "Изменение аудиовыхода"));
            return 0;
        }
        if (message == 0x0218 && wParam == 0x8013 && lParam != 0 &&
            Marshal.PtrToStructure<Guid>(lParam) == ConsoleDisplayState && Marshal.ReadInt32(lParam, 16) >= 4)
        {
            string powerSignal = Marshal.ReadInt32(lParam, 20) switch
            {
                0 => Locale.Text("Windows reported that the session displays turned off.", "Windows сообщил о выключении дисплеев сеанса."),
                1 => Locale.Text("Windows reported that the session displays turned on.", "Windows сообщил о включении дисплеев сеанса."),
                2 => Locale.Text("Windows reported that the session displays dimmed.", "Windows сообщил о затемнении дисплеев сеанса."),
                _ => Locale.Text("Windows reported a change in session display power.", "Windows сообщил об изменении питания дисплеев сеанса.")
            };
            QueueDisplayCheck(powerSignal);
        }
        if (message == 0x001A && wParam == 47)
            QueueDisplayCheck(Locale.Text("Windows changed the display work area.", "Windows изменила рабочую область дисплея."));
        if (message == 0x001A && wParam == 20)
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                if (!exiting && !projectionSuppressed && settings.ModeSelected) projection.Synchronize();
            });
        if (message == 0x007E || message == 0x0219)
            QueueDisplayCheck($"Windows 0x{message:X4}, 0x{wParam:X}");
        return 0;
    }

    private void DispatchHotkey(int action)
    {
        if (!ready || exiting)
        {
            TraceHotkey((Locale.IsRussian ? $"Действие {action} пропущено: окно ещё запускается или завершается." : $"Action {action} skipped while the window is starting or closing."));
            return;
        }
        switch (action)
        {
            case >= 0 and <= 3: ApplyMode((Mode)action); break;
            case 4: ToggleFocus(); break;
            case 5: ToggleProjection(); break;
            case 6: EmergencyStop(); break;
            case HotkeySet.SwitchDisplay: SwitchPrimary(); break;
        }
    }

    private bool IsOverMaximize(nint pointer)
    {
        var physical = new Point(unchecked((short)pointer.ToInt64()), unchecked((short)(pointer.ToInt64() >> 16)));
        Point local = MaximizeButton.PointFromScreen(physical);
        return new Rect(MaximizeButton.RenderSize).Contains(local);
    }

    private void MinimizeCaptionClick(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void MaximizeCaptionClick(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void CloseCaptionClick(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void ToggleMaximize()
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void OnWindowState()
    {
        if (WindowState != WindowState.Minimized) maximized = WindowState == WindowState.Maximized;
        string title = maximized ? Locale.Text("Restore", "Восстановить") : Locale.Text("Maximize", "Развернуть");
        MaximizeButton.ToolTip = title;
        System.Windows.Automation.AutomationProperties.SetName(MaximizeButton, title);
        MaximizeGlyph.Data = Geometry.Parse(maximized ? "M 5,4 V 2 H 13 V 10 H 11 M 2,5 H 10 V 13 H 2 Z" : "M 2,2 H 13 V 13 H 2 Z");
        QueuePlacementSave();
        if (moveOnRestore && UiVisible)
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => MoveDualPlayToPrimary(settings.Mode));
        UpdateAudioTimer();
    }

    private void QueuePlacementSave()
    {
        if (!ready || visualTest || exiting) return;
        savePosition.Stop();
        savePosition.Start();
    }

    private void SaveWindowPlacement()
    {
        if (visualTest) return;
        lastWindow = WindowPlacementStore.Observe(windowSource?.Handle ?? 0) ?? lastWindow;
        if (lastWindow is { } saved) WindowPlacementStore.Save(saved with { Maximized = maximized });
    }

    private void SystemDisplaysChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => QueueDisplayCheck(Locale.Text("Windows changed the display settings.", "Windows изменила параметры дисплеев.")));

    private void QueueDisplayCheck(string reason)
    {
        if (!ready || exiting) return;
        TraceDisplay(reason);
        displayEvents.Start();
    }

    private void TraceDisplay(string message)
    {
        if (visualTest || !settings.DisplayTrace) return;
        WriteDiagnostic("display-events.log", message);
    }

    private void TraceHotkey(string message) => WriteDiagnostic("hotkeys.log", message);

    private static void WriteDiagnostic(string name, string message)
    {
        try
        {
            string directory = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DualPlay");
            Directory.CreateDirectory(directory);
            string log = System.IO.Path.Combine(directory, name);
            if (new FileInfo(log) is { Exists: true, Length: > 1_000_000 })
                File.Move(log, log + ".previous", overwrite: true);
            File.AppendAllText(log, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void SwitchPrimary()
    {
        TraceHotkey((Locale.IsRussian ? $"Начало смены основного дисплея. Видимо={IsVisible}, состояние={WindowState}, захват={projection.Requested}." : $"Switching primary display. Visible={IsVisible}, state={WindowState}, capture={projection.Requested}."));
        int read = displays.Refresh();
        if (read != 0 || displays.Main is not { } main)
        {
            TraceHotkey((Locale.IsRussian ? $"Смена отклонена: основной дисплей неизвестен, результат CCD={read}." : $"Switch rejected: primary display unknown; CCD result={read}."));
            Say(Locale.Text("Windows did not identify a primary display.", "Windows не сообщила, какой дисплей основной."));
            return;
        }
        bool toTv = main.Id != settings.Tv;
        var target = displays.ById(toTv ? settings.Tv : settings.Monitor);
        if (target is not { Available: not 0 })
        {
            TraceHotkey((Locale.IsRussian ? $"Смена отклонена: второй дисплей отсутствует в списке доступных CCD; основной {main.Title}." : $"Switch rejected: secondary display missing from CCD paths; primary {main.Title}."));
            Say(Locale.Text("The other display is unavailable.", "Другой дисплей недоступен."));
            return;
        }
        int status = ApplyMode(target.Value.Active != 0
            ? toTv ? Mode.TvWithMonitor : Mode.MonitorWithTv
            : toTv ? Mode.Tv : Mode.Monitor);
        TraceHotkey((Locale.IsRussian ? $"Смена {main.Title} → {target.Value.Title}, результат Windows={status}; активный основной {displays.Main?.Title}." : $"Switch {main.Title} → {target.Value.Title}, Windows result={status}; active primary {displays.Main?.Title}."));
    }

    private void RefreshDisplays(bool fromEvent = false)
    {
        int error = displays.Refresh();
        if (error != 0)
        {
            Say((Locale.IsRussian ? $"Windows не вернула список дисплеев ({-error})." : $"Windows could not list the displays ({-error})."));
            return;
        }
        if (displays.AssignDefaults()) Persist();
        string layout = string.Join("|", displays.Displays.OrderBy(d => d.Id, StringComparer.OrdinalIgnoreCase).Select(d =>
            $"{d.Id}/{d.Available}/{d.Active}/{d.Primary}/{d.X}/{d.Y}/{d.Width}/{d.Height}/{d.Hz:R}"));
        bool topologyChanged = lastLayout != layout;
        lastLayout = layout;
        if (fromEvent)
        {
            bool blocked = ForegroundUsesFullScreen();
            if (settings.DisplayTrace)
            {
                var endpointBuffer = new Native.Audio[64];
                int count = Native.GetAudioDevices(endpointBuffer, endpointBuffer.Length);
                var outputs = endpointBuffer.Take(Math.Max(0, count)).Select(item => $"{item.Title}=0x{item.Active:X}");
                TraceDisplay((Locale.IsRussian ? $"CCD {layout}; основной {displays.Main?.Title}; аудиовыходы [{string.Join(", ", outputs)}]; полноэкранное окно {blocked}" : $"CCD {layout}; primary {displays.Main?.Title}; audio outputs [{string.Join(", ", outputs)}]; fullscreen window {blocked}"));
            }
            if (!visualTest && settings.AutoDisplay && settings.ModeSelected &&
                settings.Tv.Length != 0 && settings.Monitor.Length != 0 &&
                displayRecovery.Observe(settings.Mode, settings.Tv, settings.Monitor, displays.Main?.Id,
                    displays.ById(settings.Tv) is { Available: not 0 }, displays.ById(settings.Monitor) is { Available: not 0 },
                    displays.Displays.Count(display => display.Active != 0) >= 2, !blocked, Environment.TickCount64) is { } recovery)
            {
                TraceDisplay((Locale.IsRussian ? $"Автовосстановление {recovery}. Запрос топологии." : $"Automatic recovery for {recovery}. Requesting display layout."));
                int status = displays.Apply(recovery);
                TraceDisplay((Locale.IsRussian ? $"Автовосстановление {recovery}. Результат Windows {status}." : $"Automatic recovery for {recovery}. Windows result: {status}."));
                if (status == 0)
                    WindowPlacementStore.EnsureAccessible(windowSource?.Handle ?? 0);
                topologyChanged |= status == 0;
            }
        }
        if (UiVisible) RenderDisplays();
        if (fromEvent && !topologyChanged) return;
        if (!settings.ModeSelected || !settings.Mode.IsShared() || projectionSuppressed) return;
        if (!displays.CanApply(settings.Mode))
        {
            routing?.Unpark(displays.Main);
            cursor.Release();
            projection.Suspend();
            RestoreMute();
            Say(Locale.Text("One display is unavailable. Sharing is paused.", "Один из дисплеев недоступен. Трансляция приостановлена."));
        }
        else
        {
            if (displays.Viewer is null)
            {
                routing?.Unpark(displays.Main);
                cursor.Release();
            }
            projection.Synchronize();
        }
        PollAudio(force: true);
        RefreshCursor();
        UpdateProjection();
    }

    private bool ForegroundUsesFullScreen()
    {
        nint foreground = Native.GetForegroundWindow();
        if (!WindowRouting.Eligible(foreground) || !Native.GetWindowRect(foreground, out var rect) ||
            displays.Main is not { } main) return false;
        return rect.Left <= main.X && rect.Top <= main.Y && rect.Right >= main.X + main.Width &&
            rect.Bottom >= main.Y + main.Height;
    }

    private void RenderDisplays()
    {
        updating = true;
        MonitorPicker.ItemsSource = TvPicker.ItemsSource = displays.Displays;
        MonitorPicker.SelectedItem = displays.ById(settings.Monitor);
        TvPicker.SelectedItem = displays.ById(settings.Tv);
        updating = false;
        Mode? currentMode = null;
        foreach (var mode in Enum.GetValues<Mode>())
            if (displays.IsApplied(mode)) { currentMode = mode; break; }
        ModeLine.Text = currentMode?.Label() ?? (displays.Main is null ? Locale.Text("Displays unavailable", "Дисплеи недоступны") : Locale.Text("Current Windows display layout", "Текущая конфигурация Windows"));
        string viewerId = currentMode is { } actual && actual.IsShared() ? displays.Roles(actual).Viewer : "";
        Describe(settings.Monitor, Locale.Text("Monitor", "Монитор"), viewerId, MonitorTitle, MonitorDetails, MonitorRole, MonitorGlyph);
        Describe(settings.Tv, Locale.Text("TV", "Телевизор"), viewerId, TvTitle, TvDetails, TvRole, TvGlyph);
        SwapRolesButton.IsEnabled = displays.CanApply(Mode.MonitorWithTv) &&
            (displays.IsApplied(Mode.MonitorWithTv) || displays.IsApplied(Mode.TvWithMonitor));
        for (int i = 0; i < modeButtons.Length; i++)
        {
            var button = modeButtons[i];
            var mode = Enum.Parse<Mode>((string)button.Tag);
            bool active = displays.IsApplied(mode);
            button.IsEnabled = displays.CanApply(mode);
            button.Style = (Style)FindResource(active ? "ActiveModeButton" : "ModeButton");
            modeChecks[i].Visibility = active ? Visibility.Visible : Visibility.Hidden;
            System.Windows.Automation.AutomationProperties.SetItemStatus(button, active ? Locale.Text("Active mode", "Активный режим") : "");
        }
    }

    private void Describe(string id, string fallback, string viewerId, TextBlock title, TextBlock detail, TextBlock role, Path glyph)
    {
        var resolved = displays.ById(id);
        title.Text = resolved?.Title ?? fallback;
        detail.Text = resolved is { Active: not 0 } display
            ? (Locale.IsRussian ? $"{display.Width} × {display.Height} · {Math.Round(display.Hz)} Гц" : $"{display.Width} × {display.Height} · {Math.Round(display.Hz)} Hz")
            : resolved.HasValue ? Locale.Text("Available in Windows", "Доступен в Windows") : id.Length > 0 ? Locale.Text("No signal in Windows", "Нет сигнала в Windows") : Locale.Text("Assign in Settings", "Назначьте в настройках");
        bool primary = resolved is { Active: not 0, Primary: not 0 };
        bool viewer = viewerId.Length > 0 && viewerId == id && resolved is { Active: not 0, Primary: 0 };
        role.Text = primary ? Locale.Text("Primary display", "Основной экран") : viewer ? Locale.Text("Viewer display", "Экран зрителя") : resolved is { Active: not 0 }
            ? Locale.Text("Secondary display", "Дополнительный экран") : id.Length > 0 ? Locale.Text("Off", "Отключён") : " ";
        role.Foreground = (Brush)FindResource(primary ? "Accent" : "Muted");
        glyph.Stroke = role.Foreground;
    }

    private void SwapRolesClick(object sender, RoutedEventArgs e) =>
        ApplyMode(displays.IsApplied(Mode.MonitorWithTv) ? Mode.TvWithMonitor : Mode.MonitorWithTv);

    private void OpenSettingsClick(object sender, RoutedEventArgs e) => Tabs.SelectedItem = SettingsTab;
    private void OpenAudioClick(object sender, RoutedEventArgs e) => Tabs.SelectedItem = AudioTab;

    private void RoleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updating || ((ComboBox)sender).SelectedItem is not Native.Display display) return;
        var picker = (ComboBox)sender;
        if (picker == MonitorPicker)
        {
            if (settings.Tv == display.Id) settings.Tv = settings.Monitor;
            settings.Monitor = display.Id;
        }
        else
        {
            if (settings.Monitor == display.Id) settings.Monitor = settings.Tv;
            settings.Tv = display.Id;
        }
        projection.EmergencyStop();
        routing?.Unpark(displays.Main);
        cursor.Release();
        projectionSuppressed = true;
        settings.ModeSelected = false;
        Persist();
        RenderDisplays();
        UpdateProjection();
        Say(Locale.Text("Display roles saved. Choose a display mode.", "Роли сохранены. Выберите режим работы."));
    }

    private void ModeClick(object sender, RoutedEventArgs e) => ApplyMode(Enum.Parse<Mode>((string)((Button)sender).Tag));

    private int ApplyMode(Mode mode, bool saveChoice = true)
    {
        if (exiting) return 1223;
        if (!displays.CanApply(mode))
        {
            Say(Locale.Text("Assign the available displays in Settings.", "Назначьте доступные дисплеи в настройках."));
            return 1168;
        }
        lastWindow = WindowPlacementStore.Observe(windowSource?.Handle ?? 0) ?? lastWindow;
        displayRecovery.Reset();
        projection.Suspend();
        routing?.Unpark(displays.Main);
        cursor.Release();
        RestoreMute();
        TraceDisplay((Locale.IsRussian ? $"Ручной выбор {mode}. Запрос топологии." : $"Manual mode {mode}. Requesting display layout."));
        int result = displays.IsApplied(mode) ? 0 : displays.Apply(mode);
        TraceDisplay((Locale.IsRussian ? $"Ручной выбор {mode}. Результат Windows {result}." : $"Manual mode {mode}. Windows result: {result}."));
        WindowPlacementStore.EnsureAccessible(windowSource?.Handle ?? 0);
        if (result != 0)
        {
            if (!projectionSuppressed && settings.ModeSelected) projection.Synchronize();
            RenderDisplays();
            UpdateProjection();
            Say(result == 50
                ? Locale.Text("Windows rejected the saved display mode. Enable the required displays in Windows Settings and try again.", "Windows не приняла сохранённый видеорежим. Включите нужные экраны в настройках Windows и повторите.")
                : (Locale.IsRussian ? $"Не удалось переключить экраны. Проверьте подключение и повторите (код Windows {result})." : $"Could not switch displays. Check the connection and try again (Windows code {result})."));
            return result;
        }
        bool modeChanged = settings.Mode != mode;
        settings.Mode = mode;
        settings.ModeSelected = true;
        projectionSuppressed = false;
        MoveDualPlayToPrimary(mode);
        modePlacement.Stop();
        modePlacement.Start();
        if (!mode.IsShared()) projection.SetRequested(false);
        else projection.Synchronize();
        if (saveChoice) Persist();
        if (modeChanged) RefreshAudio();
        else ApplyAudio();
        RenderDisplays();
        RefreshCursor();
        UpdateProjection();
        return 0;
    }

    private void MoveDualPlayToPrimary(Mode mode)
    {
        if (displays.Main is not { } primary || displays.Roles(mode).Main != primary.Id ||
            windowSource is not { } source) return;
        if (!UiVisible)
        {
            moveOnRestore = true;
            return;
        }
        moveOnRestore = false;
        if (Native.MonitorFromWindow(source.Handle, 2) == Native.Monitor(primary))
        {
            WindowPlacementStore.EnsureAccessible(source.Handle);
            return;
        }
        bool restoreMax = WindowState == WindowState.Maximized;
        if (restoreMax) WindowState = WindowState.Normal;
        WindowPlacementStore.MoveTo(source.Handle, primary, lastWindow);
        if (restoreMax) WindowState = WindowState.Maximized;
    }

    private void SourceDropDown(object sender, EventArgs e) => RefreshSources();
    private void RefreshSourcesClick(object sender, RoutedEventArgs e) => RefreshSources();

    private void RefreshSources()
    {
        var saved = projection.Source;
        var windows = visualTest
            ? new List<WindowSource> { new(0, 0, Locale.Text("Firefox · Browser window", "Firefox · окно браузера"), SourceKind.Window), new(0, 0, Locale.Text("Game · Main window", "Игра · основное окно"), SourceKind.Window) }
            : Native.Windows().ToList();
        if (saved.Kind == SourceKind.Window && saved.IsSameWindow && windows.All(window => window.Handle != saved.Handle))
            windows.Add(saved);
        var choices = new[] {WindowSource.Black}.Concat(windows).Append(WindowSource.Monitor).Append(WindowSource.Mirror).ToArray();
        updating = true;
        Sources.ItemsSource = choices;
        Sources.SelectedItem = choices.FirstOrDefault(source => source.Kind == saved.Kind &&
            source.Handle == saved.Handle && source.Pid == saved.Pid) ?? WindowSource.Black;
        updating = false;
    }

    private void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updating || Sources.SelectedItem is not WindowSource source) return;
        routing?.Unpark(displays.Main);
        if (projection.Requested && source.Kind == SourceKind.Black)
            projection.SetRequested(false);
        if (projection.Requested && source.IsDisplay && projection.Source != source)
        {
            projection.SetRequested(false);
            Say(Locale.Text("Select Start sharing to allow capture of the whole display.", "Нажмите «Начать трансляцию», чтобы разрешить захват всего экрана."));
        }
        projection.SetSource(source);
        UpdateHomeAudio(lastAudioItems);
        ApplyAudio();
        UpdateProjection();
    }

    private WindowSource? displayAudioWindow;

    private WindowSource? RememberDisplayAudioWindow()
    {
        if (displays.Main is not { } main) return null;
        nint foreground = Native.GetForegroundWindow();
        nint previous = routing?.LastApplication ?? 0;
        foreach (nint hwnd in new[] { foreground, previous })
        {
            if (WindowRouting.Eligible(hwnd) && Native.MonitorFromWindow(hwnd, 0) == Native.Monitor(main) &&
                Native.GetWindowThreadProcessId(hwnd, out int pid) != 0)
                return new WindowSource(hwnd, pid, Native.ProcessName(pid), SourceKind.Window);
        }
        return null;
    }

    private void ToggleProjectionClick(object sender, RoutedEventArgs e) => ToggleProjection();

    private void ToggleProjection()
    {
        if (projection.Requested)
        {
            routing?.Unpark(displays.Main);
            projection.SetRequested(false);
            RestoreMute();
            Say(Locale.Text("Sharing stopped.", "Трансляция остановлена."));
        }
        else
        {
            if (!settings.ModeSelected || !settings.Mode.IsShared())
            {
                Say(Locale.Text("Choose a shared mode with a viewer display.", "Выберите совместный режим с экраном зрителя."));
                return;
            }
            if (displays.Viewer is null)
            {
                Say(Locale.Text("The viewer display is unavailable.", "Экран зрителя недоступен."));
                return;
            }
            if (projection.Source.Kind == SourceKind.Window && !projection.Source.IsSameWindow)
            {
                projection.SetSource(WindowSource.Black);
                RefreshSources();
                Say(Locale.Text("The selected window is no longer available. Choose another source.", "Выбранное окно больше недоступно. Выберите источник заново."));
                return;
            }
            projectionSuppressed = false;
            if (projection.Source.Kind != SourceKind.Black && !settings.ShowCaptureBorder &&
                !settings.BorderAccessRequested && Native.BorderAccess(0) == 1)
                RequestBorderAccess();
            displayAudioWindow = projection.Source.IsDisplay ? RememberDisplayAudioWindow() : null;
            projection.SetRequested(projection.Source.Kind != SourceKind.Black);
            ApplyAudio();
            if (projection.Source.Kind == SourceKind.Black) Say(Locale.Text("No sharing source selected.", "Источник трансляции не выбран."));
        }
        PollAudio(force: true);
        RefreshCursor();
        UpdateProjection();
    }

    private void UpdateProjection()
    {
        bool wasRequested = projection.Requested;
        projection.UpdateStats();
        if (Tabs.SelectedItem == SettingsTab)
        {
            BackgroundStatus.Text = projection.FireplaceStatus;
            RenderBorderAccess(Native.BorderAccess(0));
        }
        if (wasRequested && !projection.Requested)
        {
            routing?.Unpark(displays.Main);
            RestoreMute();
            if (UiVisible) RefreshSources();
            PollAudio(force: true);
            Say(Locale.Text("The source closed. The projector returned to the background.", "Источник закрылся. Проектор вернулся к фону."));
        }
        string projectionLabel = projection.Requested ? Locale.Text("Stop sharing", "Остановить трансляцию") : Locale.Text("Start sharing", "Начать трансляцию");
        if (trayProjection.Text != projectionLabel) trayProjection.Text = projectionLabel;
        if ((projection.Requested || projection.NeedsStatusTick) && displays.Viewer is not null) metrics.Start();
        else metrics.Stop();
        ProjectionButton.Content = projectionLabel;
        ParkButton.IsEnabled = projection.Requested && projection.Source.IsSameWindow && displays.Viewer is not null;
        ParkButton.Content = routing?.IsParked == true ? Locale.Text("Restore window", "Вернуть окно") : Locale.Text("Park window", "Убрать окно");
        if (!UiVisible) return;
        var stats = projection.Stats;
        string state = stats.State switch
        {
            1 => Locale.Text("Viewer background", "Фон экрана зрителя"),
            2 when stats.Displayed > 0 => Locale.Text("Sharing", "Трансляция идёт"),
            2 => Locale.Text("Waiting for the first frame", "Ожидание первого кадра"),
            3 => Locale.Text("Source closed", "Источник закрыт"),
            4 => (Locale.IsRussian ? $"Ошибка графики 0x{stats.Error:X8}" : $"Graphics error 0x{stats.Error:X8}"),
            5 => Locale.Text("Source minimized", "Источник свёрнут"),
            _ when projection.Requested => Locale.Text("Waiting for the viewer display", "Ожидание экрана зрителя"),
            _ => Locale.Text("Projector off", "Проектор выключен")
        };
        if (projection.LastError != 0 && !projectionSuppressed) state = (Locale.IsRussian ? $"Захват не запущен (0x{projection.LastError:X8})" : $"Capture could not start (0x{projection.LastError:X8})");
        if (CaptureLine.Text != state) CaptureLine.Text = state;
        CaptureLine.Foreground = (Brush)FindResource(projection.LastError != 0 || stats.State == 4 ? "Attention" :
            stats.State == 2 && stats.Displayed > 0 ? "Success" : "Muted");
        SourceHint.Text = projection.Source.Kind switch
        {
            SourceKind.Black => Locale.Text("Choose a browser, game, or other app window.", "Выберите окно браузера, игры или другого приложения."),
            SourceKind.Monitor or SourceKind.Mirror => Locale.Text("The viewer will see the entire desktop after you start sharing.", "Зритель увидит весь рабочий стол. Захват начнётся после нажатия кнопки."),
            _ => Locale.Text("The viewer sees only the selected window.", "Зритель видит только выбранное окно.")
        };
        SourceHint.Foreground = (Brush)FindResource(projection.Source.IsDisplay ? "Attention" : "Muted");
    }

    private void FocusClick(object sender, RoutedEventArgs e) => ToggleFocus();
    private async void ToggleFocus()
    {
        if (switchingFocus || routing is null) return;
        var source = projection.Source;
        if (!source.IsSameWindow)
        {
            Say(Locale.Text("Choose an app window to switch focus.", "Для переключения фокуса выберите окно приложения."));
            return;
        }

        switchingFocus = true;
        try
        {
            nint foreground = Native.GetForegroundWindow();
            bool returningToGame = foreground == source.Handle && !routing.IsParked;
            TraceHotkey((Locale.IsRussian ? $"Фокус source=0x{source.Handle:X} foreground=0x{foreground:X} parked={routing.IsParked} return={returningToGame}." : $"Focus source=0x{source.Handle:X} foreground=0x{foreground:X} parked={routing.IsParked} return={returningToGame}."));
            if (returningToGame)
            {
                if (!Native.IsWindowVisible(previousFocus) ||
                    Native.GetWindowThreadProcessId(previousFocus, out int pid) == 0 || pid != previousFocusPid)
                {
                    if (projection.Requested && displays.Viewer is { } availableViewer)
                        routing.Park(source, availableViewer);
                    Say(Locale.Text("The game window is unavailable. You can switch focus manually.", "Окно игры недоступно. Фокус можно выбрать вручную."));
                    return;
                }
                nint game = previousFocus;
                bool focused = Native.SetForegroundWindow(game);
                if (projection.Requested && displays.Viewer is { } viewer)
                    routing.Park(source, viewer);
                if (!focused) focused = Native.SetForegroundWindow(game);
                TraceHotkey((Locale.IsRussian ? $"Возврат к игре target=0x{game:X} focus={focused} parked={routing.IsParked}." : $"Return to game target=0x{game:X} focus={focused} parked={routing.IsParked}."));
                Say(focused ? Locale.Text("Focus returned to the game.", "Возвращён фокус игры.") : Locale.Text("Windows deferred returning focus to the game.", "Windows отложила возврат фокуса игры."));
                return;
            }

            nint previous = foreground;
            if (Native.GetWindowThreadProcessId(previous, out int foregroundPid) == 0 || foregroundPid == Environment.ProcessId)
                previous = routing.LastApplication;
            if (previous != source.Handle && Native.IsWindowVisible(previous) &&
                Native.GetWindowThreadProcessId(previous, out int process) != 0 && process != Environment.ProcessId)
            {
                previousFocus = previous;
                previousFocusPid = process;
            }
            bool parked = routing.IsParked;
            if (parked && !routing.Unpark(displays.Main))
            {
                TraceHotkey(Locale.Text("Windows refused to restore the parked window.", "Возврат припаркованного окна отклонён Windows."));
                Say(Locale.Text("Could not restore the parked window.", "Не удалось вернуть припаркованное окно."));
                return;
            }
            if (!parked && displays.Main is { } main) routing.Move(source.Handle, main);
            if (Native.IsIconic(source.Handle)) Native.ShowWindowAsync(source.Handle, 9);
            bool activated = Native.SetForegroundWindow(source.Handle);
            for (int attempt = 0; attempt < 10 && !exiting && projection.Source == source && source.IsSameWindow; attempt++)
            {
                var destination = displays.Main;
                if (destination is null ||
                    Native.MonitorFromWindow(source.Handle, 2) == Native.Monitor(destination.Value)) break;
                await Task.Delay(45);
            }
            if (exiting || projection.Source != source || !source.IsSameWindow) return;
            if (Native.GetForegroundWindow() != source.Handle)
            {
                // Use the ordinary window z-order as a fallback if Windows declines activation.
                Native.SetWindowPos(source.Handle, 0, 0, 0, 0, 0, 0x4013);
                activated = Native.SetForegroundWindow(source.Handle) || activated;
            }
            TraceHotkey((Locale.IsRussian ? $"Возврат окна был припаркован={parked} focus={activated} foreground=0x{Native.GetForegroundWindow():X}." : $"Restore window was parked={parked} focus={activated} foreground=0x{Native.GetForegroundWindow():X}."));
            Say(activated ? Locale.Text("Window restored.", "Окно возвращено.") : Locale.Text("Window restored. Windows deferred switching focus.", "Окно возвращено. Windows отложила передачу фокуса."));
        }
        finally
        {
            switchingFocus = false;
            if (!exiting) UpdateProjection();
        }
    }

    private void ParkClick(object sender, RoutedEventArgs e)
    {
        if (routing is null || !projection.Requested || displays.Viewer is not { } viewer) return;
        if (routing.IsParked) routing.Unpark(displays.Main);
        else if (routing.Park(projection.Source, viewer))
        {
            if (Native.GetForegroundWindow() == projection.Source.Handle && previousFocus != 0)
                Native.SetForegroundWindow(previousFocus);
        }
        else Say(Locale.Text("Could not park the window. Leave it open behind other apps.", "Не удалось убрать окно. Оставьте его открытым за другими приложениями."));
        UpdateProjection();
    }

    private void RescueClick(object sender, RoutedEventArgs e)
    {
        if (routing is null || displays.Main is not { } main) return;
        var target = routing.LastApplication;
        if (routing.IsParked && target == projection.Source.Handle) routing.Unpark(main);
        if (!routing.Move(target, main))
            Say(Locale.Text("Windows could not move the window. For a fullscreen game, select the display in the game.", "Windows не перенесла окно. Для полноэкранной игры выберите дисплей в самой игре."));
        else
            Say(Locale.Text("Window moved to the primary display.", "Окно направлено на основной экран."));
        UpdateProjection();
    }

    private void OnOtherWindow(nint hwnd, bool foreground)
    {
        if (!ready || exiting) return;
        if (!projectionSuppressed && settings.ModeSelected && settings.MoveViewerWindows &&
            displays.Main is { } main && displays.Viewer is { } viewer)
        {
            // Wait for the application's initial placement before moving its window once.
            if (foreground) routing?.OnViewer(hwnd, main, viewer);
            else Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
            {
                if (!exiting && !projectionSuppressed && settings.ModeSelected && settings.MoveViewerWindows &&
                    displays.Main is { } latestMain && displays.Viewer is { } latestViewer)
                    routing?.OnViewer(hwnd, latestMain, latestViewer);
            });
        }
        if (foreground) RefreshCursor();
    }

    private void RefreshCursor()
    {
        bool enabled = !visualTest && settings.ModeSelected && !projectionSuppressed && settings.LimitCursor &&
            displays.Viewer is not null;
        if (enabled) cursorTimer.Start(); else cursorTimer.Stop();
        cursor.Refresh(enabled, Native.GetForegroundWindow(), displays.Main);
    }

    private void ViewerSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || updating) return;
        if (BackgroundPicker.SelectedIndex >= 0) settings.Background = (ViewerBackground)BackgroundPicker.SelectedIndex;
        UpdateFireplaceControls();
        settings.MoveViewerWindows = AutoMoveWindows.IsChecked == true;
        settings.LimitCursor = LimitCursor.IsChecked == true;
        settings.ShowCaptureBorder = ShowBorder.IsChecked == true;
        if (!projectionSuppressed && settings.ModeSelected) projection.Synchronize();
        ReadBorderAccess();
        RefreshCursor();
        Persist();
        UpdateProjection();
    }

    private void UpdateFireplaceControls()
    {
        FireplaceAudioPanel.Visibility = settings.Background is ViewerBackground.Fireplace or ViewerBackground.FireplaceNewYear
            ? Visibility.Visible : Visibility.Collapsed;
        FireplaceVolume.IsEnabled = settings.FireplaceSound;
        PickBackgroundButton.Visibility = settings.Background == ViewerBackground.Image ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FireplaceAudioChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || updating) return;
        settings.FireplaceSound = FireplaceSound.IsChecked == true;
        settings.FireplaceVolume = (int)FireplaceVolume.Value;
        UpdateFireplaceControls();
        projection.RefreshFireplaceAudio();
        Persist();
    }

    private async void PickBackgroundClick(object sender, RoutedEventArgs e)
    {
        if (!PickBackgroundButton.IsEnabled) return;
        PickBackgroundButton.IsEnabled = false;
        try
        {
            string? path = await BackgroundFilePicker.Pick();
            if (exiting || path is null || settings.Background != ViewerBackground.Image) return;
            settings.BackgroundImage = path;
            ViewerSettingsChanged(sender, e);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or InvalidOperationException)
        {
            if (!exiting) Say(Locale.Text("Could not open the image. ", "Не удалось открыть изображение. ") + ex.Message);
        }
        finally { PickBackgroundButton.IsEnabled = true; }
    }

    private void BorderPermissionClick(object sender, RoutedEventArgs e) => RequestBorderAccess();

    private void RequestBorderAccess()
    {
        if (visualTest || Native.BorderAccess(0) is 0 or 2 or 3) return;
        settings.BorderAccessRequested = true;
        Persist();
        int state = Native.BorderAccess(1);
        ProjectionManager.LogCapture($"permission-request result={state}");
        RenderBorderAccess(state);
        if (state == 2) borderTimer.Start();
    }

    private void ReadBorderAccess()
    {
        bool waiting = borderTimer.IsEnabled;
        int state = Native.BorderAccess(0);
        RenderBorderAccess(state);
        if (state == 2) return;
        borderTimer.Stop();
        if (waiting) ProjectionManager.LogCapture($"permission-completed result={state}");
        if (waiting && state == 3 && !projectionSuppressed && settings.ModeSelected)
        {
            projection.OnBorderPermissionChanged();
            projection.Synchronize();
        }
    }

    private void RenderBorderAccess(int state)
    {
        BorderPermission.IsEnabled = state is 1 or 4;
        BorderStatus.Text = state switch
        {
            0 => packaged ? Locale.Text("This version of Windows uses the system capture border.", "Эта версия Windows использует системную рамку.")
                : Locale.Text("The EXE edition uses the Windows capture border. Open the MSIX edition from Start for borderless capture.", "Запущена обычная EXE-версия. Для захвата без рамки откройте пакет DualPlay из меню «Пуск»."),
            1 => Locale.Text("Windows has not granted permission. The capture border is active.", "Windows ещё не выдала разрешение. Пока используется рамка."),
            2 => Locale.Text("Waiting for your response to the Windows permission prompt.", "Ожидается ответ в окне разрешения Windows."),
            3 when settings.ShowCaptureBorder => Locale.Text("Permission granted. The capture border is enabled in Settings.", "Разрешение получено. Рамка включена в настройках."),
            3 when Native.SessionBorder() == 1 => Locale.Text("Windows requires a border for this session. Capture is still running.", "Windows потребовала рамку для текущей сессии. Трансляция продолжается."),
            3 when Native.SessionBorder() == 0 => Locale.Text("This session requested borderless capture.", "Текущая сессия DualPlay запросила захват без рамки."),
            3 => Locale.Text("Windows allows borderless capture the next time you start sharing.", "Windows разрешает захват без рамки при следующем запуске трансляции."),
            _ => Locale.Text("Windows did not grant borderless capture. Capture is still running.", "Windows не разрешила отключить рамку. Захват продолжает работать.")
        };
    }

    private void RefreshAudioClick(object sender, RoutedEventArgs e) => RefreshAudio();
    private AudioRouting.Request AudioRequest()
    {
        var preferences = settings.AudioForMode();
        bool modeActive = !visualTest && settings.ModeSelected && !projectionSuppressed &&
            settings.Mode.IsShared() && displays.Viewer is not null && projection.Requested;
        int source = projection.Requested && projection.Source.IsSameWindow ? projection.Source.Pid :
            projection.Requested && projection.Source.IsDisplay && displayAudioWindow is { IsSameWindow: true } remembered &&
            displays.Main is { } primary && Native.MonitorFromWindow(remembered.Handle, 0) == Native.Monitor(primary)
                ? remembered.Pid : 0;
        return AudioRouting.ForProfile(preferences, modeActive, source);
    }

    private void UpdateAudioTimer()
    {
        if (!ready || visualTest || exiting) return;
        if (AudioRequest().Enabled || audioRouting.RecoveryPending || UiVisible && Tabs.SelectedItem == AudioTab)
        {
            var interval = TimeSpan.FromSeconds(PrioritizeGame ? 4 : 2);
            if (audioTimer.Interval != interval) audioTimer.Interval = interval;
            audioTimer.Start();
        }
        else audioTimer.Stop();
    }

    private async void PollAudio(bool force = false)
    {
        if (exiting || visualTest) return;
        if (pendingAudio is not null) { audioRefreshQueued |= force; return; }
        var request = AudioRequest();
        UpdateAudioTimer();
        if (!request.Enabled && !force && !automaticAudioWasActive && (!UiVisible || Tabs.SelectedItem != AudioTab))
        {
            if (!audioRouting.RecoveryPending || Environment.TickCount64 < nextBackgroundAudioScan) return;
            nextBackgroundAudioScan = Environment.TickCount64 + 15000;
        }
        automaticAudioWasActive = request.Enabled;
        try
        {
            pendingAudio = Task.Run(() => audioRouting.Scan(request));
            var sample = await pendingAudio;
            if (exiting) return;
            if (request != AudioRequest()) { audioRefreshQueued = true; return; }
            lastAudioItems = sample.Items;
            if (UiVisible && Tabs.SelectedItem == AudioTab && !UserAudio.IsDropDownOpen && !ViewerAudio.IsDropDownOpen &&
                !AudioSessions.IsDropDownOpen && !SameAudioLayout(displayedAudioItems, sample.Items))
                RenderAudio(sample.Items);
            else if (UiVisible && Tabs.SelectedItem == HomeTab)
            {
                audioDevices = sample.Items.Where(item => item.Kind == 0).ToArray();
                UpdateAudioSummary();
                if (!HomeAudioSource.IsDropDownOpen) UpdateHomeAudio(sample.Items);
            }
            if (request.Enabled)
            {
                string status = sample.Status;
                if (request.SoundMode == 3)
                {
                    var sourceSessions = sample.Items.Where(item => item.Kind == 1 && sample.SourcePids.Contains(item.Pid)).ToArray();
                    foreach (var item in sourceSessions)
                        if (autoMuted.Add(item.Id) && Native.MuteSession(item.Endpoint, item.Id) < 0) autoMuted.Remove(item.Id);
                    if (sourceSessions.Length != 0)
                        status = sourceSessions.All(item => item.Muted != 0)
                            ? Locale.Text("Windows confirms that the selected app is muted.", "Windows подтверждает отключение звука выбранного приложения.")
                            : Locale.Text("Checking whether the selected app is muted.", "Проверяем отключение звука выбранного приложения.");
                }
                latestAudioStatus = status;
                if (UiVisible && Tabs.SelectedItem == AudioTab) AudioActualRoute.Text = status;
            }
            else
            {
                latestAudioStatus = Locale.Text("Audio routing for the selected app is inactive.", "Маршрутизация выбранного приложения сейчас не активна.");
                if (UiVisible && Tabs.SelectedItem == AudioTab) AudioActualRoute.Text = latestAudioStatus;
            }
            UpdateAudioSummary();
        }
        finally
        {
            pendingAudio = null;
            UpdateAudioTimer();
            if (audioRefreshQueued && !exiting) { audioRefreshQueued = false; PollAudio(force: true); }
        }
    }

    private static bool SameAudioLayout(Native.Audio[] previous, Native.Audio[] current)
    {
        if (previous.Length != current.Length) return false;
        for (int i = 0; i < previous.Length; i++)
        {
            var before = previous[i];
            var after = current[i];
            if (before.Id != after.Id || before.Endpoint != after.Endpoint || before.Name != after.Name ||
                before.Active != after.Active || before.Muted != after.Muted) return false;
        }
        return true;
    }

    private void RefreshAudio()
    {
        if (!visualTest)
        {
            if (UiVisible && Tabs.SelectedItem == AudioTab) RenderAudio(lastAudioItems);
            else if (UiVisible) UpdateAudioSummary();
            PollAudio(force: true);
            return;
        }
        var entries = new Native.Audio[256];
        int count = Native.GetAudio(entries, entries.Length);
        RenderAudio(entries.Take(Math.Max(0, count)).ToArray());
    }

    private void RenderAudio(Native.Audio[] entries)
    {
        lastAudioItems = entries;
        displayedAudioItems = entries;
        audioDevices = entries.Where(item => item.Kind == 0).ToArray();
        var sessions = entries.Where(item => item.Kind == 1).Select(item =>
        {
            string process = Native.ProcessName(item.Pid);
            string endpoint = audioDevices.FirstOrDefault(device => device.Id == item.Endpoint).Name ?? Locale.Text("Unknown output", "Неизвестный выход");
            string title = string.IsNullOrWhiteSpace(item.Name) || item.Name.StartsWith('@') ? process : item.Name;
            return (Item: item, Label: (Locale.IsRussian ? $"{title} · {endpoint}{(item.Muted != 0 ? " · выключен звук" : "")}" : $"{title} · {endpoint}{(item.Muted != 0 ? " · muted" : "")}"));
        }).OrderByDescending(item => item.Item.Active).ThenBy(item => item.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();

        updating = true;
        var preferences = settings.AudioForMode();
        UserAudio.ItemsSource = ViewerAudio.ItemsSource = audioDevices;
        UserAudio.SelectedItem = audioDevices.FirstOrDefault(device => device.Id == preferences.User) is { Id: not null } user ? user : null;
        ViewerAudio.SelectedItem = audioDevices.FirstOrDefault(device => device.Id == preferences.Viewer) is { Id: not null } viewer ? viewer : null;
        SetAudioChoices(AudioSessions, entries, preferences.SourceApplication, projection.Source.IsDisplay ? Locale.Text("App active when sharing started", "Приложение при старте трансляции") : Locale.Text("Selected window audio", "Звук выбранного окна"));
        AudioMode.SelectedIndex = preferences.Mode is >= 0 and <= 3 ? preferences.Mode : 0;
        SecondaryVolume.Visibility = preferences.Mode == 2 ? Visibility.Visible : Visibility.Collapsed;
        SecondaryVolume.Value = Math.Clamp(preferences.SecondaryVolume, 0, 100);
        AutoAudio.IsChecked = preferences.Automatic;
        RouteOtherAudio.IsChecked = preferences.RouteOtherApps;
        ActiveAudioOutputs.ItemsSource = sessions.Where(session => session.Item.Active != 0).Select(session => session.Label).Distinct().ToArray();
        updating = false;
        UpdateAudioHint();
    }

    private void SetAudioChoices(ComboBox box, Native.Audio[] entries, string? saved, string automaticLabel)
    {
        saved ??= "";
        var choices = new List<AudioChoice> { new("", automaticLabel) };
        choices.AddRange(entries.Where(item => item.Kind == 1)
            .Select(item => AudioRouting.ProcessPath(item.Pid))
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new AudioChoice(path, System.IO.Path.GetFileNameWithoutExtension(path))));
        var selected = choices.FirstOrDefault(choice => string.Equals(choice.Application, saved, StringComparison.OrdinalIgnoreCase));
        if (selected is null)
        {
            selected = new AudioChoice(saved, System.IO.Path.GetFileNameWithoutExtension(saved) + Locale.Text("· not running", " · не запущено"));
            choices.Add(selected);
        }
        box.ItemsSource = choices;
        box.SelectedItem = selected;
    }

    private void UpdateHomeAudio(Native.Audio[] entries)
    {
        var preferences = settings.AudioForMode();
        bool wasUpdating = updating;
        updating = true;
        HomeAudioMode.SelectedIndex = preferences.Mode is >= 0 and <= 3 ? preferences.Mode : 0;
        SetAudioChoices(HomeAudioSource, entries, preferences.SourceApplication,
            projection.Source.IsDisplay ? Locale.Text("App active when sharing started", "Приложение при старте трансляции") : Locale.Text("Selected window audio", "Звук выбранного окна"));
        updating = wasUpdating;
        UpdateAudioSummary();
    }

    private void HomeAudioOpened(object sender, EventArgs e) => PollAudio(force: true);

    private void AudioChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || updating) return;
        var preferences = settings.AudioForMode();
        if (sender == UserAudio && UserAudio.SelectedItem is Native.Audio user) preferences.User = user.Id;
        if (sender == ViewerAudio && ViewerAudio.SelectedItem is Native.Audio viewer)
        {
            preferences.Viewer = viewer.Id;
            projection.RefreshFireplaceAudio();
        }
        if (sender == HomeAudioMode && HomeAudioMode.SelectedIndex >= 0)
            preferences.Mode = HomeAudioMode.SelectedIndex;
        if (sender == AudioMode && AudioMode.SelectedIndex >= 0)
            preferences.Mode = AudioMode.SelectedIndex;
        SecondaryVolume.Visibility = preferences.Mode == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (sender == AutoAudio) preferences.Automatic = AutoAudio.IsChecked == true;
        if (sender == RouteOtherAudio) preferences.RouteOtherApps = RouteOtherAudio.IsChecked == true;
        if ((sender == AudioSessions || sender == HomeAudioSource) && sender is ComboBox { SelectedItem: AudioChoice choice })
            preferences.SourceApplication = choice.Application;
        Persist();
        UpdateHomeAudio(lastAudioItems);
        ApplyAudio();
    }

    private void SecondaryVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready || updating) return;
        var preferences = settings.AudioForMode();
        preferences.SecondaryVolume = (int)e.NewValue;
        Native.MirrorGain(preferences.SecondaryVolume);
        Persist();
    }

    private void DetectAudioClick(object sender, RoutedEventArgs e)
    {
        var preferences = settings.AudioForMode();
        var outputs = lastAudioItems.Where(item => item.Kind == 0).ToArray();
        if (string.IsNullOrEmpty(preferences.User))
        {
            var user = outputs.FirstOrDefault(item => item.Id != preferences.Viewer &&
                (item.Title.Contains("Razer", StringComparison.OrdinalIgnoreCase) ||
                 item.Title.Contains("наушники", StringComparison.OrdinalIgnoreCase) ||
                 item.Title.Contains("headphone", StringComparison.OrdinalIgnoreCase)));
            if (user.Id is not null) preferences.User = user.Id;
        }
        if (string.IsNullOrEmpty(preferences.Viewer))
        {
            var viewer = outputs.FirstOrDefault(item => item.Id != preferences.User &&
                (item.Title.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                 item.Title.Contains("HDMI", StringComparison.OrdinalIgnoreCase)));
            if (viewer.Id is not null) preferences.Viewer = viewer.Id;
        }
        RenderAudio(lastAudioItems);
        Persist();
        ApplyAudio();
        if (string.IsNullOrEmpty(preferences.User) || string.IsNullOrEmpty(preferences.Viewer))
            SetAudioHint(Locale.Text("Could not detect both outputs. Choose the missing output manually.", "Не удалось подобрать оба выхода. Выберите недостающий вручную."));
    }

    private void RestoreMute()
    {
        Native.RestoreAudio();
        autoMuted.Clear();
    }

    private void ApplyAudio()
    {
        RestoreMute();
        UpdateAudioHint();
        PollAudio(force: true);
    }

    private void UpdateAudioHint()
    {
        var preference = settings.AudioForMode();
        UpdateAudioSummary();
        if (projection.Source.IsDisplay && string.IsNullOrEmpty(preference.SourceApplication))
        {
            SetAudioHint(Locale.Text("For whole-display capture, choose the game or browser here. DualPlay does not capture all system audio.", "Для всего экрана выберите здесь игру или браузер. Звук рабочего стола не захватывается."));
            return;
        }
        if (AudioRequest().Enabled)
        {
            SetAudioHint((Locale.IsRussian ? $"Режим вывода: {((ComboBoxItem)AudioMode.Items[preference.Mode]).Content}." : $"Output mode: {((ComboBoxItem)AudioMode.Items[preference.Mode]).Content}."));
            return;
        }
        if (preference.Mode == 3)
        {
            AudioHint.Text = Locale.Text("Choose an audio session. DualPlay will mute it while sharing.", "Выберите аудиосессию. DualPlay выключит её звук на время трансляции.");
            return;
        }
        string output = preference.Mode == 1 ? preference.User : preference.Viewer;
        string? endpoint = audioDevices.FirstOrDefault(device => device.Id == output).Name;
        AudioHint.Text = endpoint is { Length: > 0 }
            ? (Locale.IsRussian ? $"Сохранён выход «{endpoint}». Он применяется к выбранному окну при трансляции." : $"Output “{endpoint}” saved. It will be used for the selected window while sharing.")
            : Locale.Text("Choose an output for this profile. You can also open the Windows volume mixer.", "Выберите выход для этого профиля. При необходимости можно открыть микшер Windows.");
    }

    private void UpdateAudioSummary()
    {
        var preference = settings.AudioForMode();
        string user = SoundSummary(preference.User), viewer = SoundSummary(preference.Viewer);
        if (UserSoundSummary.Text != user) UserSoundSummary.Text = user;
        if (ViewerSoundSummary.Text != viewer) ViewerSoundSummary.Text = viewer;
        string status = projection.Requested ? latestAudioStatus :
            projection.Source.IsDisplay && string.IsNullOrEmpty(preference.SourceApplication)
                ? Locale.Text("Choose which app the viewer should hear.", "Выберите приложение, звук которого будет идти зрителю.")
                : Locale.Text("Audio routing starts when you start sharing.", "Маршрут включится с трансляцией.");
        if (HomeAudioRoute.Text != status) HomeAudioRoute.Text = status;
    }

    private void SetAudioHint(string value)
    {
        if (AudioHint.Text != value) AudioHint.Text = value;
    }

    private string SoundSummary(string id) => id.Length == 0 ? Locale.Text("No device selected", "Устройство не выбрано") :
        audioDevices.FirstOrDefault(device => device.Id == id).Name ?? Locale.Text("Device unavailable", "Устройство недоступно");

    private void OpenMixerClick(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:apps-volume") { UseShellExecute = true }); }
        catch (Win32Exception error) { Say(error.Message); }
    }

    private void OptionsChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || updating) return;
        settings.AutoDisplay = AutoDisplay.IsChecked == true;
        settings.DisplayTrace = DisplayTrace.IsChecked == true;
        settings.StartInTray = StartInTray.IsChecked == true;
        settings.CloseToTray = TrayOnClose.IsChecked == true;
        if (FpsPicker.SelectedItem is ComboBoxItem rate)
            settings.Fps = int.Parse((string)rate.Tag, CultureInfo.InvariantCulture);
        if (!projectionSuppressed && settings.ModeSelected) projection.Synchronize();
        UpdateProjection();
        Persist();
    }

    private void LanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updating || LanguagePicker.SelectedItem is not ComboBoxItem { Tag: string language } ||
            settings.Language == language) return;
        settings.Language = language;
        Persist();
        Say(Locale.Text("Exit DualPlay and reopen it to apply the language.",
                        "Выйдите из DualPlay и запустите его снова, чтобы применить язык."));
    }

    private async Task ReadAutostart()
    {
        try { packaged = Package.Current.Id.Name == "DualPlay.Desktop"; }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { packaged = false; }
        try
        {
            if (packaged)
            {
                packageStartup = await StartupTask.GetAsync("DualPlayStartup");
                AutoStart.IsChecked = packageStartup.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
                AutoStart.IsEnabled = packageStartup.State is StartupTaskState.Enabled or StartupTaskState.Disabled;
                if (!AutoStart.IsEnabled) AutoStart.ToolTip = Locale.Text("Windows manages startup for this app.", "Автозапуск управляется настройками Windows.");
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                AutoStart.IsChecked = key?.GetValue("DualPlay") is string;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or COMException)
        {
            AutoStart.IsEnabled = false;
        }
    }

    private async void AutostartChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        try
        {
            if (packaged)
            {
                var task = packageStartup ?? await StartupTask.GetAsync("DualPlayStartup");
                if (AutoStart.IsChecked == true) await task.RequestEnableAsync();
                else task.Disable();
                AutoStart.IsChecked = task.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
                return;
            }
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (AutoStart.IsChecked == true) key.SetValue("DualPlay", $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue("DualPlay", false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or COMException)
        {
            AutoStart.IsChecked = AutoStart.IsChecked != true;
            Say((Locale.IsRussian ? $"Не удалось изменить автозапуск. {ex.Message}" : $"Could not change startup settings. {ex.Message}"));
        }
    }

    private static string[] HotkeyActions() =>
        [..Enum.GetValues<Mode>().Select(mode => mode.Label()), Locale.Text("Source focus", "Фокус источника"), Locale.Text("Start or stop sharing", "Начать или остановить трансляцию"), Locale.Text("Emergency stop", "Аварийная остановка"), Locale.Text("Switch primary display", "Сменить основной дисплей")];

    private string HotkeyStatus(string? error) => string.Join(" ", new[] { error, hotkeys?.RegistrationNotice }
        .Where(message => !string.IsNullOrEmpty(message)));

    private string RegisteredShortcut(int action) => hotkeys?.IsRegistered(action) != true ? "" :
        action == HotkeySet.SwitchDisplay ? hotkeys.DisplaySwitchBinding ?? "" : settings.Hotkeys[action];

    private void RefreshHotkeyRows() => HotkeyRows.ItemsSource = HotkeyActions().Select((action, index) =>
        KeyValuePair.Create(action, index == HotkeySet.SwitchDisplay && hotkeys is not null
            ? hotkeys.DisplaySwitchBinding ?? Locale.Text("Not registered", "Не зарегистрировано") : settings.Hotkeys[index])).ToArray();

    private void EditHotkeysClick(object sender, RoutedEventArgs e) => CreateHotkeyDialog().ShowDialog();

    internal Window CreateHotkeyDialog()
    {
        string[] actions = HotkeyActions();
        var panel = new StackPanel { Margin = new Thickness(18) };
        var inputs = new List<TextBox>();
        var status = new TextBlock { Foreground = (System.Windows.Media.Brush)FindResource("Muted"), Margin = new Thickness(0, 3, 0, 8) };
        var dialog = DesktopTheme.Dialog(Locale.Text("DualPlay keyboard shortcuts", "Горячие клавиши DualPlay"), this);
        for (int i = 0; i < actions.Length; i++)
        {
            panel.Children.Add(new TextBlock { Text = actions[i] });
            var box = new TextBox { Text = settings.Hotkeys[i], Margin = new Thickness(0, 3, 0, 8) };
            inputs.Add(box);
            panel.Children.Add(box);
        }
        var save = new Button { Content = Locale.Text("Save", "Сохранить"), IsDefault = true, Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(0,0,8,0) };
        var defaults = new Button { Content = Locale.Text("Reset to defaults", "Вернуть стандартные") };
        save.Click += (_, _) =>
        {
            var bindings = inputs.Select(input => input.Text.Trim()).ToArray();
            string? problem = hotkeys?.Register(bindings);
            if (problem is not null)
            {
                HotkeyHint.Text = HotkeyStatus(hotkeys?.Register(settings.Hotkeys, keepAvailable: true));
                RefreshHotkeyRows();
                status.Text = problem;
                return;
            }
            settings.Hotkeys = bindings;
            Persist();
            HotkeyHint.Text = HotkeyStatus(null);
            RefreshHotkeyRows();
            dialog.Close();
        };
        defaults.Click += (_, _) =>
        {
            var values = HotkeySet.Defaults();
            for (int i = 0; i < inputs.Count; i++) inputs[i].Text = values[i];
        };
        var buttons = new WrapPanel();
        buttons.Children.Add(save);
        buttons.Children.Add(defaults);
        panel.Children.Add(status);
        panel.Children.Add(buttons);
        dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        return dialog;
    }

    private void RestoreClick(object sender, RoutedEventArgs e)
    {
        EmergencyStop();
        settings.ModeSelected = false;
        Persist();
        int status = Native.RestoreDisplays();
        RefreshDisplays();
        Say(status == 0 ? Locale.Text("Display layout restored.", "Расположение экранов возвращено.") : (Locale.IsRussian ? $"Windows не восстановила расположение экранов ({status})." : $"Windows could not restore the display layout ({status})."));
    }

    private void EmergencyClick(object sender, RoutedEventArgs e) => EmergencyStop();
    private void EmergencyStop()
    {
        projectionSuppressed = true;
        PollAudio();
        modePlacement.Stop();
        routing?.Unpark(displays.Main);
        cursor.Release();
        cursorTimer.Stop();
        projection.EmergencyStop();
        RestoreMute();
        RenderDisplays();
        UpdateProjection();
        Say(Locale.Text("Projection and audio routing stopped.", "Проектор и управление звуком отключены."));
    }

    internal void ShowMain()
    {
        if (exiting) return;
        bool firstShow = !IsLoaded;
        ShowActivated = true;
        Show();
        if (firstShow && lastWindow?.Maximized == true) SystemCommands.MaximizeWindow(this);
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (moveOnRestore) MoveDualPlayToPrimary(settings.Mode);
        WindowPlacementStore.EnsureAccessible(windowSource?.Handle ?? 0);
        Activate();
        RenderDisplays();
        UpdateProjection();
        RefreshAudio();
    }

    private void ClosingWindow(object? sender, CancelEventArgs e)
    {
        SaveWindowPlacement();
        if (!exiting && settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private void ExitClick(object sender, RoutedEventArgs e) => Exit();
    private void Exit() { exiting = true; Close(); }

    private void ShutdownResources()
    {
        SystemEvents.DisplaySettingsChanged -= SystemDisplaysChanged;
        displayEvents.Stop();
        displayConfirm.Stop();
        metrics.Stop();
        savePosition.Stop();
        feedbackTimer.Stop();
        borderTimer.Stop();
        modePlacement.Stop();
        cursorTimer.Stop();
        cursor.Dispose();
        audioTimer.Stop();
        if (powerRegistration != 0) UnregisterPowerSettingNotification(powerRegistration);
        if (!visualTest) Native.WatchAudio(0);
        if (!visualTest) audioRouting.Stop();
        routing?.Unpark(displays.Main);
        routing?.Dispose();
        windowSource?.RemoveHook(WindowMessage);
        hotkeys?.Dispose();
        tray.Visible = false;
        trayMenu.Dispose();
        tray.Dispose();
        projection.EmergencyStop();
        RestoreMute();
        int status = Native.RestoreDisplays();
        if (status != 0) DesktopTheme.ShowMessage((Locale.IsRussian ? $"Windows не восстановила расположение экранов ({status})." : $"Windows could not restore the display layout ({status})."));
    }

    private void Persist()
    {
        if (visualTest) return;
        try { settings.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Say((Locale.IsRussian ? $"Не удалось сохранить настройки. {ex.Message}" : $"Could not save settings. {ex.Message}")); }
    }

    private void Say(string text)
    {
        StatusLine.Text = text;
        Feedback.Visibility = Visibility.Visible;
        feedbackTimer.Stop();
        feedbackTimer.Start();
    }
}
