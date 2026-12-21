using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using AvalonDock.Core;
using AvalonDock.Layout;
using AvalonDock.Serializer.Json;
using AvalonDock.Themes.Arc.Themes;
using DubSync.Desktop.Models;
using DubSync.Desktop.Services;
using DubSync.Desktop.Views;

namespace DubSync.Desktop;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly DesktopPreferencesStore _preferencesStore = new();
    private readonly DesktopPreferences _preferences;
    private readonly CaptureMonitorState _captureMonitorState = new();
    private readonly List<DubSyncApiClient> _retiredApiClients = [];
    private readonly DispatcherTimer _omnivoiceHeaderTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly HttpClient _omnivoiceMonitorClient = new() { Timeout = TimeSpan.FromSeconds(2) };
    private SettingsView? _settingsView;
    private DubSyncApiClient _api;
    private JsonLayoutSerializer _layoutSerializer = null!;
    private string _defaultLayoutJson = "";
    private ProjectSummary? _selectedProject;
    private ProjectVideoProgressResponse? _selectedProjectVideoProgress;
    private int _projectProgressRequestVersion;
    private string _connectionStatus = "Conectando…";
    private string _healthSummary = "Aguardando serviço local";
    private string _apiPortInput;
    private string _uiScaleSelection;
    private string _displayDpiSummary = "Monitor atual: DPI do Windows";
    private bool _projectsLoaded;
    private bool _restoreMaximized;
    private bool _dpiScaleRefreshPending;
    private bool _omnivoiceHeaderRefreshInFlight;
    private int _omnivoiceHeaderRequestVersion;
    private string _omnivoiceHeaderStatus = "OmniVoice · consultando";
    private string _omnivoiceHeaderProcessing = "Proc: aguardando métricas";
    private string _omnivoiceHeaderQueue = "Fila: consultando";
    private string _omnivoiceHeaderTooltip = "Consultando OmniVoice, processamento e fila do projeto.";
    private bool _omnivoiceHeaderOnline;
    private bool _omnivoiceHeaderStarting;
    private bool _omnivoiceHeaderPaused;
    private bool _omnivoiceControlBusy;
    private bool _omnivoiceIsProcessing;

    private sealed record SavedWorkspaceMenuAction(string Name, bool Delete);

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<ProjectSummary> Projects { get; } = [];

    public ProjectSummary? SelectedProject
    {
        get => _selectedProject;
        set
        {
            if (!SetField(ref _selectedProject, value)) return;
            _preferences.ActiveProjectId = value?.ProjectId;
            _api?.SetProjectScope(value?.ProjectId);
            _captureMonitorState.SetProject(value?.ProjectId, value?.Name);
            _ = RefreshSelectedProjectVideoProgressAsync();
            if (IsLoaded) _ = RefreshOmniVoiceHeaderAsync();
            RaiseMany(nameof(SelectedProjectLabel));
            SavePreferencesQuietly();
        }
    }

    public string SelectedProjectLabel => SelectedProject?.Name ?? "Nenhum projeto";
    public ProjectVideoProgressResponse? SelectedProjectVideoProgress
    {
        get => _selectedProjectVideoProgress;
        private set => SetField(ref _selectedProjectVideoProgress, value);
    }
    public string ApiPortInput { get => _apiPortInput; set => SetField(ref _apiPortInput, value); }
    public string UiScaleSelection { get => _uiScaleSelection; set => SetField(ref _uiScaleSelection, value); }
    public string DisplayDpiSummary { get => _displayDpiSummary; private set => SetField(ref _displayDpiSummary, value); }
    public string ConnectionStatus { get => _connectionStatus; private set => SetField(ref _connectionStatus, value); }
    public string HealthSummary { get => _healthSummary; private set => SetField(ref _healthSummary, value); }
    public string OmniVoiceHeaderStatus { get => _omnivoiceHeaderStatus; private set => SetField(ref _omnivoiceHeaderStatus, value); }
    public string OmniVoiceHeaderProcessing { get => _omnivoiceHeaderProcessing; private set => SetField(ref _omnivoiceHeaderProcessing, value); }
    public string OmniVoiceHeaderQueue { get => _omnivoiceHeaderQueue; private set => SetField(ref _omnivoiceHeaderQueue, value); }
    public string OmniVoiceHeaderTooltip { get => _omnivoiceHeaderTooltip; private set => SetField(ref _omnivoiceHeaderTooltip, value); }
    public bool OmniVoiceIsProcessing { get => _omnivoiceIsProcessing; private set => SetField(ref _omnivoiceIsProcessing, value); }
    public string OmniVoiceControlLabel => _omnivoiceHeaderPaused ? "▶ Retomar" : "■ Stop";
    public bool OmniVoiceControlEnabled => !_omnivoiceControlBusy && !string.IsNullOrWhiteSpace(SelectedProject?.ProjectId);
    public Brush OmniVoiceHeaderAccentBrush => _omnivoiceHeaderOnline
        ? (Brush)FindResource("GreenBrush")
        : _omnivoiceHeaderStarting ? (Brush)FindResource("AmberBrush") : new SolidColorBrush(Color.FromRgb(0xF0, 0x6A, 0x75));
    public Brush OmniVoiceHeaderCardBrush => _omnivoiceHeaderOnline
        ? new SolidColorBrush(Color.FromRgb(0x10, 0x2A, 0x28))
        : _omnivoiceHeaderStarting ? new SolidColorBrush(Color.FromRgb(0x2B, 0x25, 0x18))
        : new SolidColorBrush(Color.FromRgb(0x2A, 0x1B, 0x23));
    public string ApiEndpoint => _api.Endpoint;
    public Brush ConnectionDotBrush => ConnectionStatus == "Conectado" ? (Brush)FindResource("GreenBrush") : (Brush)FindResource("AmberBrush");
    public Visibility ProjectsVisibility => Projects.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ProjectsEmptyVisibility => Projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string EmptyProjectsTitle => _projectsLoaded ? "Seu primeiro projeto começa aqui" : "Conecte-se ao DubSync";
    public string EmptyProjectsDescription => _projectsLoaded
        ? "Crie um espaço para organizar o jogo, suas falas, personagens e vozes."
        : "Inicie o serviço local do DubSync ou ajuste a porta em Configurações e tente novamente.";

    public MainWindow()
    {
        _preferences = _preferencesStore.Load();
        _apiPortInput = _preferences.ApiPort.ToString();
        _uiScaleSelection = _preferences.UiScale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        _api = new DubSyncApiClient(_preferences.ApiPort);
        InitializeComponent();
        _omnivoiceHeaderTimer.Tick += OmniVoiceHeaderTimer_Tick;
        DockPaneTabPlacement.PlaceTabsAbove(DockManager);
        ApplyDockThemePalette();
        DataContext = this;
        SourceInitialized += Window_SourceInitialized;
        RestoreWindowBounds();
        InitializeLayoutPersistence();
        DockManager.PreviewMouseLeftButtonDown += DockManager_ToggleAutoHideFlyout;
        LoadDockContent(DockManager.Layout);
        _defaultLayoutJson = SerializeLayoutToString();
        ApplyUiScale();
        MarkNavigation(_preferences.ActivePage);
    }

    private void ApplyDockThemePalette()
    {
        // ArcDarkTheme applies its caption brushes after the XAML resource dictionary is
        // loaded. Re-apply the DubSync palette afterward so dock chrome stays consistent.
        var palette = new Dictionary<object, object>
        {
            [ResourceKeys.Background] = FindResource("CanvasBrush"),
            [ResourceKeys.PanelBorderBrush] = FindResource("BorderBrushSoft"),
            [ResourceKeys.TabBackground] = FindResource("SurfaceBrush"),
            [ResourceKeys.DocumentWellTabSelectedActiveBackground] = FindResource("RaisedBrush"),
            [ResourceKeys.DocumentWellTabSelectedActiveText] = FindResource("TextBrush"),
            [ResourceKeys.DocumentWellTabSelectedInactiveBackground] = FindResource("SurfaceBrush"),
            [ResourceKeys.DocumentWellTabSelectedInactiveText] = FindResource("MutedBrush"),
            [ResourceKeys.DocumentWellTabUnselectedBackground] = FindResource("SurfaceBrush"),
            [ResourceKeys.DocumentWellTabUnselectedText] = FindResource("MutedBrush"),
            [ResourceKeys.DocumentWellTabUnselectedHoveredBackground] = new SolidColorBrush(Color.FromRgb(0x1D, 0x2D, 0x43)),
            [ResourceKeys.DocumentWellTabUnselectedHoveredText] = FindResource("TextBrush"),
            [ResourceKeys.ToolWindowCaptionActiveBackground] = FindResource("RaisedBrush"),
            [ResourceKeys.ToolWindowCaptionActiveGrip] = FindResource("BorderBrushSoft"),
            [ResourceKeys.ToolWindowCaptionActiveText] = FindResource("TextBrush"),
            [ResourceKeys.ToolWindowCaptionInactiveBackground] = FindResource("SurfaceBrush"),
            [ResourceKeys.ToolWindowCaptionInactiveGrip] = FindResource("BorderBrushSoft"),
            [ResourceKeys.ToolWindowCaptionInactiveText] = FindResource("MutedBrush"),
            [ResourceKeys.ToolWindowTabSelectedActiveBackground] = FindResource("RaisedBrush"),
            [ResourceKeys.ToolWindowTabSelectedActiveText] = FindResource("TextBrush"),
            [ResourceKeys.ToolWindowTabSelectedInactiveBackground] = FindResource("SurfaceBrush"),
            [ResourceKeys.ToolWindowTabSelectedInactiveText] = FindResource("MutedBrush"),
            [ResourceKeys.ToolWindowTabUnselectedBackground] = FindResource("SurfaceBrush"),
            [ResourceKeys.ToolWindowTabUnselectedText] = FindResource("MutedBrush"),
            [ResourceKeys.ToolWindowTabUnselectedHoveredBackground] = new SolidColorBrush(Color.FromRgb(0x1D, 0x2D, 0x43)),
            [ResourceKeys.ToolWindowTabUnselectedHoveredText] = FindResource("TextBrush"),
            [ResourceKeys.FloatingDocumentWindowBackground] = FindResource("CanvasBrush"),
            [ResourceKeys.FloatingToolWindowBackground] = FindResource("SurfaceBrush")
        };

        foreach (var entry in palette)
            DockManager.Resources[entry.Key] = entry.Value;
    }

    private void InitializeLayoutPersistence()
    {
        _layoutSerializer = new JsonLayoutSerializer(DockManager);
        _layoutSerializer.LayoutSerializationCallback += (_, args) =>
        {
            args.Content = CreateDockContent(args.Model.ContentId);
        };
    }

    private void LoadDockContent(ILayoutElement root)
    {
        foreach (var content in root.Descendents().OfType<LayoutContent>().ToArray())
            content.Content = CreateDockContent(content.ContentId);
    }

    private object CreateDockContent(string? contentId)
    {
        switch (contentId)
        {
            case "workspace":
                return CreateWorkspaceView(_preferences.ActivePage);
            case "project-explorer":
                var explorer = new ProjectExplorerView { DataContext = this };
                explorer.RefreshRequested += async (_, _) => await RefreshProjectsAsync();
                return explorer;
            case "project-properties":
                return new ProjectPropertiesView { DataContext = this };
            case "diagnostics":
                var diagnostics = new DiagnosticsView { DataContext = this };
                diagnostics.RefreshRequested += async (_, _) => await RefreshProjectsAsync();
                return diagnostics;
            case "capture-monitor":
                return new CaptureMonitorView(_api, _captureMonitorState);
            case "capture-events":
                var events = new RuntimeEventListPanel();
                events.ConfigurePolling(_api, _captureMonitorState);
                return events;
            default:
                return new WorkspaceStatusView("Painel", "Painel ainda não disponível", "Este painel foi salvo no layout, mas não pertence à configuração atual.", "Use Layouts → Restaurar layout padrão para voltar aos painéis do DubSync Desktop.");
        }
    }

    private UserControl CreateWorkspaceView(string page)
    {
        if (page == "projects")
        {
            var hub = new ProjectHubView { DataContext = this };
            hub.RefreshRequested += async (_, _) => await RefreshProjectsAsync();
            hub.OpenProjectRequested += async (_, project) => await OpenProjectAsync(project);
            hub.NewProjectRequested += async (_, _) => await CreateProjectAsync();
            hub.ProjectMenuActionRequested += async (_, action) => await HandleProjectMenuActionAsync(action);
            return hub;
        }

        if (page == "settings")
        {
            var settings = new SettingsView { DataContext = this };
            _settingsView = settings;
            settings.SaveRequested += async (_, _) => await SaveSettingsAsync();
            settings.CloseRequested += (_, _) => SetWorkspace("projects");
            return settings;
        }

        if (page == "capture")
        {
            if (SelectedProject is null)
                return new WorkspaceStatusView("Captura", "Abra ou crie um projeto primeiro", "A captura precisa de um projeto ativo para separar sessões e evidências.", "Selecione um projeto no navegador à esquerda e volte a Captura.");
            var capture = new CaptureView(_api, SelectedProject, _preferences.ActiveCaptureMode, mode =>
            {
                _preferences.ActiveCaptureMode = mode;
                SavePreferencesQuietly();
            }, _captureMonitorState);
            if (_preferences.ResetCaptureLayoutOnNextOpen)
            {
                capture.ResetVideoDockLayout();
                _preferences.ResetCaptureLayoutOnNextOpen = false;
                SavePreferencesQuietly();
            }
            return capture;
        }

        if (page == "review")
        {
            if (SelectedProject is null)
                return new WorkspaceStatusView("Revisão · Fase 1", "Abra ou crie um projeto primeiro", "A revisão precisa de um projeto ativo para mostrar suas ocorrências.", "Selecione um projeto no navegador à esquerda e volte a Revisão.");
            return new ReviewView(_api, SelectedProject);
        }

        if (page == "dubbing" && SelectedProject is { } dubbingProject)
            return new DubbingView(_api, dubbingProject);

        if (page == "integration" && SelectedProject is { } integrationProject)
            return new DubbingView(_api, integrationProject, "integration", "Integração");

        if (page == "project-active" && SelectedProject is { } project)
        {
            return new WorkspaceStatusView("Projeto ativo", project.Name,
                $"{project.GameTitle} · {project.Summary.Dialogues} falas · {project.Summary.Characters} personagens",
                "O projeto está conectado ao banco atual. Use Captura para analisar um arquivo ou YouTube, iniciar a Captura Real e revisar as ocorrências preservadas.");
        }

        var pageInfo = page switch
        {
            "capture" => ("CAPTURA", "Captura por vídeo e Captura Real", "Selecione um projeto para analisar vídeo local, YouTube ou o jogo em tempo real.", "A Captura nativa usa a API atual e grava sessões, diálogos e evidências no projeto selecionado."),
            "review" => ("FASE 1 · REVISÃO", "Revisão de falas", "Selecione um projeto para revisar suas ocorrências.", "As correções usam as mesmas ocorrências e o mesmo banco do fluxo existente."),
            "dubbing" => ("DUBLAGEM", "Selecione um projeto", "Abra um projeto para ver personagens, perfis vocais, takes e produção de áudio.", "A Dublagem usa o serviço local e o mesmo projeto escolhido no Desktop."),
            "integration" => ("INTEGRAÇÃO", "Selecione um projeto", "Abra um projeto para configurar o jogo, o plugin e o pacote com as falas dubladas.", "A integração vem depois da dublagem: só falas com take aprovado vão para o jogo."),
            "gameplay" => ("FASE FUTURA", "Hora da Jogatina", "O modo de acompanhamento ao jogar será desenvolvido após a Captura Real.", "A captura será seletiva por janela e ROI, com OCR condicionado a mudanças para reduzir o impacto no FPS."),
            _ => ("WORKSPACE", "DubSync Desktop", "Escolha uma área no menu superior.", "Os painéis podem ser reposicionados e o layout fica salvo no perfil do Windows.")
        };
        return new WorkspaceStatusView(pageInfo.Item1, pageInfo.Item2, pageInfo.Item3, pageInfo.Item4);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // Let WPF paint the loading card before layout restoration and API work begin.
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        try
        {
            StartupDetail.Text = "Restaurando o espaço de trabalho…";
            MigrateMyLayoutIntoSavedWorkspaces();
            if (File.Exists(_preferencesStore.LayoutPath))
            {
                try
                {
                    using var stream = File.OpenRead(_preferencesStore.LayoutPath);
                    _layoutSerializer.Deserialize(stream);
                }
                catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException)
                {
                    HealthSummary = "Layout inválido; usando a configuração padrão";
                    LoadDockContent(DockManager.Layout);
                }
            }
            StartupDetail.Text = "Conectando ao serviço local e carregando projetos…";
            await RefreshProjectsAsync();
            StartupDetail.Text = "Aplicando suas preferências…";
            await SyncSharedTypographyAsync();
            StartupDetail.Text = "Abrindo a área selecionada…";
            SetWorkspace(_preferences.ActivePage);
            StartupOverlay.Visibility = Visibility.Collapsed;
            await RefreshOmniVoiceHeaderAsync();
            _omnivoiceHeaderTimer.Start();
        }
        catch (Exception exception)
        {
            SetDisconnected(exception.Message);
        }
        finally
        {
            StartupOverlay.Visibility = Visibility.Collapsed;
        }
    }

    private async void OmniVoiceHeaderTimer_Tick(object? sender, EventArgs e) =>
        await RefreshOmniVoiceHeaderAsync();

    private async Task RefreshOmniVoiceHeaderAsync()
    {
        if (_omnivoiceHeaderRefreshInFlight || ConnectionStatus != "Conectado") return;
        _omnivoiceHeaderRefreshInFlight = true;
        var requestVersion = Interlocked.Increment(ref _omnivoiceHeaderRequestVersion);
        var projectId = SelectedProject?.ProjectId;
        try
        {
            var providerTask = _api.GetJsonAsync("api/dubbing/provider");
            Task<JsonElement>? queueTask = string.IsNullOrWhiteSpace(projectId)
                ? null : _api.GetJsonAsync("api/dubbing/queue");
            var provider = await providerTask;
            JsonElement? queue = null;
            if (queueTask is not null)
            {
                try { queue = await queueTask; }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
                {
                    // Provider status remains useful even if this project has no queue snapshot yet.
                }
            }

            if (requestVersion != _omnivoiceHeaderRequestVersion) return;
            var apiOnline = GetJsonBoolean(provider, "api_online");
            var modelLoaded = GetJsonBoolean(provider, "model_loaded");
            var starting = GetJsonBoolean(provider, "build_running") || (apiOnline && !modelLoaded);
            _omnivoiceHeaderOnline = apiOnline && modelLoaded;
            _omnivoiceHeaderStarting = starting && !_omnivoiceHeaderOnline;
            OmniVoiceHeaderStatus = _omnivoiceHeaderOnline ? "OmniVoice · pronto"
                : _omnivoiceHeaderStarting ? "OmniVoice · iniciando"
                : "OmniVoice · offline";

            var processing = "Proc: métricas indisponíveis";
            var monitoringError = "";
            var baseUrl = GetJsonString(provider, "base_url");
            if (apiOnline && Uri.TryCreate(baseUrl, UriKind.Absolute, out var providerUri))
            {
                try
                {
                    var monitorUri = new Uri(providerUri, "/v1/monitoring");
                    var runtime = await _omnivoiceMonitorClient.GetFromJsonAsync<JsonElement>(monitorUri);
                    if (runtime.ValueKind == JsonValueKind.Object && runtime.TryGetProperty("current", out var current))
                    {
                        var cpu = GetJsonNumber(current, "cpu_percent");
                        var used = GetJsonNumber(current, "memory_used_bytes");
                        var limit = GetJsonNumber(current, "memory_limit_bytes");
                        processing = $"Proc: CPU {cpu:0}% · RAM {FormatBytes(used)}/{FormatBytes(limit)}";
                    }
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or UriFormatException)
                {
                    monitoringError = exception.Message;
                }
            }
            OmniVoiceHeaderProcessing = processing;

            var queued = queue is { } queueValue ? GetJsonNumber(GetJsonProperty(queueValue, "counts"), "queued") : 0;
            var generating = queue is { } queueValue2 ? GetJsonNumber(GetJsonProperty(queueValue2, "counts"), "generating") : 0;
            var errors = queue is { } queueValue3 ? GetJsonNumber(GetJsonProperty(queueValue3, "counts"), "error") : 0;
            if (queue is { } queueValue4) _omnivoiceHeaderPaused = GetJsonBoolean(queueValue4, "paused") || (!apiOnline && !starting && queued > 0);
            OmniVoiceIsProcessing = generating > 0 && !_omnivoiceHeaderPaused;
            if (OmniVoiceIsProcessing) OmniVoiceHeaderStatus = "OmniVoice · processando";
            RaiseMany(nameof(OmniVoiceControlLabel), nameof(OmniVoiceControlEnabled));
            OmniVoiceHeaderQueue = string.IsNullOrWhiteSpace(projectId)
                ? "Fila: abra um projeto"
                : queue is null ? "Fila: indisponível"
                : $"Fila: {queued} aguardando · {generating} gerando · {errors} erros";

            var message = GetJsonString(provider, "message");
            if (string.IsNullOrWhiteSpace(message)) message = GetJsonString(provider, "error");
            var model = GetJsonString(provider, "model_name");
            var device = GetJsonString(provider, "device");
            OmniVoiceHeaderTooltip = string.Join(Environment.NewLine, new[]
            {
                _omnivoiceHeaderStatus,
                string.IsNullOrWhiteSpace(model) ? null : $"Modelo: {model}",
                string.IsNullOrWhiteSpace(device) ? null : $"Dispositivo: {device}",
                processing,
                OmniVoiceHeaderQueue,
                string.IsNullOrWhiteSpace(message) ? null : message,
                string.IsNullOrWhiteSpace(monitoringError) ? null : $"Métricas: {monitoringError}"
            }.Where(line => !string.IsNullOrWhiteSpace(line))!);
            RaiseMany(nameof(OmniVoiceHeaderAccentBrush), nameof(OmniVoiceHeaderCardBrush));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            if (requestVersion != _omnivoiceHeaderRequestVersion) return;
            _omnivoiceHeaderOnline = false;
            _omnivoiceHeaderStarting = false;
            OmniVoiceHeaderStatus = "OmniVoice · indisponível";
            OmniVoiceHeaderProcessing = "Proc: sem conexão";
            OmniVoiceHeaderQueue = string.IsNullOrWhiteSpace(projectId) ? "Fila: abra um projeto" : "Fila: não consultada";
            OmniVoiceHeaderTooltip = $"Não foi possível atualizar o monitor do OmniVoice: {exception.Message}";
            RaiseMany(nameof(OmniVoiceHeaderAccentBrush), nameof(OmniVoiceHeaderCardBrush));
        }
        finally
        {
            _omnivoiceHeaderRefreshInFlight = false;
        }
    }

    private async void OmniVoiceControl_Click(object sender, RoutedEventArgs e)
    {
        if (_omnivoiceControlBusy) return;
        _omnivoiceControlBusy = true;
        RaiseMany(nameof(OmniVoiceControlEnabled));
        try
        {
            await _api.PostAsync(_omnivoiceHeaderPaused ? "api/dubbing/queue/resume-provider" : "api/dubbing/queue/stop-provider", new { });
            _omnivoiceHeaderPaused = !_omnivoiceHeaderPaused;
            RaiseMany(nameof(OmniVoiceControlLabel));
            await RefreshOmniVoiceHeaderAsync();
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "OmniVoice", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _omnivoiceControlBusy = false;
            RaiseMany(nameof(OmniVoiceControlEnabled));
        }
    }

    private static JsonElement GetJsonProperty(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) ? value : default;

    private static bool GetJsonBoolean(JsonElement element, string property) =>
        GetJsonProperty(element, property).ValueKind == JsonValueKind.True;

    private static string GetJsonString(JsonElement element, string property)
    {
        var value = GetJsonProperty(element, property);
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    }

    private static double GetJsonNumber(JsonElement element, string property)
    {
        var value = GetJsonProperty(element, property);
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : 0;
    }

    private static string FormatBytes(double bytes) => bytes <= 0 ? "—" : bytes >= 1024d * 1024 * 1024
        ? $"{bytes / (1024d * 1024 * 1024):0.0} GB"
        : $"{bytes / (1024d * 1024):0} MB";

    private async Task RefreshProjectsAsync()
    {
        try
        {
            var health = await _api.GetHealthAsync();
            var projects = await _api.GetProjectsAsync();
            Projects.Clear();
            foreach (var project in projects) Projects.Add(project);
            _projectsLoaded = true;

            var selectedId = _preferences.ActiveProjectId;
            SelectedProject = Projects.FirstOrDefault(project => project.ProjectId == selectedId)
                ?? (SelectedProject is null ? Projects.FirstOrDefault() : Projects.FirstOrDefault(project => project.ProjectId == SelectedProject.ProjectId));
            ConnectionStatus = "Conectado";
            HealthSummary = $"OCR {health.AnalysisFps} FPS · captura alvo {health.CaptureFpsTarget} FPS";
            RaiseMany(nameof(ConnectionDotBrush), nameof(ApiEndpoint), nameof(ProjectsVisibility), nameof(ProjectsEmptyVisibility), nameof(EmptyProjectsTitle), nameof(EmptyProjectsDescription));
        }
        catch (Exception exception)
        {
            SetDisconnected(exception.Message);
        }
    }

    public async Task RefreshSelectedProjectVideoProgressAsync()
    {
        var projectId = SelectedProject?.ProjectId;
        var requestVersion = Interlocked.Increment(ref _projectProgressRequestVersion);
        if (string.IsNullOrWhiteSpace(projectId))
        {
            SelectedProjectVideoProgress = null;
            return;
        }
        try
        {
            var progress = await _api.GetProjectVideoProgressAsync(projectId);
            if (requestVersion == _projectProgressRequestVersion && SelectedProject?.ProjectId == projectId)
                SelectedProjectVideoProgress = progress;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (requestVersion == _projectProgressRequestVersion)
                SelectedProjectVideoProgress = null;
        }
    }

    private async Task SyncSharedTypographyAsync()
    {
        if (ConnectionStatus != "Conectado") return;
        try
        {
            using var client = new HttpClient
            {
                BaseAddress = new Uri(_api.Endpoint.TrimEnd('/') + "/"),
                Timeout = TimeSpan.FromSeconds(8)
            };
            if (!string.IsNullOrWhiteSpace(SelectedProject?.ProjectId))
                client.DefaultRequestHeaders.Add("X-DubSync-Project", SelectedProject.ProjectId);
            var settings = await client.GetFromJsonAsync<JsonObject>("api/settings");
            if (settings?["appearance"]?["font_sizes"] is JsonObject fontSizes)
                ApplySharedFontSizes(fontSizes);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or UriFormatException)
        {
            // Keep the last local profile if the shared settings endpoint is temporarily unavailable.
        }
    }

    public void ApplySharedFontSizes(JsonObject values)
    {
        _preferences.FontSizes = FontSizeProfile.FromJson(values);
        _preferencesStore.Save(_preferences);
        if (IsInitialized) ApplyUiScale();
    }

    private void SetDisconnected(string detail)
    {
        ConnectionStatus = "Desconectado";
        HealthSummary = string.IsNullOrWhiteSpace(detail) ? "Inicie o serviço DubSync" : detail;
        RaiseMany(nameof(ConnectionDotBrush), nameof(ApiEndpoint), nameof(ProjectsVisibility), nameof(ProjectsEmptyVisibility), nameof(EmptyProjectsTitle), nameof(EmptyProjectsDescription));
    }

    /// <summary>Which percentage bars the project cards show; saved with the desktop preferences.</summary>
    public string ProjectCardBarMode
    {
        get => _preferences.ProjectCardBarMode;
        set
        {
            if (_preferences.ProjectCardBarMode == value) return;
            _preferences.ProjectCardBarMode = value;
            SavePreferencesQuietly();
        }
    }

    private async Task OpenProjectAsync(ProjectSummary project)
    {
        try
        {
            var opened = await _api.OpenProjectAsync(project.ProjectId);
            SelectedProject = opened;
            // Continue where the project stopped: capture, review or dubbing.
            SetWorkspace(opened.ContinuePage);
        }
        catch (Exception exception)
        {
            ShowError("Não foi possível abrir o projeto", exception.Message);
        }
    }

    private async Task CreateProjectAsync()
    {
        var dialog = new CreateProjectWindow { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Request is null) return;
        try
        {
            var created = await _api.CreateProjectAsync(dialog.Request);
            await RefreshProjectsAsync();
            if (dialog.OpenAfterCreate)
                await OpenProjectAsync(created);
            else
                SelectedProject = Projects.FirstOrDefault(item => item.ProjectId == created.ProjectId) ?? created;
        }
        catch (Exception exception)
        {
            ShowError("Não foi possível criar o projeto", exception.Message);
        }
    }

    private async Task HandleProjectMenuActionAsync(ProjectMenuActionEventArgs action)
    {
        var project = action.Project;
        switch (action.Action)
        {
            case "open":
                await OpenProjectAsync(project);
                return;
            case "edit":
                await EditProjectAsync(project);
                return;
            case "duplicate":
                await DuplicateProjectAsync(project);
                return;
            case "pause":
            case "activate":
            case "complete":
            case "archive":
            case "restore":
                await ApplyProjectStatusActionAsync(project, action.Action);
                return;
        }
    }

    private async Task EditProjectAsync(ProjectSummary project)
    {
        var dialog = new CreateProjectWindow(project, ProjectDialogMode.Edit) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Request is null) return;

        try
        {
            var request = dialog.Request;
            await _api.UpdateProjectAsync(project.ProjectId, new ProjectUpdateRequest
            {
                Name = request.Name,
                GameTitle = request.GameTitle,
                GameVersion = request.GameVersion,
                Platform = request.Platform,
                NarrativeType = request.NarrativeType,
                OriginalLanguage = request.OriginalLanguage,
                CaptureLanguage = request.CaptureLanguage,
                DubLanguage = request.DubLanguage,
                Notes = request.Notes,
                CoverData = request.CoverData
            });
            await RefreshProjectsAsync();
        }
        catch (Exception exception)
        {
            ShowError("Não foi possível salvar as informações", exception.Message);
        }
    }

    private async Task DuplicateProjectAsync(ProjectSummary project)
    {
        var dialog = new CreateProjectWindow(project, ProjectDialogMode.Duplicate) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Request is null) return;

        try
        {
            var request = dialog.Request;
            var usedSlugs = Projects.Select(item => item.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var baseSlug = request.Slug;
            var candidate = baseSlug;
            for (var suffix = 2; usedSlugs.Contains(candidate); suffix++)
            {
                var suffixText = $"-{suffix}";
                candidate = $"{baseSlug[..Math.Min(baseSlug.Length, 96 - suffixText.Length)]}{suffixText}";
            }
            request.Slug = candidate;

            var created = await _api.CreateProjectAsync(request);
            await RefreshProjectsAsync();
            if (dialog.OpenAfterCreate)
                await OpenProjectAsync(created);
            else
                SelectedProject = Projects.FirstOrDefault(item => item.ProjectId == created.ProjectId) ?? created;
        }
        catch (Exception exception)
        {
            ShowError("Não foi possível duplicar a configuração", exception.Message);
        }
    }

    private async Task ApplyProjectStatusActionAsync(ProjectSummary project, string action)
    {
        if (action == "complete" && MessageBox.Show(this,
                $"Marcar “{project.Name}” como concluído? Você poderá reabri-lo depois.",
                "Concluir projeto", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        if (action == "archive" && MessageBox.Show(this,
                $"Arquivar “{project.Name}”? Ele sairá dos filtros ativos, mas poderá ser restaurado depois. Pause ou encerre qualquer captura em andamento antes de arquivar.",
                "Arquivar projeto", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        try
        {
            switch (action)
            {
                case "pause":
                    await _api.SetProjectStatusAsync(project.ProjectId, "paused");
                    break;
                case "activate":
                case "restore":
                    if (action == "restore")
                        await _api.RestoreProjectAsync(project.ProjectId);
                    else
                        await _api.SetProjectStatusAsync(project.ProjectId, "active");
                    break;
                case "complete":
                    await _api.SetProjectStatusAsync(project.ProjectId, "completed");
                    break;
                case "archive":
                    await _api.ArchiveProjectAsync(project.ProjectId);
                    break;
            }

            await RefreshProjectsAsync();
            if (action == "archive" && SelectedProject?.ProjectId == project.ProjectId)
                SelectedProject = Projects.FirstOrDefault(item => item.Status != "archived");
        }
        catch (Exception exception)
        {
            ShowError("Não foi possível alterar o projeto", exception.Message);
        }
    }

    private async Task SaveSettingsAsync()
    {
        if (!int.TryParse(ApiPortInput, out var port) || port is < 1 or > 65535)
        {
            ShowError("Porta inválida", "Informe um número entre 1 e 65535.");
            return;
        }
        if (!double.TryParse(UiScaleSelection, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var scale) || scale is < 0.8 or > 1.6)
        {
            ShowError("Escala inválida", "Escolha uma escala entre 80% e 160%.");
            return;
        }
        try
        {
            if (_settingsView is not null)
                await _settingsView.SaveRemoteSettingsAsync();

            _preferences.ApiPort = port;
            _preferences.UiScale = scale;
            _preferencesStore.Save(_preferences);
            var previousApi = _api;
            var nextApi = new DubSyncApiClient(port);
            nextApi.SetProjectScope(SelectedProject?.ProjectId);
            _api = nextApi;
            if (FindAnchorable("capture-monitor")?.Content is CaptureMonitorView monitor)
                monitor.UpdateApiClient(nextApi);
            if (FindAnchorable("capture-events")?.Content is RuntimeEventListPanel events)
                events.UpdateApiClient(nextApi);
            // Other docked views and the in-game overlay keep the API instance
            // they were created with. Keep it alive until the main window closes.
            _retiredApiClients.Add(previousApi);
            ApplyUiScale();
            RaiseMany(nameof(ApiEndpoint));
            await RefreshProjectsAsync();
            await SyncSharedTypographyAsync();
            MessageBox.Show(this, "Preferências salvas. A conexão local foi atualizada.", "DubSync Desktop", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            ShowError("Não foi possível salvar as preferências", exception.Message);
        }
    }

    private void ApplyUiScale()
    {
        RootGrid.LayoutTransform = new ScaleTransform(_preferences.UiScale, _preferences.UiScale);
        FontScalingService.Apply(RootGrid, _preferences.FontSizes);
    }

    private void SetWorkspace(string page)
    {
        if (page is not ("projects" or "settings" or "project-active" or "capture" or "review" or "dubbing" or "integration" or "gameplay"))
            page = "projects";
        _preferences.ActivePage = page;
        SavePreferencesQuietly();
        var document = DockManager.Layout.Descendents().OfType<LayoutDocument>().FirstOrDefault(item => item.ContentId == "workspace");
        if (document is null) return;
        document.Content = CreateWorkspaceView(page);
        document.Title = page switch
        {
            "projects" => "Projetos",
            "settings" => "Configurações",
            "project-active" => SelectedProject?.Name ?? "Projeto",
            "capture" => "Captura",
            "review" => "Revisão",
            "dubbing" => "Dublagem",
            "integration" => "Integração",
            "gameplay" => "Hora da Jogatina",
            _ => "Workspace"
        };
        document.IsSelected = true;
        MarkNavigation(page);
        // Progress changes on other screens (e.g. Review); reload the cards when coming back.
        if (page == "projects" && _projectsLoaded) _ = RefreshProjectsAsync();
    }

    public void OpenCaptureAiSettings()
    {
        SetWorkspace("settings");
        _settingsView?.ShowCalibrationPage();
    }

    private void MarkNavigation(string page)
    {
        HideWorkspaceDocumentHeader();
        var workspace = DockManager.Layout.Descendents().OfType<LayoutDocument>()
            .FirstOrDefault(item => item.ContentId == "workspace");
        CaptureActionsPanel.Visibility = page == "capture" && workspace?.Content is CaptureView
            ? Visibility.Visible
            : Visibility.Collapsed;
        var mapping = new Dictionary<string, Button>
        {
            ["projects"] = ProjectsNav,
            ["project-active"] = ProjectsNav,
            ["capture"] = CaptureNav,
            ["review"] = ReviewNav,
            ["dubbing"] = DubbingNav,
            ["integration"] = IntegrationNav,
            ["gameplay"] = GameplayNav,
            ["settings"] = SettingsNav
        };
        foreach (var (key, button) in mapping)
        {
            var active = key == page || (page == "project-active" && key == "projects");
            button.Background = active ? new SolidColorBrush(Color.FromRgb(26, 72, 119)) : Brushes.Transparent;
            button.BorderBrush = active ? new SolidColorBrush(Color.FromRgb(46, 112, 178)) : Brushes.Transparent;
            button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void HideWorkspaceDocumentHeader()
    {
        foreach (var pane in DockManager.Layout.Descendents().OfType<LayoutDocumentPane>())
            pane.ShowHeader = false;
    }

    private void Navigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string page }) SetWorkspace(page);
    }

    private void CollapseHeader_Click(object sender, RoutedEventArgs e)
    {
        HeaderBar.Visibility = Visibility.Collapsed;
        RestoreHeaderButton.Visibility = Visibility.Visible;
    }

    private void RestoreHeader_Click(object sender, RoutedEventArgs e)
    {
        HeaderBar.Visibility = Visibility.Visible;
        RestoreHeaderButton.Visibility = Visibility.Collapsed;
    }

    private void CaptureNav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            item.IsCheckable = true;
            item.IsChecked = string.Equals(item.Tag?.ToString(), _preferences.ActiveCaptureMode, StringComparison.OrdinalIgnoreCase);
        }
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void CaptureModeMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string mode } || mode is not ("video" or "real")) return;

        var workspace = DockManager.Layout.Descendents().OfType<LayoutDocument>()
            .FirstOrDefault(item => item.ContentId == "workspace");
        var currentCapture = _preferences.ActivePage == "capture" ? workspace?.Content as CaptureView : null;
        _preferences.ActiveCaptureMode = mode;

        if (currentCapture is not null)
        {
            if (mode == "real") _ = currentCapture.ShowRealCaptureAsync();
            else currentCapture.ShowVideoCapture();
            SavePreferencesQuietly();
            return;
        }

        SetWorkspace("capture");
        SavePreferencesQuietly();
    }

    private CaptureView? CurrentCaptureView => _preferences.ActivePage == "capture"
        ? DockManager.Layout.Descendents().OfType<LayoutDocument>()
            .FirstOrDefault(item => item.ContentId == "workspace")?.Content as CaptureView
        : null;

    private void LegacyCaptureNav_Click(object sender, RoutedEventArgs e) => CurrentCaptureView?.OpenLegacyCapture();

    private void CapturePanelsNav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void CapturePanelMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string contentId }) CurrentCaptureView?.ShowCapturePanel(contentId);
    }

    private void Layouts_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.ContextMenu is null) return;
        RefreshSavedWorkspacesMenu();
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.IsOpen = true;
    }

    private void RefreshSavedWorkspacesMenu()
    {
        var contextMenu = LayoutsButton.ContextMenu;
        var menu = contextMenu?.Items.OfType<MenuItem>()
            .FirstOrDefault(item => string.Equals(item.Header?.ToString(), "Workspaces salvos", StringComparison.Ordinal));
        if (menu is null) return;

        menu.Items.Clear();
        menu.IsEnabled = false;
        foreach (var staleItem in contextMenu!.Items.Cast<object>()
                     .Where(item => item is MenuItem { Tag: SavedWorkspaceMenuAction }
                         || item is Separator separator && Equals(separator.Tag, "SavedWorkspaceActionsSeparator")).ToArray())
            contextMenu.Items.Remove(staleItem);

        var workspaces = (_preferences.SavedWorkspaces ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item.Name) && !string.IsNullOrWhiteSpace(item.LayoutJson))
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        var insertionIndex = contextMenu.Items.IndexOf(menu) + 1;
        if (workspaces.Length == 0)
        {
            contextMenu.Items.Insert(insertionIndex, new MenuItem { Header = "Nenhum workspace salvo", IsEnabled = false, Tag = new SavedWorkspaceMenuAction("", false) });
            return;
        }

        foreach (var workspace in workspaces)
        {
            var restore = new MenuItem { Header = workspace.Name, Tag = new SavedWorkspaceMenuAction(workspace.Name, false), ToolTip = "Restaurar este workspace" };
            restore.Click += RestoreWorkspace_Click;
            contextMenu.Items.Insert(insertionIndex++, restore);
        }

        contextMenu.Items.Insert(insertionIndex++, new Separator { Tag = "SavedWorkspaceActionsSeparator" });
        foreach (var workspace in workspaces)
        {
            var delete = new MenuItem { Header = $"Excluir “{workspace.Name}”", Tag = new SavedWorkspaceMenuAction(workspace.Name, true) };
            delete.Click += DeleteWorkspace_Click;
            contextMenu.Items.Insert(insertionIndex++, delete);
        }
    }

    private void SaveWorkspace_Click(object sender, RoutedEventArgs e)
    {
        var prompt = new WorkspaceNameWindow { Owner = this };
        if (prompt.ShowDialog() != true) return;

        var name = prompt.WorkspaceName;
        var existing = _preferences.SavedWorkspaces.FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && MessageBox.Show(this,
                $"Já existe um workspace chamado “{existing.Name}”. Deseja substituir o layout salvo?",
                "Substituir workspace", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        if (existing is null && _preferences.SavedWorkspaces.Count >= 24)
        {
            ShowError("Limite de workspaces atingido", "Remova um workspace salvo antes de cadastrar outro. O limite é 24 por perfil do Windows.");
            return;
        }

        var captureCardSizes = GetCaptureCardSizesSnapshot();
        var snapshot = new SavedWorkspaceLayout
        {
            Name = name,
            ActivePage = _preferences.ActivePage,
            ActiveCaptureMode = _preferences.ActiveCaptureMode,
            LayoutJson = SerializeLayoutToString(),
            CaptureCardSizesJson = captureCardSizes
        };
        var captureLayouts = GetCaptureLayoutSnapshots();
        snapshot.CaptureVideoLayoutJson = captureLayouts.Video;
        snapshot.CaptureRealLayoutJson = captureLayouts.Real;
        if (existing is not null) _preferences.SavedWorkspaces.Remove(existing);
        _preferences.SavedWorkspaces.Add(snapshot);
        SavePreferencesQuietly();
        RefreshSavedWorkspacesMenu();
        HealthSummary = $"Workspace “{name}” salvo neste perfil do Windows";
    }

    private void RestoreWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: SavedWorkspaceMenuAction { Delete: false } action }) return;
        var name = action.Name;
        var workspace = _preferences.SavedWorkspaces.FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (workspace is null) return;

        try
        {
            _preferences.ResetCaptureLayoutOnNextOpen = false;
            var page = workspace.ActivePage;
            if (page is not ("projects" or "settings" or "project-active" or "capture" or "review" or "dubbing" or "integration" or "gameplay"))
                page = "projects";
            _preferences.ActivePage = page;
            _preferences.ActiveCaptureMode = string.Equals(workspace.ActiveCaptureMode, "real", StringComparison.OrdinalIgnoreCase)
                ? "real" : "video";
            DeserializeLayoutFromString(workspace.LayoutJson);
            RestoreCaptureLayoutSnapshots(workspace.CaptureVideoLayoutJson, workspace.CaptureRealLayoutJson);
            RestoreCaptureCardSizesSnapshot(workspace.CaptureCardSizesJson);
            MarkNavigation(page);
            SavePreferencesQuietly();
            SaveLayout();
            HealthSummary = $"Workspace “{workspace.Name}” restaurado";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            ShowError("Não foi possível restaurar o workspace", exception.Message);
        }
    }

    private void DeleteWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: SavedWorkspaceMenuAction { Delete: true } action }) return;
        var name = action.Name;
        var workspace = _preferences.SavedWorkspaces.FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (workspace is null) return;
        if (MessageBox.Show(this, $"Excluir o workspace “{workspace.Name}”?", "Excluir workspace",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _preferences.SavedWorkspaces.Remove(workspace);
        SavePreferencesQuietly();
        RefreshSavedWorkspacesMenu();
        HealthSummary = $"Workspace “{workspace.Name}” removido";
    }

    private void SaveLayout_Click(object sender, RoutedEventArgs e) => SaveLayout();

    private void SaveMyLayout_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_preferencesStore.DirectoryPath);
            var captureCardSizes = GetCaptureCardSizesSnapshot();
            var captureLayouts = GetCaptureLayoutSnapshots();
            var layoutJson = SerializeLayoutToString();
            var snapshot = new
            {
                active_page = _preferences.ActivePage,
                capture_mode = _preferences.ActiveCaptureMode,
                layout = layoutJson,
                capture_video_layout = captureLayouts.Video,
                capture_real_layout = captureLayouts.Real,
                capture_card_sizes = captureCardSizes
            };
            var temporaryPath = _preferencesStore.MyLayoutPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(snapshot));
            File.Move(temporaryPath, _preferencesStore.MyLayoutPath, overwrite: true);
            UpsertSavedWorkspace("Meu Layout", layoutJson, captureLayouts.Video, captureLayouts.Real, captureCardSizes);
            SavePreferencesQuietly();
            RefreshSavedWorkspacesMenu();
            HealthSummary = "Meu Layout salvo neste perfil do Windows";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowError("Não foi possível salvar Meu Layout", exception.Message);
        }
    }

    private void RestoreMyLayout_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(_preferencesStore.MyLayoutPath))
        {
            ShowError("Meu Layout ainda não foi salvo", "Use Layouts → Salvar Meu Layout para guardar a disposição atual dos painéis.");
            return;
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(_preferencesStore.MyLayoutPath));
            var root = document.RootElement;
            if (!root.TryGetProperty("layout", out var layout) || layout.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("O arquivo de Meu Layout está incompleto.");
            var page = root.TryGetProperty("active_page", out var activePage) ? activePage.GetString() : null;
            var captureMode = root.TryGetProperty("capture_mode", out var mode) ? mode.GetString() : null;
            var savedWorkspace = _preferences.SavedWorkspaces.FirstOrDefault(item =>
                string.Equals(item.Name, "Meu Layout", StringComparison.OrdinalIgnoreCase));
            var videoLayout = root.TryGetProperty("capture_video_layout", out var savedVideoLayout)
                && savedVideoLayout.ValueKind == JsonValueKind.String
                    ? savedVideoLayout.GetString()
                    : savedWorkspace?.CaptureVideoLayoutJson;
            var realLayout = root.TryGetProperty("capture_real_layout", out var savedRealLayout)
                && savedRealLayout.ValueKind == JsonValueKind.String
                    ? savedRealLayout.GetString()
                    : savedWorkspace?.CaptureRealLayoutJson;
            var captureCardSizes = root.TryGetProperty("capture_card_sizes", out var savedCardSizes)
                && savedCardSizes.ValueKind == JsonValueKind.String
                    ? savedCardSizes.GetString()
                    : savedWorkspace?.CaptureCardSizesJson;
            _preferences.ResetCaptureLayoutOnNextOpen = false;
            _preferences.ActivePage = IsValidWorkspacePage(page) ? page! : "projects";
            _preferences.ActiveCaptureMode = string.Equals(captureMode, "real", StringComparison.OrdinalIgnoreCase) ? "real" : "video";
            DeserializeLayoutFromString(layout.GetString()!);
            RestoreCaptureLayoutSnapshots(videoLayout, realLayout);
            RestoreCaptureCardSizesSnapshot(captureCardSizes);
            MarkNavigation(_preferences.ActivePage);
            SavePreferencesQuietly();
            SaveLayout();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            ShowError("Não foi possível restaurar Meu Layout", exception.Message);
        }
    }

    private void ApplyLayoutPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string preset }) return;

        var compact = preset == "compact";
        switch (preset)
        {
            case "capture-video":
                _preferences.ActivePage = "capture";
                _preferences.ActiveCaptureMode = "video";
                _preferences.ResetCaptureLayoutOnNextOpen = true;
                break;
            case "capture-real":
            case "two-monitors":
                _preferences.ActivePage = "capture";
                _preferences.ActiveCaptureMode = "real";
                break;
            case "review":
                _preferences.ActivePage = "review";
                break;
            case "compact":
                if (_preferences.ActivePage is "settings" or "project-active") _preferences.ActivePage = "capture";
                break;
            default:
                return;
        }

        SetWorkspace(_preferences.ActivePage);
        SetPresetPanels(compact);
        if (preset == "capture-video") ApplyDefaultCaptureShell();
        if (preset is "capture-real" or "two-monitors") ShowAnchorable("capture-events");
        if (preset == "two-monitors")
        {
            WindowState = WindowState.Maximized;
            HealthSummary = "Captura Real pronta: mantenha o jogo em uma tela e mova o DubSync para a outra.";
        }
        else if (preset == "capture-real")
        {
            if (DockManager.Layout.Descendents().OfType<LayoutDocument>().FirstOrDefault(item => item.ContentId == "workspace")?.Content is CaptureView capture)
                _ = capture.ShowRealCaptureAsync();
        }
        SavePreferencesQuietly();
        SaveLayout();
    }

    private void SetPresetPanels(bool compact)
    {
        foreach (var id in new[] { "project-explorer", "project-properties", "diagnostics", "capture-monitor", "capture-events" })
        {
            var panel = FindAnchorable(id);
            if (panel is null) continue;
            if (id == "project-explorer" || !compact) panel.Show();
            else panel.Hide();
        }

        SetDockWidth("project-explorer", compact ? 205 : 260);
        SetDockWidth("project-properties", compact ? 245 : 310);
        var diagnostics = FindAnchorable("diagnostics")?.Parent as LayoutAnchorablePane;
        if (diagnostics is not null) diagnostics.DockHeight = new GridLength(compact ? 72 : 104, GridUnitType.Pixel);
    }

    private void ApplyDefaultCaptureShell()
    {
        // Keep the capture workspace focused on its video panels. Global utility panes
        // remain available from Layouts, but should not consume space in the default view.
        foreach (var id in new[] { "project-properties", "diagnostics", "capture-monitor", "capture-events" })
            FindAnchorable(id)?.Hide();

        var explorer = FindAnchorable("project-explorer");
        if (SelectedProject is null) explorer?.Show();
        else explorer?.Hide();
    }

    private LayoutAnchorable? FindAnchorable(string contentId) =>
        DockManager.Layout.Descendents().OfType<LayoutAnchorable>().FirstOrDefault(item => item.ContentId == contentId)
        ?? DockManager.Layout.Hidden.FirstOrDefault(item => item.ContentId == contentId);

    private void SetDockWidth(string contentId, double width)
    {
        var panel = FindAnchorable(contentId);
        if (panel?.Parent is LayoutAnchorablePane pane)
            pane.DockWidth = new GridLength(width, GridUnitType.Pixel);
    }

    private void ResetLayout_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _preferences.ActivePage = SelectedProject is null ? "projects" : "capture";
            _preferences.ActiveCaptureMode = "video";
            _preferences.ResetCaptureLayoutOnNextOpen = true;
            DeserializeLayoutFromString(_defaultLayoutJson);
            SetPresetPanels(compact: false);
            ApplyDefaultCaptureShell();
            MarkNavigation(_preferences.ActivePage);
            SavePreferencesQuietly();
            SaveLayout();
            HealthSummary = "Layout padrão de Captura · Vídeo restaurado";
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException or ArgumentException)
        {
            ShowError("Não foi possível restaurar o layout padrão", exception.Message);
        }
    }

    // AvalonDock opens an auto-hidden side panel (e.g. "Propriedades do projeto") when its
    // side tab is clicked, but a second click on the same tab does nothing, so the panel
    // looks stuck. Make the tab behave like a toggle: clicking it while its flyout is open
    // closes the flyout.
    private void DockManager_ToggleAutoHideFlyout(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var anchor = FindAncestor<AvalonDock.Controls.LayoutAnchorControl>(e.OriginalSource as DependencyObject);
        if (anchor is null) return;
        var flyout = DockManager.AutoHideWindow;
        if (flyout is null || !flyout.IsVisible || !ReferenceEquals(flyout.Model, anchor.Model)) return;

        var hide = typeof(AvalonDock.DockingManager).GetMethod("HideAutoHideWindow",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        if (hide is null) return;
        hide.Invoke(DockManager, [anchor]);
        e.Handled = true;
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match) return match;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private void ShowExplorer_Click(object sender, RoutedEventArgs e) => ShowAnchorable("project-explorer");
    private void ShowProperties_Click(object sender, RoutedEventArgs e) => ShowAnchorable("project-properties");
    private void ShowDiagnostics_Click(object sender, RoutedEventArgs e) => ShowAnchorable("diagnostics");
    private void ShowCaptureMonitor_Click(object sender, RoutedEventArgs e) => ShowAnchorable("capture-monitor");
    private void ShowCaptureEvents_Click(object sender, RoutedEventArgs e) => ShowAnchorable("capture-events");

    private void ShowAnchorable(string contentId)
    {
        var panel = DockManager.Layout.Descendents().OfType<LayoutAnchorable>().FirstOrDefault(item => item.ContentId == contentId)
            ?? DockManager.Layout.Hidden.FirstOrDefault(item => item.ContentId == contentId);
        if (panel is null)
        {
            var title = contentId switch
            {
                "project-explorer" => "Navegador de projetos",
                "project-properties" => "Propriedades do projeto",
                "diagnostics" => "Conexão e atividade",
                "capture-monitor" => "Monitor da Captura",
                "capture-events" => "Eventos da Captura Real",
                _ => null
            };
            if (title is null) return;

            var rootPanel = DockManager.Layout.RootPanel;
            var horizontalRoot = rootPanel.Descendents().OfType<LayoutPanel>()
                .FirstOrDefault(item => item.Orientation == Orientation.Horizontal);
            if (contentId != "capture-events" && horizontalRoot is null) return;

            var pane = new LayoutAnchorablePane
            {
                DockWidth = new GridLength(contentId == "project-explorer" ? 250 : 285),
                DockHeight = new GridLength(contentId is "capture-monitor" or "capture-events" ? 180 : 120)
            };
            panel = new LayoutAnchorable
            {
                Title = title,
                ContentId = contentId,
                CanClose = true,
                CanHide = true,
                CanFloat = true,
                Content = CreateDockContent(contentId),
                IsSelected = true
            };
            pane.Children.Add(panel);
            if (contentId == "capture-events" && rootPanel.Orientation == Orientation.Vertical)
                rootPanel.Children.Add(pane);
            else
                horizontalRoot!.Children.Add(pane);
        }
        panel.Show();
    }

    private string SerializeLayoutToString()
    {
        using var writer = new StringWriter();
        _layoutSerializer.Serialize(writer);
        return writer.ToString();
    }

    private void DeserializeLayoutFromString(string layoutJson)
    {
        if (string.IsNullOrWhiteSpace(layoutJson))
            throw new InvalidDataException("O arquivo de layout está vazio.");
        using var document = JsonDocument.Parse(layoutJson);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(layoutJson));
        _layoutSerializer.Deserialize(stream);
    }

    private (string Video, string Real) GetCaptureLayoutSnapshots()
    {
        if (CurrentCaptureView is { } capture) return capture.ExportDockLayouts();
        return (
            ReadOptionalLayoutFile(Path.Combine(_preferencesStore.DirectoryPath, "capture-video-layout.json")),
            ReadOptionalLayoutFile(Path.Combine(_preferencesStore.DirectoryPath, "capture-real-layout.json")));
    }

    private string GetCaptureCardSizesSnapshot()
    {
        if (CurrentCaptureView is { } capture) return capture.ExportCaptureCardSizesSnapshot();
        return ReadOptionalLayoutFile(Path.Combine(_preferencesStore.DirectoryPath, "capture-card-sizes.json"));
    }

    private void RestoreCaptureCardSizesSnapshot(string? cardSizesJson)
    {
        if (string.IsNullOrWhiteSpace(cardSizesJson)) return;
        using var document = JsonDocument.Parse(cardSizesJson);
        if (CurrentCaptureView is { } capture)
        {
            capture.RestoreCaptureCardSizesSnapshot(cardSizesJson);
            return;
        }
        WriteOptionalLayoutFile(Path.Combine(_preferencesStore.DirectoryPath, "capture-card-sizes.json"), cardSizesJson);
    }

    private static string ReadOptionalLayoutFile(string path) => File.Exists(path) ? File.ReadAllText(path) : "";

    private void MigrateMyLayoutIntoSavedWorkspaces()
    {
        if (_preferences.SavedWorkspaces.Any(item => string.Equals(item.Name, "Meu Layout", StringComparison.OrdinalIgnoreCase))
            || !File.Exists(_preferencesStore.MyLayoutPath)
            || _preferences.SavedWorkspaces.Count >= 24)
            return;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(_preferencesStore.MyLayoutPath));
            var root = document.RootElement;
            if (!root.TryGetProperty("layout", out var layout) || layout.ValueKind != JsonValueKind.String) return;
            _preferences.SavedWorkspaces.Add(new SavedWorkspaceLayout
            {
                Name = "Meu Layout",
                ActivePage = root.TryGetProperty("active_page", out var page) && IsValidWorkspacePage(page.GetString())
                    ? page.GetString()! : "projects",
                ActiveCaptureMode = root.TryGetProperty("capture_mode", out var mode) && string.Equals(mode.GetString(), "real", StringComparison.OrdinalIgnoreCase)
                    ? "real" : "video",
                LayoutJson = layout.GetString()!,
                CaptureVideoLayoutJson = root.TryGetProperty("capture_video_layout", out var video) && video.ValueKind == JsonValueKind.String
                    ? video.GetString()! : ReadOptionalLayoutFile(Path.Combine(_preferencesStore.DirectoryPath, "capture-video-layout.json")),
                CaptureRealLayoutJson = root.TryGetProperty("capture_real_layout", out var real) && real.ValueKind == JsonValueKind.String
                    ? real.GetString()! : ReadOptionalLayoutFile(Path.Combine(_preferencesStore.DirectoryPath, "capture-real-layout.json")),
                CaptureCardSizesJson = root.TryGetProperty("capture_card_sizes", out var cardSizes) && cardSizes.ValueKind == JsonValueKind.String
                    ? cardSizes.GetString()! : ReadOptionalLayoutFile(Path.Combine(_preferencesStore.DirectoryPath, "capture-card-sizes.json"))
            });
            SavePreferencesQuietly();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            HealthSummary = "Meu Layout antigo está preservado; não foi possível adicioná-lo à lista de workspaces.";
        }
    }

    private void RestoreCaptureLayoutSnapshots(string? videoLayout, string? realLayout)
    {
        if (string.IsNullOrWhiteSpace(videoLayout) && string.IsNullOrWhiteSpace(realLayout)) return;
        if (CurrentCaptureView is { } capture)
        {
            capture.RestoreDockLayouts(videoLayout, realLayout);
            return;
        }

        Directory.CreateDirectory(_preferencesStore.DirectoryPath);
        WriteOptionalLayoutFile(Path.Combine(_preferencesStore.DirectoryPath, "capture-video-layout.json"), videoLayout);
        WriteOptionalLayoutFile(Path.Combine(_preferencesStore.DirectoryPath, "capture-real-layout.json"), realLayout);
    }

    private static void WriteOptionalLayoutFile(string path, string? layoutJson)
    {
        if (string.IsNullOrWhiteSpace(layoutJson)) return;
        using var document = JsonDocument.Parse(layoutJson);
        var temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, layoutJson);
        File.Move(temporaryPath, path, overwrite: true);
    }

    private void UpsertSavedWorkspace(string name, string layoutJson, string videoLayoutJson, string realLayoutJson, string cardSizesJson)
    {
        var existing = _preferences.SavedWorkspaces.FirstOrDefault(item =>
            string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            if (_preferences.SavedWorkspaces.Count >= 24) return;
            existing = new SavedWorkspaceLayout { Name = name };
            _preferences.SavedWorkspaces.Add(existing);
        }
        existing.ActivePage = _preferences.ActivePage;
        existing.ActiveCaptureMode = _preferences.ActiveCaptureMode;
        existing.LayoutJson = layoutJson;
        existing.CaptureVideoLayoutJson = videoLayoutJson;
        existing.CaptureRealLayoutJson = realLayoutJson;
        existing.CaptureCardSizesJson = cardSizesJson;
    }

    private static bool IsValidWorkspacePage(string? page) =>
        page is "projects" or "settings" or "project-active" or "capture" or "review" or "dubbing" or "integration" or "gameplay";

    private void SaveLayout()
    {
        try
        {
            CurrentCaptureView?.SaveDockLayoutsNow();
            HideWorkspaceDocumentHeader();
            Directory.CreateDirectory(_preferencesStore.DirectoryPath);
            var temporaryPath = _preferencesStore.LayoutPath + ".tmp";
            using (var stream = File.Create(temporaryPath)) _layoutSerializer.Serialize(stream);
            File.Move(temporaryPath, _preferencesStore.LayoutPath, overwrite: true);
            HealthSummary = "Layout salvo no perfil do Windows";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowError("Não foi possível salvar o layout", exception.Message);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _omnivoiceHeaderTimer.Stop();
        _omnivoiceMonitorClient.Dispose();
        SaveWindowBounds();
        SaveLayout();
        SavePreferencesQuietly();
        _api.Dispose();
        foreach (var api in _retiredApiClients) api.Dispose();
        _retiredApiClients.Clear();
    }

    private void RestoreWindowBounds()
    {
        var width = _preferences.WindowWidth;
        var height = _preferences.WindowHeight;
        if (width is not (> 0 and <= 10000) &&
            _preferences.WindowMonitorWidthPx is > 0 && _preferences.WindowMonitorDpi is > 0)
            width = _preferences.WindowMonitorWidthPx.Value * 96d / _preferences.WindowMonitorDpi.Value;
        if (height is not (> 0 and <= 10000) &&
            _preferences.WindowMonitorHeightPx is > 0 && _preferences.WindowMonitorDpi is > 0)
            height = _preferences.WindowMonitorHeightPx.Value * 96d / _preferences.WindowMonitorDpi.Value;

        if (width is > 0 and <= 10000 && height is > 0 and <= 10000)
        {
            Width = Math.Max(MinWidth, width.Value);
            Height = Math.Max(MinHeight, height.Value);
            if (_preferences.WindowLeft is { } savedLeft && _preferences.WindowTop is { } savedTop)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                var minLeft = SystemParameters.VirtualScreenLeft;
                var minTop = SystemParameters.VirtualScreenTop;
                var maxLeft = Math.Max(minLeft, minLeft + SystemParameters.VirtualScreenWidth - Width);
                var maxTop = Math.Max(minTop, minTop + SystemParameters.VirtualScreenHeight - Height);
                Left = Math.Clamp(savedLeft, minLeft, maxLeft);
                Top = Math.Clamp(savedTop, minTop, maxTop);
            }
        }
        _restoreMaximized = _preferences.WindowMaximized;
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        UpdateDisplayDpiSummary(VisualTreeHelper.GetDpi(this));

        try
        {
            if (TryRestoreMonitorPlacement(handle))
            {
                if (_restoreMaximized) WindowState = WindowState.Maximized;
                return;
            }

            KeepLegacyPlacementVisible(handle);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or
                                                 BadImageFormatException or ArgumentException)
        {
            // If monitor APIs are unavailable, keep WPF's legacy virtual-screen placement.
        }

        if (_restoreMaximized) WindowState = WindowState.Maximized;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateDisplayDpiSummary(newDpi);

        // WPF changes its device-pixel mapping for PerMonitorV2 automatically.
        // Reapply only DubSync's independent zoom/font preferences after that layout
        // pass; the saved AvalonDock JSON remains in its existing logical units.
        if (!IsInitialized || _dpiScaleRefreshPending) return;
        _dpiScaleRefreshPending = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            _dpiScaleRefreshPending = false;
            ApplyUiScale();
        }));
    }

    private void UpdateDisplayDpiSummary(DpiScale dpi)
    {
        var scalePercent = dpi.DpiScaleX * 100d;
        var dpiX = dpi.PixelsPerInchX;
        var dpiY = dpi.PixelsPerInchY;
        DisplayDpiSummary = Math.Abs(dpiX - dpiY) < 0.5
            ? $"Monitor atual: {scalePercent:0}% ({dpiX:0} DPI)"
            : $"Monitor atual: {scalePercent:0}% ({dpiX:0} × {dpiY:0} DPI)";
    }

    private bool TryRestoreMonitorPlacement(IntPtr handle)
    {
        var hasMonitorPlacement = !string.IsNullOrWhiteSpace(_preferences.WindowMonitorDeviceName)
            || _preferences.WindowMonitorOffsetLeftPx.HasValue
            || _preferences.WindowMonitorOffsetTopPx.HasValue
            || _preferences.WindowMonitorWidthPx.HasValue
            || _preferences.WindowMonitorHeightPx.HasValue;
        if (!hasMonitorPlacement) return false;

        var monitors = WindowMonitorHelper.GetMonitors();
        if (monitors.Count == 0) return false;

        var savedDevice = _preferences.WindowMonitorDeviceName;
        var savedMonitor = string.IsNullOrWhiteSpace(savedDevice)
            ? null
            : monitors.FirstOrDefault(monitor => string.Equals(monitor.DeviceName, savedDevice, StringComparison.OrdinalIgnoreCase));
        var target = savedMonitor ?? monitors.FirstOrDefault(monitor => monitor.IsPrimary) ?? monitors[0];
        var savedDpi = _preferences.WindowMonitorDpi is > 0 ? _preferences.WindowMonitorDpi.Value : 96u;
        var scale = target.Dpi / (double)savedDpi;

        var width = ScaleSavedPixels(_preferences.WindowMonitorWidthPx, Width, target.Dpi, scale);
        var height = ScaleSavedPixels(_preferences.WindowMonitorHeightPx, Height, target.Dpi, scale);
        if (width <= 0 || height <= 0) return false;

        int left;
        int top;
        if (savedMonitor is not null)
        {
            var offsetLeft = (int)Math.Round((_preferences.WindowMonitorOffsetLeftPx ?? 32) * scale);
            var offsetTop = (int)Math.Round((_preferences.WindowMonitorOffsetTopPx ?? 32) * scale);
            left = target.WorkArea.Left + offsetLeft;
            top = target.WorkArea.Top + offsetTop;
        }
        else
        {
            // The saved display was disconnected. Start in the primary work area, away
            // from taskbars and screen edges, while retaining the window's logical size.
            left = target.WorkArea.Left + (int)Math.Round(32 * target.Dpi / 96d);
            top = target.WorkArea.Top + (int)Math.Round(32 * target.Dpi / 96d);
        }

        var placement = WindowMonitorHelper.ClampToWorkArea(
            new WindowMonitorHelper.PixelRect(left, top, left + width, top + height),
            target.WorkArea);
        Width = Math.Max(MinWidth, placement.Width * 96d / target.Dpi);
        Height = Math.Max(MinHeight, placement.Height * 96d / target.Dpi);
        WindowStartupLocation = WindowStartupLocation.Manual;
        return WindowMonitorHelper.TryPlaceWindow(handle, placement.Left, placement.Top, placement.Width, placement.Height);
    }

    private static int ScaleSavedPixels(int? savedPixels, double fallbackDip, uint targetDpi, double monitorScale)
    {
        if (savedPixels is > 0) return Math.Max(1, (int)Math.Round(savedPixels.Value * monitorScale));
        return Math.Max(1, (int)Math.Round(fallbackDip * targetDpi / 96d));
    }

    private void KeepLegacyPlacementVisible(IntPtr handle)
    {
        if (!WindowMonitorHelper.TryGetWindowBounds(handle, out var bounds)) return;
        var monitors = WindowMonitorHelper.GetMonitors();
        var minimumVisible = Math.Max(64, (int)Math.Round(64 * (VisualTreeHelper.GetDpi(this).DpiScaleX)));
        var visible = monitors.Any(monitor =>
        {
            var visibleWidth = Math.Min(bounds.Right, monitor.WorkArea.Right) - Math.Max(bounds.Left, monitor.WorkArea.Left);
            var visibleHeight = Math.Min(bounds.Bottom, monitor.WorkArea.Bottom) - Math.Max(bounds.Top, monitor.WorkArea.Top);
            return visibleWidth >= minimumVisible && visibleHeight >= minimumVisible;
        });
        if (visible) return;

        var primary = monitors.FirstOrDefault(monitor => monitor.IsPrimary) ?? monitors.FirstOrDefault();
        if (primary is null) return;
        var offset = Math.Max(16, (int)Math.Round(32 * primary.Dpi / 96d));
        var requested = new WindowMonitorHelper.PixelRect(
            primary.WorkArea.Left + offset,
            primary.WorkArea.Top + offset,
            primary.WorkArea.Left + offset + bounds.Width,
            primary.WorkArea.Top + offset + bounds.Height);
        var adjusted = WindowMonitorHelper.ClampToWorkArea(requested, primary.WorkArea);
        WindowMonitorHelper.TryPlaceWindow(handle, adjusted.Left, adjusted.Top, adjusted.Width, adjusted.Height);
    }

    private void SaveWindowBounds()
    {
        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, ActualWidth, ActualHeight)
            : RestoreBounds;
        if (bounds.Width >= MinWidth && bounds.Height >= MinHeight)
        {
            _preferences.WindowLeft = bounds.Left;
            _preferences.WindowTop = bounds.Top;
            _preferences.WindowWidth = bounds.Width;
            _preferences.WindowHeight = bounds.Height;
        }

        var handle = new WindowInteropHelper(this).Handle;
        var monitor = WindowMonitorHelper.GetMonitorForWindow(handle);
        if (monitor is not null)
        {
            var sameSavedMonitor = string.Equals(_preferences.WindowMonitorDeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase);
            _preferences.WindowMonitorDeviceName = monitor.DeviceName;
            _preferences.WindowMonitorDpi = monitor.Dpi;
            if (WindowState == WindowState.Normal && WindowMonitorHelper.TryGetWindowBounds(handle, out var physicalBounds))
            {
                _preferences.WindowMonitorOffsetLeftPx = physicalBounds.Left - monitor.WorkArea.Left;
                _preferences.WindowMonitorOffsetTopPx = physicalBounds.Top - monitor.WorkArea.Top;
                _preferences.WindowMonitorWidthPx = physicalBounds.Width;
                _preferences.WindowMonitorHeightPx = physicalBounds.Height;
            }
            else
            {
                // RestoreBounds remains the source of the normal size while maximized.
                // Keep a safe work-area-relative position for a later normal restore.
                if (!sameSavedMonitor)
                {
                    _preferences.WindowMonitorOffsetLeftPx = Math.Max(16, (int)Math.Round(32 * monitor.Dpi / 96d));
                    _preferences.WindowMonitorOffsetTopPx = Math.Max(16, (int)Math.Round(32 * monitor.Dpi / 96d));
                }
                else
                {
                    _preferences.WindowMonitorOffsetLeftPx ??= Math.Max(16, (int)Math.Round(32 * monitor.Dpi / 96d));
                    _preferences.WindowMonitorOffsetTopPx ??= Math.Max(16, (int)Math.Round(32 * monitor.Dpi / 96d));
                }
                _preferences.WindowMonitorWidthPx = Math.Max(1, (int)Math.Round(bounds.Width * monitor.Dpi / 96d));
                _preferences.WindowMonitorHeightPx = Math.Max(1, (int)Math.Round(bounds.Height * monitor.Dpi / 96d));
            }
        }
        _preferences.WindowMaximized = WindowState == WindowState.Maximized;
    }

    private void SavePreferencesQuietly()
    {
        try { _preferencesStore.Save(_preferences); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void ShowError(string title, string message) =>
        MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Warning);

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        if (propertyName == nameof(ConnectionStatus)) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ConnectionDotBrush)));
        return true;
    }

    private void RaiseMany(params string[] propertyNames)
    {
        foreach (var propertyName in propertyNames)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
