using System;

namespace DiscImageStudio.Dvd.PostProcessing;

// Work is reported by the writer (not by queued reads), then by verification
// and decompression. Smooth changes in throughput without extrapolating a stall.
internal sealed class SetupTimeEstimate
{
    private double lastTime, lastValue, secondsPerPercent;

    internal string? Remaining(double elapsed, double value)
    {
        if (value <= 0 || value >= 100 || elapsed < 1) return null;
        if (value > lastValue && elapsed > lastTime)
        {
            double sample = (elapsed - lastTime) / (value - lastValue);
            bool newPhase = lastValue < 80 && value >= 80 || lastValue < 85 && value >= 85;
            double weight = secondsPerPercent == 0 ? 1 : newPhase ? 0.5 : 0.2;
            secondsPerPercent += weight * (sample - secondsPerPercent);
            lastTime = elapsed;
            lastValue = value;
        }
        if (secondsPerPercent <= 0 || elapsed - lastTime > 6) return null;
        int seconds = (int)Math.Min(359999, Math.Max(1, Math.Ceiling((100 - value) * secondsPerPercent - (elapsed - lastTime))));
        return "预计剩余 " + (seconds >= 3600 ? (seconds / 3600).ToString("00") + ":" : "")
            + (seconds / 60 % 60).ToString("00") + ":" + (seconds % 60).ToString("00");
    }
}
