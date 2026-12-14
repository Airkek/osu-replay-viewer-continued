using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using osu.Game.Scoring;
using osu.Game.Screens.Play;
using osu.Game.Utils;
using osu_replay_renderer_netcore.CLI;

namespace osu_replay_renderer_netcore.Record;

internal sealed class ParallelRender : IDisposable
{
    private const string workerVariable = "ORV_SEGMENT_INDEX";
    private readonly List<(Process Process, Task<string> Output)> workers = new();
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly List<string> checkpoints = new();
    private readonly int index;
    private readonly int workerCount;
    private readonly Config config;
    private readonly string directory;
    private readonly string destination;
    private readonly string configPath;
    private readonly bool osuMode;
    private readonly List<string> commonArguments = new();
    private SegmentPlan plan;
    private GameplayState state;
    private ulong judgementHash = 14695981039346656037;
    private ulong written;
    private bool terminal;

    public static bool IsChildProcess => Environment.GetEnvironmentVariable(workerVariable) != null;
    public bool IsWorker => index < workerCount;
    public string VideoPath => IsWorker ? destination : Path.Combine(directory, $"part{index}.mp4");
    public ulong StartFrame => plan.Start;

    public static ParallelRender Create(string value, Config config, string configPath, string output, string view, bool recording, bool osuMode)
    {
        if (value == null) return null;
        if (!int.TryParse(value, out int count) || count is < 1 or > 4)
            throw new CLIException { Cause = "Parallel rendering", DisplayMessage = "Use --parallel 1, 2, 3 or 4" };
        if (count == 1) return null;
        if (!recording || view != "file" || !Path.GetExtension(output).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            throw new CLIException { Cause = "Parallel rendering", DisplayMessage = "Use --parallel with --record, --view file and an MP4 output" };
        return new ParallelRender(count, config, configPath, output, osuMode);
    }

    private ParallelRender(int count, Config config, string configPath, string output, bool osuMode)
    {
        workerCount = count;
        this.config = config;
        this.configPath = Path.GetFullPath(configPath);
        this.osuMode = osuMode;
        destination = Path.GetFullPath(output);
        string worker = Environment.GetEnvironmentVariable(workerVariable);
        index = worker == null ? count : int.Parse(worker, CultureInfo.InvariantCulture);
        if (index < 0 || index > count) throw new ArgumentException("Invalid segment index");
        if (!IsWorker) directory = Directory.CreateTempSubdirectory("orv-segments-").FullName;
    }

    public void StartWorkers(OsuGameRecorder game, Guid? skin = null)
    {
        if (IsWorker || workers.Count != 0) return;

        commonArguments.AddRange(["--yes", "--record", "--view", "file", Path.GetFullPath(game.ReplayFileLocation),
            "--config", configPath, "--overlay-override", game.HideOverlaysInPlayer.ToString()]);
        if (osuMode) commonArguments.Add("--osu-mode");
        if (skin.HasValue) commonArguments.AddRange(["--skin", "id", skin.Value.ToString()]);
        foreach (string mod in game.ModsOverride)
            commonArguments.AddRange(["--mod-override", mod]);

        for (int i = 0; i < workerCount; i++)
        {
            var start = CreateProcess(Path.Combine(directory, $"part{i}.mp4"));
            start.RedirectStandardOutput = true;
            start.Environment[workerVariable] = i.ToString(CultureInfo.InvariantCulture);
            start.ArgumentList.Add("--parallel");
            start.ArgumentList.Add(workerCount.ToString(CultureInfo.InvariantCulture));
            var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot launch render worker");
            workers.Add((process, process.StandardOutput.ReadToEndAsync()));
        }
    }

    private ProcessStartInfo CreateProcess(string path)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate viewer executable");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetEntryAssembly().Location);
        foreach (string arg in commonArguments)
            start.ArgumentList.Add(arg);
        start.ArgumentList.Add("--record-output");
        start.ArgumentList.Add(path);
        return start;
    }

    public void Track(GameplayState gameplay, Score score)
    {
        state = gameplay;
        var frames = score.Replay.Frames;
        double rate = ModUtils.CalculateRateWithMods(score.ScoreInfo.Mods);
        double last = frames.Count == 0 ? 0 : frames[^1].Time;
        double first = config.GameSettings.SkipIntro ? Math.Max(0, gameplay.Beatmap.HitObjects[0].StartTime - 3000) : 0;
        double duration = rate > 0 ? Math.Max(0, last - first) / rate : 0;
        plan = new SegmentPlan(workerCount, index, duration * config.RecordOptions.FrameRate / 1000);

        gameplay.ScoreProcessor.NewJudgement += result =>
        {
            // Stable across processes, unlike System.HashCode
            void Mix(long value) => judgementHash = unchecked((judgementHash ^ (ulong)value) * 1099511628211);
            Mix((int)result.Type);
            Mix((long)Math.Round(result.HitObject.StartTime * 100));
            Mix((long)Math.Round(result.TimeAbsolute * 100));
        };
    }

    public void EndGameplay() => terminal = true;

    public bool Advance(ulong frame, double? time)
    {
        if (frame >= plan.Start) written++;
        ulong next = frame + 1;
        // A final judgement may be acknowledged one update later during catch-up
        // Cut at a shared frame boundary before the asynchronous results screen
        bool completed = state.ScoreProcessor.HasCompleted.Value && next % 8 == 0;
        plan.Advance(next, terminal || completed);
        if (checkpoints.Count < plan.Reached)
        {
            var score = state.ScoreProcessor;
            string checkpoint = FormattableString.Invariant($"{next}:{time:F3}:{score.TotalScore.Value}:{score.Combo.Value}:{state.HealthProcessor.Health.Value:F6}:{judgementHash:x}");
            while (checkpoints.Count < plan.Reached) checkpoints.Add(checkpoint);
            if (!IsWorker) Console.WriteLine($"[Parallel] Boundary {checkpoint} at {elapsed.Elapsed.TotalSeconds:F2}s");
        }
        return next == plan.End;
    }

    public void Report() => Console.WriteLine($"ORV_SEGMENT {written} {string.Join(",", checkpoints.Take(index + 1))}");

    private bool Matches(int i)
    {
        var (process, output) = workers[i];
        if (!process.WaitForExit(TimeSpan.FromSeconds(Math.Max(120, elapsed.Elapsed.TotalSeconds * 3))))
            return false;
        string log = output.GetAwaiter().GetResult();
        string expected = $"ORV_SEGMENT {plan.Length(i)} {string.Join(",", checkpoints.Take(i + 1))}";
        var actual = log.Split(new[] { '\r', '\n' }).LastOrDefault(line => line.StartsWith("ORV_SEGMENT ", StringComparison.Ordinal));
        if (process.ExitCode == 0 && actual == expected && (plan.Length(i) == 0 || File.Exists(Path.Combine(directory, $"part{i}.mp4"))))
        {
            Console.WriteLine($"[Parallel] Segment {i} verified at {elapsed.Elapsed.TotalSeconds:F2}s");
            return true;
        }
        Console.Error.WriteLine($"[Parallel] Segment {i}: exit {process.ExitCode}, expected {expected}, got {actual}");
        return false;
    }

    public void Join(ulong totalFrames, string audio)
    {
        Console.WriteLine($"[Parallel] Audio ready at {elapsed.Elapsed.TotalSeconds:F2}s");
        string temp = destination + $".{Guid.NewGuid():N}.mp4";
        try
        {
            if (checkpoints.Count != workerCount || written == 0 || written != totalFrames - plan.Start ||
                !Enumerable.Range(0, workerCount).All(Matches))
            {
                Console.Error.WriteLine("[Parallel] Segment failed or playback diverged, retrying in a single process");
                StopWorkers();
                Run(CreateProcess(temp));
            }
            else
            {
                string manifest = Path.Combine(directory, "segments.ffconcat");
                File.WriteAllLines(manifest, plan.Manifest(totalFrames, config.RecordOptions.FrameRate));
                var mux = new ProcessStartInfo(config.FFmpegOptions.Executable) { UseShellExecute = false };
                foreach (string arg in new[] { "-nostdin", "-loglevel", "warning", "-f", "concat", "-i", manifest,
                             "-i", audio, "-map", "0:v:0", "-map", "1:a:0", "-c", "copy", temp })
                    mux.ArgumentList.Add(arg);
                Run(mux);
                Console.WriteLine($"[Parallel] {totalFrames} frames, {workerCount} video workers, {elapsed.Elapsed.TotalSeconds:F3}s including audio and mux");
            }
            File.Move(temp, destination, true);
        }
        finally { File.Delete(temp); }
    }

    private static void Run(ProcessStartInfo start)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Cannot launch {start.FileName}");
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidDataException($"{start.FileName} exited with code {process.ExitCode}");
    }

    private void StopWorkers()
    {
        foreach (var (process, _) in workers)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                process.WaitForExit();
            }
            finally { process.Dispose(); }
        }
        workers.Clear();
    }

    public void Dispose()
    {
        StopWorkers();
        if (directory != null) Directory.Delete(directory, true);
    }
}
