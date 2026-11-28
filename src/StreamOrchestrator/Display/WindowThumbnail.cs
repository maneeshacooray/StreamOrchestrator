using StreamOrchestrator.Interop;

namespace StreamOrchestrator.Display;

/// <summary>
/// One live DWM thumbnail: mirrors a source window into a rectangle of a destination window.
/// Preserves the source's aspect ratio inside the target box (letterboxed, centered).
/// </summary>
internal sealed class WindowThumbnail : IDisposable
{
    private readonly IntPtr _dest;
    private IntPtr _thumb;
    private IntPtr _source;

    public WindowThumbnail(IntPtr destination) => _dest = destination;

    public bool HasSource => _source != IntPtr.Zero && _thumb != IntPtr.Zero;

    /// <summary>Points the thumbnail at a new source window (or <see cref="IntPtr.Zero"/> to clear).</summary>
    public void SetSource(IntPtr source)
    {
        if (source == _source && _thumb != IntPtr.Zero) return;
        Release();
        if (source != IntPtr.Zero && _dest != IntPtr.Zero &&
            DwmInterop.DwmRegisterThumbnail(_dest, source, out var thumb) == 0)
            _thumb = thumb;
        _source = source;
    }

    /// <summary>Positions the thumbnail inside <paramref name="box"/> (physical pixels, client coords).</summary>
    public void Place(NativeMethods.RECT box, bool visible)
    {
        if (_thumb == IntPtr.Zero) return;

        var rc = box;
        if (visible &&
            DwmInterop.DwmQueryThumbnailSourceSize(_thumb, out var sz) == 0 && sz.cx > 0 && sz.cy > 0)
            rc = Fit(box, sz.cx, sz.cy);

        var props = new DwmInterop.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = DwmInterop.DWM_TNP_RECTDESTINATION | DwmInterop.DWM_TNP_VISIBLE |
                      DwmInterop.DWM_TNP_OPACITY | DwmInterop.DWM_TNP_SOURCECLIENTAREAONLY,
            rcDestination = rc,
            opacity = 255,
            fVisible = visible,
            fSourceClientAreaOnly = true,
        };
        DwmInterop.DwmUpdateThumbnailProperties(_thumb, ref props);
    }

    public void Hide()
    {
        if (_thumb == IntPtr.Zero) return;
        var props = new DwmInterop.DWM_THUMBNAIL_PROPERTIES { dwFlags = DwmInterop.DWM_TNP_VISIBLE, fVisible = false };
        DwmInterop.DwmUpdateThumbnailProperties(_thumb, ref props);
    }

    private static NativeMethods.RECT Fit(NativeMethods.RECT box, int sw, int sh)
    {
        int bw = box.Width, bh = box.Height;
        if (bw <= 0 || bh <= 0) return box;
        double scale = Math.Min((double)bw / sw, (double)bh / sh);
        int w = Math.Max(1, (int)(sw * scale));
        int h = Math.Max(1, (int)(sh * scale));
        int x = box.Left + (bw - w) / 2;
        int y = box.Top + (bh - h) / 2;
        return new NativeMethods.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }

    private void Release()
    {
        if (_thumb != IntPtr.Zero)
        {
            DwmInterop.DwmUnregisterThumbnail(_thumb);
            _thumb = IntPtr.Zero;
        }
        _source = IntPtr.Zero;
    }

    public void Dispose() => Release();
}
