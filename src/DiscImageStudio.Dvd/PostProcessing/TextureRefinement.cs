using System.Numerics;

namespace DiscImageStudio.Dvd.PostProcessing;

internal static partial class SectorPlacement
{
    internal readonly record struct Refinement(double Before, double After, int Passes, int Changes);

    private struct Cell
    {
        private double r, g, b;
        private readonly double Error()
        {
            double luminance = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            return r * r + g * g + b * b + 2 * luminance * luminance;
        }
        internal double Add(Vector3 delta)
        {
            double old = Error();
            r += delta.X;
            g += delta.Y;
            b += delta.Z;
            return Error() - old;
        }
    }
}
