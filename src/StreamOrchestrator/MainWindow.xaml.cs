using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using StreamOrchestrator.Config;
using StreamOrchestrator.Diagnostics;
using StreamOrchestrator.Display;
using StreamOrchestrator.Input;
using StreamOrchestrator.Interop;
using StreamOrchestrator.Orchestration;
using StreamOrchestrator.Windows;

namespace StreamOrchestrator;

/// <summary>
/// Control-room dashboard: the stream URL and transport at the top, a live view of both displays
/// (with DWM window previews) in the middle, a sources list on the left, and a utility bar below.
/// Owns the borderless <see cref="StreamWindow"/> and the <see cref="LayoutController"/> that
/// moves/swaps surfaces between the two displays.
/// </summary>
public partial class MainWindow : Window
{
    private readonly LayoutController _layout = new();
    private readonly ObservableCollection<WindowItem> _windowItems = new();
    private readonly ICollectionView _windowView;
    private readonly DispatcherTimer _windowRefreshTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private StreamWindow? _stream;
    private StreamSurface? _streamSurface;
    private HotkeyService? _hotkeys;
    private AppSettings _settings = new();
    private bool _suppressAppMonitorChange;

    // Live DWM previews, one per display card.
    private WindowThumbnail? _preview0;
    private WindowThumbnail? _preview1;
    private WindowThumbnail? _previewStream;   // full-size feed in the Preview view
    private bool _overlayOpen;

    private enum ViewMode { Dashboard, Preview, Logs }
    private ViewMode _view = ViewMode.Dashboard;

    // Diagnostics log (app events + libmpv messages), shown in the Logs view.
    private readonly ObservableCollection<LogEntry> _logs = new();
    private const int MaxLogEntries = 5000;

    // Live DWM previews for each visible source row, keyed by window handle.
    private readonly Dictionary<IntPtr, WindowThumbnail> _rowThumbs = new();

    private sealed record HotkeyAction(string Id, string Name, Action Invoke, uint DefaultMods, uint DefaultVk);
    private List<HotkeyAction> _hotkeyActions = null!;
    private readonly ObservableCollection<HotkeyRow> _hotkeyRows = new();
    private string? _capturingActionId;
    private string? _captureOldDisplay;

    public MainWindow()
    {
        InitializeComponent();
        _windowView = CollectionViewSource.GetDefaultView(_windowItems);
        _windowView.Filter = FilterWindow;
        WindowList.ItemsSource = _windowView;
        _windowRefreshTimer.Tick += (_, _) => RefreshWindows();

        BuildHotkeyActions();
        HotkeyList.ItemsSource = _hotkeyRows;
        LogsList.ItemsSource = _logs;

        Loaded += (_, _) =>
        {
            InitPulse();
            AddLog(LogLevel.Info, "app", $"StreamOrchestrator {VersionText.Text} started.");
            LoadSettings();
            LoadMonitors();
            ApplyPanelPreferences();
            RegisterHotkeys();
            RefreshHotkeyRows();
            RefreshWindows();
            _windowRefreshTimer.Start();

            var hwnd = new WindowInteropHelper(this).Handle;
            _preview0 = new WindowThumbnail(hwnd);
            _preview1 = new WindowThumbnail(hwnd);
            _previewStream = new WindowThumbnail(hwnd);

            SizeChanged += (_, _) => { SyncParkedStream(); UpdateAllThumbnails(); };
            StateChanged += (_, _) => { SyncParkedStream(); UpdateAllThumbnails(); };
            LocationChanged += (_, _) => { SyncParkedStream(); UpdateAllThumbnails(); };

            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                RefreshStage();
                UpdateSourceThumbnails();
            }));
        };
        Closing += (_, _) =>
        {
            _windowRefreshTimer.Stop();
            SaveSettings();
            _layout.RestoreWindows();
            _preview0?.Dispose();
            _preview1?.Dispose();
            _previewStream?.Dispose();
            foreach (var t in _rowThumbs.Values) t.Dispose();
            _rowThumbs.Clear();
            _hotkeys?.Dispose();
            _stream?.ShutDown();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        DwmInterop.ApplyDarkTitleBar(handle);  // dark native title bar to match the theme
        _hotkeys = new HotkeyService(handle);
        // Actual bindings are registered in Loaded, once settings are read.
    }

    // ---- Configurable global hotkeys ----

    private void BuildHotkeyActions()
    {
        uint ca = NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT;
        _hotkeyActions = new List<HotkeyAction>
        {
            new("swap",       "Swap displays",      () => SwapButton_Click(this, null!), ca, 0x53 /* S */),
            new("move",       "Move stream",        () => MoveButton_Click(this, null!), ca, 0x4D /* M */),
            new("stream-top", "Keep stream on top", ToggleAlwaysOnTop,                   ca, 0x54 /* T */),
            new("pin-panel",  "Pin control panel",  TogglePinPanel,                      ca, 0x50 /* P */),
        };
    }

    private Hotkey GetBinding(HotkeyAction a) =>
        _settings.Hotkeys.TryGetValue(a.Id, out var hk)
            ? hk
            : new Hotkey { Modifiers = a.DefaultMods, Vk = a.DefaultVk };

    /// <summary>Re-registers all hotkeys from current settings; returns actions the OS rejected.</summary>
    private List<string> RegisterHotkeys()
    {
        var failed = new List<string>();
        if (_hotkeys is null) return failed;
        _hotkeys.UnregisterAll();
        foreach (var a in _hotkeyActions)
        {
            var hk = GetBinding(a);
            if (hk.IsSet && !_hotkeys.Register(hk.Modifiers, hk.Vk, a.Invoke))
                failed.Add(a.Name);
        }
        return failed;
    }

    private void RefreshHotkeyRows()
    {
        _hotkeyRows.Clear();
        foreach (var a in _hotkeyActions)
        {
            var hk = GetBinding(a);
            _hotkeyRows.Add(new HotkeyRow(a.Id, a.Name, HotkeyFormat.Describe(hk.Modifiers, hk.Vk)));
        }
    }

    private void SetHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: HotkeyRow row }) return;
        CancelCapture();
        _capturingActionId = row.Id;
        _captureOldDisplay = row.Display;
        row.Capturing = true;
        row.Display = "Press a key combo…  (Esc to cancel)";
        StatusText.Text = "Listening for a hotkey. Hold modifiers (Ctrl/Alt/Shift/Win) and press a key.";
        Focus();
    }

    private void ClearHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: HotkeyRow row }) return;
        CancelCapture();
        _settings.Hotkeys[row.Id] = new Hotkey { Modifiers = 0, Vk = 0 };
        row.Display = HotkeyFormat.Describe(0, 0);
        RegisterHotkeys();
        StatusText.Text = $"Cleared hotkey for {row.Name}.";
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_capturingActionId is null) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape) { CancelCapture(); e.Handled = true; return; }
        if (HotkeyFormat.IsModifierKey(key)) { e.Handled = true; return; } // wait for a real key

        var mods = HotkeyFormat.ToWin32Modifiers(Keyboard.Modifiers);
        if (mods == 0)
        {
            StatusText.Text = "Use at least one modifier (Ctrl / Alt / Shift / Win).";
            e.Handled = true;
            return;
        }

        var vk = HotkeyFormat.ToVirtualKey(key);
        var row = _hotkeyRows.First(r => r.Id == _capturingActionId);
        _settings.Hotkeys[_capturingActionId] = new Hotkey { Modifiers = mods, Vk = vk };
        row.Display = HotkeyFormat.Describe(mods, vk);
        row.Capturing = false;
        _capturingActionId = null;
        e.Handled = true;

        var failed = RegisterHotkeys();
        StatusText.Text = failed.Contains(row.Name)
            ? $"“{row.Display}” is already in use by another app. Pick another."
            : $"Set {row.Name} to {row.Display}.";
    }

    private void CancelCapture()
    {
        if (_capturingActionId is null) return;
        var row = _hotkeyRows.FirstOrDefault(r => r.Id == _capturingActionId);
        if (row is not null)
        {
            row.Capturing = false;
            if (_captureOldDisplay is not null) row.Display = _captureOldDisplay;
        }
        _capturingActionId = null;
        _captureOldDisplay = null;
    }

    // ---- Settings persistence ----

    private void LoadSettings()
    {
        _settings = SettingsService.Load();
        if (!string.IsNullOrWhiteSpace(_settings.LastUrl)) UrlBox.Text = _settings.LastUrl;
        StreamOnTopToggle.IsChecked = _settings.StreamAlwaysOnTop;
        ResilienceToggle.IsChecked = _settings.ResilientBuffering;
        switch (_settings.SourceFilter)
        {
            case 0: FilterAll.IsChecked = true; break;
            case 2: FilterShows.IsChecked = true; break;
            default: FilterPres.IsChecked = true; break;
        }
        if (_settings.SourcesWidth >= SourcesColumn.MinWidth && _settings.SourcesWidth <= SourcesColumn.MaxWidth)
            SourcesColumn.Width = new GridLength(_settings.SourcesWidth);
        _windowView.Refresh();
    }

    private void SaveSettings()
    {
        _settings.LastUrl = UrlBox.Text?.Trim();
        _settings.LastDisplayIndex = MonitorCombo.SelectedIndex;
        _settings.StreamAlwaysOnTop = StreamOnTopToggle.IsChecked == true;
        _settings.SourceFilter = CurrentFilterMode();
        _settings.SourcesWidth = SourcesColumn.ActualWidth;
        _settings.PinControlPanelOnTop = PinPanelToggle.IsChecked == true;
        _settings.AppDisplayIndex = AppMonitorCombo.SelectedIndex;
        _settings.ResilientBuffering = ResilienceToggle.IsChecked == true;
        SettingsService.Save(_settings);
    }

    private void LoadMonitors()
    {
        _layout.RefreshMonitors();
        var monitors = MonitorService.GetMonitors();
        MonitorCombo.ItemsSource = monitors;
        if (monitors.Count > 0 && MonitorCombo.SelectedIndex < 0)
        {
            var idx = _settings.LastDisplayIndex;
            MonitorCombo.SelectedIndex = idx >= 0 && idx < monitors.Count ? idx : 0;
        }

        // Populate the control-panel display combo, reflecting where this window currently sits.
        _suppressAppMonitorChange = true;
        AppMonitorCombo.ItemsSource = monitors;
        AppMonitorCombo.SelectedIndex = monitors.Count > 0 ? IndexOfCurrentAppMonitor(monitors) : -1;
        _suppressAppMonitorChange = false;

        bool multi = monitors.Count >= 2;
        SwapButton.IsEnabled = multi;
        MoveButton.IsEnabled = multi && _stream is not null;
        StageInfo.Text = multi
            ? $"{monitors.Count} displays, extend mode"
            : "Single display (move and swap need a second screen)";
        StatusText.Text = multi
            ? $"{monitors.Count} displays detected."
            : "Single display detected.";
        RefreshStage();
    }

    // ---- Sources list ----

    private void RefreshWindows()
    {
        var live = WindowEnumerator.GetWindows();
        var shows = SlideShowDetector.GetSlideShows();
        var showByHandle = shows.ToDictionary(s => s.ShowHandle);

        // Handles we want represented: ordinary windows plus any slide-show windows (a show
        // window can be title-less and get skipped by the enumerator, so union them in).
        var liveHandles = live.Select(w => w.Handle).ToHashSet();
        foreach (var s in shows) liveHandles.Add(s.ShowHandle);

        var existing = _windowItems.ToDictionary(i => i.Handle);

        foreach (var w in live)
        {
            if (existing.TryGetValue(w.Handle, out var item)) item.Title = w.Title;
            else existing[w.Handle] = Add(new WindowItem(w.Handle, w.Title, w.ProcessName));
        }
        foreach (var s in shows)
            if (!existing.ContainsKey(s.ShowHandle))
                existing[s.ShowHandle] = Add(new WindowItem(s.ShowHandle, s.Title, "powerpnt"));

        // Tag each row with its current slide-show / presenter-view status.
        foreach (var item in _windowItems)
        {
            if (showByHandle.TryGetValue(item.Handle, out var s))
            {
                item.IsSlideShow = true;
                item.PresenterHandle = s.PresenterHandle;
                if (string.IsNullOrWhiteSpace(item.Title)) item.Title = s.Title;
            }
            else
            {
                item.IsSlideShow = false;
                item.PresenterHandle = IntPtr.Zero;
            }
        }

        for (int i = _windowItems.Count - 1; i >= 0; i--)
            if (!liveHandles.Contains(_windowItems[i].Handle))
                _windowItems.RemoveAt(i);

        // In slide-show mode the filter depends on IsSlideShow, which changes without an
        // add/remove, so re-run the filter to reflect shows starting/ending.
        if (FilterShows?.IsChecked == true) _windowView.Refresh();

        UpdateTracked();
        ScheduleSourceThumbs();

        WindowItem Add(WindowItem item) { _windowItems.Add(item); return item; }
    }

    private int CurrentFilterMode() =>
        FilterShows?.IsChecked == true ? 2 : FilterAll?.IsChecked == true ? 0 : 1;

    private bool FilterWindow(object obj)
    {
        if (obj is not WindowItem w) return false;
        int mode = CurrentFilterMode();
        if (mode == 2 && !w.IsSlideShow) return false;
        if (mode == 1 && !w.IsPresentationApp) return false;

        var q = SearchBox?.Text?.Trim();
        if (!string.IsNullOrEmpty(q) &&
            w.Title.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
            return false;
        return true;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _windowView.Refresh();
        ScheduleSourceThumbs();
    }

    private void FilterMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_windowView is null) return;       // fires during XAML parse before wiring is ready
        RefreshWindows();
        _windowView.Refresh();
        ScheduleSourceThumbs();
    }

    private void UpdateTracked()
    {
        var tracked = _windowItems.Where(i => i.IsTracked).Select(i => new WindowSurface(i.Handle, i.Title)).ToList();
        _layout.SetTracked(tracked);
        bool canCycle = tracked.Count > 0;
        PrevButton.IsEnabled = canCycle;
        NextButton.IsEnabled = canCycle;
        RestoreButton.IsEnabled = WindowMover.HasRestorable;
    }

    /// <summary>The display presentations cycle onto: the one not showing the stream.</summary>
    private int CycleTargetDisplay()
    {
        if (_layout.MonitorCount < 2) return 0;
        return _layout.StreamDisplayIndex == 1 ? 0 : 1;
    }

    // ---- Stream ----

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        var url = UrlBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(url) || url == "rtsp://")
        {
            StatusText.Text = "Enter a stream URL first.";
            return;
        }

        try
        {
            EnsureStreamWindow();
            AddLog(LogLevel.Info, "app", $"Play requested: {url}");
            AddLog(LogLevel.Debug, "app", "Engine: rtsp-transport=tcp, hwdec=auto-safe. (Buffering mode logged below.)");
            _stream!.Open(url);
            ParkStreamBehindPanel();       // decode into a hidden-but-composited preview source, not a display

            StopButton.IsEnabled = true;
            StatusText.Text = "Previewing. Send the stream to a display when ready.";
            PreviewTab.IsChecked = true;   // jump to the Preview view so the feed is visible
            UpdatePreviewSource();
            RefreshStage();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Play failed: " + ex.Message;
        }
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        _stream?.Stop();
        _stream?.Hide();        // stop the surface; the preview goes blank
        if (_streamSurface is not null) _layout.Remove(_streamSurface.Key);
        StopButton.IsEnabled = false;
        MoveButton.IsEnabled = false;
        StatusText.Text = "Stopped.";
        SetLive("Idle", IdleBrush);
        AddLog(LogLevel.Info, "app", "Stopped by user.");
        UpdatePreviewSource();
        RefreshStage();
    }

    private void MoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_streamSurface is null) return;
        if (_layout.MoveSurfaceToOtherDisplay(_streamSurface.Key))
        {
            StatusText.Text = "Moved the stream to the other display.";
            AddLog(LogLevel.Info, "app", "Stream moved to the other display.");
            RefreshStage();
        }
    }

    private void SwapButton_Click(object sender, RoutedEventArgs e)
    {
        if (_layout.Swap())
        {
            StatusText.Text = "Swapped the two displays.";
            AddLog(LogLevel.Info, "app", "Swapped the two displays.");
            RefreshStage();
        }
    }

    private void SendWindow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: WindowItem item, Tag: string tag }) return;
        if (!int.TryParse(tag, out var displayIndex)) return;

        if (_layout.DisplayAt(displayIndex) is null)
        {
            StatusText.Text = $"Display {displayIndex + 1} is not available.";
            return;
        }

        _layout.AssignToDisplay(displayIndex, new WindowSurface(item.Handle, item.Title));
        RestoreButton.IsEnabled = WindowMover.HasRestorable;
        StatusText.Text = $"Sent “{item.Title}” to Display {displayIndex + 1}.";
        RefreshStage();
    }

    private void TrackChanged_Click(object sender, RoutedEventArgs e)
    {
        // Only one window can be starred at a time: starring one clears the rest.
        if (sender is ToggleButton { IsChecked: true, DataContext: WindowItem starred })
        {
            foreach (var it in _windowItems)
                if (!ReferenceEquals(it, starred) && it.IsTracked)
                    it.IsTracked = false;
        }
        UpdateTracked();
    }

    private void PrevButton_Click(object sender, RoutedEventArgs e) => Cycle(-1);

    private void NextButton_Click(object sender, RoutedEventArgs e) => Cycle(+1);

    private void Cycle(int direction)
    {
        var surface = _layout.CycleOnDisplay(CycleTargetDisplay(), direction);
        if (surface is null)
        {
            StatusText.Text = "Track one or more presentation windows first.";
            return;
        }
        RestoreButton.IsEnabled = WindowMover.HasRestorable;
        StatusText.Text = $"Showing “{surface.Name}” on Display {CycleTargetDisplay() + 1}.";
        RefreshStage();
    }

    private void RestoreButton_Click(object sender, RoutedEventArgs e)
    {
        _layout.RestoreWindows();
        RestoreButton.IsEnabled = false;
        StatusText.Text = "Restored moved windows.";
    }

    /// <summary>Puts the selected show's Presenter View on the primary display and the slide show
    /// itself on the other display (so the stream can still be swapped around it).</summary>
    private void PresenterToPrimary_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: WindowItem item }) return;

        var monitors = MonitorService.GetMonitors();
        var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
        if (primary is null) { StatusText.Text = "No display available."; return; }

        if (!item.HasPresenterView)
        {
            StatusText.Text = "No Presenter View for this show. Turn on “Use Presenter View” " +
                              "in PowerPoint (Slide Show tab), then Refresh and retry.";
            return;
        }

        // Presenter View to the primary display, brought to the front.
        WindowMover.MoveToMonitor(item.PresenterHandle, primary);
        NativeMethods.SetForegroundWindow(item.PresenterHandle);

        if (monitors.Count >= 2)
        {
            int otherIndex = primary.Index == 0 ? 1 : 0;
            _layout.AssignToDisplay(otherIndex, new WindowSurface(item.Handle, item.Title));
            StatusText.Text = $"Presenter View on {primary.Label}; slide show on Display {otherIndex + 1}.";
        }
        else
        {
            StatusText.Text = "Presenter View moved to the primary display (single display, show not separated).";
        }
        RestoreButton.IsEnabled = WindowMover.HasRestorable;
        RefreshStage();
    }

    // ---- Always-on-top toggles ----

    private void StreamOnTopToggle_Click(object sender, RoutedEventArgs e) => ApplyAlwaysOnTop();

    private void ToggleAlwaysOnTop()
    {
        StreamOnTopToggle.IsChecked = StreamOnTopToggle.IsChecked != true;
        ApplyAlwaysOnTop();
    }

    private void ApplyAlwaysOnTop()
    {
        bool onTop = StreamOnTopToggle.IsChecked == true;
        _stream?.SetAlwaysOnTop(onTop);
        StatusText.Text = onTop ? "Stream kept on top." : "Stream on-top disabled.";
    }

    private void ResilienceToggle_Click(object sender, RoutedEventArgs e)
    {
        bool on = ResilienceToggle.IsChecked == true;
        _settings.ResilientBuffering = on;
        _stream?.SetResilient(on);
        AddLog(LogLevel.Info, "app", on
            ? "Resilience buffer enabled (takes effect on the next Play)."
            : "Resilience buffer disabled (takes effect on the next Play).");
        StatusText.Text = on
            ? "Resilience buffer on. Press Play to apply."
            : "Resilience buffer off. Press Play to apply.";
    }

    private void RefreshDisplaysButton_Click(object sender, RoutedEventArgs e) => LoadMonitors();

    private void RefreshWindowsButton_Click(object sender, RoutedEventArgs e) => RefreshWindows();

    // ---- Control-panel window: pin on top + bind to a display ----

    private void ApplyPanelPreferences()
    {
        PinPanelToggle.IsChecked = _settings.PinControlPanelOnTop;
        Topmost = _settings.PinControlPanelOnTop;

        if (AppMonitorCombo.ItemsSource is IReadOnlyList<MonitorInfo> monitors
            && _settings.AppDisplayIndex >= 0 && _settings.AppDisplayIndex < monitors.Count)
        {
            _suppressAppMonitorChange = true;
            AppMonitorCombo.SelectedIndex = _settings.AppDisplayIndex;
            _suppressAppMonitorChange = false;
            MoveAppToMonitor(monitors[_settings.AppDisplayIndex]);
        }
    }

    private void PinPanelToggle_Click(object sender, RoutedEventArgs e) => ApplyPinPanel();

    private void TogglePinPanel()
    {
        PinPanelToggle.IsChecked = PinPanelToggle.IsChecked != true;
        ApplyPinPanel();
    }

    private void ApplyPinPanel()
    {
        Topmost = PinPanelToggle.IsChecked == true;
        StatusText.Text = Topmost ? "Control panel pinned on top." : "Control panel unpinned.";
    }

    private void AppMonitorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressAppMonitorChange) return;
        if (AppMonitorCombo.SelectedItem is MonitorInfo m)
        {
            MoveAppToMonitor(m);
            StatusText.Text = $"Control panel moved to {m.Label}.";
        }
    }

    private void MoveAppToMonitor(MonitorInfo m)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        // Top-left of the monitor's work area with a small margin; keep the current size.
        const int margin = 48;
        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero,
            m.WorkLeft + margin, m.WorkTop + margin, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    private int IndexOfCurrentAppMonitor(IReadOnlyList<MonitorInfo> monitors)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var current = hwnd != IntPtr.Zero ? MonitorService.GetMonitorForWindow(hwnd) : null;
        if (current is null) return 0;
        for (int i = 0; i < monitors.Count; i++)
            if (monitors[i].Handle == current.Handle) return i;
        return 0;
    }

    // ---- Settings / hotkeys overlay ----

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => ShowOverlay("Settings");

    private void OpenHotkeys_Click(object sender, RoutedEventArgs e) => ShowOverlay("Hotkeys");

    private void ShowOverlay(string title)
    {
        OverlayTitle.Text = title;
        SettingsOverlay.Visibility = Visibility.Visible;
        _overlayOpen = true;
        UpdateAllThumbnails();   // hide previews so they don't draw over the overlay
    }

    private void CloseSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_capturingActionId is not null) CancelCapture();
        SettingsOverlay.Visibility = Visibility.Collapsed;
        _overlayOpen = false;
        SaveSettings();
        UpdateAllThumbnails();
    }

    // ---- Status pill ----

    private static readonly Brush LiveBrush =
        new SolidColorBrush(Color.FromRgb(0x2D, 0xD4, 0xBF));
    private static readonly Brush WarnBrush =
        new SolidColorBrush(Color.FromRgb(0xF5, 0xA6, 0x23));
    private static readonly Brush IdleBrush =
        new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x79));

    private void SetLive(string text, Brush brush, bool pulse = false)
    {
        LiveText.Text = text;
        LiveDot.Fill = brush;
        LiveText.Foreground = brush;
        SetPulsing(pulse);
    }

    private ScaleTransform? _dotScale;

    private void InitPulse()
    {
        _dotScale = new ScaleTransform(1, 1);
        LiveDot.RenderTransformOrigin = new Point(0.5, 0.5);
        LiveDot.RenderTransform = _dotScale;
    }

    /// <summary>Pulses the status dot (opacity + scale) while the stream is live or reconnecting.</summary>
    private void SetPulsing(bool on)
    {
        if (_dotScale is null) return;
        if (on)
        {
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            var dur = new Duration(TimeSpan.FromMilliseconds(750));
            var op = new DoubleAnimation(1.0, 0.3, dur)
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease };
            var sc = new DoubleAnimation(1.0, 1.35, dur)
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = ease };
            LiveDot.BeginAnimation(OpacityProperty, op);
            _dotScale.BeginAnimation(ScaleTransform.ScaleXProperty, sc);
            _dotScale.BeginAnimation(ScaleTransform.ScaleYProperty, sc);
        }
        else
        {
            LiveDot.BeginAnimation(OpacityProperty, null);
            _dotScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _dotScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            LiveDot.Opacity = 1;
            _dotScale.ScaleX = _dotScale.ScaleY = 1;
        }
    }

    /// <summary>Parks the stream window hidden directly behind this control panel, so DWM keeps
    /// compositing it and its live preview works even before it is routed to a display. Falls back
    /// to off-screen parking if the panel is minimized or too small to cover it.</summary>
    private void ParkStreamBehindPanel()
    {
        if (_stream is null) return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || WindowState == WindowState.Minimized ||
            !NativeMethods.GetWindowRect(hwnd, out var r))
        {
            _stream.ShowParked();
            return;
        }

        const int inset = 24;   // stay strictly inside the panel so rounded corners never reveal it
        var rect = new NativeMethods.RECT
        {
            Left = r.Left + inset, Top = r.Top + inset,
            Right = r.Right - inset, Bottom = r.Bottom - inset,
        };
        if (rect.Width < 200 || rect.Height < 150) { _stream.ShowParked(); return; }
        _stream.ShowParkedBehind(rect, hwnd);
    }

    /// <summary>Keeps the parked (preview-only) stream window aligned behind the panel as it moves.</summary>
    private void SyncParkedStream()
    {
        if (_stream is not null && _layout.StreamDisplayIndex < 0 && WindowState != WindowState.Minimized)
            ParkStreamBehindPanel();
    }

    private void EnsureStreamWindow()
    {
        if (_stream is not null) return;
        _stream = new StreamWindow();
        _streamSurface = new StreamSurface(_stream);
        _stream.SetAlwaysOnTop(StreamOnTopToggle.IsChecked == true);
        _stream.SetResilient(_settings.ResilientBuffering);
        _stream.LogMessage += line => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            AddLog(LogEntry.FromMpvLevel(line.Level),
                   string.IsNullOrWhiteSpace(line.Prefix) ? "mpv" : line.Prefix,
                   line.Text)));
        _stream.StatusChanged += status =>
        {
            switch (status)
            {
                case Player.PlaybackStatus.Live:
                    StatusText.Text = "Live."; SetLive("Live", LiveBrush, pulse: true);
                    AddLog(LogLevel.Info, "app", "Playback is live."); break;
                case Player.PlaybackStatus.Reconnecting:
                    StatusText.Text = "Reconnecting…"; SetLive("Reconnecting", WarnBrush, pulse: true); break;
                case Player.PlaybackStatus.Ended:
                    StatusText.Text = "Stream ended."; SetLive("Idle", IdleBrush); break;
            }
            RefreshStage();
        };
        _stream.Closed += (_, _) =>
        {
            if (_streamSurface is not null) _layout.Remove(_streamSurface.Key);
            _stream = null;
            _streamSurface = null;
            StopButton.IsEnabled = false;
            MoveButton.IsEnabled = false;
            UpdatePreviewSource();
            RefreshStage();
        };
    }

    // ---- View tabs + stream preview ----

    private void ViewTab_Checked(object sender, RoutedEventArgs e)
    {
        if (DashboardBody is null || PreviewBody is null || LogsBody is null) return;  // during parse
        _view = PreviewTab.IsChecked == true ? ViewMode.Preview
              : LogsTab.IsChecked == true ? ViewMode.Logs
              : ViewMode.Dashboard;
        DashboardBody.Visibility = _view == ViewMode.Dashboard ? Visibility.Visible : Visibility.Collapsed;
        PreviewBody.Visibility = _view == ViewMode.Preview ? Visibility.Visible : Visibility.Collapsed;
        LogsBody.Visibility = _view == ViewMode.Logs ? Visibility.Visible : Visibility.Collapsed;
        UpdateAllThumbnails();
        if (_view == ViewMode.Logs) ScrollLogsToEnd();
    }

    // ---- Diagnostics log ----

    private void AddLog(LogLevel level, string source, string message)
    {
        if (string.IsNullOrEmpty(message)) return;
        _logs.Add(new LogEntry { Level = level, Source = source, Message = message });
        if (_logs.Count > MaxLogEntries) _logs.RemoveAt(0);
        if (_view == ViewMode.Logs) ScrollLogsToEnd();
    }

    private void ScrollLogsToEnd()
    {
        if (AutoScrollToggle?.IsChecked == true && _logs.Count > 0)
            LogsList.ScrollIntoView(_logs[^1]);
    }

    private void CopyLogs_Click(object sender, RoutedEventArgs e)
    {
        if (_logs.Count == 0) { StatusText.Text = "No log to copy."; return; }
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, _logs.Select(l => l.Line)));
            StatusText.Text = $"Copied {_logs.Count} log lines.";
        }
        catch (Exception ex) { StatusText.Text = "Copy failed: " + ex.Message; }
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        _logs.Clear();
        StatusText.Text = "Log cleared.";
    }

    private void SaveLogs_Click(object sender, RoutedEventArgs e)
    {
        if (_logs.Count == 0) { StatusText.Text = "No log to save."; return; }
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"streamorchestrator-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            Filter = "Text log (*.txt)|*.txt|All files (*.*)|*.*",
            DefaultExt = ".txt",
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            System.IO.File.WriteAllLines(dlg.FileName, _logs.Select(l => l.Line));
            StatusText.Text = $"Saved {_logs.Count} log lines to {dlg.FileName}";
        }
        catch (Exception ex) { StatusText.Text = "Save failed: " + ex.Message; }
    }

    /// <summary>Sends the live stream fullscreen to a display (Tag = display index).</summary>
    private void SendStream_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out var index)) return;
        if (_streamSurface is null) { StatusText.Text = "Press Play first."; return; }
        if (_layout.DisplayAt(index) is null) { StatusText.Text = $"Display {index + 1} is not available."; return; }

        _layout.AssignToDisplay(index, _streamSurface);
        MoveButton.IsEnabled = _layout.MonitorCount >= 2;
        StatusText.Text = $"Stream live on Display {index + 1}.";
        AddLog(LogLevel.Info, "app", $"Stream routed to Display {index + 1}.");
        RefreshStage();
    }

    /// <summary>Pulls the stream off the displays, keeping it decoding as a preview source.</summary>
    private void StreamPreviewOnly_Click(object sender, RoutedEventArgs e)
    {
        if (_stream is null || _streamSurface is null) return;
        _layout.Remove(_streamSurface.Key);
        ParkStreamBehindPanel();
        MoveButton.IsEnabled = false;
        StatusText.Text = "Stream pulled back to preview only.";
        AddLog(LogLevel.Info, "app", "Stream pulled back to preview only.");
        RefreshStage();
    }

    /// <summary>Points the Preview view's thumbnail at the stream (or clears it) and toggles the hint.</summary>
    private void UpdatePreviewSource()
    {
        bool playing = _stream is not null;
        _previewStream?.SetSource(playing ? _stream!.Handle : IntPtr.Zero);
        if (PreviewEmpty is not null)
            PreviewEmpty.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
        UpdateThumbnailLayout();
    }

    /// <summary>Enables/disables the stream routing controls and updates the Preview status line.</summary>
    private void UpdateStreamControls()
    {
        if (StreamToD1 is null) return;   // during parse

        bool playing = _stream is not null;
        bool d1 = _layout.DisplayAt(0) is not null;
        bool d2 = _layout.DisplayAt(1) is not null;
        bool routed = _layout.StreamDisplayIndex >= 0;

        StreamToD1.IsEnabled = PvToD1.IsEnabled = playing && d1;
        StreamToD2.IsEnabled = PvToD2.IsEnabled = playing && d2;
        PvPreviewOnly.IsEnabled = playing && routed;

        PreviewInfo.Text = !playing ? "Not playing"
            : routed ? $"Live on Display {_layout.StreamDisplayIndex + 1}"
            : "Preview only (not on a display)";
    }

    // ---- The two-display stage + live previews ----

    private void RefreshStage()
    {
        UpdateCard(0, _layout.DisplayAt(0), _layout.OccupantAt(0),
            Disp1Badge, Disp1BadgeText, Disp1Res, Disp1Occ, Disp1OccDot, Disp1Empty, null);
        UpdateCard(1, _layout.DisplayAt(1), _layout.OccupantAt(1),
            Disp2Badge, Disp2BadgeText, Disp2Res, Disp2Occ, Disp2OccDot, Disp2Empty, Disp2Card);
        UpdateStreamControls();
        UpdateThumbnailLayout();
    }

    private void UpdateCard(int index, MonitorInfo? monitor, ISurface? occupant,
        Border badge, TextBlock badgeText, TextBlock res, TextBlock occ, System.Windows.Shapes.Ellipse occDot,
        TextBlock empty, Border? card)
    {
        bool connected = monitor is not null;
        if (card is not null) { card.Opacity = connected ? 1.0 : 0.5; card.IsEnabled = connected; }

        if (!connected)
        {
            badgeText.Text = "not connected";
            res.Text = "-";
            occ.Text = "No display";
            occDot.Fill = IdleBrush;
            empty.Text = "Not connected";
            empty.Visibility = Visibility.Visible;
            return;
        }

        badgeText.Text = monitor!.IsPrimary ? "primary" : "extend";
        badge.Background = new SolidColorBrush(monitor.IsPrimary
            ? Color.FromRgb(0x12, 0x24, 0x22) : Color.FromRgb(0x25, 0x2A, 0x2F));
        badgeText.Foreground = monitor.IsPrimary ? LiveBrush : new SolidColorBrush(Color.FromRgb(0xAE, 0xB4, 0xBA));
        res.Text = $"{monitor.Width}×{monitor.Height}";

        if (occupant is null)
        {
            occ.Text = "Empty";
            occDot.Fill = IdleBrush;
            empty.Text = "No signal";
            empty.Visibility = Visibility.Visible;
        }
        else
        {
            occ.Text = occupant.Name;
            occDot.Fill = occupant.IsStream ? LiveBrush : new SolidColorBrush(Color.FromRgb(0xAE, 0xB4, 0xBA));
            empty.Visibility = Visibility.Collapsed;
        }

        var thumb = index == 0 ? _preview0 : _preview1;
        thumb?.SetSource(occupant?.PreviewHandle ?? IntPtr.Zero);
    }

    private void Preview_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateThumbnailLayout();

    private void UpdateAllThumbnails()
    {
        UpdateThumbnailLayout();
        UpdateSourceThumbnails();
    }

    private void UpdateThumbnailLayout()
    {
        bool minimized = WindowState == WindowState.Minimized;

        // Dashboard card previews: only while the dashboard view is showing.
        bool cards = _view == ViewMode.Dashboard && !minimized;
        PlaceThumbnail(_preview0, Disp1Preview, cards && _layout.DisplayAt(0) is not null);
        PlaceThumbnail(_preview1, Disp2Preview, cards && _layout.DisplayAt(1) is not null);

        // Full feed preview: only in the Preview view, while a stream is playing.
        PlaceThumbnail(_previewStream, PreviewScreen, _view == ViewMode.Preview && !minimized && _stream is not null);
    }

    private void SourcesScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateSourceThumbnails();

    private void Splitter_DragDelta(object sender, DragDeltaEventArgs e) => UpdateAllThumbnails();

    private void ScheduleSourceThumbs() =>
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(UpdateSourceThumbnails));

    /// <summary>Keeps a live DWM preview on each visible source row, clipped to the list's viewport.</summary>
    private void UpdateSourceThumbnails()
    {
        if (!IsLoaded || WindowList is null || _rowThumbs is null) return;

        var destHwnd = new WindowInteropHelper(this).Handle;
        bool suspended = _view != ViewMode.Dashboard || _overlayOpen || WindowState == WindowState.Minimized || !IsVisible;
        var viewport = GetPhysicalRect(SourcesScroll);

        var liveHandles = new HashSet<IntPtr>();
        foreach (var obj in WindowList.Items)
        {
            if (obj is not WindowItem item || item.Handle == IntPtr.Zero) continue;
            liveHandles.Add(item.Handle);

            if (!_rowThumbs.TryGetValue(item.Handle, out var thumb))
            {
                thumb = new WindowThumbnail(destHwnd);
                _rowThumbs[item.Handle] = thumb;
            }
            thumb.SetSource(item.Handle);

            var tile = FindRowPreview(WindowList.ItemContainerGenerator.ContainerFromItem(obj));
            if (suspended || tile is null)
            {
                thumb.Hide();
                continue;
            }

            var rect = GetPhysicalRect(tile);
            // Only show rows fully inside the scrolling viewport so previews don't spill over the list.
            bool inView = rect.Width > 2 && rect.Height > 2 &&
                          rect.Top >= viewport.Top - 1 && rect.Bottom <= viewport.Bottom + 1;
            thumb.Place(rect, inView);
        }

        // Drop previews for rows that are no longer present.
        foreach (var handle in _rowThumbs.Keys.Where(h => !liveHandles.Contains(h)).ToList())
        {
            _rowThumbs[handle].Dispose();
            _rowThumbs.Remove(handle);
        }
    }

    private static Border? FindRowPreview(DependencyObject? container)
    {
        if (container is null) return null;
        if (container is Border { Tag: "rowpreview" } b) return b;
        int count = VisualTreeHelper.GetChildrenCount(container);
        for (int i = 0; i < count; i++)
        {
            var found = FindRowPreview(VisualTreeHelper.GetChild(container, i));
            if (found is not null) return found;
        }
        return null;
    }

    private void PlaceThumbnail(WindowThumbnail? thumb, FrameworkElement region, bool cardActive)
    {
        if (thumb is null) return;
        var rect = GetPhysicalRect(region);
        bool visible = thumb.HasSource && cardActive && !_overlayOpen && IsVisible
                       && rect.Width > 2 && rect.Height > 2;
        thumb.Place(rect, visible);
    }

    private NativeMethods.RECT GetPhysicalRect(FrameworkElement el)
    {
        var src = PresentationSource.FromVisual(this);
        if (src?.CompositionTarget is null || el.ActualWidth <= 0 || el.ActualHeight <= 0)
            return default;

        var m = src.CompositionTarget.TransformToDevice;
        var tl = el.TranslatePoint(new Point(0, 0), this);
        var br = el.TranslatePoint(new Point(el.ActualWidth, el.ActualHeight), this);
        var p0 = m.Transform(tl);
        var p1 = m.Transform(br);
        return new NativeMethods.RECT
        {
            Left = (int)Math.Round(p0.X),
            Top = (int)Math.Round(p0.Y),
            Right = (int)Math.Round(p1.X),
            Bottom = (int)Math.Round(p1.Y),
        };
    }
}
