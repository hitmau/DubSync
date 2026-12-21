using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace DubSync.Desktop.Views;

public partial class SettingsView : UserControl
{
    private enum FieldKind { Number, Text, Choice, Check }
    private sealed record Choice(string Label, string Value);
    private sealed record FieldSpec(string Section, string Key, string Label, string Help,
        FieldKind Kind, double Min = 0, double Max = 0, string[]? Choices = null, bool ReadOnly = false);
    private sealed record ShortcutSpec(string Id, string Label, string Help, string Code,
        bool Ctrl = false, bool Alt = false, bool Shift = false, bool Meta = false);
    private sealed record ShortcutBinding(string Code, bool Ctrl, bool Alt, bool Shift, bool Meta)
    {
        public override string ToString()
        {
            var parts = new List<string>();
            if (Ctrl) parts.Add("Ctrl");
            if (Alt) parts.Add("Alt");
            if (Shift) parts.Add("Shift");
            if (Meta) parts.Add("Win");
            parts.Add(Code switch
            {
                "Space" => "Espaço", "ArrowLeft" => "←", "ArrowRight" => "→",
                "ArrowUp" => "↑", "ArrowDown" => "↓", "Equal" => "=", "Minus" => "−",
                "Semicolon" => ";", "BracketLeft" => "[", "BracketRight" => "]",
                _ when Code.StartsWith("Key", StringComparison.Ordinal) => Code[3..],
                _ when Code.StartsWith("Digit", StringComparison.Ordinal) => Code[5..],
                _ => Code
            });
            return string.Join("+", parts);
        }
    }
    private sealed record CalibrationSession(string Id, string Label, double Start, double Duration)
    {
        public override string ToString() => Label;
    }
    private sealed record FontProfile(string Id, string Name, JsonObject FontSizes);

    private static readonly string[] FontSizeRoles =
        ["title", "panel_title", "subtitle", "body", "field", "button", "description", "data", "metadata", "monospace", "icon"];

    private static readonly ShortcutSpec[] ShortcutDefaults =
    [
        new("togglePlayback", "Reproduzir / pausar", "Alterna o player local.", "Space"),
        new("seekBackward", "Voltar (passo principal)", "Volta o tempo definido no passo principal.", "ArrowLeft"),
        new("seekForward", "Avançar (passo principal)", "Avança o tempo definido no passo principal.", "ArrowRight"),
        new("seekFineBackward", "Voltar (passo fino)", "Busca curta para ajuste fino.", "ArrowLeft", Alt: true),
        new("seekFineForward", "Avançar (passo fino)", "Busca curta para ajuste fino.", "ArrowRight", Alt: true),
        new("seekFastBackward", "Voltar (passo rápido)", "Busca longa para percorrer o vídeo.", "ArrowLeft", Shift: true),
        new("seekFastForward", "Avançar (passo rápido)", "Busca longa para percorrer o vídeo.", "ArrowRight", Shift: true),
        new("previousDialogue", "Diálogo anterior", "Seleciona o ponto de diálogo anterior.", "KeyJ"),
        new("nextDialogue", "Próximo diálogo", "Seleciona o ponto de diálogo seguinte.", "KeyK"),
        new("manualDialogue", "Adicionar diálogo manual", "Abre o formulário de fala no tempo atual.", "KeyN"),
        new("removeDialogue", "Excluir diálogo selecionado", "Executa a ação de descarte configurada.", "Delete"),
        new("zoomIn", "Aumentar zoom da timeline", "Aproxima a escala temporal.", "Equal"),
        new("zoomOut", "Diminuir zoom da timeline", "Afasta a escala temporal.", "Minus"),
        new("fitTimeline", "Ajustar timeline ao trecho", "Enquadra novamente toda a duração.", "Semicolon", Shift: true),
        new("centerPlayhead", "Centralizar no tempo atual", "Centraliza a timeline no playhead.", "KeyD"),
        new("openDubbing", "Abrir Dublagem", "Abre o Take Studio.", "KeyD", Alt: true, Shift: true),
        new("generateDubbingTake", "Gerar take selecionado", "Gera o take aberto no Take Studio.", "Enter", Ctrl: true),
    ];

    private readonly Dictionary<string, FrameworkElement> _fields = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBox> _stepFields = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ShortcutBinding> _bindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _shortcutButtons = new(StringComparer.Ordinal);
    private JsonObject _settings = new();
    private JsonObject _fontSizeDefaults = CreateDefaultFontSizes();
    private JsonObject? _calibrationDraft;
    private string? _recordingShortcut;
    private bool _loaded;
    private bool _settingsHadRemoteShortcuts;
    private bool _shortcutsEdited;
    private bool _populatingFields;
    private PasswordBox _openAiKey = null!;
    private TextBox _openAiKeyPreview = null!;
    private TextBlock _openAiKeyStatus = null!;
    private Button _editOpenAiKey = null!;
    private Button _saveOpenAiKey = null!;
    private Button _removeOpenAiKey = null!;
    private ComboBox _calibrationSession = null!;
    private TextBox _calibrationStart = null!;
    private CheckBox _calibrationConsent = null!;
    private Button _applyCalibration = null!;
    private Button _runCalibration = null!;
    private Border _calibrationProgressPanel = null!;
    private ProgressBar _calibrationProgressBar = null!;
    private TextBlock _calibrationProgressLabel = null!;
    private TextBlock _calibrationResult = null!;
    private TextBlock _openAiTestResult = null!;
    private ComboBox _fontProfileSelect = null!;
    private TextBox _fontProfileName = null!;
    private TextBlock _fontProfileStatus = null!;
    private Button _fontProfileSave = null!;
    private Button _fontProfileUpdate = null!;
    private Button _fontProfileDelete = null!;
    private bool _populatingFontProfiles;

    public event EventHandler? SaveRequested;
    public event EventHandler? CloseRequested;

    public SettingsView()
    {
        InitializeComponent();
        BuildPages();
        PreviewKeyDown += SettingsView_PreviewKeyDown;
    }

    public void ShowCalibrationPage() => SettingsTabs.SelectedIndex = 3;

    private MainWindow? Host => DataContext as MainWindow;

    private void BuildPages()
    {
        AddSettingsPage("Detecção", BuildDetectionPage());
        AddSettingsPage("Pré-processamento", BuildPreprocessPage());
        AddSettingsPage("OCR", BuildOcrPage());
        AddSettingsPage("Calibração IA", BuildCalibrationPage());
        AddSettingsPage("Marcas temporais", BuildMarkersPage());
        AddSettingsPage("Revisão", BuildReviewPage());
        AddSettingsPage("Dublagem", BuildDubbingPage());
        AddSettingsPage("Aparência", BuildAppearancePage());
        AddSettingsPage("Atalhos", BuildShortcutsPage());
        AddSettingsPage("Desktop", BuildDesktopPage());
    }

    private void AddSettingsPage(string title, UIElement content)
    {
        SettingsTabs.Items.Add(new TabItem
        {
            Header = title,
            Content = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = content,
                Padding = new Thickness(14, 14, 14, 18)
            }
        });
    }

    private StackPanel NewPage() => new() { MaxWidth = 1180, HorizontalAlignment = HorizontalAlignment.Stretch };

    private StackPanel AddSection(Panel parent, string title, string description)
    {
        var card = new Border
        {
            Background = Brush("#101B2A"), BorderBrush = Brush("#26364D"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 11, 14, 12), Margin = new Thickness(0, 0, 0, 10)
        };
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold });
        if (!string.IsNullOrWhiteSpace(description))
            content.Children.Add(new TextBlock { Text = description, FontSize = 10, Foreground = Brush("#91A2B8"),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 10) });
        card.Child = content;
        parent.Children.Add(card);
        return content;
    }

    private void AddFields(Panel parent, params FieldSpec[] specs)
    {
        var grid = new UniformGrid { Columns = 2, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var spec in specs)
        {
            var fieldCard = new Border
            {
                Background = Brush("#0C1523"), BorderBrush = Brush("#26364D"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 0, 8, 7)
            };
            var field = new StackPanel();
            field.Children.Add(new TextBlock { Text = spec.Label, FontSize = 10, FontWeight = FontWeights.SemiBold });
            Control control = spec.Kind switch
            {
                FieldKind.Choice => BuildChoiceControl(spec),
                FieldKind.Check => BuildCheckControl(spec),
                _ => BuildTextControl(spec)
            };
            var useBorderColorPicker = spec.Section == "appearance"
                && spec.Key == "border_color"
                && control is TextBox;
            var useFontSizeStepper = spec.Section == "appearance"
                && spec.Key.StartsWith("font_sizes.", StringComparison.Ordinal)
                && control is TextBox;
            control.Margin = useFontSizeStepper || useBorderColorPicker ? new Thickness(0) : new Thickness(0, 5, 0, 0);
            if (!string.IsNullOrWhiteSpace(spec.Help)) control.ToolTip = spec.Help;
            field.Children.Add(useFontSizeStepper
                ? BuildFontSizeStepper((TextBox)control, spec)
                : useBorderColorPicker
                    ? BuildBorderColorPicker((TextBox)control)
                    : control);
            if (spec.Kind != FieldKind.Check && !string.IsNullOrWhiteSpace(spec.Help))
                field.Children.Add(new TextBlock { Text = spec.Help, FontSize = 9, Foreground = Brush("#91A2B8"),
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            fieldCard.Child = field;
            grid.Children.Add(fieldCard);
            _fields[FieldId(spec.Section, spec.Key)] = (FrameworkElement)control;
            if (spec.Section == "appearance" && spec.Key.StartsWith("font_sizes.", StringComparison.Ordinal) && control is TextBox fontSize)
                fontSize.TextChanged += (_, _) =>
                {
                    if (_populatingFields) return;
                    ApplyFontPreviewFromFields();
                    SyncFontProfileActions();
                };
        }
        parent.Children.Add(grid);
    }

    private static UIElement BuildBorderColorPicker(TextBox input)
    {
        var grid = new Grid { Margin = new Thickness(0, 5, 0, 0), MinHeight = 32 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(input);

        var picker = new Button
        {
            Width = 42,
            MinHeight = 32,
            Margin = new Thickness(5, 0, 0, 0),
            Padding = new Thickness(0),
            Content = "▼",
            FontSize = 9,
            FontWeight = FontWeights.SemiBold,
            BorderThickness = new Thickness(1),
            BorderBrush = Brush("#526984"),
            ToolTip = "Clique para escolher a cor com o mouse"
        };

        void UpdateSwatch()
        {
            if (!TryParseHexColor(input.Text, out var color)) return;
            picker.Background = new SolidColorBrush(color);
            var brightness = (color.R * 299 + color.G * 587 + color.B * 114) / 1000;
            picker.Foreground = brightness > 145 ? Brush("#111827") : Brush("#FFFFFF");
        }

        input.TextChanged += (_, _) => UpdateSwatch();
        picker.Click += (_, _) =>
        {
            if (!TryParseHexColor(input.Text, out var selected)) selected = (Color)ColorConverter.ConvertFromString("#26364d");
            var customColors = Marshal.AllocHGlobal(16 * sizeof(uint));
            try
            {
                for (var index = 0; index < 16; index++) Marshal.WriteInt32(customColors, index * sizeof(uint), 0);
                var owner = Window.GetWindow(input);
                var dialog = new ChooseColorDialog
                {
                    StructSize = Marshal.SizeOf<ChooseColorDialog>(),
                    Owner = owner is null ? IntPtr.Zero : new WindowInteropHelper(owner).Handle,
                    InitialColor = ToColorRef(selected),
                    CustomColors = customColors,
                    Flags = ChooseColorFullOpen | ChooseColorAnyColor | ChooseColorRgbInit | ChooseColorSolidColor
                };
                if (ChooseColorW(ref dialog))
                    input.Text = $"#{(dialog.InitialColor & 0xff):x2}{((dialog.InitialColor >> 8) & 0xff):x2}{((dialog.InitialColor >> 16) & 0xff):x2}";
            }
            finally
            {
                Marshal.FreeHGlobal(customColors);
            }
        };

        Grid.SetColumn(picker, 1);
        grid.Children.Add(picker);
        UpdateSwatch();
        return grid;
    }

    private static bool TryParseHexColor(string? value, out Color color)
    {
        color = Colors.Transparent;
        if (value is not { Length: 7 } || value[0] != '#') return false;
        if (!byte.TryParse(value.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var red)
            || !byte.TryParse(value.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var green)
            || !byte.TryParse(value.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var blue)) return false;
        color = Color.FromRgb(red, green, blue);
        return true;
    }

    private const uint ChooseColorRgbInit = 0x00000001;
    private const uint ChooseColorFullOpen = 0x00000002;
    private const uint ChooseColorSolidColor = 0x00000080;
    private const uint ChooseColorAnyColor = 0x00000100;

    [StructLayout(LayoutKind.Sequential)]
    private struct ChooseColorDialog
    {
        public int StructSize;
        public IntPtr Owner;
        public IntPtr Instance;
        public uint InitialColor;
        public IntPtr CustomColors;
        public uint Flags;
        public IntPtr CustomData;
        public IntPtr Hook;
        public IntPtr TemplateName;
    }

    [DllImport("comdlg32.dll", EntryPoint = "ChooseColorW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChooseColorW(ref ChooseColorDialog dialog);

    private static uint ToColorRef(Color color) => (uint)(color.R | (color.G << 8) | (color.B << 16));

    private UIElement BuildFontSizeStepper(TextBox input, FieldSpec spec)
    {
        var grid = new Grid { Margin = new Thickness(0, 5, 0, 0), MinHeight = 32 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(input);

        var arrows = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(3, 0, 0, 0) };
        var increase = FontSizeArrowButton("▲", "Aumentar a fonte em 0,5 px");
        increase.Click += (_, _) => StepFontSize(input, spec, 0.5);
        var decrease = FontSizeArrowButton("▼", "Diminuir a fonte em 0,5 px");
        decrease.Click += (_, _) => StepFontSize(input, spec, -0.5);
        arrows.Children.Add(increase);
        arrows.Children.Add(decrease);
        Grid.SetColumn(arrows, 1);
        grid.Children.Add(arrows);

        input.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Up) { StepFontSize(input, spec, 0.5); e.Handled = true; }
            else if (e.Key == Key.Down) { StepFontSize(input, spec, -0.5); e.Handled = true; }
        };
        return grid;
    }

    private static Button FontSizeArrowButton(string glyph, string help) => new()
    {
        Content = glyph, Width = 22, Height = 15, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0),
        FontSize = 8, FontWeight = FontWeights.SemiBold, Foreground = Brush("#D7E2EF"),
        Background = Brush("#152337"), BorderBrush = Brush("#334862"), BorderThickness = new Thickness(1),
        HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        Focusable = false, ToolTip = help
    };

    private static void StepFontSize(TextBox input, FieldSpec spec, double amount)
    {
        var current = TryNumber(input.Text, out var parsed) ? parsed : spec.Min;
        var next = Math.Clamp(current + amount, spec.Min, spec.Max);
        input.Text = next.ToString("0.##", CultureInfo.CurrentCulture);
        input.Focus();
        input.CaretIndex = input.Text.Length;
    }

    private Control BuildTextControl(FieldSpec spec)
    {
        return new TextBox
        {
            MinHeight = 32, Padding = new Thickness(8, 5, 8, 5), VerticalContentAlignment = VerticalAlignment.Center,
            IsReadOnly = spec.ReadOnly, Tag = spec
        };
    }

    private Control BuildChoiceControl(FieldSpec spec)
    {
        var combo = new ComboBox { MinHeight = 32, Padding = new Thickness(7, 4, 7, 4), Tag = spec };
        foreach (var item in spec.Choices ?? [])
        {
            var parts = item.Split('|', 2);
            combo.Items.Add(new ComboBoxItem { Content = parts[0], Tag = parts.Length > 1 ? parts[1] : parts[0] });
        }
        return combo;
    }

    private Control BuildCheckControl(FieldSpec spec)
    {
        return new CheckBox
        {
            Content = spec.Help, FontSize = 10, Foreground = Brush("#D7E2EF"), VerticalContentAlignment = VerticalAlignment.Center,
            Tag = spec, Margin = new Thickness(0, 4, 0, 3)
        };
    }

    private static string FieldId(string section, string key) => $"{section}.{key}";

    private UIElement BuildDetectionPage()
    {
        var page = NewPage();
        var section = AddSection(page, "Quando executar a leitura", "Amostragem, mudanças visuais e estabilidade do texto dentro das regiões ativas.");
        AddFields(section,
            Number("detection", "analysis_fps", "Amostragem do vídeo (FPS)", "Quadros analisados por segundo; mais quadros aumentam o custo de processamento.", 2, 15),
            Number("detection", "periodic_ocr_seconds", "Intervalo OCR periódico (s)", "Intervalo máximo entre leituras consecutivas da região.", .25, 8),
            Number("detection", "change_threshold", "Sensibilidade à mudança visual", "Variação visual mínima para considerar que o conteúdo mudou.", .2, 20),
            Number("detection", "changed_pixel_fraction", "Pixels alterados (%)", "Percentual da imagem que precisa mudar para disparar uma leitura.", .1, 20),
            Number("detection", "stable_observations", "Observações estáveis para iniciar", "Leituras estáveis antes de confirmar o início de uma fala.", 1, 8),
            Number("detection", "absence_observations", "Ausências para encerrar fala", "Leituras sem legenda antes de fechar o diálogo atual.", 1, 8));
        AddNote(section, "A ROI continua sendo editada sobre o vídeo na tela principal. Estes parâmetros determinam quando o OCR é chamado dentro dela.");
        return page;
    }

    private UIElement BuildPreprocessPage()
    {
        var page = NewPage();
        var section = AddSection(page, "Imagem enviada ao OCR local", "O quadro original permanece intacto; as transformações abaixo são cópias temporárias para reconhecimento.");
        AddFields(section,
            ChoiceField("preprocess", "mode", "Estratégia", "Escolha entre velocidade, equilíbrio e várias variantes de imagem.", "Rápida: original|fast", "Equilibrada: reforço se confiança baixa|balanced", "Minuciosa: várias variantes|thorough"),
            Number("preprocess", "contrast", "Contraste", "Multiplicador aplicado à cópia usada pelo OCR.", .5, 2.5),
            Number("preprocess", "brightness", "Brilho", "Ajuste de brilho entre -80 e 80.", -80, 80),
            ChoiceField("preprocess", "threshold", "Limite adaptativo", "Método para realçar o texto na cópia do quadro.", "Desativado|none", "Otsu|otsu", "Adaptativo local|adaptive", "Manual|manual"),
            Number("preprocess", "threshold_value", "Valor do limite manual", "Usado quando o método manual está selecionado.", 40, 245),
            Number("preprocess", "morphology", "Fechamento morfológico", "Corrige pequenas quebras dos traços do texto; zero desativa.", 0, 5),
            Number("preprocess", "fallback_confidence", "Fallback abaixo da confiança", "Executa variantes adicionais quando a confiança cai abaixo deste valor.", .3, .98));
        AddFields(section,
            Check("preprocess", "clahe", "Contraste local (CLAHE)", "Realça diferenças locais sem modificar o arquivo original."),
            Check("preprocess", "smart_upscale", "Ampliar texto pequeno", "Aumenta a cópia da legenda antes da leitura."),
            Check("preprocess", "smart_sharpen", "Nitidez inteligente", "Aplica nitidez adicional em textos pouco definidos."));
        return page;
    }

    private UIElement BuildOcrPage()
    {
        var page = NewPage();
        var section = AddSection(page, "PaddleOCR local (CPU)", "A leitura visual roda localmente e não processa áudio.");
        AddFields(section,
            Number("ocr", "min_confidence", "Confiança mínima aceita", "Leituras abaixo deste valor são ignoradas.", .05, .95),
            Number("ocr", "detection_side_limit", "Lado máximo do detector (px)", "Limite maior pode melhorar texto pequeno, com custo adicional.", 640, 2560),
            Check("ocr", "strip_trailing_hud_artifacts", "Remover símbolos de HUD no final do texto", "Limpa fragmentos visuais reconhecidos no sufixo. O OCR original permanece salvo."));
        AddNote(section, "O idioma da sessão determina o modelo PaddleOCR. O texto OCR bruto fica separado das correções humanas.");
        return page;
    }

    private UIElement BuildCalibrationPage()
    {
        var page = NewPage();
        var credential = AddSection(page, "Chave da API OpenAI", "Use uma chave de API para testar a conexão e calibrar a região visual. Após salvar, o início e o final aparecem e o restante fica oculto.");
        var keyRow = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        keyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var keyStack = new StackPanel();
        _openAiKey = new PasswordBox { MinHeight = 34, Padding = new Thickness(8, 5, 8, 5), VerticalContentAlignment = VerticalAlignment.Center };
        _openAiKeyPreview = new TextBox
        {
            MinHeight = 34, Padding = new Thickness(8, 5, 8, 5), VerticalContentAlignment = VerticalAlignment.Center,
            IsReadOnly = true, IsReadOnlyCaretVisible = false, Visibility = Visibility.Collapsed,
            ToolTip = "Exibição parcial: início e final da chave ficam visíveis; o restante é ocultado."
        };
        var keyInput = new Grid();
        keyInput.Children.Add(_openAiKey);
        keyInput.Children.Add(_openAiKeyPreview);
        keyStack.Children.Add(keyInput);
        _openAiKeyStatus = new TextBlock { Text = "Verificando configuração local…", FontSize = 9, Foreground = Brush("#91A2B8"), Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap };
        keyStack.Children.Add(_openAiKeyStatus);
        keyRow.Children.Add(keyStack);
        _editOpenAiKey = SmallButton("Alterar", EditOpenAiKey_Click);
        _editOpenAiKey.Margin = new Thickness(8, 0, 0, 0); _editOpenAiKey.Visibility = Visibility.Collapsed;
        Grid.SetColumn(_editOpenAiKey, 1); keyRow.Children.Add(_editOpenAiKey);
        _saveOpenAiKey = SmallButton("Salvar chave", SaveOpenAiKey_Click, primary: true);
        _saveOpenAiKey.Margin = new Thickness(8, 0, 0, 0); Grid.SetColumn(_saveOpenAiKey, 2); keyRow.Children.Add(_saveOpenAiKey);
        _removeOpenAiKey = SmallButton("Remover", RemoveOpenAiKey_Click);
        _removeOpenAiKey.Margin = new Thickness(8, 0, 0, 0); _removeOpenAiKey.Visibility = Visibility.Collapsed;
        Grid.SetColumn(_removeOpenAiKey, 3); keyRow.Children.Add(_removeOpenAiKey);
        credential.Children.Add(keyRow);

        var section = AddSection(page, "Calibração visual", "A IA sugere uma região e parâmetros. A leitura normal continua com PaddleOCR local.");
        AddFields(section,
            ChoiceField("calibration", "model", "Modelo com visão", "Escolha um dos modelos com entrada de imagem.",
                "GPT-5.5|gpt-5.5", "GPT-5.4|gpt-5.4", "GPT-5.4 mini|gpt-5.4-mini", "GPT-5.4 nano|gpt-5.4-nano",
                "GPT-5.2|gpt-5.2", "GPT-4.1|gpt-4.1", "GPT-4.1 mini|gpt-4.1-mini", "GPT-4o|gpt-4o", "GPT-4o mini|gpt-4o-mini"),
            Number("calibration", "duration_seconds", "Trecho observado (s)", "Duração da amostra visual.", 3, 30),
            Number("calibration", "sample_count", "Frames amostrados", "Quantidade de imagens enviadas, entre 3 e 10.", 3, 10));

        var sampleRow = new Grid { Margin = new Thickness(0, 2, 0, 7) };
        sampleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sampleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _calibrationSession = new ComboBox { MinHeight = 34, Padding = new Thickness(7, 4, 7, 4), ToolTip = "Escolha uma sessão concluída do projeto atual." };
        sampleRow.Children.Add(_calibrationSession);
        var refresh = SmallButton("Atualizar sessões", RefreshCalibrationSessions_Click);
        refresh.Margin = new Thickness(8, 0, 0, 0); Grid.SetColumn(refresh, 1); sampleRow.Children.Add(refresh);
        section.Children.Add(FieldCaption("Sessão concluída")); section.Children.Add(sampleRow);
        _calibrationSession.SelectionChanged += (_, _) =>
        {
            if (_calibrationSession.SelectedItem is CalibrationSession selected)
                _calibrationStart.Text = selected.Start.ToString("0.###", CultureInfo.InvariantCulture);
        };
        var timeRow = new Grid { Margin = new Thickness(0, 0, 0, 7) };
        timeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        timeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _calibrationStart = new TextBox { MinHeight = 32, Padding = new Thickness(8, 5, 8, 5), VerticalContentAlignment = VerticalAlignment.Center };
        timeRow.Children.Add(LabeledControl("Início da amostra (s)", _calibrationStart));
        var consentControl = LabeledControl("Permissão de envio", _calibrationConsent = new CheckBox
        {
            Content = "Enviar imagens deste trecho à OpenAI (sem áudio)", FontSize = 10, Foreground = Brush("#D7E2EF"),
            VerticalAlignment = VerticalAlignment.Center, ToolTip = "A calibração envia imagens do vídeo à OpenAI. Marque somente quando desejar enviar esta amostra."
        }, marginLeft: 8);
        Grid.SetColumn(consentControl, 1);
        timeRow.Children.Add(consentControl);
        section.Children.Add(timeRow);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 7) };
        actions.Children.Add(SmallButton("Testar conexão", TestOpenAi_Click));
        _runCalibration = SmallButton("Analisar amostra", RunCalibration_Click, primary: true, leftMargin: 7);
        actions.Children.Add(_runCalibration);
        _applyCalibration = SmallButton("Aplicar sugestão", ApplyCalibration_Click, primary: true, leftMargin: 7);
        _applyCalibration.IsEnabled = false;
        actions.Children.Add(_applyCalibration);
        section.Children.Add(actions);
        _calibrationProgressPanel = new Border
        {
            Background = Brush("#0C1523"), BorderBrush = Brush("#26364D"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5),
            Padding = new Thickness(9, 7, 9, 8), Margin = new Thickness(0, 0, 0, 7),
            Visibility = Visibility.Collapsed
        };
        var progressStack = new StackPanel();
        _calibrationProgressLabel = new TextBlock
        {
            Text = "Aguardando a análise…", FontSize = 11, Foreground = Brush("#D7E2EF"),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 5)
        };
        _calibrationProgressBar = new ProgressBar
        {
            Minimum = 0, Maximum = 100, Value = 0, Height = 10,
            Foreground = Brush("#2684E8"), Background = Brush("#26364D")
        };
        progressStack.Children.Add(_calibrationProgressLabel);
        progressStack.Children.Add(_calibrationProgressBar);
        _calibrationProgressPanel.Child = progressStack;
        section.Children.Add(_calibrationProgressPanel);
        _openAiTestResult = new TextBlock
        {
            Text = "Teste ainda não realizado.", FontSize = 9, Foreground = Brush("#91A2B8"),
            TextWrapping = TextWrapping.Wrap, Background = Brush("#0C1523"), Padding = new Thickness(9),
            Margin = new Thickness(0, 0, 0, 7)
        };
        section.Children.Add(_openAiTestResult);
        _calibrationResult = new TextBlock
        {
            Text = "Selecione uma sessão concluída. O envio só acontece após marcar a permissão.",
            FontSize = 11, Foreground = Brush("#91A2B8"), TextWrapping = TextWrapping.Wrap,
            Background = Brush("#0C1523"), Padding = new Thickness(9), Margin = new Thickness(0, 2, 0, 0)
        };
        section.Children.Add(_calibrationResult);
        AddNote(section, "A calibração não altera nada sozinha. Revise a sugestão e clique em Aplicar; a ROI escolhida é gravada na sessão.");
        return page;
    }

    private UIElement BuildMarkersPage()
    {
        var page = NewPage();
        var section = AddSection(page, "Sincronização futura", "Marcas temporais são gravadas no tempo do vídeo e ficam vinculadas à sessão.");
        AddMarkerInfo(section, "●", "Ponto de diálogo", "Criado automaticamente ao encontrar uma fala; clique no marcador para selecionar e buscar o ponto no vídeo.");
        AddMarkerInfo(section, "♪", "Início de áudio", "Use “＋ Áudio” na timeline para guardar manualmente o tempo atual. Este recurso não lê nem grava áudio.");
        AddNote(section, "Os marcadores existentes continuam no projeto e não são removidos ao alterar estas configurações.");
        return page;
    }

    private UIElement BuildReviewPage()
    {
        var page = NewPage();
        var section = AddSection(page, "Divisão de diálogos", "Defina o comportamento da prévia e do descarte durante a revisão.");
        AddFields(section,
            Check("review", "show_split_preview", "Mostrar prévia do quadro ao dividir diálogos", "Desative para abrir a divisão sem buscar a imagem primeiro."),
            Check("review", "permanent_discard", "Excluir definitivamente ao descartar", "Quando ativado, Descartar apaga o diálogo e vínculos sem uso compartilhado."),
            Check("review", "confirm_dialogue_removal", "Pedir confirmação antes de remover ou excluir", "Aplica-se ao botão de remoção e ao atalho Delete."));
        AddNote(section, "Desativar a prévia acelera a janela de divisão. A exclusão definitiva não pode ser desfeita.");
        return page;
    }

    private UIElement BuildDubbingPage()
    {
        var page = NewPage();
        var section = AddSection(page, "OmniVoice local", "Serviço isolado em Docker, com modelo sob demanda e fila serial de geração.");
        AddFields(section,
            TextField("dubbing", "base_url", "Endereço local do provider", "O provider fica disponível somente neste computador.", readOnly: true),
            Number("dubbing", "timeout_seconds", "Tempo limite por geração (s)", "Tempo máximo de espera por take.", 30, 1800),
            Check("dubbing", "auto_start_docker", "Iniciar o contêiner ao abrir o DubSync", "Inicia o serviço de dublagem automaticamente."));
        AddNote(section, "Os pesos OmniVoice usam licença CC-BY-NC. Confira a licença e a autorização da voz antes de gerar ou distribuir áudio.");
        return page;
    }

    private UIElement BuildAppearancePage()
    {
        var page = NewPage();
        var section = AddSection(page, "Identidade visual do espaço", "Ajuste os contornos dos cards. Os controles tipográficos são organizados por função abaixo.");
        AddFields(section,
            Number("appearance", "border_width", "Espessura das bordas (px)", "Espessura aplicada globalmente.", .5, 4),
            TextField("appearance", "border_color", "Cor das bordas", "Informe uma cor hexadecimal no formato #RRGGBB."));
        var typography = AddSection(page, "Tipografia em todo o aplicativo", "Os valores são tamanhos em pixels: o DubSync aplica os mesmos papéis nas telas Web e Windows.");
        AddFields(typography,
            FontSizeField("title", "Título principal (px)", "Títulos de páginas, diálogos e destaques."),
            FontSizeField("panel_title", "Título de card e painel (px)", "Cabeçalhos de cards, painéis e caixas."),
            FontSizeField("subtitle", "Subtítulo (px)", "Subseções e agrupamentos dentro de uma tela."),
            FontSizeField("body", "Texto principal (px)", "Texto comum de leitura e conteúdo."),
            FontSizeField("field", "Rótulos e campos (px)", "Rótulos, caixas de texto e listas de seleção."),
            FontSizeField("button", "Botões e navegação (px)", "Ações, abas e comandos da interface."),
            FontSizeField("description", "Descrições e ajuda (px)", "Explicações, instruções, dicas e tooltips."),
            FontSizeField("data", "Tabelas e listas (px)", "Linhas, células e valores apresentados em listas."),
            FontSizeField("metadata", "Status e metadados (px)", "Contadores, estados, horários auxiliares e legendas."),
            FontSizeField("monospace", "Tempos e texto técnico (px)", "Timecodes, códigos e valores monoespaçados."),
            FontSizeField("icon", "Ícones em texto (px)", "Símbolos feitos com caracteres; imagens e SVGs não mudam."));
        AddFontProfileControls(typography);
        var preview = new Border
        {
            Background = Brush("#152337"), BorderBrush = Brush("#26364D"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7), Padding = new Thickness(12), Margin = new Thickness(0, 4, 0, 5)
        };
        var previewStack = new StackPanel();
        previewStack.Children.Add(new TextBlock { Text = "Prévia dos papéis tipográficos", Tag = "font-role:metadata", FontSize = 10, Foreground = Brush("#91A2B8") });
        previewStack.Children.Add(new TextBlock { Text = "Título · texto principal", Tag = "font-role:title", FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 3, 0, 0) });
        previewStack.Children.Add(new TextBlock { Text = "Descrição e ajuda", Tag = "font-role:description", FontSize = 10, Foreground = Brush("#91A2B8"), Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap });
        preview.Child = previewStack;
        typography.Children.Add(preview);
        AddNote(typography, "Valores iniciais arredondados a partir da média por função; alterar um papel não muda os demais, o zoom, os painéis nem as imagens.");
        return page;
    }

    private static FieldSpec FontSizeField(string role, string label, string help) =>
        Number("appearance", $"font_sizes.{role}", label, help, 7, 48);

    private void AddFontProfileControls(Panel parent)
    {
        var card = new Border
        {
            Background = Brush("#0C1523"), BorderBrush = Brush("#26364D"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 9), Margin = new Thickness(0, 2, 8, 8)
        };
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = "Perfis de tipografia", FontSize = 11, FontWeight = FontWeights.SemiBold });
        content.Children.Add(new TextBlock
        {
            Text = "Aplique uma configuração pronta ou salve, renomeie e remova perfis compartilhados com a versão Web.",
            FontSize = 9, Foreground = Brush("#91A2B8"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 8)
        });

        var fields = new UniformGrid { Columns = 2, HorizontalAlignment = HorizontalAlignment.Stretch };
        _fontProfileSelect = new ComboBox { MinHeight = 32, Padding = new Thickness(7, 4, 7, 4), SelectedValuePath = "Tag" };
        _fontProfileSelect.SelectionChanged += FontProfileSelectionChanged;
        fields.Children.Add(LabeledControl("Perfil de tipografia", _fontProfileSelect, marginRight: 8));

        _fontProfileName = new TextBox
        {
            MinHeight = 32, Padding = new Thickness(8, 5, 8, 5), VerticalContentAlignment = VerticalAlignment.Center,
            MaxLength = 40, ToolTip = "Nome do perfil de tipografia (até 40 caracteres)."
        };
        _fontProfileName.TextChanged += (_, _) => { if (!_populatingFontProfiles) SyncFontProfileActions(); };
        fields.Children.Add(LabeledControl("Nome do perfil", _fontProfileName));
        content.Children.Add(fields);

        var actions = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        actions.Children.Add(SmallButton("Voltar ao padrão", RestoreDefaultFontSizes_Click));
        _fontProfileSave = SmallButton("Salvar como perfil", SaveFontProfile_Click, primary: true, leftMargin: 7);
        actions.Children.Add(_fontProfileSave);
        _fontProfileUpdate = SmallButton("Atualizar perfil", UpdateFontProfile_Click, leftMargin: 7);
        _fontProfileUpdate.IsEnabled = false;
        actions.Children.Add(_fontProfileUpdate);
        _fontProfileDelete = SmallButton("Excluir perfil", DeleteFontProfile_Click, leftMargin: 7);
        _fontProfileDelete.IsEnabled = false;
        _fontProfileDelete.Foreground = Brush("#FCA5A5");
        actions.Children.Add(_fontProfileDelete);
        content.Children.Add(actions);

        _fontProfileStatus = new TextBlock
        {
            Text = "Selecione um perfil ou informe um nome para salvar os tamanhos atuais.",
            FontSize = 9, Foreground = Brush("#91A2B8"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(1, 7, 1, 0)
        };
        content.Children.Add(_fontProfileStatus);
        card.Child = content;
        parent.Children.Add(card);
    }

    private static JsonObject CreateDefaultFontSizes() => JsonNode.Parse(
        """{"title":31,"panel_title":15,"subtitle":13,"body":12,"field":11,"button":11,"description":10,"data":11,"metadata":10,"monospace":10,"icon":16}""")!.AsObject();

    private List<FontProfile> GetFontProfiles()
    {
        if (_settings["appearance"]?["font_profiles"] is not JsonArray profiles) return [];
        return profiles.OfType<JsonObject>()
            .Select(profile => new FontProfile(
                profile["id"]?.ToString() ?? "",
                profile["name"]?.ToString() ?? "",
                profile["font_sizes"] is JsonObject sizes ? (JsonObject)sizes.DeepClone() : CreateDefaultFontSizes()))
            .Where(profile => !string.IsNullOrWhiteSpace(profile.Id) && !string.IsNullOrWhiteSpace(profile.Name))
            .ToList();
    }

    private JsonObject ReadFontSizesFromFields()
    {
        var values = new JsonObject();
        foreach (var role in FontSizeRoles)
        {
            var key = $"font_sizes.{role}";
            if (!_fields.TryGetValue(FieldId("appearance", key), out var element) || element is not TextBox text || text.Tag is not FieldSpec spec)
                continue;
            values[role] = JsonValue.Create(ParseNumber(text.Text, spec));
        }
        return values;
    }

    private bool FontSizesEqual(JsonObject? left, JsonObject? right)
    {
        if (left is null || right is null) return false;
        foreach (var role in FontSizeRoles)
        {
            if (!TryNumber(left[role]?.ToString(), out var leftValue) || !TryNumber(right[role]?.ToString(), out var rightValue) || Math.Abs(leftValue - rightValue) > 0.0001)
                return false;
        }
        return true;
    }

    private void RenderFontProfileOptions(string? preferredId = null)
    {
        if (_fontProfileSelect is null) return;
        var profiles = GetFontProfiles();
        JsonObject current;
        try { current = ReadFontSizesFromFields(); }
        catch (InvalidOperationException) { current = (_settings["appearance"]?["font_sizes"] as JsonObject)?.DeepClone().AsObject() ?? CreateDefaultFontSizes(); }

        var storedId = preferredId ?? _settings["appearance"]?["font_profile_id"]?.ToString() ?? "default";
        var storedProfile = profiles.FirstOrDefault(profile => profile.Id == storedId);
        var storedMatches = storedId switch
        {
            "default" => FontSizesEqual(current, _fontSizeDefaults),
            "custom" => true,
            _ => storedProfile is not null && FontSizesEqual(current, storedProfile.FontSizes)
        };
        var matching = profiles.FirstOrDefault(profile => FontSizesEqual(current, profile.FontSizes));
        var selected = storedMatches
            ? storedId switch { "default" => "__default__", "custom" => "__current__", _ => storedId }
            : matching?.Id ?? (FontSizesEqual(current, _fontSizeDefaults) ? "__default__" : "__current__");

        _populatingFontProfiles = true;
        try
        {
            _fontProfileSelect.Items.Clear();
            AddFontProfileOption("__current__", "Configuração atual");
            AddFontProfileOption("__default__", "Padrão do DubSync");
            foreach (var profile in profiles) AddFontProfileOption(profile.Id, profile.Name);
            _fontProfileSelect.SelectedValue = selected;
            _fontProfileName.Text = matching?.Name ?? (selected == storedProfile?.Id ? storedProfile?.Name : "") ?? "";
        }
        finally { _populatingFontProfiles = false; }
        SyncFontProfileActions();
    }

    private void AddFontProfileOption(string id, string label) =>
        _fontProfileSelect.Items.Add(new ComboBoxItem { Content = label, Tag = id });

    private void FontProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_populatingFontProfiles || _fontProfileSelect.SelectedValue is not string selected) return;
        if (selected == "__default__")
        {
            ApplyFontSizesToFields(_fontSizeDefaults);
            _fontProfileName.Text = "";
            SetFontProfileStatus("Padrão aplicado. Clique em “Salvar configurações” para gravá-lo.");
        }
        else if (selected == "__current__")
        {
            _fontProfileName.Text = "";
            SetFontProfileStatus("Configuração atual selecionada.");
        }
        else if (GetFontProfiles().FirstOrDefault(profile => profile.Id == selected) is { } profile)
        {
            ApplyFontSizesToFields(profile.FontSizes);
            _fontProfileName.Text = profile.Name;
            SetFontProfileStatus($"Perfil “{profile.Name}” aplicado. Salve as configurações para manter esta seleção.");
        }
        SyncFontProfileActions();
    }

    private void ApplyFontSizesToFields(JsonObject values)
    {
        var previous = _populatingFields;
        _populatingFields = true;
        try
        {
            foreach (var role in FontSizeRoles)
            {
                if (_fields.TryGetValue(FieldId("appearance", $"font_sizes.{role}"), out var element) && element is TextBox text)
                {
                    var value = values[role]?.ToString() ?? _fontSizeDefaults[role]?.ToString() ?? "10";
                    text.Text = TryNumber(value, out var number) ? number.ToString("0.##", CultureInfo.CurrentCulture) : value;
                }
            }
        }
        finally { _populatingFields = previous; }
        Host?.ApplySharedFontSizes(values);
    }

    private void ApplyFontPreviewFromFields()
    {
        try { Host?.ApplySharedFontSizes(ReadFontSizesFromFields()); }
        catch (InvalidOperationException) { }
    }

    private void SyncFontProfileActions()
    {
        if (_fontProfileSelect is null || _fontProfileSave is null) return;
        var selected = _fontProfileSelect.SelectedValue as string ?? "__current__";
        var profiles = GetFontProfiles();
        var isSaved = profiles.Any(profile => profile.Id == selected);
        var name = _fontProfileName?.Text.Trim() ?? "";
        var duplicate = profiles.Any(profile => profile.Id != selected && string.Equals(profile.Name, name, StringComparison.CurrentCultureIgnoreCase));
        _fontProfileSave.IsEnabled = name.Length > 0 && !duplicate && profiles.Count < 20;
        if (_fontProfileUpdate is not null) _fontProfileUpdate.IsEnabled = isSaved && name.Length > 0 && !duplicate;
        if (_fontProfileDelete is not null) _fontProfileDelete.IsEnabled = isSaved;
    }

    private void SetFontProfileStatus(string message, bool error = false)
    {
        if (_fontProfileStatus is not null)
            _fontProfileStatus.Foreground = Brush(error ? "#FCA5A5" : "#91A2B8");
        if (_fontProfileStatus is not null) _fontProfileStatus.Text = message;
        SettingsStatus.Text = message;
    }

    private void RestoreDefaultFontSizes_Click(object sender, RoutedEventArgs e)
    {
        ApplyFontSizesToFields(_fontSizeDefaults);
        _populatingFontProfiles = true;
        try
        {
            _fontProfileSelect.SelectedValue = "__default__";
            _fontProfileName.Text = "";
        }
        finally { _populatingFontProfiles = false; }
        SyncFontProfileActions();
        SetFontProfileStatus("Padrão aplicado. Clique em “Salvar configurações” para gravá-lo.");
    }

    private async void SaveFontProfile_Click(object sender, RoutedEventArgs e)
    {
        var name = _fontProfileName.Text.Trim();
        var profiles = GetFontProfiles();
        if (string.IsNullOrWhiteSpace(name)) { SetFontProfileStatus("Informe um nome para o perfil.", true); return; }
        if (profiles.Count >= 20) { SetFontProfileStatus("O limite de 20 perfis foi atingido.", true); return; }
        if (profiles.Any(profile => string.Equals(profile.Name, name, StringComparison.CurrentCultureIgnoreCase)))
        { SetFontProfileStatus("Já existe um perfil com esse nome; selecione-o para atualizar.", true); return; }

        try
        {
            var profile = new FontProfile($"font-{Guid.NewGuid():N}", name[..Math.Min(name.Length, 40)], ReadFontSizesFromFields());
            profiles.Add(profile);
            if (await PersistFontProfileConfigurationAsync(profiles, profile.Id))
                SetFontProfileStatus($"Perfil “{profile.Name}” salvo e aplicado.");
        }
        catch (Exception exception) { SetFontProfileStatus($"Não foi possível salvar o perfil: {exception.Message}", true); }
    }

    private async void UpdateFontProfile_Click(object sender, RoutedEventArgs e)
    {
        var selected = _fontProfileSelect.SelectedValue as string;
        var profiles = GetFontProfiles();
        var index = profiles.FindIndex(profile => profile.Id == selected);
        if (index < 0) return;
        var name = _fontProfileName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name)) { SetFontProfileStatus("Informe um nome para o perfil.", true); return; }
        if (profiles.Any(profile => profile.Id != selected && string.Equals(profile.Name, name, StringComparison.CurrentCultureIgnoreCase)))
        { SetFontProfileStatus("Já existe outro perfil com esse nome.", true); return; }
        try
        {
            profiles[index] = profiles[index] with { Name = name[..Math.Min(name.Length, 40)], FontSizes = ReadFontSizesFromFields() };
            if (await PersistFontProfileConfigurationAsync(profiles, selected!))
                SetFontProfileStatus($"Perfil “{name}” atualizado.");
        }
        catch (Exception exception) { SetFontProfileStatus($"Não foi possível atualizar o perfil: {exception.Message}", true); }
    }

    private async void DeleteFontProfile_Click(object sender, RoutedEventArgs e)
    {
        var selected = _fontProfileSelect.SelectedValue as string;
        var profiles = GetFontProfiles();
        var profile = profiles.FirstOrDefault(item => item.Id == selected);
        if (profile is null) return;
        if (MessageBox.Show($"Excluir o perfil de tipografia “{profile.Name}”?", "Excluir perfil",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        profiles.Remove(profile);
        if (await PersistFontProfileConfigurationAsync(profiles, "custom"))
            SetFontProfileStatus($"Perfil “{profile.Name}” excluído.");
    }

    private async Task<bool> PersistFontProfileConfigurationAsync(List<FontProfile> profiles, string selectedId)
    {
        try
        {
            var payload = (JsonObject)_settings.DeepClone();
            if (payload["appearance"] is not JsonObject appearance) payload["appearance"] = appearance = new JsonObject();
            appearance["font_sizes"] = ReadFontSizesFromFields();
            appearance["font_profiles"] = new JsonArray(profiles.Select(profile => (JsonNode?)new JsonObject
            {
                ["id"] = profile.Id,
                ["name"] = profile.Name,
                ["font_sizes"] = profile.FontSizes.DeepClone()
            }).ToArray());
            appearance["font_profile_id"] = selectedId;

            using var client = CreateClient();
            using var response = await client.PutAsJsonAsync("api/settings", new { settings = payload });
            var body = await response.Content.ReadAsStringAsync();
            EnsureSuccess(response, body);
            if (JsonNode.Parse(body) is not JsonObject result) throw new InvalidOperationException("O serviço retornou uma resposta inválida.");
            UpdateSettingsSnapshot(result, updateShortcutState: false);
            var savedAppearance = _settings["appearance"] as JsonObject;
            var savedFonts = savedAppearance?["font_sizes"] as JsonObject ?? CreateDefaultFontSizes();
            ApplyFontSizesToFields(savedFonts);
            RenderFontProfileOptions(selectedId);
            return true;
        }
        catch (Exception exception)
        {
            SetFontProfileStatus($"Não foi possível salvar o perfil: {exception.Message}", true);
            return false;
        }
    }

    private UIElement BuildShortcutsPage()
    {
        var page = NewPage();
        var section = AddSection(page, "Atalhos do player e da timeline", "Clique em uma combinação e pressione as novas teclas. Os atalhos ficam sincronizados com a versão web.");
        var stepGrid = new UniformGrid { Columns = 3, HorizontalAlignment = HorizontalAlignment.Stretch };
        AddStepField(stepGrid, "main", "Passo principal (s)", "1");
        AddStepField(stepGrid, "fine", "Passo fino (s)", "0.1");
        AddStepField(stepGrid, "fast", "Passo rápido (s)", "5");
        section.Children.Add(stepGrid);

        var list = new StackPanel { Margin = new Thickness(0, 3, 0, 0) };
        foreach (var spec in ShortcutDefaults)
        {
            var binding = new ShortcutBinding(spec.Code, spec.Ctrl, spec.Alt, spec.Shift, spec.Meta);
            _bindings[spec.Id] = binding;
            var row = new Grid
            {
                Background = Brush("#0C1523"), Margin = new Thickness(0, 2, 0, 2),
                ToolTip = spec.Help
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var copy = new StackPanel { Margin = new Thickness(9, 6, 10, 6), VerticalAlignment = VerticalAlignment.Center };
            copy.Children.Add(new TextBlock { Text = spec.Label, FontSize = 10, FontWeight = FontWeights.SemiBold });
            copy.Children.Add(new TextBlock { Text = spec.Help, FontSize = 9, Foreground = Brush("#91A2B8"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            row.Children.Add(copy);
            var record = SmallButton(binding.ToString(), ShortcutRecord_Click);
            record.Tag = spec.Id;
            record.MinWidth = 130;
            record.Margin = new Thickness(6, 5, 6, 5);
            Grid.SetColumn(record, 1);
            row.Children.Add(record);
            _shortcutButtons[spec.Id] = record;
            list.Children.Add(row);
        }
        section.Children.Add(list);
        AddNote(section, "Os atalhos de busca só devem atuar quando o foco não está em um campo de texto. Ctrl+scroll sobre a timeline também ajusta o zoom.");
        return page;
    }

    private UIElement BuildDesktopPage()
    {
        var page = NewPage();
        var service = AddSection(page, "Serviço local", "A interface nativa usa a API Python atual; a porta informada é local ao computador.");
        var portField = new FieldSpec("", "", "Porta da API", "Número entre 1 e 65535.", FieldKind.Number, 1, 65535);
        var portCard = CreateDesktopField("Porta da API", "Conexão local do serviço DubSync.",
            new TextBox { Text = Host?.ApiPortInput ?? "8766", Width = 180, MinHeight = 32, Padding = new Thickness(8, 5, 8, 5), VerticalContentAlignment = VerticalAlignment.Center });
        var portBox = (TextBox)((StackPanel)((Border)portCard).Child).Children[1];
        portBox.SetBinding(TextBox.TextProperty, new System.Windows.Data.Binding("ApiPortInput") { UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged });
        service.Children.Add(portCard);

        var appearance = AddSection(page, "Aparência e leitura", "O Windows controla o DPI do monitor; a escala visual dos textos é configurada em Aparência.");
        var dpi = new Border { Background = Brush("#0C1523"), BorderBrush = Brush("#26364D"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Padding = new Thickness(9, 6, 9, 6), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        dpi.Child = new TextBlock { Text = Host?.DisplayDpiSummary ?? "DPI do monitor atual", FontSize = 9, Foreground = Brush("#4FD1C5") };
        appearance.Children.Add(dpi);
        var scaleGrid = new UniformGrid { Columns = 1 };
        var scaleCombo = new ComboBox { MinHeight = 34, Margin = new Thickness(0, 4, 8, 4), SelectedValuePath = "Tag" };
        foreach (var value in new[] { "0.8", "0.9", "1", "1.1", "1.25", "1.5", "1.6" })
            scaleCombo.Items.Add(new ComboBoxItem { Content = $"{double.Parse(value, CultureInfo.InvariantCulture):P0}", Tag = value });
        scaleCombo.SetBinding(ComboBox.SelectedValueProperty, new System.Windows.Data.Binding("UiScaleSelection") { UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged });
        scaleGrid.Children.Add(LabeledControl("Escala da interface", scaleCombo));
        appearance.Children.Add(scaleGrid);
        AddNote(appearance, "O tamanho global das fontes fica em Configurações > Aparência e é compartilhado com a versão Web.");
        return page;
    }

    private Border CreateDesktopField(string title, string help, UIElement control)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontSize = 10, FontWeight = FontWeights.SemiBold });
        stack.Children.Add(control);
        stack.Children.Add(new TextBlock { Text = help, FontSize = 9, Foreground = Brush("#91A2B8"), Margin = new Thickness(0, 4, 0, 0) });
        var card = new Border { Background = Brush("#0C1523"), BorderBrush = Brush("#26364D"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 7, 10, 8) };
        card.Child = stack;
        return card;
    }

    private void AddStepField(Panel parent, string key, string title, string initial)
    {
        var control = new TextBox { Text = initial, MinHeight = 32, Padding = new Thickness(8, 5, 8, 5), VerticalContentAlignment = VerticalAlignment.Center };
        control.TextChanged += (_, _) => { if (!_populatingFields) _shortcutsEdited = true; };
        _stepFields[key] = control;
        parent.Children.Add(LabeledControl(title, control, marginRight: 8));
    }

    private UIElement LabeledControl(string title, UIElement control, double marginLeft = 0, double marginRight = 0)
    {
        var stack = new StackPanel { Margin = new Thickness(marginLeft, 2, marginRight, 5) };
        stack.Children.Add(FieldCaption(title));
        stack.Children.Add(control);
        return stack;
    }

    private static TextBlock FieldCaption(string title) => new() { Text = title, FontSize = 9, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 1, 0, 3) };

    private UIElement AddMarkerInfo(Panel parent, string icon, string title, string description)
    {
        var row = new Grid { Margin = new Thickness(1, 5, 1, 5) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var glyph = new TextBlock { Text = icon, FontSize = 17, Foreground = Brush("#4FD1C5"), VerticalAlignment = VerticalAlignment.Top };
        row.Children.Add(glyph);
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = title, FontSize = 10, FontWeight = FontWeights.SemiBold });
        text.Children.Add(new TextBlock { Text = description, FontSize = 9, Foreground = Brush("#91A2B8"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        Grid.SetColumn(text, 1); row.Children.Add(text);
        parent.Children.Add(row);
        return row;
    }

    private static void AddNote(Panel parent, string text) => parent.Children.Add(new TextBlock
    {
        Text = text, FontSize = 9, Foreground = Brush("#91A2B8"), TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(1, 7, 1, 1)
    });

    private static Border LabeledControl(string title, CheckBox control, double marginLeft = 0)
    {
        var stack = new StackPanel { Margin = new Thickness(marginLeft, 2, 8, 5) };
        stack.Children.Add(FieldCaption(title));
        stack.Children.Add(control);
        return new Border { Background = Brush("#0C1523"), BorderBrush = Brush("#26364D"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 7, 10, 8), Child = stack };
    }

    private static FieldSpec Number(string section, string key, string label, string help, double min, double max) => new(section, key, label, help, FieldKind.Number, min, max);
    private static FieldSpec TextField(string section, string key, string label, string help, bool readOnly = false) => new(section, key, label, help, FieldKind.Text, ReadOnly: readOnly);
    private static FieldSpec ChoiceField(string section, string key, string label, string help, params string[] choices) => new(section, key, label, help, FieldKind.Choice, Choices: choices);
    private static FieldSpec Check(string section, string key, string label, string help) => new(section, key, label, help, FieldKind.Check);

    private static Brush Brush(string color) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));

    private Button SmallButton(string text, RoutedEventHandler handler, bool primary = false, double leftMargin = 0)
    {
        var button = new Button
        {
            Content = text, MinHeight = 32, MinWidth = 90, Padding = new Thickness(11, 6, 11, 6),
            Style = primary ? (Style)FindResource("PrimaryButton") : (Style)FindResource(typeof(Button)),
            Margin = new Thickness(leftMargin, 0, 0, 0), FontSize = 10
        };
        button.Click += handler;
        return button;
    }

    private void AddSettingsPage(string title, UIElement content, int index)
    {
        AddSettingsPage(title, content);
        SettingsTabs.SelectedIndex = index;
    }

    private void SettingsView_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded) return;
        _loaded = true;
        _ = LoadSettingsAsync();
    }

    public async Task LoadSettingsAsync()
    {
        try
        {
            using var client = CreateClient();
            var result = await client.GetFromJsonAsync<JsonObject>("api/settings") ?? new JsonObject();
            LoadFromServer(result);
            SettingsStatus.Text = "Configurações lidas do armazenamento local.";
            await RefreshCalibrationSessionsAsync();
        }
        catch (Exception exception)
        {
            _settings = DefaultSettings();
            PopulateFields();
            UpdateOpenAiStatus(false, ".env.local");
            SettingsStatus.Text = $"Não foi possível carregar as configurações: {exception.Message}";
        }
    }

    private void LoadFromServer(JsonObject value)
    {
        UpdateSettingsSnapshot(value);
        if (_settings["appearance"]?["font_sizes"] is JsonObject fontSizes)
            Host?.ApplySharedFontSizes(fontSizes);
        PopulateFields();
        if (value["openai"] is JsonObject openAi)
        {
            UpdateOpenAiStatus(openAi["configured"]?.GetValue<bool>() == true, openAi["env_file"]?.GetValue<string>() ?? ".env.local", openAi["key_hint"]?.GetValue<string>());
            UpdateOpenAiTestResult(openAi["last_test"]);
        }
        RenderShortcuts();
    }

    private void UpdateSettingsSnapshot(JsonObject value, bool updateShortcutState = true)
    {
        _settings = new JsonObject();
        foreach (var section in new[] { "detection", "preprocess", "ocr", "calibration", "review", "dubbing", "appearance", "shortcuts" })
            _settings[section] = value[section]?.DeepClone();
        _fontSizeDefaults = value["font_size_defaults"] is JsonObject defaults ? (JsonObject)defaults.DeepClone() : CreateDefaultFontSizes();
        if (updateShortcutState)
        {
            _settingsHadRemoteShortcuts = value["shortcuts"]?["bindings"] is JsonObject bindings && bindings.Count > 0;
            _shortcutsEdited = false;
        }
        _settings = MergeDefaults(_settings);
    }

    private static JsonObject DefaultSettings() => JsonNode.Parse("""
        {"detection":{"analysis_fps":8,"change_threshold":2.4,"changed_pixel_fraction":0.006,"periodic_ocr_seconds":1.25,"stable_observations":3,"absence_observations":2},"preprocess":{"mode":"balanced","contrast":1.15,"brightness":0,"clahe":true,"threshold":"otsu","threshold_value":180,"morphology":1,"smart_upscale":true,"smart_sharpen":false,"fallback_confidence":0.78},"ocr":{"min_confidence":0.30,"detection_side_limit":1280,"strip_trailing_hud_artifacts":false},"calibration":{"model":"gpt-5.4-mini","duration_seconds":10,"sample_count":6},"review":{"show_split_preview":true,"permanent_discard":false,"confirm_dialogue_removal":true},"dubbing":{"provider":"omnivoice","base_url":"http://127.0.0.1:8015","timeout_seconds":600,"auto_start_docker":false,"master_format":"wav_24khz_mono"},"appearance":{"border_width":1,"border_color":"#26364d","font_sizes":{"title":31,"panel_title":15,"subtitle":13,"body":12,"field":11,"button":11,"description":10,"data":11,"metadata":10,"monospace":10,"icon":16},"font_profiles":[],"font_profile_id":"default"},"shortcuts":{"bindings":{},"steps":{"main":1,"fine":0.1,"fast":5}}}
        """)!.AsObject();

    private static JsonObject MergeDefaults(JsonObject current)
    {
        var defaults = DefaultSettings();
        foreach (var section in defaults)
        {
            if (current[section.Key] is not JsonObject existing || defaults[section.Key] is not JsonObject template) continue;
            foreach (var entry in template)
                existing[entry.Key] ??= entry.Value?.DeepClone();
        }
        return current;
    }

    private void PopulateFields()
    {
        _populatingFields = true;
        try
        {
        foreach (var entry in _fields)
        {
            if (entry.Value.Tag is not FieldSpec spec) continue;
            var value = GetNestedValue(_settings[spec.Section] as JsonObject, spec.Key);
            switch (entry.Value)
            {
                case TextBox text:
                    if (spec.Section == "detection" && spec.Key == "changed_pixel_fraction" && TryNumber(value?.ToString(), out var fraction))
                        text.Text = (fraction * 100).ToString("0.##", CultureInfo.CurrentCulture);
                    else
                        text.Text = value?.ToString() ?? "";
                    break;
                case CheckBox check:
                    check.IsChecked = value?.GetValue<bool>() ?? false;
                    break;
                case ComboBox combo:
                    var desired = value?.ToString();
                    combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => string.Equals(item.Tag?.ToString(), desired, StringComparison.Ordinal));
                    break;
            }
        }
        if (_settings["shortcuts"]?["steps"] is JsonObject steps)
            foreach (var pair in _stepFields)
                pair.Value.Text = steps[pair.Key]?.ToString() ?? (pair.Key switch { "fine" => "0.1", "fast" => "5", _ => "1" });
        LoadBindings(_settings["shortcuts"]?["bindings"] as JsonObject);
        }
        finally { _populatingFields = false; }
        RenderFontProfileOptions();
    }

    private void LoadBindings(JsonObject? values)
    {
        _bindings.Clear();
        foreach (var spec in ShortcutDefaults)
        {
            var item = values?[spec.Id] as JsonObject;
            _bindings[spec.Id] = item is null
                ? new ShortcutBinding(spec.Code, spec.Ctrl, spec.Alt, spec.Shift, spec.Meta)
                : new ShortcutBinding(item["code"]?.ToString() ?? spec.Code,
                    item["ctrl"]?.GetValue<bool>() ?? spec.Ctrl,
                    item["alt"]?.GetValue<bool>() ?? spec.Alt,
                    item["shift"]?.GetValue<bool>() ?? spec.Shift,
                    item["meta"]?.GetValue<bool>() ?? spec.Meta);
        }
        RenderShortcuts();
    }

    private void RenderShortcuts()
    {
        foreach (var spec in ShortcutDefaults)
            if (_shortcutButtons.TryGetValue(spec.Id, out var button))
                button.Content = _recordingShortcut == spec.Id ? "Pressione a combinação…" : _bindings.GetValueOrDefault(spec.Id)?.ToString() ?? spec.Code;
    }

    private JsonObject BuildSettingsPayload()
    {
        var payload = (JsonObject)_settings.DeepClone();
        foreach (var entry in _fields)
        {
            if (entry.Value.Tag is not FieldSpec spec) continue;
            JsonNode? value = entry.Value switch
            {
                CheckBox check => JsonValue.Create(check.IsChecked == true),
                ComboBox combo when combo.SelectedItem is ComboBoxItem selected => JsonValue.Create(selected.Tag?.ToString()),
                TextBox text when spec.Kind == FieldKind.Number => JsonValue.Create(ParseNumber(text.Text, spec)),
                TextBox text => JsonValue.Create(text.Text.Trim()),
                _ => null
            };
            if (payload[spec.Section] is JsonObject group)
                SetNestedValue(group, spec.Key, value);
        }

        if (payload["appearance"] is JsonObject appearance && appearance["font_sizes"] is JsonObject fontSizes)
            appearance["font_profile_id"] = FontProfileIdForSave(fontSizes);

        if (_settingsHadRemoteShortcuts || _shortcutsEdited)
        {
            var bindings = new JsonObject();
            foreach (var pair in _bindings)
                bindings[pair.Key] = new JsonObject { ["code"] = pair.Value.Code, ["ctrl"] = pair.Value.Ctrl, ["alt"] = pair.Value.Alt, ["shift"] = pair.Value.Shift, ["meta"] = pair.Value.Meta };
            payload["shortcuts"] = new JsonObject { ["bindings"] = bindings, ["steps"] = BuildStepSettings() };
        }
        else if (payload["shortcuts"] is JsonObject shortcutGroup)
            shortcutGroup["steps"] = BuildStepSettings();

        return payload;
    }

    private string FontProfileIdForSave(JsonObject current)
    {
        var selected = _fontProfileSelect?.SelectedValue as string ?? "__current__";
        if (selected == "__default__") return FontSizesEqual(current, _fontSizeDefaults) ? "default" : "custom";
        if (selected == "__current__") return "custom";
        var profile = GetFontProfiles().FirstOrDefault(item => item.Id == selected);
        return profile is not null && FontSizesEqual(current, profile.FontSizes) ? profile.Id : "custom";
    }

    private JsonObject BuildStepSettings() => new()
    {
        ["main"] = ParseStep("main", .01, 3600),
        ["fine"] = ParseStep("fine", .01, 60),
        ["fast"] = ParseStep("fast", .1, 3600)
    };

    private static JsonNode? GetNestedValue(JsonObject? group, string path)
    {
        JsonNode? value = group;
        foreach (var part in path.Split('.'))
            value = value is JsonObject obj ? obj[part] : null;
        return value;
    }

    private static void SetNestedValue(JsonObject group, string path, JsonNode? value)
    {
        var parts = path.Split('.');
        var parent = group;
        foreach (var part in parts[..^1])
        {
            if (parent[part] is not JsonObject child)
                parent[part] = child = new JsonObject();
            parent = child;
        }
        parent[parts[^1]] = value;
    }

    private double ParseStep(string key, double min, double max)
    {
        if (!_stepFields.TryGetValue(key, out var text) || !TryNumber(text.Text, out var value) || value < min || value > max)
            throw new InvalidOperationException($"O campo de passo {key} precisa ficar entre {min} e {max} segundos.");
        return value;
    }

    private static double ParseNumber(string text, FieldSpec spec)
    {
        if (!TryNumber(text, out var value) || value < spec.Min || value > spec.Max)
        {
            var attempted = string.IsNullOrWhiteSpace(text) ? "(vazio)" : text.Trim();
            throw new InvalidOperationException($"{spec.Label}: o valor “{attempted}” não é válido. Informe um número entre {spec.Min.ToString(CultureInfo.CurrentCulture)} e {spec.Max.ToString(CultureInfo.CurrentCulture)}.");
        }
        if (spec.Section == "detection" && spec.Key == "changed_pixel_fraction") value /= 100;
        return value;
    }

    private static string ChoiceValue(ComboBox combo)
    {
        if (combo.SelectedItem is ComboBoxItem selected)
            return selected.Tag?.ToString() ?? selected.Content?.ToString() ?? "";
        return combo.Text.Trim();
    }

    private static bool TryNumber(string? text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    public async Task SaveRemoteSettingsAsync()
    {
        using var client = CreateClient();
        var payload = BuildSettingsPayload();
        using var response = await client.PutAsJsonAsync("api/settings", new { settings = payload });
        var body = await response.Content.ReadAsStringAsync();
        EnsureSuccess(response, body);
        if (JsonNode.Parse(body) is JsonObject result) LoadFromServer(result);
        SettingsStatus.Text = "Configurações salvas no armazenamento local.";
    }

    private async Task RefreshCalibrationSessionsAsync()
    {
        if (Host?.SelectedProject is null) return;
        using var client = CreateClient();
        var projectId = Uri.EscapeDataString(Host.SelectedProject.ProjectId);
        using var response = await client.GetAsync($"api/sessions?project_id={projectId}");
        var body = await response.Content.ReadAsStringAsync();
        EnsureSuccess(response, body);
        using var document = JsonDocument.Parse(body);
        var previous = (_calibrationSession.SelectedItem as CalibrationSession)?.Id;
        _calibrationSession.Items.Clear();
        if (document.RootElement.TryGetProperty("sessions", out var sessions))
        {
            foreach (var session in sessions.EnumerateArray())
            {
                var state = session.TryGetProperty("state", out var stateValue) ? stateValue.GetString() : "";
                if (state is not ("complete" or "completed")) continue;
                var id = session.GetProperty("session_id").GetString() ?? "";
                var start = session.TryGetProperty("source_start", out var startValue) ? startValue.GetDouble() : 0;
                var duration = session.TryGetProperty("requested_duration", out var durationValue) ? durationValue.GetDouble() : 0;
                var source = session.TryGetProperty("source_uri", out var sourceValue) ? Path.GetFileName(sourceValue.GetString()) : "Sessão";
                var created = session.TryGetProperty("created_at", out var createdValue) ? createdValue.GetString() : null;
                var label = $"{source} · {start.ToString("0.##", CultureInfo.CurrentCulture)}–{(start + duration).ToString("0.##", CultureInfo.CurrentCulture)} s";
                if (!string.IsNullOrWhiteSpace(created) && DateTimeOffset.TryParse(created, out var date)) label += $" · {date.ToLocalTime():g}";
                _calibrationSession.Items.Add(new CalibrationSession(id, label, start, duration));
            }
        }
        _calibrationSession.SelectedItem = _calibrationSession.Items.OfType<CalibrationSession>().FirstOrDefault(item => item.Id == previous)
            ?? _calibrationSession.Items.OfType<CalibrationSession>().FirstOrDefault();
        if (_calibrationSession.Items.Count == 0)
            _calibrationResult.Text = "Nenhuma sessão concluída neste projeto está pronta para calibração.";
    }

    private HttpClient CreateClient()
    {
        var endpoint = Host?.ApiEndpoint;
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            throw new InvalidOperationException("Endereço local da API indisponível.");
        var client = new HttpClient { BaseAddress = new Uri(uri.ToString().TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(45) };
        if (!string.IsNullOrWhiteSpace(Host?.SelectedProject?.ProjectId))
            client.DefaultRequestHeaders.Add("X-DubSync-Project", Host.SelectedProject.ProjectId);
        return client;
    }

    private static void EnsureSuccess(HttpResponseMessage response, string body)
    {
        if (response.IsSuccessStatusCode) return;
        var detail = body;
        try { detail = JsonDocument.Parse(body).RootElement.TryGetProperty("detail", out var value) ? value.ToString() : body; }
        catch (JsonException) { }
        throw new InvalidOperationException(string.IsNullOrWhiteSpace(detail) ? $"HTTP {(int)response.StatusCode}" : detail);
    }

    private void UpdateOpenAiStatus(bool configured, string file, string? keyHint = null)
    {
        _openAiKeyPreview.Text = configured ? keyHint ?? "sk-••••••••" : "";
        _openAiKeyPreview.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        _openAiKey.Visibility = configured ? Visibility.Collapsed : Visibility.Visible;
        _editOpenAiKey.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        _saveOpenAiKey.Visibility = configured ? Visibility.Collapsed : Visibility.Visible;
        _removeOpenAiKey.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        _openAiKeyStatus.Text = configured
            ? $"Chave configurada em {file}; os demais caracteres permanecem ocultos."
            : $"Nenhuma chave encontrada. Informe o token OpenAI acima para habilitar a calibração.";
        _openAiKeyStatus.Foreground = Brush(configured ? "#37C28A" : "#91A2B8");
    }

    private void UpdateOpenAiTestResult(JsonNode? result)
    {
        if (_openAiTestResult is null) return;
        if (result is not JsonObject value || value["tested_at"] is null)
        {
            _openAiTestResult.Text = "Teste ainda não realizado.";
            _openAiTestResult.Foreground = Brush("#91A2B8");
            return;
        }
        var ok = value["ok"]?.GetValue<bool>() == true;
        var model = value["selected_model"]?.GetValue<string>() ?? "modelo selecionado";
        var message = value["message"]?.GetValue<string>() ?? "";
        var testedAtText = value["tested_at"]?.GetValue<string>() ?? "";
        var testedAt = DateTimeOffset.TryParse(testedAtText, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.GetCultureInfo("pt-BR"))
            : testedAtText;
        _openAiTestResult.Text = $"{(ok ? "✓ Teste aprovado" : "✕ Teste com erro")} · {model} · {testedAt}\n{message}";
        _openAiTestResult.Foreground = Brush(ok ? "#37C28A" : "#F07474");
    }

    private void EditOpenAiKey_Click(object sender, RoutedEventArgs e)
    {
        _openAiKeyPreview.Visibility = Visibility.Collapsed;
        _openAiKey.Visibility = Visibility.Visible;
        _editOpenAiKey.Visibility = Visibility.Collapsed;
        _saveOpenAiKey.Visibility = Visibility.Visible;
        _openAiKey.Clear();
        _openAiKey.Focus();
    }

    private async void SaveOpenAiKey_Click(object sender, RoutedEventArgs e)
    {
        var key = _openAiKey.Password;
        if (string.IsNullOrWhiteSpace(key))
        {
            SettingsStatus.Text = "Informe uma chave OpenAI iniciada por sk-.";
            return;
        }
        try
        {
            using var client = CreateClient();
            using var response = await client.PutAsJsonAsync("api/settings/openai/key", new { key });
            var body = await response.Content.ReadAsStringAsync();
            EnsureSuccess(response, body);
            var result = JsonNode.Parse(body)?.AsObject();
            var openai = result?["openai"]?.AsObject();
            UpdateOpenAiStatus(openai?["configured"]?.GetValue<bool>() == true, openai?["env_file"]?.GetValue<string>() ?? ".env.local", openai?["key_hint"]?.GetValue<string>());
            SettingsStatus.Text = "Chave salva localmente; o campo exibe o início e o final, com o restante mascarado.";
        }
        catch (Exception exception)
        {
            SettingsStatus.Text = $"Não foi possível salvar a chave: {exception.Message}";
        }
    }

    private async void RemoveOpenAiKey_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("Remover a chave OpenAI do arquivo local do DubSync?", "Remover chave",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            using var client = CreateClient();
            using var response = await client.PutAsJsonAsync("api/settings/openai/key", new { key = (string?)null });
            var body = await response.Content.ReadAsStringAsync();
            EnsureSuccess(response, body);
            UpdateOpenAiStatus(false, ".env.local");
            _openAiKey.Clear();
            SettingsStatus.Text = "Chave removida do arquivo local.";
        }
        catch (Exception exception) { SettingsStatus.Text = $"Não foi possível remover a chave: {exception.Message}"; }
    }

    private async void TestOpenAi_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var client = CreateClient();
            var selectedModel = _fields.TryGetValue(FieldId("calibration", "model"), out var field) && field is ComboBox combo
                ? ChoiceValue(combo)
                : _settings["calibration"]?["model"]?.ToString();
            using var response = await client.PostAsJsonAsync("api/settings/openai/test", new { model = selectedModel });
            var body = await response.Content.ReadAsStringAsync();
            EnsureSuccess(response, body);
            using var document = JsonDocument.Parse(body);
            UpdateOpenAiTestResult(JsonNode.Parse(body));
            SettingsStatus.Text = document.RootElement.TryGetProperty("ok", out var passed) && passed.GetBoolean()
                ? "Resultado do teste salvo com data e hora."
                : "Teste concluído com falha; resultado salvo com data e hora.";
        }
        catch (Exception exception)
        {
            _openAiTestResult.Text = $"✕ Não foi possível salvar o resultado do teste · {DateTime.Now:dd/MM/yyyy HH:mm:ss}\n{exception.Message}";
            _openAiTestResult.Foreground = Brush("#F07474");
            SettingsStatus.Text = $"Falha no teste da API: {exception.Message}";
        }
    }

    private async void RefreshCalibrationSessions_Click(object sender, RoutedEventArgs e)
    {
        try { await RefreshCalibrationSessionsAsync(); SettingsStatus.Text = "Lista de sessões atualizada."; }
        catch (Exception exception) { SettingsStatus.Text = $"Não foi possível carregar as sessões: {exception.Message}"; }
    }

    private async void RunCalibration_Click(object sender, RoutedEventArgs e)
    {
        if (_calibrationSession.SelectedItem is not CalibrationSession session)
        {
            _calibrationResult.Text = "Selecione uma sessão concluída do projeto.";
            return;
        }
        if (_calibrationConsent.IsChecked != true)
        {
            _calibrationResult.Text = "Marque a permissão antes de enviar imagens para calibração.";
            return;
        }
        if (!TryNumber(_calibrationStart.Text, out var start))
        {
            _calibrationResult.Text = "Informe um tempo inicial válido em segundos.";
            return;
        }
        _runCalibration.IsEnabled = false;
        _applyCalibration.IsEnabled = false;
        SetCalibrationProgress(0, "Salvando as configurações e preparando o trecho selecionado…");
        try
        {
            await SaveRemoteSettingsAsync();
            using var client = CreateClient();
            var payload = new JsonObject
            {
                ["session_id"] = session.Id,
                ["consent_to_send_frames"] = true,
                ["start_time"] = start,
                ["duration_seconds"] = int.Parse(_fields[FieldId("calibration", "duration_seconds")] is TextBox duration ? duration.Text : "10", CultureInfo.InvariantCulture),
                ["sample_count"] = int.Parse(_fields[FieldId("calibration", "sample_count")] is TextBox count ? count.Text : "6", CultureInfo.InvariantCulture)
            };
            using var response = await client.PostAsJsonAsync("api/settings/calibrate", payload);
            var body = await response.Content.ReadAsStringAsync();
            EnsureSuccess(response, body);
            var started = JsonNode.Parse(body)?.AsObject();
            var jobId = started?["job_id"]?.ToString();
            if (string.IsNullOrWhiteSpace(jobId))
                throw new InvalidOperationException("O serviço não retornou o identificador da calibração.");

            JsonObject? status = null;
            while (true)
            {
                await Task.Delay(450);
                using var statusResponse = await client.GetAsync($"api/settings/calibrate/{Uri.EscapeDataString(jobId)}");
                var statusBody = await statusResponse.Content.ReadAsStringAsync();
                EnsureSuccess(statusResponse, statusBody);
                status = JsonNode.Parse(statusBody)?.AsObject();
                var state = status?["status"]?.ToString();
                var percent = int.TryParse(status?["progress_percent"]?.ToString(), out var parsed) ? parsed : 0;
                var stage = status?["stage"]?.ToString() ?? "Analisando…";
                SetCalibrationProgress(percent, stage, state == "failed");
                if (state == "completed") break;
                if (state == "failed")
                    throw new InvalidOperationException(status?["error"]?.ToString() ?? stage);
            }
            _calibrationDraft = status?["result"]?.AsObject();
            if (_calibrationDraft is null)
                throw new InvalidOperationException("A calibração terminou sem retornar uma sugestão.");
            var sampleCount = _calibrationDraft?["sample_count"]?.ToString() ?? "—";
            var durationText = _calibrationDraft?["duration_seconds"]?.ToString() ?? "—";
            var model = _calibrationDraft?["model"]?.ToString() ?? "modelo";
            var notes = _calibrationDraft?["notes"]?.ToString();
            var current = _calibrationDraft?["similarity"]?["current"]?.ToString() ?? "—";
            var suggested = _calibrationDraft?["similarity"]?["suggested"]?.ToString() ?? "—";
            var estimate = _calibrationDraft?["estimated_agreement_percent"]?.ToString() ?? "—";
            var reviewed = _calibrationDraft?["reviewed_accuracy"];
            var reviewedTotal = int.TryParse(reviewed?["total"]?.ToString(), out var totalReviewed) ? totalReviewed : 0;
            var accuracyText = reviewedTotal > 0
                ? $"Acerto exato da IA em falas aceitas/corrigidas: {reviewed?["exact_percent"]}% ({reviewed?["correct"]}/{reviewedTotal}; comparação normalizada, sem pontuação); similaridade média {reviewed?["similarity_percent"]}%."
                : $"Não há falas revisadas neste trecho para medir o acerto da IA. Aderência estimada do OCR: {estimate}% · atual {current}% · com a sugestão {suggested}%. Essa comparação não substitui uma validação humana.";
            SetCalibrationProgress(100, "Calibração concluída. Confira a concordância e a sugestão.");
            _calibrationResult.Text = $"Calibração concluída · {sampleCount} imagens · {durationText}s · {model}" +
                $"\n{accuracyText}" +
                (string.IsNullOrWhiteSpace(notes) ? "" : $"\n{notes}");
            _applyCalibration.IsEnabled = _calibrationDraft?["suggested_settings"] is JsonObject;
        }
        catch (Exception exception)
        {
            _calibrationDraft = null; _applyCalibration.IsEnabled = false;
            SetCalibrationProgress(0, $"Falha: {exception.Message}", error: true);
            _calibrationResult.Text = $"Falha na calibração: {exception.Message}";
        }
        finally { _runCalibration.IsEnabled = true; }
    }

    private void SetCalibrationProgress(int percent, string stage, bool error = false)
    {
        if (_calibrationProgressPanel is null) return;
        _calibrationProgressPanel.Visibility = Visibility.Visible;
        _calibrationProgressBar.Value = Math.Clamp(percent, 0, 100);
        _calibrationProgressBar.Foreground = Brush(error ? "#DC414C" : percent >= 100 ? "#23C58A" : "#2684E8");
        _calibrationProgressLabel.Foreground = Brush(error ? "#FF929D" : "#D7E2EF");
        _calibrationProgressLabel.Text = $"{Math.Clamp(percent, 0, 100)}% · {stage}";
    }

    private async void ApplyCalibration_Click(object sender, RoutedEventArgs e)
    {
        if (_calibrationDraft?["suggested_settings"] is not JsonObject suggested || _calibrationSession.SelectedItem is not CalibrationSession session) return;
        try
        {
            using var client = CreateClient();
            var payload = new JsonObject
            {
                ["session_id"] = session.Id,
                ["settings"] = suggested.DeepClone(),
                ["region"] = _calibrationDraft["suggested_region"]?.DeepClone()
            };
            using var response = await client.PostAsJsonAsync("api/settings/calibration/apply", payload);
            var body = await response.Content.ReadAsStringAsync();
            EnsureSuccess(response, body);
            var result = JsonNode.Parse(body)?.AsObject();
            if (result?["settings"] is JsonObject saved) LoadFromServer(saved);
            _calibrationResult.Text = "Sugestão salva. A ROI e os parâmetros foram atualizados para a próxima análise.";
            _applyCalibration.IsEnabled = false;
        }
        catch (Exception exception) { _calibrationResult.Text = $"Não foi possível aplicar a sugestão: {exception.Message}"; }
    }

    private void ShortcutRecord_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string action) return;
        _recordingShortcut = action;
        RenderShortcuts();
        button.Focus();
        SettingsStatus.Text = "Pressione a combinação desejada. Esc cancela a gravação.";
    }

    private void SettingsView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_recordingShortcut is null) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            _recordingShortcut = null;
            RenderShortcuts();
            SettingsStatus.Text = "Gravação do atalho cancelada.";
            e.Handled = true;
            return;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            e.Handled = true;
            return;
        }
        var code = KeyToCode(key);
        if (code is null)
        {
            SettingsStatus.Text = "Essa tecla não pode ser usada como atalho.";
            e.Handled = true;
            return;
        }
        var modifiers = Keyboard.Modifiers;
        var binding = new ShortcutBinding(code, modifiers.HasFlag(ModifierKeys.Control), modifiers.HasFlag(ModifierKeys.Alt),
            modifiers.HasFlag(ModifierKeys.Shift), modifiers.HasFlag(ModifierKeys.Windows));
        var conflict = _bindings.FirstOrDefault(pair => pair.Key != _recordingShortcut && pair.Value == binding);
        if (!string.IsNullOrEmpty(conflict.Key))
        {
            var label = ShortcutDefaults.FirstOrDefault(spec => spec.Id == conflict.Key)?.Label ?? "outro comando";
            SettingsStatus.Text = $"Essa combinação já está atribuída a {label}.";
            e.Handled = true;
            return;
        }
        _bindings[_recordingShortcut] = binding;
        _recordingShortcut = null;
        _settingsHadRemoteShortcuts = true;
        var group = _settings["shortcuts"] as JsonObject ?? new JsonObject();
        _settings["shortcuts"] = group;
        var bindings = new JsonObject();
        foreach (var pair in _bindings)
            bindings[pair.Key] = new JsonObject { ["code"] = pair.Value.Code, ["ctrl"] = pair.Value.Ctrl, ["alt"] = pair.Value.Alt, ["shift"] = pair.Value.Shift, ["meta"] = pair.Value.Meta };
        group["bindings"] = bindings;
        group["steps"] = BuildStepSettings();
        RenderShortcuts();
        SettingsStatus.Text = "Atalho alterado. Salve configurações para aplicá-lo ao modelo web.";
        e.Handled = true;
    }

    private static string? KeyToCode(Key key)
    {
        if (key is >= Key.A and <= Key.Z) return "Key" + key;
        if (key is >= Key.D0 and <= Key.D9) return "Digit" + ((int)key - (int)Key.D0);
        if (key is >= Key.NumPad0 and <= Key.NumPad9) return "Numpad" + ((int)key - (int)Key.NumPad0);
        return key switch
        {
            Key.Space => "Space", Key.Left => "ArrowLeft", Key.Right => "ArrowRight", Key.Up => "ArrowUp", Key.Down => "ArrowDown",
            Key.OemPlus => "Equal", Key.Add => "NumpadAdd", Key.OemMinus => "Minus", Key.Subtract => "NumpadSubtract",
            Key.OemSemicolon => "Semicolon", Key.OemOpenBrackets => "BracketLeft", Key.OemCloseBrackets => "BracketRight",
            Key.Delete => "Delete", Key.Enter => "Enter", Key.Tab => "Tab", Key.Back => "Backspace",
            Key.Home => "Home", Key.End => "End", Key.PageUp => "PageUp", Key.PageDown => "PageDown",
            _ => null
        };
    }

    private void Save_Click(object sender, RoutedEventArgs e) => SaveRequested?.Invoke(this, EventArgs.Empty);
    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private static FieldSpec Number(string section, string key, string label, string help, int min, int max) => new(section, key, label, help, FieldKind.Number, min, max);
}
