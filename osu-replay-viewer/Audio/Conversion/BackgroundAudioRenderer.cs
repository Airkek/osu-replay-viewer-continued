using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using osu_replay_renderer_netcore.CustomHosts.Record;

namespace osu_replay_renderer_netcore.Audio.Conversion;

// Keep the original timeline for a foreground retry if a late event invalidates the AAC stream
internal sealed class BackgroundAudioRenderer : IDisposable
{
    private const int batchSize = 16;
    internal const int PendingIntervals = 3;
    private readonly List<MusicPlaybackSegment> timeline;
    private readonly AudioFormat format;
    private readonly RecordedAudioMixer effects;
    private readonly Func<CancellationToken, IPcmSource> createSource;
    private readonly BackgroundMusicRenderer tempo;
    private readonly ExternalAudioEncoder encoder;
    private readonly CancellationTokenSource cancellation = new();
    private readonly AutoResetEvent progress = new(false);
    private readonly Task worker;
    private long? totalSamples;
    private bool disposed;
    private long mixedSamples;
    internal long MixedSamples => Volatile.Read(ref mixedSamples);

    internal string DirectoryPath { get; }
    internal string OutputPath => encoder.OutputPath;

    internal BackgroundAudioRenderer(AudioFormat format, RecordedAudioMixer effects,
        Func<CancellationToken, IPcmSource> createSource, List<MusicPlaybackSegment> timeline,
        string ffmpeg, int bitrate)
    {
        if (bitrate <= 0) throw new ArgumentOutOfRangeException(nameof(bitrate));
        this.format = format.CreateCopy();
        this.effects = effects;
        this.createSource = createSource;
        this.timeline = timeline;
        var first = timeline[0];
        DirectoryPath = Directory.CreateTempSubdirectory("orv-audio-").FullName;
        encoder = new ExternalAudioEncoder(Path.Combine(DirectoryPath, "audio.m4a"), format.SampleRate,
            format.Channels, ffmpeg, bitrate);
        try
        {
            if (first.Tempo != 1)
                tempo = new BackgroundMusicRenderer(format, createSource, first, ffmpeg) { PcmAvailable = () => progress.Set() };
            worker = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch
        {
            tempo?.Dispose();
            progress.Dispose();
            cancellation.Dispose();
            Directory.Delete(DirectoryPath, true);
            throw;
        }
    }

    internal void Observe(MusicPlaybackSegment segment)
    {
        tempo?.Observe(segment);
        lock (timeline)
        {
            timeline.Add(segment);
            if (timeline.Count % batchSize == 0) progress.Set();
        }
    }

    internal bool TryComplete(long samples, out string reason)
    {
        lock (timeline)
        {
            totalSamples = samples;
            progress.Set();
        }
        try
        {
            worker.GetAwaiter().GetResult();
            reason = null;
            return true;
        }
        catch (Exception error)
        {
            reason = error.Message;
            return false;
        }
    }

    private void Run()
    {
        using var source = tempo == null ? createSource(cancellation.Token) : null;
        var playback = new RecordedAudioMixer.Playback(effects, 1, encoder.Write);
        var segments = new List<MusicPlaybackSegment>();
        var buffer = new float[4096 * format.Channels];
        string path = Path.Combine(DirectoryPath, "music.f32");
        int copied = 0;
        long? total = null;
        encoder.Start(cancellation.Token);
        try
        {
            using (var music = new FileStream(path, FileMode.Create, FileAccess.ReadWrite))
            {
                while (!total.HasValue)
                {
                    progress.WaitOne();
                    cancellation.Token.ThrowIfCancellationRequested();
                    lock (timeline)
                    {
                        total = totalSamples;
                        for (int i = segments.Count; i < timeline.Count; i++)
                            segments.Add(timeline[i]);
                    }

                    if (tempo != null)
                    {
                        if (total.HasValue) break;
                        copied = tempo.CopyAvailable(segments, copied, music, buffer);
                    }
                    else
                    {
                        for (; copied < segments.Count; copied++)
                        {
                            cancellation.Token.ThrowIfCancellationRequested();
                            var segment = segments[copied];
                            if (segment.Tempo != 1 || (copied > 0 && segment.OutputStartSample < segments[copied - 1].OutputEndSample))
                                throw new InvalidDataException("Music tempo or timeline changed");
                            DynamicMusicRenderer.RenderResampledSegment(source, segment, music, buffer);
                        }
                    }

                    // SampleEventTime can still place a hitsound in any of the last three intervals
                    int ready = Math.Min(copied, segments.Count - PendingIntervals);
                    if (ready <= 0) continue;
                    long end = segments[ready - 1].OutputEndSample;
                    long bytes = checked(end * format.Channels * sizeof(float));
                    if (music.Length < bytes) music.SetLength(bytes);
                    music.Position = checked(playback.Position * format.Channels * sizeof(float));
                    playback.Advance(music, end);
                    Volatile.Write(ref mixedSamples, playback.Position);
                }
                if (segments[^1].OutputEndSample > total.Value)
                    throw new InvalidDataException("Music exceeds the output duration");
                if (tempo == null) music.SetLength(checked(total.Value * format.Channels * sizeof(float)));
            }
            if (tempo != null && !tempo.TryComplete(segments, total.Value, path, out string reason, copied))
                throw new InvalidDataException(reason);

            using var final = File.OpenRead(path);
            final.Position = checked(playback.Position * format.Channels * sizeof(float));
            playback.Advance(final, total.Value, final: true);
        }
        finally
        {
            encoder.Finish();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        cancellation.Cancel();
        progress.Set();
        try { worker.GetAwaiter().GetResult(); }
        catch (Exception) { /* TryComplete reports the failure before retrying */ }
        tempo?.Dispose();
        progress.Dispose();
        cancellation.Dispose();
        Directory.Delete(DirectoryPath, true);
    }
}
