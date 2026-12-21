using System.IO;
using System.Text.Json;

namespace DubSync.PluginManager.Core;

public sealed class Settings
{
    public List<string> Repositories { get; set; } = [];
    /// <summary>Game folders chosen by hand, by dub id.</summary>
    public Dictionary<string, string> GameFolders { get; set; } = [];

    public static string Home => Environment.GetEnvironmentVariable("DUBSYNC_PLUGINS_HOME") is { Length: > 0 } custom
        ? custom : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DubSync Plugins");

    private static string FilePath => Path.Combine(Home, "config.json");

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Home);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
    }
}
