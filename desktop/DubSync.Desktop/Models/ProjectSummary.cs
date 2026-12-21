using System.Text.Json.Serialization;
using System.Globalization;

namespace DubSync.Desktop.Models;

public sealed partial class ProjectSummary
{
    [JsonPropertyName("project_id")]
    public string ProjectId { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("game_title")]
    public string GameTitle { get; set; } = "";

    [JsonPropertyName("game_version")]
    public string? GameVersion { get; set; }

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "";

    [JsonPropertyName("narrative_type")]
    public string NarrativeType { get; set; } = "unknown";

    [JsonPropertyName("original_language")]
    public string OriginalLanguage { get; set; } = "en";

    [JsonPropertyName("dub_language")]
    public string DubLanguage { get; set; } = "pt-BR";

    [JsonPropertyName("notes")]
    public string Notes { get; set; } = "";

    [JsonPropertyName("slug")]
    public string Slug { get; set; } = "";

    [JsonPropertyName("capture_language")]
    public string CaptureLanguage { get; set; } = "en";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "active";

    [JsonPropertyName("cover_path")]
    public string? CoverPath { get; set; }

    [JsonPropertyName("last_opened_at")]
    public string? LastOpenedAt { get; set; }

    [JsonPropertyName("summary")]
    public ProjectProgress Summary { get; set; } = new();

    [JsonIgnore]
    public string StatusLabel => NormalizedStatus switch
    {
        "active" => "ATIVO",
        "paused" => "PAUSADO",
        "completed" => "CONCLUÍDO",
        "archived" => "ARQUIVADO",
        _ => string.IsNullOrWhiteSpace(Status) ? "STATUS DESCONHECIDO" : Status.Trim().ToUpperInvariant()
    };

    [JsonIgnore]
    public string StatusBadgeBackground => NormalizedStatus switch
    {
        "active" => "#183B32",
        "paused" => "#443719",
        "completed" => "#173B50",
        "archived" => "#303B4B",
        _ => "#29364A"
    };

    [JsonIgnore]
    public string StatusBadgeBorder => NormalizedStatus switch
    {
        "active" => "#2E9B72",
        "paused" => "#B8872E",
        "completed" => "#3587A8",
        "archived" => "#69788C",
        _ => "#53657D"
    };

    [JsonIgnore]
    public string StatusBadgeForeground => NormalizedStatus switch
    {
        "active" => "#8AE4BD",
        "paused" => "#FFD27C",
        "completed" => "#8BD8F0",
        "archived" => "#C0CAD6",
        _ => "#D1D9E3"
    };

    [JsonIgnore]
    public string StageLabel => Summary.CurrentStage switch
    {
        "capture" => "Captura",
        "review" => "Revisão",
        "dubbing" => "Dublagem",
        "complete" => "Finalizado",
        _ => "Captura"
    };

    /// <summary>
    /// Workspace page that continues the project where it stopped, following the
    /// production order: capture, review, integration, then dubbing.
    /// </summary>
    [JsonIgnore]
    public string ContinuePage
    {
        get
        {
            if (Summary.CapturePercent < 100) return "capture";
            if (Summary.ReviewPercent < 100) return "review";
            // Dub first, then bring the approved dubbing into the game.
            if (Summary.DubbingPercent < 100) return "dubbing";
            return "integration";
        }
    }

    [JsonIgnore]
    public string OpenButtonLabel => ContinuePage switch
    {
        "review" => "Revisar  →",
        "integration" => "Integrar  →",
        "dubbing" => "Dublar  →",
        _ => "Capturar  →"
    };

    [JsonIgnore]
    public string OpenButtonTooltip => ContinuePage switch
    {
        "review" => $"Captura em {Summary.CapturePercent:0}%. Abre a Revisão ({Summary.ReviewPercent:0}% revisado).",
        "integration" => Summary.IntegrationStatus == "packaged"
            ? "Dublagem aprovada e pacote pronto. Abre a Integração para testar no jogo."
            : "Dublagem aprovada. Abre a Integração para levar as falas para dentro do jogo.",
        "dubbing" => $"Revisão concluída. Abre a Dublagem ({Summary.DubbingPercent:0}% das falas com take aprovado).",
        _ => $"Captura em {Summary.CapturePercent:0}%. Abre a Captura para continuar."
    };

    [JsonIgnore]
    public string LastActivityLabel
    {
        get
        {
            var value = Summary.LastActivity ?? LastOpenedAt;
            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
                return $"Última atividade: {parsed.ToLocalTime().ToString("d 'de' MMM 'de' yyyy, HH:mm", CultureInfo.GetCultureInfo("pt-BR"))}";

            return "Última atividade: sem registro";
        }
    }

    [JsonIgnore]
    public string CoverUrl { get; set; } = "";

    [JsonIgnore]
    private string NormalizedStatus => (Status ?? "").Trim().ToLowerInvariant();
}

public sealed class ProjectProgress
{
    [JsonPropertyName("sessions")]
    public int Sessions { get; set; }

    [JsonPropertyName("dialogues")]
    public int Dialogues { get; set; }

    [JsonPropertyName("reviewed")]
    public int Reviewed { get; set; }

    [JsonPropertyName("characters")]
    public int Characters { get; set; }

    [JsonPropertyName("takes")]
    public int Takes { get; set; }

    [JsonPropertyName("approved_takes")]
    public int ApprovedTakes { get; set; }

    [JsonPropertyName("progress_percent")]
    public double ProgressPercent { get; set; }

    [JsonPropertyName("current_stage")]
    public string CurrentStage { get; set; } = "capture";

    [JsonPropertyName("stage_progress_percent")]
    public double StageProgressPercent { get; set; }

    [JsonPropertyName("last_activity")]
    public string? LastActivity { get; set; }

    [JsonPropertyName("lines")]
    public int Lines { get; set; }

    [JsonPropertyName("capture_progress_percent")]
    public double CapturePercent { get; set; }

    [JsonPropertyName("translation_progress_percent")]
    public double TranslationPercent { get; set; }

    [JsonPropertyName("review_progress_percent")]
    public double ReviewPercent { get; set; }

    [JsonPropertyName("character_progress_percent")]
    public double CharacterPercent { get; set; }

    [JsonPropertyName("voice_progress_percent")]
    public double VoicePercent { get; set; }

    [JsonPropertyName("generated_progress_percent")]
    public double GeneratedPercent { get; set; }

    [JsonPropertyName("dubbing_progress_percent")]
    public double DubbingPercent { get; set; }

    [JsonPropertyName("voiced_characters")]
    public int VoicedCharacters { get; set; }

    [JsonPropertyName("ready_characters")]
    public int ReadyCharacters { get; set; }

    [JsonPropertyName("resolved_dialogues")]
    public int ResolvedDialogues { get; set; }

    [JsonPropertyName("generated_lines")]
    public int GeneratedLines { get; set; }

    [JsonPropertyName("approved_lines")]
    public int ApprovedLines { get; set; }

    [JsonPropertyName("translated_lines")]
    public int TranslatedLines { get; set; }

    [JsonPropertyName("lines_with_character")]
    public int LinesWithCharacter { get; set; }

    [JsonPropertyName("integration_status")]
    public string IntegrationStatus { get; set; } = "none";

    [JsonIgnore]
    public string IntegrationLabel => IntegrationStatus switch
    {
        "packaged" => "Integração pronta",
        "configured" => "Integração configurada",
        "profile" => "Integração em rascunho",
        _ => "Sem integração"
    };

    [JsonIgnore]
    public string IntegrationBrush => IntegrationStatus switch
    {
        "packaged" => "#56D1C6",
        "configured" => "#8AE4BD",
        "profile" => "#FFD27C",
        _ => "#6F8196"
    };
}

public sealed class ProjectListResponse
{
    [JsonPropertyName("projects")]
    public List<ProjectSummary> Projects { get; set; } = [];
}

public sealed class ProjectOpenResponse
{
    [JsonPropertyName("project")]
    public ProjectSummary Project { get; set; } = new();

    [JsonPropertyName("url")]
    public string Url { get; set; } = "";
}

public sealed class ProjectVideoProgressResponse
{
    [JsonPropertyName("project_id")]
    public string ProjectId { get; set; } = "";

    [JsonPropertyName("summary")]
    public ProjectVideoProgressSummary Summary { get; set; } = new();

    [JsonPropertyName("videos")]
    public List<ProjectVideoProgressItem> Videos { get; set; } = [];

    [JsonPropertyName("storage")]
    public ProjectStorageSummary Storage { get; set; } = new();
}

public sealed class ProjectStorageSummary
{
    [JsonPropertyName("project_root")] public string ProjectRoot { get; set; } = "";
    [JsonPropertyName("disk_total_bytes")] public long DiskTotalBytes { get; set; }
    [JsonPropertyName("disk_free_bytes")] public long DiskFreeBytes { get; set; }
    [JsonPropertyName("videos_bytes")] public long VideosBytes { get; set; }
    [JsonPropertyName("dubbing_bytes")] public long DubbingBytes { get; set; }

    [JsonIgnore]
    public string DiskSpaceLabel => DiskTotalBytes > 0
        ? $"{FormatBytes(DiskFreeBytes)} livres de {FormatBytes(DiskTotalBytes)}"
        : "Espaço em disco indisponível";

    [JsonIgnore] public string VideosSpaceLabel => FormatBytes(VideosBytes);
    [JsonIgnore] public string DubbingSpaceLabel => FormatBytes(DubbingBytes);

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value.ToString("0.##", CultureInfo.CurrentCulture)} {units[unit]}";
    }
}

public sealed class ProjectVideoProgressSummary
{
    [JsonPropertyName("videos_total")] public int VideosTotal { get; set; }
    [JsonPropertyName("videos_with_capture")] public int VideosWithCapture { get; set; }
    [JsonPropertyName("blocks_total")] public int BlocksTotal { get; set; }
    [JsonPropertyName("blocks_completed")] public int BlocksCompleted { get; set; }
    [JsonPropertyName("events_total")] public int EventsTotal { get; set; }
    [JsonPropertyName("confirmed_dialogues")] public int ConfirmedDialogues { get; set; }
    [JsonPropertyName("resolved_dialogues")] public int ResolvedDialogues { get; set; }
    [JsonPropertyName("dubbing_eligible")] public int DubbingEligible { get; set; }
    [JsonPropertyName("dubbing_approved")] public int DubbingApproved { get; set; }
    [JsonPropertyName("characters")] public int Characters { get; set; }
    [JsonPropertyName("capture_percent")] public double CapturePercent { get; set; }
    [JsonPropertyName("confirmed_percent")] public double ConfirmedPercent { get; set; }
    [JsonPropertyName("review_percent")] public double ReviewPercent { get; set; }
    [JsonPropertyName("dubbing_percent")] public double DubbingPercent { get; set; }
    [JsonPropertyName("progress_percent")] public double ProgressPercent { get; set; }
    [JsonIgnore] public string VideoSummaryLabel => $"{VideosWithCapture}/{VideosTotal} vídeos com captura";
    [JsonIgnore] public string BlockSummaryLabel => $"{BlocksCompleted}/{BlocksTotal} blocos concluídos · {CapturePercent:0.#}%";
    [JsonIgnore] public string ConfirmationSummaryLabel => $"{ConfirmedDialogues}/{EventsTotal} falas confirmadas · {ConfirmedPercent:0.#}%";
    [JsonIgnore] public string DubbingSummaryLabel => $"{DubbingApproved}/{DubbingEligible} dublagens aprovadas · {DubbingPercent:0.#}%";
    [JsonIgnore] public string CharacterSummaryLabel => $"{Characters} personagens ativos";
}

public sealed class ProjectVideoProgressItem
{
    [JsonPropertyName("project_video_id")] public string ProjectVideoId { get; set; } = "";
    [JsonPropertyName("sequence_number")] public int SequenceNumber { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("source_type")] public string SourceType { get; set; } = "";
    [JsonPropertyName("source_uri")] public string SourceUri { get; set; } = "";
    [JsonPropertyName("source_key")] public string SourceKey { get; set; } = "";
    [JsonPropertyName("duration_seconds")] public double? DurationSeconds { get; set; }
    [JsonPropertyName("block_duration_seconds")] public double BlockDurationSeconds { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("blocks_total")] public int BlocksTotal { get; set; }
    [JsonPropertyName("blocks_completed")] public int BlocksCompleted { get; set; }
    [JsonPropertyName("capture_percent")] public double CapturePercent { get; set; }
    [JsonPropertyName("events_total")] public int EventsTotal { get; set; }
    [JsonPropertyName("confirmed_dialogues")] public int ConfirmedDialogues { get; set; }
    [JsonPropertyName("confirmed_percent")] public double ConfirmedPercent { get; set; }
    [JsonPropertyName("resolved_dialogues")] public int ResolvedDialogues { get; set; }
    [JsonPropertyName("review_percent")] public double ReviewPercent { get; set; }
    [JsonPropertyName("dubbing_eligible")] public int DubbingEligible { get; set; }
    [JsonPropertyName("dubbing_approved")] public int DubbingApproved { get; set; }
    [JsonPropertyName("dubbing_percent")] public double DubbingPercent { get; set; }
    [JsonPropertyName("characters")] public int Characters { get; set; }
    [JsonPropertyName("first_session_id")] public string? FirstSessionId { get; set; }
    [JsonPropertyName("blocks")] public List<ProjectBlockProgressItem> Blocks { get; set; } = [];
    [JsonIgnore] public string BlockSummaryLabel => $"{BlocksCompleted}/{BlocksTotal} blocos · {CapturePercent:0.#}%";
    [JsonIgnore] public string ConfirmationSummaryLabel => $"{ConfirmedDialogues}/{EventsTotal} falas confirmadas · {ConfirmedPercent:0.#}%";
    [JsonIgnore] public string DubbingSummaryLabel => $"{DubbingApproved}/{DubbingEligible} dublagens aprovadas · {DubbingPercent:0.#}%";
    [JsonIgnore] public string StatusLabel => Status switch
    {
        "planned" => "Planejado",
        "preparing" or "downloading" or "queued" or "running" or "processing" or "pausing" or "stopping" => "Em andamento",
        "partially_captured" => "Captura parcial",
        "ready" => "Pronto para captura",
        "complete" => "Concluído",
        "failed" => "Falhou",
        "paused" => "Pausado",
        "stopped" => "Interrompido",
        _ => string.IsNullOrWhiteSpace(Status) ? "Aguardando captura" : Status,
    };
}

public sealed class ProjectBlockProgressItem
{
    [JsonPropertyName("session_id")] public string SessionId { get; set; } = "";
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("start_seconds")] public double StartSeconds { get; set; }
    [JsonPropertyName("duration_seconds")] public double DurationSeconds { get; set; }
    [JsonPropertyName("state")] public string State { get; set; } = "";
    [JsonPropertyName("capture_percent")] public double CapturePercent { get; set; }
    [JsonPropertyName("events_total")] public int EventsTotal { get; set; }
    [JsonPropertyName("confirmed_dialogues")] public int ConfirmedDialogues { get; set; }
    [JsonPropertyName("confirmed_percent")] public double ConfirmedPercent { get; set; }
    [JsonPropertyName("resolved_dialogues")] public int ResolvedDialogues { get; set; }
    [JsonPropertyName("dubbing_eligible")] public int DubbingEligible { get; set; }
    [JsonPropertyName("dubbing_approved")] public int DubbingApproved { get; set; }
    [JsonPropertyName("dubbing_percent")] public double DubbingPercent { get; set; }
    [JsonPropertyName("characters")] public int Characters { get; set; }
    [JsonPropertyName("failure_reason")] public string? FailureReason { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
    [JsonIgnore] public bool HasFailure => !string.IsNullOrWhiteSpace(FailureReason);
    [JsonIgnore] public string FailureSummaryLabel => $"Motivo da falha: {FailureReason}";
    [JsonIgnore] public string CaptureSummaryLabel => $"Captura {CapturePercent:0.#}% · {StateLabel}";
    [JsonIgnore] public string StateLabel => State switch
    {
        "complete" => "Concluído",
        "running" or "processing" or "downloading" or "preparing" or "queued" or "pausing" or "stopping" => "Em andamento",
        "paused" => "Pausado",
        "runtime_interrupted" => "Captura interrompida pelo serviço",
        "failed" => "Falhou",
        "stopped" => "Interrompido",
        _ => string.IsNullOrWhiteSpace(State) ? "Aguardando" : State,
    };
    [JsonIgnore] public string ConfirmationSummaryLabel => $"{ConfirmedDialogues}/{EventsTotal} falas confirmadas · {ConfirmedPercent:0.#}%";
    [JsonIgnore] public string DubbingSummaryLabel => $"{DubbingApproved}/{DubbingEligible} dublagens aprovadas · {DubbingPercent:0.#}%";
}

public sealed class ProjectVideoCreateResponse
{
    [JsonPropertyName("video")] public ProjectVideoProgressItem Video { get; set; } = new();
    [JsonPropertyName("session")] public CaptureSession? Session { get; set; }
}

public sealed class ApiHealth
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("app")]
    public string App { get; set; } = "";

    [JsonPropertyName("capture_fps_target")]
    public int CaptureFpsTarget { get; set; }

    [JsonPropertyName("analysis_fps")]
    public int AnalysisFps { get; set; }
}
