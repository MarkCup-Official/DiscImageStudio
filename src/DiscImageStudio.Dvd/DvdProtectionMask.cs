namespace DiscImageStudio.Dvd;

/// <summary>Immutable snapshot of the painted artwork. Nonzero pixels protect the
/// corresponding part of the drawing. Rows run from top to bottom.</summary>
public sealed class DvdProtectionMask
{
    public const int Size = 400;
    private const int Stride = Size + 1;
    private readonly int[] _sums = new int[Stride * Stride];

    public DvdProtectionMask(ReadOnlySpan<byte> pixels)
    {
        if (pixels.Length != Size * Size)
            throw new ArgumentException($"Expected a {Size} × {Size} protection mask.", nameof(pixels));

        // A summed-area table keeps each spiral bounding-box query constant time
        // even after many strokes, holes and erasures.
        for (int y = 0; y < Size; y++)
        {
            int row = 0;
            for (int x = 0; x < Size; x++)
            {
                if (pixels[y * Size + x] != 0)
                    row++;
                int i = (y + 1) * Stride + x + 1;
                _sums[i] = _sums[i - Stride] + row;
            }
        }
    }

    internal bool Intersects(double left, double top, double right, double bottom, out bool filled)
    {
        const double scale = Size / 100.0;
        int x0 = Math.Clamp((int)Math.Floor(left * scale), 0, Size);
        int y0 = Math.Clamp((int)Math.Floor(top * scale), 0, Size);
        int x1 = Math.Clamp((int)Math.Ceiling(right * scale), 0, Size);
        int y1 = Math.Clamp((int)Math.Ceiling(bottom * scale), 0, Size);
        int count = _sums[y1 * Stride + x1] - _sums[y1 * Stride + x0]
                  - _sums[y0 * Stride + x1] + _sums[y0 * Stride + x0];
        filled = count != 0 && count == (x1 - x0) * (y1 - y0);
        return count != 0;
    }
}
