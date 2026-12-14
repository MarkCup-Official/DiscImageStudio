using System.Diagnostics;
using DiscImageStudio.Core;

namespace DiscImageStudio.Dvd.PostProcessing;

internal sealed class PostProcessProgress(IProgress<DiscJobProgress>? sink)
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private int _lastPercent = -1;
    private string? _lastStage;

    internal void Report(string stage, string message, double from, double to,
        long completed = 0, long total = 1)
    {
        if (sink is null)
            return;
        double fraction = from + (to - from) * Math.Clamp((double)completed / total, 0, 1);
        // A compressed table may need a second placement pass.
        int percent = (int)(fraction * 100);
        if (percent < _lastPercent) return;
        if (stage == _lastStage && percent <= _lastPercent)
            return;
        _lastStage = stage;
        _lastPercent = percent;
        sink.Report(new DiscJobProgress(DvdDiscModule.ModuleId, stage, message, fraction,
            completed, total, Stopwatch.GetElapsedTime(_started)));
    }
}
