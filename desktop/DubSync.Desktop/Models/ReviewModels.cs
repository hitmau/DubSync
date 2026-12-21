using System.Globalization;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DubSync.Desktop.Models;

public sealed class EventListResponse
{
    [JsonPropertyName("events")]
    public List<ReviewEvent> Events { get; set; } = [];
}

public sealed class EventFilterOptions
{
    [JsonPropertyName("characters")]
    public List<string> Characters { get; set; } = [];

    [JsonPropertyName("emotions")]
    public List<string> Emotions { get; set; } = [];
}

public sealed class ReviewEvent : INotifyPropertyChanged
{
    private bool _isChecked;
    private bool _isSelectedInCaptureList;
    private bool _isFineSweepDivergence;
    private string _characterColor = "#A9C3D4";

    [JsonPropertyName("event_id")]
    public string EventId { get; set; } = "";

    /// <summary>Checkbox state in the Review list, used for bulk actions.</summary>
    [JsonIgnore]
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }

    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = "";

    [JsonPropertyName("sequence")]
    public int Sequence { get; set; }

    [JsonPropertyName("captured_at")]
    public string? CapturedAt { get; set; }

    [JsonPropertyName("game_trigger_ids")]
    public List<string> GameTriggerIds { get; set; } = [];

    [JsonPropertyName("start_time")]
    public double StartTime { get; set; }

    [JsonPropertyName("end_time")]
    public double? EndTime { get; set; }

    [JsonPropertyName("original_text")]
    public string OriginalText { get; set; } = "";

    [JsonPropertyName("processed_text")]
    public string? ProcessedText { get; set; }

    [JsonPropertyName("corrected_text")]
    public string? CorrectedText { get; set; }

    [JsonPropertyName("character")]
    public string? Character { get; set; }

    [JsonPropertyName("character_profile_id")]
    public string? CharacterProfileId { get; set; }

    [JsonPropertyName("region_id")]
    public string? RegionId { get; set; }

    [JsonPropertyName("emotion")]
    public string? Emotion { get; set; }

    [JsonPropertyName("confidence")]
    public double Confidence { get; set; }

    [JsonPropertyName("segment_id")]
    public string SegmentId { get; set; } = "";

    [JsonPropertyName("review_status")]
    public string ReviewStatus { get; set; } = "pending";

    [JsonPropertyName("best_frame_path")]
    public string? BestFramePath { get; set; }

    [JsonPropertyName("start_frame_path")]
    public string? StartFramePath { get; set; }

    [JsonPropertyName("before_frame_path")]
    public string? BeforeFramePath { get; set; }

    [JsonPropertyName("end_frame_path")]
    public string? EndFramePath { get; set; }

    [JsonPropertyName("crop_path")]
    public string? CropPath { get; set; }

    [JsonPropertyName("assets_json")]
    public JsonElement Assets { get; set; }

    [JsonPropertyName("ocr_observations_json")]
    public JsonElement OcrObservations { get; set; }

    [JsonPropertyName("occurrence_ids")]
    public List<string> OccurrenceIds { get; set; } = [];

    [JsonIgnore]
    public string TimeLabel => FormatTime(StartTime);

    [JsonIgnore]
    public string EndLabel => EndTime is null ? "—" : FormatTime(EndTime.Value);

    [JsonIgnore]
    public string TextForList => !string.IsNullOrWhiteSpace(CorrectedText)
        ? CorrectedText! : !string.IsNullOrWhiteSpace(ProcessedText) ? ProcessedText! : OriginalText;

    [JsonIgnore]
    public string CharacterLabel => string.IsNullOrWhiteSpace(Character) ? "—" : Character!;

    [JsonIgnore]
    public string StatusLabel => ReviewStatus switch
    {
        "pending" => "Pendente",
        "accepted" => "Confirmado",
        "corrected" => "Corrigido",
        "discarded" => "Descartado",
        "merged" => "Unido",
        _ => ReviewStatus
    };

    /// <summary>Colour of the status pill in the Review list (one colour per status).</summary>
    [JsonIgnore]
    public string ReviewStatusColor => ReviewStatus switch
    {
        "accepted" => "#24C78A",
        "corrected" => "#4EA1FF",
        "discarded" => "#8794A5",
        "merged" => "#B28CFF",
        "pending" when Confidence < 0.68 => "#F16B72",
        _ => "#E6B75A"
    };

    [JsonIgnore]
    public string ReviewStatusIcon => ReviewStatus switch
    {
        "accepted" => "✓",
        "corrected" => "✎",
        "discarded" => "✕",
        "merged" => "⇄",
        "pending" when Confidence < 0.68 => "!",
        _ => "○"
    };

    [JsonIgnore]
    public string StatusDisplayLabel => _isFineSweepDivergence
        ? $"{StatusBaseLabel} · Divergência"
        : StatusBaseLabel;

    [JsonIgnore]
    public string StatusBaseLabel => ReviewStatus switch
    {
        "accepted" => "✓ Concluído na Captura",
        "corrected" => "✎ Corrigido · pronto para revisar",
        "discarded" => "○ Descartado",
        "pending" when Confidence < 0.68 => "◷ Baixa confiança · revisar",
        "pending" => "○ Pendente",
        "merged" => "Unido",
        _ => ReviewStatus
    };

    [JsonIgnore]
    public string StatusColor => _isFineSweepDivergence ? "#F4C44E" : ReviewStatus switch
    {
        "accepted" or "corrected" => "#24C78A",
        "discarded" or "merged" => "#8794A5",
        "pending" when Confidence < 0.68 => "#F16B72",
        _ => "#E6B75A"
    };

    [JsonIgnore]
    public bool IsFineSweepDivergence
    {
        get => _isFineSweepDivergence;
        set
        {
            if (_isFineSweepDivergence == value) return;
            _isFineSweepDivergence = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFineSweepDivergence)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusDisplayLabel)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusColor)));
        }
    }

    [JsonIgnore]
    public string CharacterColor
    {
        get => _characterColor;
        set
        {
            if (_characterColor == value) return;
            _characterColor = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CharacterColor)));
        }
    }

    [JsonIgnore]
    public string ConfidenceLabel => double.IsFinite(Confidence) ? $"{Confidence:P0}" : "—";

    [JsonIgnore]
    public string OccurrenceLabel => OccurrenceIds.Count == 0 ? "—" : string.Join(", ", OccurrenceIds);

    [JsonIgnore]
    public string OccurrenceShortLabel
    {
        get
        {
            if (OccurrenceIds.Count == 0) return "—";
            static string ShortId(string id) => id.Length > 10 ? id[^8..] : id;
            return ShortId(OccurrenceIds[0]) + (OccurrenceIds.Count > 1 ? $" +{OccurrenceIds.Count - 1}" : "");
        }
    }

    [JsonIgnore]
    public string StartPreciseLabel => FormatPreciseTime(StartTime);

    [JsonIgnore]
    public string EndPreciseLabel => EndTime is { } end ? FormatPreciseTime(end) : "—";

    [JsonIgnore]
    public string DurationLabel => EndTime is { } end && end >= StartTime
        ? $"{(end - StartTime).ToString("0.00", CultureInfo.InvariantCulture)}s" : "—";

    [JsonIgnore]
    public string ConfidenceDecimalLabel => SegmentId is "manual" or "duplicate"
        ? "Manual" : double.IsFinite(Confidence) ? Confidence.ToString("0.00", CultureInfo.InvariantCulture) : "—";

    [JsonIgnore]
    public bool IsSelectedInCaptureList
    {
        get => _isSelectedInCaptureList;
        set
        {
            if (_isSelectedInCaptureList == value) return;
            _isSelectedInCaptureList = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelectedInCaptureList)));
        }
    }

    public void UpdateFrom(ReviewEvent source)
    {
        EventId = source.EventId;
        SessionId = source.SessionId;
        Sequence = source.Sequence;
        CapturedAt = source.CapturedAt;
        GameTriggerIds = source.GameTriggerIds;
        StartTime = source.StartTime;
        EndTime = source.EndTime;
        OriginalText = source.OriginalText;
        ProcessedText = source.ProcessedText;
        CorrectedText = source.CorrectedText;
        Character = source.Character;
        CharacterProfileId = source.CharacterProfileId;
        RegionId = source.RegionId;
        Emotion = source.Emotion;
        Confidence = source.Confidence;
        SegmentId = source.SegmentId;
        ReviewStatus = source.ReviewStatus;
        BestFramePath = source.BestFramePath;
        StartFramePath = source.StartFramePath;
        BeforeFramePath = source.BeforeFramePath;
        EndFramePath = source.EndFramePath;
        CropPath = source.CropPath;
        Assets = source.Assets;
        OcrObservations = source.OcrObservations;
        OccurrenceIds = source.OccurrenceIds;

        foreach (var propertyName in new[]
        {
            nameof(EventId), nameof(SessionId), nameof(Sequence), nameof(StartTime), nameof(EndTime),
            nameof(TimeLabel), nameof(EndLabel), nameof(StartPreciseLabel), nameof(EndPreciseLabel), nameof(DurationLabel),
            nameof(OriginalText), nameof(ProcessedText), nameof(CorrectedText), nameof(TextForList),
            nameof(Character), nameof(CharacterLabel), nameof(CharacterProfileId), nameof(RegionId), nameof(Emotion),
            nameof(Confidence), nameof(ConfidenceLabel), nameof(ConfidenceDecimalLabel), nameof(SegmentId),
            nameof(ReviewStatus), nameof(StatusLabel), nameof(ReviewStatusColor), nameof(ReviewStatusIcon), nameof(StatusDisplayLabel), nameof(StatusBaseLabel), nameof(StatusColor),
            nameof(BestFramePath), nameof(StartFramePath), nameof(BeforeFramePath), nameof(EndFramePath), nameof(CropPath),
            nameof(Assets), nameof(OcrObservations), nameof(OccurrenceIds), nameof(OccurrenceLabel), nameof(OccurrenceShortLabel)
        })
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    public void UpdateTimes(double startTime, double? endTime)
    {
        StartTime = startTime;
        EndTime = endTime;
        foreach (var propertyName in new[]
        {
            nameof(StartTime), nameof(EndTime), nameof(TimeLabel), nameof(EndLabel),
            nameof(StartPreciseLabel), nameof(EndPreciseLabel), nameof(DurationLabel)
        })
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "—";
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1
            ? time.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : time.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }

    private static string FormatPreciseTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "—";
        return TimeSpan.FromSeconds(seconds).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);
    }
}
