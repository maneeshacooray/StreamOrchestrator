using System.Text;
using StreamOrchestrator.Interop;

namespace StreamOrchestrator.Windows;

/// <summary>A running presentation slide show, with its Presenter View window when one exists.</summary>
/// <param name="ShowHandle">The full-screen slide-show window (what the audience sees).</param>
/// <param name="PresenterHandle">The Presenter View window, or <see cref="IntPtr.Zero"/> if none is open.</param>
/// <param name="ProcessId">The owning presentation-app process.</param>
/// <param name="Title">A human label for the show.</param>
public sealed record SlideShow(IntPtr ShowHandle, IntPtr PresenterHandle, uint ProcessId, string Title)
{
    /// <summary>True when a Presenter View window exists that we can move to the primary display.</summary>
    public bool HasPresenterView => PresenterHandle != IntPtr.Zero;
}

/// <summary>
/// Detects <b>active slide shows</b> (not merely presentation apps) by Win32 window class.
/// PowerPoint names the full-screen show window <c>screenClass</c> and the Presenter View window
/// <c>PodiumParent</c>; both belong to the same POWERPNT process, so we pair them by PID.
/// This is dependency-free (no Office COM interop) and works inside the self-contained build.
/// </summary>
public static class SlideShowDetector
{
    // PowerPoint's full-screen slide-show window.
    private const string ShowClass = "screenClass";
    // PowerPoint's Presenter View window.
    private const string PresenterClass = "PodiumParent";

    public static IReadOnlyList<SlideShow> GetSlideShows()
    {
        var shows = new List<(IntPtr Handle, uint Pid, string Title)>();
        var presenters = new List<(IntPtr Handle, uint Pid)>();
        var cls = new StringBuilder(64);
        var title = new StringBuilder(512);

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd)) return true;

            cls.Clear();
            NativeMethods.GetClassName(hwnd, cls, cls.Capacity);
            var className = cls.ToString();

            bool isShow = string.Equals(className, ShowClass, StringComparison.Ordinal);
            bool isPresenter = string.Equals(className, PresenterClass, StringComparison.Ordinal);
            if (!isShow && !isPresenter) return true;

            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);

            if (isShow)
            {
                title.Clear();
                NativeMethods.GetWindowText(hwnd, title, title.Capacity);
                var t = title.ToString();
                if (string.IsNullOrWhiteSpace(t)) t = "PowerPoint slide show";
                shows.Add((hwnd, pid, t));
            }
            else
            {
                presenters.Add((hwnd, pid));
            }
            return true;
        }, IntPtr.Zero);

        var result = new List<SlideShow>(shows.Count);
        foreach (var show in shows)
        {
            // Pair with a Presenter View from the same process (at most one per instance in practice).
            var match = presenters.FirstOrDefault(p => p.Pid == show.Pid);
            result.Add(new SlideShow(show.Handle, match.Handle, show.Pid, show.Title));
        }
        return result;
    }
}
