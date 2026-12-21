using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace DubSync.Desktop.Models;

/// <summary>One production step drawn as a bar on a project card.</summary>
public sealed record ProjectPipelineStep(string Key, string Label, double Percent, string Detail, bool IsCurrent)
{
    public string PercentLabel => $"{Percent:0}%";
    public string BarBrush => IsCurrent ? "#7BE3DA" : "#3E9E96";
    public string LabelBrush => IsCurrent ? "#E8F1F7" : "#93A7BB";
}

/// <summary>Which bars the project cards show. Stored in the desktop preferences.</summary>
public static class ProjectCardBarModes
{
    public const string Current = "current";
    public const string All = "all";
    public const string None = "none";

    public static readonly IReadOnlyList<(string Key, string Label)> Options =
    [
        (Current, "Etapa atual"),
        (All, "Todas as barras"),
        (None, "Ocultar barras"),
        ("capture", "Só Captura"),
        ("translation", "Só Tradução"),
        ("review", "Só Revisão"),
        ("characters", "Só Personagens"),
        ("voices", "Só Vozes"),
        ("dubbing", "Só Dublagem"),
        ("approved", "Só Aprovadas"),
        ("integration", "Só Integração"),
    ];
}

/// <summary>Card presentation: explicit counters, step bars and their tooltips.</summary>
public sealed partial class ProjectSummary : INotifyPropertyChanged
{
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private string _barMode = ProjectCardBarModes.Current;
    private bool _barsExpanded;

    public event PropertyChangedEventHandler? PropertyChanged;

    private static string N(int value) => value.ToString("N0", PtBr);

    /// <summary>Every spoken line found for the game (dialogue lines, or captured events before lines exist).</summary>
    [JsonIgnore] public int TotalLines => Summary.Lines > 0 ? Summary.Lines : Summary.Dialogues;

    [JsonIgnore] public string TotalLinesText => N(TotalLines);
    [JsonIgnore] public string ReviewedText => N(Summary.ResolvedDialogues);
    [JsonIgnore] public string DubbedText => N(Summary.GeneratedLines);
    [JsonIgnore] public string CharactersText => N(Summary.Characters);
    [JsonIgnore] public string ReadyCharactersLabel => Summary.Characters == 0
        ? "nenhum encontrado"
        : $"{N(Summary.ReadyCharacters)} prontos p/ dublar";

    [JsonIgnore]
    public string TotalLinesTooltip =>
        $"Falas no jogo: {N(TotalLines)}.\nTodas as frases faladas que o DubSync encontrou neste jogo, por captura ou lendo os arquivos do jogo.";

    [JsonIgnore]
    public string ReviewedTooltip =>
        $"Revisadas por você: {N(Summary.ResolvedDialogues)} de {N(Summary.Dialogues)} falas.\n" +
        $"Conta as falas que você confirmou, corrigiu ou descartou na Revisão ({Summary.ReviewPercent:0.#}%).";

    [JsonIgnore]
    public string DubbedTooltip =>
        $"Dubladas pelo OmniVoice: {N(Summary.GeneratedLines)} de {N(TotalLines)} falas ({Summary.GeneratedPercent:0.#}%).\n" +
        $"Falas que já têm áudio em português gerado. Aprovadas por você: {N(Summary.ApprovedLines)}.";

    [JsonIgnore]
    public string CharactersTooltip =>
        $"Personagens encontrados: {N(Summary.Characters)}.\n" +
        $"Com amostra de voz de referência: {N(Summary.VoicedCharacters)}.\n" +
        $"Prontos para dublar: {N(Summary.ReadyCharacters)} (voz autorizada e amostra aprovada).\n" +
        "Cada personagem recebe uma voz que o OmniVoice usa como base em todas as falas dele.";

    /// <summary>Production step that matches where the Abrir button leads.</summary>
    [JsonIgnore]
    public string CurrentStepKey => ContinuePage switch
    {
        "review" => "review",
        "integration" => "integration",
        "dubbing" => Summary.GeneratedPercent < 100 ? "dubbing" : "approved",
        _ => "capture"
    };

    [JsonIgnore]
    public IReadOnlyList<ProjectPipelineStep> PipelineSteps
    {
        get
        {
            var current = CurrentStepKey;
            var s = Summary;
            var integrationPercent = s.IntegrationStatus switch
            {
                "packaged" => 100.0,
                "configured" => 66.0,
                "profile" => 33.0,
                _ => 0.0
            };
            ProjectPipelineStep Step(string key, string label, double percent, string detail) =>
                new(key, label, percent, detail, key == current);
            return
            [
                Step("capture", "Captura", s.CapturePercent,
                    $"Captura: {s.CapturePercent:0.#}%.\nQuanto do jogo já teve as falas obtidas (vídeos e sessões de captura concluídos). " +
                    "Quando as legendas são lidas direto dos arquivos do jogo, fica em 100%."),
                Step("translation", "Tradução", s.TranslationPercent,
                    $"Tradução: {N(s.TranslatedLines)} de {N(TotalLines)} falas ({s.TranslationPercent:0.#}%).\nFalas que já têm o texto em português que será dublado."),
                Step("review", "Revisão", s.ReviewPercent,
                    $"Revisão: {N(s.ResolvedDialogues)} de {N(s.Dialogues)} falas ({s.ReviewPercent:0.#}%).\nFalas que você já confirmou, corrigiu ou descartou."),
                Step("characters", "Personagens", s.CharacterPercent,
                    $"Personagens: {N(s.LinesWithCharacter)} de {N(TotalLines)} falas com personagem definido ({s.CharacterPercent:0.#}%).\nSem isso o OmniVoice não sabe qual voz usar."),
                Step("voices", "Vozes", s.VoicePercent,
                    $"Vozes: {N(s.VoicedCharacters)} de {N(s.Characters)} personagens com voz de referência ({s.VoicePercent:0.#}%).\n" +
                    $"{N(s.ReadyCharacters)} já estão prontos para dublar (voz autorizada e amostra aprovada)."),
                Step("dubbing", "Dublagem", s.GeneratedPercent,
                    $"Dublagem: {N(s.GeneratedLines)} de {N(TotalLines)} falas com áudio gerado pelo OmniVoice ({s.GeneratedPercent:0.#}%)."),
                Step("approved", "Aprovadas", s.DubbingPercent,
                    $"Aprovadas: {N(s.ApprovedLines)} de {N(TotalLines)} falas com take aprovado ({s.DubbingPercent:0.#}%).\n" +
                    "Take é cada áudio gerado para uma fala; o aprovado é o que vai para o jogo."),
                Step("integration", "Integração", integrationPercent,
                    $"Integração: {s.IntegrationLabel}.\nÚltima etapa: levar as falas dubladas e aprovadas para dentro do jogo.\n33% perfil criado, 66% adaptador configurado, 100% pacote pronto."),
            ];
        }
    }

    [JsonIgnore]
    public IReadOnlyList<ProjectPipelineStep> VisibleSteps
    {
        get
        {
            var steps = PipelineSteps;
            if (_barsExpanded || _barMode == ProjectCardBarModes.All) return steps;
            if (_barMode == ProjectCardBarModes.None) return [];
            var key = _barMode == ProjectCardBarModes.Current ? CurrentStepKey : _barMode;
            return steps.Where(step => step.Key == key).ToList();
        }
    }

    [JsonIgnore]
    public string BarMode
    {
        get => _barMode;
        set
        {
            if (_barMode == value) return;
            _barMode = value;
            NotifyBars();
        }
    }

    [JsonIgnore]
    public bool BarsExpanded
    {
        get => _barsExpanded;
        set
        {
            if (_barsExpanded == value) return;
            _barsExpanded = value;
            NotifyBars();
        }
    }

    /// <summary>The "Exibir mais" link only makes sense when some bars are hidden.</summary>
    [JsonIgnore]
    public bool CanExpandBars => _barMode != ProjectCardBarModes.All;

    [JsonIgnore]
    public string ExpandBarsLabel => _barsExpanded ? "Exibir menos" : "Exibir mais";

    private void NotifyBars()
    {
        OnPropertyChanged(nameof(VisibleSteps));
        OnPropertyChanged(nameof(CanExpandBars));
        OnPropertyChanged(nameof(ExpandBarsLabel));
        OnPropertyChanged(nameof(BarMode));
        OnPropertyChanged(nameof(BarsExpanded));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
