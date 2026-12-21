using System.Text.Json;
using System.IO;

namespace DubSync.Desktop.Services;

public sealed class DesktopPreferences
{
    public int ApiPort { get; set; } = 8766;
    public double UiScale { get; set; } = 1.0;
    public Dictionary<string, double> FontSizes { get; set; } = FontSizeProfile.CreateDefault();
    public string? ActiveProjectId { get; set; }
    public string ActivePage { get; set; } = "projects";
    public string ActiveCaptureMode { get; set; } = "video";
    public string ProjectCardBarMode { get; set; } = "current";
    public bool ResetCaptureLayoutOnNextOpen { get; set; }
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }
    public List<SavedWorkspaceLayout> SavedWorkspaces { get; set; } = [];

    // Physical monitor identity and work-area-relative placement. Older settings.json
    // files omit these fields and continue to use WindowLeft/Top/Width/Height.
    public string? WindowMonitorDeviceName { get; set; }
    public int? WindowMonitorOffsetLeftPx { get; set; }
    public int? WindowMonitorOffsetTopPx { get; set; }
    public int? WindowMonitorWidthPx { get; set; }
    public int? WindowMonitorHeightPx { get; set; }
    public uint? WindowMonitorDpi { get; set; }
}

public sealed class SavedWorkspaceLayout
{
    public string Name { get; set; } = "";
    public string ActivePage { get; set; } = "projects";
    public string ActiveCaptureMode { get; set; } = "video";
    public string LayoutJson { get; set; } = "";
    public string CaptureVideoLayoutJson { get; set; } = "";
    public string CaptureRealLayoutJson { get; set; } = "";
    public string CaptureCardSizesJson { get; set; } = "";
}

public sealed class DesktopPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string DirectoryPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop");

    public string PreferencesPath => Path.Combine(DirectoryPath, "settings.json");
    public string LayoutPath => Path.Combine(DirectoryPath, "layout.json");
    public string MyLayoutPath => Path.Combine(DirectoryPath, "my-layout.json");

    public DesktopPreferences Load()
    {
        try
        {
            if (File.Exists(PreferencesPath))
            {
                var saved = JsonSerializer.Deserialize<DesktopPreferences>(File.ReadAllText(PreferencesPath));
                if (saved is not null)
                {
                    // Recover each invalid preference independently. A bad zoom value
                    // should not discard the selected project, saved workspaces, or
                    // monitor placement from the same settings file.
                    if (saved.ApiPort is < 1 or > 65535)
                        saved.ApiPort = ReadLauncherPort();
                    if (!double.IsFinite(saved.UiScale) || saved.UiScale is < 0.8 or > 1.6)
                        saved.UiScale = 1.0;
                    saved.FontSizes = FontSizeProfile.Normalize(saved.FontSizes);
                    if (saved.ActivePage is not ("projects" or "settings" or "project-active" or "capture" or "review" or "dubbing" or "integration" or "gameplay"))
                        saved.ActivePage = "projects";
                    if (saved.ActiveCaptureMode is not ("real" or "video"))
                        saved.ActiveCaptureMode = "video";
                    saved.SavedWorkspaces ??= [];
                    return saved;
                }
            }
        }
        catch (IOException) { }
        catch (JsonException) { }

        return new DesktopPreferences { ApiPort = ReadLauncherPort() };
    }

    public void Save(DesktopPreferences preferences)
    {
        Directory.CreateDirectory(DirectoryPath);
        var temporaryPath = PreferencesPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(preferences, JsonOptions));
        File.Move(temporaryPath, PreferencesPath, overwrite: true);
    }

    private static int ReadLauncherPort()
    {
        var portPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DubSync", "port.txt");
        try
        {
            if (int.TryParse(File.ReadAllText(portPath).Trim(), out var port) && port is >= 1 and <= 65535)
                return port;
        }
        catch (IOException) { }
        return 8766;
    }
}
