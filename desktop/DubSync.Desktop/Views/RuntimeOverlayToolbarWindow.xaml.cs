using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using DubSync.Desktop.Models;
using DubSync.Desktop.Services;

namespace DubSync.Desktop.Views;

public partial class RuntimeOverlayToolbarWindow : Window
{
    private sealed record ToolbarButtonDefinition(string Id, string Glyph, string Label, string Hint);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref NativeMonitorInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

    private static readonly ToolbarButtonDefinition[] ButtonDefinitions =
    [
        new("start", "▶", "Iniciar captura", "Iniciar a Captura Real com as áreas posicionadas"),
        new("edit", "✎", "Posicionar áreas", "Ativar ou concluir o posicionamento das áreas de leitura"),
        new("pause", "Ⅱ", "Pausar", "Pausar ou retomar a Captura Real"),
        new("resume", "▶", "Retornar", "Retomar a Captura Real pausada"),
        new("stop", "■", "Encerrar", "Salvar a fala atual e encerrar a Captura Real"),
        new("dialogue", "+L", "Legenda", "Desenhar uma nova área de leitura de legenda"),
        new("speaker", "+P", "Personagem", "Desenhar uma área de identificação do personagem"),
        new("duplicate", "⧉", "Duplicar", "Duplicar a área selecionada"),
        new("rename", "Aa", "Renomear", "Renomear a área selecionada"),
        new("lock", "L", "Bloquear", "Bloquear ou desbloquear a área selecionada"),
        new("hide", "◉", "Ocultar", "Mostrar ou ocultar a área selecionada"),
        new("delete", "×", "Excluir", "Remover a área selecionada"),
        new("orientation", "↔", "Orientação", "Alternar a orientação da barra"),
        new("compact", "▤", "Compacto", "Mostrar ou ocultar ferramentas secundárias"),
        new("done", "✓", "Concluir", "Salvar a posição e manter as molduras visíveis"),
        new("close", "×", "Fechar molduras", "Salvar e fechar as molduras de posicionamento"),
        new("display-settings", "⚙", "Exibição", "Abrir as opções de aparência da barra")
    ];

    private readonly Action<string> _command;
    private readonly Dictionary<string, Button> _buttons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _glyphs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _labels = new(StringComparer.Ordinal);
    private readonly string _preferencesPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop", "runtime-overlay-toolbar.json");
    private readonly DispatcherTimer _preferenceSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private RuntimeOverlayToolbarPreferences _toolbarPreferences = new();
    private bool _horizontal;
    private bool _compactHorizontal = true;
    private bool _compact;
    private bool _setupMode;
    private bool _paused;
    private bool _framesVisible = true;
    private bool _speechVisible = true;
    private bool _monitorVisible;
    private bool _mainAppVisible = true;
    private bool _docked;
    private bool _syncingLabelToggle;
    private double _restoreLeft;
    private double _restoreTop;
    private double _buttonFontSize = 11;
    private double _iconFontSize = 16;
    private double _descriptionFontSize = 10;

    public bool IsCompact => _compact;
    public bool IsDocked => _docked;
    public int OpacityPercent => _toolbarPreferences.OpacityPercent;
    public event Action<int>? OpacityChanged;
    private bool ShowButtonLabels => _compact
        ? _toolbarPreferences.CompactShowButtonLabels
        : _toolbarPreferences.ShowButtonLabels;

    public RuntimeOverlayToolbarWindow(Action<string> command)
    {
        _command = command;
        InitializeComponent();
        LoadAppTypography();
        _toolbarPreferences = LoadToolbarPreferences();
        ShowButtonLabelsToggle.IsChecked = _toolbarPreferences.ShowButtonLabels;
        ToolbarOpacitySlider.Value = _toolbarPreferences.OpacityPercent;
        ToolbarOpacityText.Text = $"{_toolbarPreferences.OpacityPercent}%";
        Opacity = _toolbarPreferences.OpacityPercent / 100d;
        ButtonFontSizeText.Text = $"Fonte dos botões: {_buttonFontSize:0.#} px · perfil do aplicativo";
        StatusLabel.FontSize = _descriptionFontSize;
        ShowButtonLabelsToggle.FontSize = _buttonFontSize;
        ToolbarOpacityText.FontSize = _descriptionFontSize;
        ButtonFontSizeText.FontSize = _descriptionFontSize;

        Grip.PreviewMouseLeftButtonDown += Grip_MouseDown;
        ShowButtonLabelsToggle.Checked += ShowButtonLabelsToggle_Changed;
        ShowButtonLabelsToggle.Unchecked += ShowButtonLabelsToggle_Changed;
        ToolbarOpacitySlider.ValueChanged += ToolbarOpacitySlider_ValueChanged;
        DockButton.Visibility = Visibility.Collapsed;
        DockedIconButton.Visibility = Visibility.Collapsed;
        _preferenceSaveTimer.Tick += (_, _) =>
        {
            _preferenceSaveTimer.Stop();
            SaveToolbarPreferences();
        };
        Closed += (_, _) =>
        {
            _preferenceSaveTimer.Stop();
            SaveToolbarPreferences();
        };

        foreach (var definition in ButtonDefinitions)
        {
            var glyph = new TextBlock
            {
                Text = definition.Glyph,
                FontSize = _iconFontSize,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var label = new TextBlock
            {
                Text = definition.Label,
                FontSize = _buttonFontSize,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = ShowButtonLabels ? Visibility.Visible : Visibility.Collapsed
            };
            var content = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            content.Children.Add(glyph);
            content.Children.Add(label);
            var buttonBackground = definition.Id switch
            {
                "start" => Color.FromRgb(24, 125, 112),
                "stop" => Color.FromRgb(139, 55, 67),
                _ => Color.FromRgb(37, 54, 75)
            };
            var buttonBorder = definition.Id switch
            {
                "start" => Color.FromRgb(68, 184, 163),
                "stop" => Color.FromRgb(199, 102, 110),
                _ => Color.FromRgb(65, 97, 126)
            };
            var button = new Button
            {
                Content = content,
                Tag = definition.Id,
                ToolTip = definition.Hint,
                Width = ShowButtonLabels ? double.NaN : 40,
                MinWidth = 40,
                Height = 36,
                Margin = new Thickness(2),
                Padding = ShowButtonLabels ? new Thickness(8, 2, 8, 2) : new Thickness(2),
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                Background = new SolidColorBrush(buttonBackground),
                BorderBrush = new SolidColorBrush(buttonBorder),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand
            };
            button.Click += (_, _) =>
            {
                if (definition.Id == "display-settings") ToggleSettingsPanel();
                else _command(definition.Id);
            };
            _buttons[definition.Id] = button;
            _glyphs[definition.Id] = glyph;
            _labels[definition.Id] = label;
        }
        RebuildButtons();
    }

    public void SetStatus(string text, bool editing, bool? locked, bool? enabled, bool? paused = null)
    {
        if (paused is { } pausedState) _paused = pausedState;
        StatusLabel.Text = text;
        SetButtonState("edit", editing ? "✓" : "✎", editing ? "Concluir posição" : "Posicionar áreas",
            editing ? Color.FromRgb(24, 141, 125) : Color.FromRgb(37, 54, 75));
        SetButtonState("lock", locked == true ? "🔒" : "L", locked == true ? "Desbloquear" : "Bloquear");
        SetButtonState("hide", enabled == false ? "◎" : "◉", enabled == false ? "Mostrar" : "Ocultar");
        SetButtonState("pause", _paused && !_compact ? "▶" : "Ⅱ", _paused && !_compact ? "Retomar" : "Pausar");
        UpdatePrimaryButtonAvailability();
        ToolTip = text;
    }

    public void ToggleOrientation()
    {
        if (_compact) _compactHorizontal = !_compactHorizontal;
        else _horizontal = !_horizontal;
        RefreshUtilityButtons();
        RebuildButtons();
    }

    public void SetSetupMode(bool setupMode)
    {
        _setupMode = setupMode;
        RebuildButtons();
    }

    public void SetCompactMode(bool compact)
    {
        if (_docked && !compact) RestoreFromEdge();
        _compact = compact;
        SetButtonState("compact", "▤", compact ? "Expandir ferramentas" : "Compacto");
        SetButtonState("pause", _paused && !_compact ? "▶" : "Ⅱ", _paused && !_compact ? "Retomar" : "Pausar");
        if (SettingsPanel.Visibility == Visibility.Visible) SetLabelToggle(ShowButtonLabels);
        RebuildButtons();
    }

    public void SetCompactOptions(bool framesVisible, bool speechVisible)
    {
        _framesVisible = framesVisible;
        _speechVisible = speechVisible;
        RefreshUtilityButtons();
    }

    public void SetCompactMonitorVisible(bool visible)
    {
        _monitorVisible = visible;
        RefreshUtilityButtons();
    }

    public void SetMainApplicationVisible(bool visible)
    {
        _mainAppVisible = visible;
        RefreshUtilityButtons();
    }

    private void LoadAppTypography()
    {
        var preferences = new DesktopPreferencesStore().Load();
        var sizes = FontSizeProfile.Normalize(preferences.FontSizes);
        var scale = double.IsFinite(preferences.UiScale) ? Math.Clamp(preferences.UiScale, 0.8, 1.6) : 1;
        _buttonFontSize = sizes["button"] * scale;
        _iconFontSize = sizes["icon"] * scale;
        _descriptionFontSize = sizes["description"] * scale;
    }

    private RuntimeOverlayToolbarPreferences LoadToolbarPreferences()
    {
        try
        {
            if (File.Exists(_preferencesPath))
                return (JsonSerializer.Deserialize<RuntimeOverlayToolbarPreferences>(File.ReadAllText(_preferencesPath)) ?? new()).Normalized();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        return new RuntimeOverlayToolbarPreferences();
    }

    private void ShowButtonLabelsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingLabelToggle) return;
        if (_compact) _toolbarPreferences.CompactShowButtonLabels = ShowButtonLabelsToggle.IsChecked == true;
        else _toolbarPreferences.ShowButtonLabels = ShowButtonLabelsToggle.IsChecked == true;
        RefreshButtonVisibility();
        RebuildButtons();
        ScheduleSavePreferences();
    }

    private void ToolbarOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ToolbarOpacityText is null) return;
        _toolbarPreferences.OpacityPercent = (int)Math.Round(ToolbarOpacitySlider.Value);
        ToolbarOpacityText.Text = $"{_toolbarPreferences.OpacityPercent}%";
        Opacity = _toolbarPreferences.OpacityPercent / 100d;
        ScheduleSavePreferences();
        OpacityChanged?.Invoke(_toolbarPreferences.OpacityPercent);
    }

    public void SetOpacityPercent(int percent)
    {
        percent = Math.Clamp(percent, 35, 100);
        if ((int)Math.Round(ToolbarOpacitySlider.Value) != percent)
        {
            ToolbarOpacitySlider.Value = percent;
            return;
        }

        _toolbarPreferences.OpacityPercent = percent;
        ToolbarOpacityText.Text = $"{percent}%";
        Opacity = percent / 100d;
        ScheduleSavePreferences();
        OpacityChanged?.Invoke(percent);
    }

    private void ToggleSettingsPanel()
    {
        if (SettingsPanel.Visibility != Visibility.Visible)
        {
            RefreshAppTypography();
            SetLabelToggle(ShowButtonLabels);
        }
        SettingsPanel.Visibility = SettingsPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        _buttons["display-settings"].ToolTip = SettingsPanel.Visibility == Visibility.Visible
            ? "Fechar opções de aparência" : "Abrir as opções de aparência da barra";
        RebuildButtons();
    }

    private void SetLabelToggle(bool value)
    {
        _syncingLabelToggle = true;
        ShowButtonLabelsToggle.IsChecked = value;
        _syncingLabelToggle = false;
    }

    private void RefreshAppTypography()
    {
        LoadAppTypography();
        StatusLabel.FontSize = _descriptionFontSize;
        ShowButtonLabelsToggle.FontSize = _buttonFontSize;
        ToolbarOpacityText.FontSize = _descriptionFontSize;
        ButtonFontSizeText.Text = $"Fonte dos botões: {_buttonFontSize:0.#} px · perfil do aplicativo";
        ButtonFontSizeText.FontSize = _descriptionFontSize;
        foreach (var glyph in _glyphs.Values) glyph.FontSize = _iconFontSize;
        foreach (var label in _labels.Values) label.FontSize = _buttonFontSize;
        RefreshButtonVisibility();
    }

    private void SetButtonState(string id, string glyph, string label, Color? background = null)
    {
        if (!_glyphs.TryGetValue(id, out var glyphText)) return;
        glyphText.Text = glyph;
        _labels[id].Text = label;
        if (background is { } color) _buttons[id].Background = new SolidColorBrush(color);
    }

    private void RefreshButtonVisibility()
    {
        foreach (var label in _labels.Values)
            label.Visibility = ShowButtonLabels ? Visibility.Visible : Visibility.Collapsed;
        foreach (var definition in ButtonDefinitions)
        {
            var button = _buttons[definition.Id];
            if (button.Content is not StackPanel content) continue;
            content.Orientation = _compact ? Orientation.Vertical : Orientation.Horizontal;
            if (_labels[definition.Id] is { } label)
            {
                label.TextAlignment = TextAlignment.Center;
                label.TextWrapping = _compact && ShowButtonLabels ? TextWrapping.Wrap : TextWrapping.NoWrap;
                label.MaxWidth = _compact && ShowButtonLabels ? 76 : double.PositiveInfinity;
            }
            button.Width = _compact
                ? ShowButtonLabels ? 82 : 40
                : ShowButtonLabels ? double.NaN : 40;
            button.Height = _compact && ShowButtonLabels ? 52 : 36;
            button.Padding = ShowButtonLabels ? new Thickness(4, 2, 4, 2) : new Thickness(2);
        }
    }

    private void RebuildButtons()
    {
        if (_docked) return;
        ButtonStack.Children.Clear();
        var horizontal = _compact ? _compactHorizontal : _horizontal;
        ButtonStack.Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical;
        var compactVertical = _compact && !_compactHorizontal;
        DockPanel.SetDock(Grip, horizontal || compactVertical ? Dock.Left : Dock.Top);
        DockPanel.SetDock(StatusLabel, horizontal ? Dock.Right : Dock.Bottom);
        DockPanel.SetDock(DockButton, horizontal || compactVertical ? Dock.Left : Dock.Top);
        StatusLabel.Width = _compact && !ShowButtonLabels ? 150 : horizontal ? 230 : 132;
        StatusLabel.Margin = horizontal ? new Thickness(7, 2, 3, 2) : new Thickness(2, 5, 2, 2);
        Grip.Height = horizontal || compactVertical ? 44 : 18;
        Grip.Width = horizontal || compactVertical ? 18 : double.NaN;
        GripGlyph.Text = horizontal ? "⋮" : "⋮⋮";
        DockButton.Visibility = _compact ? Visibility.Visible : Visibility.Collapsed;
        DockButton.Height = horizontal || compactVertical ? 28 : 22;
        DockButton.Width = horizontal || compactVertical ? 22 : 42;
        UtilityButtonGrid.Visibility = _compact ? Visibility.Visible : Visibility.Collapsed;
        MonitorUtilityButton.IsEnabled = !_setupMode;
        MonitorUtilityButton.ToolTip = _setupMode
            ? "O monitor compacto fica disponível depois de iniciar a captura"
            : _monitorVisible ? "Ocultar o monitor compacto da captura" : "Mostrar o monitor compacto da captura";
        foreach (var definition in ButtonDefinitions)
        {
            var id = definition.Id;
            if (_setupMode && !_compact && id is not ("start" or "edit" or "dialogue" or "speaker" or "rename" or "lock" or "hide" or "delete" or "orientation" or "compact" or "done" or "close" or "display-settings")) continue;
            if (!_setupMode && id is ("done" or "close")) continue;
            if (!_setupMode && !_compact && id == "start") continue;
            if (!_compact && id == "resume") continue;
            if (_compact && id is ("orientation" or "compact" or "duplicate" or "rename" or "lock" or "hide" or "delete" or "done" or "close")) continue;
            ButtonStack.Children.Add(_buttons[id]);
            if (_compact && id == "stop") ButtonStack.Children.Add(UtilityButtonGrid);
        }
        RefreshButtonVisibility();
        RefreshUtilityButtons();
        UpdatePrimaryButtonAvailability();
        Chrome.Padding = new Thickness(4);
        SizeToContent = SizeToContent.WidthAndHeight;
    }

    private void UpdatePrimaryButtonAvailability()
    {
        if (!_buttons.TryGetValue("start", out var start)) return;
        start.IsEnabled = _setupMode;
        start.ToolTip = _setupMode ? "Salvar as molduras e iniciar a Captura Real" : "A captura já está ativa";
        _buttons["pause"].IsEnabled = !_setupMode && (!_compact || !_paused);
        _buttons["pause"].ToolTip = _paused ? "Captura pausada" : "Pausar a Captura Real";
        _buttons["resume"].IsEnabled = !_setupMode && _paused;
        _buttons["resume"].ToolTip = _paused ? "Retomar a Captura Real" : "A captura não está pausada";
        _buttons["stop"].IsEnabled = !_setupMode;
        _buttons["stop"].ToolTip = _setupMode ? "Inicie a captura antes de encerrar" : "Salvar a fala atual e encerrar a Captura Real";
    }

    private void RefreshUtilityButtons()
    {
        var horizontal = _compact ? _compactHorizontal : _horizontal;
        LabelsUtilityButton.Background = new SolidColorBrush(ShowButtonLabels
            ? Color.FromRgb(24, 141, 125) : Color.FromRgb(37, 54, 75));
        OrientationUtilityButton.Content = horizontal ? "↔" : "↕";
        OrientationUtilityButton.ToolTip = horizontal
            ? "Alternar para a barra vertical"
            : "Alternar para a barra horizontal";
        FramesUtilityButton.Content = _framesVisible ? "◉" : "○";
        FramesUtilityButton.Background = new SolidColorBrush(_framesVisible
            ? Color.FromRgb(24, 141, 125) : Color.FromRgb(37, 54, 75));
        FramesUtilityButton.ToolTip = _framesVisible
            ? "Ocultar molduras; o OCR continua ativo"
            : "Mostrar molduras para posicionamento";
        CaptionUtilityButton.Content = _speechVisible ? "CC" : "▱";
        CaptionUtilityButton.Background = new SolidColorBrush(_speechVisible
            ? Color.FromRgb(24, 141, 125) : Color.FromRgb(37, 54, 75));
        CaptionUtilityButton.ToolTip = _speechVisible
            ? "Ocultar a tela da legenda encontrada"
            : "Mostrar a tela da legenda encontrada";
        MonitorUtilityButton.Content = _monitorVisible ? "▥" : "▱";
        MonitorUtilityButton.Background = new SolidColorBrush(_monitorVisible
            ? Color.FromRgb(24, 141, 125) : Color.FromRgb(37, 54, 75));
        MainAppUtilityButton.Content = "▣";
        MainAppUtilityButton.Background = new SolidColorBrush(_mainAppVisible
            ? Color.FromRgb(24, 141, 125) : Color.FromRgb(37, 54, 75));
        MainAppUtilityButton.ToolTip = _mainAppVisible
            ? "Ocultar o app principal (a captura continua)"
            : "Mostrar o app principal";
    }

    private void LabelsUtilityButton_Click(object sender, RoutedEventArgs e) =>
        ShowButtonLabelsToggle.IsChecked = ShowButtonLabelsToggle.IsChecked != true;

    private void OrientationUtilityButton_Click(object sender, RoutedEventArgs e) => ToggleOrientation();

    private void FramesUtilityButton_Click(object sender, RoutedEventArgs e) => _command("toggle-frames");

    private void CaptionUtilityButton_Click(object sender, RoutedEventArgs e) => _command("toggle-caption");

    private void MonitorUtilityButton_Click(object sender, RoutedEventArgs e) => _command("toggle-monitor");

    private void MainAppUtilityButton_Click(object sender, RoutedEventArgs e) => _command("toggle-main");

    private void DockButton_Click(object sender, RoutedEventArgs e) => CollapseToEdge();

    private void DockedIconButton_Click(object sender, RoutedEventArgs e) => RestoreFromEdge();

    private void CollapseToEdge()
    {
        if (!_compact || _docked) return;
        _restoreLeft = Left;
        _restoreTop = Top;

        var targetLeft = _restoreLeft;
        var targetTop = _restoreTop;
        var scale = Math.Max(0.1, VisualTreeHelper.GetDpi(this).DpiScaleX);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0 && GetWindowRect(hwnd, out var windowRect))
        {
            var monitor = MonitorFromWindow(hwnd, 2);
            var monitorInfo = new NativeMonitorInfo { Size = Marshal.SizeOf<NativeMonitorInfo>() };
            if (monitor != 0 && GetMonitorInfo(monitor, ref monitorInfo))
            {
                var centerX = (windowRect.Left + windowRect.Right) / 2;
                var centerY = (windowRect.Top + windowRect.Bottom) / 2;
                var dockLeft = centerX < (monitorInfo.Work.Left + monitorInfo.Work.Right) / 2;
                targetLeft = dockLeft
                    ? monitorInfo.Work.Left / scale
                    : monitorInfo.Work.Right / scale - 44;
                var workTop = monitorInfo.Work.Top / scale;
                var workBottom = monitorInfo.Work.Bottom / scale;
                targetTop = centerY < (monitorInfo.Work.Top + monitorInfo.Work.Bottom) / 2
                    ? workTop
                    : Math.Max(workTop, workBottom - 44);
            }
        }

        _docked = true;
        SettingsPanel.Visibility = Visibility.Collapsed;
        ExpandedContent.Visibility = Visibility.Collapsed;
        DockedIconButton.Content = Application.Current?.MainWindow?.Icon is ImageSource icon
            ? new Image { Source = icon, Width = 24, Height = 24, Stretch = Stretch.Uniform }
            : new TextBlock { Text = "D", FontSize = 20, FontWeight = FontWeights.Bold, Foreground = Brushes.White };
        DockedIconButton.Visibility = Visibility.Visible;
        Chrome.Padding = new Thickness(2);
        Chrome.CornerRadius = new CornerRadius(7);
        SizeToContent = SizeToContent.Manual;
        Width = 44;
        Height = 44;
        Left = targetLeft;
        Top = targetTop;
    }

    private void RestoreFromEdge()
    {
        if (!_docked) return;
        _docked = false;
        DockedIconButton.Visibility = Visibility.Collapsed;
        ExpandedContent.Visibility = Visibility.Visible;
        Chrome.Padding = new Thickness(4);
        Chrome.CornerRadius = new CornerRadius(9);
        Width = double.NaN;
        Height = double.NaN;
        SizeToContent = SizeToContent.WidthAndHeight;
        RebuildButtons();
        Left = _restoreLeft;
        Top = _restoreTop;
    }

    private void ScheduleSavePreferences()
    {
        _preferenceSaveTimer.Stop();
        _preferenceSaveTimer.Start();
    }

    private void SaveToolbarPreferences()
    {
        try
        {
            var directory = Path.GetDirectoryName(_preferencesPath);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            var temporaryPath = _preferencesPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_toolbarPreferences.Normalized()));
            File.Move(temporaryPath, _preferencesPath, overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void Grip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        try { DragMove(); }
        catch (InvalidOperationException) { }
        e.Handled = true;
    }
}
