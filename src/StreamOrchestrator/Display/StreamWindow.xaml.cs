using System.Windows;
using System.Windows.Interop;
using StreamOrchestrator.Interop;
using StreamOrchestrator.Player;

namespace StreamOrchestrator.Display;

/// <summary>
/// Borderless window that carries the libmpv video surface and can be placed fullscreen on any
/// monitor. This is the movable/swappable "stream" surface.
/// </summary>
public partial class StreamWindow : Window
{
    private readonly MpvHost _host = new();
    private readonly MpvPlayer _player = new();
    private bool _playerReady;
    private string? _pendingUrl;

    /// <summary>Raised on the UI thread when playback status changes (live / reconnecting / ended).</summary>
    public event Action<PlaybackStatus>? StatusChanged;

    /// <summary>Raised from a background thread for each libmpv/player log line; marshal to the UI.</summary>
    public event Action<MpvLogLine>? LogMessage;

    public StreamWindow()
    {
        InitializeComponent();
        _host.HostReady += OnHostReady;
        _player.StatusChanged += s => Dispatcher.BeginInvoke(() =>
        {
            ApplySignalBars(s);
            StatusChanged?.Invoke(s);
        });
        _player.LogMessage += l => LogMessage?.Invoke(l);   // raw (background thread); caller marshals
        VideoContainer.Children.Add(_host);
    }

    private void OnHostReady(IntPtr hwnd)
    {
        Dispatcher.Invoke(() =>
        {
            _player.Initialize(hwnd);
            _playerReady = true;
            if (_pendingUrl is not null)
            {
                _player.Open(_pendingUrl);
                _pendingUrl = null;
            }
        });
    }

    /// <summary>Starts (or replaces) playback; queues until the player is initialized.</summary>
    public void Open(string url)
    {
        ShowBars(false);   // ensure the video host is visible so (re)binding works and bars are cleared
        if (_playerReady) _player.Open(url);
        else _pendingUrl = url;
    }

    /// <summary>Shows SMPTE colour bars (video host hidden) while the feed is not live, per status.</summary>
    private void ApplySignalBars(PlaybackStatus status)
    {
        switch (status)
        {
            case PlaybackStatus.Live:
                ShowBars(false);
                break;
            case PlaybackStatus.Reconnecting:
                ShowBars(true, "RECONNECTING", "Signal lost, retrying...");
                break;
            case PlaybackStatus.Ended:
                ShowBars(true, "NO SIGNAL", "Stream ended");
                break;
        }
    }

    /// <summary>Toggles the colour-bars overlay. When shown, the mpv host is collapsed so the bars
    /// (and their mirror in the control panel's previews) are visible instead of a black frame.</summary>
    private void ShowBars(bool show, string? text = null, string? sub = null)
    {
        if (show)
        {
            if (text is not null) BarsText.Text = text;
            BarsSub.Text = sub ?? string.Empty;
            BarsLayer.Visibility = Visibility.Visible;
            _host.Visibility = Visibility.Collapsed;
        }
        else
        {
            BarsLayer.Visibility = Visibility.Collapsed;
            _host.Visibility = Visibility.Visible;
        }
    }

    public void Stop()
    {
        _pendingUrl = null;
        if (_playerReady) _player.Stop();
    }

    /// <summary>Places the window fullscreen (borderless) on the given monitor.</summary>
    public void ShowOnMonitor(MonitorInfo monitor)
    {
        if (!IsVisible) Show();

        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOP,
            monitor.Left, monitor.Top, monitor.Width, monitor.Height,
            NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_FRAMECHANGED);
    }

    /// <summary>
    /// Shows the window parked just off every monitor so it keeps decoding and can be mirrored
    /// into the control panel as a live preview, without occupying a physical display. DWM still
    /// composites off-screen (but non-minimized) windows, so the thumbnail stays live.
    /// </summary>
    public void ShowParked()
    {
        if (!IsVisible) Show();

        var hwnd = new WindowInteropHelper(this).EnsureHandle();

        // Top-right corner, one pixel past the right edge of the virtual desktop.
        int vx = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int vy = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int vw = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        const int w = 1280, h = 720;
        int x = vx + Math.Max(vw, w) + 1;  // guaranteed clear of every monitor

        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_BOTTOM,
            x, vy, w, h,
            NativeMethods.SWP_SHOWWINDOW | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
    }

    /// <summary>
    /// Parks the window on-screen but directly behind another window (the control panel), so it stays
    /// composited by DWM (and therefore mirrorable as a live preview) while remaining hidden from view.
    /// A fully off-screen window has no live DWM surface, which is why <see cref="ShowParked"/> alone
    /// previews as black until the stream is routed to a display.
    /// </summary>
    internal void ShowParkedBehind(NativeMethods.RECT rect, IntPtr behind)
    {
        if (!IsVisible) Show();

        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        NativeMethods.SetWindowPos(hwnd, behind,
            rect.Left, rect.Top, rect.Width, rect.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    /// <summary>The window handle (valid once shown), for live DWM previews.</summary>
    public IntPtr Handle => new WindowInteropHelper(this).Handle;

    /// <summary>Keeps the stream above other windows on its monitor (e.g. over a presentation).</summary>
    public void SetAlwaysOnTop(bool onTop) => Topmost = onTop;

    /// <summary>Selects buffered (drop-resistant) or zero-buffer playback; applied on the next Open.</summary>
    public void SetResilient(bool on) => _player.SetResilient(on);

    public void ShutDown()
    {
        _player.Dispose();
        Close();
    }
}
