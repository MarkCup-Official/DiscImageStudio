using System.Numerics;
using DvdImageSolver.Encoding;

namespace DiscImageStudio.Dvd.PostProcessing;

/// <summary>Estimates the DVD RGBK reference-view response of a payload-only sync frame.</summary>
internal static class RgbkTextureResponse
{
    private const int WordsPerFrame = EfmPlusEncoder.BytesPerSyncFrame;
    private const int BitsPerWord = 16;
    private const int Regions = 4;
    private const int FramesPerRegion = DrawingTexture.Frames / Regions;
    private const float SignatureScale = 31f / 4.5f;

    // The RGBK DVD recipes peak near 609, 546 and 452 nm at the generator's reference angle.
    // Integrate the peak and its two neighboring frequency samples across each band.
    private static readonly Vector3 Frequencies = new(7f / 80, 25f / 256, 17f / 144);
    private static readonly BandProjection[] Bands = [CreateProjection(-1), CreateProjection(0), CreateProjection(1)];
    private static readonly FrameCalibration[] Calibrations = Enumerable.Range(0, DrawingTexture.Frames)
        .Select(CreateCalibration).ToArray();
    private static readonly Vector3[] RecipeResponses =
        [FromAreas(Vector3.UnitX), FromAreas(Vector3.UnitY), FromAreas(Vector3.UnitZ), FromAreas(Vector3.Zero)];

    internal static Vector3 Frame(byte[] data, int offset, byte[] mask, int frame)
    {
        int recipe = DrawingTexture.RgbkFrame(data, offset, mask, frame);
        if (recipe >= 0)
            return RecipeResponses[recipe];

        int start = DrawingTexture.FrameStart[frame];
        int count = DrawingTexture.FrameStart[frame + 1] - start;
        Span<byte> symbols = stackalloc byte[WordsPerFrame];
        for (int i = 0; i < count; i++)
            symbols[i] = (byte)(data[offset + start + i] ^ mask[start + i]);
        return FromAreas(Calibrations[frame].Areas(Measure(symbols[..count])));
    }

    /// <summary>Compacts four consecutive frame-area averages for the sector candidate index.</summary>
    internal static ulong Describe(byte[] data, int offset, byte[] mask, bool samplePayload)
    {
        ulong signature = 0;
        for (int region = 0; region < Regions; region++)
        {
            Vector3 mix = default;
            int first = region * FramesPerRegion;
            int stride = samplePayload ? 2 : 1;
            for (int frame = first; frame < first + FramesPerRegion; frame += stride)
                mix += Frame(data, offset, mask, frame);
            mix *= (float)stride / FramesPerRegion;
            ulong packed = Quantize(mix.X) | (Quantize(mix.Y) << 5) | (Quantize(mix.Z) << 10);
            signature |= packed << (region * 15);
        }
        return signature;
    }

    internal static int Distance(ulong before, ulong after)
    {
        int distance = 0;
        for (int component = 0; component < Regions * 3; component++)
        {
            int delta = (int)(before & 31) - (int)(after & 31);
            distance += delta * delta;
            before >>= 5;
            after >>= 5;
        }
        return distance;
    }

    private static ulong Quantize(float component)
        => (uint)Math.Clamp((int)MathF.Round(component * SignatureScale), 0, 31);

    private static Vector3 FromAreas(Vector3 areas)
    {
        (double r, double g, double b) = DvdRgbkColorMap.AreaResponse(areas.X, areas.Y, areas.Z);
        return new Vector3((float)r, (float)g, (float)b);
    }

    private static Vector3 Measure(ReadOnlySpan<byte> symbols)
    {
        // Follow the EFMPlus main-table state and continuous NRZI polarity across the user bytes.
        // Drive-selected substitutions and the non-payload portion of the frame are outside this estimate.
        Span<int> words = stackalloc int[WordsPerFrame];
        int state = 0;
        int sign = 1;
        for (int i = 0; i < symbols.Length; i++)
        {
            int index = symbols[i] * 4 + state;
            words[i] = sign * (index + 1);
            sign *= BandProjection.WordSigns[index];
            state = EfmPlusTables.MainNextStates[index] - 1;
        }
        Vector3 energy = default;
        foreach (BandProjection band in Bands)
            energy += band.Power(words[..symbols.Length]);
        float length = symbols.Length * BitsPerWord;
        return energy / (Bands.Length * length * length);
    }

    private static BandProjection CreateProjection(int offset)
        => new(Frequencies + new Vector3((float)offset / (WordsPerFrame * BitsPerWord)));

    private static FrameCalibration CreateCalibration(int frame)
    {
        Vector3 dark = Measure(DvdRgbkStreamingGenerator.PayloadFrameTexture(frame, 3));
        Vector3 red = Measure(DvdRgbkStreamingGenerator.PayloadFrameTexture(frame, 0)) - dark;
        Vector3 green = Measure(DvdRgbkStreamingGenerator.PayloadFrameTexture(frame, 1)) - dark;
        Vector3 blue = Measure(DvdRgbkStreamingGenerator.PayloadFrameTexture(frame, 2)) - dark;
        Vector3 inverseR = Vector3.Cross(green, blue);
        float determinant = Vector3.Dot(red, inverseR);
        return new FrameCalibration(dark, inverseR / determinant, Vector3.Cross(blue, red) / determinant,
            Vector3.Cross(red, green) / determinant);
    }

    private readonly record struct FrameCalibration(Vector3 Dark, Vector3 InverseR, Vector3 InverseG, Vector3 InverseB)
    {
        internal Vector3 Areas(Vector3 energy)
        {
            Vector3 delta = energy - Dark;
            Vector3 areas = Vector3.Max(Vector3.Zero, new Vector3(Vector3.Dot(delta, InverseR),
                Vector3.Dot(delta, InverseG), Vector3.Dot(delta, InverseB)));
            return areas / Math.Max(1, areas.X + areas.Y + areas.Z);
        }
    }

    private sealed class BandProjection
    {
        internal static readonly int[] WordSigns = EfmPlusTables.MainWords
            .Select(word => (BitOperations.PopCount(word) & 1) == 0 ? 1 : -1).ToArray();
        private readonly (Vector3 Cos, Vector3 Sin)[] _phase = new (Vector3, Vector3)[WordsPerFrame];
        private readonly (Vector3 Real, Vector3 Imaginary)[] _words =
            new (Vector3, Vector3)[EfmPlusTables.MainWords.Length];

        internal BandProjection(Vector3 frequencies)
        {
            for (int i = 0; i < _phase.Length; i++)
                _phase[i] = Phasor(frequencies * (i * BitsPerWord));
            Span<(Vector3 Cos, Vector3 Sin)> bitPhase = stackalloc (Vector3, Vector3)[BitsPerWord];
            for (int bit = 0; bit < bitPhase.Length; bit++)
                bitPhase[bit] = Phasor(frequencies * bit);
            for (int index = 0; index < _words.Length; index++)
            {
                ushort word = EfmPlusTables.MainWords[index];
                Vector3 real = default, imaginary = default;
                int level = 1;
                for (int bit = 0; bit < BitsPerWord; bit++)
                {
                    if ((word & (1 << (BitsPerWord - bit - 1))) != 0)
                        level = -level;
                    (Vector3 cos, Vector3 sin) = bitPhase[bit];
                    real += cos * level;
                    imaginary += sin * level;
                }
                _words[index] = (real, imaginary);
            }
        }

        internal Vector3 Power(ReadOnlySpan<int> words)
        {
            Vector3 real = default, imaginary = default;
            for (int i = 0; i < words.Length; i++)
            {
                int signedIndex = words[i];
                float sign = signedIndex < 0 ? -1 : 1;
                (Vector3 r, Vector3 j) = _words[Math.Abs(signedIndex) - 1];
                (Vector3 cos, Vector3 sin) = _phase[i];
                real += (r * cos - j * sin) * sign;
                imaginary += (r * sin + j * cos) * sign;
            }
            return real * real + imaginary * imaginary;
        }

        private static (Vector3 Cos, Vector3 Sin) Phasor(Vector3 cycles)
        {
            Vector3 angle = cycles * MathF.Tau;
            (float sinX, float cosX) = MathF.SinCos(angle.X);
            (float sinY, float cosY) = MathF.SinCos(angle.Y);
            (float sinZ, float cosZ) = MathF.SinCos(angle.Z);
            return (new Vector3(cosX, cosY, cosZ), new Vector3(sinX, sinY, sinZ));
        }
    }
}
