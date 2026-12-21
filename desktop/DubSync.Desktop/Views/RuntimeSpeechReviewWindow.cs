using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DubSync.Desktop.Models;
using DubSync.Desktop.Services;

namespace DubSync.Desktop.Views;

public sealed class RuntimeSpeechReviewWindow : Window
{
    private const string TakePlaybackReadyMessage = "O take será reproduzido na saída de áudio do computador; não será injetado no jogo.";
    private const string TakePlaybackEditedMessage = "Salve a correção e revalide a fala para habilitar o take.";
    private readonly DubSyncApiClient _api;
    private readonly string _sessionId;
    private readonly RuntimePendingEvent _event;
    private readonly TextBox _text;
    private readonly TextBox _character;
    private readonly TextBlock _message;
    private readonly TextBlock _autoConfirmStatus;
    private readonly TextBlock _takePlaybackStatus;
    private readonly Button _playTakeButton;
    private readonly Action _onFinished;
    private readonly MediaPlayer _takePlayer = new();
    private readonly DispatcherTimer _autoConfirmTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private RuntimeSpeechDisplayPreferences _displayPreferences = new();
    private DateTimeOffset _autoConfirmDeadline;
    private TimeSpan _autoConfirmRemaining;
    private bool _overlayDisplayVisible = true;
    private string? _temporaryTakePath;
    private string? _playingTakeId;
    private bool _busy;
    private bool _takePlaybackPending;

    public RuntimeSpeechReviewWindow(DubSyncApiClient api, string sessionId, RuntimePendingEvent item,
        Action onFinished, RuntimeSpeechDisplayPreferences? displayPreferences = null)
    {
        _api = api;
        _sessionId = sessionId;
        _event = item;
        _onFinished = onFinished;
        _displayPreferences = (displayPreferences ?? new RuntimeSpeechDisplayPreferences()).Normalized();
        Title = "DubSync · legenda detectada";
        Width = 500;
        Height = item.TakePlayback?.Available == true ? 375 : 325;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        Opacity = _displayPreferences.OpacityPercent / 100.0;

        _text = new TextBox
        {
            Text = item.Text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MinHeight = 62,
            MaxHeight = 72,
            Padding = new Thickness(8),
            FontSize = 14,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromRgb(12, 22, 34)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(64, 91, 120))
        };
        _character = new TextBox
        {
            Text = item.Character,
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(7, 4, 7, 4),
            FontSize = 11,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromRgb(12, 22, 34)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(64, 91, 120))
        };
        _message = new TextBlock { Foreground = new SolidColorBrush(Color.FromRgb(250, 190, 90)), FontSize = 10,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0), Visibility = Visibility.Collapsed };
        _autoConfirmStatus = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(132, 207, 194)),
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(1, 5, 0, 0),
            Visibility = Visibility.Collapsed
        };
        _autoConfirmTimer.Tick += AutoConfirmTimer_Tick;
        _takePlaybackStatus = new TextBlock
        {
            Text = TakePlaybackReadyMessage,
            Foreground = new SolidColorBrush(Color.FromRgb(167, 186, 208)), FontSize = 9,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 4, 0, 0),
            Visibility = item.TakePlayback?.Available == true ? Visibility.Visible : Visibility.Collapsed
        };
        _playTakeButton = MakeButton("▶ Ouvir take aprovado", false);
        _playTakeButton.Visibility = item.TakePlayback?.Available == true ? Visibility.Visible : Visibility.Collapsed;
        _playTakeButton.Click += async (_, _) => await PlayApprovedTakeAsync();
        _text.TextChanged += (_, _) => UpdateTakePlaybackEditState();
        _character.TextChanged += (_, _) => UpdateTakePlaybackEditState();
        UpdateTakePlaybackEditState();
        _takePlayer.MediaOpened += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closedOrClosing) return;
            _takePlayer.Play();
            _takePlaybackPending = false;
            _playTakeButton.Content = "■ Parar reprodução";
            _takePlaybackStatus.Text = $"Reproduzindo o take aprovado {_playingTakeId} na saída de áudio do computador.";
            UpdateTakePlaybackEditState();
        }));
        _takePlayer.MediaEnded += (_, _) => Dispatcher.BeginInvoke(new Action(() => FinishTakePlayback(
            $"Reprodução do take {_playingTakeId} concluída.")));
        _takePlayer.MediaFailed += (_, args) => Dispatcher.BeginInvoke(new Action(() => FinishTakePlayback(
            "Falha ao reproduzir o take: " + (args.ErrorException?.Message ?? "formato de áudio não compatível."))));

        var heading = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 8) };
        var close = MakeButton("Depois", false);
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        heading.Children.Add(close);
        heading.Children.Add(new TextBlock { Text = "Legenda detectada · confira sem sair do jogo", FontWeight = FontWeights.SemiBold,
            FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(153, 226, 215)), VerticalAlignment = VerticalAlignment.Center });

        var match = item.DialogueMatch;
        var matchAccent = match?.Strength switch
        {
            "strong" => Color.FromRgb(123, 215, 192),
            "weak" or "ambiguous" => Color.FromRgb(240, 201, 107),
            _ => Color.FromRgb(141, 188, 245)
        };
        var matchTitle = match switch
        {
            { Ambiguous: true } => "Correspondência ambígua · confira personagem e contexto",
            { Strength: "strong" } best => $"Provável fala do roteiro · {best.Score:0.0}%",
            { Strength: "possible" } possible => $"Possível fala do roteiro · {possible.Score:0.0}%",
            { Strength: "weak" } weak => $"Sugestão fraca · confira com cuidado · {weak.Score:0.0}%",
            null when item.DialogueMatchUnavailable => "Correspondência indisponível · revisão continua normalmente",
            null => "Nenhuma fala correspondente encontrada no roteiro",
            _ => "Sugestão do roteiro"
        };
        var matchContent = new StackPanel();
        matchContent.Children.Add(new TextBlock
        {
            Text = matchTitle, FontSize = 10, FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(matchAccent), TextWrapping = TextWrapping.Wrap
        });
        if (match is not null)
        {
            var catalogText = !string.IsNullOrWhiteSpace(match.SourceText) ? match.SourceText : match.DubText;
            if (!string.IsNullOrWhiteSpace(catalogText))
                matchContent.Children.Add(new TextBlock
                {
                    Text = catalogText, FontSize = 11, Foreground = Brushes.White,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0)
                });
            if (match.Ambiguous)
            {
                foreach (var alternative in match.Alternatives.Take(2))
                {
                    var alternativeText = !string.IsNullOrWhiteSpace(alternative.SourceText)
                        ? alternative.SourceText : alternative.DubText;
                    var speaker = string.IsNullOrWhiteSpace(alternative.Character)
                        ? "Outra fala possível" : $"Outra possibilidade · {alternative.Character}";
                    var occurrence = alternative.OccurrenceCount > 0
                        ? $" · {alternative.OccurrenceCount} ocorrência(s)" : "";
                    var lineId = string.IsNullOrWhiteSpace(alternative.LineId)
                        ? "" : $" · linha {alternative.LineId[..Math.Min(8, alternative.LineId.Length)]}";
                    matchContent.Children.Add(new TextBlock
                    {
                        Text = $"{speaker} · {alternative.Score:0.0}%{lineId}{occurrence}{(string.IsNullOrWhiteSpace(alternativeText) ? "" : "\n" + alternativeText)}",
                        FontSize = 9, Foreground = new SolidColorBrush(Color.FromRgb(240, 201, 107)),
                        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0)
                    });
                }
            }
            var details = new List<string>();
            if (!string.IsNullOrWhiteSpace(match.Character)) details.Add($"Personagem: {match.Character}");
            if (match.OccurrenceCount > 0) details.Add($"{match.OccurrenceCount} ocorrência(s) no roteiro");
            details.Add("A sugestão não altera o OCR. O take só toca após sua confirmação.");
            matchContent.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", details), FontSize = 9,
                Foreground = new SolidColorBrush(Color.FromRgb(167, 186, 208)),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0)
            });
        }
        var matchPanel = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(23, 38, 58)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(57, 85, 116)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 7), Child = matchContent
        };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var accept = MakeButton("✓ Confirmar", true);
        accept.Click += async (_, _) => await CompleteAsync(false);
        var correct = MakeButton("✎ Salvar correção", false);
        correct.Click += async (_, _) => await CompleteAsync(true);
        buttons.Children.Add(accept);
        buttons.Children.Add(correct);
        var content = new StackPanel();
        content.Children.Add(heading);
        content.Children.Add(matchPanel);
        content.Children.Add(_text);
        content.Children.Add(new TextBlock { Text = "Personagem (opcional)", FontSize = 9,
            Foreground = new SolidColorBrush(Color.FromRgb(165, 185, 207)), Margin = new Thickness(1, 5, 0, 0) });
        content.Children.Add(_character);
        content.Children.Add(_message);
        content.Children.Add(_autoConfirmStatus);
        content.Children.Add(_playTakeButton);
        content.Children.Add(_takePlaybackStatus);
        content.Children.Add(buttons);
        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(248, 18, 29, 44)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(68, 104, 136)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(12),
            Child = content,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = .48 }
        };
        Closed += (_, _) =>
        {
            _closedOrClosing = true;
            _autoConfirmTimer.Stop();
            _takePlayer.Stop();
            _takePlayer.Close();
            DeleteTemporaryTake();
            _onFinished();
        };
        Loaded += (_, _) => ConfigureAutoConfirm();
    }

    public void ApplyDisplaySettings(RuntimeSpeechDisplayPreferences preferences)
    {
        _displayPreferences = (preferences ?? new RuntimeSpeechDisplayPreferences()).Normalized();
        Opacity = _displayPreferences.OpacityPercent / 100.0;
        if (IsLoaded) ConfigureAutoConfirm();
    }

    public void SetOverlayVisible(bool visible)
    {
        _overlayDisplayVisible = visible;
        if (!IsLoaded || _busy || _displayPreferences.AutoConfirmMode != "timeout") return;
        if (!visible && _autoConfirmTimer.IsEnabled)
        {
            _autoConfirmRemaining = _autoConfirmDeadline - DateTimeOffset.UtcNow;
            if (_autoConfirmRemaining < TimeSpan.Zero) _autoConfirmRemaining = TimeSpan.Zero;
            _autoConfirmTimer.Stop();
        }
        else if (visible && !_autoConfirmTimer.IsEnabled)
        {
            _autoConfirmDeadline = DateTimeOffset.UtcNow + _autoConfirmRemaining;
            _autoConfirmTimer.Start();
            UpdateAutoConfirmCountdown();
        }
    }

    public Task AutoConfirmAsync() => CompleteAsync(correct: false);

    private void ConfigureAutoConfirm()
    {
        _autoConfirmTimer.Stop();
        if (_displayPreferences.AutoConfirmMode == "timeout")
        {
            _autoConfirmRemaining = TimeSpan.FromSeconds(_displayPreferences.DurationSeconds);
            _autoConfirmDeadline = DateTimeOffset.UtcNow + _autoConfirmRemaining;
            _autoConfirmStatus.Visibility = Visibility.Visible;
            UpdateAutoConfirmCountdown();
            if (_overlayDisplayVisible) _autoConfirmTimer.Start();
        }
        else if (_displayPreferences.AutoConfirmMode == "next")
        {
            _autoConfirmStatus.Text = "Confirmação automática quando outra fala nova for detectada.";
            _autoConfirmStatus.Visibility = Visibility.Visible;
        }
        else
        {
            _autoConfirmStatus.Visibility = Visibility.Collapsed;
        }
    }

    private async void AutoConfirmTimer_Tick(object? sender, EventArgs e)
    {
        if (_closedOrClosing || _busy) return;
        if (DateTimeOffset.UtcNow < _autoConfirmDeadline)
        {
            UpdateAutoConfirmCountdown();
            return;
        }
        _autoConfirmTimer.Stop();
        await CompleteAsync(correct: false);
    }

    private void UpdateAutoConfirmCountdown()
    {
        var remaining = Math.Max(0, Math.Ceiling((_autoConfirmDeadline - DateTimeOffset.UtcNow).TotalSeconds));
        _autoConfirmStatus.Text = $"O texto OCR será confirmado automaticamente em {remaining:0} s.";
    }

    private static Button MakeButton(string label, bool primary) => new()
    {
        Content = label,
        Padding = new Thickness(10, 6, 10, 6),
        Margin = new Thickness(5, 0, 0, 0),
        FontSize = 11,
        FontWeight = FontWeights.SemiBold,
        Foreground = Brushes.White,
        Background = new SolidColorBrush(primary ? Color.FromRgb(20, 135, 116) : Color.FromRgb(37, 54, 75)),
        BorderBrush = new SolidColorBrush(primary ? Color.FromRgb(72, 197, 170) : Color.FromRgb(65, 97, 126)),
        BorderThickness = new Thickness(1),
        Cursor = System.Windows.Input.Cursors.Hand
    };

    private async Task CompleteAsync(bool correct)
    {
        if (_busy) return;
        _busy = true;
        _autoConfirmTimer.Stop();
        try
        {
            if (correct)
            {
                var text = _text.Text.Trim();
                if (text.Length == 0)
                {
                    _message.Text = "O texto da fala não pode ficar vazio.";
                    _message.Visibility = Visibility.Visible;
                    return;
                }
                var changes = new Dictionary<string, object?> { ["corrected_text"] = text };
                if (!string.IsNullOrWhiteSpace(_character.Text)) changes["character"] = _character.Text.Trim();
                await _api.ReviewEventAsync(_event.EventId, "correct", changes);
            }
            else await _api.ReviewEventAsync(_event.EventId, "accept");
            Close();
        }
        catch (Exception exception)
        {
            _message.Text = "Não foi possível salvar: " + exception.Message;
            _message.Visibility = Visibility.Visible;
        }
        finally { _busy = false; }
    }

    private bool _closedOrClosing;

    private async Task PlayApprovedTakeAsync()
    {
        if (_takePlaybackPending) return;
        if (!string.IsNullOrWhiteSpace(_playingTakeId))
        {
            FinishTakePlayback("Reprodução interrompida.");
            return;
        }
        var availability = _event.TakePlayback;
        if (availability?.Available != true || string.IsNullOrWhiteSpace(availability.TakeId))
        {
            _takePlaybackStatus.Text = "Nenhum take aprovado e inequívoco está disponível para esta fala.";
            return;
        }
        var confirmation = MessageBox.Show(this,
            $"Confirma ouvir o take aprovado de {(_event.Character.Length > 0 ? _event.Character : "personagem desconhecido")}?\n\n" +
            "O áudio será reproduzido no computador e poderá se misturar ao som do jogo. Ele não será injetado na saída interna do jogo.",
            "Confirmar reprodução do take aprovado", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No);
        if (confirmation != MessageBoxResult.Yes) return;

        _takePlaybackPending = true;
        _playTakeButton.IsEnabled = false;
        _takePlaybackStatus.Text = "Validando o take aprovado e carregando o áudio…";
        try
        {
            var take = await _api.PostRuntimeTakePlaybackAsync(_sessionId, _event.EventId);
            if (take.Audio.Length == 0) throw new InvalidOperationException("A API retornou um arquivo de áudio vazio.");
            var directory = Path.Combine(Path.GetTempPath(), "DubSync", "RuntimeTakePlayback");
            Directory.CreateDirectory(directory);
            _temporaryTakePath = Path.Combine(directory, $"{Guid.NewGuid():N}.wav");
            await File.WriteAllBytesAsync(_temporaryTakePath, take.Audio);
            _playingTakeId = take.TakeId;
            _takePlaybackStatus.Text = $"Áudio do take {take.TakeId} carregado; preparando a reprodução…";
            _takePlayer.Open(new Uri(_temporaryTakePath, UriKind.Absolute));
        }
        catch (Exception exception)
        {
            _takePlaybackPending = false;
            _playingTakeId = null;
            _playTakeButton.Content = "▶ Ouvir take aprovado";
            _takePlaybackStatus.Text = "Não foi possível reproduzir: " + exception.Message;
            DeleteTemporaryTake();
            UpdateTakePlaybackEditState();
        }
    }

    private void FinishTakePlayback(string status)
    {
        if (_closedOrClosing) return;
        _takePlayer.Stop();
        _takePlayer.Close();
        _playingTakeId = null;
        _takePlaybackPending = false;
        _playTakeButton.Content = "▶ Ouvir take aprovado";
        _takePlaybackStatus.Text = status;
        DeleteTemporaryTake();
        UpdateTakePlaybackEditState();
    }

    private void UpdateTakePlaybackEditState()
    {
        if (_event.TakePlayback?.Available != true) return;
        var divergesFromSavedEvent = !string.Equals(_text.Text, _event.Text, StringComparison.Ordinal)
            || !string.Equals(_character.Text, _event.Character, StringComparison.Ordinal);
        if (divergesFromSavedEvent)
        {
            if (_takePlaybackStatus.Text != TakePlaybackEditedMessage)
                _takePlaybackStatus.Text = TakePlaybackEditedMessage;
            _playTakeButton.ToolTip = TakePlaybackEditedMessage;
        }
        else
        {
            if (_takePlaybackStatus.Text == TakePlaybackEditedMessage)
                _takePlaybackStatus.Text = !string.IsNullOrWhiteSpace(_playingTakeId)
                    ? $"Reproduzindo o take aprovado {_playingTakeId} na saída de áudio do computador."
                    : _takePlaybackPending
                        ? "Validando o take aprovado e carregando o áudio…"
                        : TakePlaybackReadyMessage;
            _playTakeButton.ToolTip = null;
        }

        // Keep the stop control usable during playback, while preventing a new
        // request based on text or a speaker that has not been saved and revalidated.
        _playTakeButton.IsEnabled = !_takePlaybackPending
            && (!string.IsNullOrWhiteSpace(_playingTakeId) || !divergesFromSavedEvent);
    }

    private void DeleteTemporaryTake()
    {
        var path = _temporaryTakePath;
        _temporaryTakePath = null;
        if (string.IsNullOrWhiteSpace(path)) return;
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
