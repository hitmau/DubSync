using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DubSync.Desktop.Models;
using DubSync.Desktop.Services;

namespace DubSync.Desktop.Views;

public partial class CaptureMonitorView : UserControl
{
    private DubSyncApiClient _api;
    private readonly CaptureMonitorState _state;
    private readonly DispatcherTimer _timer;
    private CancellationTokenSource? _pollCancellation;
    private bool _refreshing;
    private string _debugSessionId = "";
    private DateTimeOffset _lastPreviewAt = DateTimeOffset.MinValue;
    private string _matchAttemptedEventId = "";
    private RuntimeDialogueMatch? _latestMatch;
    private string? _latestMatchError;
    private string _latestOcrText = "";
    private double? _latestMatchServerElapsedMs;
    private double? _latestMatchRoundTripMs;

    public CaptureMonitorView(DubSyncApiClient api, CaptureMonitorState state)
    {
        _api = api;
        _state = state;
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _timer.Tick += async (_, _) => await RefreshAsync(_pollCancellation?.Token ?? CancellationToken.None);
    }

    public void UpdateApiClient(DubSyncApiClient api)
    {
        _api = api;
        if (_pollCancellation is { IsCancellationRequested: false } cancellation)
            _ = RefreshAsync(cancellation.Token);
    }

    private async void View_Loaded(object sender, RoutedEventArgs e)
    {
        if (_pollCancellation is not null) return;
        _pollCancellation = new CancellationTokenSource();
        _state.Changed += State_Changed;
        _timer.Start();
        await RefreshAsync(_pollCancellation.Token);
    }

    private void View_Unloaded(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        _state.Changed -= State_Changed;
        _pollCancellation?.Cancel();
        _pollCancellation?.Dispose();
        _pollCancellation = null;
    }

    private void State_Changed(object? sender, EventArgs e)
    {
        if (_pollCancellation is { IsCancellationRequested: false } cancellation)
            _ = RefreshAsync(cancellation.Token);
    }

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (_refreshing || cancellationToken.IsCancellationRequested) return;
        _refreshing = true;
        try
        {
            ProjectText.Text = _state.ProjectName;
            if (string.IsNullOrWhiteSpace(_state.ProjectId))
            {
                Reset("Nenhum projeto ativo", "Selecione um projeto para acompanhar a captura.");
                return;
            }

            var sessions = await _api.GetSessionsAsync(_state.ProjectId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            CaptureSession? session = null;
            if (!string.IsNullOrWhiteSpace(_state.SessionId))
                session = sessions.FirstOrDefault(item => item.SessionId == _state.SessionId);
            session ??= sessions.FirstOrDefault(item => item.IsPaused && item.SourceType == "game")
                ?? sessions.FirstOrDefault(item => item.IsPaused)
                ?? sessions.FirstOrDefault(item => item.IsRunning && item.SourceType == "game")
                ?? sessions.FirstOrDefault(item => item.IsRunning);

            if (session is null)
            {
                Reset("Aguardando uma sessão de captura", "Selecione uma sessão na tela Captura para acompanhar o processamento.");
                return;
            }

            _state.SetSession(session.SessionId, session.SourceType);
            if (session.SourceType == "game")
            {
                RuntimeDebugPanel.Visibility = Visibility.Visible;
                try
                {
                    var runtime = await _api.GetRuntimeStatusAsync(session.SessionId, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    RenderRuntime(runtime, session);
                    await RefreshRuntimeDebugAsync(session.SessionId, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    RenderSession(session);
                    ClearRuntimeDebug("Prévia e evento OCR indisponíveis no momento.");
                    ErrorText.Text = $"Métricas em tempo real indisponíveis: {exception.Message}";
                    ErrorText.Visibility = Visibility.Visible;
                }
            }
            else
            {
                RuntimeDebugPanel.Visibility = Visibility.Collapsed;
                ClearRuntimeDebug("O painel de prévia e OCR é específico da Captura Real.");
                RenderSession(session);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Closing or hiding this anchorable cancels its polling request.
        }
        catch (Exception exception)
        {
            ErrorText.Text = exception.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
        finally { _refreshing = false; }
    }

    private void RenderRuntime(JsonElement status, CaptureSession session)
    {
        var progress = Child(status, "progress");
        var state = String(status, "state");
        var stage = String(progress, "activity_message");
        var title = String(Child(status, "window"), "title");
        StateText.Text = $"{StateLabel(state)}{(string.IsNullOrWhiteSpace(title) ? "" : " · " + title)}";
        StageText.Text = string.IsNullOrWhiteSpace(stage) ? StageLabel(String(progress, "stage")) : stage;
        CaptureFpsText.Text = Metric(status, "capture_fps_actual", "FPS");
        AnalysisFpsText.Text = Metric(status, "analysis_fps_actual", "FPS");
        CpuText.Text = Metric(status, "cpu_percent", "%");
        GpuText.Text = Metric(status, "gpu_percent", "%");
        MemoryText.Text = Metric(status, "memory_mb", "MB", "0");
        RenderWork(progress);
        DetectionText.Text = Metric(progress, "detection_ms_avg", "ms", "0.00");
        OcrTimeText.Text = Metric(progress, "ocr_ms_avg", "ms", "0.0");
        var percent = NumberOrNull(progress, "percent");
        ActivityProgress.IsIndeterminate = (state is "preparing" or "running" or "pausing" or "stopping") && percent is null;
        ActivityProgress.Value = percent ?? (state == "complete" ? 100 : 0);
        if (percent is { } runtimePercent && !string.IsNullOrWhiteSpace(stage))
            StageText.Text = $"{stage} · {runtimePercent:0.#}%";
        SetActivity(state is "running" or "preparing" or "pausing" or "stopping");
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private async Task RefreshRuntimeDebugAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (!string.Equals(_debugSessionId, sessionId, StringComparison.Ordinal))
        {
            _debugSessionId = sessionId;
            _lastPreviewAt = DateTimeOffset.MinValue;
            _matchAttemptedEventId = "";
            _latestMatch = null;
            _latestMatchError = null;
            SetRuntimePreview(null, "Aguardando uma imagem da ROI…");
            ClearLatestEvent("Aguardando o primeiro evento OCR pendente…");
        }

        try
        {
            var pending = await _api.GetRuntimePendingAsync(sessionId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var latest = pending.Events
                .OrderBy(item => item.Sequence)
                .ThenBy(item => item.StartTime)
                .LastOrDefault();
            if (latest is null)
            {
                _matchAttemptedEventId = "";
                _latestMatch = null;
                _latestMatchError = null;
                _latestMatchServerElapsedMs = null;
                _latestMatchRoundTripMs = null;
                ClearLatestEvent("Nenhuma fala pendente nesta sessão.");
            }
            else
            {
                if (!string.Equals(_matchAttemptedEventId, latest.EventId, StringComparison.Ordinal))
                {
                    _latestOcrText = latest.Text;
                    _latestMatchServerElapsedMs = null;
                    _latestMatchRoundTripMs = null;
                }
                RenderLatestEvent(latest);
                if (!string.Equals(_matchAttemptedEventId, latest.EventId, StringComparison.Ordinal))
                {
                    _matchAttemptedEventId = latest.EventId;
                    _latestMatch = null;
                    _latestMatchError = null;
                    var matchStartedAt = Stopwatch.GetTimestamp();
                    try
                    {
                        var response = await _api.GetRuntimeDialogueMatchAsync(sessionId, latest.EventId, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        _latestMatch = response?.Match;
                        _latestMatchServerElapsedMs = response?.MatchElapsedMs;
                        if (!string.IsNullOrWhiteSpace(response?.OcrText))
                            _latestOcrText = response.OcrText;
                        if (response is null) _latestMatchError = "A consulta de correspondência não retornou dados.";
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        _latestMatchError = exception.Message;
                    }
                    finally
                    {
                        _latestMatchRoundTripMs = Stopwatch.GetElapsedTime(matchStartedAt).TotalMilliseconds;
                    }
                }
                RenderLatestEvent(latest);
                RenderLatestMatch(_latestMatch, _latestMatchError);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            ErrorText.Text = $"Evento OCR indisponível: {exception.Message}";
            ErrorText.Visibility = Visibility.Visible;
        }

        if (DateTimeOffset.UtcNow - _lastPreviewAt < TimeSpan.FromSeconds(2)) return;
        _lastPreviewAt = DateTimeOffset.UtcNow;
        try
        {
            var imageBytes = await _api.GetRuntimePreviewAsync(sessionId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (imageBytes is null || imageBytes.Length == 0)
            {
                SetRuntimePreview(null, "Sem quadro recente ou ROI de diálogo disponível.");
                return;
            }

            var image = await Task.Run(() => DecodeRuntimePreview(imageBytes), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            SetRuntimePreview(image, "");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            SetRuntimePreview(null, $"Prévia indisponível: {exception.Message}");
        }
    }

    private void RenderLatestEvent(RuntimePendingEvent item)
    {
        LatestOcrTimeText.Text = $"#{item.Sequence} · {FormatSourceTime(item.StartTime)}";
        LatestOcrCharacterText.Text = string.IsNullOrWhiteSpace(item.Character)
            ? "Sem personagem detectado" : $"Personagem: {item.Character}";
        var text = string.IsNullOrWhiteSpace(_latestOcrText) ? item.Text : _latestOcrText;
        LatestOcrText.Text = string.IsNullOrWhiteSpace(text) ? "O evento não contém texto reconhecido." : text;

        LatestOcrConfidenceText.Text = item.OcrConfidence is { } confidence && double.IsFinite(confidence)
            ? $"Confiança OCR: {Math.Clamp(confidence, 0, 1):P0} · {item.OcrObservationCount:N0} leitura(s)"
            : $"Confiança OCR: não registrada · {item.OcrObservationCount:N0} leitura(s)";
        var roles = item.EvidenceRoles.Count == 0 ? "sem imagens" : string.Join(", ", item.EvidenceRoles);
        LatestEvidenceText.Text = $"Evidências: {item.EvidenceImageCount:N0} imagem(ns) · {roles}";
        var hashDetails = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.TextPerceptualHash)) hashDetails.Add($"pHash texto: {item.TextPerceptualHash}");
        if (!string.IsNullOrWhiteSpace(item.ContextPerceptualHash)) hashDetails.Add($"pHash contexto: {item.ContextPerceptualHash}");
        LatestHashesText.Text = hashDetails.Count == 0
            ? "pHash de texto/contexto: não disponível"
            : string.Join(" · ", hashDetails);
    }

    private void RenderLatestMatch(RuntimeDialogueMatch? match, string? error)
    {
        var latencyDetails = new List<string>();
        if (_latestMatchServerElapsedMs is { } serverMs && double.IsFinite(serverMs) && serverMs >= 0)
            latencyDetails.Add($"servidor: {serverMs.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} ms");
        if (_latestMatchRoundTripMs is { } roundTripMs && double.IsFinite(roundTripMs) && roundTripMs >= 0)
            latencyDetails.Add($"requisição completa: {roundTripMs.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} ms");
        LatestMatchLatencyText.Text = latencyDetails.Count == 0
            ? "Latência do match: indisponível"
            : $"Latência do match · {string.Join(" · ", latencyDetails)}";
        if (match is null)
        {
            LatestMatchText.Text = string.IsNullOrWhiteSpace(error)
                ? "Nenhuma correspondência encontrada no roteiro."
                : "Correspondência com o roteiro indisponível.";
            LatestMatchCandidateText.Text = string.IsNullOrWhiteSpace(error)
                ? "O OCR continua disponível para revisão manual."
                : error;
            return;
        }

        var strength = match.Strength switch
        {
            "strong" => "Provável fala do roteiro",
            "possible" => "Possível fala do roteiro",
            "weak" => "Sugestão fraca · confira com cuidado",
            "ambiguous" => "Correspondência ambígua · confira o contexto",
            _ => "Sugestão do roteiro"
        };
        if (match.Ambiguous && match.Strength != "ambiguous") strength = "Correspondência ambígua · confira o contexto";
        var score = double.IsFinite(match.Score) ? Math.Clamp(match.Score, 0, 100) : 0;
        LatestMatchText.Text = $"{strength} · {score.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}%";
        var candidate = string.IsNullOrWhiteSpace(match.SourceText) ? match.DubText : match.SourceText;
        var details = new List<string>();
        if (!string.IsNullOrWhiteSpace(match.Character)) details.Add(match.Character);
        if (match.OccurrenceCount > 0) details.Add($"{match.OccurrenceCount} ocorrência(s) no roteiro");
        var source = match.MatchedOn switch
        {
            "dub_text" => "comparado com a fala de dublagem",
            "source_text" => "comparado com o texto original",
            _ => string.IsNullOrWhiteSpace(match.MatchedOn) ? "origem da comparação não informada" : $"comparado por {match.MatchedOn}"
        };
        details.Add(source);
        LatestMatchCandidateText.Text = string.IsNullOrWhiteSpace(candidate)
            ? string.Join(" · ", details)
            : $"{candidate}\n{string.Join(" · ", details)}";
    }

    private void ClearLatestEvent(string message)
    {
        _latestOcrText = "";
        LatestOcrTimeText.Text = "—";
        LatestOcrCharacterText.Text = "Sem personagem detectado";
        LatestOcrText.Text = message;
        RenderLatestMatch(null, null);
    }

    private void ClearRuntimeDebug(string previewMessage)
    {
        _debugSessionId = "";
        _lastPreviewAt = DateTimeOffset.MinValue;
        _matchAttemptedEventId = "";
        _latestMatch = null;
        _latestMatchError = null;
        _latestMatchServerElapsedMs = null;
        _latestMatchRoundTripMs = null;
        SetRuntimePreview(null, previewMessage);
        ClearLatestEvent("Aguardando uma fala pendente…");
    }

    private void SetRuntimePreview(BitmapSource? image, string placeholder)
    {
        RuntimePreviewImage.Source = image;
        RuntimePreviewImage.Visibility = image is null ? Visibility.Collapsed : Visibility.Visible;
        RuntimePreviewPlaceholder.Text = placeholder;
        RuntimePreviewPlaceholder.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private static BitmapSource DecodeRuntimePreview(byte[] imageBytes)
    {
        using var stream = new MemoryStream(imageBytes, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = 720;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static string FormatSourceTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "—";
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1 ? time.ToString(@"hh\:mm\:ss\.fff") : time.ToString(@"mm\:ss\.fff");
    }

    private void RenderSession(CaptureSession session)
    {
        var progress = session.Progress;
        StateText.Text = $"{session.StateLabel} · {session.SourceType switch { "file" => "Vídeo", "youtube" => "YouTube", _ => session.SourceType }}";
        StageText.Text = string.IsNullOrWhiteSpace(progress?.ActivityMessage)
            ? StageLabel(progress?.Stage ?? "") : progress.ActivityMessage;
        CaptureFpsText.Text = Format(session.EffectiveFps, "FPS");
        AnalysisFpsText.Text = Format(session.AnalysisFpsActual, "FPS");
        CpuText.Text = Format(session.CpuPercent, "%");
        GpuText.Text = Format(session.GpuPercent, "%");
        MemoryText.Text = Format(session.MemoryMb, "MB", "0");
        WorkText.Text = $"{progress?.FramesAnalyzed ?? session.FramesCaptured:N0} quadros · {progress?.OcrCalls ?? 0:N0} OCR";
        DetectionText.Text = Format(progress?.DetectionMsAvg, "ms", "0.00");
        OcrTimeText.Text = Format(progress?.OcrMsAvg, "ms", "0.0");
        var percent = SessionProgressPercent(session);
        ActivityProgress.IsIndeterminate = session.IsRunning && percent is null;
        ActivityProgress.Value = percent ?? (session.IsComplete ? 100 : 0);
        if (percent is { } sessionPercent && session.IsRunning)
            StageText.Text = $"{StageText.Text} · {sessionPercent:0.#}% do bloco";
        SetActivity(session.IsRunning);
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void RenderWork(JsonElement progress)
    {
        var frames = Number(progress, "frames_analyzed");
        var ocr = Number(progress, "ocr_calls");
        WorkText.Text = $"{frames:N0} quadros · {ocr:N0} OCR";
    }

    private void Reset(string state, string stage)
    {
        RuntimeDebugPanel.Visibility = Visibility.Collapsed;
        ClearRuntimeDebug("Aguardando uma sessão de captura.");
        StateText.Text = state;
        StageText.Text = stage;
        CaptureFpsText.Text = AnalysisFpsText.Text = "— FPS";
        CpuText.Text = GpuText.Text = "— %";
        MemoryText.Text = "— MB";
        WorkText.Text = "0 quadros · 0 OCR";
        DetectionText.Text = OcrTimeText.Text = "— ms";
        ActivityProgress.IsIndeterminate = false;
        ActivityProgress.Value = 0;
        SetActivity(false);
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void SetActivity(bool active) => ActivityDot.Fill = active
        ? (Brush)FindResource("GreenBrush") : (Brush)FindResource("MutedBrush");

    private static string StateLabel(string state) => state switch
    {
        "preparing" => "Preparando captura",
        "running" => "Capturando e analisando legendas",
        "pausing" => "Finalizando análise do quadro atual",
        "paused" => "Captura pausada",
        "stopping" => "Salvando a fala atual",
        "complete" => "Captura encerrada",
        "failed" => "Falha na captura",
        "stopped" => "Captura interrompida",
        _ => string.IsNullOrWhiteSpace(state) ? "Aguardando início" : state
    };

    private static string StageLabel(string stage) => stage switch
    {
        "analysis" => "Análise dos quadros",
        "opening_decoder" => "Abrindo o decodificador de vídeo",
        "indexing_timestamps" => "Indexando timestamps",
        "queued" => "Na fila de processamento",
        "paused" => "Processamento pausado",
        "complete" => "Bloco concluído",
        "failed" => "Processamento falhou",
        "" => "Aguardando atualização da sessão",
        _ => stage
    };

    private static JsonElement Child(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) ? value : default;

    private static string String(JsonElement element, string property) =>
        Child(element, property) is { ValueKind: JsonValueKind.String } value ? value.GetString() ?? "" : "";

    private static int Number(JsonElement element, string property) =>
        Child(element, property) is { } value && value.TryGetInt32(out var number) ? number : 0;

    private static double? NumberOrNull(JsonElement element, string property)
    {
        var value = Child(element, property);
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) &&
               double.IsFinite(number) && number is >= 0 and <= 100 ? number : null;
    }

    private static double? SessionProgressPercent(CaptureSession session)
    {
        if (session.IsComplete) return 100;
        var reported = session.Progress?.Percent;
        if (reported is { } value && double.IsFinite(value) && value is >= 0 and <= 100)
            return value;
        if (session.SourceType is not ("file" or "youtube") || session.RequestedDuration <= 0)
            return null;
        var current = session.Progress?.CurrentSourceTime ?? session.CurrentSourceTime;
        if (current is not { } time || !double.IsFinite(time)) return null;
        return Math.Clamp((time - session.SourceStart) / session.RequestedDuration * 100, 0, 100);
    }

    private static string Metric(JsonElement element, string property, string unit, string format = "0.#") =>
        Child(element, property) is { } value && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            ? $"{number.ToString(format, System.Globalization.CultureInfo.InvariantCulture)} {unit}" : $"— {unit}";

    private static string Format(double? value, string unit, string format = "0.#") => value is { } number
        ? $"{number.ToString(format, System.Globalization.CultureInfo.InvariantCulture)} {unit}" : $"— {unit}";
}
