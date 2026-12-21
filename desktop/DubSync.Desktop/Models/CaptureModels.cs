using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DubSync.Desktop.Models;

public sealed class CaptureSessionListResponse
{
    [JsonPropertyName("sessions")]
    public List<CaptureSession> Sessions { get; set; } = [];
}

public sealed class CaptureVideoPlan
{
    [JsonPropertyName("video_duration")]
    public double VideoDuration { get; set; }

    [JsonPropertyName("sessions")]
    public List<CaptureSession> Sessions { get; set; } = [];

    [JsonPropertyName("sectors")]
    public List<CaptureVideoSector> Sectors { get; set; } = [];
}

public sealed class CaptureTimelineMarkerList
{
    [JsonPropertyName("markers")]
    public List<CaptureTimelineMarker> Markers { get; set; } = [];
}

public sealed class CaptureTimelineMarker
{
    [JsonPropertyName("marker_id")]
    public string MarkerId { get; set; } = "";

    [JsonPropertyName("source_time")]
    public double SourceTime { get; set; }

    [JsonPropertyName("label")]
    public string Label { get; set; } = "Início de áudio";
}

public sealed class CaptureVideoSector
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("offset")]
    public double Offset { get; set; }

    [JsonPropertyName("duration")]
    public double Duration { get; set; }

    [JsonPropertyName("block_duration_seconds")]
    public double BlockDurationSeconds { get; set; }

    [JsonPropertyName("planned")]
    public bool Planned { get; set; }

    [JsonPropertyName("path")]
    public string? Path { get; set; }
}

public sealed class CaptureSession
{
    [JsonPropertyName("sector_index")]
    public int SectorIndex { get; set; }

    [JsonPropertyName("project_start")]
    public double ProjectStart { get; set; }
    [JsonPropertyName("session_id")]
    public string SessionId { get; set; } = "";

    [JsonPropertyName("project_video_id")]
    public string ProjectVideoId { get; set; } = "";

    [JsonPropertyName("source_type")]
    public string SourceType { get; set; } = "";

    [JsonPropertyName("source_uri")]
    public string SourceUri { get; set; } = "";

    [JsonPropertyName("source_start")]
    public double SourceStart { get; set; }

    [JsonPropertyName("requested_duration")]
    public double RequestedDuration { get; set; }

    [JsonPropertyName("state")]
    public string State { get; set; } = "";

    [JsonPropertyName("detail")]
    public string Detail { get; set; } = "";

    [JsonPropertyName("error")]
    public string Error { get; set; } = "";

    [JsonPropertyName("language")]
    public string Language { get; set; } = "";

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("current_source_time")]
    public double? CurrentSourceTime { get; set; }

    [JsonPropertyName("progress")]
    public CaptureProgress? Progress { get; set; }

    [JsonPropertyName("stats")]
    public CaptureProgress? Stats { get; set; }

    [JsonPropertyName("effective_fps")]
    public double? EffectiveFps { get; set; }

    [JsonPropertyName("analysis_fps_actual")]
    public double? AnalysisFpsActual { get; set; }

    [JsonPropertyName("frames_captured")]
    public int FramesCaptured { get; set; }

    [JsonPropertyName("current_segment")]
    public int? CurrentSegment { get; set; }

    [JsonPropertyName("current_file")]
    public string CurrentFile { get; set; } = "";

    [JsonPropertyName("timing_quality")]
    public string TimingQuality { get; set; } = "";

    [JsonPropertyName("timing_error_ms")]
    public double? TimingErrorMs { get; set; }

    [JsonPropertyName("cpu_percent")]
    public double? CpuPercent { get; set; }

    [JsonPropertyName("gpu_percent")]
    public double? GpuPercent { get; set; }

    [JsonPropertyName("memory_mb")]
    public double? MemoryMb { get; set; }

    [JsonPropertyName("ready_for_calibration")]
    public bool ReadyForCalibration { get; set; }

    [JsonPropertyName("config_json")]
    public JsonElement Config { get; set; }

    [JsonPropertyName("runtime_resume_available")]
    public bool RuntimeResumeAvailable { get; set; }

    [JsonPropertyName("needs_window_rebind")]
    public bool NeedsWindowRebind { get; set; }

    [JsonPropertyName("needs_source_rebind")]
    public bool NeedsSourceRebind { get; set; }

    [JsonPropertyName("capture_source")]
    public RuntimeCaptureSource? CaptureSource { get; set; }

    [JsonPropertyName("runtime_checkpoint")]
    public RuntimeCaptureCheckpoint? RuntimeCheckpoint { get; set; }

    [JsonPropertyName("runtime_window")]
    public RuntimeWindowIdentity? RuntimeWindow { get; set; }

    [JsonIgnore]
    public string StateLabel => State switch
    {
        "queued" => "Na fila",
        "downloading" => "Baixando",
        "preparing" => "Preparando",
        "running" => "Analisando",
        "pausing" => "Pausando",
        "paused" => "Pausado · pronto para retomar",
        "runtime_interrupted" => "Interrompido · ponto salvo para retomar",
        "stopping" => "Encerrando",
        "stopped" => "Interrompido",
        "complete" => "Concluído",
        "failed" => "Falhou",
        _ => string.IsNullOrWhiteSpace(State) ? "Desconhecido" : State
    };

    [JsonIgnore]
    public string TimeLabel => FormatTime(CurrentSourceTime ?? SourceStart);

    [JsonIgnore]
    public string DurationLabel => $"{RequestedDuration / 60:0.#} min";

    [JsonIgnore]
    public bool IsPaused => State == "paused";

    [JsonIgnore]
    public bool IsRunning => State is "queued" or "downloading" or "running" or "processing" or "pausing" or "stopping"
        || State == "preparing" && (!ReadyForCalibration || AnalysisStarted);

    [JsonIgnore]
    public bool CanContinue => State is "paused" or "stopped" or "failed" or "runtime_interrupted";

    [JsonIgnore]
    public bool CanContinueYoutube => SourceType != "youtube" || State == "paused" ||
        (!AnalysisStarted && (State is "stopped" or "failed"));

    [JsonIgnore]
    public bool AnalysisStarted => Config.ValueKind == JsonValueKind.Object &&
        Config.TryGetProperty("analysis_started", out var started) && started.ValueKind == JsonValueKind.True;

    [JsonIgnore]
    public bool CanStartYoutubeAnalysis => SourceType == "youtube" && State == "preparing" &&
        ReadyForCalibration && !AnalysisStarted;

    [JsonIgnore]
    public bool IsComplete => State == "complete";

    private static string FormatTime(double? seconds)
    {
        if (seconds is null || !double.IsFinite(seconds.Value) || seconds < 0) return "—";
        var value = TimeSpan.FromSeconds(seconds.Value);
        return value.TotalHours >= 1 ? value.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : value.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }
}

public sealed class CaptureProgress
{
    [JsonPropertyName("percent")]
    public double? Percent { get; set; }

    [JsonPropertyName("effective_fps")]
    public double? EffectiveFps { get; set; }

    [JsonPropertyName("download_status")]
    public string DownloadStatus { get; set; } = "";

    [JsonPropertyName("stage")]
    public string Stage { get; set; } = "";

    [JsonPropertyName("activity_message")]
    public string ActivityMessage { get; set; } = "";

    [JsonPropertyName("current_source_time")]
    public double? CurrentSourceTime { get; set; }

    [JsonPropertyName("frames_seen")]
    public int FramesSeen { get; set; }

    [JsonPropertyName("frames_analyzed")]
    public int FramesAnalyzed { get; set; }

    [JsonPropertyName("ocr_calls")]
    public int OcrCalls { get; set; }

    [JsonPropertyName("ocr_failures")]
    public int OcrFailures { get; set; }

    [JsonPropertyName("events_created")]
    public int EventsCreated { get; set; }

    [JsonPropertyName("events_deduplicated")]
    public int EventsDeduplicated { get; set; }

    [JsonPropertyName("frames_total")]
    public int? FramesTotal { get; set; }

    [JsonPropertyName("frames_indexed")]
    public int FramesIndexed { get; set; }

    [JsonPropertyName("estimated_index_frames")]
    public int? EstimatedIndexFrames { get; set; }

    [JsonPropertyName("index_progress_percent")]
    public double? IndexProgressPercent { get; set; }

    [JsonPropertyName("current_frame_id")]
    public int? CurrentFrameId { get; set; }

    [JsonPropertyName("current_region")]
    public string CurrentRegion { get; set; } = "";

    [JsonPropertyName("last_ocr_text")]
    public string LastOcrText { get; set; } = "";

    [JsonPropertyName("last_ocr_confidence")]
    public double? LastOcrConfidence { get; set; }

    [JsonPropertyName("last_ocr_source_time")]
    public double? LastOcrSourceTime { get; set; }

    [JsonPropertyName("recent_activity")]
    public List<CaptureActivityEntry> RecentActivity { get; set; } = [];

    [JsonPropertyName("detection_ms_avg")]
    public double? DetectionMsAvg { get; set; }

    [JsonPropertyName("ocr_ms_avg")]
    public double? OcrMsAvg { get; set; }
}

public sealed class CaptureActivityEntry
{
    [JsonPropertyName("at")]
    public DateTimeOffset? At { get; set; }

    [JsonPropertyName("stage")]
    public string Stage { get; set; } = "";

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    [JsonPropertyName("frame_id")]
    public int? FrameId { get; set; }

    [JsonPropertyName("source_time")]
    public double? SourceTime { get; set; }
}

public sealed class FilePreview
{
    [JsonPropertyName("image")]
    public string? Image { get; set; }

    [JsonPropertyName("video_duration")]
    public double VideoDuration { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }
}

public sealed class RuntimeWindowListResponse
{
    [JsonPropertyName("windows")]
    public List<RuntimeWindow> Windows { get; set; } = [];
}

public sealed class RuntimeMonitorListResponse
{
    [JsonPropertyName("monitors")]
    public List<RuntimeMonitor> Monitors { get; set; } = [];
}

public sealed class RuntimeMonitor
{
    [JsonPropertyName("monitor_index")]
    public int MonitorIndex { get; set; }

    [JsonPropertyName("left")]
    public int Left { get; set; }

    [JsonPropertyName("top")]
    public int Top { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("label")]
    public string Label { get; set; } = "";

    [JsonIgnore]
    public string DisplayLabel => Label;
}

public sealed class RuntimeCaptureSource
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "window";

    [JsonPropertyName("monitor_index")]
    public int? MonitorIndex { get; set; }

    [JsonPropertyName("monitor_label")]
    public string MonitorLabel { get; set; } = "";

    [JsonPropertyName("monitor_bounds")]
    public RuntimePixelRect? MonitorBounds { get; set; }

    [JsonPropertyName("capture_rect")]
    public RuntimePixelRect? CaptureRect { get; set; }

    [JsonPropertyName("area_rect")]
    public RuntimeAreaRect? AreaRect { get; set; }
}

public sealed class RuntimePixelRect
{
    [JsonPropertyName("left")]
    public int Left { get; set; }

    [JsonPropertyName("top")]
    public int Top { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }
}

public sealed class RuntimeAreaRect
{
    [JsonPropertyName("x")]
    public int X { get; set; }

    [JsonPropertyName("y")]
    public int Y { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }
}

public sealed class RuntimeWindow
{
    [JsonPropertyName("hwnd")]
    public long Handle { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("process_name")]
    public string ProcessName { get; set; } = "";

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("foreground")]
    public bool IsForeground { get; set; }

    [JsonIgnore]
    public string DisplayLabel => $"{(IsForeground ? "●  " : "   ")}{Title} · {ProcessName} · {Width} × {Height}";
}

public sealed class RuntimeWindowIdentity
{
    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("process_name")]
    public string ProcessName { get; set; } = "";
}

public sealed class RuntimeCaptureCheckpoint
{
    [JsonPropertyName("source_time")]
    public double? SourceTime { get; set; }

    [JsonPropertyName("saved_at")]
    public string? SavedAt { get; set; }

    [JsonPropertyName("frames_analyzed")]
    public int? FramesAnalyzed { get; set; }

    [JsonPropertyName("events_created")]
    public int? EventsCreated { get; set; }
}

public sealed class RuntimePendingEventList
{
    [JsonPropertyName("events")]
    public List<RuntimePendingEvent> Events { get; set; } = [];
}

public sealed class RuntimePendingEvent
{
    [JsonPropertyName("event_id")]
    public string EventId { get; set; } = "";

    [JsonPropertyName("sequence")]
    public int Sequence { get; set; }

    [JsonPropertyName("start_time")]
    public double StartTime { get; set; }

    [JsonPropertyName("processed_text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("character")]
    public string Character { get; set; } = "";

    [JsonPropertyName("ocr_confidence")]
    public double? OcrConfidence { get; set; }

    [JsonPropertyName("ocr_observation_count")]
    public int OcrObservationCount { get; set; }

    [JsonPropertyName("text_phash")]
    public string? TextPerceptualHash { get; set; }

    [JsonPropertyName("context_phash")]
    public string? ContextPerceptualHash { get; set; }

    [JsonPropertyName("evidence_image_count")]
    public int EvidenceImageCount { get; set; }

    [JsonPropertyName("evidence_roles")]
    public List<string> EvidenceRoles { get; set; } = [];

    [JsonIgnore]
    public RuntimeDialogueMatch? DialogueMatch { get; set; }

    [JsonIgnore]
    public bool DialogueMatchUnavailable { get; set; }

    [JsonIgnore]
    public RuntimeTakePlaybackAvailability? TakePlayback { get; set; }

    [JsonIgnore]
    public string DisplayLabel
    {
        get
        {
            var time = TimeSpan.FromSeconds(Math.Max(0, StartTime)).ToString(@"mm\:ss", CultureInfo.InvariantCulture);
            return $"{time}  ·  {(!string.IsNullOrWhiteSpace(Character) ? Character + ": " : "")}{Text}";
        }
    }
}

public sealed class RuntimeDialogueMatchResponse
{
    [JsonPropertyName("event_id")]
    public string EventId { get; set; } = "";

    [JsonPropertyName("ocr_text")]
    public string OcrText { get; set; } = "";

    [JsonPropertyName("match_elapsed_ms")]
    public double? MatchElapsedMs { get; set; }

    [JsonPropertyName("match")]
    public RuntimeDialogueMatch? Match { get; set; }

    [JsonPropertyName("take_playback")]
    public RuntimeTakePlaybackAvailability? TakePlayback { get; set; }
}

public sealed class RuntimeTakePlaybackAvailability
{
    [JsonPropertyName("available")]
    public bool Available { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("take_id")]
    public string? TakeId { get; set; }

    [JsonPropertyName("occurrence_id")]
    public string? OccurrenceId { get; set; }

    [JsonPropertyName("dub_text")]
    public string DubText { get; set; } = "";
}

public sealed class RuntimeTakeAudio
{
    public byte[] Audio { get; set; } = [];
    public string TakeId { get; set; } = "";
}

public sealed class RuntimeDialogueMatch
{
    [JsonPropertyName("line_id")]
    public string LineId { get; set; } = "";

    [JsonPropertyName("source_text")]
    public string SourceText { get; set; } = "";

    [JsonPropertyName("dub_text")]
    public string DubText { get; set; } = "";

    [JsonPropertyName("character")]
    public string Character { get; set; } = "";

    [JsonPropertyName("score")]
    public double Score { get; set; }

    [JsonPropertyName("strength")]
    public string Strength { get; set; } = "weak";

    [JsonPropertyName("matched_on")]
    public string MatchedOn { get; set; } = "source_text";

    [JsonPropertyName("character_match")]
    public bool CharacterMatch { get; set; }

    [JsonPropertyName("occurrence_count")]
    public int OccurrenceCount { get; set; }

    [JsonPropertyName("ambiguous")]
    public bool Ambiguous { get; set; }

    [JsonPropertyName("alternatives")]
    public List<RuntimeDialogueMatchAlternative> Alternatives { get; set; } = [];
}

public sealed class RuntimeDialogueMatchAlternative
{
    [JsonPropertyName("line_id")]
    public string LineId { get; set; } = "";

    [JsonPropertyName("source_text")]
    public string SourceText { get; set; } = "";

    [JsonPropertyName("dub_text")]
    public string DubText { get; set; } = "";

    [JsonPropertyName("character")]
    public string Character { get; set; } = "";

    [JsonPropertyName("score")]
    public double Score { get; set; }

    [JsonPropertyName("occurrence_count")]
    public int OccurrenceCount { get; set; }
}
