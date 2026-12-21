using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DubSync.PluginManager.Core;

public sealed record InstalledGame(string Title, string Store, string StoreId, string Folder);

/// <summary>Finds installed games from the Steam and Epic Games manifests.</summary>
public static partial class GameScanner
{
    [GeneratedRegex("\"([^\"]+)\"\\s+\"((?:[^\"\\\\]|\\\\.)*)\"")]
    private static partial Regex VdfPair();

    // Steam runtimes and tools that show up as apps but are not games.
    private static readonly HashSet<string> SteamTools = ["228980", "1070560", "1391110", "1628350", "1493710", "250820"];

    public static List<InstalledGame> Scan()
    {
        var games = ScanSteam(SteamLibraries());
        games.AddRange(ScanEpic(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests")));
        return [.. games.DistinctBy(game => game.Folder.ToLowerInvariant()).OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase)];
    }

    public static List<string> SteamLibraries()
    {
        var found = new List<string>();
        void Add(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return;
            try
            {
                folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                if (Directory.Exists(Path.Combine(folder, "steamapps")) && !found.Contains(folder, StringComparer.OrdinalIgnoreCase)) found.Add(folder);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { }
        }
        Add(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string);
        Add(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string);
        foreach (var root in found.ToList())
        {
            try
            {
                var list = Path.Combine(root, "steamapps", "libraryfolders.vdf");
                if (!File.Exists(list)) continue;
                foreach (Match match in VdfPair().Matches(File.ReadAllText(list)))
                    if (match.Groups[1].Value.Equals("path", StringComparison.OrdinalIgnoreCase)) Add(match.Groups[2].Value.Replace("\\\\", "\\"));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        // Libraries on drives that Steam no longer lists.
        foreach (var drive in DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed && drive.IsReady))
            foreach (var guess in new[] { "SteamLibrary", "Steam", @"Games\Steam", @"Program Files (x86)\Steam" })
                Add(Path.Combine(drive.Name, guess));
        return found;
    }

    public static List<InstalledGame> ScanSteam(IEnumerable<string> libraries)
    {
        var games = new List<InstalledGame>();
        foreach (var library in libraries)
        {
            var apps = Path.Combine(library, "steamapps");
            foreach (var manifest in SafeFiles(apps, "appmanifest_*.acf"))
            {
                try
                {
                    var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (Match match in VdfPair().Matches(File.ReadAllText(manifest)))
                        data.TryAdd(match.Groups[1].Value, match.Groups[2].Value.Replace("\\\\", "\\"));
                    var id = data.GetValueOrDefault("appid", "");
                    var installDir = data.GetValueOrDefault("installdir", "");
                    if (installDir.Length == 0 || SteamTools.Contains(id)) continue;
                    var folder = Path.Combine(apps, "common", installDir);
                    if (Directory.Exists(folder)) games.Add(new(data.GetValueOrDefault("name", installDir), "Steam", id, folder));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
        }
        return games;
    }

    public static List<InstalledGame> ScanEpic(string manifests)
    {
        var games = new List<InstalledGame>();
        foreach (var manifest in SafeFiles(manifests, "*.item"))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(manifest));
                string Text(string name) => document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
                var folder = Text("InstallLocation");
                var main = Text("MainGameAppName");
                if (folder.Length == 0 || (main.Length > 0 && main != Text("AppName")) || !Directory.Exists(folder)) continue; // add-ons point at the main game
                games.Add(new(Text("DisplayName"), "Epic Games", Text("AppName"), Path.GetFullPath(folder)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        }
        return games;
    }

    private static string[] SafeFiles(string folder, string pattern)
    {
        try { return Directory.Exists(folder) ? Directory.GetFiles(folder, pattern) : []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    private static string Normalize(string text) => new([.. text.ToLowerInvariant().Where(char.IsLetterOrDigit)]);

    /// <summary>Store id first; names only when the catalog has no id for that store.</summary>
    public static bool Matches(CatalogGame wanted, InstalledGame game)
    {
        if (game.Store == "Steam" && !string.IsNullOrEmpty(wanted.SteamAppId)) return wanted.SteamAppId == game.StoreId;
        if (game.Store == "Epic Games" && !string.IsNullOrEmpty(wanted.EpicAppName)) return wanted.EpicAppName == game.StoreId;
        var folder = Normalize(Path.GetFileName(Path.TrimEndingDirectorySeparator(game.Folder)));
        var title = Normalize(wanted.Title ?? "");
        return (title.Length > 0 && title == Normalize(game.Title)) || wanted.Folders.Any(name => Normalize(name).Length > 0 && Normalize(name) == folder);
    }
}
