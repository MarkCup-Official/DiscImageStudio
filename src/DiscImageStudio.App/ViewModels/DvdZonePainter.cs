using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DiscImageStudio.Dvd;

namespace DiscImageStudio.ViewModels;

/// <summary>One undo entry per changed stroke, independent of mouse event frequency.</summary>
internal sealed class DvdZonePainter
{
    private const int Side = DvdProtectionMask.Size;
    private const int HistoryLimit = 32;
    private readonly List<byte[]> _history = [];
    private byte[] _pixels = new byte[Side * Side];
    private bool _recordNextChange;
    private int _painted;

    internal WriteableBitmap Overlay { get; } = new(Side, Side, 96, 96, PixelFormats.Indexed8,
        new BitmapPalette([Colors.Transparent, Colors.White]));
    internal bool CanUndo => _history.Count > 0;
    internal bool HasPaint => _painted > 0;
    internal DvdProtectionMask? Snapshot() => HasPaint ? new DvdProtectionMask(_pixels) : null;

    private void Remember()
    {
        if (_history.Count == HistoryLimit)
            _history.RemoveAt(0);
        _history.Add((byte[])_pixels.Clone());
    }

    internal bool Paint(Point from, Point to, double radius, double innerRatio, bool erase, bool newStroke)
    {
        if (newStroke)
            _recordNextChange = true;
        int left = Math.Max(0, (int)Math.Floor(Math.Min(from.X, to.X) - radius));
        int top = Math.Max(0, (int)Math.Floor(Math.Min(from.Y, to.Y) - radius));
        int right = Math.Min(Side, (int)Math.Ceiling(Math.Max(from.X, to.X) + radius));
        int bottom = Math.Min(Side, (int)Math.Ceiling(Math.Max(from.Y, to.Y) + radius));
        Vector segment = to - from;
        double lengthSquared = segment.LengthSquared;
        const double outer = Side / 2.0;
        double inner = innerRatio * outer;
        byte value = erase ? (byte)0 : (byte)1;
        bool changed = false;

        // Rasterize a round-ended line segment, not isolated circles at pointer events.
        for (int y = top; y < bottom; y++)
        for (int x = left; x < right; x++)
        {
            int i = y * Side + x;
            if (_pixels[i] == value)
                continue;
            Point pixel = new(x + 0.5, y + 0.5);
            double radial = (pixel - new Point(outer, outer)).LengthSquared;
            if (radial > outer * outer || radial < inner * inner)
                continue;
            Vector delta = pixel - from;
            double t = lengthSquared == 0 ? 0 : Math.Clamp((delta * segment) / lengthSquared, 0, 1);
            if ((delta - t * segment).LengthSquared > radius * radius)
                continue;
            if (_recordNextChange)
            {
                Remember();
                _recordNextChange = false;
            }
            _pixels[i] = value;
            _painted += erase ? -1 : 1;
            changed = true;
        }
        if (changed)
            Overlay.WritePixels(new Int32Rect(left, top, right - left, bottom - top), _pixels, Side, top * Side + left);
        return changed;
    }

    internal void Undo()
    {
        if (!CanUndo)
            return;
        _pixels = _history[^1];
        _history.RemoveAt(_history.Count - 1);
        _painted = _pixels.Count(value => value != 0);
        Overlay.WritePixels(new Int32Rect(0, 0, Side, Side), _pixels, Side, 0);
    }

    internal void Clear()
    {
        if (!HasPaint)
            return;
        Remember();
        Array.Clear(_pixels);
        _painted = 0;
        Overlay.WritePixels(new Int32Rect(0, 0, Side, Side), _pixels, Side, 0);
    }
}
