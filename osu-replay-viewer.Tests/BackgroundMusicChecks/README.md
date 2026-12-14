# Background music correctness checks

The checks compile the production music sources directly. They require .NET 10 when building and an FFmpeg executable with `asendcmd` and `rubberband` when running. Set `ORV_FFMPEG` to its full path if it is absent from `PATH`.

```sh
dotnet publish osu-replay-viewer.Tests/BackgroundMusicChecks/BackgroundMusicChecks.csproj -c Release -r linux-x64 --self-contained true -o /tmp/music-checks -m:1 --disable-build-servers
ORV_FFMPEG=/usr/bin/ffmpeg /tmp/music-checks/BackgroundMusicChecks
```

The executable reports 30 checks:

- Rubber Band eligibility checks for finite, nonempty, non-unity-tempo runs
- 18 exact PCM comparisons against `DynamicMusicRenderer`: 44100/48000 Hz, three independent frequency/tempo combinations, negative lead-in, half-sample and nonbinary fractional offsets, source EOF, and output silence
- A 2000-frame timeline with one coalescing pending horizon
- Tempo, pitch, seek and gap rejection followed by the foreground dynamic renderer
- Final validation of the complete observed timeline
- Worker failure with an untouched foreground source
- PCM consumer failure with bounded worker completion, the original failure reason and native-process cleanup
- Cancellation of an idle native worker, source disposal and an independent foreground decoder
- Byte-exact background AAC at unity tempo and 1.5× with looping effects, negative lead-in, EOF and a silent tail
- Late hitsound and tempo change rejection, plus cancellation during an idle mix

The negative-lead-in cases publish enough intervals to reach actual source audio before checking background progress. A first interval consisting entirely of silence does not need to read its source. An early worker failure reports the completion/fallback reason.

The game thread records immutable music intervals and voice events. A worker resamples ordinary music directly or consumes published PCM from the existing constant-tempo Rubber Band process. It retains the last three intervals for hitsound timing, mixes complete chunks and streams them to AAC. A late event or an incompatible music timeline triggers a foreground retry using the full event log.

The host exposes `BackgroundMusicWorkerStarts`, `BackgroundMusicAccepted` and `BackgroundMusicFallbacks` counters and prints `Background music worker: started`, `accepted` or `fallback (...)`. A performance comparison must verify acceptance and use normal full recording with Release, Pipe and `h264_nvenc`.
