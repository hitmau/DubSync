using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using DubSync.Desktop.Models;
using DubSync.Desktop.Services;

namespace DubSync.Desktop.Views;

public partial class ReviewView : UserControl, INotifyPropertyChanged
{
    private readonly DubSyncApiClient _api;
    private readonly ProjectSummary _project;
    private readonly ObservableCollection<ReviewEvent> _allEvents = [];
    private readonly ObservableCollection<ReviewEvent> _visibleEvents = [];
    private bool _loadingFilters;
    private bool _loaded;
    private bool _saving;
    private ReviewEvent? _selectedEvent;

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<ReviewEvent> VisibleEvents => _visibleEvents;

    public ReviewEvent? SelectedEvent
    {
        get => _selectedEvent;
        private set
        {
            if (ReferenceEquals(_selectedEvent, value)) return;
            _selectedEvent = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedEvent)));
        }
    }

    public ReviewView(DubSyncApiClient api, ProjectSummary project)
    {
        _api = api;
        _project = project;
        InitializeComponent();
        DataContext = this;
        ProjectLabel.Text = $"{project.Name} · {project.GameTitle}";
        EventsGrid.ItemsSource = _visibleEvents;
        _api.SetProjectScope(project.ProjectId);
    }

    private async void View_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        await RefreshAsync();
    }

    private void View_Unloaded(object sender, RoutedEventArgs e) => _loaded = false;

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        _loadingFilters = true;
        try
        {
            var sessions = await _api.GetSessionsAsync(_project.ProjectId);
            var selectedSessionId = (SessionFilter.SelectedItem as ComboBoxItem)?.Tag as string;
            SessionFilter.Items.Clear();
            SessionFilter.Items.Add(new ComboBoxItem { Content = "Todos os blocos", Tag = "all" });
            foreach (var session in sessions)
            {
                SessionFilter.Items.Add(new ComboBoxItem
                {
                    Content = $"{session.SourceStart:0}s · {session.StateLabel} · {session.SourceType}",
                    Tag = session.SessionId
                });
            }
            SessionFilter.SelectedItem = SessionFilter.Items.Cast<ComboBoxItem>()
                .FirstOrDefault(item => Equals(item.Tag as string, selectedSessionId)) ?? SessionFilter.Items[0];
            await LoadEventsAsync();
            ActionMessage.Text = "Falas sincronizadas com as ocorrências já salvas no projeto.";
            ActionMessage.Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush");
        }
        catch (Exception exception) { SetMessage(exception.Message, true); }
        finally { _loadingFilters = false; }
    }

    private async Task LoadEventsAsync(string? preferredEventId = null)
    {
        var sessionId = (SessionFilter.SelectedItem as ComboBoxItem)?.Tag as string;
        if (sessionId == "all") sessionId = null;
        var status = (StatusFilter.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        var events = await _api.GetEventsAsync(sessionId, status);
        var selectedId = preferredEventId ?? SelectedEvent?.EventId;
        var checkedIds = _allEvents.Where(item => item.IsChecked).Select(item => item.EventId).ToHashSet();
        _allEvents.Clear();
        foreach (var item in events.OrderBy(item => item.StartTime).ThenBy(item => item.Sequence))
        {
            item.IsChecked = checkedIds.Contains(item.EventId);
            _allEvents.Add(item);
        }
        ApplySearchFilter();
        CountText.Text = $"{_visibleEvents.Count:N0} de {_allEvents.Count:N0} falas";
        UpdateBulkBar();
        EventsGrid.SelectedItem = _visibleEvents.FirstOrDefault(item => item.EventId == selectedId);
        if (EventsGrid.SelectedItem is null && _visibleEvents.Count > 0)
            EventsGrid.SelectedItem = _visibleEvents[0];
        SelectedEvent = EventsGrid.SelectedItem as ReviewEvent;
        await DisplaySelectedEventAsync();
    }

    private void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loadingFilters && _loaded) _ = LoadEventsSafelyAsync();
    }

    private async Task LoadEventsSafelyAsync()
    {
        try { await LoadEventsAsync(); }
        catch (Exception exception) { SetMessage(exception.Message, true); }
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loaded) return;
        var selectedId = SelectedEvent?.EventId;
        ApplySearchFilter();
        CountText.Text = $"{_visibleEvents.Count:N0} de {_allEvents.Count:N0} falas";
        UpdateBulkBar();
        EventsGrid.SelectedItem = _visibleEvents.FirstOrDefault(item => item.EventId == selectedId)
            ?? _visibleEvents.FirstOrDefault();
        SelectedEvent = EventsGrid.SelectedItem as ReviewEvent;
        _ = DisplaySelectedEventAsync();
    }

    private void ApplySearchFilter()
    {
        var search = SearchInput.Text.Trim();
        _visibleEvents.Clear();
        foreach (var item in _allEvents)
        {
            if (search.Length > 0 && !item.TextForList.Contains(search, StringComparison.CurrentCultureIgnoreCase) &&
                !(item.Character?.Contains(search, StringComparison.CurrentCultureIgnoreCase) ?? false) &&
                !item.OccurrenceLabel.Contains(search, StringComparison.CurrentCultureIgnoreCase)) continue;
            _visibleEvents.Add(item);
        }
    }

    private async void Event_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SelectedEvent = EventsGrid.SelectedItem as ReviewEvent;
        await DisplaySelectedEventAsync();
    }

    private async Task DisplaySelectedEventAsync()
    {
        var item = SelectedEvent;
        var enabled = item is not null;
        CorrectedTextBox.IsEnabled = CharacterInput.IsEnabled = EmotionInput.IsEnabled =
            StartTimeInput.IsEnabled = EndTimeInput.IsEnabled = enabled;
        RetryOcrButton.IsEnabled = enabled;
        ReopenButton.IsEnabled = item is not null && item.ReviewStatus != "pending";
        if (item is null)
        {
            SelectedEventLabel.Text = "Selecione uma ocorrência";
            ConfidenceDetail.Text = "";
            OriginalTextBox.Text = CorrectedTextBox.Text = CharacterInput.Text = EmotionInput.Text = "";
            StartTimeInput.Text = EndTimeInput.Text = "";
            EvidenceImage.Source = null;
            EvidencePlaceholder.Visibility = Visibility.Visible;
            EvidenceMessage.Text = "Selecione uma fala para carregar a imagem salva.";
            return;
        }

        SelectedEventLabel.Text = $"Ocorrência {item.OccurrenceLabel} · {item.TimeLabel}–{item.EndLabel} · {item.StatusLabel}";
        ConfidenceDetail.Text = $"OCR {item.ConfidenceLabel}";
        OriginalTextBox.Text = item.OriginalText;
        CorrectedTextBox.Text = item.CorrectedText ?? item.ProcessedText ?? item.OriginalText;
        CharacterInput.Text = item.Character ?? "";
        EmotionInput.Text = item.Emotion ?? "";
        StartTimeInput.Text = item.StartTime.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
        EndTimeInput.Text = item.EndTime?.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) ?? "";
        await LoadEvidenceAsync(item);
    }

    private async Task LoadEvidenceAsync(ReviewEvent item)
    {
        var path = FindLatestRetryCrop(item.OcrObservations) ?? item.BestFramePath ?? item.CropPath;
        if (string.IsNullOrWhiteSpace(path) && item.Assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in item.Assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object || !asset.TryGetProperty("path", out var value)) continue;
                var kind = asset.TryGetProperty("kind", out var kindValue) ? kindValue.GetString() : "";
                if (kind is "best" or "start" or "crop" or "best_frame")
                {
                    path = value.GetString();
                    if (!string.IsNullOrWhiteSpace(path)) break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(path))
        {
            EvidenceImage.Source = null;
            EvidencePlaceholder.Visibility = Visibility.Visible;
            EvidenceMessage.Text = "Esta ocorrência não tem imagem salva.";
            return;
        }
        try
        {
            var bytes = await _api.GetEventAssetAsync(_project.ProjectId, item.SessionId, path);
            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            if (SelectedEvent?.EventId != item.EventId) return;
            EvidenceImage.Source = image;
            EvidencePlaceholder.Visibility = Visibility.Collapsed;
        }
        catch
        {
            if (SelectedEvent?.EventId != item.EventId) return;
            EvidenceImage.Source = null;
            EvidencePlaceholder.Visibility = Visibility.Visible;
            EvidenceMessage.Text = "A imagem de evidência não está disponível neste caminho.";
        }
    }

    private async void SaveCorrection_Click(object sender, RoutedEventArgs e) => await SaveSelectedAsync("correct");
    private async void Accept_Click(object sender, RoutedEventArgs e) => await SaveSelectedAsync("accept");
    private async void Discard_Click(object sender, RoutedEventArgs e) => await SaveSelectedAsync("discard");

    private async void Reopen_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedEvent;
        if (item is null || _saving) return;
        await RunBulkAsync("api/events/bulk-reopen", [item.EventId],
            _ => "Revisão removida: a fala voltou para Pendente.", item.EventId);
    }

    // ---- Bulk review (checkboxes) ----

    private int _lastCheckedIndex = -1;

    private void RowCheck_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: ReviewEvent item } box) return;
        var index = _visibleEvents.IndexOf(item);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && _lastCheckedIndex >= 0 && index >= 0)
        {
            var value = box.IsChecked == true;
            var (from, to) = index < _lastCheckedIndex ? (index, _lastCheckedIndex) : (_lastCheckedIndex, index);
            for (var position = from; position <= to && position < _visibleEvents.Count; position++)
                _visibleEvents[position].IsChecked = value;
        }
        _lastCheckedIndex = index;
        UpdateBulkBar();
    }

    private void CheckAll_Click(object sender, RoutedEventArgs e)
    {
        var value = CheckAllBox.IsChecked == true;
        foreach (var item in _visibleEvents) item.IsChecked = value;
        _lastCheckedIndex = -1;
        UpdateBulkBar();
    }

    private void UpdateBulkBar()
    {
        var checkedItems = _allEvents.Where(item => item.IsChecked).ToList();
        var visibleChecked = _visibleEvents.Count(item => item.IsChecked);
        CheckAllBox.IsChecked = _visibleEvents.Count == 0 || visibleChecked == 0 ? false
            : visibleChecked == _visibleEvents.Count ? true : null;
        var hidden = checkedItems.Count - visibleChecked;
        CheckedCountText.Text = checkedItems.Count == 0
            ? "Nenhuma fala marcada"
            : $"{checkedItems.Count:N0} {(checkedItems.Count == 1 ? "fala marcada" : "falas marcadas")}" +
              (hidden > 0 ? $" ({hidden:N0} fora do filtro atual)" : "");
        AcceptCheckedButton.IsEnabled = checkedItems.Count > 0 && !_saving;
        ReopenCheckedButton.IsEnabled = checkedItems.Any(item => item.ReviewStatus != "pending") && !_saving;
        var pending = _visibleEvents.Count(item => item.ReviewStatus == "pending");
        AcceptAllButton.IsEnabled = pending > 0 && !_saving;
        AcceptAllButton.Content = pending > 0 ? $"✓✓ Revisar tudo ({pending:N0})…" : "✓✓ Revisar tudo…";
    }

    private async void AcceptChecked_Click(object sender, RoutedEventArgs e)
    {
        var ids = _allEvents.Where(item => item.IsChecked).Select(item => item.EventId).ToList();
        if (ids.Count == 0) return;
        await RunBulkAsync("api/events/bulk-accept", ids,
            count => $"{count:N0} {(count == 1 ? "fala salva" : "falas salvas")} como revisada{(count == 1 ? "" : "s")}.",
            clearChecks: true);
    }

    private async void ReopenChecked_Click(object sender, RoutedEventArgs e)
    {
        var ids = _allEvents.Where(item => item.IsChecked && item.ReviewStatus != "pending")
            .Select(item => item.EventId).ToList();
        if (ids.Count == 0) return;
        await RunBulkAsync("api/events/bulk-reopen", ids,
            count => $"Revisão removida de {count:N0} {(count == 1 ? "fala" : "falas")}; voltaram para Pendente.",
            clearChecks: true);
    }

    private async void AcceptAll_Click(object sender, RoutedEventArgs e)
    {
        var ids = _visibleEvents.Where(item => item.ReviewStatus == "pending").Select(item => item.EventId).ToList();
        if (ids.Count == 0) return;
        var filtered = _visibleEvents.Count < _allEvents.Count || StatusFilter.SelectedIndex > 0 || SessionFilter.SelectedIndex > 0;
        var scope = filtered ? "da lista filtrada atual" : "do projeto";
        var message = $"Marcar como revisadas todas as {ids.Count:N0} falas pendentes {scope}?" + Environment.NewLine + Environment.NewLine +
                      "Falas já corrigidas ou descartadas não mudam. Para desfazer, marque as falas e use 'Voltar para pendente'.";
        if (MessageBox.Show(Window.GetWindow(this), message, "Revisar tudo", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await RunBulkAsync("api/events/bulk-accept", ids,
            count => $"{count:N0} falas pendentes salvas como revisadas.", clearChecks: true);
    }

    private async Task RunBulkAsync(string route, IReadOnlyList<string> ids, Func<int, string> successMessage,
        string? preferredEventId = null, bool clearChecks = false)
    {
        if (_saving) return;
        _saving = true;
        SetEditorEnabled(false);
        UpdateBulkBar();
        try
        {
            // The API accepts up to 5000 ids per call.
            foreach (var chunk in ids.Chunk(4000))
                await _api.PostAsync(route, new { event_ids = chunk });
            if (clearChecks)
                foreach (var item in _allEvents) item.IsChecked = false;
            _lastCheckedIndex = -1;
            await LoadEventsAsync(preferredEventId);
            SetMessage(successMessage(ids.Count), false);
        }
        catch (Exception exception) { SetMessage(exception.Message, true); }
        finally
        {
            _saving = false;
            SetEditorEnabled(SelectedEvent is not null);
            UpdateBulkBar();
        }
    }

    private async void RetryOcr_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedEvent;
        if (item is null || !TryReadNumber(StartTimeInput.Text, out var atTime)) return;
        RetryOcrButton.IsEnabled = false;
        try
        {
            var result = await _api.PostAsync(
                $"api/events/{Uri.EscapeDataString(item.EventId)}/retry-ocr", new { at_time = atTime });
            var processed = ReadJsonString(result, "processed_text");
            var confidence = ReadJsonDouble(result, "confidence");
            var speaker = result.TryGetProperty("speaker", out var speakerValue) ? speakerValue : default;
            var speakerConfigured = ReadJsonBool(speaker, "configured");
            var speakerCandidate = ReadJsonString(speaker, "candidate");
            var speakerRaw = ReadJsonString(speaker, "text");
            var speakerConfidence = ReadJsonDouble(speaker, "confidence");
            var speakerDisplay = !string.IsNullOrWhiteSpace(speakerCandidate) ? speakerCandidate
                : !string.IsNullOrWhiteSpace(speakerRaw) ? speakerRaw
                : speakerConfigured ? "Nenhum nome reconhecido com confiança suficiente."
                : "Área de personagem não configurada para esta ROI.";
            var info = $"Frame {FormatTime(ReadJsonDouble(result, "source_time"))} · texto {confidence:P0} · personagem " +
                       (speakerConfigured ? $"{speakerConfidence:P0}" : "sem ROI configurada") + ". Compare a nova leitura antes de aplicar.";

            var cropPath = FindRetryAsset(result, "ocr_retry_crop");
            if (!string.IsNullOrWhiteSpace(cropPath)) await LoadEvidenceAssetAsync(item, cropPath);

            if (string.IsNullOrWhiteSpace(processed) && string.IsNullOrWhiteSpace(speakerCandidate))
            {
                SetMessage("A tentativa foi salva no histórico, mas não encontrou texto ou personagem. Tente outro ponto do diálogo.", true);
                return;
            }

            var dialog = new OcrRetryWindow(
                item.TextForList,
                string.IsNullOrWhiteSpace(processed) ? "(Nenhum texto encontrado)" : processed,
                speakerDisplay,
                speakerConfigured,
                !string.IsNullOrWhiteSpace(speakerCandidate),
                info)
            {
                Owner = Window.GetWindow(this)
            };
            if (dialog.ShowDialog() != true)
            {
                SetMessage("Nova leitura e imagens guardadas no histórico; os dados atuais foram mantidos.", false);
                return;
            }

            var changes = new Dictionary<string, object?>();
            var correctedText = dialog.CorrectedText;
            if (!string.IsNullOrWhiteSpace(correctedText) &&
                !correctedText.StartsWith("(Nenhum texto", StringComparison.OrdinalIgnoreCase))
                changes["corrected_text"] = correctedText;
            if (!string.IsNullOrWhiteSpace(dialog.Character)) changes["character"] = dialog.Character;
            var action = changes.ContainsKey("corrected_text") ? "correct" : "update";
            await _api.ReviewEventAsync(item.EventId, action, changes);
            await LoadEventsAsync(item.EventId);
            SetMessage("Nova leitura aplicada. O OCR original e as imagens anteriores permanecem no histórico.", false);
        }
        catch (Exception exception) { SetMessage(exception.Message, true); }
        finally { RetryOcrButton.IsEnabled = SelectedEvent is not null; }
    }

    private async Task LoadEvidenceAssetAsync(ReviewEvent item, string path)
    {
        var bytes = await _api.GetEventAssetAsync(_project.ProjectId, item.SessionId, path);
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        if (SelectedEvent?.EventId != item.EventId) return;
        EvidenceImage.Source = image;
        EvidencePlaceholder.Visibility = Visibility.Collapsed;
    }

    private static string? FindRetryAsset(JsonElement result, string kind)
    {
        if (!result.TryGetProperty("image_assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (ReadJsonString(asset, "kind") == kind) return ReadJsonString(asset, "path");
        }
        return null;
    }

    private static string? FindLatestRetryCrop(JsonElement observations)
    {
        if (observations.ValueKind != JsonValueKind.Array) return null;
        foreach (var observation in observations.EnumerateArray().Reverse())
        {
            if (!observation.TryGetProperty("image_assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
            foreach (var asset in assets.EnumerateArray())
            {
                if (ReadJsonString(asset, "kind") == "ocr_retry_crop") return ReadJsonString(asset, "path");
            }
        }
        return null;
    }

    private static string ReadJsonString(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() ?? "" : "";

    private static double ReadJsonDouble(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var item) && item.TryGetDouble(out var number)
            ? number : 0;

    private static bool ReadJsonBool(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var item) && item.ValueKind == JsonValueKind.True;

    private async Task SaveSelectedAsync(string action)
    {
        var item = SelectedEvent;
        if (_saving || item is null) return;
        var permanentDiscard = false;
        object changes = new { };
        if (action != "discard")
        {
            if (!TryReadNumber(StartTimeInput.Text, out var start) || start < 0)
            {
                SetMessage("Informe um início válido em segundos.", true);
                return;
            }
            double? end = null;
            if (!string.IsNullOrWhiteSpace(EndTimeInput.Text))
            {
                if (!TryReadNumber(EndTimeInput.Text, out var parsedEnd) || parsedEnd < start)
                {
                    SetMessage("O fim precisa ser um número igual ou posterior ao início.", true);
                    return;
                }
                end = parsedEnd;
            }
            var corrected = CorrectedTextBox.Text.Trim();
            if (action == "correct" && corrected.Length == 0)
            {
                SetMessage("Informe o texto corrigido antes de salvar.", true);
                return;
            }
            var values = new Dictionary<string, object?>
            {
                ["start_time"] = start,
                ["end_time"] = end,
                ["character"] = CharacterInput.Text.Trim(),
                ["emotion"] = EmotionInput.Text.Trim()
            };
            if (corrected.Length > 0) values["corrected_text"] = corrected;
            changes = values;
        }

        if (action == "discard")
        {
            try
            {
                var settings = await _api.GetJsonAsync("api/settings");
                var review = settings.TryGetProperty("review", out var section) && section.ValueKind == JsonValueKind.Object
                    ? section : default;
                permanentDiscard = ReadJsonBoolean(review, "permanent_discard", false);
                var confirm = ReadJsonBoolean(review, "confirm_dialogue_removal", true);
                if (confirm)
                {
                    var consequence = permanentDiscard
                        ? "O diálogo será apagado definitivamente do projeto."
                        : "O diálogo continuará disponível no filtro Descartados.";
                    if (MessageBox.Show(Window.GetWindow(this), $"Deseja {(permanentDiscard ? "excluir definitivamente" : "descartar da revisão")} esta fala?\n\n{consequence}",
                            permanentDiscard ? "Excluir diálogo" : "Descartar diálogo", MessageBoxButton.YesNo,
                            permanentDiscard ? MessageBoxImage.Warning : MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                }
            }
            catch (Exception exception)
            {
                SetMessage($"Não foi possível ler as opções de remoção: {exception.Message}", true);
                return;
            }
        }

        _saving = true;
        SetEditorEnabled(false);
        try
        {
            if (action == "discard" && permanentDiscard)
                await _api.DeleteEventAsync(item.EventId);
            else
                await _api.ReviewEventAsync(item.EventId, action, changes);
            SetMessage(action switch
            {
                "accept" => "Fala confirmada no projeto.",
                "discard" when permanentDiscard => "Fala excluída definitivamente do projeto.",
                "discard" => "Fala descartada sem apagar o registro permanentemente.",
                _ => "Correção salva e sincronizada com as ocorrências do projeto."
            }, false);
            await LoadEventsAsync(item.EventId);
        }
        catch (Exception exception) { SetMessage(exception.Message, true); }
        finally
        {
            _saving = false;
            SetEditorEnabled(SelectedEvent is not null);
        }
    }

    private void SetEditorEnabled(bool enabled)
    {
        CorrectedTextBox.IsEnabled = CharacterInput.IsEnabled = EmotionInput.IsEnabled =
            StartTimeInput.IsEnabled = EndTimeInput.IsEnabled = enabled;
    }

    private void SetMessage(string message, bool isError)
    {
        ActionMessage.Text = message;
        ActionMessage.Foreground = (System.Windows.Media.Brush)FindResource(isError ? "AmberBrush" : "MutedBrush");
    }

    private static bool TryReadNumber(string text, out double value) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out value)
        || double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);

    private static bool ReadJsonBoolean(JsonElement element, string property, bool fallback) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;

    private static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "—";
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture)
            : time.ToString(@"mm\:ss", System.Globalization.CultureInfo.InvariantCulture);
    }
}
