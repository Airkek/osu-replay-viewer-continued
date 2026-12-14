using System;
using System.IO;
using osu_replay_renderer_netcore;

string directory = Path.Combine(Path.GetTempPath(), "orv-config-checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
string configPath = Path.Combine(directory, "osu-replay-viewer-config.json");

try
{
    const string original = "{\n  \"custom_key\": 123,\n  \"game_settings\": { \"skip_intro\": true }\n}";
    File.WriteAllText(configPath, original);

    Config config = Config.ReadFromFile(configPath);

    Check(config.GameSettings.SkipIntro, "existing values are read");
    string after = File.ReadAllText(configPath);
    Check(after == original, "existing config is not rewritten");
    Check(after.Contains("\"custom_key\""), "unknown keys are preserved");
}
finally
{
    Directory.Delete(directory, true);
}

Console.WriteLine("3 tests passed");
return 0;

static void Check(bool condition, string message)
{
    if (!condition)
    {
        Console.Error.WriteLine($"FAIL {message}");
        Environment.Exit(1);
    }

    Console.WriteLine($"PASS {message}");
}
