using StreamOrchestrator.Display;
using StreamOrchestrator.Windows;

namespace StreamOrchestrator.Orchestration;

/// <summary>Something that can be placed fullscreen on a monitor: the stream, or a window.</summary>
public interface ISurface
{
    /// <summary>Stable identity used to detect the same surface across slots.</summary>
    object Key { get; }
    string Name { get; }
    /// <summary>The window handle to show a live preview of, or <see cref="IntPtr.Zero"/> if none.</summary>
    IntPtr PreviewHandle { get; }
    /// <summary>True for the live stream surface (as opposed to an external window).</summary>
    bool IsStream { get; }
    void PlaceOn(MonitorInfo monitor);
}

/// <summary>The live RTSP stream (our borderless <see cref="StreamWindow"/>).</summary>
public sealed class StreamSurface : ISurface
{
    private readonly StreamWindow _window;
    public StreamSurface(StreamWindow window) => _window = window;

    public object Key => _window;
    public string Name => "Live stream";
    public IntPtr PreviewHandle => _window.Handle;
    public bool IsStream => true;
    public void PlaceOn(MonitorInfo monitor) => _window.ShowOnMonitor(monitor);
}

/// <summary>An external presentation/application window.</summary>
public sealed class WindowSurface : ISurface
{
    public IntPtr Handle { get; }
    public WindowSurface(IntPtr handle, string title) { Handle = handle; Name = title; }

    public object Key => Handle;
    public string Name { get; }
    public IntPtr PreviewHandle => Handle;
    public bool IsStream => false;
    public void PlaceOn(MonitorInfo monitor) => WindowMover.MoveToMonitor(Handle, monitor);
}
