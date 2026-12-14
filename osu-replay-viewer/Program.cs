using osu.Framework;
using osu.Framework.Platform;
using osu_replay_renderer_netcore.CLI;
using osu_replay_renderer_netcore.CustomHosts;
using osu_replay_renderer_netcore.Patching;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using osu_replay_renderer_netcore.Audio.Conversion;
using osu_replay_renderer_netcore.CustomHosts.CustomClocks;
using osu_replay_renderer_netcore.CustomHosts.Record;
using osu.Framework.Timing;
using osu_replay_renderer_netcore.Online;
using osu_replay_renderer_netcore.Record;

namespace osu_replay_renderer_netcore
{
    class Program
    {
        const string GAME_NAME = "osu_replay_viewer";
        const string OSU_GAME_NAME = "osu";
        
        static void Main(string[] args)
        {
            ParallelRender segments = null;
            try { Run(args, ref segments); }
            catch (VaapiException error)
            {
                Environment.ExitCode = 1;
                Console.Error.WriteLine($"[VA-API] {error.Message}");
            }
            finally { segments?.Dispose(); }
        }

        private static void Run(string[] args, ref ParallelRender segments)
        {
            if (RealmLookup.TryHandleCommand(args, out int realmLookupExitCode))
            {
                Environment.ExitCode = realmLookupExitCode;
                return;
            }

            // Command tree
            OptionDescription alwaysYes;
            OptionDescription modOverride;
            OptionDescription query;
            OptionDescription osuGameName;
            OptionDescription orvConfigPath;
            
            OptionDescription generalHelp;
            OptionDescription generalList;
            OptionDescription generalView;
            OptionDescription downloadReplay;
            OptionDescription replayOutput;

            OptionDescription recordMode;
            OptionDescription parallel;
            OptionDescription recordOutput;

            OptionDescription overrideOverlayOptions;
            OptionDescription applySkin;
            OptionDescription listSkins;
            OptionDescription beatmapImport;
            OptionDescription extendedImportInfo;
            OptionDescription preserveImportedFiles;
            
            CommandLineProcessor cli = new()
            {
                Options = new[]
                {
                    // General
                    alwaysYes = new()
                    {
                        Name = "Always Yes",
                        Description = "Always answer yes to all prompts. Similar to 'command | yes'",
                        DoubleDashes = new[] { "yes" }
                    },
                    modOverride = new()
                    {
                        Name = "Mod Override",
                        Description = "Override Mod(s). You can use 'no-mod' or 'acronyms:NM' to clear all mods",
                        DoubleDashes = new[] { "mod-override" },
                        SingleDash = new[] { "MOD" },
                        Parameters = new[] { "<Mod Name/acronyms:AC>" }
                    },
                    query = new()
                    {
                        Name = "Query",
                        Description = "Query data (Eg: find something in help index or query replays)",
                        DoubleDashes = new[] { "query" },
                        SingleDash = new[] { "q" },
                        Parameters = new[] { "Keyword" }
                    },
                    osuGameName = new()
                    {
                        Name = "osu!lazer mode",
                        Description = "Use osu!lazer data through a private snapshot; only archive imports write to osu!",
                        DoubleDashes = new[] { "osu-mode" },
                        SingleDash = new[] { "osu" }
                    },
                    beatmapImport = new()
                    {
                        Name = "Import beatmap",
                        Description = "Import beatmap from file",
                        DoubleDashes = new[] { "import-beatmap" },
                        SingleDash = new[] { "osz" },
                        Parameters = new[] { "path/to/File.osz" }
                    },
                    generalList = new()
                    {
                        Name = "List Replays",
                        Description = "List all local replays",
                        DoubleDashes = new[] { "list" },
                        SingleDash = new[] { "list", "l" }
                    },
                    generalView = new()
                    {
                        Name = "View Replay",
                        Description = "Select a replay to view. This options must be always present (excluding -list options)",
                        DoubleDashes = new[] { "view" },
                        SingleDash = new[] { "view", "i" },
                        Parameters = new[] { "Type (local/online/file/auto/api)", "Score GUID/Beatmap ID (auto)/File.osr" }
                    },
                    downloadReplay = new()
                    {
                        Name = "Download Replay",
                        Description = "Download an .osr replay by its API v2 score ID without starting the game",
                        DoubleDashes = new[] { "download-replay" },
                        Parameters = new[] { "Score ID" }
                    },
                    replayOutput = new()
                    {
                        Name = "Replay Output",
                        Description = "Path for --download-replay or --view api; defaults to <score ID>.osr; --yes allows overwrite",
                        DoubleDashes = new[] { "replay-output" },
                        Parameters = new[] { "Path" }
                    },
                    generalHelp = new()
                    {
                        Name = "Help Index",
                        Description = "View help with details",
                        DoubleDashes = new[] { "help" },
                        SingleDash = new[] { "h" }
                    },
                    orvConfigPath = new()
                    {
                        Name = "osu-replay-viewer config path",
                        Description = "Use config from file",
                        DoubleDashes = new[] { "config" },
                        SingleDash = new[] { "c" },
                        Parameters = new []{ "/path/to/config.json" },
                        ProcessedParameters = new [] { "osu-replay-viewer-config.json" }
                    },

                    // Record options
                    recordMode = new()
                    {
                        Name = "Record Mode",
                        Description = "Switch to record mode",
                        DoubleDashes = new[] { "record" },
                        SingleDash = new[] { "R" }
                    },
                    parallel = new()
                    {
                        Name = "Parallel recording",
                        Description = "Experimental single-replay MP4 rendering with 2 to 4 video workers",
                        DoubleDashes = new[] { "parallel" },
                        Parameters = new[] { "processes" }
                    },
                    recordOutput = new()
                    {
                        Name = "Record Output",
                        Description = "Set record output",
                        DoubleDashes = new[] { "record-output" },
                        SingleDash = new[] { "O" },
                        Parameters = new[] { "Output = osu-replay.mp4" },
                        ProcessedParameters = new[] { "osu-replay.mp4" }
                    },

                    // Misc
                    overrideOverlayOptions = new()
                    {
                        Name = "Override Overlay Options",
                        Description = "Control the visiblity of player overlay",
                        DoubleDashes = new[] { "overlay-override" },
                        SingleDash = new[] { "overlay" },
                        Parameters = new[] { "true/false" }
                    },
                    applySkin = new()
                    {
                        Name = "Select Skin",
                        Description = "Select a skin to use in replay",
                        DoubleDashes = new[] { "skin" },
                        SingleDash = new[] { "skin", "s" },
                        Parameters = new[] { "Type (import/select/match/id)", "Skin name/File.osk/Partial name/Id" }
                    },
                    listSkins = new()
                    {
                        Name = "List Skins",
                        Description = "List all available skins",
                        DoubleDashes = new[] { "list-skin", "list-skins" },
                        SingleDash = new [] { "lskins", "lskin" }
                    },
                    extendedImportInfo = new()
                    {
                        Name = "Extended import info",
                        Description = "Show extended info about imported objects (skins/beatmaps)",
                        DoubleDashes = new[] { "extended" },
                        SingleDash = new[] { "ex" }
                    },
                    preserveImportedFiles = new()
                    {
                        Name = "Preserve imported files",
                        Description = "Preserve imported beatmaps and skins files",
                        DoubleDashes = new[] { "preserve" },
                        SingleDash = new[] { "pr" }
                    },
                }
            };


            var patched = false;
            // Apply patches
            if (ShouldApplyPatch(args))
            { 
                new AudioPatcher().DoPatching();
                new ClockPatcher().DoPatching();
                new RenderPatcher().DoPatching();
                new WindowPatcher().DoPatching();
                patched = true;
            }

            var modsOverride = new List<string>();
            
            modOverride.OnOptions += (args) => { modsOverride.Add(args[0]); };
            GameHost host;
            OsuGameRecorder game;
            IDisposable encoderLifetime = null;

            try
            {
                var progParams = cli.ProcessOptionsAndFilter(args);
                if (args.Length == 0 || generalHelp.Triggered)
                {
                    Console.WriteLine("Usage:");
                    Console.WriteLine("  dotnet run osu-replay-viewer [options...]");
                    Console.WriteLine("  osu-replay-viewer [options...]");
                    Console.WriteLine();
                    cli.PrintHelp(generalHelp.Triggered, query.Triggered ? query[0] : null);
                    return;
                }
                
                var orvConfig = Config.ReadFromFile(orvConfigPath[0], !ParallelRender.IsChildProcess);
                bool apiView = generalView.Triggered && generalView[0] == "api";

                if (downloadReplay.Triggered)
                {
                    if (generalView.Triggered || generalList.Triggered || listSkins.Triggered || recordMode.Triggered ||
                        beatmapImport.Triggered || applySkin.Triggered)
                        throw new CLIException
                        {
                            Cause = "osu! API commands",
                            DisplayMessage = "Use --download-replay as a standalone command, or --view api to download and play a replay"
                        };

                    string path = OsuApiCommands.DownloadReplay(orvConfig, downloadReplay[0],
                        replayOutput.Triggered ? replayOutput[0] : null, alwaysYes.Triggered);
                    Console.WriteLine(path);
                    return;
                }

                if (replayOutput.Triggered && !apiView)
                    throw new CLIException { Cause = "osu! API commands", DisplayMessage = "--replay-output requires --download-replay or --view api" };

                if (apiView)
                {
                    if (generalList.Triggered || listSkins.Triggered)
                        throw new CLIException { Cause = "osu! API commands", DisplayMessage = "--view api cannot be combined with --list or --list-skins" };

                    string path = OsuApiCommands.DownloadReplay(orvConfig, generalView[1],
                        replayOutput.Triggered ? replayOutput[0] : null, alwaysYes.Triggered);
                    generalView[0] = "file";
                    generalView[1] = path;
                    Console.WriteLine($"Downloaded replay: {path}");
                }

                segments = ParallelRender.Create(parallel.Triggered ? parallel[0] : null, orvConfig, orvConfigPath[0], recordOutput[0],
                    generalView.Triggered ? generalView[0] : null, recordMode.Triggered && patched, osuGameName.Triggered);

                if (segments != null) new ParallelPlaybackPatcher().DoPatching();

                var gameName = GAME_NAME;

                if (osuGameName.Triggered)
                {
                    gameName = OSU_GAME_NAME;
                }

                if (recordMode.Triggered)
                {
                    if (!CLIUtils.AskFileDelete(alwaysYes.Triggered, recordOutput[0])) return;
                    
                    var recordClock = new RecordClock(orvConfig.RecordOptions.FrameRate);
                    if (patched)
                    {
                        ClockPatcher.OnStopwatchClockSetAsSource += clock =>
                        {
                            clock.ChangeSource(new WrappedClock(recordClock, clock.Source as StopwatchClock));
                        };
                    }

                    var resolutionArr = orvConfig.RecordOptions.Resolution.ToLower().Split('x').Select(x => int.Parse(x.Trim())).ToArray();
                    var resolution = new Size
                    {
                        Width = resolutionArr[0],
                        Height = resolutionArr[1]
                    };

                    var config = new EncoderConfig
                    {
                        FPS = orvConfig.RecordOptions.FrameRate,
                        Resolution = resolution,
                        OutputPath = segments?.VideoPath ?? recordOutput[0],
                        Preset = orvConfig.FFmpegOptions.VideoEncoderPreset,
                        Encoder = orvConfig.FFmpegOptions.VideoEncoder,
                        Bitrate = orvConfig.FFmpegOptions.VideoEncoderBitrate,
                        RateControl = orvConfig.FFmpegOptions.VideoRateControl,
                        Quality = orvConfig.FFmpegOptions.VideoQuality,
                        MaxBitrate = orvConfig.FFmpegOptions.VideoEncoderMaxBitrate,
                        BufferSize = orvConfig.FFmpegOptions.VideoEncoderBufferSize,
                        GopSize = orvConfig.FFmpegOptions.VideoEncoderGopSize,
                        AudioBitrate = orvConfig.FFmpegOptions.AudioEncoderBitrate,

                        // External only
                        FFmpegExec = orvConfig.FFmpegOptions.Executable,
                        PixelFormat = orvConfig.OutputOptions.PixelFormat,
                        ColorSpace = orvConfig.OutputOptions.ColorSpace,
                    };

                    Console.WriteLine($"[Encoder] Pixel format: {config.PixelFormat}, Color space: {config.ColorSpace}");
                    
                    FFmpegAudioTools.FFmpegExec = orvConfig.FFmpegOptions.Executable;

                    if (!string.IsNullOrWhiteSpace(orvConfig.FFmpegOptions.LibrariesPath))
                    {
                        config.FFmpegPath = orvConfig.FFmpegOptions.LibrariesPath;
                    }

                    EncoderBase encoder;

                    if (orvConfig.FFmpegOptions.Mode == FFmpegMode.Vaapi)
                    {
                        if (!OperatingSystem.IsLinux())
                            throw new CLIException { Cause = "VA-API", DisplayMessage = "VA-API recording requires Linux and an EGL OpenGL context" };

                        try
                        {
                            encoder = new VaapiEncoder(config);
                            encoderLifetime = (IDisposable)encoder;
                        }
                        catch (ArgumentException error)
                        {
                            throw new CLIException { Cause = "VA-API", DisplayMessage = error.Message };
                        }
                    }
                    else if (ShouldUseNvidiaGpuEncoder(orvConfig, config))
                    {
                        if (config.PixelFormat != PixelFormatMode.NV12)
                        {
                            Console.WriteLine("[Encoder] NVIDIA GPU path requires NV12. Overriding output pixel format to NV12.");
                            config.PixelFormat = PixelFormatMode.NV12;
                        }

                        encoder = new NvidiaGpuFFmpegEncoder(config);
                        encoderLifetime = (IDisposable)encoder;
                    }
                    else
                    {
                        encoder = orvConfig.FFmpegOptions.Mode switch
                        {
                            FFmpegMode.Pipe => new ExternalFFmpegEncoder(config),
                            FFmpegMode.Binding => new FFmpegAutoGenEncoder(config),
                            _ => throw new ArgumentOutOfRangeException("FFmpeg mode")
                        };
                        encoder = new QueuedEncoder(encoder);
                        encoderLifetime = (IDisposable)encoder;
                    }

                    host = new ReplayRecordGameHost(gameName, encoder, recordClock, orvConfig.RecordOptions.Renderer, patched, orvConfig.GameSettings) { Segments = segments };
                }
                else
                {
                    host = Host.GetSuitableDesktopHost(gameName);
                }
                
                game = new OsuGameRecorder(orvConfig.GameSettings, orvConfig.OsuApi);
                game.ModsOverride = modsOverride;
                game.PreserveImportedFiles = preserveImportedFiles.Triggered;
                game.ExtendedImportInfo = extendedImportInfo.Triggered;

                if (applySkin.Triggered)
                {
                    game.SkinActionType = (SkinAction)Enum.Parse(typeof(SkinAction), applySkin[0][0].ToString().ToUpper() + applySkin[0].Substring(1));
                    game.Skin = applySkin[1];
                }

                if (beatmapImport.Triggered)
                {
                    game.BeatmapPath = beatmapImport[0];
                }
                
                if (generalList.Triggered)
                {
                    game.ListReplays = true;
                    game.ListQuery = query.Triggered ? query[0] : null;
                }
                else if (listSkins.Triggered)
                {
                    game.SkinActionType = SkinAction.List;
                }
                else if (!generalView.Triggered) throw new CLIException
                {
                    Cause = "General Problem",
                    DisplayMessage = "--view must be present (except for --list and --list-skins)",
                    Suggestions = new[] {
                        "Add --list <Type> <ID/Path> to your command",
                        "Add --list-skins to your command"
                    }
                };
                else
                {
                    string path = generalView[1];
                    bool isValidInteger = long.TryParse(generalView[1], out long id);
                    bool isValidInt32 = id < int.MaxValue;
                    bool isValidGuid = Guid.TryParse(generalView[1], out var guid);

                    if (
                        (generalView[0].Equals("local") && !isValidGuid) ||
                        ((
                            generalView[0].Equals("auto") ||
                            generalView[0].Equals("online")
                        ) && !isValidInteger)
                    ) throw new CLIException
                    {
                        Cause = "Command-line Arguments (Parsing)",
                        DisplayMessage = $"Value {generalView[1]} is invaild"
                    };

                    switch (generalView[0])
                    {
                        case "local":
                        case "auto":
                            if (generalView[0].Equals("local")) game.ReplayOfflineScoreID = guid;
                            else
                            {
                                if (!isValidInt32) throw new CLIException
                                {
                                    Cause = "Command-line Arguments (Parsing)",
                                    DisplayMessage = $"{id} exceed int32 limit (larger than {int.MaxValue})",
                                    Suggestions = new[] { "Keep the number lower than the limit" }
                                };
                                game.ReplayAutoBeatmapID = (int)id;
                            }
                            break;

                        case "online": game.ReplayOnlineScoreID = id; break;

                        case "file":
                            if (!File.Exists(path)) throw new CLIException
                            {
                                Cause = "Files",
                                DisplayMessage = $"{path} doesn't exists"
                            };
                            if (File.GetAttributes(path).HasFlag(FileAttributes.Directory)) throw new CLIException
                            {
                                Cause = "Files",
                                DisplayMessage = $"{path} is detected as directory"
                            };
                            game.ReplayFileLocation = path;
                            break;

                        default:
                            throw new CLIException
                            {
                                Cause = "Command-line Arguments (Options)",
                                DisplayMessage = $"Unknown type: {generalView[0]}",
                                Suggestions = new[] { "Available types: local/online/file/auto/api" }
                            };
                    }
                    game.ReplayViewType = generalView[0];
                }

                // Misc
                if (overrideOverlayOptions.Triggered) game.HideOverlaysInPlayer = ParseBoolOrThrow(overrideOverlayOptions.ProcessedParameters[0]);
                else if (recordMode.Triggered) game.HideOverlaysInPlayer = true;
                else game.HideOverlaysInPlayer = false;

                game.SkipIntro = orvConfig.GameSettings.SkipIntro;

            } catch (CLIException cliException)
            {
                Environment.ExitCode = 2;
                Console.Error.WriteLine("Error while processing CLI arguments:");
                Console.Error.WriteLine($"  Cause:      {cliException.Cause}");
                Console.Error.WriteLine($"  Message:    {cliException.DisplayMessage}");
                if (cliException.Suggestions.Length == 0) return;
                else if (cliException.Suggestions.Length == 1) Console.Error.WriteLine($"  Suggestion: {cliException.Suggestions[0]}");
                else
                {
                    Console.Error.WriteLine("  Suggestions:");
                    for (int i = 0; i < cliException.Suggestions.Length; i++) Console.Error.WriteLine("  - " + cliException.Suggestions[i]);
                }
                return;
            }

            SafeRealmPatcher safeRealm = null;

            try
            {
                safeRealm = osuGameName.Triggered || segments?.IsWorker == true ? new SafeRealmPatcher() : null;
                if (!beatmapImport.Triggered && !applySkin.Triggered)
                    segments?.StartWorkers(game);
                host.Run(game);
            }
            finally
            {
                try
                {
                    host.Dispose();
                }
                finally
                {
                    try
                    {
                        encoderLifetime?.Dispose();
                    }
                    finally
                    {
                        safeRealm?.Dispose();
                    }
                }
            }
        }

        static bool ParseBoolOrThrow(string str)
        {
            str = str.ToLower();
            return str switch {
                "true" or "yes" or "1" => true,
                "false" or "no" or "0" => false,
                _ => throw new CLIException
                {
                    Cause = "Command-line Arguments (Parsing)",
                    DisplayMessage = $"Invaild boolean: {str}",
                    Suggestions = new[] { "Allowed values: true/yes/1 or false/no/0" }
                }
            };
        }

        private static bool CanApplyPatch()
        {
            return RuntimeInformation.ProcessArchitecture == Architecture.X86 ||
                   RuntimeInformation.ProcessArchitecture == Architecture.X64 ||
                   RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        }

        /// <summary>
        /// Determine when to apply Harmony patches. Could decrease start time.
        /// </summary>
        /// <param name="args"></param>
        /// <returns></returns>
        private static bool ShouldApplyPatch(string[] args)
        {
            return CanApplyPatch() && args.Any(arg => arg.Equals("--record") || arg.Equals("-R"));
        }

        private static bool ShouldUseNvidiaGpuEncoder(Config config, EncoderConfig encoderConfig)
        {
            if (config.FFmpegOptions.Mode != FFmpegMode.Binding)
                return false;

            if (!config.FFmpegOptions.UseCudaIfPossible)
                return false;
            
            if (!NvidiaGpuFFmpegEncoder.IsSupportedConfig(encoderConfig))
                return false;

            return true;
        }
    }
}
