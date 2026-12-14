using System;
using System.IO;
using FFmpeg.AutoGen.Bindings.DynamicallyLoaded;

namespace osu_replay_renderer_netcore.CustomHosts.Record;

internal static class FFmpegBindings
{
    private static readonly object sync = new();
    private static string loadedPath;

    public static void Initialize(string librariesPath)
    {
        string path = string.IsNullOrWhiteSpace(librariesPath) ? string.Empty : Path.TrimEndingDirectorySeparator(Path.GetFullPath(librariesPath));
        lock (sync)
        {
            // AutoGen caches native handles and delegates for the lifetime of the process
            if (loadedPath != null)
            {
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!string.Equals(loadedPath, path, comparison))
                    throw new InvalidOperationException("Cannot change FFmpeg libraries_path after initialization");
                return;
            }

            DynamicallyLoadedBindings.LibrariesPath = path;
            DynamicallyLoadedBindings.Initialize();
            loadedPath = path;
        }
    }
}
