using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DubSync.Desktop.Models;
using DubSync.Desktop.Services;

namespace DubSync.Desktop.Views;

public partial class RuntimeCompactMonitorWindow : Window
{
    private readonly DubSyncApiClient _api;
    private readonly string _sessionId;
    private readonly Action<bool> _visibilityChanged;
    private readonly Action<int> _opacityChanged;
    private readonly string _preferencesPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop", "runtime-compact-monitor.json");
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private readonly DispatcherTimer _preferenceSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private RuntimeCompactMonitorPreferences _preferences = new();
    private bool _refreshing;
    private bool _closed;

    public RuntimeCompactMonitorWindow(DubSyncApiClient api, string sessionId, Action<bool> visibilityChanged,
        Action<int> opacityChanged)
    {
        _api = api;
        _sessionId = sessionId;
        _visibilityChanged = visibilityChanged;
        _opacityChanged = opacityChanged;
        InitializeComponent();
        _preferences = LoadPreferences();
        OpacitySlider.Value = _preferences.OpacityPercent;
        OpacityText.Text = $"{_preferences.OpacityPercent}%";
        Opacity = _preferences.OpacityPercent / 100d;
        ShowActivated = false;
        _refreshTimer.Tick += async (_, _) => await RefreshAsync();
        _preferenceSaveTimer.Tick += (_, _) =>
        {
            _preferenceSaveTimer.Stop();
            SavePreferences();
        };
        OpacitySlider.ValueChanged += (_, _) =>
        {
            _preferences.OpacityPercent = (int)Math.Round(OpacitySlider.Value);
            OpacityText.Text = $"{_preferences.OpacityPercent}%";
            Opacity = _preferences.OpacityPercent / 100d;
            _preferenceSaveTimer.Stop();
            _preferenceSaveTimer.Start();
            _opacityChanged(_preferences.OpacityPercent);
        };
        Loaded += async (_, _) => await RefreshAsync();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _refreshTimer.Start();
                _ = RefreshAsync();
            }
            else _refreshTimer.Stop();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _refreshTimer.Stop();
            _preferenceSaveTimer.Stop();
            SavePreferences();
        };
    }

    public void SetVisible(bool visible)
    {
        if (_closed) return;
        if (visible)
        {
            if (!IsVisible) Show();
            _refreshTimer.Start();
            _ = RefreshAsync();
        }
        else
        {
            _refreshTimer.Stop();
            Hide();
        }
        _visibilityChanged(IsVisible);
    }

    public void SetOpacityPercent(int percent)
    {
        percent = Math.Clamp(percent, 35, 100);
        if ((int)Math.Round(OpacitySlider.Value) != percent)
        {
            OpacitySlider.Value = percent;
            return;
        }

        _preferences.OpacityPercent = percent;
        OpacityText.Text = $"{percent}%";
        Opacity = percent / 100d;
        _preferenceSaveTimer.Stop();
        _preferenceSaveTimer.Start();
    }

    private async Task RefreshAsync()
    {
        if (_closed || !IsVisible || _refreshing) return;
        _refreshing = true;
        try
        {
            var status = await _api.GetRuntimeStatusAsync(_sessionId);
            var progress = Child(status, "progress");
            var state = String(status, "state");
            var stage = String(progress, "activity_message");
            StateText.Text = StateLabel(state);
            StageText.Text = string.IsNullOrWhiteSpace(stage) ? StageLabel(String(progress, "stage")) : stage;
            FramesText.Text = Number(progress, "frames_analyzed").ToString("N0");
            OcrText.Text = Number(progress, "ocr_calls").ToString("N0");
            EventsText.Text = Number(progress, "events_created").ToString("N0");
            CaptureFpsText.Text = Metric(status, "capture_fps_actual", "FPS");
            AnalysisFpsText.Text = Metric(status, "analysis_fps_actual", "FPS");
            MemoryText.Text = Metric(status, "memory_mb", "MB", "0");
            var percent = NumberOrNull(progress, "percent");
            ActivityProgress.IsIndeterminate = percent is null && (state is "preparing" or "running" or "pausing" or "stopping");
            ActivityProgress.Value = percent ?? (state == "complete" ? 100 : 0);
            ActivityDot.Fill = state is "running" or "preparing" or "pausing" or "stopping"
                ? new SolidColorBrush(Color.FromRgb(69, 199, 177))
                : new SolidColorBrush(Color.FromRgb(89, 114, 141));
        }
        catch (Exception exception)
        {
            StateText.Text = "Monitor sem conexão";
            StageText.Text = exception.Message;
            ActivityDot.Fill = new SolidColorBrush(Color.FromRgb(201, 102, 110));
        }
        finally { _refreshing = false; }
    }

    private RuntimeCompactMonitorPreferences LoadPreferences()
    {
        try
        {
            if (File.Exists(_preferencesPath))
                return (JsonSerializer.Deserialize<RuntimeCompactMonitorPreferences>(File.ReadAllText(_preferencesPath)) ?? new()).Normalized();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        return new RuntimeCompactMonitorPreferences();
    }

    private void SavePreferences()
    {
        try
        {
            var directory = Path.GetDirectoryName(_preferencesPath);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(_preferencesPath, JsonSerializer.Serialize(_preferences.Normalized(), new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static JsonElement Child(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string String(JsonElement element, string name)
    {
        var value = Child(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    }

    private static long Number(JsonElement element, string name)
    {
        var value = Child(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;
    }

    private static double? NumberOrNull(JsonElement element, string name)
    {
        var value = Child(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : null;
    }

    private static string Metric(JsonElement element, string name, string suffix, string format = "0.#") =>
        NumberOrNull(element, name) is { } value ? $"{value.ToString(format)} {suffix}" : $"— {suffix}";

    private static string StateLabel(string state) => state switch
    {
        "preparing" => "Preparando captura…",
        "running" => "Captura em andamento",
        "pausing" => "Pausando captura…",
        "paused" => "Captura pausada",
        "stopping" => "Salvando e encerrando…",
        "complete" => "Captura concluída",
        "failed" => "Captura com falha",
        "stopped" => "Captura encerrada",
        "runtime_interrupted" => "Captura interrompida",
        _ => "Aguardando captura"
    };

    private static string StageLabel(string stage) => stage switch
    {
        "capture" => "Capturando quadros da tela",
        "detect" => "Detectando alterações nas áreas",
        "ocr" => "Lendo texto nas molduras",
        "events" => "Organizando falas no projeto",
        _ => "A atividade aparecerá aqui"
    };

    private void SettingsButton_Click(object sender, RoutedEventArgs e) =>
        SettingsPanel.Visibility = SettingsPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private void HideButton_Click(object sender, RoutedEventArgs e) => SetVisible(false);

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not System.Windows.Controls.Button)
        {
            try { DragMove(); } catch (InvalidOperationException) { }
        }
    }
}
