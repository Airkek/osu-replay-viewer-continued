using System;
using System.Collections.Generic;
using System.Globalization;

namespace osu_replay_renderer_netcore.Record;

internal sealed class SegmentPlan
{
    private readonly ulong[] ends;
    private readonly int index;
    private int reached;

    public ulong Start => index == 0 ? 0 : ends[index - 1];
    public ulong End => index == ends.Length ? ulong.MaxValue : ends[index];
    public int Reached => reached;
    public ulong Length(int worker) => ends[worker] - (worker == 0 ? 0 : ends[worker - 1]);

    public SegmentPlan(int workers, int index, double estimatedFrames)
    {
        if (workers is < 2 or > 4 || index < 0 || index > workers)
            throw new ArgumentOutOfRangeException(nameof(index));
        this.index = index;
        ends = new ulong[workers];
        // Later processes have to simulate a longer prefix before they can draw
        for (int i = 1; i < workers; i++)
        {
            double fraction = (double)i / workers;
            ends[i - 1] = checked((ulong)Math.Max(1, Math.Round(estimatedFrames * fraction * (1 + 0.2 * (1 - fraction)))));
        }
        ends[^1] = ulong.MaxValue;
    }

    // Seal all outstanding ranges on the last gameplay frame, including early failures
    public void Advance(ulong nextFrame, bool terminal)
    {
        while (reached < ends.Length && (terminal || ends[reached] == nextFrame))
            ends[reached++] = nextFrame;
    }

    public IEnumerable<string> Manifest(ulong totalFrames, int fps)
    {
        if (reached != ends.Length || totalFrames <= ends[^1] || fps <= 0)
            throw new InvalidOperationException("Incomplete segment timeline");

        yield return "ffconcat version 1.0";
        for (int i = 0; i <= ends.Length; i++)
        {
            ulong frames = i == ends.Length ? totalFrames - ends[^1] : Length(i);
            if (frames == 0) continue;
            yield return $"file part{i}.mp4";
            // MP4 container durations are rounded to milliseconds and accumulate drift
            yield return "duration " + (frames / (double)fps).ToString("F9", CultureInfo.InvariantCulture);
        }
    }
}
