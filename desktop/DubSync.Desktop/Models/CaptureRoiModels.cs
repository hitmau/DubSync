using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace DubSync.Desktop.Models;

public abstract class RoiObservableModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }
}

public sealed class CaptureRoiRegion : RoiObservableModel
{
    private string _roiId = Guid.NewGuid().ToString();
    private string _name = "ROI 1";
    private double _x = 8;
    private double _y = 63;
    private double _width = 84;
    private double _height = 32;
    private string _color = "#E43C46";
    private bool _enabled = true;
    private bool _visible = true;
    private bool _locked;
    private bool _lifetimeEnabled;
    private bool _motionEnabled;
    private bool _speakerEnabled;
    private bool _characterDetectionEnabled;
    private bool _prefixBeforeColon = true;
    private string _characterDelimiter = ":";
    private bool? _characterColorDetectionEnabled;
    private CaptureRoiBox _speakerRegion = new() { X = 8, Y = 55, Width = 84, Height = 8 };

    public string RoiId { get => _roiId; set => Set(ref _roiId, value); }
    public string Name { get => _name; set => Set(ref _name, value); }
    public double X { get => _x; set => Set(ref _x, value); }
    public double Y { get => _y; set => Set(ref _y, value); }
    public double Width { get => _width; set => Set(ref _width, value); }
    public double Height { get => _height; set => Set(ref _height, value); }
    public string Color { get => _color; set => Set(ref _color, value); }
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public bool Visible { get => _visible; set => Set(ref _visible, value); }
    public bool Locked { get => _locked; set => Set(ref _locked, value); }
    public bool LifetimeEnabled { get => _lifetimeEnabled; set => Set(ref _lifetimeEnabled, value); }
    public ObservableCollection<CaptureRoiLifetimeWindow> LifetimeWindows { get; set; } = [];
    public bool MotionEnabled { get => _motionEnabled; set => Set(ref _motionEnabled, value); }
    public ObservableCollection<CaptureRoiMotionKeyframe> MotionKeyframes { get; set; } = [];
    public bool SpeakerEnabled { get => _speakerEnabled; set => Set(ref _speakerEnabled, value); }
    public CaptureRoiBox SpeakerRegion { get => _speakerRegion; set => Set(ref _speakerRegion, value); }
    public bool CharacterDetectionEnabled { get => _characterDetectionEnabled; set => Set(ref _characterDetectionEnabled, value); }
    public bool PrefixBeforeColon { get => _prefixBeforeColon; set => Set(ref _prefixBeforeColon, value); }
    public string CharacterDelimiter { get => _characterDelimiter; set => Set(ref _characterDelimiter, value); }
    public ObservableCollection<CaptureRoiColorRule> ColorRules { get; set; } = [];
    // Old ROI files had color rules but no activation flag. Treat those as enabled,
    // while preserving an explicit false in newly saved configurations.
    public bool CharacterColorDetectionEnabled
    {
        get => _characterColorDetectionEnabled ?? ColorRules.Count > 0;
        set => Set(ref _characterColorDetectionEnabled, value);
    }
    [JsonIgnore]
    public IReadOnlyList<CaptureRoiModeOption> ModeOptions => CaptureRoiLifetimeWindow.ModeOptions;

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? "Nova ROI" : Name;

    public CaptureRoiRegion Copy()
    {
        return new CaptureRoiRegion
        {
            RoiId = RoiId,
            Name = Name,
            X = X,
            Y = Y,
            Width = Width,
            Height = Height,
            Color = Color,
            Enabled = Enabled,
            Visible = Visible,
            Locked = Locked,
            LifetimeEnabled = LifetimeEnabled,
            LifetimeWindows = new ObservableCollection<CaptureRoiLifetimeWindow>(LifetimeWindows.Select(item => item.Copy())),
            MotionEnabled = MotionEnabled,
            MotionKeyframes = new ObservableCollection<CaptureRoiMotionKeyframe>(MotionKeyframes.Select(item => item.Copy())),
            SpeakerEnabled = SpeakerEnabled,
            SpeakerRegion = SpeakerRegion.Copy(),
            CharacterDetectionEnabled = CharacterDetectionEnabled,
            PrefixBeforeColon = PrefixBeforeColon,
            CharacterDelimiter = CharacterDelimiter,
            CharacterColorDetectionEnabled = CharacterColorDetectionEnabled,
            ColorRules = new ObservableCollection<CaptureRoiColorRule>(ColorRules.Select(item => item.Copy()))
        };
    }
}

public sealed class CaptureRoiBox : RoiObservableModel
{
    private double _x;
    private double _y;
    private double _width = 1;
    private double _height = 1;

    public double X { get => _x; set => Set(ref _x, value); }
    public double Y { get => _y; set => Set(ref _y, value); }
    public double Width { get => _width; set => Set(ref _width, value); }
    public double Height { get => _height; set => Set(ref _height, value); }

    public CaptureRoiBox Copy() => new() { X = X, Y = Y, Width = Width, Height = Height };
}

public sealed class CaptureRoiLifetimeWindow : RoiObservableModel
{
    private string _mode = "relative";
    private double _start;
    private double _end = 60;

    public string Mode { get => _mode; set => Set(ref _mode, value); }
    public double Start { get => _start; set => Set(ref _start, value); }
    public double End { get => _end; set => Set(ref _end, value); }
    public static IReadOnlyList<CaptureRoiModeOption> ModeOptions { get; } =
    [new("relative", "Relativo ao bloco"), new("absolute", "Vídeo completo")];

    public CaptureRoiLifetimeWindow Copy() => new() { Mode = Mode, Start = Start, End = End };
}

public sealed class CaptureRoiMotionKeyframe : RoiObservableModel
{
    private string _mode = "relative";
    private double _time;
    private double _x = 8;
    private double _y = 63;
    private double _width = 84;
    private double _height = 32;

    public string Mode { get => _mode; set => Set(ref _mode, value); }
    public double Time { get => _time; set => Set(ref _time, value); }
    public double X { get => _x; set => Set(ref _x, value); }
    public double Y { get => _y; set => Set(ref _y, value); }
    public double Width { get => _width; set => Set(ref _width, value); }
    public double Height { get => _height; set => Set(ref _height, value); }
    public static IReadOnlyList<CaptureRoiModeOption> ModeOptions { get; } =
    [new("relative", "Relativo ao bloco"), new("absolute", "Vídeo completo")];

    public CaptureRoiMotionKeyframe Copy() => new()
    {
        Mode = Mode, Time = Time, X = X, Y = Y, Width = Width, Height = Height
    };
}

public sealed class CaptureRoiColorRule : RoiObservableModel
{
    private string _name = "";
    private string _color = "#FFFFFF";
    private double _tolerance = 100;

    public string Name { get => _name; set => Set(ref _name, value); }
    public string Color { get => _color; set => Set(ref _color, value); }
    public double Tolerance { get => _tolerance; set => Set(ref _tolerance, value); }
    public CaptureRoiColorRule Copy() => new() { Name = Name, Color = Color, Tolerance = Tolerance };
}

public sealed class CaptureRoiCharacterProfile : RoiObservableModel
{
    private string _characterId = Guid.NewGuid().ToString();
    private string _roiId = "";
    private string _name = "";
    private string _alias = "";
    private string _color = "#4B8EE8";
    private string _notes = "";
    private string? _photoName;
    private long _photoBytes;
    private string? _photoUrl;
    private byte[]? _photoData;
    private string? _sampleMp3Name;
    private long _sampleMp3Bytes;
    private string? _photoPath;
    private string? _audioPath;
    private string? _dubbingCharacterId;
    private bool _dubbingNameVerified;
    private bool _identityVerificationEnabled;
    private string? _selectedVoiceProfileId;
    private string? _initialVoiceProfileId;
    private bool _voiceSelectionEnabled;
    private string _voiceMappingMessage = "";

    [JsonPropertyName("character_id")]
    public string CharacterId { get => _characterId; set => Set(ref _characterId, value); }
    [JsonPropertyName("roi_id")]
    public string RoiId { get => _roiId; set => Set(ref _roiId, value); }
    [JsonPropertyName("name")]
    public string Name { get => _name; set => Set(ref _name, value); }
    [JsonPropertyName("alias")]
    public string Alias { get => _alias; set => Set(ref _alias, value); }
    [JsonPropertyName("color")]
    public string Color { get => _color; set => Set(ref _color, value); }
    [JsonPropertyName("notes")]
    public string Notes { get => _notes; set => Set(ref _notes, value); }
    [JsonPropertyName("photo_name")]
    public string? PhotoName { get => _photoName; set => Set(ref _photoName, value); }
    [JsonPropertyName("photo_bytes")]
    public long PhotoBytes { get => _photoBytes; set => Set(ref _photoBytes, value); }
    [JsonPropertyName("photo_url")]
    public string? PhotoUrl { get => _photoUrl; set => Set(ref _photoUrl, value); }
    [JsonIgnore]
    public byte[]? PhotoData { get => _photoData; set => Set(ref _photoData, value); }
    [JsonPropertyName("sample_mp3_name")]
    public string? SampleMp3Name { get => _sampleMp3Name; set => Set(ref _sampleMp3Name, value); }
    [JsonPropertyName("sample_mp3_bytes")]
    public long SampleMp3Bytes { get => _sampleMp3Bytes; set => Set(ref _sampleMp3Bytes, value); }

    [JsonIgnore]
    public string? PhotoPath { get => _photoPath; set => Set(ref _photoPath, value); }

    [JsonIgnore]
    public string? AudioPath { get => _audioPath; set => Set(ref _audioPath, value); }

    // The voice assignment belongs to DubSync's dubbing character, not to the ROI profile JSON.
    [JsonIgnore]
    public string? DubbingCharacterId { get => _dubbingCharacterId; set => Set(ref _dubbingCharacterId, value); }
    [JsonIgnore]
    public bool DubbingNameVerified { get => _dubbingNameVerified; set => Set(ref _dubbingNameVerified, value); }
    [JsonIgnore]
    public bool IdentityVerificationEnabled { get => _identityVerificationEnabled; set => Set(ref _identityVerificationEnabled, value); }
    [JsonIgnore]
    public string? SelectedVoiceProfileId { get => _selectedVoiceProfileId; set => Set(ref _selectedVoiceProfileId, value); }
    [JsonIgnore]
    public string? InitialVoiceProfileId { get => _initialVoiceProfileId; set => Set(ref _initialVoiceProfileId, value); }
    [JsonIgnore]
    public bool VoiceSelectionEnabled { get => _voiceSelectionEnabled; set => Set(ref _voiceSelectionEnabled, value); }
    [JsonIgnore]
    public string VoiceMappingMessage { get => _voiceMappingMessage; set => Set(ref _voiceMappingMessage, value); }
    [JsonIgnore]
    public ObservableCollection<CaptureRoiVoiceOption> VoiceOptions { get; set; } = [];

    [JsonIgnore]
    public string Initial
    {
        get
        {
            var value = string.IsNullOrWhiteSpace(Alias) ? Name : Alias;
            value = value?.Trim() ?? "";
            return value.Length == 0 ? "?" : value[..1].ToUpperInvariant();
        }
    }
}

public sealed record CaptureRoiVoiceOption(string? VoiceProfileId, string DisplayLabel);

public sealed record CaptureRoiModeOption(string Value, string Label);

public sealed class RoiCharacterListResponse
{
    [System.Text.Json.Serialization.JsonPropertyName("characters")]
    public List<CaptureRoiCharacterProfile> Characters { get; set; } = [];
}
