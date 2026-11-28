using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace StreamOrchestrator.Windows;

/// <summary>Bindable row for the detected-windows list; survives auto-refresh so the user's
/// "track" selection is preserved while titles update.</summary>
public sealed class WindowItem : INotifyPropertyChanged
{
    public IntPtr Handle { get; }
    public string ProcessName { get; }

    private string _title;
    private bool _isTracked;
    private bool _isSlideShow;
    private IntPtr _presenterHandle;

    public WindowItem(IntPtr handle, string title, string processName)
    {
        Handle = handle;
        _title = title;
        ProcessName = processName;
    }

    /// <summary>True when the owning app looks like a presentation/document/browser.</summary>
    public bool IsPresentationApp => PresentationFilter.IsPresentation(ProcessName);

    /// <summary>True when this window is an active slide show (not just a presentation app window).</summary>
    public bool IsSlideShow
    {
        get => _isSlideShow;
        set => Set(ref _isSlideShow, value);
    }

    /// <summary>Handle of this show's Presenter View window, or <see cref="IntPtr.Zero"/> if none.</summary>
    public IntPtr PresenterHandle
    {
        get => _presenterHandle;
        set
        {
            if (Set(ref _presenterHandle, value)) OnPropertyChanged(nameof(HasPresenterView));
        }
    }

    /// <summary>True when a Presenter View window exists that can be moved to the primary display.</summary>
    public bool HasPresenterView => _presenterHandle != IntPtr.Zero;

    public string Title
    {
        get => _title;
        set => Set(ref _title, value);
    }

    /// <summary>User has marked this window for cycling.</summary>
    public bool IsTracked
    {
        get => _isTracked;
        set => Set(ref _isTracked, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged(string? name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
