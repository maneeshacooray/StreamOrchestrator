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

    public StreamWindow()
    {
        InitializeComponent();
        _host.HostReady += OnHostReady;
        _player.StatusChanged += s => Dispatcher.BeginInvoke(() => StatusChanged?.Invoke(s));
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
        if (_playerReady) _player.Open(url);
        else _pendingUrl = url;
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

    /// <summary>The window handle (valid once shown), for live DWM previews.</summary>
    public IntPtr Handle => new WindowInteropHelper(this).Handle;

    /// <summary>Keeps the stream above other windows on its monitor (e.g. over a presentation).</summary>
    public void SetAlwaysOnTop(bool onTop) => Topmost = onTop;

    public void ShutDown()
    {
        _player.Dispose();
        Close();
    }
}
