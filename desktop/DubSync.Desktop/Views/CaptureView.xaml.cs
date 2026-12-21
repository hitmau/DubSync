using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AvalonDock;
using AvalonDock.Controls;
using AvalonDock.Layout;
using AvalonDock.Serializer.Json;
using DubSync.Desktop.Models;
using DubSync.Desktop.Services;
using Microsoft.Win32;
using Rectangle = System.Windows.Shapes.Rectangle;

namespace DubSync.Desktop.Views;

public partial class CaptureView : UserControl, INotifyPropertyChanged
{
    private readonly DubSyncApiClient _api;
    private readonly ProjectSummary _project;
    private readonly ObservableCollection<CaptureSession> _sessions = [];
    private readonly ObservableCollection<ProjectVideoOption> _projectVideoOptions = [];
    private readonly ObservableCollection<ReviewEvent> _captureEvents = [];
    private readonly ObservableCollection<ReviewEvent> _captureEventGridEvents = [];
    private readonly ObservableCollection<RuntimeWindow> _runtimeWindows = [];
    private readonly ObservableCollection<RuntimeMonitor> _runtimeMonitors = [];
    private readonly ObservableCollection<RuntimeCharacterColorRule> _runtimeCharacterColorRules = [];
    private List<ReviewEvent> _playbackEvents = [];
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _fineSweepPollTimer;
    private readonly DispatcherTimer _playerTimer;
    private readonly DispatcherTimer _runtimePollTimer;
    private readonly DispatcherTimer _runtimeSpeechPreferenceSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _captureLayoutSaveTimer;
    private readonly Dictionary<string, object> _captureDockContents = new(StringComparer.Ordinal);
    private readonly Dictionary<LayoutAnchorablePane,
        (GridLength Height, double MinimumHeight, Dictionary<FrameworkElement, Visibility> ContentVisibility,
            double ControlHeight, double ControlMinimumHeight,
            RowDefinition? PaneRow, GridLength PaneRowHeight, double PaneRowMinimumHeight,
            Dictionary<LayoutGridResizerControl, (Visibility Visibility, double Height, double MinimumHeight,
                RowDefinition? Row, GridLength RowHeight, double RowMinimumHeight)> Resizers)> _collapsedDockPanes = [];
    private readonly Dictionary<LayoutAnchorablePane, string> _activeCaptureCards = [];
    private readonly HashSet<LayoutAnchorable> _captureDockVisibilityHandlers = [];
    private readonly Dictionary<string, CaptureCardSize> _captureCardSizes = new(StringComparer.Ordinal);
    private JsonLayoutSerializer _videoLayoutSerializer = null!;
    private JsonLayoutSerializer _realCaptureLayoutSerializer = null!;
    private string _defaultVideoLayoutJson = "";
    private string? _pendingVideoLayoutJson;
    private string? _pendingRealLayoutJson;
    private bool _resetVideoLayoutOnLoad;
    private readonly string _videoLayoutPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop", "capture-video-layout.json");
    private readonly string _realCaptureLayoutPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop", "capture-real-layout.json");
    private readonly string _videoLayoutMigrationMarker = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop", "capture-video-layout-v6.applied");
    private readonly string _timelineLayoutMigrationMarker = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop", "capture-timeline-layout-v7.applied");
    private readonly string _compactProgressLayoutMigrationMarker = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop", "capture-progress-compact-v8.applied");
    private readonly string _captureCardSizesPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop", "capture-card-sizes.json");
    private readonly string _captureEventEvidenceSplitPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop", "capture-event-evidence-split.txt");
    private string _captureEventTablePreferencesPath = "";
    private string _captureTimelinePreferencesPath = "";
    private CaptureTimelinePreferences _captureTimelinePreferences = new();
    private string? _captureTimelineStateSessionId;
    private double _captureTimelinePendingLeftOffsetSeconds;
    private bool _captureTimelineRestorePending;
    private bool _captureTimelineStateRestoring;
    private double _captureTimelinePendingPlayheadOffsetSeconds;
    private bool _captureTimelinePlayheadRestorePending;
    private bool _captureTimelinePlayheadRestoring;
    private bool _captureTimelineMiddleDragging;
    private Point _captureTimelineMiddleDragStartPoint;
    private double _captureTimelineMiddleDragStartOffset;
    private readonly DispatcherTimer _captureTimelineStateSaveTimer;
    private Window? _captureTimelineOwnerWindow;
    private System.ComponentModel.CancelEventHandler? _captureTimelineWindowClosingHandler;
    private readonly ObservableCollection<CaptureRoiRegion> _roiRegions = [];
    private readonly ObservableCollection<CaptureRoiCharacterProfile> _runtimeRoiCharacterProfiles = [];
    private readonly Dictionary<string, Rectangle> _roiRectangles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Rectangle> _speakerRoiRectangles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Rectangle> _roiResizeHandles = new(StringComparer.Ordinal);
    private readonly string _roiConfigPath;
    private readonly string _runtimeSpeechDisplayPreferencesPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop", "capture-real-speech-display.json");
    private RuntimeSpeechDisplayPreferences _runtimeSpeechDisplayPreferences = new();
    private bool _syncingRuntimeSpeechOpacity;
    private bool _refreshing;
    private bool _syncingProjectVideoSelector;
    private string? _selectedProjectVideoId;
    private ProjectVideoProgressResponse? _projectVideoProgress;
    private bool _loaded;
    private bool _mediaOpened;
    private bool _mediaFailed;
    private bool _browserInitializing;
    private bool _browserDocumentReady;
    private bool _browserActive;
    private bool _browserUnavailable;
    private bool _browserPendingPlay;
    private bool _browserUsingLocalSource;
    private bool _browserHttpRetry;
    private bool _browserUsingProxy;
    private string? _browserSessionId;
    private string? _browserVideoPath;
    private string? _browserProxyPath;
    private string? _browserLastMeta;
    private string? _browserLastCaption;
    private string? _proxyBuildSessionId;
    private double _browserProxyStart;
    private CancellationTokenSource? _proxyBuildCancellation;
    private double _browserTime;
    private bool _runtimeRefreshing;
    private bool _runtimeInitialized;
    private bool _runtimeStartInProgress;
    private bool _runtimeResumeAvailable;
    private bool _runtimeNeedsWindowRebind;
    private bool _runtimeNeedsSourceRebind;
    private bool _runtimeRequireExplicitWindowSelection;
    private bool _runtimeRequireExplicitSourceSelection;
    private bool _refreshingRuntimeMonitors;
    private bool _captureDockLayoutsLoaded;
    private string? _pendingCaptureCardSizesJson;
    private string _runtimeState = "";
    private double? _runtimeCheckpointSourceTime;
    private string _runtimeSavedWindowTitle = "";
    private string _runtimeSavedProcessName = "";
    private string _runtimeCaptureSourceKind = "monitor";
    private RuntimeCaptureSource? _runtimeSavedCaptureSource;
    private DateTimeOffset _lastRuntimePreviewAt = DateTimeOffset.MinValue;
    private bool _isPlaying;
    private FfmpegPreviewPlayer _ffmpegPreview = null!;
    private bool _resumePreviewAfterSeek;
    private bool _previewFill;
    private bool _showCaptureCaptions = true;
    private bool _isSeeking;
    private bool _isBusy;
    private bool _youtubeSourceSelected;
    private bool _realCaptureSelected;
    private bool _roiDragging;
    private RoiDragMode _roiDragMode;
    private CaptureRoiRegion? _draggedRoi;
    private bool _draggingSpeakerRegion;
    private bool _markingSpeakerRegion;
    private string? _selectedRoiId;
    private int _runtimeRoiProfileLoadGeneration;
    private RuntimeOverlayWindow? _runtimeSetupOverlay;
    private Point _roiPointerStart;
    private Rect _roiOriginalRect;
    private Rect _roiCurrentRect;
    private double _naturalWidth;
    private double _naturalHeight;
    private double _previewDuration;
    private string? _loadedVideoPath;
    private CancellationTokenSource? _stillPreviewCancellation;
    private string? _previewSessionId;
    private string? _playbackEventsSessionId;
    private string? _runtimeSessionId;
    private DateTimeOffset _lastRuntimeTimelineRefreshAt = DateTimeOffset.MinValue;
    private RuntimeOverlayWindow? _runtimeOverlay;
    private CaptureSession? _runtimeResumeSession;
    private CaptureSession? _selectedSession;
    private ReviewEvent? _selectedCaptureEvent;
    private DataGrid _captureEventGrid = null!;
    private ICollectionView _captureEventGridView = null!;
    private ComboBox _captureEventSessionFilter = null!;
    private ComboBox _captureEventStatusFilter = null!;
    private ComboBox _captureEventCharacterFilter = null!;
    private ComboBox _captureEventEmotionFilter = null!;
    private TextBox _captureEventConfidenceFilter = null!;
    private Button _captureEventColumnsButton = null!;
    private StackPanel _captureEventBulkToolbar = null!;
    private TextBlock _captureEventBulkCount = null!;
    private Button _captureEventBulkAcceptButton = null!;
    private Button _captureEventBulkMergeButton = null!;
    private Button _captureEventBulkDiscardButton = null!;
    private DispatcherTimer _captureEventColumnSaveTimer = null!;
    private bool _captureEventColumnsRestoring;
    private bool _captureEventSessionFilterManuallyChanged;
    private bool _settingCaptureEventFilterOptions;
    private bool _captureEventGridSelectionUpdating;
    private bool _refreshingCaptureEventFilters;
    private bool _updatingCaptureEventSelectAll;
    private int _captureEventGridTotalCount;
    private readonly HashSet<string> _captureFineSweepEventIds = new(StringComparer.Ordinal);
    private Canvas _captureTimelineCanvas = null!;
    private ScrollViewer _captureTimelineScroll = null!;
    private TextBox _captureTimelineStepInput = null!;
    private Slider _captureTimelineNavigator = null!;
    private Rectangle? _captureTimelinePlayhead;
    private Canvas _captureTimelineNavigatorOverlay = null!;
    private Rectangle _captureTimelineNavigatorPlayhead = null!;
    private double _captureTimelinePixelsPerSecond = 2;
    private bool _captureTimelineFollowing;
    private bool _captureSelectionMovesPlayhead = true;
    private bool _captureActiveDialogueSelection;
    private Button? _captureFollowButton;
    private Button? _captureSelectionMovesPlayheadButton;
    private Button? _captureActiveDialogueButton;
    private bool _updatingCaptureNavigator;
    private readonly HashSet<string> _captureTimelineSelectedIds = new(StringComparer.Ordinal);
    private List<CaptureTimelineMarker> _captureTimelineMarkers = [];
    private enum CaptureTimelineEditMode { Move, ResizeStart, ResizeEnd }
    private IReadOnlyList<CaptureRoiCharacterProfile> _captureTimelineCharacterColors = [];
    private Image _captureEventImage = null!;
    private TextBlock _captureEventImageCaption = null!;
    private TextBlock _captureEventEvidenceCount = null!;
    private UniformGrid _captureEventImageThumbnails = null!;
    private RowDefinition _captureEventPreviewRow = null!;
    private RowDefinition _captureEventGalleryRow = null!;
    private double _captureEventEvidenceSplitRatio = 0.58;
    private CancellationTokenSource? _captureEventEvidenceLoad;
    private TextBlock _captureOriginalText = null!;
    private TextBlock _captureOriginalTextTooltipText = null!;
    private Button _captureOriginalTextButton = null!;
    private TextBox _captureCorrectedText = null!;
    private TextBox _captureCharacterSelector = null!;
    private Popup _captureCharacterOptionsPopup = null!;
    private StackPanel _captureCharacterOptionsList = null!;
    private TextBlock _captureEmotionDisplay = null!;
    private Button _captureEmotionButton = null!;
    private Button _captureEmotionValueButton = null!;
    private Popup _captureEmotionOptionsPopup = null!;
    private StackPanel _captureEmotionOptionsList = null!;
    private string _captureSelectedEmotion = "Normal";
    private Image _captureCharacterAvatarImage = null!;
    private TextBlock _captureCharacterAvatarFallback = null!;
    private TextBlock _captureReviewIdentity = null!;
    private TextBlock _captureReviewTimes = null!;
    private TextBlock _captureReviewConfidence = null!;
    private Button _captureMergePreviousButton = null!;
    private Button _captureMergeNextButton = null!;
    private Button _captureSplitButton = null!;
    private UniformGrid _captureReviewActions = null!;
    private readonly HashSet<string> _captureReviewSyncedRois = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deletedProjectVideoIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<CaptureRoiCharacterProfile>> _captureReviewCharactersByRoi = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImageSource?> _captureReviewCharacterPhotos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CaptureDetectedCharacter> _captureDetectedCharacterOverrides = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<CaptureReviewCharacterOption> _captureCurrentReviewCharacterOptions = [];
    private TextBlock _captureReviewMessage = null!;
    private TextBlock _captureProgressHeading = null!;
    private TextBlock _captureProjectStageStats = null!;
    private UniformGrid _captureProgressRuler = null!;
    private Canvas _captureProgressTrack = null!;
    private Button _capturePreviousBlockButton = null!;
    private ComboBox _captureBlockSelector = null!;
    private bool _syncingCaptureBlockSelector;
    private bool _applyingCaptureCardSize;
    private bool _captureCardSizesDirty;
    private CaptureVideoPlan? _captureVideoPlan;
    private List<CaptureProgressBlock> _captureProgressBlocks = [];
    private TextBlock _captureStageText = null!;
    private TextBlock _captureProcessingStats = null!;
    private ProgressBar _captureProcessingProgress = null!;
    private readonly List<(TextBlock Icon, TextBlock Label, TextBlock Status)> _capturePipelineSteps = [];
    private Button _captureFineSweepButton = null!;
    private TextBlock _captureFineSweepStatus = null!;
    private string? _captureFineSweepSessionId;
    private bool _captureFineSweepRefreshing;
    private TextBlock _captureEventHeading = null!;
    private TextBlock _captureEventDetailHeading = null!;
    private TextBlock _captureEventMetadata = null!;
    private TextBlock _captureEventOcrText = null!;
    private readonly Dictionary<string, TextBlock> _captureSessionMetricValues = new(StringComparer.Ordinal);
    private TextBlock _captureSessionDetail = null!;
    private TextBlock _captureSessionError = null!;
    private TextBlock _captureActivityStage = null!;
    private ProgressBar _captureSessionActivityProgress = null!;
    private TextBlock _captureActivitySummary = null!;
    private TextBlock _captureActivityFrame = null!;
    private TextBlock _captureActivityFramesReadLabel = null!;
    private TextBlock _captureActivityFramesRead = null!;
    private TextBlock _captureActivityFramesTotal = null!;
    private TextBlock _captureActivityFramesAnalyzed = null!;
    private TextBlock _captureActivityOcrCalls = null!;
    private TextBlock _captureActivityOcrFailures = null!;
    private TextBlock _captureActivityEvents = null!;
    private TextBlock _captureActivityDuplicates = null!;
    private TextBlock _captureActivityLastOcr = null!;
    private TextBlock _captureActivityHistory = null!;
    private TextBlock _captureDialogueGreenRatio = null!;
    private TextBlock _captureDialogueGreenPercent = null!;
    private ProgressBar _captureDialogueGreenProgress = null!;
    private Grid _captureDialogueStackedTrack = null!;
    private readonly Dictionary<string, TextBlock> _captureDialogueBreakdownValues = new(StringComparer.Ordinal);
    private TextBlock _captureDialogueTotal = null!;
    private TextBlock _captureDialogueCharacterCoverage = null!;
    private TextBlock _captureDialogueScope = null!;
    private readonly Action<string>? _captureModeChanged;
    private readonly CaptureMonitorState? _captureMonitorState;
    private string _projectLabel;

    public event PropertyChangedEventHandler? PropertyChanged;
    public string ProjectLabel { get => _projectLabel; private set => SetField(ref _projectLabel, value); }

    public CaptureView(DubSyncApiClient api, ProjectSummary project, string initialCaptureMode = "video",
        Action<string>? captureModeChanged = null, CaptureMonitorState? captureMonitorState = null)
    {
        _api = api;
        _project = project;
        _captureModeChanged = captureModeChanged;
        _captureMonitorState = captureMonitorState;
        _captureMonitorState?.SetProject(project.ProjectId, project.Name);
        _projectLabel = $"{project.Name}  ·  {project.GameTitle}";
        var safeProjectId = string.Concat(project.ProjectId.Select(character => char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '_'));
        _roiConfigPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop", $"roi-config-{safeProjectId}.json");
        _captureEventTablePreferencesPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop", $"capture-event-table-{safeProjectId}.json");
        _captureTimelinePreferencesPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop", $"capture-timeline-{safeProjectId}.json");
        _runtimeSpeechDisplayPreferences = LoadRuntimeSpeechDisplayPreferences();
        _captureTimelinePreferences = LoadCaptureTimelinePreferences();
        InitializeComponent();
        ApplyRuntimeSpeechDisplayPreferencesToControls();
        RuntimeSpeechOpacitySlider.ValueChanged += RuntimeSpeechOpacitySlider_ValueChanged;
        RuntimeSpeechConfirmModeSelector.SelectionChanged += RuntimeSpeechDisplaySelector_SelectionChanged;
        RuntimeSpeechDurationSelector.SelectionChanged += RuntimeSpeechDisplaySelector_SelectionChanged;
        LoadCaptureCardSizes();
        LoadCaptureEventEvidenceSplit();
        DockPaneTabPlacement.PlaceTabsAbove(VideoPanel);
        DockPaneTabPlacement.PlaceTabsAbove(RealCapturePanel);
        VideoPanel.PreviewMouseLeftButtonDown += CaptureDock_PreviewMouseLeftButtonDown;
        RealCapturePanel.PreviewMouseLeftButtonDown += CaptureDock_PreviewMouseLeftButtonDown;
        VideoPanel.PreviewMouseLeftButtonUp += CaptureDock_PreviewMouseLeftButtonUp;
        RealCapturePanel.PreviewMouseLeftButtonUp += CaptureDock_PreviewMouseLeftButtonUp;
        _ffmpegPreview = new FfmpegPreviewPlayer(Dispatcher, ShowFfmpegFrame, FfmpegPlaybackFinished);
        CreateSupplementalCapturePanels();
        _captureDockContents["capture-video-source"] = VideoSourcePanelContent;
        _captureDockContents["capture-video-roi"] = RoiPanelContent;
        _captureDockContents["capture-video-preview"] = VideoPreviewPanelContent;
        _captureDockContents["capture-video-sessions"] = VideoSessionsPanelContent;
        _captureDockContents["capture-video-progress"] = CaptureProjectProgressPanelContent;
        _captureDockContents["capture-video-processing"] = CaptureProcessingPanelContent;
        _captureDockContents["capture-video-timeline"] = CaptureTimelinePanelContent;
        _captureDockContents["capture-video-events"] = CaptureEventsPanelContent;
        _captureDockContents["capture-video-review"] = CaptureReviewPanelContent;
        _captureDockContents["capture-video-details"] = CaptureEventDetailsPanelContent;
        _captureDockContents["capture-video-session-status"] = CaptureSessionStatusPanelContent;
        _captureDockContents["capture-video-dialogue-status"] = CaptureDialogueStatusPanelContent;
        _captureDockContents["capture-real-settings"] = RuntimeSettingsPanelContent;
        _captureDockContents["capture-real-monitor"] = RuntimeMonitorPanelContent;
        _videoLayoutSerializer = CreateCaptureLayoutSerializer(VideoPanel);
        _realCaptureLayoutSerializer = CreateCaptureLayoutSerializer(RealCapturePanel);
        VideoPanel.Layout.Updated += VideoPanelLayout_Updated;
        RealCapturePanel.Layout.Updated += RealCapturePanelLayout_Updated;
        VideoPanel.LayoutChanged += CaptureDockManager_LayoutChanged;
        RealCapturePanel.LayoutChanged += CaptureDockManager_LayoutChanged;
        EnsureCapturePanelsAfterRestore(VideoPanel);
        EnsureVideoColumnArrangement(VideoPanel);
        EnsureVideoStatusPanelsInLeftColumn(VideoPanel);
        ApplyRecommendedCaptureLayout();
        _defaultVideoLayoutJson = SerializeCaptureLayoutToString(_videoLayoutSerializer);
        DataContext = this;
        SessionList.ItemsSource = _sessions;
        ProjectVideoSelector.ItemsSource = _projectVideoOptions;
        GameWindowSelector.ItemsSource = _runtimeWindows;
        RuntimeMonitorSelector.ItemsSource = _runtimeMonitors;
        RuntimeColorRulesList.ItemsSource = _runtimeCharacterColorRules;
        RuntimeCharacterVoiceList.ItemsSource = _runtimeRoiCharacterProfiles;
        RoiRegionsList.ItemsSource = _roiRegions;
        RuntimeRoiSelector.ItemsSource = _roiRegions;
        _api.SetProjectScope(project.ProjectId);
        LoadRoiConfiguration();
        RuntimeSourceSelector.SelectionChanged += RuntimeSourceSelector_SelectionChanged;
        _runtimeCaptureSourceKind = (RuntimeSourceSelector.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "monitor";
        UpdateRuntimeSourcePanels();
        LanguageInput.Text = string.IsNullOrWhiteSpace(project.CaptureLanguage) ? "en" : project.CaptureLanguage;
        RuntimeLanguageInput.Text = LanguageInput.Text;
        SetVideoSourceMode(youtube: false);
        SetCaptureModeVisuals(string.Equals(initialCaptureMode, "real", StringComparison.OrdinalIgnoreCase));
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _pollTimer.Tick += async (_, _) =>
        {
            if (!_refreshing && _sessions.Any(session => session.IsRunning))
                await RefreshSessionsAsync(false);
            else if (!_sessions.Any(session => session.IsRunning))
                _pollTimer.Stop();
        };
        _fineSweepPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _fineSweepPollTimer.Tick += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_captureFineSweepSessionId))
                await RefreshCaptureFineSweepAsync(_captureFineSweepSessionId);
        };
        _playerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _playerTimer.Tick += (_, _) => UpdatePlayerPosition();
        _runtimePollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1250) };
        _runtimePollTimer.Tick += async (_, _) => await RefreshRuntimeStatusAsync();
        _runtimeSpeechPreferenceSaveTimer.Tick += (_, _) =>
        {
            _runtimeSpeechPreferenceSaveTimer.Stop();
            SaveRuntimeSpeechDisplayPreferences();
        };
        _captureLayoutSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _captureLayoutSaveTimer.Tick += (_, _) =>
        {
            _captureLayoutSaveTimer.Stop();
            SaveCaptureDockLayouts();
        };
        _captureTimelineStateSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _captureTimelineStateSaveTimer.Tick += (_, _) =>
        {
            _captureTimelineStateSaveTimer.Stop();
            SaveCaptureTimelinePreferences();
        };
        Unloaded += CaptureView_Unloaded;
        PlaybackSpeed.SelectedIndex = 1;
        UpdateRoiOverlay();
        UpdateSourceActionAvailability();
    }

    private UIElement CaptureProjectProgressPanelContent { get; set; } = null!;
    private UIElement CaptureProcessingPanelContent { get; set; } = null!;
    private UIElement CaptureTimelinePanelContent { get; set; } = null!;
    private UIElement CaptureEventsPanelContent { get; set; } = null!;
    private UIElement CaptureReviewPanelContent { get; set; } = null!;
    private UIElement CaptureEventDetailsPanelContent { get; set; } = null!;
    private UIElement CaptureSessionStatusPanelContent { get; set; } = null!;
    private UIElement CaptureDialogueStatusPanelContent { get; set; } = null!;

    private void CreateSupplementalCapturePanels()
    {
        _captureProgressHeading = new TextBlock { Text = "Carregando blocos…", FontSize = 9, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        _capturePreviousBlockButton = new Button { Content = "↶", Width = 24, Height = 22, FontSize = 12, Padding = new Thickness(0), IsEnabled = false, ToolTip = "Abrir o bloco anterior desta sequência" };
        System.Windows.Automation.AutomationProperties.SetName(_capturePreviousBlockButton, "Bloco anterior");
        _capturePreviousBlockButton.Click += CapturePreviousBlock_Click;
        _captureBlockSelector = new ComboBox { MinHeight = 22, MaxHeight = 22, FontSize = 10, Padding = new Thickness(5, 1, 3, 1), ToolTip = "Escolha um bloco salvo para carregar a prévia, diálogos e revisão" };
        _captureBlockSelector.SelectionChanged += CaptureBlockSelector_SelectionChanged;
        var progressControls = new Grid();
        progressControls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        progressControls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        progressControls.Children.Add(_captureBlockSelector);
        _capturePreviousBlockButton.Margin = new Thickness(4, 0, 0, 0);
        Grid.SetColumn(_capturePreviousBlockButton, 1); progressControls.Children.Add(_capturePreviousBlockButton);
        _captureProgressRuler = new UniformGrid { Columns = 5, Margin = new Thickness(0, 3, 0, 1) };
        _captureProgressTrack = new Canvas { Height = 17, Background = Brush("#0B1625"), ClipToBounds = true, Cursor = Cursors.Arrow };
        _captureProgressTrack.SizeChanged += (_, _) => DrawCaptureProjectProgress();
        _captureProjectStageStats = new TextBlock { Text = "Carregando indicadores…", FontSize = 9, Foreground = Brush("#91A9BF"), HorizontalAlignment = HorizontalAlignment.Right, TextAlignment = TextAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0, 0, 0) };
        var progressSummary = new Grid { Margin = new Thickness(0, 3, 0, 0) };
        progressSummary.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        progressSummary.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        progressSummary.Children.Add(_captureProgressHeading);
        Grid.SetColumn(_captureProjectStageStats, 1); progressSummary.Children.Add(_captureProjectStageStats);
        CaptureProjectProgressPanelContent = BuildCaptureCard("", Stack(progressControls, _captureProgressRuler, _captureProgressTrack, progressSummary), 6);
        ((FrameworkElement)CaptureProjectProgressPanelContent).MinHeight = 82;

        _captureStageText = new TextBlock { Text = "Selecione um bloco para ver o processamento.", FontSize = 9, FontWeight = FontWeights.SemiBold, Foreground = Brush("#D7E2EF"), TextTrimming = TextTrimming.CharacterEllipsis };
        _captureProcessingProgress = new ProgressBar { Minimum = 0, Maximum = 100, Height = 5, Margin = new Thickness(0, 4, 0, 3), Background = Brush("#263A52"), Foreground = Brush("#4AA3FF") };
        _captureProcessingStats = new TextBlock { Text = "Aguardando sessão selecionada.", FontSize = 8, Foreground = Brush("#A9BACD"), TextTrimming = TextTrimming.CharacterEllipsis };
        _captureFineSweepButton = new Button
        {
            Content = "◉  Passar pente fino neste bloco",
            Padding = new Thickness(6, 3, 6, 3),
            FontSize = 8,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = Brush("#17263A"),
            BorderBrush = Brush("#344B66"),
            Foreground = Brush("#D7E2EF"),
            ToolTip = "Reler visualmente o bloco concluído e marcar divergências sem alterar os textos salvos.",
            Visibility = Visibility.Collapsed
        };
        _captureFineSweepButton.Click += CaptureFineSweep_Click;
        _captureFineSweepStatus = new TextBlock { FontSize = 8, Foreground = Brush("#A9BACD"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var fineSweepActions = new Grid { Margin = new Thickness(0, 3, 0, 1) };
        fineSweepActions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fineSweepActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fineSweepActions.Children.Add(_captureFineSweepButton);
        Grid.SetColumn(_captureFineSweepStatus, 1);
        _captureFineSweepStatus.Margin = new Thickness(6, 0, 0, 0);
        fineSweepActions.Children.Add(_captureFineSweepStatus);
        var captureProcessingBody = Stack(_captureStageText, _captureProcessingProgress, _captureProcessingStats, fineSweepActions);
        BuildCapturePipelineRows(captureProcessingBody);
        CaptureProcessingPanelContent = BuildCaptureCard("SEGMENTO E PROCESSAMENTO", captureProcessingBody, 10);

        CaptureSessionStatusPanelContent = BuildCaptureCard("", BuildCaptureSessionStatusBody(), 8);
        CaptureDialogueStatusPanelContent = BuildCaptureCard("", BuildCaptureDialogueStatusBody(), 8);

        _captureTimelineCanvas = new Canvas { Height = 74, Width = 1100, Background = Brush("#0B1421"), ClipToBounds = false };
        _captureTimelineCanvas.SizeChanged += (_, _) => DrawCaptureTimeline();
        _captureTimelineCanvas.MouseLeftButtonUp += CaptureTimelineCanvas_Click;
        _captureTimelineScroll = new ScrollViewer
        {
            Content = _captureTimelineCanvas,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            ToolTip = "Segure e arraste com o botão central do mouse para mover a timeline na horizontal."
        };
        _captureTimelineScroll.Loaded += (_, _) =>
        {
            _captureTimelineScroll.ApplyTemplate();
            if (_captureTimelineScroll.Template?.FindName("PART_HorizontalScrollBar", _captureTimelineScroll) is ScrollBar horizontalBar)
            {
                horizontalBar.Height = 9;
                horizontalBar.MinHeight = 9;
            }
        };
        _captureTimelineScroll.ScrollChanged += (_, _) =>
        {
            SyncCaptureTimelineNavigator();
            ScheduleSaveCaptureTimelinePreferences();
        };
        _captureTimelineScroll.PreviewMouseDown += CaptureTimelineScroll_PreviewMouseDown;
        _captureTimelineScroll.PreviewMouseMove += CaptureTimelineScroll_PreviewMouseMove;
        _captureTimelineScroll.PreviewMouseUp += CaptureTimelineScroll_PreviewMouseUp;
        _captureTimelineScroll.LostMouseCapture += CaptureTimelineScroll_LostMouseCapture;
        _captureTimelineStepInput = new TextBox { Text = "1", Width = 42, Height = 22, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "Passo de deslocamento dos pinos em segundos" };
        var timelineActions = new WrapPanel { Margin = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var timelineLegend = new TextBlock { FontSize = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 3, 0) };
        foreach (var (label, color) in new[] { ("● Confirmado  ", "#28C889"), ("● Pendente  ", "#8D9CAD") })
            timelineLegend.Inlines.Add(new System.Windows.Documents.Run(label) { Foreground = Brush(color) });
        timelineActions.Children.Add(timelineLegend);
        timelineActions.Children.Add(CaptureTimelineButton("＋ Áudio", "Marcar início de áudio na posição atual do player", async (_, _) => await AddCaptureAudioMarkerAsync()));
        timelineActions.Children.Add(CaptureTimelineButton("＋ Diálogo", "Adicionar um diálogo manualmente ao bloco", async (_, _) => await AddCaptureDialogueAsync()));
        timelineActions.Children.Add(CaptureTimelineButton("⧉ Duplicar", "Duplicar a fala selecionada na posição do player", async (_, _) => await DuplicateCaptureDialogueAsync()));
        timelineActions.Children.Add(CaptureTimelineButton("◉ OCR", "Refazer OCR no quadro atual do player quando o playhead estiver dentro da fala selecionada.", async (_, _) => await RetryCaptureEventOcrAsync()));
        _captureFollowButton = CaptureTimelineButton("◎ Seguir falas", "Manter a posição atual visível na linha do tempo durante a reprodução", (_, _) =>
        {
            _captureTimelineFollowing = !_captureTimelineFollowing;
            UpdateCaptureTimelineFollowButton();
            SetStatus(_captureTimelineFollowing ? "A timeline seguirá as falas durante a reprodução." : "Seguimento automático desativado.");
        });
        timelineActions.Children.Add(_captureFollowButton);
        _captureSelectionMovesPlayheadButton = CaptureTimelineButton("● Seleção move", "Marcado: ao selecionar uma legenda, mover o playhead para o início dela. Desmarcado: a seleção não move o playhead; clique em uma área vazia da timeline para reposicioná-lo.", (_, _) =>
        {
            _captureSelectionMovesPlayhead = !_captureSelectionMovesPlayhead;
            UpdateCaptureSelectionMovesPlayheadButton();
            SetStatus(_captureSelectionMovesPlayhead
                ? "Selecionar uma legenda moverá o playhead para o início dela."
                : "Selecionar uma legenda não moverá o playhead; clique em uma área vazia da timeline para reposicioná-lo.");
        });
        timelineActions.Children.Add(_captureSelectionMovesPlayheadButton);
        _captureActiveDialogueButton = CaptureTimelineButton("◎ Playhead seleciona", "Selecionar a legenda sob o playhead enquanto ela estiver ativa; limpar a seleção quando o playhead sair do intervalo.", (_, _) =>
        {
            _captureActiveDialogueSelection = !_captureActiveDialogueSelection;
            UpdateCaptureActiveDialogueButton();
            SetStatus(_captureActiveDialogueSelection
                ? "Seleção automática da legenda sob o playhead ativada."
                : "Seleção automática da legenda desativada.");
            UpdatePlaybackCaption(_browserActive ? _browserTime : _mediaOpened ? VideoPlayer.Position.TotalSeconds : PlayerTimeline.Value);
        });
        timelineActions.Children.Add(_captureActiveDialogueButton);
        UpdateCaptureTimelineFollowButton();
        UpdateCaptureSelectionMovesPlayheadButton();
        UpdateCaptureActiveDialogueButton();
        var timelineTools = new WrapPanel { Margin = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        timelineTools.Children.Add(CaptureTimelineButton("‹", "Ir para a fala anterior", (_, _) => NavigateCaptureDialogue(-1)));
        timelineTools.Children.Add(CaptureTimelineButton("←", "Mover os pinos selecionados para a esquerda pelo passo informado", async (_, _) => await MoveCapturePinsAsync(-CaptureTimelineStep())));
        timelineTools.Children.Add(new TextBlock { Text = "Passo", VerticalAlignment = VerticalAlignment.Center, FontSize = 9, Margin = new Thickness(8, 0, 4, 0) });
        timelineTools.Children.Add(_captureTimelineStepInput);
        timelineTools.Children.Add(new TextBlock { Text = "s", VerticalAlignment = VerticalAlignment.Center, FontSize = 9, Margin = new Thickness(3, 0, 0, 0) });
        timelineTools.Children.Add(CaptureTimelineButton("→", "Mover os pinos selecionados para a direita pelo passo informado", async (_, _) => await MoveCapturePinsAsync(CaptureTimelineStep())));
        timelineTools.Children.Add(CaptureTimelineButton("›", "Ir para a próxima fala", (_, _) => NavigateCaptureDialogue(1)));
        timelineTools.Children.Add(CaptureTimelineButton("☷ Selecionar todos", "Selecionar ou desmarcar todas as falas deste bloco", (_, _) => ToggleCapturePinSelection()));
        timelineTools.Children.Add(CaptureZoomButton(false, (_, _) => ZoomCaptureTimeline(0.8)));
        timelineTools.Children.Add(CaptureTimelineButton("⛶", "Ajustar o bloco inteiro à largura do painel", (_, _) => FitCaptureTimeline()));
        timelineTools.Children.Add(CaptureZoomButton(true, (_, _) => ZoomCaptureTimeline(1.25)));
        foreach (var button in timelineActions.Children.OfType<Button>().Concat(timelineTools.Children.OfType<Button>()))
        {
            button.Padding = new Thickness(4, 1, 4, 1);
            button.Margin = new Thickness(1, 0, 1, 0);
            button.FontSize = 8.5;
            button.MinHeight = 22;
        }
        var timelineToolbar = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        timelineToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        timelineToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        timelineToolbar.Children.Add(timelineTools);
        Grid.SetColumn(timelineActions, 1);
        timelineToolbar.Children.Add(timelineActions);
        _captureTimelineNavigator = new Slider { Minimum = 0, Maximum = 1, Value = 0, Margin = new Thickness(0), Height = 12, ToolTip = "Navegar pela duração completa do bloco" };
        _captureTimelineNavigator.ValueChanged += CaptureTimelineNavigator_Changed;
        _captureTimelineNavigatorOverlay = new Canvas { IsHitTestVisible = false, Height = 14 };
        _captureTimelineNavigatorPlayhead = new Rectangle { Width = 2, Height = 12, Fill = Brush("#3BA3FF"),
            Stroke = Brush("#D5F0FF"), StrokeThickness = 0.5, IsHitTestVisible = false };
        _captureTimelineNavigatorOverlay.Children.Add(_captureTimelineNavigatorPlayhead);
        _captureTimelineNavigatorOverlay.SizeChanged += (_, _) => UpdateCaptureTimelineNavigatorPlayhead();
        var timelineOverview = new Grid { Height = 14, Margin = new Thickness(0) };
        timelineOverview.Children.Add(_captureTimelineNavigator);
        timelineOverview.Children.Add(_captureTimelineNavigatorOverlay);
        CaptureTimelinePanelContent = BuildCaptureCard("", new ScrollViewer
        {
            Content = Stack(timelineToolbar, _captureTimelineScroll, timelineOverview),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        }, 6);

        _captureEventGrid = new DataGrid
        {
            AutoGenerateColumns = false, CanUserResizeColumns = true, CanUserReorderColumns = true, CanUserSortColumns = true,
            IsReadOnly = false, SelectionMode = DataGridSelectionMode.Single, SelectionUnit = DataGridSelectionUnit.FullRow,
            HeadersVisibility = DataGridHeadersVisibility.Column, RowHeaderWidth = 0, RowHeight = 30,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, HorizontalGridLinesBrush = Brush("#23354B"),
            Background = Brush("#0C1523"), Foreground = Brush("#E5EDF7"), BorderThickness = new Thickness(0), MinHeight = 150,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_captureEventGrid, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(_captureEventGrid, ScrollBarVisibility.Auto);
        _captureEventGrid.RowStyle = new Style(typeof(DataGridRow));
        _captureEventGrid.RowStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brush("#101B2A")));
        _captureEventGrid.RowStyle.Setters.Add(new Setter(Control.ForegroundProperty, Brush("#E5EDF7")));
        _captureEventGrid.RowStyle.Setters.Add(new Setter(Control.BorderBrushProperty, Brush("#23354B")));
        _captureEventGrid.RowStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0, 0, 0, 1)));
        _captureEventGrid.CellStyle = new Style(typeof(DataGridCell));
        _captureEventGrid.CellStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        _captureEventGrid.CellStyle.Setters.Add(new Setter(Control.ForegroundProperty, Brush("#E5EDF7")));
        _captureEventGrid.CellStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        _captureEventGrid.CellStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(6, 0, 6, 0)));
        _captureEventGrid.Resources.Add(typeof(ScrollBar), (Style)Resources["CaptureEventGridScrollBarStyle"]);
        _captureEventGrid.ColumnHeaderStyle = new Style(typeof(DataGridColumnHeader));
        _captureEventGrid.ColumnHeaderStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brush("#19283C")));
        _captureEventGrid.ColumnHeaderStyle.Setters.Add(new Setter(Control.ForegroundProperty, Brush("#B9CBE0")));
        _captureEventGrid.ColumnHeaderStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 7, 8, 7)));
        _captureEventGrid.ColumnHeaderStyle.Setters.Add(new Setter(DataGridColumnHeader.SeparatorBrushProperty, Brush("#35516F")));
        _captureEventGrid.ColumnHeaderStyle.Setters.Add(new Setter(DataGridColumnHeader.SeparatorVisibilityProperty, Visibility.Visible));
        _captureEventGrid.ColumnHeaderStyle.Setters.Add(new Setter(Control.TemplateProperty, CreateCaptureEventColumnHeaderTemplate()));
        var selectVisibleEvents = new CheckBox { ToolTip = "Selecionar ou limpar todos os eventos visíveis com os filtros atuais", HorizontalAlignment = HorizontalAlignment.Center };
        selectVisibleEvents.IsThreeState = true;
        selectVisibleEvents.Checked += (_, _) => { if (!_updatingCaptureEventSelectAll) SetVisibleCaptureEventsSelected(true); };
        selectVisibleEvents.Unchecked += (_, _) => { if (!_updatingCaptureEventSelectAll) SetVisibleCaptureEventsSelected(false); };
        _captureEventGrid.Columns.Add(new DataGridCheckBoxColumn
        {
            Header = selectVisibleEvents, Binding = new Binding(nameof(ReviewEvent.IsSelectedInCaptureList)) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged },
            Width = 38, MinWidth = 38, CanUserResize = false, CanUserSort = false, IsReadOnly = false, SortMemberPath = "select"
        });
        _captureEventGrid.Columns.Add(EventColumn("#", nameof(ReviewEvent.Sequence), 48, "number", "00"));
        _captureEventGrid.Columns.Add(EventColumn("Ocorrência", nameof(ReviewEvent.OccurrenceShortLabel), 108, "occurrence", toolTipPath: nameof(ReviewEvent.OccurrenceLabel)));
        _captureEventGrid.Columns.Add(EventColumn("Início", nameof(ReviewEvent.StartPreciseLabel), 88, "start"));
        _captureEventGrid.Columns.Add(EventColumn("Fim", nameof(ReviewEvent.EndPreciseLabel), 88, "end"));
        _captureEventGrid.Columns.Add(EventColumn("Duração", nameof(ReviewEvent.DurationLabel), 64, "duration"));
        _captureEventGrid.Columns.Add(EventColumn("Texto (OCR)", nameof(ReviewEvent.TextForList), new DataGridLength(1, DataGridLengthUnitType.Star), 180, "text", toolTipPath: nameof(ReviewEvent.OriginalText)));
        _captureEventGrid.Columns.Add(CaptureEventCharacterColumn());
        _captureEventGrid.Columns.Add(EventColumn("Emoção", nameof(ReviewEvent.Emotion), 100, "emotion"));
        _captureEventGrid.Columns.Add(EventColumn("Conf.", nameof(ReviewEvent.ConfidenceDecimalLabel), 64, "confidence"));
        _captureEventGrid.Columns.Add(CaptureEventStatusColumn());
        _captureEventGridView = CollectionViewSource.GetDefaultView(_captureEventGridEvents);
        _captureEventGridView.Filter = CaptureEventMatchesFilters;
        _captureEventGrid.ItemsSource = _captureEventGridView;
        _captureEventGrid.SelectionChanged += CaptureEvent_SelectionChanged;
        _captureEventGrid.LoadingRow += CaptureEventGrid_LoadingRow;
        _captureEventGrid.PreviewMouseDoubleClick += CaptureEventGrid_PreviewMouseDoubleClick;
        _captureEventColumnSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _captureEventColumnSaveTimer.Tick += (_, _) => { _captureEventColumnSaveTimer.Stop(); SaveCaptureEventColumnPreferences(); };
        _captureEventGrid.ColumnReordered += (_, _) => ScheduleCaptureEventColumnSave();
        foreach (var column in _captureEventGrid.Columns)
            DependencyPropertyDescriptor.FromProperty(DataGridColumn.WidthProperty, typeof(DataGridColumn))?.AddValueChanged(column, (_, _) => ScheduleCaptureEventColumnSave());
        LoadCaptureEventColumnPreferences();

        _captureEventHeading = new TextBlock { Text = "Carregando eventos do projeto…", FontSize = 10, Foreground = Brush("#A9BACD"), VerticalAlignment = VerticalAlignment.Center };
        _captureEventColumnsButton = new Button { Content = "☷ Colunas", Padding = new Thickness(8, 4, 8, 4), FontSize = 10, Margin = new Thickness(4, 0, 0, 0), ToolTip = "Ocultar, restaurar e reorganizar colunas" };
        _captureEventColumnsButton.Click += CaptureEventColumnsButton_Click;
        var refreshEvents = new Button { Content = "↻ Atualizar", Padding = new Thickness(8, 4, 8, 4), FontSize = 10, HorizontalAlignment = HorizontalAlignment.Right };
        refreshEvents.Click += async (_, _) => await RefreshCaptureEventGridAsync();
        var eventHeaderLine = new DockPanel { LastChildFill = true };
        var eventHeaderActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        eventHeaderActions.Children.Add(refreshEvents);
        eventHeaderActions.Children.Add(_captureEventColumnsButton);
        DockPanel.SetDock(eventHeaderActions, Dock.Right);
        eventHeaderLine.Children.Add(eventHeaderActions);
        eventHeaderLine.Children.Add(_captureEventHeading);
        _captureEventSessionFilter = CreateCaptureEventFilterCombo("Todas as sessões", "Arquivo / sessão: escolha de qual arquivo ou bloco os eventos serão exibidos.");
        _captureEventStatusFilter = CreateCaptureEventFilterCombo("Todos os status", "Status: filtre por pendentes, baixa confiança, divergências, confirmados, corrigidos ou descartados.");
        _captureEventCharacterFilter = CreateCaptureEventFilterCombo("Todos os personagens", "Personagem: exiba apenas as falas atribuídas ao personagem escolhido.");
        _captureEventEmotionFilter = CreateCaptureEventFilterCombo("Todas as emoções", "Emoção: exiba apenas as falas marcadas com a emoção escolhida.");
        _captureEventConfidenceFilter = new TextBox { Width = 56, Height = 28, Text = "0", VerticalContentAlignment = VerticalAlignment.Center, ToolTip = CreateCaptureEventFilterToolTip("Confiança mínima: oculte falas com valor de confiança OCR abaixo do número informado (0 a 1).") };
        ToolTipService.SetPlacement(_captureEventConfidenceFilter, PlacementMode.Top);
        ToolTipService.SetInitialShowDelay(_captureEventConfidenceFilter, 250);
        ToolTipService.SetBetweenShowDelay(_captureEventConfidenceFilter, 0);
        _captureEventSessionFilter.SelectionChanged += (_, _) => { if (!_settingCaptureEventFilterOptions) _captureEventSessionFilterManuallyChanged = true; RefreshCaptureEventFilters(); };
        _captureEventStatusFilter.SelectionChanged += (_, _) => RefreshCaptureEventFilters();
        _captureEventCharacterFilter.SelectionChanged += (_, _) => RefreshCaptureEventFilters();
        _captureEventEmotionFilter.SelectionChanged += (_, _) => RefreshCaptureEventFilters();
        _captureEventConfidenceFilter.TextChanged += (_, _) => RefreshCaptureEventFilters();
        var eventFilters = new WrapPanel { Margin = new Thickness(0, 5, 0, 0) };
        eventFilters.Children.Add(_captureEventSessionFilter);
        eventFilters.Children.Add(_captureEventStatusFilter);
        eventFilters.Children.Add(_captureEventCharacterFilter);
        eventFilters.Children.Add(_captureEventEmotionFilter);
        eventFilters.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Children = { new TextBlock { Text = "Conf. ≥", Foreground = Brush("#A9BACD"), FontSize = 9, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(5, 0, 4, 0) }, _captureEventConfidenceFilter }
        });
        var eventHeader = Stack(eventHeaderLine, eventFilters);
        var eventContent = new Grid();
        eventContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        eventContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        eventContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        eventContent.Children.Add(eventHeader);
        Grid.SetRow(_captureEventGrid, 1);
        eventContent.Children.Add(_captureEventGrid);
        _captureEventBulkToolbar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 5, 0, 0), Visibility = Visibility.Collapsed };
        _captureEventBulkCount = new TextBlock { Text = "0 selecionados", Foreground = Brush("#B9CBE0"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        _captureEventBulkAcceptButton = CreateCaptureEventBulkButton("✓ Confirmar selecionados", "#158C60");
        _captureEventBulkMergeButton = CreateCaptureEventBulkButton("⇄ Unir selecionados", "#315476");
        _captureEventBulkDiscardButton = CreateCaptureEventBulkButton("× Remover selecionados", "#9E3747");
        _captureEventBulkAcceptButton.Click += async (_, _) => await RunCaptureEventBulkActionAsync("api/events/bulk-accept", "eventos confirmados");
        _captureEventBulkMergeButton.Click += async (_, _) => await MergeSelectedCaptureEventsAsync();
        _captureEventBulkDiscardButton.Click += async (_, _) => await DiscardSelectedCaptureEventsAsync();
        _captureEventBulkToolbar.Children.Add(_captureEventBulkCount);
        _captureEventBulkToolbar.Children.Add(_captureEventBulkAcceptButton);
        _captureEventBulkToolbar.Children.Add(_captureEventBulkMergeButton);
        _captureEventBulkToolbar.Children.Add(_captureEventBulkDiscardButton);
        Grid.SetRow(_captureEventBulkToolbar, 2);
        eventContent.Children.Add(_captureEventBulkToolbar);
        CaptureEventsPanelContent = BuildCaptureCard("LISTA DE EVENTOS", eventContent, 7);

        _captureOriginalText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        _captureOriginalTextTooltipText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, MaxWidth = 410,
            Foreground = Brush("#E5EDF7")
        };
        var originalTextTooltip = new ToolTip
        {
            Content = new ScrollViewer
            {
                Content = _captureOriginalTextTooltipText,
                MaxHeight = 220, MaxWidth = 420,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            },
            Background = Brush("#101B2A"), Foreground = Brush("#E5EDF7"),
            BorderBrush = Brush("#344660"), BorderThickness = new Thickness(1),
            Padding = new Thickness(8)
        };
        _captureOriginalTextButton = new Button
        {
            Content = "ⓘ", Width = 27, MinWidth = 27, MaxWidth = 27, Height = 27,
            Padding = new Thickness(0), FontSize = 12, FontWeight = FontWeights.SemiBold,
            Background = Brush("#17283D"), BorderBrush = Brush("#344660"), Foreground = Brush("#C8D5E4"),
            ToolTip = originalTextTooltip
        };
        ToolTipService.SetInitialShowDelay(_captureOriginalTextButton, 350);
        ToolTipService.SetShowDuration(_captureOriginalTextButton, 30000);
        ToolTipService.SetPlacement(_captureOriginalTextButton, PlacementMode.Mouse);
        _captureOriginalTextButton.Click += (_, _) =>
            ShowCaptureReviewTextDialog("Texto original (OCR)", _captureOriginalText.Text, editable: false, out _);
        _captureCorrectedText = new TextBox
        {
            MinHeight = 27, MaxHeight = 27, FontSize = 10, Padding = new Thickness(7, 2, 5, 2),
            TextWrapping = TextWrapping.NoWrap, AcceptsReturn = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            Cursor = Cursors.IBeam,
            ToolTip = "Texto corrigido que será gravado para esta fala."
        };
        var correctedTextInput = new Grid();
        correctedTextInput.ColumnDefinitions.Add(new ColumnDefinition());
        correctedTextInput.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(29) });
        var correctedTextDisplay = new Border
        {
            Background = Brush("#0B1421"), BorderBrush = Brush("#344660"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5), Padding = new Thickness(1), Child = _captureCorrectedText,
            VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.IBeam
        };
        correctedTextInput.Children.Add(correctedTextDisplay);
        var expandCorrectedTextButton = new Button
        {
            Content = "↗", MinWidth = 27, MaxWidth = 27, MinHeight = 27, MaxHeight = 27,
            Padding = new Thickness(0), Margin = new Thickness(2, 0, 0, 0), FontSize = 11,
            Background = Brush("#17283D"), BorderBrush = Brush("#344660"), Foreground = Brush("#D7E2EF"),
            ToolTip = "Abrir o texto processado em um editor maior"
        };
        Grid.SetColumn(expandCorrectedTextButton, 1);
        correctedTextInput.Children.Add(expandCorrectedTextButton);
        expandCorrectedTextButton.Click += (_, _) =>
        {
            if (ShowCaptureReviewTextDialog("Texto processado / corrigido", _captureCorrectedText.Text, editable: true, out var text))
                _captureCorrectedText.Text = text;
        };
        _captureCharacterSelector = new TextBox
        {
            MinHeight = 25, MaxHeight = 25, FontSize = 10, Padding = new Thickness(6, 2, 4, 2),
            BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "Selecione um personagem pela seta ou digite um nome."
        };
        _captureCharacterSelector.TextChanged += (_, _) =>
        {
            var option = _captureCurrentReviewCharacterOptions.FirstOrDefault(candidate =>
                SameCaptureCharacterName(candidate.Label, _captureCharacterSelector.Text));
            ApplyCaptureReviewCharacter(option);
        };
        _captureEmotionDisplay = new TextBlock
        {
            Text = "Normal", FontSize = 10, Foreground = Brush("#D7E2EF"),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(6, 0, 4, 0), IsHitTestVisible = false,
            TextAlignment = TextAlignment.Left, TextTrimming = TextTrimming.CharacterEllipsis
        };
        _captureReviewMessage = new TextBlock
        {
            Text = "Alterações salvas no banco deste projeto.", FontSize = 8,
            Foreground = Brush("#91A9BF"), TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
        };
        _captureReviewIdentity = new TextBlock
        {
            Text = "Selecione uma fala na lista ou na timeline", FontSize = 10, FontWeight = FontWeights.SemiBold,
            Foreground = Brush("#D7E2EF"), VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _captureReviewTimes = new TextBlock
        {
            Text = "Início — · Fim —", FontSize = 9, Foreground = Brush("#A9BACD"),
            VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right,
            Margin = new Thickness(8, 0, 10, 0)
        };
        _captureReviewConfidence = new TextBlock
        {
            Text = "Confiança OCR  —", FontSize = 9, Foreground = Brush("#A9BACD"),
            VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right
        };
        var reviewHeader = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        reviewHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        reviewHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        reviewHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        reviewHeader.Children.Add(_captureReviewIdentity);
        Grid.SetColumn(_captureReviewTimes, 1);
        reviewHeader.Children.Add(_captureReviewTimes);
        Grid.SetColumn(_captureReviewConfidence, 2);
        reviewHeader.Children.Add(_captureReviewConfidence);

        var reviewContent = new Grid();
        reviewContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        reviewContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        reviewContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        reviewContent.Children.Add(reviewHeader);

        var reviewFields = new Grid { Margin = new Thickness(0, 1, 0, 0) };
        reviewFields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(31) });
        reviewFields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.8, GridUnitType.Star) });
        reviewFields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
        reviewFields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.55, GridUnitType.Star) });
        _captureOriginalTextButton.VerticalAlignment = VerticalAlignment.Bottom;
        reviewFields.Children.Add(_captureOriginalTextButton);
        var correctedLabel = Labelled("Texto processado / corrigido", correctedTextInput);
        Grid.SetColumn(correctedLabel, 1);
        reviewFields.Children.Add(correctedLabel);
        var characterField = new Grid();
        characterField.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        characterField.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        characterField.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        characterField.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(27) });
        var avatar = new Grid { Width = 26, Height = 26, Margin = new Thickness(0, 3, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        var avatarFrame = new Border { Background = Brush("#263A52"), CornerRadius = new CornerRadius(13), ClipToBounds = true };
        _captureCharacterAvatarFallback = new TextBlock
        {
            Text = "\uE77B", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14,
            Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _captureCharacterAvatarImage = new Image { Stretch = System.Windows.Media.Stretch.UniformToFill, Visibility = Visibility.Collapsed };
        avatar.Children.Add(avatarFrame);
        avatar.Children.Add(_captureCharacterAvatarFallback);
        avatar.Children.Add(_captureCharacterAvatarImage);
        characterField.Children.Add(avatar);
        Grid.SetColumn(_captureCharacterSelector, 2);
        var characterInputFrame = new Border
        {
            Background = Brush("#0B1421"), BorderBrush = Brush("#344660"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 3, 0, 0),
            Child = _captureCharacterSelector
        };
        Grid.SetColumn(characterInputFrame, 2);
        characterField.Children.Add(characterInputFrame);
        var characterOptionsButton = new Button
        {
            Content = "▾", MinWidth = 25, MaxWidth = 25, MinHeight = 25, MaxHeight = 25,
            Padding = new Thickness(0), Margin = new Thickness(0, 3, 0, 0), FontSize = 10,
            Background = Brush("#17283D"), BorderBrush = Brush("#344660"), Foreground = Brush("#D7E2EF"),
            ToolTip = "Mostrar os personagens cadastrados"
        };
        Grid.SetColumn(characterOptionsButton, 3);
        characterField.Children.Add(characterOptionsButton);
        _captureCharacterOptionsList = new StackPanel();
        _captureCharacterOptionsPopup = new Popup
        {
            PlacementTarget = characterField, Placement = PlacementMode.Top,
            StaysOpen = false, AllowsTransparency = true, PopupAnimation = PopupAnimation.Fade,
            Child = new Border
            {
                Background = Brush("#101B2A"), BorderBrush = Brush("#344660"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5), MaxHeight = 240,
                Child = new ScrollViewer
                {
                    Content = _captureCharacterOptionsList,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    MaxHeight = 238, Width = 280
                }
            }
        };
        characterField.Children.Add(_captureCharacterOptionsPopup);
        characterOptionsButton.Click += (_, _) => _captureCharacterOptionsPopup.IsOpen = !_captureCharacterOptionsPopup.IsOpen;
        var characterLabel = Labelled("Personagem", characterField);
        Grid.SetColumn(characterLabel, 2);
        reviewFields.Children.Add(characterLabel);

        var emotionControl = new Grid();
        emotionControl.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        emotionControl.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(27) });
        _captureEmotionValueButton = new Button
        {
            MinHeight = 25, MaxHeight = 25,
            Padding = new Thickness(0), Margin = new Thickness(0),
            Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Foreground = Brush("#D7E2EF"), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ToolTip = "Selecione a emoção desta fala"
        };
        var emotionValueContent = new Grid();
        emotionValueContent.Children.Add(_captureEmotionValueButton);
        emotionValueContent.Children.Add(_captureEmotionDisplay);
        var emotionValueFrame = new Border
        {
            Background = Brush("#0B1421"), BorderBrush = Brush("#344660"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 3, 0, 0),
            Child = emotionValueContent
        };
        emotionControl.Children.Add(emotionValueFrame);
        _captureEmotionButton = new Button
        {
            Content = "▾", MinWidth = 25, MaxWidth = 25, MinHeight = 25, MaxHeight = 25,
            Padding = new Thickness(0), Margin = new Thickness(0, 3, 0, 0), FontSize = 10,
            Background = Brush("#17283D"), BorderBrush = Brush("#344660"), Foreground = Brush("#D7E2EF"),
            ToolTip = "Mostrar as emoções disponíveis"
        };
        Grid.SetColumn(_captureEmotionButton, 1);
        emotionControl.Children.Add(_captureEmotionButton);
        _captureEmotionValueButton.Click += (_, _) => _captureEmotionOptionsPopup.IsOpen = !_captureEmotionOptionsPopup.IsOpen;
        _captureEmotionButton.Click += (_, _) => _captureEmotionOptionsPopup.IsOpen = !_captureEmotionOptionsPopup.IsOpen;
        _captureEmotionOptionsList = new StackPanel();
        _captureEmotionOptionsPopup = new Popup
        {
            PlacementTarget = emotionControl, Placement = PlacementMode.Top,
            StaysOpen = false, AllowsTransparency = true, PopupAnimation = PopupAnimation.Fade,
            Child = new Border
            {
                Background = Brush("#101B2A"), BorderBrush = Brush("#344660"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5), Child = _captureEmotionOptionsList
            }
        };
        emotionControl.Children.Add(_captureEmotionOptionsPopup);
        var emotionLabel = Labelled("Emoção", emotionControl);
        Grid.SetColumn(emotionLabel, 3);
        reviewFields.Children.Add(emotionLabel);
        Grid.SetRow(reviewFields, 1);
        reviewContent.Children.Add(reviewFields);

        var reviewFooter = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        var actionRow = _captureReviewActions = new UniformGrid
        {
            Columns = 9, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        actionRow.Children.Add(CaptureReviewActionButton("✓ Confirmar", "#14764F", "#37C28A", 68, async (_, _) => await SaveCaptureEventAsync("accept"), emphasized: true, tooltip: "Confirmar a fala e salvar os campos."));
        actionRow.Children.Add(CaptureReviewActionButton("✎ Corrigir", "#1769C2", "#3988E7", 65, async (_, _) => await SaveCaptureEventAsync("correct"), tooltip: "Salvar o texto corrigido e os campos selecionados."));
        actionRow.Children.Add(CaptureReviewActionButton("☷ Tempos", "#5146A9", "#786CE0", 58, async (_, _) => await AdjustCaptureEventTimesAsync(), tooltip: "Ajustar os tempos de início e fim."));
        _captureMergePreviousButton = CaptureReviewActionButton("↶ Anterior", "#24344A", "#3A4D67", 65, async (_, _) => await MergeAdjacentCaptureEventAsync(-1), tooltip: "Juntar com a fala anterior." );
        actionRow.Children.Add(_captureMergePreviousButton);
        _captureMergeNextButton = CaptureReviewActionButton("↷ Próximo", "#24344A", "#3A4D67", 65, async (_, _) => await MergeAdjacentCaptureEventAsync(1), tooltip: "Juntar com a próxima fala." );
        actionRow.Children.Add(_captureMergeNextButton);
        _captureSplitButton = CaptureReviewActionButton("✂ Dividir", "#24344A", "#3A4D67", 55, async (_, _) => await SplitCaptureEventAsync(), tooltip: "Dividir a fala no tempo escolhido." );
        actionRow.Children.Add(_captureSplitButton);
        actionRow.Children.Add(CaptureReviewActionButton("↻ Replace", "#24344A", "#3A4D67", 55, async (_, _) => await ReplaceCaptureEventTextAsync(), tooltip: "Localizar e substituir texto nas falas do projeto."));
        actionRow.Children.Add(CaptureReviewActionButton("↻ OCR", "#1B2A3D", "#3A526D", 50, async (_, _) => await RetryCaptureEventOcrAsync(), tooltip: "Refazer OCR no quadro atual do player quando o playhead estiver dentro da fala selecionada."));
        actionRow.Children.Add(CaptureReviewActionButton("▤ Descartar", "#812B36", "#CF5962", 67, async (_, _) => await SaveCaptureEventAsync("discard"), tooltip: "Descartar da revisão sem apagar o evento nem as evidências."));
        foreach (var actionButton in actionRow.Children.OfType<Button>())
        {
            actionButton.MinWidth = 0;
            actionButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            actionButton.Margin = new Thickness(3, 0, 3, 0);
        }
        var footerContent = new StackPanel { HorizontalAlignment = HorizontalAlignment.Stretch };
        footerContent.Children.Add(actionRow);
        footerContent.Children.Add(_captureReviewMessage);
        reviewFooter.Children.Add(footerContent);
        Grid.SetRow(reviewFooter, 2);
        reviewContent.Children.Add(reviewFooter);
        CaptureReviewPanelContent = BuildCaptureCard("", reviewContent, 8);

        _captureEventImage = new Image { Stretch = System.Windows.Media.Stretch.Uniform, MinHeight = 110, Margin = new Thickness(5) };
        _captureEventImageCaption = new TextBlock { Text = "Selecione uma evidência", FontSize = 8, Foreground = Brush("#B8C8DA"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 0, 6, 5), HorizontalAlignment = HorizontalAlignment.Right };
        _captureEventEvidenceCount = new TextBlock { Text = "Evidências", FontSize = 8, Foreground = Brush("#91A6BF"), Margin = new Thickness(5, 2, 0, 2) };
        _captureEventImageThumbnails = new UniformGrid { Columns = 4, Margin = new Thickness(1) };
        _captureEventMetadata = new TextBlock { Text = "Selecione um evento para consultar os metadados.", FontSize = 10, Foreground = Brush("#D7E2EF"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8) };
        _captureEventDetailHeading = new TextBlock { Text = "Selecione uma fala na lista de eventos", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = Brush("#D7E2EF"), TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 5) };
        var imageTabGrid = new Grid { Margin = new Thickness(4) };
        _captureEventPreviewRow = new RowDefinition
        {
            Height = new GridLength(_captureEventEvidenceSplitRatio, GridUnitType.Star), MinHeight = 90
        };
        _captureEventGalleryRow = new RowDefinition
        {
            Height = new GridLength(1 - _captureEventEvidenceSplitRatio, GridUnitType.Star), MinHeight = 80
        };
        imageTabGrid.RowDefinitions.Add(_captureEventPreviewRow);
        imageTabGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        imageTabGrid.RowDefinitions.Add(_captureEventGalleryRow);

        var previewPane = new Grid();
        previewPane.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        previewPane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var imageFrame = new Border { Background = Brush("#070D16"), BorderBrush = Brush("#263A52"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Child = _captureEventImage };
        previewPane.Children.Add(imageFrame);
        Grid.SetRow(_captureEventImageCaption, 1);
        previewPane.Children.Add(_captureEventImageCaption);

        var splitter = new GridSplitter
        {
            Height = 10,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            ResizeDirection = GridResizeDirection.Rows,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            ShowsPreview = false,
            Background = Brush("#17283D"),
            BorderBrush = Brush("#304B68"),
            BorderThickness = new Thickness(0, 1, 0, 1),
            Cursor = Cursors.SizeNS,
            ToolTip = "Arraste para ajustar a altura da prévia e da galeria de imagens"
        };
        splitter.DragCompleted += (_, _) => Dispatcher.BeginInvoke(
            DispatcherPriority.Background, new Action(SaveCaptureEventEvidenceSplit));
        var splitterGrip = new Border
        {
            Width = 44, Height = 2, CornerRadius = new CornerRadius(1),
            Background = Brush("#6F93B4"), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
        };

        var galleryPane = new Grid();
        galleryPane.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        galleryPane.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(_captureEventEvidenceCount, 0);
        galleryPane.Children.Add(_captureEventEvidenceCount);
        var imageThumbScroll = new ScrollViewer
        {
            Content = _captureEventImageThumbnails,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = true,
            Background = Brush("#0A1320")
        };
        Grid.SetRow(imageThumbScroll, 1);
        galleryPane.Children.Add(imageThumbScroll);

        Grid.SetRow(previewPane, 0);
        imageTabGrid.Children.Add(previewPane);
        Grid.SetRow(splitter, 1);
        imageTabGrid.Children.Add(splitter);
        Grid.SetRow(splitterGrip, 1);
        Panel.SetZIndex(splitterGrip, 1);
        imageTabGrid.Children.Add(splitterGrip);
        Grid.SetRow(galleryPane, 2);
        imageTabGrid.Children.Add(galleryPane);
        var imageTab = new Border { Background = Brush("#0A1320"), Child = imageTabGrid };
        _captureEventOcrText = new TextBlock { Text = "Selecione um evento para ver o texto OCR.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10), Foreground = Brush("#D7E2EF") };
        var textTab = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _captureEventOcrText };
        var metadataTab = new ScrollViewer { Content = _captureEventMetadata, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var tabButtons = new UniformGrid { Columns = 3, Rows = 1, Margin = new Thickness(0, 0, 0, 4) };
        var tabContent = new Grid();
        tabContent.Children.Add(imageTab);
        tabContent.Children.Add(textTab);
        tabContent.Children.Add(metadataTab);
        textTab.Visibility = metadataTab.Visibility = Visibility.Collapsed;
        var imagesButton = CaptureDetailsTabButton("Imagens", selected: true);
        var textButton = CaptureDetailsTabButton("OCR e Texto");
        var metadataButton = CaptureDetailsTabButton("Metadados");
        void SelectDetailsTab(UIElement content, Button selectedButton)
        {
            imageTab.Visibility = ReferenceEquals(content, imageTab) ? Visibility.Visible : Visibility.Collapsed;
            textTab.Visibility = ReferenceEquals(content, textTab) ? Visibility.Visible : Visibility.Collapsed;
            metadataTab.Visibility = ReferenceEquals(content, metadataTab) ? Visibility.Visible : Visibility.Collapsed;
            foreach (var button in new[] { imagesButton, textButton, metadataButton })
            {
                var active = ReferenceEquals(button, selectedButton);
                button.Background = Brush(active ? "#1769C2" : "#17283D");
                button.BorderBrush = Brush(active ? "#4A9FF6" : "#263A52");
                button.Foreground = Brush(active ? "#FFFFFF" : "#D7E2EF");
            }
        }
        imagesButton.Click += (_, _) => SelectDetailsTab(imageTab, imagesButton);
        textButton.Click += (_, _) => SelectDetailsTab(textTab, textButton);
        metadataButton.Click += (_, _) => SelectDetailsTab(metadataTab, metadataButton);
        tabButtons.Children.Add(imagesButton);
        tabButtons.Children.Add(textButton);
        tabButtons.Children.Add(metadataButton);
        var detailsTabs = new Grid();
        detailsTabs.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        detailsTabs.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        detailsTabs.Children.Add(tabButtons);
        Grid.SetRow(tabContent, 1);
        detailsTabs.Children.Add(tabContent);
        var detailBody = new Grid();
        detailBody.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        detailBody.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        detailBody.Children.Add(_captureEventDetailHeading);
        Grid.SetRow(detailsTabs, 1);
        detailBody.Children.Add(detailsTabs);
        CaptureEventDetailsPanelContent = BuildCaptureCard("DETALHES DO EVENTO SELECIONADO", detailBody, 8);
    }

    private static Brush Brush(string color) => (Brush)new BrushConverter().ConvertFromString(color)!;

    private static StackPanel Stack(params UIElement[] children)
    {
        var panel = new StackPanel();
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    private void BuildCapturePipelineRows(StackPanel body)
    {
        var labels = new[]
        {
            "Download do vídeo",
            "Processando frames (8 FPS)",
            "Detectando regiões de texto",
            "Executando OCR",
            "Gerando eventos",
            "Resultado"
        };
        var list = new StackPanel { Margin = new Thickness(0, 1, 0, 0) };
        foreach (var label in labels)
        {
            var row = new Grid { Height = 16 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(19) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
            var icon = new TextBlock
            {
                Text = "○", FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = Brush("#75869A"), VerticalAlignment = VerticalAlignment.Center
            };
            var name = new TextBlock
            {
                Text = label, FontSize = 9, Foreground = Brush("#D7E2EF"),
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
            };
            var status = new TextBlock
            {
                Text = "Aguardando", FontSize = 8, Foreground = Brush("#91A9BF"),
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right
            };
            row.Children.Add(icon);
            Grid.SetColumn(name, 1); row.Children.Add(name);
            Grid.SetColumn(status, 2); row.Children.Add(status);
            list.Children.Add(row);
            _capturePipelineSteps.Add((icon, name, status));
        }
        body.Children.Add(list);
    }

    private static Border BuildCaptureCard(string title, UIElement body, double padding)
    {
        var panel = new Grid();
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        if (!string.IsNullOrWhiteSpace(title))
            panel.Children.Add(new TextBlock { Text = title, FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brush("#58CFC0"), Margin = new Thickness(0, 0, 0, 7) });
        Grid.SetRow(body, 1);
        panel.Children.Add(body);
        return new Border { Background = Brush("#101B2A"), BorderBrush = Brush("#263A52"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(padding), Child = panel };
    }

    private UIElement BuildCaptureSessionStatusBody()
    {
        var body = new StackPanel();
        var metrics = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        metrics.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        metrics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metrics.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        metrics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
        var metricRows = new[]
        {
            ("state", "Estado", "block", "Bloco"),
            ("time", "Tempo", "frames", "Frames"),
            ("analyzed", "Analisados", "fps", "FPS"),
            ("sync", "Sync", "file", "Arquivo"),
        };
        for (var rowIndex = 0; rowIndex < metricRows.Length; rowIndex++)
        {
            metrics.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var row = metricRows[rowIndex];
            AddCaptureSessionMetric(metrics, rowIndex, 0, row.Item2, row.Item1);
            AddCaptureSessionMetric(metrics, rowIndex, 2, row.Item4, row.Item3);
        }
        body.Children.Add(metrics);

        _captureSessionDetail = new TextBlock
        {
            FontSize = 8, Foreground = Brush("#91A9BF"), Margin = new Thickness(0, 1, 0, 3),
            TextTrimming = TextTrimming.CharacterEllipsis, Visibility = Visibility.Collapsed
        };
        body.Children.Add(_captureSessionDetail);
        _captureSessionError = new TextBlock
        {
            FontSize = 8, Foreground = Brush("#FF8E94"), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 3), Visibility = Visibility.Collapsed
        };
        body.Children.Add(_captureSessionError);
        body.Children.Add(new Border { Height = 1, Background = Brush("#293B52"), Margin = new Thickness(0, 2, 0, 4) });

        var activityHeading = new Grid { Margin = new Thickness(0, 0, 0, 3) };
        activityHeading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        activityHeading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        activityHeading.Children.Add(new TextBlock
        {
            Text = "Atividade da análise", FontSize = 8, FontWeight = FontWeights.SemiBold,
            Foreground = Brush("#CBD8E8"), VerticalAlignment = VerticalAlignment.Center
        });
        _captureActivityStage = new TextBlock
        {
            Text = "Aguardando", FontSize = 8, Foreground = Brush("#60A9FF"),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right
        };
        Grid.SetColumn(_captureActivityStage, 1);
        activityHeading.Children.Add(_captureActivityStage);
        body.Children.Add(activityHeading);

        var activityMeter = new Grid { Margin = new Thickness(0, 0, 0, 3) };
        activityMeter.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.52, GridUnitType.Star) });
        activityMeter.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _captureSessionActivityProgress = new ProgressBar
        {
            Minimum = 0, Maximum = 100, Height = 5, VerticalAlignment = VerticalAlignment.Center,
            Background = Brush("#26364C"), Foreground = Brush("#28C27A"), BorderThickness = new Thickness(0)
        };
        activityMeter.Children.Add(_captureSessionActivityProgress);
        _captureActivitySummary = new TextBlock
        {
            Text = "Inicie uma análise para acompanhar os frames.", FontSize = 8,
            Foreground = Brush("#96A7BD"), TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 0, 0)
        };
        Grid.SetColumn(_captureActivitySummary, 1);
        activityMeter.Children.Add(_captureActivitySummary);
        body.Children.Add(activityMeter);

        var activityStats = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        activityStats.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        activityStats.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var index = 0; index < 3; index++) activityStats.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _captureActivityFrame = NewCaptureActivityValue();
        _captureActivityFramesReadLabel = NewCaptureActivityLabel("Lidos ");
        _captureActivityFramesRead = NewCaptureActivityValue();
        _captureActivityFramesTotal = NewCaptureActivityValue();
        _captureActivityFramesAnalyzed = NewCaptureActivityValue();
        _captureActivityOcrCalls = NewCaptureActivityValue();
        _captureActivityOcrFailures = NewCaptureActivityValue();
        _captureActivityEvents = NewCaptureActivityValue();
        _captureActivityDuplicates = NewCaptureActivityValue();
        AddCaptureActivityStat(activityStats, 0, 0, "Frame ", _captureActivityFrame);
        AddCaptureActivityStat(activityStats, 0, 1, "", _captureActivityFramesRead, " / ", _captureActivityFramesTotal, _captureActivityFramesReadLabel);
        AddCaptureActivityStat(activityStats, 1, 0, "Amostrados ", _captureActivityFramesAnalyzed);
        AddCaptureActivityStat(activityStats, 1, 1, "OCR ", _captureActivityOcrCalls, " · falhas ", _captureActivityOcrFailures);
        AddCaptureActivityStat(activityStats, 2, 0, "Diálogos ", _captureActivityEvents, " · duplicatas ", _captureActivityDuplicates);
        body.Children.Add(activityStats);

        _captureActivityLastOcr = new TextBlock
        {
            Text = "Último OCR: aguardando uma consulta com texto.", FontSize = 8, Foreground = Brush("#C3D2E5"),
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 3)
        };
        body.Children.Add(_captureActivityLastOcr);
        _captureActivityHistory = new TextBlock
        {
            Text = "A atividade recente aparecerá aqui.", FontSize = 8, Foreground = Brush("#C5D3E4"),
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 40
        };
        body.Children.Add(new Border
        {
            Background = Brush("#0D1726"), BorderBrush = Brush("#26364B"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 2, 5, 2), Child = _captureActivityHistory
        });
        return body;
    }

    private void AddCaptureSessionMetric(Grid grid, int row, int labelColumn, string label, string key)
    {
        var labelText = new TextBlock
        {
            Text = label, FontSize = 8, Foreground = Brush("#91A0B4"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 2)
        };
        Grid.SetRow(labelText, row); Grid.SetColumn(labelText, labelColumn); grid.Children.Add(labelText);
        var value = new TextBlock
        {
            Text = "—", FontSize = 8, FontWeight = FontWeights.SemiBold, Foreground = Brush("#D7E0ED"),
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 8, 2)
        };
        Grid.SetRow(value, row); Grid.SetColumn(value, labelColumn + 1); grid.Children.Add(value);
        _captureSessionMetricValues[key] = value;
    }

    private static TextBlock NewCaptureActivityValue() => new()
    {
        Text = "—", FontSize = 8, FontWeight = FontWeights.SemiBold, Foreground = Brush("#DBE5F3")
    };

    private static TextBlock NewCaptureActivityLabel(string text) => new()
    {
        Text = text, FontSize = 8, Foreground = Brush("#91A0B4")
    };

    private static void AddCaptureActivityStat(Grid grid, int row, int column, string label,
        TextBlock value, string separator = "", TextBlock? secondValue = null, TextBlock? dynamicLabel = null)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(label)) line.Children.Add(NewCaptureActivityLabel(label));
        if (dynamicLabel is not null) line.Children.Add(dynamicLabel);
        line.Children.Add(value);
        if (!string.IsNullOrEmpty(separator)) line.Children.Add(NewCaptureActivityLabel(separator));
        if (secondValue is not null) line.Children.Add(secondValue);
        Grid.SetRow(line, row); Grid.SetColumn(line, column); grid.Children.Add(line);
    }

    private UIElement BuildCaptureDialogueStatusBody()
    {
        var body = new StackPanel();
        var heading = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var ratio = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _captureDialogueGreenRatio = new TextBlock { Text = "0 / 0", FontSize = 9, FontWeight = FontWeights.SemiBold, Foreground = Brush("#BDEBD4") };
        ratio.Children.Add(_captureDialogueGreenRatio);
        ratio.Children.Add(new TextBlock { Text = "  Verdes · meta 100% dos ativos", FontSize = 8, Foreground = Brush("#91A0B4"), VerticalAlignment = VerticalAlignment.Center });
        heading.Children.Add(ratio);
        _captureDialogueGreenPercent = new TextBlock
        {
            Text = "0%", FontSize = 13, FontWeight = FontWeights.Bold, Foreground = Brush("#58D99C"),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right
        };
        Grid.SetColumn(_captureDialogueGreenPercent, 1); heading.Children.Add(_captureDialogueGreenPercent);
        body.Children.Add(heading);

        _captureDialogueGreenProgress = new ProgressBar
        {
            Minimum = 0, Maximum = 100, Value = 0, Height = 6, Margin = new Thickness(0, 0, 0, 5),
            Background = Brush("#25354A"), Foreground = Brush("#29C27A"), BorderThickness = new Thickness(0)
        };
        body.Children.Add(_captureDialogueGreenProgress);

        _captureDialogueStackedTrack = new Grid
        {
            Height = 8, Margin = new Thickness(0, 0, 0, 5), Background = Brush("#1B293A"),
            ClipToBounds = true
        };
        foreach (var color in new[] { "#29C27A", "#E4B52E", "#DF4D58", "#68778D" })
        {
            _captureDialogueStackedTrack.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) });
            var segment = new Border { Background = Brush(color) };
            Grid.SetColumn(segment, _captureDialogueStackedTrack.ColumnDefinitions.Count - 1);
            _captureDialogueStackedTrack.Children.Add(segment);
        }
        body.Children.Add(_captureDialogueStackedTrack);

        var legend = new Grid { Margin = new Thickness(0, 0, 0, 3) };
        legend.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        legend.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        legend.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        legend.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddCaptureDialogueLegend(legend, 0, 0, "Verdes", "green", "#29C27A");
        AddCaptureDialogueLegend(legend, 0, 1, "Amarelos", "pending", "#E4B52E");
        AddCaptureDialogueLegend(legend, 1, 0, "Vermelhos", "low", "#DF4D58");
        AddCaptureDialogueLegend(legend, 1, 1, "Descartados", "discarded", "#68778D");
        body.Children.Add(legend);

        _captureDialogueTotal = new TextBlock
        {
            Text = "Total: 0 · 0 ativos para revisão · 0 descartados.", FontSize = 7, Foreground = Brush("#B8C8DA"),
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 2)
        };
        body.Children.Add(_captureDialogueTotal);
        _captureDialogueCharacterCoverage = new TextBlock
        {
            Text = "Nenhuma fala ativa para verificar personagem.", FontSize = 8, Foreground = Brush("#70D9A5"),
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 2)
        };
        body.Children.Add(_captureDialogueCharacterCoverage);
        _captureDialogueScope = new TextBlock
        {
            Text = "Sessão selecionada · independente dos filtros da lista", FontSize = 7,
            Foreground = Brush("#94A4BA"), TextTrimming = TextTrimming.CharacterEllipsis
        };
        body.Children.Add(_captureDialogueScope);
        return body;
    }

    private void AddCaptureDialogueLegend(Grid grid, int row, int column, string label, string key, string color)
    {
        var item = new Grid { Margin = new Thickness(0, 1, 8, 1) };
        item.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(9) });
        item.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        item.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        item.Children.Add(new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), Background = Brush(color), VerticalAlignment = VerticalAlignment.Center });
        var name = new TextBlock { Text = label, FontSize = 7, Foreground = Brush("#AEBBD0"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(name, 1); item.Children.Add(name);
        var count = new TextBlock { Text = "0 · 0%", FontSize = 7, FontWeight = FontWeights.SemiBold, Foreground = Brush("#E1E8F2"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(count, 2); item.Children.Add(count);
        Grid.SetRow(item, row); Grid.SetColumn(item, column); grid.Children.Add(item);
        _captureDialogueBreakdownValues[key] = count;
    }

    private static DataGridTextColumn EventColumn(string header, string path, double width) => EventColumn(header, path, new DataGridLength(width), 45);

    private static DataGridTextColumn EventColumn(string header, string path, DataGridLength width, double minWidth) =>
        new() { Header = header, Binding = new Binding(path), Width = width, MinWidth = minWidth };

    private static DataGridTextColumn EventColumn(string header, string path, double width, string key,
        string? stringFormat = null, string? toolTipPath = null) =>
        EventColumn(header, path, new DataGridLength(width), 45, key, stringFormat, toolTipPath);

    private static DataGridTextColumn EventColumn(string header, string path, DataGridLength width, double minWidth,
        string key, string? stringFormat = null, string? toolTipPath = null)
    {
        var binding = new Binding(path);
        if (!string.IsNullOrWhiteSpace(stringFormat)) binding.StringFormat = stringFormat;
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
        style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        if (!string.IsNullOrWhiteSpace(toolTipPath)) style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(toolTipPath)));
        return new DataGridTextColumn
        {
            Header = header, Binding = binding, Width = width, MinWidth = minWidth, SortMemberPath = CaptureEventSortPath(key),
            CanUserResize = true, IsReadOnly = true, ElementStyle = style
        };
    }

    private static string CaptureEventSortPath(string key) => key switch
    {
        "number" => nameof(ReviewEvent.Sequence),
        "occurrence" => nameof(ReviewEvent.OccurrenceShortLabel),
        "start" => nameof(ReviewEvent.StartTime),
        "end" => nameof(ReviewEvent.EndTime),
        "duration" => nameof(ReviewEvent.DurationLabel),
        "text" => nameof(ReviewEvent.TextForList),
        "character" => nameof(ReviewEvent.Character),
        "emotion" => nameof(ReviewEvent.Emotion),
        "confidence" => nameof(ReviewEvent.Confidence),
        "status" => nameof(ReviewEvent.ReviewStatus),
        _ => key
    };

    private static string CaptureEventColumnKey(DataGridColumn column)
    {
        if (column.SortMemberPath == "select") return "select";
        return column.Header?.ToString() switch
        {
            "#" => "number",
            "Ocorrência" => "occurrence",
            "Início" => "start",
            "Fim" => "end",
            "Duração" => "duration",
            "Texto (OCR)" => "text",
            "Personagem" => "character",
            "Emoção" => "emotion",
            "Conf." => "confidence",
            "Status" => "status",
            _ => column.SortMemberPath
        };
    }

    private static DataGridTemplateColumn CaptureEventCharacterColumn()
    {
        var root = new FrameworkElementFactory(typeof(StackPanel));
        root.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        root.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        var dot = new FrameworkElementFactory(typeof(System.Windows.Shapes.Ellipse));
        dot.SetValue(FrameworkElement.WidthProperty, 8d);
        dot.SetValue(FrameworkElement.HeightProperty, 8d);
        dot.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        dot.SetBinding(System.Windows.Shapes.Shape.FillProperty, new Binding(nameof(ReviewEvent.CharacterColor)));
        root.AppendChild(dot);
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding(nameof(ReviewEvent.CharacterLabel)));
        text.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(ReviewEvent.CharacterLabel)));
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        root.AppendChild(text);
        return new DataGridTemplateColumn
        {
            Header = "Personagem", SortMemberPath = nameof(ReviewEvent.Character), Width = new DataGridLength(135), MinWidth = 90,
            CanUserResize = true, IsReadOnly = true, CellTemplate = new DataTemplate { VisualTree = root }
        };
    }

    private static DataGridTemplateColumn CaptureEventStatusColumn()
    {
        var root = new FrameworkElementFactory(typeof(StackPanel));
        root.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        root.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        var dot = new FrameworkElementFactory(typeof(System.Windows.Shapes.Ellipse));
        dot.SetValue(FrameworkElement.WidthProperty, 7d);
        dot.SetValue(FrameworkElement.HeightProperty, 7d);
        dot.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        dot.SetBinding(System.Windows.Shapes.Shape.FillProperty, new Binding(nameof(ReviewEvent.StatusColor)));
        root.AppendChild(dot);
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding(nameof(ReviewEvent.StatusDisplayLabel)));
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        root.AppendChild(text);
        return new DataGridTemplateColumn
        {
            Header = "Status", SortMemberPath = nameof(ReviewEvent.ReviewStatus), Width = new DataGridLength(150), MinWidth = 120,
            CanUserResize = true, IsReadOnly = true, CellTemplate = new DataTemplate { VisualTree = root }
        };
    }

    private static ComboBox CreateCaptureEventFilterCombo(string allLabel, string toolTip) => new()
    {
        Style = CreateCaptureEventFilterComboStyle(),
        Width = 145, MinWidth = 112, Height = 28, MaxDropDownHeight = 180, Margin = new Thickness(0, 0, 5, 0),
        ItemsSource = new[] { new CaptureEventFilterOption("", allLabel) },
        ItemTemplate = CreateCaptureEventFilterOptionTemplate(),
        SelectedValuePath = nameof(CaptureEventFilterOption.Value), SelectedIndex = 0,
        ToolTip = CreateCaptureEventFilterToolTip(toolTip)
    };

    private static DataTemplate CreateCaptureEventFilterOptionTemplate()
    {
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, new Binding(nameof(CaptureEventFilterOption.Label)));
        label.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        label.SetValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
        label.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        return new DataTemplate { VisualTree = label };
    }

    private static ToolTip CreateCaptureEventFilterToolTip(string text) => new()
    {
        Content = text, Placement = PlacementMode.Top, HasDropShadow = true,
        Background = Brush("#101B2A"), Foreground = Brush("#E5EDF7"),
        BorderBrush = Brush("#3A5675"), BorderThickness = new Thickness(1),
        Padding = new Thickness(8, 5, 8, 5), FontSize = 9
    };

    private static Style CreateCaptureEventFilterComboStyle()
    {
        var style = new Style(typeof(ComboBox));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brush("#0B1421")));
        style.Setters.Add(new Setter(Control.ForegroundProperty, Brush("#D7E2EF")));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, Brush("#344660")));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(7, 2, 5, 2)));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 10d));
        style.Setters.Add(new Setter(Control.TemplateProperty, CreateCaptureEventFilterComboTemplate()));
        return style;
    }

    private static ControlTemplate CreateCaptureEventFilterComboTemplate()
    {
        var template = new ControlTemplate(typeof(ComboBox));
        var root = new FrameworkElementFactory(typeof(Grid));
        var frame = new FrameworkElementFactory(typeof(Border), "FilterFrame");
        frame.SetBinding(Border.BackgroundProperty, TemplatedParentBinding(nameof(Control.Background)));
        frame.SetBinding(Border.BorderBrushProperty, TemplatedParentBinding(nameof(Control.BorderBrush)));
        frame.SetBinding(Border.BorderThicknessProperty, TemplatedParentBinding(nameof(Control.BorderThickness)));
        frame.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        root.AppendChild(frame);

        var toggle = new FrameworkElementFactory(typeof(ToggleButton), "DropDownToggle");
        toggle.SetValue(FrameworkElement.FocusableProperty, false);
        toggle.SetValue(ToggleButton.ClickModeProperty, ClickMode.Press);
        toggle.SetValue(Control.BackgroundProperty, Brushes.Transparent);
        toggle.SetValue(Control.BorderThicknessProperty, new Thickness(0));
        toggle.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(ComboBox.IsDropDownOpen))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent), Mode = BindingMode.TwoWay
        });
        root.AppendChild(toggle);

        var value = new FrameworkElementFactory(typeof(ContentPresenter));
        value.SetValue(UIElement.IsHitTestVisibleProperty, false);
        value.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 0, 23, 0));
        value.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        value.SetValue(ContentPresenter.RecognizesAccessKeyProperty, true);
        value.SetBinding(ContentPresenter.ContentProperty, new Binding("SelectionBoxItem") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        value.SetBinding(ContentPresenter.ContentTemplateProperty, new Binding("SelectionBoxItemTemplate") { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        root.AppendChild(value);

        var arrow = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        arrow.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 0 0 L 4 4 L 8 0 Z"));
        arrow.SetValue(System.Windows.Shapes.Path.FillProperty, Brush("#91A9BF"));
        arrow.SetValue(FrameworkElement.WidthProperty, 8d);
        arrow.SetValue(FrameworkElement.HeightProperty, 4d);
        arrow.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
        arrow.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        arrow.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 9, 0));
        arrow.SetValue(FrameworkElement.IsHitTestVisibleProperty, false);
        root.AppendChild(arrow);

        var popup = new FrameworkElementFactory(typeof(Popup), "PART_Popup");
        popup.SetValue(Popup.PlacementProperty, PlacementMode.Bottom);
        popup.SetValue(Popup.AllowsTransparencyProperty, true);
        popup.SetValue(FrameworkElement.FocusableProperty, false);
        popup.SetValue(Popup.PopupAnimationProperty, PopupAnimation.Fade);
        popup.SetBinding(Popup.IsOpenProperty, new Binding(nameof(ComboBox.IsDropDownOpen)) { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        var popupFrame = new FrameworkElementFactory(typeof(Border));
        popupFrame.SetValue(Border.BackgroundProperty, Brush("#101B2A"));
        popupFrame.SetValue(Border.BorderBrushProperty, Brush("#344660"));
        popupFrame.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        popupFrame.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        popupFrame.SetBinding(FrameworkElement.MinWidthProperty, new Binding("ActualWidth") { ElementName = "DropDownToggle" });
        var scroll = new FrameworkElementFactory(typeof(ScrollViewer));
        scroll.SetValue(ScrollViewer.CanContentScrollProperty, true);
        scroll.SetBinding(FrameworkElement.MaxHeightProperty, new Binding(nameof(ComboBox.MaxDropDownHeight)) { RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent) });
        scroll.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        popupFrame.AppendChild(scroll);
        popup.AppendChild(popupFrame);
        root.AppendChild(popup);

        template.VisualTree = root;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BorderBrushProperty, Brush("#5A8ABB"), "FilterFrame"));
        template.Triggers.Add(hover);
        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5));
        template.Triggers.Add(disabled);
        return template;
    }

    private static Binding TemplatedParentBinding(string path) => new(path)
    {
        RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent)
    };

    private static ControlTemplate CreateCaptureEventColumnHeaderTemplate()
    {
        var template = new ControlTemplate(typeof(DataGridColumnHeader));
        var root = new FrameworkElementFactory(typeof(Grid));
        var frame = new FrameworkElementFactory(typeof(Border), "HeaderFrame");
        frame.SetBinding(Border.BackgroundProperty, TemplatedParentBinding(nameof(Control.Background)));
        frame.SetBinding(Border.BorderBrushProperty, TemplatedParentBinding(nameof(Control.BorderBrush)));
        frame.SetBinding(Border.BorderThicknessProperty, TemplatedParentBinding(nameof(Control.BorderThickness)));
        root.AppendChild(frame);

        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetBinding(ContentPresenter.ContentProperty, TemplatedParentBinding(nameof(ContentControl.Content)));
        content.SetBinding(ContentPresenter.ContentTemplateProperty, TemplatedParentBinding(nameof(ContentControl.ContentTemplate)));
        content.SetBinding(ContentPresenter.ContentTemplateSelectorProperty, TemplatedParentBinding(nameof(ContentControl.ContentTemplateSelector)));
        content.SetBinding(ContentPresenter.HorizontalAlignmentProperty, TemplatedParentBinding(nameof(Control.HorizontalContentAlignment)));
        content.SetBinding(ContentPresenter.VerticalAlignmentProperty, TemplatedParentBinding(nameof(Control.VerticalContentAlignment)));
        content.SetValue(FrameworkElement.MarginProperty, new Thickness(8, 0, 20, 0));
        root.AppendChild(content);

        var sortArrow = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path), "SortArrow");
        sortArrow.SetValue(System.Windows.Shapes.Path.FillProperty, Brush("#91A9BF"));
        sortArrow.SetValue(FrameworkElement.WidthProperty, 8d);
        sortArrow.SetValue(FrameworkElement.HeightProperty, 6d);
        sortArrow.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
        sortArrow.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        sortArrow.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 13, 0));
        sortArrow.SetValue(UIElement.OpacityProperty, 0d);
        root.AppendChild(sortArrow);

        var grip = new FrameworkElementFactory(typeof(Thumb), "PART_RightHeaderGripper");
        grip.SetValue(FrameworkElement.WidthProperty, 12d);
        grip.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
        grip.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        grip.SetValue(FrameworkElement.CursorProperty, Cursors.SizeWE);
        grip.SetValue(Control.BackgroundProperty, Brushes.Transparent);
        var gripTemplate = new ControlTemplate(typeof(Thumb));
        var gripLine = new FrameworkElementFactory(typeof(Border));
        gripLine.SetValue(Border.WidthProperty, 2d);
        gripLine.SetValue(Border.CornerRadiusProperty, new CornerRadius(1));
        gripLine.SetValue(Border.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        gripLine.SetValue(Border.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        gripLine.SetBinding(Border.BackgroundProperty, TemplatedParentBinding(nameof(Control.Foreground)));
        gripTemplate.VisualTree = gripLine;
        grip.SetValue(Control.TemplateProperty, gripTemplate);
        grip.SetValue(Control.ForegroundProperty, Brush("#4D78A0"));
        grip.SetValue(UIElement.OpacityProperty, 0.55);
        root.AppendChild(grip);

        template.VisualTree = root;
        var ascending = new Trigger { Property = DataGridColumnHeader.SortDirectionProperty, Value = ListSortDirection.Ascending };
        ascending.Setters.Add(new Setter(UIElement.OpacityProperty, 1d, "SortArrow"));
        ascending.Setters.Add(new Setter(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 0 6 L 4 0 L 8 6 Z"), "SortArrow"));
        template.Triggers.Add(ascending);
        var descending = new Trigger { Property = DataGridColumnHeader.SortDirectionProperty, Value = ListSortDirection.Descending };
        descending.Setters.Add(new Setter(UIElement.OpacityProperty, 1d, "SortArrow"));
        descending.Setters.Add(new Setter(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 0 0 L 4 6 L 8 0 Z"), "SortArrow"));
        template.Triggers.Add(descending);
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(UIElement.OpacityProperty, 1d, "PART_RightHeaderGripper"));
        hover.Setters.Add(new Setter(Control.ForegroundProperty, Brush("#8CCBFF"), "PART_RightHeaderGripper"));
        template.Triggers.Add(hover);
        return template;
    }

    private static Button CreateCaptureEventBulkButton(string label, string color) => new()
    {
        Content = label, Background = Brush(color), Foreground = Brushes.White,
        BorderBrush = Brush(color), Padding = new Thickness(9, 5, 9, 5),
        FontSize = 10, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 5, 0)
    };

    private void CaptureEventColumnsButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var column in _captureEventGrid.Columns.OrderBy(column => column.DisplayIndex))
        {
            var item = new MenuItem
            {
                Header = column.Header is CheckBox ? "Selecionar" : column.Header?.ToString() ?? column.SortMemberPath,
                IsCheckable = true, IsChecked = column.Visibility == Visibility.Visible, Tag = column
            };
            item.Click += (_, _) =>
            {
                if (item.Tag is not DataGridColumn target) return;
                target.Visibility = item.IsChecked ? Visibility.Visible : Visibility.Collapsed;
                ScheduleCaptureEventColumnSave();
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var showAll = new MenuItem { Header = "Mostrar todas as colunas" };
        showAll.Click += (_, _) =>
        {
            foreach (var column in _captureEventGrid.Columns) column.Visibility = Visibility.Visible;
            ScheduleCaptureEventColumnSave();
        };
        menu.Items.Add(showAll);
        var restore = new MenuItem { Header = "Restaurar arranjo padrão" };
        restore.Click += (_, _) => RestoreCaptureEventColumnDefaults();
        menu.Items.Add(restore);
        menu.PlacementTarget = _captureEventColumnsButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void RestoreCaptureEventColumnDefaults()
    {
        var defaults = new Dictionary<string, (DataGridLength Width, int Index)>(StringComparer.Ordinal)
        {
            ["select"] = (new DataGridLength(38), 0), ["number"] = (new DataGridLength(48), 1),
            ["occurrence"] = (new DataGridLength(108), 2), ["start"] = (new DataGridLength(88), 3),
            ["end"] = (new DataGridLength(88), 4), ["duration"] = (new DataGridLength(64), 5),
            ["text"] = (new DataGridLength(1, DataGridLengthUnitType.Star), 6),
            ["character"] = (new DataGridLength(135), 7), ["emotion"] = (new DataGridLength(100), 8),
            ["confidence"] = (new DataGridLength(64), 9), ["status"] = (new DataGridLength(150), 10)
        };
        _captureEventColumnsRestoring = true;
        try
        {
            foreach (var column in _captureEventGrid.Columns)
            {
                if (!defaults.TryGetValue(CaptureEventColumnKey(column), out var preference)) continue;
                column.Visibility = Visibility.Visible;
                column.Width = preference.Width;
            }
            foreach (var column in _captureEventGrid.Columns.OrderBy(column => defaults.GetValueOrDefault(CaptureEventColumnKey(column)).Index))
                column.DisplayIndex = defaults.GetValueOrDefault(CaptureEventColumnKey(column)).Index;
        }
        finally { _captureEventColumnsRestoring = false; }
        ScheduleCaptureEventColumnSave();
    }

    private void LoadCaptureEventColumnPreferences()
    {
        if (!File.Exists(_captureEventTablePreferencesPath)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<CaptureEventTablePreferences>(File.ReadAllText(_captureEventTablePreferencesPath));
            if (saved?.Columns.Count is not > 0) return;
            var preferences = saved.Columns.ToDictionary(item => item.Key, StringComparer.Ordinal);
            _captureEventColumnsRestoring = true;
            foreach (var column in _captureEventGrid.Columns)
            {
                if (!preferences.TryGetValue(CaptureEventColumnKey(column), out var preference)) continue;
                column.Visibility = preference.IsVisible ? Visibility.Visible : Visibility.Collapsed;
                if (double.IsFinite(preference.Width) && preference.Width > 0)
                    column.Width = new DataGridLength(preference.Width, preference.WidthUnit);
            }
            foreach (var column in _captureEventGrid.Columns
                         .Where(column => preferences.ContainsKey(CaptureEventColumnKey(column)))
                         .OrderBy(column => preferences[CaptureEventColumnKey(column)].DisplayIndex))
                column.DisplayIndex = Math.Clamp(preferences[CaptureEventColumnKey(column)].DisplayIndex, 0, _captureEventGrid.Columns.Count - 1);
        }
        catch (Exception exception) when (exception is IOException or JsonException or ArgumentException or InvalidOperationException)
        {
            Debug.WriteLine($"Não foi possível carregar as colunas da lista de eventos: {exception.Message}");
        }
        finally { _captureEventColumnsRestoring = false; }
    }

    private void ScheduleCaptureEventColumnSave()
    {
        if (_captureEventColumnsRestoring || _captureEventColumnSaveTimer is null) return;
        _captureEventColumnSaveTimer.Stop();
        _captureEventColumnSaveTimer.Start();
    }

    private void SaveCaptureEventColumnPreferences()
    {
        try
        {
            var preferences = new CaptureEventTablePreferences
            {
                Columns = _captureEventGrid.Columns.Select(column => new CaptureEventColumnPreference
                {
                    Key = CaptureEventColumnKey(column),
                    DisplayIndex = column.DisplayIndex,
                    Width = column.Width.Value,
                    WidthUnit = column.Width.UnitType,
                    IsVisible = column.Visibility == Visibility.Visible
                }).ToList()
            };
            Directory.CreateDirectory(Path.GetDirectoryName(_captureEventTablePreferencesPath)!);
            File.WriteAllText(_captureEventTablePreferencesPath, JsonSerializer.Serialize(preferences, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Debug.WriteLine($"Não foi possível salvar o arranjo das colunas: {exception.Message}");
        }
    }

    private void RefreshCaptureEventFilterOptions()
    {
        if (_captureEventGridView is null || _captureEventSessionFilter is null || _refreshingCaptureEventFilters) return;
        _refreshingCaptureEventFilters = true;
        var sessionValue = _captureEventSessionFilter.SelectedValue as string ?? "";
        if (!_captureEventSessionFilterManuallyChanged) sessionValue = _selectedSession?.SessionId ?? "";
        var statusValue = _captureEventStatusFilter.SelectedValue as string ?? "";
        var characterValue = _captureEventCharacterFilter.SelectedValue as string ?? "";
        var emotionValue = _captureEventEmotionFilter.SelectedValue as string ?? "";
        try
        {
            _settingCaptureEventFilterOptions = true;
            SetCaptureEventFilterOptions(_captureEventSessionFilter,
                new[] { new CaptureEventFilterOption("", "Todas as sessões") }
                    .Concat(_sessions.Select(session => new CaptureEventFilterOption(session.SessionId, FormatCaptureEventSessionLabel(session)))),
                sessionValue);
            var statuses = new[]
            {
                new CaptureEventFilterOption("", "Todos"), new CaptureEventFilterOption("pending", "Pendentes"),
                new CaptureEventFilterOption("low-confidence", "Baixa confiança (vermelhos)"),
                new CaptureEventFilterOption("fine-sweep", "Divergências do pente fino (amarelos)"),
                new CaptureEventFilterOption("accepted", "Confirmados"), new CaptureEventFilterOption("corrected", "Corrigidos"),
                new CaptureEventFilterOption("discarded", "Descartados")
            };
            SetCaptureEventFilterOptions(_captureEventStatusFilter, statuses, statusValue);
            var scopedEvents = _captureEventGridEvents.Where(item => string.IsNullOrWhiteSpace(sessionValue) || item.SessionId == sessionValue).ToList();
            var characters = scopedEvents.Select(item => item.Character?.Trim()).Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.CurrentCultureIgnoreCase)
                .Select(value => new CaptureEventFilterOption(value!, value!));
            var hasUnassignedCharacters = scopedEvents.Any(item => string.IsNullOrWhiteSpace(item.Character));
            SetCaptureEventFilterOptions(_captureEventCharacterFilter,
                new[] { new CaptureEventFilterOption("", "Todos os personagens") }
                    .Concat(hasUnassignedCharacters ? new[] { new CaptureEventFilterOption("__none__", "Sem personagem") } : [])
                    .Concat(characters), characterValue);
            var emotions = scopedEvents.Select(item => item.Emotion?.Trim()).Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.CurrentCultureIgnoreCase)
                .Select(value => new CaptureEventFilterOption(value!, value!));
            var hasUnassignedEmotions = scopedEvents.Any(item => string.IsNullOrWhiteSpace(item.Emotion));
            SetCaptureEventFilterOptions(_captureEventEmotionFilter,
                new[] { new CaptureEventFilterOption("", "Todas as emoções") }
                    .Concat(hasUnassignedEmotions ? new[] { new CaptureEventFilterOption("__none__", "Sem emoção") } : [])
                    .Concat(emotions), emotionValue);
        }
        finally
        {
            _settingCaptureEventFilterOptions = false;
            _refreshingCaptureEventFilters = false;
        }
        RefreshCaptureEventFilters();
    }

    private static void SetCaptureEventFilterOptions(ComboBox combo, IEnumerable<CaptureEventFilterOption> options, string selectedValue)
    {
        var items = options.ToArray();
        combo.ItemsSource = items;
        combo.SelectedValue = items.Any(item => item.Value == selectedValue) ? selectedValue : items.FirstOrDefault()?.Value;
    }

    private static string FormatCaptureEventSessionLabel(CaptureSession session)
    {
        var sourceLabel = session.SourceType switch { "youtube" => "YouTube", "file" => "Arquivo", "game" => "Jogo", _ => session.SourceType };
        var shortId = session.SessionId.Length > 8 ? session.SessionId[..8] : session.SessionId;
        return $"{sourceLabel} · {shortId} · {session.StateLabel}";
    }

    private void RefreshCaptureEventFilters()
    {
        if (_captureEventGridView is null || _refreshingCaptureEventFilters) return;
        _captureEventGridView.Refresh();
        var visibleCount = _captureEventGrid.Items.Cast<object>().OfType<ReviewEvent>().Count();
        _captureEventHeading.Text = $"{visibleCount:N0} de {_captureEventGridTotalCount:N0} eventos · arraste para reorganizar; ajuste as bordas para redimensionar";
        UpdateCaptureEventBulkToolbar();
    }

    private bool CaptureEventMatchesFilters(object item)
    {
        if (item is not ReviewEvent reviewEvent) return false;
        var sessionId = _captureEventSessionFilter?.SelectedValue as string;
        if (!string.IsNullOrWhiteSpace(sessionId) && reviewEvent.SessionId != sessionId) return false;
        var status = _captureEventStatusFilter?.SelectedValue as string;
        if (status == "pending" && (reviewEvent.ReviewStatus != "pending" || reviewEvent.Confidence < 0.68)) return false;
        if (status == "low-confidence" && (reviewEvent.ReviewStatus != "pending" || reviewEvent.Confidence >= 0.68)) return false;
        if (status == "fine-sweep" && !reviewEvent.IsFineSweepDivergence) return false;
        if (status is "accepted" or "corrected" or "discarded" && reviewEvent.ReviewStatus != status) return false;
        var character = _captureEventCharacterFilter?.SelectedValue as string;
        if (character == "__none__" && !string.IsNullOrWhiteSpace(reviewEvent.Character)) return false;
        if (!string.IsNullOrWhiteSpace(character) && character != "__none__" && !string.Equals(reviewEvent.Character?.Trim(), character, StringComparison.OrdinalIgnoreCase)) return false;
        var emotion = _captureEventEmotionFilter?.SelectedValue as string;
        if (emotion == "__none__" && !string.IsNullOrWhiteSpace(reviewEvent.Emotion)) return false;
        if (!string.IsNullOrWhiteSpace(emotion) && emotion != "__none__" && !string.Equals(reviewEvent.Emotion?.Trim(), emotion, StringComparison.OrdinalIgnoreCase)) return false;
        if (double.TryParse(_captureEventConfidenceFilter?.Text?.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var minimumConfidence) &&
            minimumConfidence > 0 && reviewEvent.Confidence < minimumConfidence) return false;
        return true;
    }

    private async Task RefreshCaptureEventGridAsync(string? preferredSessionId = null, string? preferredEventId = null)
    {
        var selectedId = preferredEventId ?? (_captureEventGrid.SelectedItem as ReviewEvent)?.EventId ?? _selectedCaptureEvent?.EventId;
        try
        {
            var events = await _api.GetEventsAsync();
            SynchronizeCaptureEventCollection(_captureEventGridEvents, events, subscribeToSelection: true);
            _captureEventGridTotalCount = _captureEventGridEvents.Count;
            RefreshCaptureEventFilterOptions();
            var selected = _captureEventGrid.Items.Cast<object>().OfType<ReviewEvent>().FirstOrDefault(item => item.EventId == selectedId)
                ?? _captureEventGrid.Items.Cast<object>().OfType<ReviewEvent>().FirstOrDefault(item => item.SessionId == preferredSessionId)
                ?? _captureEventGrid.Items.Cast<object>().OfType<ReviewEvent>().FirstOrDefault();
            _captureEventGridSelectionUpdating = true;
            _captureEventGrid.SelectedItem = selected;
            _captureEventGridSelectionUpdating = false;
            if (selected is null) await DisplayCaptureEventAsync(null);
            else await DisplayCaptureEventAsync(selected);
        }
        catch (Exception exception)
        {
            _captureEventHeading.Text = $"Não foi possível carregar a lista de eventos: {exception.Message}";
        }
    }

    private void SynchronizeCaptureEventCollection(ObservableCollection<ReviewEvent> collection,
        IEnumerable<ReviewEvent> incomingEvents, bool subscribeToSelection = false)
    {
        var ordered = incomingEvents.OrderBy(item => item.StartTime).ThenBy(item => item.Sequence).ToList();
        var existingById = collection.ToDictionary(item => item.EventId, StringComparer.Ordinal);
        var desired = new List<ReviewEvent>(ordered.Count);
        foreach (var incoming in ordered)
        {
            if (existingById.TryGetValue(incoming.EventId, out var current))
            {
                current.UpdateFrom(incoming);
                current.IsFineSweepDivergence = _captureFineSweepEventIds.Contains(current.EventId) && current.SessionId == _captureFineSweepSessionId;
                current.CharacterColor = CaptureTimelineSpeakerColor(current).ToString();
                desired.Add(current);
            }
            else
            {
                if (subscribeToSelection) incoming.PropertyChanged += CaptureEvent_PropertyChanged;
                incoming.IsFineSweepDivergence = _captureFineSweepEventIds.Contains(incoming.EventId) && incoming.SessionId == _captureFineSweepSessionId;
                incoming.CharacterColor = CaptureTimelineSpeakerColor(incoming).ToString();
                desired.Add(incoming);
            }
        }

        var retained = desired.Select(item => item.EventId).ToHashSet(StringComparer.Ordinal);
        for (var index = collection.Count - 1; index >= 0; index--)
        {
            if (!retained.Contains(collection[index].EventId)) collection.RemoveAt(index);
        }

        for (var index = 0; index < desired.Count; index++)
        {
            var currentIndex = collection.IndexOf(desired[index]);
            if (currentIndex < 0) collection.Insert(index, desired[index]);
            else if (currentIndex != index) collection.Move(currentIndex, index);
        }
    }

    private void CaptureEventGrid_LoadingRow(object? sender, DataGridRowEventArgs e)
    {
        if (e.Row.Item is not ReviewEvent item) return;
        e.Row.ToolTip = $"#{item.Sequence} · {item.StartPreciseLabel}–{item.EndPreciseLabel}\n{item.TextForList}";
        if (item.IsFineSweepDivergence) e.Row.Background = Brush("#332F1B");
        else if (item.ReviewStatus == "pending" && item.Confidence < 0.68) e.Row.Background = Brush("#321E25");
        else e.Row.Background = Brush("#101B2A");
    }

    private void CaptureEventGrid_PreviewMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_captureEventGrid.SelectedItem is ReviewEvent item && item.SessionId == _selectedSession?.SessionId)
        {
            if (_captureSelectionMovesPlayhead) SeekCapturePreview(item.StartTime);
            e.Handled = true;
        }
    }

    private void SetVisibleCaptureEventsSelected(bool isSelected)
    {
        if (_captureEventGridView is null) return;
        foreach (var item in _captureEventGrid.Items.Cast<object>().OfType<ReviewEvent>()) item.IsSelectedInCaptureList = isSelected;
        UpdateCaptureEventBulkToolbar();
    }

    private void CaptureEvent_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ReviewEvent.IsSelectedInCaptureList)) UpdateCaptureEventBulkToolbar();
    }

    private List<ReviewEvent> GetSelectedCaptureEvents() =>
        _captureEventGridEvents.Where(item => item.IsSelectedInCaptureList).ToList();

    private void UpdateCaptureEventBulkToolbar()
    {
        if (_captureEventBulkToolbar is null) return;
        var selected = GetSelectedCaptureEvents();
        _captureEventBulkToolbar.Visibility = selected.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        _captureEventBulkCount.Text = $"{selected.Count:N0} selecionado(s)";
        _captureEventBulkMergeButton.IsEnabled = selected.Count is >= 2 and <= 12 && selected.Select(item => item.SessionId).Distinct(StringComparer.Ordinal).Count() == 1;
        var visible = _captureEventGrid.Items.Cast<object>().OfType<ReviewEvent>().ToList();
        if (_captureEventGrid.Columns.FirstOrDefault()?.Header is CheckBox selectAll)
        {
            _updatingCaptureEventSelectAll = true;
            selectAll.IsChecked = visible.Count > 0 && visible.All(item => item.IsSelectedInCaptureList)
                ? true : visible.Any(item => item.IsSelectedInCaptureList) ? null : false;
            _updatingCaptureEventSelectAll = false;
        }
    }

    private async Task RunCaptureEventBulkActionAsync(string route, string resultLabel)
    {
        var selected = GetSelectedCaptureEvents();
        if (selected.Count == 0) return;
        try
        {
            await _api.PostAsync(route, new { event_ids = selected.Select(item => item.EventId).ToArray() });
            if (_selectedSession is not null) await RefreshCaptureEventsAsync();
            else await RefreshCaptureEventGridAsync();
            await RefreshProjectProgressAsync();
            SetStatus($"{selected.Count:N0} {resultLabel}.");
        }
        catch (Exception exception) { SetStatus($"Não foi possível atualizar os eventos selecionados: {exception.Message}"); }
    }

    private async Task MergeSelectedCaptureEventsAsync()
    {
        var selected = GetSelectedCaptureEvents();
        if (selected.Count < 2 || selected.Count > 12 || selected.Select(item => item.SessionId).Distinct(StringComparer.Ordinal).Count() != 1) return;
        try
        {
            await _api.PostAsync("api/events/merge", new { event_ids = selected.OrderBy(item => item.StartTime).Select(item => item.EventId).ToArray() });
            if (_selectedSession is not null) await RefreshCaptureEventsAsync();
            else await RefreshCaptureEventGridAsync();
            SetStatus("Eventos unidos; os registros originais foram preservados.");
        }
        catch (Exception exception) { SetStatus($"Não foi possível unir os eventos: {exception.Message}"); }
    }

    private async Task DiscardSelectedCaptureEventsAsync()
    {
        var selected = GetSelectedCaptureEvents();
        if (selected.Count == 0) return;
        try
        {
            var (permanent, confirm) = await GetCaptureRemovalPreferencesAsync();
            if (confirm && !ConfirmCaptureEventRemoval(selected.Count, permanent)) return;
            await RunCaptureEventBulkActionAsync(permanent ? "api/events/bulk-delete" : "api/events/bulk-discard",
                permanent ? "diálogo(s) excluído(s) definitivamente" : "evento(s) removido(s) da revisão");
        }
        catch (Exception exception) { SetStatus($"Não foi possível ler as opções de remoção: {exception.Message}"); }
    }

    private async Task<(bool Permanent, bool Confirm)> GetCaptureRemovalPreferencesAsync()
    {
        var settings = await _api.GetJsonAsync("api/settings");
        var review = settings.TryGetProperty("review", out var value) && value.ValueKind == JsonValueKind.Object
            ? value : default;
        var permanent = ReadBoolean(review, "permanent_discard");
        var confirm = review.ValueKind != JsonValueKind.Object ||
                      !review.TryGetProperty("confirm_dialogue_removal", out var confirmValue) ||
                      confirmValue.ValueKind != JsonValueKind.False;
        return (permanent, confirm);
    }

    private bool ConfirmCaptureEventRemoval(int count, bool permanent)
    {
        var operation = permanent ? "excluir definitivamente" : "descartar da revisão";
        var consequence = permanent
            ? "Os diálogos selecionados e os vínculos sem uso compartilhado serão apagados do projeto."
            : "Os diálogos continuarão disponíveis no filtro Descartados.";
        return MessageBox.Show(Window.GetWindow(this), $"Deseja {operation} {count:N0} diálogo(s)?\n\n{consequence}",
            permanent ? "Excluir diálogos" : "Remover diálogos da revisão",
            MessageBoxButton.YesNo, permanent ? MessageBoxImage.Warning : MessageBoxImage.Question) == MessageBoxResult.Yes;
    }

    private sealed record CaptureEventFilterOption(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed class CaptureEventTablePreferences
    {
        public List<CaptureEventColumnPreference> Columns { get; set; } = [];
    }

    private sealed class CaptureEventColumnPreference
    {
        public string Key { get; set; } = "";
        public int DisplayIndex { get; set; }
        public double Width { get; set; }
        public DataGridLengthUnitType WidthUnit { get; set; }
        public bool IsVisible { get; set; }
    }

    private sealed class CaptureTimelinePreferences
    {
        public string? LastSessionId { get; set; }
        public Dictionary<string, CaptureTimelineViewState> Sessions { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class CaptureTimelineViewState
    {
        public double PixelsPerSecond { get; set; } = 2;
        public double LeftOffsetSeconds { get; set; }
        public double PlayheadOffsetSeconds { get; set; }
    }

    private static FrameworkElement Labelled(string label, FrameworkElement control)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = label, FontSize = 9, Foreground = Brush("#A9BACD") });
        panel.Children.Add(control);
        return panel;
    }

    private static FrameworkElement Paired(string leftLabel, Control left, string rightLabel, Control right)
    {
        var grid = new Grid { Margin = new Thickness(0, 3, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(Labelled(leftLabel, left));
        var rightPanel = Labelled(rightLabel, right);
        Grid.SetColumn(rightPanel, 2);
        grid.Children.Add(rightPanel);
        return grid;
    }

    private static Button CaptureActionButton(string text, RoutedEventHandler handler, bool primary = false)
    {
        var button = new Button { Content = text, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(3, 0, 0, 0), FontSize = 9 };
        if (primary) button.Background = Brush("#1769C2");
        button.Click += handler;
        return button;
    }

    private static Button CaptureReviewActionButton(string text, string background, string border,
        double minWidth, RoutedEventHandler handler, bool emphasized = false, string? tooltip = null)
    {
        var button = CaptureActionButton(text, handler);
        button.Background = Brush(background);
        button.BorderBrush = Brush(border);
        button.BorderThickness = new Thickness(1);
        button.Foreground = Brush("#F3F8FD");
        button.Padding = emphasized ? new Thickness(8, 4, 8, 4) : new Thickness(6, 4, 6, 4);
        button.MinWidth = minWidth;
        button.MinHeight = emphasized ? 28 : 26;
        button.FontSize = emphasized ? 10.5 : 9.5;
        button.FontWeight = emphasized ? FontWeights.SemiBold : FontWeights.Normal;
        button.Margin = new Thickness(3, 0, 0, 0);
        button.MinHeight = emphasized ? 30 : 28;
        button.ToolTip = tooltip ?? text;
        return button;
    }

    private static Button CaptureDetailsTabButton(string text, bool selected = false) => new()
    {
        Content = text,
        Background = Brush(selected ? "#1769C2" : "#17283D"),
        BorderBrush = Brush(selected ? "#4A9FF6" : "#263A52"),
        BorderThickness = new Thickness(1),
        Foreground = Brush(selected ? "#FFFFFF" : "#D7E2EF"),
        Padding = new Thickness(5, 4, 5, 4),
        Margin = new Thickness(0, 0, 3, 0),
        FontSize = 9,
        FontWeight = FontWeights.SemiBold,
        MinHeight = 25
    };

    private static Button CaptureTimelineButton(string text, string tooltip, RoutedEventHandler handler)
    {
        var button = CaptureActionButton(text, handler);
        button.ToolTip = tooltip;
        return button;
    }

    private void UpdateCaptureActiveDialogueButton()
    {
        UpdateCaptureTimelineToggleButton(
            _captureActiveDialogueButton,
            _captureActiveDialogueSelection,
            "◎ Playhead seleciona",
            "● Playhead seleciona");
    }

    private void UpdateCaptureTimelineFollowButton()
    {
        UpdateCaptureTimelineToggleButton(
            _captureFollowButton,
            _captureTimelineFollowing,
            "◎ Seguir falas",
            "● Seguir falas");
    }

    private void UpdateCaptureSelectionMovesPlayheadButton()
    {
        UpdateCaptureTimelineToggleButton(
            _captureSelectionMovesPlayheadButton,
            _captureSelectionMovesPlayhead,
            "○ Seleção move",
            "● Seleção move");
        if (_captureSelectionMovesPlayheadButton is not null)
            _captureSelectionMovesPlayheadButton.ToolTip = _captureSelectionMovesPlayhead
                ? "Marcado: ao selecionar uma legenda, mover o playhead para o início dela."
                : "Desmarcado: selecionar uma legenda não move o playhead; clique em uma área vazia da timeline para reposicioná-lo.";
    }

    private static void UpdateCaptureTimelineToggleButton(Button? button, bool isActive, string inactiveContent, string activeContent)
    {
        if (button is null) return;

        button.Content = isActive ? activeContent : inactiveContent;
        if (isActive)
        {
            button.Background = Brush("#1769C2");
            button.BorderBrush = Brush("#5CB9FF");
            button.Foreground = Brush("#FFFFFF");
        }
        else
        {
            button.ClearValue(Control.BackgroundProperty);
            button.ClearValue(Control.BorderBrushProperty);
            button.ClearValue(Control.ForegroundProperty);
        }
    }

    private static Button CaptureZoomButton(bool zoomIn, RoutedEventHandler handler)
    {
        var button = CaptureActionButton("", handler);
        button.ToolTip = zoomIn ? "Aumentar o zoom da linha do tempo" : "Reduzir o zoom da linha do tempo";
        var glyph = new Canvas { Width = 18, Height = 18, IsHitTestVisible = false };
        var color = Brush("#C8E5F4");
        var lens = new System.Windows.Shapes.Ellipse { Width = 11, Height = 11, Stroke = color, StrokeThickness = 1.7 };
        Canvas.SetLeft(lens, 1); Canvas.SetTop(lens, 1); glyph.Children.Add(lens);
        glyph.Children.Add(new System.Windows.Shapes.Line { X1 = 10, Y1 = 10, X2 = 17, Y2 = 17,
            Stroke = color, StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        glyph.Children.Add(new System.Windows.Shapes.Line { X1 = 3.5, Y1 = 6.5, X2 = 9.5, Y2 = 6.5,
            Stroke = color, StrokeThickness = 1.6 });
        if (zoomIn) glyph.Children.Add(new System.Windows.Shapes.Line { X1 = 6.5, Y1 = 3.5, X2 = 6.5, Y2 = 9.5,
            Stroke = color, StrokeThickness = 1.6 });
        button.Content = glyph;
        button.MinWidth = 30;
        return button;
    }

    private async void View_Loaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        AttachCaptureTimelineWindowClosingHandler();
        _ = InitializeBrowserPlayerAsync();
        if (!_captureDockLayoutsLoaded)
        {
            if (_resetVideoLayoutOnLoad)
            {
                _resetVideoLayoutOnLoad = false;
                RestoreCaptureDockLayout(RealCapturePanel, _realCaptureLayoutSerializer, _realCaptureLayoutPath);
                ApplyDefaultVideoDockLayout();
            }
            else if (_pendingVideoLayoutJson is not null || _pendingRealLayoutJson is not null)
                ApplyPendingCaptureDockLayouts();
            else
                RestoreCaptureDockLayouts();
            _pendingVideoLayoutJson = null;
            _pendingRealLayoutJson = null;
            UpdateCaptureCardSizes(VideoPanel, useRestoredPaneSizes: true);
            UpdateCaptureCardSizes(RealCapturePanel, useRestoredPaneSizes: true);
            ApplyPendingCaptureCardSizes();
            _captureDockLayoutsLoaded = true;
            SaveCaptureDockLayouts();
        }
        await RefreshSessionsAsync(true);
        await RefreshProjectProgressAsync();
        if (_sessions.Any(session => session.IsRunning)) _pollTimer.Start();
        if (_realCaptureSelected) await InitializeRealCaptureAsync();
    }

    private void View_Unloaded(object sender, RoutedEventArgs e)
    {
        _loaded = false;
        SaveCaptureTimelinePreferences();
        _runtimeSpeechPreferenceSaveTimer.Stop();
        SaveRuntimeSpeechDisplayPreferences();
        _pollTimer.Stop();
        _playerTimer.Stop();
        _runtimePollTimer.Stop();
        _captureLayoutSaveTimer.Stop();
        SaveDockLayoutsNow();
        CancelStillPreviewRequest();
        _ffmpegPreview.Stop();
        _proxyBuildCancellation?.Cancel();
        _proxyBuildSessionId = null;
        VideoPlayer.Pause();
        if (_browserActive) BrowserCommand("pause()");
        _isPlaying = false;
    }

    private void AttachCaptureTimelineWindowClosingHandler()
    {
        var owner = Window.GetWindow(this);
        if (ReferenceEquals(owner, _captureTimelineOwnerWindow)) return;

        if (_captureTimelineOwnerWindow is not null && _captureTimelineWindowClosingHandler is not null)
            _captureTimelineOwnerWindow.Closing -= _captureTimelineWindowClosingHandler;

        _captureTimelineOwnerWindow = owner;
        _captureTimelineWindowClosingHandler = owner is null
            ? null
            : (_, _) => SaveCaptureTimelinePreferences();
        if (_captureTimelineOwnerWindow is not null && _captureTimelineWindowClosingHandler is not null)
            _captureTimelineOwnerWindow.Closing += _captureTimelineWindowClosingHandler;
    }

    private JsonLayoutSerializer CreateCaptureLayoutSerializer(DockingManager manager)
    {
        var serializer = new JsonLayoutSerializer(manager);
        serializer.LayoutSerializationCallback += (_, args) =>
        {
            if (_captureDockContents.TryGetValue(args.Model.ContentId ?? "", out var content))
                args.Content = content;
        };
        return serializer;
    }

    private void CaptureDockLayout_Changed(object? sender, EventArgs e)
    {
        if (_applyingCaptureCardSize || !_captureDockLayoutsLoaded) return;
        var manager = sender as DockingManager
            ?? (ReferenceEquals(sender, VideoPanel.Layout) ? VideoPanel
                : ReferenceEquals(sender, RealCapturePanel.Layout) ? RealCapturePanel : null);
        if (_loaded && manager is not null && _collapsedDockPanes.Count == 0)
            UpdateCaptureCardSizes(manager);
        if (!_captureDockLayoutsLoaded || !_loaded || _collapsedDockPanes.Count > 0) return;
        _captureLayoutSaveTimer.Stop();
        _captureLayoutSaveTimer.Start();
    }

    private void CaptureDock_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_loaded || !_captureDockLayoutsLoaded || _collapsedDockPanes.Count > 0
            || sender is not DockingManager manager) return;
        UpdateCaptureCardSizes(manager);
        _captureLayoutSaveTimer.Stop();
        _captureLayoutSaveTimer.Start();
    }

    private void VideoPanelLayout_Updated(object? sender, EventArgs e) => CaptureDockLayout_Changed(VideoPanel, e);

    private void RealCapturePanelLayout_Updated(object? sender, EventArgs e) => CaptureDockLayout_Changed(RealCapturePanel, e);

    private void CaptureDockManager_LayoutChanged(object? sender, EventArgs e)
    {
        if (sender is DockingManager manager)
        {
            if (ReferenceEquals(manager, VideoPanel))
            {
                manager.Layout.Updated -= VideoPanelLayout_Updated;
                manager.Layout.Updated += VideoPanelLayout_Updated;
            }
            else if (ReferenceEquals(manager, RealCapturePanel))
            {
                manager.Layout.Updated -= RealCapturePanelLayout_Updated;
                manager.Layout.Updated += RealCapturePanelLayout_Updated;
            }
        }
        CaptureDockLayout_Changed(sender, e);
    }

    private void UpdateCaptureCardSizes(DockingManager manager, bool useRestoredPaneSizes = false)
    {
        foreach (var pane in manager.Layout.Descendents().OfType<LayoutAnchorablePane>())
        {
            if (pane.SelectedContent is not LayoutAnchorable selected || string.IsNullOrWhiteSpace(selected.ContentId))
                continue;

            var contentId = selected.ContentId;
            if (!_activeCaptureCards.TryGetValue(pane, out var previousId))
            {
                _activeCaptureCards[pane] = contentId;
                if (useRestoredPaneSizes)
                    RememberCaptureCardSize(contentId, pane);
                else if (_captureCardSizes.ContainsKey(contentId))
                    ApplyCaptureCardSize(contentId, pane);
                else if (pane.Children.Count == 1)
                    RememberCaptureCardSize(contentId, pane);
                else
                {
                    SetCaptureCardSize(contentId, DefaultCaptureCardSize(contentId));
                    ApplyCaptureCardSize(contentId, pane);
                }
                continue;
            }

            if (!string.Equals(previousId, contentId, StringComparison.Ordinal))
            {
                RememberCaptureCardSize(previousId, pane);
                _activeCaptureCards[pane] = contentId;
                if (!_captureCardSizes.ContainsKey(contentId))
                    SetCaptureCardSize(contentId, DefaultCaptureCardSize(contentId));
                ApplyCaptureCardSize(contentId, pane);
            }
            else
                RememberCaptureCardSize(contentId, pane);
        }
    }

    private void RememberCaptureCardSize(string contentId, LayoutAnchorablePane pane)
    {
        var previous = _captureCardSizes.GetValueOrDefault(contentId) ?? DefaultCaptureCardSize(contentId);
        var updated = previous with
        {
            WidthValue = pane.DockWidth.Value,
            WidthUnit = pane.DockWidth.IsAbsolute ? GridUnitType.Pixel : GridUnitType.Star,
            HeightValue = pane.DockHeight.Value,
            HeightUnit = pane.DockHeight.IsAbsolute ? GridUnitType.Pixel : GridUnitType.Star,
            MinimumWidth = pane.DockMinWidth,
            MinimumHeight = pane.DockMinHeight
        };
        if (updated != previous) SetCaptureCardSize(contentId, updated);
    }

    private void SetCaptureCardSize(string contentId, CaptureCardSize size)
    {
        _captureCardSizes[contentId] = size;
        _captureCardSizesDirty = true;
    }

    private void ApplyCaptureCardSize(string contentId, LayoutAnchorablePane pane)
    {
        var size = _captureCardSizes.GetValueOrDefault(contentId) ?? DefaultCaptureCardSize(contentId);
        _applyingCaptureCardSize = true;
        try
        {
            pane.DockMinWidth = size.MinimumWidth;
            pane.DockMinHeight = size.MinimumHeight;
            pane.DockWidth = new GridLength(Math.Max(0.1, size.WidthValue), size.WidthUnit);
            pane.DockHeight = new GridLength(Math.Max(0.1, size.HeightValue), size.HeightUnit);
        }
        finally
        {
            _applyingCaptureCardSize = false;
        }
    }

    private void ActivateCaptureCardSize(string contentId, LayoutAnchorablePane pane)
    {
        if (string.IsNullOrWhiteSpace(contentId)) return;
        if (!_captureCardSizes.ContainsKey(contentId))
            SetCaptureCardSize(contentId, DefaultCaptureCardSize(contentId));
        ApplyCaptureCardSize(contentId, pane);
        if (_loaded)
        {
            _captureLayoutSaveTimer.Stop();
            _captureLayoutSaveTimer.Start();
        }
    }

    private CaptureCardSize DefaultCaptureCardSize(string contentId)
    {
        var height = CapturePanelHeight(contentId);
        if (contentId == "capture-video-roi")
            height = new GridLength(1 + Math.Max(0, _roiRegions.Count - 1) * 0.15, GridUnitType.Star);
        var width = new GridLength(1, GridUnitType.Star);
        return new CaptureCardSize(width.Value, GridUnitType.Star, height.Value,
            height.IsAbsolute ? GridUnitType.Pixel : GridUnitType.Star, 0, 0);
    }

    private void LoadCaptureCardSizes()
    {
        if (!File.Exists(_captureCardSizesPath)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, CaptureCardSize>>(File.ReadAllText(_captureCardSizesPath));
            if (saved is null) return;
            foreach (var (contentId, size) in saved)
                if (!string.IsNullOrWhiteSpace(contentId) && size.WidthValue > 0 && size.HeightValue > 0)
                    _captureCardSizes[contentId] = size;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            Debug.WriteLine($"Capture card size restore failed: {exception.Message}");
        }
    }

    private void SaveCaptureCardSizes()
    {
        if (!_captureCardSizesDirty) return;
        try
        {
            var directory = Path.GetDirectoryName(_captureCardSizesPath);
            if (string.IsNullOrWhiteSpace(directory)) return;
            Directory.CreateDirectory(directory);
            var temporaryPath = _captureCardSizesPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_captureCardSizes,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, _captureCardSizesPath, overwrite: true);
            _captureCardSizesDirty = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Capture card size save failed: {exception.Message}");
        }
    }

    private void LoadCaptureEventEvidenceSplit()
    {
        if (!File.Exists(_captureEventEvidenceSplitPath)) return;
        try
        {
            var value = File.ReadAllText(_captureEventEvidenceSplitPath);
            if (double.TryParse(value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var ratio)
                && double.IsFinite(ratio))
                _captureEventEvidenceSplitRatio = Math.Clamp(ratio, 0.25, 0.75);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Capture event evidence split restore failed: {exception.Message}");
        }
    }

    private void SaveCaptureEventEvidenceSplit()
    {
        if (_captureEventPreviewRow is null || _captureEventGalleryRow is null) return;
        var totalHeight = _captureEventPreviewRow.ActualHeight + _captureEventGalleryRow.ActualHeight;
        if (totalHeight <= 0 || !double.IsFinite(totalHeight)) return;

        var ratio = _captureEventPreviewRow.ActualHeight / totalHeight;
        if (!double.IsFinite(ratio)) return;
        _captureEventEvidenceSplitRatio = Math.Clamp(ratio, 0.25, 0.75);
        try
        {
            var directory = Path.GetDirectoryName(_captureEventEvidenceSplitPath);
            if (string.IsNullOrWhiteSpace(directory)) return;
            Directory.CreateDirectory(directory);
            var temporaryPath = _captureEventEvidenceSplitPath + ".tmp";
            File.WriteAllText(temporaryPath, _captureEventEvidenceSplitRatio.ToString("0.000",
                System.Globalization.CultureInfo.InvariantCulture));
            File.Move(temporaryPath, _captureEventEvidenceSplitPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Capture event evidence split save failed: {exception.Message}");
        }
    }

    private void CaptureDock_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;

        // AvalonDock's pin normally moves the entire tab group into a side flyout.
        // Keep its location and collapse only the content row of the pane instead.
        var button = FindDockVisualAncestor<ButtonBase>(source);
        if (button is not null && IsDockAutoHideButton(button))
        {
            var paneControl = FindDockVisualAncestor<LayoutAnchorablePaneControl>(button);
            var pane = paneControl?.Model as LayoutAnchorablePane
                ?? (FindDockVisualAncestor<LayoutAnchorableControl>(button)?.Model?.Parent as LayoutAnchorablePane);
            if (pane is null) return;
            e.Handled = ToggleDockPane(pane, paneControl);
            return;
        }

        // When minimized, the panel's title bar is the only visible part. Clicking
        // it restores the panel; the panel template itself stays in the layout.
        var visiblePaneControl = FindDockVisualAncestor<LayoutAnchorablePaneControl>(source);
        if (FindDockVisualAncestor<ButtonBase>(source) is null
            && visiblePaneControl?.Model is LayoutAnchorablePane collapsedPane
            && _collapsedDockPanes.ContainsKey(collapsedPane))
        {
            ExpandDockPane(collapsedPane, visiblePaneControl);
            e.Handled = true;
            return;
        }

        if (FindDockVisualAncestor<LayoutAnchorableTabItem>(source) is { Model: LayoutAnchorable selectedTab })
        {
            var selectedPane = selectedTab.Parent as LayoutAnchorablePane;
            var selectedPaneControl = FindDockVisualAncestor<LayoutAnchorablePaneControl>(source);
            if (selectedPane is not null)
            {
                if (_collapsedDockPanes.ContainsKey(selectedPane))
                    ExpandDockPane(selectedPane, selectedPaneControl);
                if (selectedPane.SelectedContent is LayoutAnchorable previousTab
                    && !string.Equals(previousTab.ContentId, selectedTab.ContentId, StringComparison.Ordinal))
                    RememberCaptureCardSize(previousTab.ContentId ?? "", selectedPane);
                _activeCaptureCards[selectedPane] = selectedTab.ContentId ?? "";
                ActivateCaptureCardSize(selectedTab.ContentId ?? "", selectedPane);
            }
            return;
        }

        // With the content hidden, a click on any visible tab opens the group again.
        if (FindDockVisualAncestor<AnchorablePaneTabPanel>(source) is null) return;
        var tabPaneControl = FindDockVisualAncestor<LayoutAnchorablePaneControl>(source);
        if (tabPaneControl?.Model is LayoutAnchorablePane tabPane && _collapsedDockPanes.ContainsKey(tabPane))
            ExpandDockPane(tabPane, tabPaneControl);
    }

    private static T? FindDockVisualAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match) return match;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private static bool IsDockAutoHideButton(ButtonBase button)
    {
        if (button.Name.Contains("AutoHide", StringComparison.OrdinalIgnoreCase)) return true;
        var tooltip = button.ToolTip is ToolTip tip ? tip.Content?.ToString() : button.ToolTip?.ToString();
        return tooltip?.Contains("Esconder Automaticamente", StringComparison.OrdinalIgnoreCase) == true
            || tooltip?.Contains("Auto Hide", StringComparison.OrdinalIgnoreCase) == true
            || tooltip?.Contains("Auto-Hide", StringComparison.OrdinalIgnoreCase) == true;
    }

    private bool ToggleDockPane(LayoutAnchorablePane pane, LayoutAnchorablePaneControl? paneControl)
    {
        if (_collapsedDockPanes.ContainsKey(pane))
        {
            ExpandDockPane(pane, paneControl);
            return true;
        }

        paneControl ??= FindDockPaneControl(pane);
        if (paneControl is null) return false;
        var contents = pane.Children.OfType<LayoutAnchorable>()
            .Select(anchorable => anchorable.Content)
            .OfType<FrameworkElement>()
            .Distinct()
            .ToDictionary(content => content, content => content.Visibility);
        if (contents.Count == 0) return false;

        var adjacentResizers = FindPreviewDividerResizers(pane, paneControl);
        var paneRow = pane.Root?.Manager is { } manager ? FindDockElementRow(paneControl, manager) : null;
        _collapsedDockPanes[pane] = (pane.DockHeight, pane.DockMinHeight, contents,
            paneControl.Height, paneControl.MinHeight, paneRow, paneRow?.Height ?? default,
            paneRow?.MinHeight ?? 0, adjacentResizers);
        _captureLayoutSaveTimer.Stop();
        foreach (var content in contents.Keys) content.Visibility = Visibility.Collapsed;
        var collapsedHeight = 34d;
        pane.DockMinHeight = 0;
        pane.DockHeight = new GridLength(collapsedHeight, GridUnitType.Pixel);
        paneControl.MinHeight = 0;
        paneControl.Height = collapsedHeight;
        if (paneRow is not null)
        {
            paneRow.MinHeight = 0;
            paneRow.Height = new GridLength(collapsedHeight, GridUnitType.Pixel);
        }
        foreach (var (resizer, resizerState) in adjacentResizers)
        {
            resizer.Visibility = Visibility.Collapsed;
            resizer.Height = 0;
            resizer.MinHeight = 0;
            if (resizerState.Row is { } row)
            {
                row.MinHeight = 0;
                row.Height = new GridLength(0);
            }
        }
        return true;
    }

    private Dictionary<LayoutGridResizerControl, (Visibility Visibility, double Height, double MinimumHeight,
        RowDefinition? Row, GridLength RowHeight, double RowMinimumHeight)> FindPreviewDividerResizers(
        LayoutAnchorablePane pane, LayoutAnchorablePaneControl paneControl)
    {
        var result = new Dictionary<LayoutGridResizerControl,
            (Visibility Visibility, double Height, double MinimumHeight, RowDefinition? Row, GridLength RowHeight, double RowMinimumHeight)>();
        if (pane.Root?.Manager is not { } manager
            || FindCaptureAnchorable(manager, "capture-video-preview")?.Parent is not LayoutAnchorablePane previewPane
            || ReferenceEquals(previewPane, pane)
            || FindDockPaneControl(previewPane) is not { } previewControl
            || !TryGetDockBounds(paneControl, manager, out var paneBounds)
            || !TryGetDockBounds(previewControl, manager, out var previewBounds))
            return result;

        var centerY = (paneBounds.Top + paneBounds.Bottom + previewBounds.Top + previewBounds.Bottom) / 4;
        var candidates = new List<(LayoutGridResizerControl Resizer, double Distance)>();
        foreach (var resizer in FindVisualChildren<LayoutGridResizerControl>(manager))
        {
            if (!resizer.IsVisible || !TryGetDockBounds(resizer, manager, out var bounds)
                || bounds.Width < bounds.Height)
                continue;

            var overlap = Math.Min(Math.Min(paneBounds.Right, previewBounds.Right), bounds.Right)
                - Math.Max(Math.Max(paneBounds.Left, previewBounds.Left), bounds.Left);
            var sharedWidth = Math.Min(paneBounds.Width, previewBounds.Width);
            if (sharedWidth <= 0 || overlap < sharedWidth * 0.4) continue;

            var minCenterY = Math.Min(paneBounds.Top + paneBounds.Height / 2, previewBounds.Top + previewBounds.Height / 2);
            var maxCenterY = Math.Max(paneBounds.Top + paneBounds.Height / 2, previewBounds.Top + previewBounds.Height / 2);
            var resizerCenterY = bounds.Top + bounds.Height / 2;
            if (resizerCenterY <= minCenterY || resizerCenterY >= maxCenterY) continue;
            candidates.Add((Resizer: resizer, Distance: Math.Abs(resizerCenterY - centerY)));
        }

        if (candidates.OrderBy(candidate => candidate.Distance).FirstOrDefault() is { Resizer: { } adjacent })
        {
            var row = FindDockResizerRow(adjacent, manager);
            result[adjacent] = (adjacent.Visibility, adjacent.Height, adjacent.MinHeight,
                row, row?.Height ?? default, row?.MinHeight ?? 0);
        }
        return result;
    }

    private static RowDefinition? FindDockResizerRow(LayoutGridResizerControl resizer, DockingManager manager)
    {
        for (var parent = VisualTreeHelper.GetParent(resizer); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not Grid grid || !TryGetDockBounds(grid, manager, out var gridBounds)) continue;
            var splitterCenterY = resizer.TransformToAncestor(manager)
                .Transform(new Point(resizer.ActualWidth / 2, resizer.ActualHeight / 2)).Y;
            var rowTop = gridBounds.Top;
            foreach (var row in grid.RowDefinitions)
            {
                if (row.ActualHeight > 0 && splitterCenterY >= rowTop - 1
                    && splitterCenterY <= rowTop + row.ActualHeight + 1)
                    return row;
                rowTop += row.ActualHeight;
            }
        }
        return null;
    }

    private static RowDefinition? FindDockElementRow(FrameworkElement element, DockingManager manager)
    {
        if (!TryGetDockBounds(element, manager, out var elementBounds)) return null;
        var centerY = elementBounds.Top + elementBounds.Height / 2;
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not Grid grid || !TryGetDockBounds(grid, manager, out var gridBounds)) continue;
            var rowTop = gridBounds.Top;
            foreach (var row in grid.RowDefinitions)
            {
                if (row.ActualHeight > 0 && centerY >= rowTop - 1 && centerY <= rowTop + row.ActualHeight + 1)
                    return row;
                rowTop += row.ActualHeight;
            }
        }
        return null;
    }

    private static bool TryGetDockBounds(FrameworkElement element, Visual relativeTo, out Rect bounds)
    {
        bounds = Rect.Empty;
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
        try
        {
            bounds = element.TransformToAncestor(relativeTo)
                .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            return !bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var parent = pending.Pop();
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is T match) yield return match;
                pending.Push(child);
            }
        }
    }

    private void RegisterCaptureDockVisibilityHandlers(DockingManager manager)
    {
        foreach (var anchorable in manager.Layout.Descendents().OfType<LayoutAnchorable>())
        {
            if (!_captureDockVisibilityHandlers.Add(anchorable)) continue;
            anchorable.Closing += CaptureDockAnchorable_Closing;
            anchorable.Hiding += CaptureDockAnchorable_Hiding;
        }
    }

    private void CaptureDockAnchorable_Closing(object? sender, CancelEventArgs e)
    {
        if (TryToggleDockPane(sender)) e.Cancel = true;
    }

    private void CaptureDockAnchorable_Hiding(object? sender, CancelEventArgs e)
    {
        if (TryToggleDockPane(sender)) e.Cancel = true;
    }

    private bool TryToggleDockPane(object? sender)
    {
        if (sender is not LayoutAnchorable anchorable || anchorable.Parent is not LayoutAnchorablePane pane)
            return false;
        return ToggleDockPane(pane, FindDockPaneControl(pane));
    }

    private void ExpandDockPane(LayoutAnchorablePane pane, LayoutAnchorablePaneControl? paneControl = null)
    {
        if (!_collapsedDockPanes.Remove(pane, out var previous)) return;
        foreach (var (content, visibility) in previous.ContentVisibility)
            content.Visibility = visibility;
        paneControl ??= FindDockPaneControl(pane);
        if (paneControl is not null)
        {
            paneControl.Height = previous.ControlHeight;
            paneControl.MinHeight = previous.ControlMinimumHeight;
        }
        pane.DockMinHeight = previous.MinimumHeight;
        pane.DockHeight = previous.Height;
        if (previous.PaneRow is { } paneRow)
        {
            paneRow.Height = previous.PaneRowHeight;
            paneRow.MinHeight = previous.PaneRowMinimumHeight;
        }
        foreach (var (resizer, state) in previous.Resizers)
        {
            resizer.Height = state.Height;
            resizer.MinHeight = state.MinimumHeight;
            resizer.Visibility = state.Visibility;
            if (state.Row is { } row)
            {
                row.Height = state.RowHeight;
                row.MinHeight = state.RowMinimumHeight;
            }
        }
        CaptureDockLayout_Changed(this, EventArgs.Empty);
    }

    private LayoutAnchorablePaneControl? FindDockPaneControl(LayoutAnchorablePane pane)
    {
        var manager = pane.Root?.Manager;
        if (manager is null) return null;
        return FindDockPaneControlInVisualTree(manager, pane);
    }

    private static LayoutAnchorablePaneControl? FindDockPaneControlInVisualTree(DependencyObject root, LayoutAnchorablePane pane)
    {
        if (root is LayoutAnchorablePaneControl control && ReferenceEquals(control.Model, pane)) return control;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindDockPaneControlInVisualTree(VisualTreeHelper.GetChild(root, index), pane) is { } match)
                return match;
        return null;
    }

    private void ExpandCollapsedDockPanes()
    {
        foreach (var pane in _collapsedDockPanes.Keys.ToArray()) ExpandDockPane(pane);
    }

    private void RestoreCaptureDockLayouts()
    {
        RestoreCaptureDockLayout(VideoPanel, _videoLayoutSerializer, _videoLayoutPath);
        RestoreCaptureDockLayout(RealCapturePanel, _realCaptureLayoutSerializer, _realCaptureLayoutPath);
    }

    public (string Video, string Real) ExportDockLayouts()
    {
        CaptureCurrentCaptureCardSizes();
        SaveCaptureCardSizes();
        return (SerializeCaptureLayoutPreservingCollapsedPanes(_videoLayoutSerializer),
            SerializeCaptureLayoutPreservingCollapsedPanes(_realCaptureLayoutSerializer));
    }

    public string ExportCaptureCardSizesSnapshot()
    {
        CaptureCurrentCaptureCardSizes();
        SaveCaptureCardSizes();
        return JsonSerializer.Serialize(_captureCardSizes, new JsonSerializerOptions { WriteIndented = true });
    }

    public void RestoreCaptureCardSizesSnapshot(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        using var document = JsonDocument.Parse(json);
        _pendingCaptureCardSizesJson = json;
        if (!_captureDockLayoutsLoaded) return;
        ApplyPendingCaptureCardSizes();
        SaveCaptureDockLayouts();
    }

    public void SaveDockLayoutsNow()
    {
        if (!_captureDockLayoutsLoaded) return;
        _captureLayoutSaveTimer.Stop();
        SaveCaptureDockLayouts();
    }

    public void RestoreDockLayouts(string? videoLayoutJson, string? realLayoutJson)
    {
        ExpandCollapsedDockPanes();
        if (!string.IsNullOrWhiteSpace(videoLayoutJson))
        {
            using var videoDocument = JsonDocument.Parse(videoLayoutJson);
        }
        if (!string.IsNullOrWhiteSpace(realLayoutJson))
        {
            using var realDocument = JsonDocument.Parse(realLayoutJson);
        }
        _pendingVideoLayoutJson = string.IsNullOrWhiteSpace(videoLayoutJson) ? null : videoLayoutJson;
        _pendingRealLayoutJson = string.IsNullOrWhiteSpace(realLayoutJson) ? null : realLayoutJson;
        if (_captureDockLayoutsLoaded) ApplyPendingCaptureDockLayouts();
    }

    public void ResetVideoDockLayout()
    {
        ExpandCollapsedDockPanes();
        _resetVideoLayoutOnLoad = true;
        if (!_captureDockLayoutsLoaded) return;
        _resetVideoLayoutOnLoad = false;
        ApplyDefaultVideoDockLayout();
    }

    private void ApplyDefaultVideoDockLayout()
    {
        try
        {
            DeserializeCaptureLayoutFromString(VideoPanel, _videoLayoutSerializer, _defaultVideoLayoutJson);
            EnsureCapturePanelsAfterRestore(VideoPanel);
            EnsureVideoColumnArrangement(VideoPanel);
            EnsureVideoStatusPanelsInLeftColumn(VideoPanel);
            ApplyRecommendedCaptureLayout();
            SaveCaptureDockLayouts();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            Debug.WriteLine($"Default capture layout restore failed: {exception.Message}");
        }
    }

    private void ApplyPendingCaptureDockLayouts()
    {
        _activeCaptureCards.Clear();
        if (_pendingVideoLayoutJson is { } videoLayout)
            DeserializeCaptureLayoutFromString(VideoPanel, _videoLayoutSerializer, videoLayout);
        else
            RestoreCaptureDockLayout(VideoPanel, _videoLayoutSerializer, _videoLayoutPath);

        if (_pendingRealLayoutJson is { } realLayout)
            DeserializeCaptureLayoutFromString(RealCapturePanel, _realCaptureLayoutSerializer, realLayout);
        else
            RestoreCaptureDockLayout(RealCapturePanel, _realCaptureLayoutSerializer, _realCaptureLayoutPath);

        EnsureCapturePanelsAfterRestore(VideoPanel);
        EnsureCapturePanelsAfterRestore(RealCapturePanel);
        SaveCaptureDockLayouts();
    }

    private void ApplyPendingCaptureCardSizes()
    {
        if (string.IsNullOrWhiteSpace(_pendingCaptureCardSizesJson)) return;
        Dictionary<string, CaptureCardSize>? saved;
        try
        {
            saved = JsonSerializer.Deserialize<Dictionary<string, CaptureCardSize>>(_pendingCaptureCardSizesJson);
        }
        catch (JsonException exception)
        {
            Debug.WriteLine($"Saved capture card sizes are invalid: {exception.Message}");
            _pendingCaptureCardSizesJson = null;
            return;
        }
        _pendingCaptureCardSizesJson = null;
        if (saved is null) return;

        foreach (var (contentId, size) in saved)
        {
            if (string.IsNullOrWhiteSpace(contentId) || !IsValidCaptureCardSize(size)) continue;
            SetCaptureCardSize(contentId, size);
        }

        ApplyCurrentCaptureCardSizes(VideoPanel);
        ApplyCurrentCaptureCardSizes(RealCapturePanel);
    }

    private static bool IsValidCaptureCardSize(CaptureCardSize size) =>
        double.IsFinite(size.WidthValue) && size.WidthValue > 0
        && double.IsFinite(size.HeightValue) && size.HeightValue > 0
        && double.IsFinite(size.MinimumWidth) && size.MinimumWidth >= 0
        && double.IsFinite(size.MinimumHeight) && size.MinimumHeight >= 0
        && Enum.IsDefined(size.WidthUnit) && Enum.IsDefined(size.HeightUnit);

    private void ApplyCurrentCaptureCardSizes(DockingManager manager)
    {
        foreach (var pane in manager.Layout.Descendents().OfType<LayoutAnchorablePane>())
            if (pane.SelectedContent is LayoutAnchorable { ContentId: { Length: > 0 } contentId }
                && _captureCardSizes.ContainsKey(contentId))
            {
                _activeCaptureCards[pane] = contentId;
                ApplyCaptureCardSize(contentId, pane);
            }
    }

    private void CaptureCurrentCaptureCardSizes()
    {
        if (!_captureDockLayoutsLoaded) return;
        CaptureCurrentCaptureCardSizes(VideoPanel);
        CaptureCurrentCaptureCardSizes(RealCapturePanel);
    }

    private void CaptureCurrentCaptureCardSizes(DockingManager manager)
    {
        foreach (var pane in manager.Layout.Descendents().OfType<LayoutAnchorablePane>())
        {
            if (pane.SelectedContent is not LayoutAnchorable selected || string.IsNullOrWhiteSpace(selected.ContentId))
                continue;
            _activeCaptureCards[pane] = selected.ContentId;
            RememberCaptureCardSize(selected.ContentId, pane);
        }
    }

    private void DeserializeCaptureLayoutFromString(DockingManager manager, JsonLayoutSerializer serializer, string layoutJson)
    {
        using var document = JsonDocument.Parse(layoutJson);
        foreach (var anchorable in manager.Layout.Descendents().OfType<LayoutAnchorable>())
            if (_captureDockContents.ContainsKey(anchorable.ContentId ?? ""))
                anchorable.Content = null;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(layoutJson));
        serializer.Deserialize(stream);
    }

    private static string SerializeCaptureLayoutToString(JsonLayoutSerializer serializer)
    {
        using var writer = new StringWriter();
        serializer.Serialize(writer);
        return writer.ToString();
    }

    private string SerializeCaptureLayoutPreservingCollapsedPanes(JsonLayoutSerializer serializer)
    {
        if (_collapsedDockPanes.Count == 0) return SerializeCaptureLayoutToString(serializer);
        var collapsedSizes = _collapsedDockPanes.Select(entry =>
            (Pane: entry.Key, CollapsedHeight: entry.Key.DockHeight,
                CollapsedMinimumHeight: entry.Key.DockMinHeight, Expanded: entry.Value)).ToArray();
        try
        {
            foreach (var size in collapsedSizes)
            {
                size.Pane.DockMinHeight = size.Expanded.MinimumHeight;
                size.Pane.DockHeight = size.Expanded.Height;
            }
            return SerializeCaptureLayoutToString(serializer);
        }
        finally
        {
            foreach (var size in collapsedSizes)
            {
                size.Pane.DockMinHeight = size.CollapsedMinimumHeight;
                size.Pane.DockHeight = size.CollapsedHeight;
            }
        }
    }

    private void RestoreCaptureDockLayout(DockingManager manager, JsonLayoutSerializer serializer, string path)
    {
        if (File.Exists(path)) try
        {
            // Validate the document before detaching the XAML content from its default layout.
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var anchorable in manager.Layout.Descendents().OfType<LayoutAnchorable>())
                if (_captureDockContents.ContainsKey(anchorable.ContentId ?? ""))
                    anchorable.Content = null;
            using var stream = File.OpenRead(path);
            serializer.Deserialize(stream);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            // A stale/corrupt layout must not make capture unavailable. Reattach the original
            // controls to whichever matching panels are still present in the default layout.
            foreach (var anchorable in manager.Layout.Descendents().OfType<LayoutAnchorable>())
                if (_captureDockContents.TryGetValue(anchorable.ContentId ?? "", out var content) && anchorable.Content is null)
                    anchorable.Content = content;
            Debug.WriteLine($"Capture layout restore failed ({Path.GetFileName(path)}): {exception.Message}");
        }
        EnsureCapturePanelsAfterRestore(manager);
        if (ReferenceEquals(manager, VideoPanel) && !File.Exists(_videoLayoutMigrationMarker))
        {
            EnsureVideoColumnArrangement(manager);
            EnsureVideoStatusPanelsInLeftColumn(manager);
            ApplyRecommendedCaptureLayout();
            SaveCaptureDockLayout(serializer, path);
            try
            {
                var markerDirectory = Path.GetDirectoryName(_videoLayoutMigrationMarker);
                if (!string.IsNullOrWhiteSpace(markerDirectory)) Directory.CreateDirectory(markerDirectory);
                File.WriteAllText(_videoLayoutMigrationMarker, "capture layout migration v6");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Capture layout migration marker failed: {exception.Message}");
            }
        }
        if (ReferenceEquals(manager, VideoPanel) && !File.Exists(_timelineLayoutMigrationMarker))
        {
            var pane = FindCaptureAnchorable(manager, "capture-video-timeline")?.Parent as LayoutAnchorablePane;
            if (pane is not null)
            {
                pane.DockMinHeight = Math.Max(pane.DockMinHeight, 190);
                if (pane.DockHeight.IsStar && pane.DockHeight.Value < 1.65)
                    pane.DockHeight = new GridLength(1.65, GridUnitType.Star);
                SaveCaptureDockLayout(serializer, path);
            }
            try
            {
                var markerDirectory = Path.GetDirectoryName(_timelineLayoutMigrationMarker);
                if (!string.IsNullOrWhiteSpace(markerDirectory)) Directory.CreateDirectory(markerDirectory);
                File.WriteAllText(_timelineLayoutMigrationMarker, "capture timeline layout migration v7");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"Capture timeline layout migration marker failed: {exception.Message}");
            }
        }
        if (ReferenceEquals(manager, VideoPanel) && !File.Exists(_compactProgressLayoutMigrationMarker))
        {
            var pane = FindCaptureAnchorable(manager, "capture-video-progress")?.Parent as LayoutAnchorablePane;
            if (pane is not null && pane.Children.Count == 1)
            {
                pane.DockMinHeight = 82;
                pane.DockHeight = new GridLength(0.6, GridUnitType.Star);
                SaveCaptureDockLayout(serializer, path);
                try
                {
                    var markerDirectory = Path.GetDirectoryName(_compactProgressLayoutMigrationMarker);
                    if (!string.IsNullOrWhiteSpace(markerDirectory)) Directory.CreateDirectory(markerDirectory);
                    File.WriteAllText(_compactProgressLayoutMigrationMarker, "compact project progress layout v8");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Debug.WriteLine($"Capture progress layout migration marker failed: {exception.Message}");
                }
            }
        }
    }

    private void ApplyRecommendedCaptureLayout()
    {
        foreach (var anchorable in VideoPanel.Layout.Descendents().OfType<LayoutAnchorable>())
            if (anchorable.Parent is LayoutAnchorablePane pane) pane.DockHeight = CapturePanelHeight(anchorable.ContentId ?? "");
        var root = VideoPanel.Layout.RootPanel;
        if (root is null || root.Orientation != Orientation.Horizontal) return;
        foreach (var column in root.Children.OfType<LayoutPanel>())
        {
            var ids = column.Descendents().OfType<LayoutAnchorable>().Select(item => item.ContentId).ToHashSet(StringComparer.Ordinal);
            if (ids.Contains("capture-video-source") || ids.Contains("capture-video-roi")) column.DockWidth = new GridLength(1, GridUnitType.Star);
            else if (ids.Contains("capture-video-processing") || ids.Contains("capture-video-details")) column.DockWidth = new GridLength(1, GridUnitType.Star);
            else if (ids.Contains("capture-video-preview")) column.DockWidth = new GridLength(2, GridUnitType.Star);
        }
    }

    private void EnsureCapturePanelsAfterRestore(DockingManager manager)
    {
        var contentIds = ReferenceEquals(manager, VideoPanel)
            ? new[] { "capture-video-source", "capture-video-roi", "capture-video-session-status", "capture-video-dialogue-status", "capture-video-progress", "capture-video-preview", "capture-video-processing", "capture-video-timeline", "capture-video-events", "capture-video-review", "capture-video-details", "capture-video-sessions" }
            : new[] { "capture-real-settings", "capture-real-monitor" };
        foreach (var contentId in contentIds)
        {
            var panel = FindCaptureAnchorable(manager, contentId);
            if (panel is null)
            {
                panel = CreateCaptureAnchorable(contentId);
                InsertCaptureAnchorable(manager, panel);
            }
            else if (manager.Layout.Hidden.Contains(panel))
                panel.Show();
            if (panel.Content is null && _captureDockContents.TryGetValue(contentId, out var content)) panel.Content = content;
        }
        RegisterCaptureDockVisibilityHandlers(manager);
    }

    private void EnsureVideoColumnArrangement(DockingManager manager)
    {
        var root = manager.Layout.RootPanel;
        if (root is null || root.Orientation != Orientation.Horizontal || root.Children.Count >= 3) return;
        var source = FindCaptureAnchorable(manager, "capture-video-source");
        var roi = FindCaptureAnchorable(manager, "capture-video-roi");
        if (source is null || roi is null) return;
        var sourceGroup = source.Parent?.Parent as LayoutPanel;
        var roiGroup = roi.Parent?.Parent as LayoutPanel;
        var centerGroup = FindCaptureAnchorable(manager, "capture-video-preview")?.Parent?.Parent as LayoutPanel;
        if (ReferenceEquals(sourceGroup, centerGroup) || ReferenceEquals(roiGroup, centerGroup) || sourceGroup is null || roiGroup is null)
        {
            var leftColumn = new LayoutPanel { Orientation = Orientation.Vertical, DockWidth = new GridLength(365) };
            MoveAnchorableToColumn(source, leftColumn, new GridLength(2, GridUnitType.Star));
            MoveAnchorableToColumn(roi, leftColumn, new GridLength(1, GridUnitType.Star));
            root.Children.Insert(0, leftColumn);
        }
    }

    private static void MoveAnchorableToColumn(LayoutAnchorable anchorable, LayoutPanel column, GridLength height)
    {
        var oldPane = anchorable.Parent as LayoutAnchorablePane;
        oldPane?.Children.Remove(anchorable);
        var pane = new LayoutAnchorablePane { DockHeight = height };
        pane.Children.Add(anchorable);
        column.Children.Add(pane);
    }

    private void EnsureVideoStatusPanelsInLeftColumn(DockingManager manager)
    {
        var source = FindCaptureAnchorable(manager, "capture-video-source");
        var leftColumn = source?.Parent?.Parent as LayoutPanel;
        if (leftColumn is null || leftColumn.Orientation != Orientation.Vertical) return;
        foreach (var contentId in new[] { "capture-video-session-status", "capture-video-dialogue-status", "capture-video-sessions" })
        {
            var status = FindCaptureAnchorable(manager, contentId);
            if (status is null || ReferenceEquals(status.Parent?.Parent, leftColumn)) continue;
            var oldPane = status.Parent as LayoutAnchorablePane;
            oldPane?.Children.Remove(status);
            var pane = new LayoutAnchorablePane { DockHeight = CapturePanelHeight(contentId) };
            pane.Children.Add(status);
            leftColumn.Children.Add(pane);
        }
    }

    private LayoutAnchorable? FindCaptureAnchorable(DockingManager manager, string contentId) =>
        manager.Layout.Descendents().OfType<LayoutAnchorable>().FirstOrDefault(item => item.ContentId == contentId)
        ?? manager.Layout.Hidden.FirstOrDefault(item => item.ContentId == contentId);

    private LayoutAnchorable CreateCaptureAnchorable(string contentId)
    {
        var titles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["capture-video-source"] = "Fonte do vídeo",
            ["capture-video-roi"] = "Regiões de diálogo",
            ["capture-video-session-status"] = "Status da Sessão",
            ["capture-video-dialogue-status"] = "Status dos Diálogos",
            ["capture-video-progress"] = "Progresso geral do projeto",
            ["capture-video-preview"] = "Prévia do vídeo",
            ["capture-video-processing"] = "Segmento e Processamento",
            ["capture-video-timeline"] = "Linha do Tempo de Eventos",
            ["capture-video-events"] = "Lista de Eventos",
            ["capture-video-review"] = "Revisão e Edição",
            ["capture-video-details"] = "Detalhes do Evento Selecionado",
            ["capture-video-sessions"] = "Blocos e sessões",
            ["capture-real-settings"] = "Configuração da captura real",
            ["capture-real-monitor"] = "Monitor da captura real"
        };
        return new LayoutAnchorable
        {
            Title = titles.GetValueOrDefault(contentId, contentId), ContentId = contentId,
            Content = _captureDockContents.GetValueOrDefault(contentId),
            CanClose = true, CanHide = true, CanFloat = true, CanAutoHide = true
        };
    }

    private void InsertCaptureAnchorable(DockingManager manager, LayoutAnchorable anchorable)
    {
        var id = anchorable.ContentId ?? "";
        if (ReferenceEquals(manager, VideoPanel) && id is "capture-video-progress" or "capture-video-processing" or "capture-video-events" or "capture-video-details")
        {
            var root = manager.Layout.RootPanel;
            if (root is not null && root.Orientation == Orientation.Horizontal)
            {
                var rightColumn = root.Children.OfType<LayoutPanel>()
                    .FirstOrDefault(group => group.Children.OfType<LayoutAnchorablePane>().Any(pane =>
                        pane.Children.Any(item => item.ContentId is "capture-video-progress" or "capture-video-processing" or "capture-video-events" or "capture-video-details")));
                if (rightColumn is null)
                {
                    rightColumn = new LayoutPanel { Orientation = Orientation.Vertical, DockWidth = new GridLength(300) };
                    root.Children.Add(rightColumn);
                }
                var rightPane = new LayoutAnchorablePane { DockHeight = CapturePanelHeight(id) };
                rightPane.Children.Add(anchorable);
                if (id == "capture-video-progress") rightColumn.Children.Insert(0, rightPane);
                else rightColumn.Children.Add(rightPane);
                return;
            }
        }

        var preferredId = id switch
        {
            "capture-video-progress" => "capture-video-preview",
            "capture-video-timeline" => "capture-video-preview",
            "capture-video-events" => "capture-video-timeline",
            "capture-video-review" => "capture-video-timeline",
            "capture-video-sessions" => "capture-video-review",
            "capture-video-session-status" => "capture-video-roi",
            "capture-video-dialogue-status" => "capture-video-session-status",
            "capture-video-roi" => "capture-video-source",
            _ => "capture-video-preview"
        };
        var reference = FindCaptureAnchorable(manager, preferredId);
        var pane = reference?.Parent as LayoutAnchorablePane;
        var group = pane?.Parent as LayoutPanel;
        if (pane is not null && group is not null && group.Orientation == Orientation.Vertical)
        {
            var newPane = new LayoutAnchorablePane { DockHeight = CapturePanelHeight(id) };
            newPane.Children.Add(anchorable);
            var index = group.Children.IndexOf(pane);
            var before = id is "capture-video-progress" or "capture-video-roi";
            group.Children.Insert(Math.Clamp(index + (before ? 0 : 1), 0, group.Children.Count), newPane);
            return;
        }

        var target = manager.Layout.Descendents().OfType<LayoutAnchorablePane>().FirstOrDefault();
        if (target is not null) target.Children.Add(anchorable);
        else if (manager.Layout.RootPanel is { } rootPanel)
        {
            var fallbackPane = new LayoutAnchorablePane();
            fallbackPane.Children.Add(anchorable);
            rootPanel.Children.Add(fallbackPane);
        }
    }

    private static GridLength CapturePanelHeight(string contentId) => contentId switch
    {
        "capture-video-progress" => new GridLength(0.6, GridUnitType.Star),
        "capture-video-preview" => new GridLength(1.8, GridUnitType.Star),
        "capture-video-timeline" => new GridLength(1.65, GridUnitType.Star),
        "capture-video-events" => new GridLength(2, GridUnitType.Star),
        "capture-video-review" => new GridLength(2.2, GridUnitType.Star),
        "capture-video-processing" => new GridLength(0.8, GridUnitType.Star),
        "capture-video-details" => new GridLength(1.5, GridUnitType.Star),
        "capture-video-source" => new GridLength(2, GridUnitType.Star),
        "capture-video-roi" => new GridLength(1, GridUnitType.Star),
        "capture-video-session-status" or "capture-video-dialogue-status" => new GridLength(0.65, GridUnitType.Star),
        "capture-video-sessions" => new GridLength(1, GridUnitType.Star),
        _ => new GridLength(1, GridUnitType.Star)
    };

    private void SaveCaptureDockLayouts()
    {
        if (!_captureDockLayoutsLoaded) return;
        CaptureCurrentCaptureCardSizes();
        SaveCaptureDockLayout(_videoLayoutSerializer, _videoLayoutPath);
        SaveCaptureDockLayout(_realCaptureLayoutSerializer, _realCaptureLayoutPath);
        SaveCaptureCardSizes();
    }

    private void SaveCaptureDockLayout(JsonLayoutSerializer serializer, string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(directory)) return;
            Directory.CreateDirectory(directory);
            var temporaryPath = path + ".tmp";
            File.WriteAllText(temporaryPath, SerializeCaptureLayoutPreservingCollapsedPanes(serializer));
            File.Move(temporaryPath, path, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Debug.WriteLine($"Capture layout save failed ({Path.GetFileName(path)}): {exception.Message}");
        }
    }

    private void CapturePanels_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.ContextMenu is not { } menu) return;
        menu.PlacementTarget = button;
        menu.IsOpen = true;
    }

    private void ShowCapturePanel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string contentId }) ShowCapturePanel(contentId);
    }

    public void ShowCapturePanel(string contentId)
    {
        var isRealCapturePanel = contentId.StartsWith("capture-real-", StringComparison.Ordinal);
        if (isRealCapturePanel && !_realCaptureSelected) _ = ShowRealCaptureAsync();
        else if (!isRealCapturePanel && _realCaptureSelected) ShowVideoCapture();
        var manager = isRealCapturePanel ? RealCapturePanel : VideoPanel;
        EnsureCapturePanelsAfterRestore(manager);
        var panel = FindCaptureAnchorable(manager, contentId);
        if (panel is null)
        {
            _captureReviewMessage.Text = $"O painel '{contentId}' não está disponível nesta versão.";
            return;
        }
        if (panel.Parent is LayoutAnchorablePane pane && _collapsedDockPanes.ContainsKey(pane))
            ExpandDockPane(pane, FindDockPaneControl(pane));
        panel.Show();
        panel.IsSelected = true;
        panel.IsActive = true;
    }

    private void ChooseFile_Click(object sender, RoutedEventArgs e)
    {
        SetVideoSourceMode(youtube: false);
        var picker = new OpenFileDialog
        {
            Title = "Escolher vídeo para captura",
            Filter = "Vídeos|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.m4v|Todos os arquivos|*.*",
            CheckFileExists = true
        };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
        {
            FilePathInput.Text = picker.FileName;
            LoadVideoFile(picker.FileName);
            VideoDurationText.Text = "Arquivo selecionado. Carregando duração do vídeo…";
            ClearError();
        }
    }

    private async void AddProjectVideo_Click(object sender, RoutedEventArgs e)
    {
        var sourceType = _youtubeSourceSelected ? "youtube" : "file";
        var sourceUri = _youtubeSourceSelected ? YoutubeUrlInput.Text.Trim() : FilePathInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(sourceUri))
        {
            SetError(_youtubeSourceSelected
                ? "Cole o link do YouTube que será adicionado ao projeto."
                : "Escolha ou informe o caminho do arquivo de vídeo que será adicionado ao projeto.");
            return;
        }
        if (_youtubeSourceSelected && sourceUri.Length < 12)
        {
            SetError("Cole o link completo do vídeo do YouTube.");
            return;
        }
        if (!TryReadNumber(BlockMinutesInput.Text, out var minutes) || minutes < 1 || minutes > 240)
        {
            SetError("Informe o tamanho dos blocos entre 1 e 240 minutos.");
            return;
        }
        var language = LanguageInput.Text.Trim();
        if (language.Length < 2 || language.Length > 16)
        {
            SetError("Informe um código de idioma como en, pt-BR ou es-MX.");
            return;
        }

        try
        {
            SetBusy(true, _youtubeSourceSelected
                ? "Adicionando e preparando a continuação do YouTube…"
                : "Adicionando vídeo local ao projeto…");
            var result = await _api.AddProjectVideoAsync(
                _project.ProjectId, sourceType, sourceUri, minutes * 60, language,
                _youtubeSourceSelected ? SelectedYoutubeCookiesBrowser() : "none");
            _selectedProjectVideoId = result.Video.ProjectVideoId;
            StartInput.Text = "0";
            if (sourceType == "youtube")
            {
                YoutubeSourceStatusText.Text = "Parte adicionada. O download está sendo preparado; os blocos e falas serão salvos nesta parte.";
                _previewSessionId = null;
                ResetVideoPreview("Aguardando o download do YouTube…");
            }
            else
            {
                VideoDurationText.Text = "Parte adicionada. Pronta para pré-visualizar ou iniciar a captura.";
                LoadVideoFile(sourceUri);
            }

            var sessionId = result.Session?.SessionId;
            await RefreshSessionsAsync(false, sessionId);
            if (sourceType == "file" && sessionId is null)
            {
                await RefreshProjectVideoOptionsAsync();
                var option = _projectVideoOptions.FirstOrDefault(item => item.ProjectVideoId == result.Video.ProjectVideoId);
                if (option is not null) await LoadProjectVideoWithoutSessionsAsync(option);
            }
            if (sourceType == "youtube") _pollTimer.Start();
            SetStatus($"Vídeo {result.Video.SequenceNumber} adicionado ao projeto como Vídeo {result.Video.SequenceNumber}.");
            ClearError();
        }
        catch (Exception exception)
        {
            SetError(exception.Message);
        }
        finally { SetBusy(false); }
    }

    private void FilePathInput_TextChanged(object sender, TextChangedEventArgs e) => UpdateSourceActionAvailability();

    private void BlockMinutesInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (NextBlockButton is null) return;
        NextBlockButton.Content = BuildNextBlockButtonLabel();
        UpdateSourceActionAvailability();
    }

    private string BuildNextBlockButtonLabel()
    {
        var label = "▶  Próximo bloco";
        if (TryReadNumber(BlockMinutesInput.Text, out var minutes) && minutes > 0 && minutes <= 240)
        {
            var duration = TimeSpan.FromSeconds(minutes * 60);
            label += $" · {(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
        }
        return label;
    }

    private void LocalSourceMode_Click(object sender, RoutedEventArgs e) => SetVideoSourceMode(youtube: false);

    private void YoutubeSourceMode_Click(object sender, RoutedEventArgs e) => SetVideoSourceMode(youtube: true);

    private void SetVideoSourceMode(bool youtube)
    {
        _youtubeSourceSelected = youtube;
        LocalSourcePanel.Visibility = youtube ? Visibility.Collapsed : Visibility.Visible;
        YoutubeSourcePanel.Visibility = youtube ? Visibility.Visible : Visibility.Collapsed;
        if (youtube)
        {
            YoutubeSourceModeButton.Style = (Style)FindResource("PrimaryButton");
            LocalSourceModeButton.ClearValue(StyleProperty);
            StartCaptureButton.Content = "▶  Iniciar análise do YouTube";
            if (_selectedSession is { SourceType: "youtube" })
                UpdateYoutubeStatus(_selectedSession);
        }
        else
        {
            LocalSourceModeButton.Style = (Style)FindResource("PrimaryButton");
            YoutubeSourceModeButton.ClearValue(StyleProperty);
            StartCaptureButton.Content = "▶  Iniciar bloco";
        }
        UpdateSourceActionAvailability();
    }

    private string SelectedYoutubeCookiesBrowser() =>
        YoutubeCookiesBrowserComboBox?.SelectedValue as string ?? "none";

    private void OpenYoutubeFirefox_Click(object sender, RoutedEventArgs e)
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Mozilla Firefox", "firefox.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Mozilla Firefox", "firefox.exe")
        };
        var firefox = candidates.FirstOrDefault(File.Exists);
        if (firefox is null)
        {
            SetError("Firefox não foi encontrado. Instale-o ou escolha outro navegador para o login do YouTube.");
            return;
        }
        try
        {
            YoutubeCookiesBrowserComboBox.SelectedValue = "firefox";
            Process.Start(new ProcessStartInfo(firefox, "https://www.youtube.com/")
            {
                UseShellExecute = true
            });
            YoutubeAuthStatusText.Visibility = Visibility.Visible;
            YoutubeAuthStatusText.Text =
                "Entre no YouTube no Firefox. Depois volte aqui e clique em Verificar acesso.";
            ClearError();
        }
        catch (Exception exception) { SetError($"Não foi possível abrir o Firefox: {exception.Message}"); }
    }

    private async void CheckYoutubeAuth_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            CheckYoutubeAuthButton.IsEnabled = false;
            YoutubeAuthStatusText.Visibility = Visibility.Visible;
            YoutubeAuthStatusText.Text = "Verificando a sessão do navegador…";
            var browser = SelectedYoutubeCookiesBrowser();
            var result = await _api.GetJsonAsync(
                $"api/youtube/auth-status?browser={Uri.EscapeDataString(browser)}");
            YoutubeAuthStatusText.Text = ReadString(result, "message");
            if (result.TryGetProperty("ready", out var ready) && ready.GetBoolean())
            {
                if (_selectedSession is { SourceType: "youtube", State: "failed" })
                    YoutubeAuthStatusText.Text += " Clique em Preparar vídeo do YouTube para retomar o bloco salvo.";
                ClearError();
            }
        }
        catch (Exception exception)
        {
            YoutubeAuthStatusText.Text = $"Não foi possível verificar o acesso: {exception.Message}";
            SetError(YoutubeAuthStatusText.Text);
        }
        finally { CheckYoutubeAuthButton.IsEnabled = true; }
    }

    private async void PrepareYoutube_Click(object sender, RoutedEventArgs e)
    {
        var url = YoutubeUrlInput.Text.Trim();
        if (url.Length < 12)
        {
            SetError("Cole o link completo do vídeo do YouTube.");
            return;
        }
        if (!TryReadNumber(StartInput.Text, out var start) || start < 0 ||
            !TryReadNumber(BlockMinutesInput.Text, out var minutes) || minutes <= 0 || minutes > 240)
        {
            SetError("Informe início válido e tamanho de bloco entre 0 e 240 minutos.");
            return;
        }
        var language = LanguageInput.Text.Trim();
        if (language.Length < 2 || language.Length > 16)
        {
            SetError("Informe um código de idioma como en, pt-BR ou es-MX.");
            return;
        }

        try
        {
            SetVideoSourceMode(youtube: true);
            SetBusy(true, "Preparando o vídeo do YouTube na biblioteca local…");
            YoutubeSourceStatusText.Text = "Download iniciado. A sessão ficará visível na lista enquanto o vídeo é preparado.";
            _previewSessionId = null;
            ResetVideoPreview("Aguardando o download do YouTube…");
            var response = await _api.PrepareYoutubeAsync(url, start, minutes * 60, language,
                cookiesFromBrowser: SelectedYoutubeCookiesBrowser());
            var sessionId = response.TryGetProperty("session_id", out var idValue) ? idValue.GetString() : null;
            if (string.IsNullOrWhiteSpace(sessionId))
                throw new InvalidOperationException("A API não retornou o identificador da sessão do YouTube.");
            await RefreshSessionsAsync(false, sessionId);
            _pollTimer.Start();
            ClearError();
        }
        catch (Exception exception)
        {
            SetError(exception.Message);
            YoutubeSourceStatusText.Text = "Não foi possível preparar este vídeo.";
        }
        finally { SetBusy(false); }
    }

    private async void StopYoutube_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSession is not { SourceType: "youtube" } session) return;
        var answer = MessageBox.Show(Window.GetWindow(this),
            "Encerrar esta sessão do YouTube? O download e os diálogos já salvos serão preservados, mas o bloco pode ficar incompleto.",
            "Encerrar sessão", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        try
        {
            SetBusy(true, "Encerrando a sessão do YouTube…");
            await _api.PostEmptyAsync($"api/youtube/{Uri.EscapeDataString(session.SessionId)}/stop");
            await RefreshSessionsAsync(false, session.SessionId);
            SetStatus("Sessão encerrada. O vídeo baixado e os diálogos já salvos foram preservados.");
            ClearError();
            _pollTimer.Start();
        }
        catch (Exception exception) { SetError(exception.Message); }
        finally { SetBusy(false); }
    }

    private void LoadVideoFile(string path)
    {
        if (string.Equals(_loadedVideoPath, path, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            _proxyBuildCancellation?.Cancel();
            _proxyBuildSessionId = null;
            _browserActive = false;
            _browserSessionId = null;
            _browserVideoPath = null;
            _browserPendingPlay = false;
            _browserUsingProxy = false;
            _browserProxyPath = null;
            BrowserVideoPlayer.Visibility = Visibility.Collapsed;
            RoiCanvas.IsHitTestVisible = true;
            BrowserCommand("pause()");
            _ffmpegPreview.Stop();
            CancelStillPreviewRequest();
            VideoPlayer.Stop();
            _mediaOpened = false;
            _mediaFailed = false;
            _isPlaying = false;
            _previewDuration = 0;
            _naturalWidth = _naturalHeight = 0;
            _loadedVideoPath = path;
            PlayerTimeline.Minimum = 0;
            PlayerTimeline.Value = 0;
            PlayerTimeline.Maximum = 1;
            PlayerTimeText.Text = "00:00 / 00:00";
            VideoDurationText.Text = "Carregando duração do vídeo…";
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewPlaceholder.Visibility = Visibility.Visible;
            PreviewMetaText.Text = "Abrindo vídeo…";
            VideoPlayer.Source = new Uri(path, UriKind.Absolute);
            VideoPlayer.Visibility = Visibility.Visible;
            PlayPauseButton.IsEnabled = false;
            PlayerTimeline.IsEnabled = false;
            PlaybackSpeed.IsEnabled = true;
            PlayerModeText.Text = "Reprodução sincronizada do arquivo · a extração respeita início, duração e ROI informados";
            _playerTimer.Stop();
        }
        catch (Exception exception)
        {
            _loadedVideoPath = null;
            SetError($"Não foi possível abrir o vídeo no player nativo: {exception.Message}");
        }
    }

    // Edge decodes the local video or a lightweight cached viewing copy. WPF only receives
    // the playback clock; capture, OCR and project files continue to use the original source.
    private const string BrowserPlayerHtml = """
        <!doctype html><html><head><meta charset="utf-8"><style>
        html,body{margin:0;width:100%;height:100%;background:#070d16;overflow:hidden}
        body{position:relative;font-family:Segoe UI,Arial,sans-serif}
        video{display:block;width:100%;height:100%;object-fit:contain;pointer-events:none}
        #rois{position:absolute;inset:0;z-index:2;touch-action:none}
        .roi-box{position:absolute;box-sizing:border-box;cursor:move}
        .roi-label{position:absolute;top:auto;bottom:calc(100% + 3px);left:0;background:#d50a1421;border:1px solid #304763;
          border-radius:3px;padding:2px 4px;font-size:9px;font-weight:600;white-space:nowrap;pointer-events:none}
        .roi-handle{position:absolute;width:11px;height:11px;box-sizing:border-box;border:1px solid white;
          pointer-events:auto;background:currentColor}
        .roi-handle.move{left:-6px;top:-6px;cursor:move}
        .roi-handle.resize{right:-6px;bottom:-6px;cursor:nwse-resize}
        #caption{position:absolute;z-index:3;bottom:36px;left:50%;transform:translateX(-50%);
          max-width:min(820px,80%);box-sizing:border-box;padding:9px 16px;text-align:center;
          color:#fff;background:#e60a1421;border:1px solid #704b6685;border-radius:8px;
          font-size:16px;font-weight:600;pointer-events:none;display:none}
        #caption-speaker{color:#70d8c5;font-size:10px;font-weight:bold;margin-bottom:3px}
        #meta{position:absolute;z-index:3;bottom:0;left:0;padding:6px 10px;background:#cc0b1421;
          border-radius:0 8px 0 0;color:#d6e2f0;font-size:10px;pointer-events:none}
        </style></head><body><video id="player" muted playsinline preload="auto"></video>
        <div id="rois"></div><div id="caption"><div id="caption-speaker"></div><div id="caption-text"></div></div>
        <div id="meta"></div><script>
        const video=document.getElementById('player');
        const layer=document.getElementById('rois');
        let regions=[],selectedId=null,markSpeaker=false,drag=null,fillVideo=false;
        const viewport=()=>{
          const w=layer.clientWidth,h=layer.clientHeight,vw=video.videoWidth||w,vh=video.videoHeight||h;
          const scale=fillVideo?Math.max(w/vw,h/vh):Math.min(w/vw,h/vh);
          return{x:(w-vw*scale)/2,y:(h-vh*scale)/2,w:vw*scale,h:vh*scale};
        };
        const toPixels=(box,v)=>({x:v.x+v.w*box.x/100,y:v.y+v.h*box.y/100,
          w:v.w*box.width/100,h:v.h*box.height/100});
        const fromPixels=(box,v)=>({x:Math.max(0,(box.x-v.x)/v.w*100),
          y:Math.max(0,(box.y-v.y)/v.h*100),width:Math.max(.1,box.w/v.w*100),
          height:Math.max(.1,box.h/v.h*100)});
        function addBox(region,box,speaker,v){
          if(!box)return;
          const p=toPixels(box,v),node=document.createElement('div');
          node.className='roi-box';node.dataset.id=region.id;node.dataset.speaker=speaker?'1':'0';
          node.style.left=p.x+'px';node.style.top=p.y+'px';node.style.width=p.w+'px';node.style.height=p.h+'px';
          node.style.border=speaker?'1.5px dashed #f4c66a':(selectedId===region.id?'2.2px':'1.5px')+' solid '+region.color;
          node.style.background=speaker?'#f4c66a24':region.color+'2b';
          const label=document.createElement('span');label.className='roi-label'+(speaker?' speaker-label':'');
          label.textContent=speaker?'PERSONAGEM':region.name;label.style.color=speaker?'#f4c66a':region.color;
          if(p.y<18){label.style.top='calc(100% + 3px)';label.style.bottom='auto'}
          node.appendChild(label);
          if(selectedId===region.id&&!region.locked){
            for(const kind of ['move','resize']){
              const handle=document.createElement('span');handle.className='roi-handle '+kind;
              handle.dataset.handle=kind;handle.style.color=speaker?'#f4c66a':region.color;
              node.appendChild(handle);
            }
          }
          layer.appendChild(node);
        }
        function renderRois(){
          layer.replaceChildren();const v=viewport();
          for(const region of regions){if(!region.visible)continue;
            addBox(region,region.dialogue,false,v);
            if(region.speakerEnabled||drag&&drag.id===region.id&&drag.speaker)
              addBox(region,region.speaker,true,v);
          }
        }
        const point=(event)=>{const r=layer.getBoundingClientRect();return{x:event.clientX-r.left,y:event.clientY-r.top}};
        layer.addEventListener('pointerdown',event=>{
          const hit=event.target.closest('.roi-box');
          const chosen=markSpeaker?regions.find(r=>r.id===selectedId):
            hit?regions.find(r=>r.id===hit.dataset.id):regions.find(r=>r.id===selectedId);
          if(!chosen||chosen.locked||!chosen.visible||!chosen.enabled)return;
          const speaker=markSpeaker||!!hit&&hit.dataset.speaker==='1'&&!event.altKey;
          const mode=markSpeaker||!hit?'draw':event.target.dataset.handle==='resize'?'resize':'move';
          const v=viewport(),p=point(event),box=speaker?chosen.speaker:chosen.dialogue;
          const original=toPixels(box||{x:0,y:0,width:1,height:1},v);
          selectedId=chosen.id;
          drag={id:chosen.id,speaker,mode,original,start:p,current:original,moved:false};
          layer.setPointerCapture(event.pointerId);renderRois();
          window.chrome.webview.postMessage({kind:'roiSelected',id:chosen.id});event.preventDefault();
        });
        layer.addEventListener('pointermove',event=>{
          if(!drag)return;const v=viewport(),p=point(event),o=drag.original;
          if(Math.abs(p.x-drag.start.x)+Math.abs(p.y-drag.start.y)>2)drag.moved=true;
          let next;
          if(drag.mode==='move')next={x:Math.max(v.x,Math.min(v.x+v.w-o.w,o.x+p.x-drag.start.x)),
            y:Math.max(v.y,Math.min(v.y+v.h-o.h,o.y+p.y-drag.start.y)),w:o.w,h:o.h};
          else if(drag.mode==='resize')next={x:o.x,y:o.y,w:Math.max(8,Math.min(v.x+v.w,p.x)-o.x),
            h:Math.max(8,Math.min(v.y+v.h,p.y)-o.y)};
          else next={x:Math.min(drag.start.x,p.x),y:Math.min(drag.start.y,p.y),
            w:Math.abs(p.x-drag.start.x),h:Math.abs(p.y-drag.start.y)};
          drag.current=next;
          const region=regions.find(r=>r.id===drag.id);if(region){
            const normalized=fromPixels(next,v);
            if(drag.speaker)region.speaker=normalized;else region.dialogue=normalized;
            renderRois();
          }
        });
        layer.addEventListener('pointerup',event=>{
          if(!drag)return;const finished=drag;drag=null;layer.releasePointerCapture(event.pointerId);
          if(finished.moved&&finished.current.w>=8&&finished.current.h>=8)
            window.chrome.webview.postMessage({kind:'roiChanged',id:finished.id,
              speaker:finished.speaker,box:fromPixels(finished.current,viewport())});
          renderRois();
        });
        new ResizeObserver(renderRois).observe(layer);
        const send=(kind)=>window.chrome.webview.postMessage({kind,time:(video.currentTime||0)+(window.sourceOffset||0),
          duration:Number.isFinite(video.duration)?video.duration:0,width:video.videoWidth,
          height:video.videoHeight,src:video.currentSrc||video.src});
        video.addEventListener('loadedmetadata',()=>{
          if(Number.isFinite(window.pendingStart)) video.currentTime=Math.min(
            Math.max(0,window.pendingStart-(window.sourceOffset||0)),Math.max(0,video.duration-.05));
          send('ready');
        });
        for(const kind of ['playing','pause','ended','error','seeked'])
          video.addEventListener(kind,()=>send(kind));
        setInterval(()=>{if(!video.paused)send('tick')},100);
        let lastAdvance=performance.now(),lastTime=0;
        setInterval(()=>{
          if(video.paused||video.ended){lastTime=video.currentTime;lastAdvance=performance.now();return}
          if(video.currentTime>lastTime+.01){lastTime=video.currentTime;lastAdvance=performance.now();return}
          if(video.readyState>=2 && performance.now()-lastAdvance>2500 &&
             video.currentTime<video.duration-1){
            video.currentTime=Math.min(video.duration-.25,video.currentTime+.25);
            video.play().catch(()=>send('error'));
            lastAdvance=performance.now();
          }
        },500);
        window.dubSyncPlayer={
          load:(url,start,offset)=>{video.pause();window.pendingStart=start;window.sourceOffset=offset||0;video.src=url;video.load()},
          play:()=>video.play().catch(()=>send('error')),
          pause:()=>video.pause(),
          seek:(time)=>{video.currentTime=Math.max(0,time-(window.sourceOffset||0))},
          rate:(value)=>{video.playbackRate=value},
          fill:(value)=>{fillVideo=value;video.style.objectFit=value?'cover':'contain';renderRois()},
          setRois:(items,selected,mark)=>{regions=items;selectedId=selected;markSpeaker=mark;renderRois()},
          setCaption:(speaker,text)=>{
            const panel=document.getElementById('caption');
            document.getElementById('caption-speaker').textContent=speaker||'';
            document.getElementById('caption-speaker').style.display=speaker?'block':'none';
            document.getElementById('caption-text').textContent=text||'';
            panel.style.display=text?'block':'none';
          },
          setMeta:(text)=>{document.getElementById('meta').textContent=text||''}
        };
        </script></body></html>
        """;

    private async Task InitializeBrowserPlayerAsync()
    {
        if (_browserInitializing || _browserDocumentReady || _browserUnavailable) return;
        _browserInitializing = true;
        try
        {
            await BrowserVideoPlayer.EnsureCoreWebView2Async();
            var browser = BrowserVideoPlayer.CoreWebView2;
            browser.Settings.AreDefaultContextMenusEnabled = false;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.IsStatusBarEnabled = false;
            browser.Settings.IsZoomControlEnabled = false;
            browser.WebMessageReceived += BrowserPlayer_MessageReceived;
            browser.NavigationCompleted += (_, args) =>
            {
                if (!args.IsSuccess) { BrowserPlayerFailed("A prévia do navegador não iniciou."); return; }
                _browserDocumentReady = true;
                if (_browserActive && _selectedSession is { } session)
                    LoadBrowserSession(session, _browserTime);
            };
            var playerFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DubSync", "Desktop");
            Directory.CreateDirectory(playerFolder);
            var playerPage = Path.Combine(playerFolder, "video-player.html");
            File.WriteAllText(playerPage, BrowserPlayerHtml);
            browser.Navigate(new Uri(playerPage).AbsoluteUri);
            _browserLastMeta = null;
            _browserLastCaption = null;
        }
        catch (Exception exception)
        {
            BrowserPlayerFailed($"A prévia rápida está indisponível: {exception.Message}");
        }
        finally { _browserInitializing = false; }
    }

    private void ActivateBrowserSession(CaptureSession session, string path, double start)
    {
        if (_browserUnavailable) return;
        var alreadyLoaded = _browserActive && _browserDocumentReady &&
            string.Equals(_browserSessionId, session.SessionId, StringComparison.Ordinal) &&
            string.Equals(_browserVideoPath, path, StringComparison.OrdinalIgnoreCase);
        _browserActive = true;
        _browserTime = start;
        _browserSessionId = session.SessionId;
        _browserVideoPath = path;
        if (!alreadyLoaded)
        {
            _browserUsingLocalSource = true;
            _browserHttpRetry = false;
            _browserUsingProxy = false;
            _browserProxyPath = null;
        }
        _browserPendingPlay = false;
        _ffmpegPreview.Stop();
        VideoPlayer.Pause();
        VideoPlayer.Visibility = Visibility.Collapsed;
        BrowserVideoPlayer.Visibility = Visibility.Visible;
        RoiCanvas.IsHitTestVisible = false;
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
        PlayPauseButton.IsEnabled = true;
        PlayerTimeline.IsEnabled = true;
        PlayerModeText.Text = "Prévia fluida por Edge · velocidade e diálogos sincronizados ao tempo do vídeo.";
        if (alreadyLoaded) SeekBrowser(start);
        else if (_browserDocumentReady) LoadBrowserSession(session, start);
        else _ = InitializeBrowserPlayerAsync();
        _ = PrepareBrowserProxyAsync(session, path);
    }

    private void LoadBrowserSession(CaptureSession session, double start)
    {
        if (!_browserDocumentReady || !_browserActive) return;
        var url = _browserUsingProxy && _browserProxyPath is { } proxyPath
            ? new Uri(proxyPath).AbsoluteUri
            : _browserUsingLocalSource && _browserVideoPath is { } path
            ? new Uri(path).AbsoluteUri
            : new Uri(_api.BaseAddress,
                $"api/sessions/{Uri.EscapeDataString(session.SessionId)}/video?project_id={Uri.EscapeDataString(_project.ProjectId)}").AbsoluteUri;
        var offset = _browserUsingProxy ? _browserProxyStart : 0;
        BrowserCommand($"load({JsonSerializer.Serialize(url)},{start.ToString(System.Globalization.CultureInfo.InvariantCulture)},{offset.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
        BrowserCommand($"rate({SelectedPlaybackSpeed().ToString(System.Globalization.CultureInfo.InvariantCulture)})");
        BrowserCommand($"fill({_previewFill.ToString().ToLowerInvariant()})");
    }

    private async Task PrepareBrowserProxyAsync(CaptureSession session, string sourcePath)
    {
        if (FfmpegPreviewPlayer.FindExecutable() is null || session.RequestedDuration < 1) return;
        var cachePath = BrowserPreviewProxy.CachePath(sourcePath, session.SourceStart, session.RequestedDuration);
        if (BrowserPreviewProxy.IsReady(cachePath))
        {
            UseBrowserProxy(session, cachePath);
            return;
        }
        if (_proxyBuildSessionId == session.SessionId && _proxyBuildCancellation?.IsCancellationRequested == false) return;
        PlayerModeText.Text = "Reprodução imediata do original · preparando prévia leve para velocidades altas.";
        _proxyBuildCancellation?.Cancel();
        _proxyBuildCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _proxyBuildCancellation = cancellation;
        _proxyBuildSessionId = session.SessionId;
        var built = await BrowserPreviewProxy.BuildAsync(sourcePath, session.SourceStart,
            session.RequestedDuration, cachePath, cancellation.Token);
        if (built && !cancellation.IsCancellationRequested && _browserActive &&
            _browserSessionId == session.SessionId)
            UseBrowserProxy(session, cachePath);
        else if (!built && !cancellation.IsCancellationRequested && _browserActive &&
                 _browserSessionId == session.SessionId)
            PlayerModeText.Text = "Vídeo original em reprodução · prévia leve indisponível neste arquivo.";
    }

    private void UseBrowserProxy(CaptureSession session, string cachePath)
    {
        if (!_browserActive || _browserSessionId != session.SessionId) return;
        _browserProxyPath = cachePath;
        _browserProxyStart = session.SourceStart;
        if (_browserUsingProxy) return;
        if (SelectedPlaybackSpeed() < 2 || _browserTime < session.SourceStart ||
            _browserTime >= session.SourceStart + session.RequestedDuration - 0.05)
        {
            PlayerModeText.Text = "Vídeo original em reprodução · prévia leve pronta para 2× ou mais.";
            return;
        }
        _browserUsingProxy = true;
        _browserPendingPlay = _isPlaying;
        BrowserCommand("pause()");
        LoadBrowserSession(session, _browserTime);
        PlayerModeText.Text = "Prévia otimizada em cache · vídeo original preservado para a captura e o OCR.";
    }

    private void UseOriginalBrowserSource(CaptureSession session)
    {
        if (!_browserActive || !_browserUsingProxy) return;
        _browserUsingProxy = false;
        _browserUsingLocalSource = true;
        _browserPendingPlay = _isPlaying;
        BrowserCommand("pause()");
        LoadBrowserSession(session, _browserTime);
        PlayerModeText.Text = "Vídeo original em reprodução · prévia leve pronta para 2× ou mais.";
    }

    private void SeekBrowser(double sourceTime)
    {
        var target = ClampPlayerTimelineValue(sourceTime);
        _browserTime = target;
        if (_selectedSession is { } session && _browserProxyPath is { } cachePath)
        {
            var insideProxy = target >= _browserProxyStart &&
                target < _browserProxyStart + session.RequestedDuration - 0.05;
            if (_browserUsingProxy && !insideProxy)
            {
                UseOriginalBrowserSource(session);
                return;
            }
            if (!_browserUsingProxy && insideProxy && SelectedPlaybackSpeed() >= 2)
            {
                UseBrowserProxy(session, cachePath);
                return;
            }
        }
        BrowserCommand($"seek({target.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
    }

    private void MirrorBrowserRois()
    {
        if (!_browserActive || !_browserDocumentReady) return;
        var regions = _roiRegions.Select(region => new
        {
            id = region.RoiId,
            name = region.Name,
            color = region.Color,
            enabled = region.Enabled,
            visible = region.Visible,
            locked = region.Locked,
            dialogue = new { x = region.X, y = region.Y, width = region.Width, height = region.Height },
            speakerEnabled = region.SpeakerEnabled,
            speaker = new { x = region.SpeakerRegion.X, y = region.SpeakerRegion.Y,
                width = region.SpeakerRegion.Width, height = region.SpeakerRegion.Height }
        });
        BrowserCommand($"setRois({JsonSerializer.Serialize(regions)},{JsonSerializer.Serialize(_selectedRoiId)},{JsonSerializer.Serialize(_markingSpeakerRegion)})");
    }

    private void MirrorBrowserMeta()
    {
        if (!_browserActive || !_browserDocumentReady || _browserLastMeta == PreviewMetaText.Text) return;
        _browserLastMeta = PreviewMetaText.Text;
        BrowserCommand($"setMeta({JsonSerializer.Serialize(_browserLastMeta)})");
    }

    private void MirrorBrowserCaption(string? speaker, string? text)
    {
        if (!_browserActive || !_browserDocumentReady) return;
        var key = $"{speaker}\u001f{text}";
        if (_browserLastCaption == key) return;
        _browserLastCaption = key;
        BrowserCommand($"setCaption({JsonSerializer.Serialize(speaker ?? string.Empty)},{JsonSerializer.Serialize(text ?? string.Empty)})");
    }

    private void ApplyBrowserRoiMessage(string kind, JsonElement message)
    {
        if (!message.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String) return;
        var region = _roiRegions.FirstOrDefault(item => item.RoiId == idValue.GetString());
        if (region is null || !region.Visible || !region.Enabled || region.Locked) return;
        _selectedRoiId = region.RoiId;
        if (kind == "roiSelected") { UpdateRoiOverlay(); return; }
        if (!message.TryGetProperty("box", out var bounds) || bounds.ValueKind != JsonValueKind.Object ||
            !bounds.TryGetProperty("x", out var xValue) || !xValue.TryGetDouble(out var x) ||
            !bounds.TryGetProperty("y", out var yValue) || !yValue.TryGetDouble(out var y) ||
            !bounds.TryGetProperty("width", out var widthValue) || !widthValue.TryGetDouble(out var width) ||
            !bounds.TryGetProperty("height", out var heightValue) || !heightValue.TryGetDouble(out var height) ||
            !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(width) || !double.IsFinite(height)) return;
        x = Math.Clamp(x, 0, 99.9); y = Math.Clamp(y, 0, 99.9);
        var updated = new CaptureRoiBox { X = x, Y = y,
            Width = Math.Clamp(width, 0.1, 100 - x), Height = Math.Clamp(height, 0.1, 100 - y) };
        if (message.TryGetProperty("speaker", out var speakerValue) && speakerValue.ValueKind == JsonValueKind.True)
        {
            region.SpeakerRegion = updated;
            region.SpeakerEnabled = true;
            _markingSpeakerRegion = false;
        }
        else
        {
            region.X = updated.X; region.Y = updated.Y;
            region.Width = updated.Width; region.Height = updated.Height;
        }
        SaveRoiConfiguration();
        UpdateRoiOverlay();
    }

    private async void BrowserCommand(string command)
    {
        if (!_browserDocumentReady || BrowserVideoPlayer.CoreWebView2 is null) return;
        try { await BrowserVideoPlayer.CoreWebView2.ExecuteScriptAsync($"window.dubSyncPlayer.{command}"); }
        catch { /* The original WPF/FFmpeg playback path remains available. */ }
    }

    private void BrowserPlayer_MessageReceived(object? sender, Microsoft.Web.WebView2.Core.CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!_browserActive) return;
        try
        {
            using var message = JsonDocument.Parse(e.WebMessageAsJson);
            var root = message.RootElement;
            var kind = root.GetProperty("kind").GetString();
            if (kind is "roiSelected" or "roiChanged")
            {
                ApplyBrowserRoiMessage(kind, root);
                return;
            }
            if (kind == "error")
            {
                if (_browserUsingProxy && _selectedSession is { } proxySession)
                {
                    _browserUsingProxy = false;
                    _browserProxyPath = null;
                    _browserUsingLocalSource = true;
                    _browserPendingPlay = _isPlaying;
                    LoadBrowserSession(proxySession, _browserTime);
                }
                else if (_browserUsingLocalSource && !_browserHttpRetry && _selectedSession is { } session)
                {
                    _browserUsingLocalSource = false;
                    _browserHttpRetry = true;
                    LoadBrowserSession(session, _browserTime);
                }
                else BrowserPlayerFailed("O navegador não conseguiu decodificar este vídeo; use a prévia alternativa.");
                return;
            }
            if (root.TryGetProperty("time", out var time) && time.TryGetDouble(out var current))
                _browserTime = current;
            if (kind == "ended" && _browserUsingProxy && _selectedSession is { } endingSession)
            {
                if (TryGetSelectedBlockRange(out _, out var blockEnd) &&
                    blockEnd <= _browserProxyStart + endingSession.RequestedDuration + 0.1)
                {
                    _browserTime = blockEnd;
                    _isPlaying = false;
                    PlayerTimeline.Value = ClampPlayerTimelineValue(blockEnd);
                    UpdatePlayerTimeLabel(blockEnd);
                    PlayPauseButton.Content = "▶";
                    PlayPauseButton.ToolTip = "Reproduzir vídeo";
                    UpdatePlaybackCaption(blockEnd);
                }
                else
                {
                    _browserTime = Math.Min(_previewDuration, _browserProxyStart + endingSession.RequestedDuration + 0.05);
                    UseOriginalBrowserSource(endingSession);
                }
                return;
            }
            if (kind == "ready")
            {
                if (!_browserUsingProxy && root.TryGetProperty("duration", out var duration) && duration.TryGetDouble(out var length) && length > 0)
                {
                    _previewDuration = length;
                    UpdatePlayerTimelineScope();
                }
                if (root.TryGetProperty("width", out var width) && width.TryGetDouble(out var w)) _naturalWidth = w;
                if (root.TryGetProperty("height", out var height) && height.TryGetDouble(out var h)) _naturalHeight = h;
                UpdateRoiOverlay();
                if (_browserPendingPlay) { _browserPendingPlay = false; BrowserCommand("play()"); }
            }
            if (kind is "tick" or "seeked" or "ready" or "playing")
            {
                if (TryGetSelectedBlockRange(out _, out var blockEnd) && _isPlaying && _browserTime >= blockEnd - 0.025)
                {
                    _browserTime = blockEnd;
                    BrowserCommand("pause()");
                    BrowserCommand($"seek({blockEnd.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
                    _isPlaying = false;
                    PlayPauseButton.Content = "▶";
                    PlayPauseButton.ToolTip = "Reproduzir vídeo";
                }
                if (!_isSeeking) PlayerTimeline.Value = ClampPlayerTimelineValue(_browserTime);
                UpdatePlayerTimeLabel(_browserTime);
                PreviewMetaText.Text = $"{Path.GetFileName(_loadedVideoPath)} · reprodução em {FormatTime(_browserTime)}";
                MirrorBrowserMeta();
                UpdatePlaybackCaption(_browserTime);
            }
            if (kind is "playing" or "pause" or "ended")
            {
                _isPlaying = kind == "playing";
                PlayPauseButton.Content = _isPlaying ? "Ⅱ" : "▶";
                PlayPauseButton.ToolTip = _isPlaying ? "Pausar vídeo" : "Reproduzir vídeo";
            }
        }
        catch (JsonException) { }
    }

    private void BrowserPlayerFailed(string reason)
    {
        _browserUnavailable = true;
        _browserActive = false;
        _browserPendingPlay = false;
        BrowserVideoPlayer.Visibility = Visibility.Collapsed;
        RoiCanvas.IsHitTestVisible = true;
        PreviewImage.Visibility = PreviewImage.Source is null ? Visibility.Collapsed : Visibility.Visible;
        PreviewPlaceholder.Visibility = PreviewImage.Source is null ? Visibility.Visible : Visibility.Collapsed;
        PlayPauseButton.IsEnabled = _mediaOpened || FfmpegPreviewPlayer.FindExecutable() is not null;
        PlayerModeText.Text = reason;
    }

    private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (_browserActive) return;
        _mediaOpened = true;
        _mediaFailed = false;
        _naturalWidth = VideoPlayer.NaturalVideoWidth;
        _naturalHeight = VideoPlayer.NaturalVideoHeight;
        var nativeDuration = VideoPlayer.NaturalDuration.HasTimeSpan
            ? VideoPlayer.NaturalDuration.TimeSpan.TotalSeconds : 0;
        if (nativeDuration > 0) _previewDuration = nativeDuration;
        var duration = _previewDuration;
        if (duration > 0)
        {
            UpdatePlayerTimelineScope();
        }
        PlayerTimeline.IsEnabled = duration > 0;
        PlayPauseButton.IsEnabled = true;
        PlaybackSpeed.IsEnabled = true;
        PlayerModeText.Text = "Reprodução sincronizada do arquivo · a extração respeita início, duração e ROI informados";
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
        VideoPlayer.Visibility = Visibility.Visible;
        var start = _selectedSession is { } session && IsSessionVideoLoaded(session)
            ? session.SourceStart
            : TryReadNumber(StartInput.Text, out var selectedStart) ? selectedStart : 0;
        VideoPlayer.Position = TimeSpan.FromSeconds(ClampPlayerTimelineValue(start));
        PlayerTimeline.Value = ClampPlayerTimelineValue(VideoPlayer.Position.TotalSeconds);
        UpdatePlayerTimeLabel(PlayerTimeline.Value);
        ApplyPlaybackSpeed();
        UpdatePlayerPosition();
        UpdateRoiOverlay();
        _playerTimer.Start();
        ClearError();
    }

    private void VideoPlayer_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (_browserActive) { _mediaOpened = false; _mediaFailed = true; return; }
        _mediaOpened = false;
        _mediaFailed = true;
        _isPlaying = false;
        _playerTimer.Stop();
        var ffmpegAvailable = FfmpegPreviewPlayer.FindExecutable() is not null;
        PlayPauseButton.IsEnabled = ffmpegAvailable;
        PlaybackSpeed.IsEnabled = ffmpegAvailable;
        PlayerTimeline.IsEnabled = _previewDuration > 0;
        VideoPlayer.Visibility = Visibility.Collapsed;
        PreviewImage.Visibility = PreviewImage.Source is null ? Visibility.Collapsed : Visibility.Visible;
        PreviewPlaceholder.Visibility = PreviewImage.Source is null ? Visibility.Visible : Visibility.Collapsed;
        PlayerModeText.Text = ffmpegAvailable
            ? "Prévia contínua por FFmpeg · tempos da timeline e das falas permanecem sincronizados ao vídeo."
            : "FFmpeg não encontrado; use a linha do tempo para consultar quadros estáticos.";
        SetStatus(ffmpegAvailable ? "Codec reproduzido pelo FFmpeg; a captura permanece independente da prévia."
            : "Reprodução indisponível; a prévia por quadros continua disponível.");
        if (PreviewImage.Source is null && _stillPreviewCancellation is null &&
            !string.IsNullOrWhiteSpace(_loadedVideoPath))
        {
            var start = TryReadNumber(StartInput.Text, out var selectedStart) ? selectedStart : 0;
            _ = PreviewStillFrameAtAsync(start);
        }
        if (_loadedVideoPath is { } path) _ = ProbeFallbackVideoAsync(path);
    }

    private async Task ProbeFallbackVideoAsync(string path)
    {
        var metadata = await FfmpegPreviewPlayer.ProbeAsync(path);
        if (metadata is not { } video || !string.Equals(_loadedVideoPath, path, StringComparison.OrdinalIgnoreCase)) return;
        _previewDuration = video.Duration;
        _naturalWidth = video.Width;
        _naturalHeight = video.Height;
        UpdatePlayerTimelineScope();
        PlayerTimeline.IsEnabled = true;
        if (!_isPlaying && _previewSessionId is null && _selectedSession is { } selected &&
            string.Equals(GetSessionVideoPath(selected), path, StringComparison.OrdinalIgnoreCase))
            PlayerTimeline.Value = ClampPlayerTimelineValue(selected.SourceStart);
        UpdatePlayerTimeLabel(PlayerTimeline.Value);
        UpdateRoiOverlay();
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (!_isPlaying && TryGetSelectedBlockRange(out var blockStart, out var blockEnd) &&
            PlayerTimeline.Value >= blockEnd - 0.025)
            SeekCapturePreview(blockStart);

        if (_browserActive)
        {
            if (_isPlaying)
            {
                BrowserCommand("pause()");
                _isPlaying = false;
                PlayPauseButton.Content = "▶";
            }
            else
            {
                _browserPendingPlay = !_browserDocumentReady;
                BrowserCommand("play()");
                _isPlaying = true;
                PlayPauseButton.Content = "Ⅱ";
            }
            return;
        }
        if (_mediaFailed)
        {
            if (_isPlaying) StopFfmpegPlayback();
            else StartFfmpegPlayback(PlayerTimeline.Value);
            return;
        }
        if (!_mediaOpened) return;
        if (_isPlaying)
        {
            VideoPlayer.Pause();
            _isPlaying = false;
            PlayPauseButton.Content = "▶";
            PlayPauseButton.ToolTip = "Reproduzir";
        }
        else
        {
            VideoPlayer.Play();
            _isPlaying = true;
            PlayPauseButton.Content = "Ⅱ";
            PlayPauseButton.ToolTip = "Pausar";
            ApplyPlaybackSpeed();
        }
    }

    private void PlaybackSpeed_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_browserActive)
        {
            if (_selectedSession is { } session && _browserProxyPath is { } cachePath)
            {
                if (SelectedPlaybackSpeed() >= 2 && !_browserUsingProxy &&
                    _browserTime >= _browserProxyStart &&
                    _browserTime < _browserProxyStart + session.RequestedDuration - 0.05)
                {
                    UseBrowserProxy(session, cachePath);
                    return;
                }
                if (SelectedPlaybackSpeed() < 2 && _browserUsingProxy)
                {
                    UseOriginalBrowserSource(session);
                    return;
                }
            }
            BrowserCommand($"rate({SelectedPlaybackSpeed().ToString(System.Globalization.CultureInfo.InvariantCulture)})");
            return;
        }
        if (_mediaFailed && _isPlaying)
        {
            StartFfmpegPlayback(PlayerTimeline.Value);
            return;
        }
        ApplyPlaybackSpeed();
    }

    private void ApplyPlaybackSpeed()
    {
        if (!_mediaOpened || PlaybackSpeed.SelectedItem is not ComboBoxItem item || item.Tag is null) return;
        if (double.TryParse(item.Tag.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var speed))
        {
            try { VideoPlayer.SpeedRatio = Math.Clamp(speed, 0.5, 20); }
            catch (Exception exception)
            {
                VideoPlayer.SpeedRatio = 1;
                PlaybackSpeed.SelectedIndex = 1;
                VideoDurationText.Text = $"Este codec não aceita {speed:0.#}× no player do Windows; mantive 1×. {exception.Message}";
            }
        }
    }

    private double SelectedPlaybackSpeed() => PlaybackSpeed.SelectedItem is ComboBoxItem { Tag: { } tag } &&
        double.TryParse(tag.ToString(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var speed) ? Math.Clamp(speed, 0.5, 20) : 1;

    private void StartFfmpegPlayback(double seconds)
    {
        if (!_mediaFailed || string.IsNullOrWhiteSpace(_loadedVideoPath)) return;
        StopFfmpegPlayback();
        CancelStillPreviewRequest();
        if (!_ffmpegPreview.Start(_loadedVideoPath, seconds, _previewDuration,
                SelectedPlaybackSpeed(), (int)_naturalWidth, (int)_naturalHeight))
        {
            PlayerModeText.Text = "Não foi possível iniciar o FFmpeg; a prévia por quadros continua disponível.";
            return;
        }
        _isPlaying = true;
        PlayPauseButton.Content = "Ⅱ";
        PlayPauseButton.ToolTip = "Pausar vídeo";
    }

    private void StopFfmpegPlayback()
    {
        _ffmpegPreview.Stop();
        _isPlaying = false;
        PlayPauseButton.Content = "▶";
        PlayPauseButton.ToolTip = "Reproduzir vídeo";
    }

    private void ShowFfmpegFrame(BitmapSource frame, double sourceTime)
    {
        if (!_isPlaying) return;
        PreviewImage.Source = frame;
        PreviewImage.Visibility = Visibility.Visible;
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
        VideoPlayer.Visibility = Visibility.Collapsed;
        if (TryGetSelectedBlockRange(out _, out var blockEnd) && sourceTime >= blockEnd - 0.025)
        {
            sourceTime = blockEnd;
            StopFfmpegPlayback();
        }
        PlayerTimeline.Value = ClampPlayerTimelineValue(sourceTime);
        UpdatePlayerTimeLabel(sourceTime);
        PreviewMetaText.Text = $"{Path.GetFileName(_loadedVideoPath)} · reprodução em {FormatTime(sourceTime)}";
        UpdatePlaybackCaption(sourceTime);
    }

    private void FfmpegPlaybackFinished(string? error)
    {
        _isPlaying = false;
        PlayPauseButton.Content = "▶";
        PlayPauseButton.ToolTip = "Reproduzir vídeo";
        if (!string.IsNullOrWhiteSpace(error)) PlayerModeText.Text = $"A reprodução parou: {error}";
    }

    private void CaptureCc_Click(object sender, RoutedEventArgs e)
    {
        _showCaptureCaptions = !_showCaptureCaptions;
        CaptureCcButton.ToolTip = _showCaptureCaptions ? "Ocultar legenda OCR no vídeo" : "Mostrar legenda OCR no vídeo";
        CaptureCcButton.Opacity = _showCaptureCaptions ? 1 : 0.5;
        UpdatePlaybackCaption(_browserActive ? _browserTime : _mediaOpened ? VideoPlayer.Position.TotalSeconds : PlayerTimeline.Value);
    }

    private void FitPreview_Click(object sender, RoutedEventArgs e)
    {
        _previewFill = !_previewFill;
        PreviewImage.Stretch = _previewFill ? Stretch.UniformToFill : Stretch.Uniform;
        VideoPlayer.Stretch = PreviewImage.Stretch;
        if (_browserActive) BrowserCommand($"fill({_previewFill.ToString().ToLowerInvariant()})");
        FitPreviewButton.ToolTip = _previewFill ? "Mostrar o quadro inteiro" : "Preencher a prévia";
        UpdateRoiOverlay();
    }

    private void PlayerTimeline_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (PlayerTimeline is null) return;
        UpdatePlayerTimeLabel(PlayerTimeline.Value);
        UpdatePlaybackCaption(PlayerTimeline.Value);
        UpdateCaptureTimelinePlayhead();
        if (!_captureTimelinePlayheadRestoring)
            ScheduleSaveCaptureTimelinePreferences();
    }

    private void PlayerTimeline_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isSeeking = true;
        _resumePreviewAfterSeek = !_browserActive && _mediaFailed && _isPlaying;
        if (_resumePreviewAfterSeek) StopFfmpegPlayback();
        var source = e.OriginalSource as DependencyObject;
        var onThumb = false;
        while (source is not null && !ReferenceEquals(source, PlayerTimeline))
        {
            if (source is Thumb) { onThumb = true; break; }
            source = VisualTreeHelper.GetParent(source);
        }
        if (onThumb || PlayerTimeline.ActualWidth <= 0) return;
        var fraction = Math.Clamp(e.GetPosition(PlayerTimeline).X / PlayerTimeline.ActualWidth, 0, 1);
        PlayerTimeline.Value = PlayerTimeline.Minimum + fraction * (PlayerTimeline.Maximum - PlayerTimeline.Minimum);
        _isSeeking = false;
        if (_browserActive) SeekBrowser(PlayerTimeline.Value);
        else if (_mediaOpened) VideoPlayer.Position = TimeSpan.FromSeconds(PlayerTimeline.Value);
        else if (_mediaFailed)
        {
            if (_resumePreviewAfterSeek) StartFfmpegPlayback(PlayerTimeline.Value);
            else _ = PreviewStillFrameAtAsync(PlayerTimeline.Value);
        }
        _resumePreviewAfterSeek = false;
        e.Handled = true;
    }

    private async void PlayerTimeline_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _isSeeking = false;
        if (_browserActive) SeekBrowser(PlayerTimeline.Value);
        else if (_mediaOpened) VideoPlayer.Position = TimeSpan.FromSeconds(PlayerTimeline.Value);
        else if (_mediaFailed)
        {
            if (_resumePreviewAfterSeek) StartFfmpegPlayback(PlayerTimeline.Value);
            else await PreviewStillFrameAtAsync(PlayerTimeline.Value);
            _resumePreviewAfterSeek = false;
        }
    }

    private async void PlayerTimeline_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_browserActive && e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            SeekBrowser(PlayerTimeline.Value);
            return;
        }
        if (_mediaFailed && e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            if (_isPlaying) StartFfmpegPlayback(PlayerTimeline.Value);
            else await PreviewStillFrameAtAsync(PlayerTimeline.Value);
        }
    }

    private async Task PreviewStillFrameAtAsync(double seconds)
    {
        var path = _loadedVideoPath;
        if (_mediaOpened || string.IsNullOrWhiteSpace(path)) return;

        var request = new CancellationTokenSource();
        var previous = _stillPreviewCancellation;
        _stillPreviewCancellation = request;
        previous?.Cancel();
        try
        {
            var timestamp = ClampPlayerTimelineValue(seconds);
            var localFrame = await FfmpegPreviewPlayer.ReadStillAsync(path, timestamp,
                (int)_naturalWidth, (int)_naturalHeight, request.Token);
            if (localFrame is not null)
            {
                if (request.IsCancellationRequested || !ReferenceEquals(_stillPreviewCancellation, request) ||
                    !string.Equals(path, _loadedVideoPath, StringComparison.OrdinalIgnoreCase) || _mediaOpened) return;
                PreviewImage.Source = localFrame;
                PreviewImage.Visibility = Visibility.Visible;
                PreviewPlaceholder.Visibility = Visibility.Collapsed;
                VideoPlayer.Visibility = Visibility.Collapsed;
                PreviewMetaText.Text = $"{Path.GetFileName(path)} · quadro em {FormatTime(timestamp)}";
                UpdatePlayerTimelineScope();
                PlayerTimeline.IsEnabled = true;
                PlayerTimeline.Value = ClampPlayerTimelineValue(timestamp);
                UpdatePlayerTimeLabel(timestamp);
                UpdateRoiOverlay();
                return;
            }
            var preview = await _api.GetFilePreviewAsync(path, timestamp, request.Token);
            if (request.IsCancellationRequested || !ReferenceEquals(_stillPreviewCancellation, request) ||
                !string.Equals(path, _loadedVideoPath, StringComparison.OrdinalIgnoreCase)) return;
            _previewDuration = preview.VideoDuration > 0 ? preview.VideoDuration : _previewDuration;
            _naturalWidth = preview.Width;
            _naturalHeight = preview.Height;
            if (_previewDuration > 0)
            {
                UpdatePlayerTimelineScope();
                PlayerTimeline.IsEnabled = _mediaFailed;
                PlayerTimeline.Value = ClampPlayerTimelineValue(timestamp);
                UpdatePlayerTimeLabel(timestamp);
            }
            SetPreview(preview.Image, $"{Path.GetFileName(path)} · {preview.Width} × {preview.Height} · quadro em {FormatTime(timestamp)}");
            ClearError();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (ReferenceEquals(_stillPreviewCancellation, request))
                SetError($"Não foi possível consultar o quadro em {FormatTime(seconds)}: {exception.Message}");
        }
        finally
        {
            if (ReferenceEquals(_stillPreviewCancellation, request))
                _stillPreviewCancellation = null;
            request.Dispose();
        }
    }

    private void CancelStillPreviewRequest()
    {
        var request = _stillPreviewCancellation;
        _stillPreviewCancellation = null;
        request?.Cancel();
    }

    private void UpdatePlayerPosition()
    {
        if (_browserActive) return;
        if (!_mediaOpened) return;
        var currentTime = VideoPlayer.Position.TotalSeconds;
        if (TryGetSelectedBlockRange(out _, out var blockEnd) && _isPlaying && currentTime >= blockEnd - 0.025)
        {
            currentTime = blockEnd;
            VideoPlayer.Pause();
            VideoPlayer.Position = TimeSpan.FromSeconds(blockEnd);
            _isPlaying = false;
            PlayPauseButton.Content = "▶";
            PlayPauseButton.ToolTip = "Reproduzir vídeo";
        }
        if (!_isSeeking && PlayerTimeline.Maximum > 0)
            PlayerTimeline.Value = ClampPlayerTimelineValue(currentTime);
        UpdatePlayerTimeLabel(currentTime);
        UpdatePlaybackCaption(currentTime);
    }

    private bool TryGetSelectedBlockRange(out double start, out double end, bool forceSelectedSession = false)
    {
        start = end = 0;
        var session = _selectedSession;
        if (session is null || session.RequestedDuration <= 0 ||
            (!forceSelectedSession && !IsSessionVideoLoaded(session))) return false;

        start = Math.Max(0, session.SourceStart);
        end = start + session.RequestedDuration;
        if (_previewDuration > start)
            end = Math.Min(end, _previewDuration);
        if (end <= start) end = start + Math.Max(0.001, session.RequestedDuration);
        return true;
    }

    private bool IsSessionVideoLoaded(CaptureSession session)
    {
        if (string.IsNullOrWhiteSpace(_loadedVideoPath)) return false;
        var sessionPath = GetSessionVideoPath(session);
        if (string.IsNullOrWhiteSpace(sessionPath)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(_loadedVideoPath), Path.GetFullPath(sessionPath),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return string.Equals(_loadedVideoPath, sessionPath, StringComparison.OrdinalIgnoreCase); }
    }

    private double ClampPlayerTimelineValue(double seconds)
    {
        if (!double.IsFinite(seconds)) seconds = 0;
        if (TryGetSelectedBlockRange(out var blockStart, out var blockEnd))
            return Math.Clamp(seconds, blockStart, blockEnd);
        var end = _previewDuration > 0 ? _previewDuration : Math.Max(1, PlayerTimeline.Maximum);
        return Math.Clamp(seconds, 0, Math.Max(1, end));
    }

    private void UpdatePlayerTimeLabel(double seconds)
    {
        if (PlayerTimeText is null || PlayerTimeline is null) return;
        PlayerTimeText.Text = $"{FormatTime(ClampPlayerTimelineValue(seconds))} / {FormatTime(PlayerTimeline.Maximum)}";
    }

    private void UpdatePlayerTimelineScope(bool resetToBlockStart = false, bool forceSelectedSession = false)
    {
        if (PlayerTimeline is null) return;
        var previous = PlayerTimeline.Value;
        var hasBlock = TryGetSelectedBlockRange(out var blockStart, out var blockEnd, forceSelectedSession);
        var minimum = hasBlock ? blockStart : 0;
        var maximum = hasBlock ? blockEnd : (_previewDuration > 0 ? _previewDuration : 1);
        maximum = Math.Max(minimum + 0.001, maximum);

        // Expand first, then narrow the range so WPF never sees Minimum greater than Maximum.
        PlayerTimeline.Minimum = 0;
        PlayerTimeline.Maximum = Math.Max(1, maximum);
        PlayerTimeline.Minimum = minimum;
        PlayerTimeline.Maximum = maximum;
        var value = resetToBlockStart && hasBlock ? minimum : ClampPlayerTimelineValue(previous);
        PlayerTimeline.Value = value;
        UpdatePlayerTimeLabel(value);
        UpdateCaptureTimelinePlayhead();

        var total = _previewDuration > 0 ? $"Arquivo: {FormatTime(_previewDuration)}" : "duração total ainda não consultada";
        VideoDurationText.Text = hasBlock
            ? $"Bloco selecionado: {FormatTime(minimum)}–{FormatTime(maximum)} · {FormatTime(maximum - minimum)}. {total}."
            : _previewDuration > 0
                ? $"Duração total: {FormatTime(_previewDuration)}."
                : "Duração do vídeo ainda não consultada.";
    }

    private void PausePreviewForBlockSwitch()
    {
        BrowserCommand("pause()");
        _browserPendingPlay = false;
        VideoPlayer.Pause();
        _ffmpegPreview.Stop();
        _isPlaying = false;
        PlayPauseButton.Content = "▶";
        PlayPauseButton.ToolTip = "Reproduzir vídeo";
    }

    private void UsePlayhead_Click(object sender, RoutedEventArgs e)
    {
        var seconds = _browserActive ? _browserTime : _mediaOpened ? VideoPlayer.Position.TotalSeconds : PlayerTimeline.Value;
        StartInput.Text = seconds.ToString("0.###", System.Globalization.CultureInfo.CurrentCulture);
        if (_browserActive) SeekBrowser(seconds);
        else if (_mediaOpened) VideoPlayer.Position = TimeSpan.FromSeconds(seconds);
    }

    private void LoadRoiConfiguration()
    {
        try
        {
            if (File.Exists(_roiConfigPath))
            {
                var json = File.ReadAllText(_roiConfigPath);
                var loaded = JsonSerializer.Deserialize<List<CaptureRoiRegion>>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (loaded is { Count: > 0 })
                    foreach (var region in loaded.Take(8)) _roiRegions.Add(region);
            }
        }
        catch { /* Configuração inválida não impede a captura; mantém a ROI padrão. */ }
        if (_roiRegions.Count == 0) _roiRegions.Add(new CaptureRoiRegion());
        _selectedRoiId = _roiRegions[0].RoiId;
        RuntimeRoiSelector.SelectedItem = _roiRegions[0];
        UpdateRoiCount();
    }

    private void SaveRoiConfiguration()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_roiConfigPath)!);
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
            var temporaryPath = _roiConfigPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_roiRegions, options));
            File.Move(temporaryPath, _roiConfigPath, true);
        }
        catch (Exception exception) { SetStatus($"Não foi possível salvar as configurações da ROI: {exception.Message}"); }
    }

    private void UpdateRoiCount()
    {
        if (RoiCountText is not null) RoiCountText.Text = $"{_roiRegions.Count} / 8";
        if (AddRoiButton is not null) AddRoiButton.IsEnabled = _roiRegions.Count < 8;
        if (RuntimeAddRoiButton is not null) RuntimeAddRoiButton.IsEnabled = _roiRegions.Count < 8;
        if (RuntimeRoiSelector is not null)
        {
            var selectedIndex = RuntimeRoiSelector.SelectedIndex;
            if (RuntimeRoiCountText is not null)
                RuntimeRoiCountText.Text = _roiRegions.Count == 0 ? "0 / 0" : $"{Math.Max(0, selectedIndex) + 1} / {_roiRegions.Count}";
        }
        if (LockAllRoisButton is not null)
        {
            var allLocked = _roiRegions.Count > 0 && _roiRegions.All(region => region.Locked);
            LockAllRoisButton.Content = allLocked ? "▣" : "◇";
            LockAllRoisButton.ToolTip = allLocked
                ? "As regiões estão travadas. Clique para liberar."
                : "Travar ou liberar a edição das regiões na prévia";
        }
    }

    private Rect GetVideoViewport()
    {
        var width = FrameSurface.ActualWidth;
        var height = FrameSurface.ActualHeight;
        if (width <= 0 || height <= 0) return Rect.Empty;
        if (_naturalWidth <= 0 || _naturalHeight <= 0) return new Rect(0, 0, width, height);
        var scale = _previewFill ? Math.Max(width / _naturalWidth, height / _naturalHeight)
            : Math.Min(width / _naturalWidth, height / _naturalHeight);
        var videoWidth = _naturalWidth * scale;
        var videoHeight = _naturalHeight * scale;
        return new Rect((width - videoWidth) / 2, (height - videoHeight) / 2, videoWidth, videoHeight);
    }

    private void UpdateRoiOverlay(Rect? draggingRect = null)
    {
        if (RoiCanvas is null) return;
        RoiCanvas.Children.Clear();
        _roiRectangles.Clear();
        _speakerRoiRectangles.Clear();
        _roiResizeHandles.Clear();
        var viewport = GetVideoViewport();
        if (viewport.IsEmpty) return;
        foreach (var region in _roiRegions)
        {
            if (!region.Visible) continue;
            var baseRect = ToCanvasRect(region.X, region.Y, region.Width, region.Height, viewport);
            var rectangle = new Rectangle
            {
                Width = baseRect.Width, Height = baseRect.Height,
                Stroke = CreateRoiBrush(region.Color, 255), StrokeThickness = region.RoiId == _selectedRoiId ? 2.2 : 1.5,
                Fill = CreateRoiBrush(region.Color, (byte)(region.Enabled ? 42 : 18)),
                IsHitTestVisible = false
            };
            var shownRect = _roiDragging && !_draggingSpeakerRegion && _draggedRoi?.RoiId == region.RoiId && draggingRect is { } roiDrag
                ? roiDrag : baseRect;
            SetCanvasRect(rectangle, shownRect);
            RoiCanvas.Children.Add(rectangle);
            _roiRectangles[region.RoiId] = rectangle;

            var label = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(213, 10, 20, 33)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(48, 71, 99)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 2, 4, 2), IsHitTestVisible = false,
                Child = new TextBlock { Text = region.Name, FontSize = 9, FontWeight = FontWeights.SemiBold, Foreground = CreateRoiBrush(region.Color, 255) }
            };
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var labelLeft = Math.Clamp(shownRect.Left, viewport.Left, Math.Max(viewport.Left, viewport.Right - label.DesiredSize.Width));
            var labelTop = Math.Max(viewport.Top, shownRect.Top - label.DesiredSize.Height - 3);
            Canvas.SetLeft(label, labelLeft); Canvas.SetTop(label, labelTop); RoiCanvas.Children.Add(label);

            if (region.RoiId == _selectedRoiId && !region.Locked)
            {
                var moveHandle = new Rectangle { Width = 12, Height = 12, Fill = CreateRoiBrush(region.Color, 255), Stroke = Brushes.White, StrokeThickness = 1, IsHitTestVisible = false };
                Canvas.SetLeft(moveHandle, shownRect.Left - 6); Canvas.SetTop(moveHandle, shownRect.Top - 6); RoiCanvas.Children.Add(moveHandle);
                var handle = new Rectangle { Width = 12, Height = 12, Fill = CreateRoiBrush(region.Color, 255), Stroke = Brushes.White, StrokeThickness = 1, IsHitTestVisible = false };
                Canvas.SetLeft(handle, shownRect.Right - 6); Canvas.SetTop(handle, shownRect.Bottom - 6); RoiCanvas.Children.Add(handle);
                _roiResizeHandles[region.RoiId] = handle;
            }

            if (region.SpeakerEnabled || _roiDragging && _draggingSpeakerRegion && _draggedRoi?.RoiId == region.RoiId)
            {
                var speakerRect = ToCanvasRect(region.SpeakerRegion.X, region.SpeakerRegion.Y,
                    region.SpeakerRegion.Width, region.SpeakerRegion.Height, viewport);
                if (_roiDragging && _draggingSpeakerRegion && _draggedRoi?.RoiId == region.RoiId && draggingRect is { } speakerDrag)
                    speakerRect = speakerDrag;
                var speaker = new Rectangle
                {
                    Width = speakerRect.Width, Height = speakerRect.Height,
                    Stroke = new SolidColorBrush(Color.FromRgb(244, 198, 106)), StrokeThickness = 1.5,
                    StrokeDashArray = new DoubleCollection { 5, 3 },
                    Fill = new SolidColorBrush(Color.FromArgb(36, 244, 198, 106)), IsHitTestVisible = false
                };
                SetCanvasRect(speaker, speakerRect); RoiCanvas.Children.Add(speaker);
                _speakerRoiRectangles[region.RoiId] = speaker;
                var speakerLabel = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(225, 10, 20, 33)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(244, 198, 106)),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(4, 2, 4, 2), IsHitTestVisible = false,
                    Child = new TextBlock { Text = "PERSONAGEM", FontSize = 8, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(244, 198, 106)) }
                };
                speakerLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var speakerLabelLeft = Math.Clamp(speakerRect.Left, viewport.Left,
                    Math.Max(viewport.Left, viewport.Right - speakerLabel.DesiredSize.Width));
                var speakerLabelTop = speakerRect.Top - speakerLabel.DesiredSize.Height - 3;
                if (speakerLabelTop < viewport.Top)
                    speakerLabelTop = Math.Min(viewport.Bottom - speakerLabel.DesiredSize.Height, speakerRect.Bottom + 3);
                Canvas.SetLeft(speakerLabel, speakerLabelLeft);
                Canvas.SetTop(speakerLabel, speakerLabelTop);
                RoiCanvas.Children.Add(speakerLabel);
                if (region.RoiId == _selectedRoiId && !region.Locked && !_markingSpeakerRegion)
                {
                    var speakerMoveHandle = new Rectangle { Width = 11, Height = 11, Fill = new SolidColorBrush(Color.FromRgb(244, 198, 106)), Stroke = Brushes.White, StrokeThickness = 1, IsHitTestVisible = false };
                    Canvas.SetLeft(speakerMoveHandle, speakerRect.Left - 5.5); Canvas.SetTop(speakerMoveHandle, speakerRect.Top - 5.5); RoiCanvas.Children.Add(speakerMoveHandle);
                    var speakerHandle = new Rectangle { Width = 11, Height = 11, Fill = new SolidColorBrush(Color.FromRgb(244, 198, 106)), Stroke = Brushes.White, StrokeThickness = 1, IsHitTestVisible = false };
                    Canvas.SetLeft(speakerHandle, speakerRect.Right - 5.5); Canvas.SetTop(speakerHandle, speakerRect.Bottom - 5.5); RoiCanvas.Children.Add(speakerHandle);
                }
            }
        }
        MirrorBrowserRois();
    }

    private static Rect ToCanvasRect(double x, double y, double width, double height, Rect viewport) => new(
        viewport.X + viewport.Width * x / 100, viewport.Y + viewport.Height * y / 100,
        viewport.Width * width / 100, viewport.Height * height / 100);

    private static SolidColorBrush CreateRoiBrush(string value, byte alpha)
    {
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(value);
            color.A = alpha;
            return new SolidColorBrush(color);
        }
        catch { return new SolidColorBrush(Color.FromArgb(alpha, 228, 60, 70)); }
    }

    private static void SetCanvasRect(Rectangle shape, Rect rect)
    {
        shape.Width = Math.Max(0, rect.Width); shape.Height = Math.Max(0, rect.Height);
        Canvas.SetLeft(shape, rect.Left); Canvas.SetTop(shape, rect.Top);
    }

    private void RoiCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateRoiOverlay();

    private void RoiCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var viewport = GetVideoViewport();
        if (viewport.IsEmpty) return;
        var point = ClampToViewport(e.GetPosition(RoiCanvas), viewport);
        var selected = _roiRegions.FirstOrDefault(region => region.RoiId == _selectedRoiId && region.Enabled && region.Visible);
        var preferSpeaker = !Keyboard.IsKeyDown(Key.LeftAlt) && !Keyboard.IsKeyDown(Key.RightAlt);
        var grip = !_markingSpeakerRegion && selected is not null
            ? FindSelectedRoiGrip(selected, point, viewport, preferSpeaker)
            : null;
        if (grip is { } selectedGrip)
        {
            _draggedRoi = selectedGrip.Region;
            _selectedRoiId = _draggedRoi.RoiId;
            _draggingSpeakerRegion = selectedGrip.Speaker;
            _roiCurrentRect = ToCanvasRect(_draggedRoi.X, _draggedRoi.Y, _draggedRoi.Width, _draggedRoi.Height, viewport);
            _roiOriginalRect = selectedGrip.Speaker
                ? ToCanvasRect(_draggedRoi.SpeakerRegion.X, _draggedRoi.SpeakerRegion.Y, _draggedRoi.SpeakerRegion.Width, _draggedRoi.SpeakerRegion.Height, viewport)
                : _roiCurrentRect;
            _roiDragMode = selectedGrip.Resize ? RoiDragMode.Resize : RoiDragMode.Move;
        }
        else
        {
            var candidates = _roiRegions.Where(region => region.Enabled && region.Visible).Reverse().ToList();
            var hitSpeaker = preferSpeaker
                ? candidates.FirstOrDefault(region => region.SpeakerEnabled &&
                    ToCanvasRect(region.SpeakerRegion.X, region.SpeakerRegion.Y, region.SpeakerRegion.Width, region.SpeakerRegion.Height, viewport).Contains(point))
                : null;
            var hitRoi = candidates.FirstOrDefault(region => ToCanvasRect(region.X, region.Y, region.Width, region.Height, viewport).Contains(point));
            _draggedRoi = _markingSpeakerRegion ? selected
                : preferSpeaker
                    ? hitSpeaker ?? hitRoi ?? selected ?? _roiRegions.FirstOrDefault(region => region.Enabled && region.Visible)
                    : hitRoi ?? hitSpeaker ?? selected ?? _roiRegions.FirstOrDefault(region => region.Enabled && region.Visible);
            if (_draggedRoi is null || _draggedRoi.Locked) return;
            _draggingSpeakerRegion = _markingSpeakerRegion || preferSpeaker && hitSpeaker is not null && ReferenceEquals(hitSpeaker, _draggedRoi);
            _selectedRoiId = _draggedRoi.RoiId;
            _roiCurrentRect = ToCanvasRect(_draggedRoi.X, _draggedRoi.Y, _draggedRoi.Width, _draggedRoi.Height, viewport);
            if (_markingSpeakerRegion)
            {
                _roiDragMode = RoiDragMode.Draw;
                _roiOriginalRect = new Rect(point, new Size(0, 0));
            }
            else if (_draggingSpeakerRegion)
            {
                _roiDragMode = RoiDragMode.Move;
                _roiOriginalRect = ToCanvasRect(_draggedRoi.SpeakerRegion.X, _draggedRoi.SpeakerRegion.Y,
                    _draggedRoi.SpeakerRegion.Width, _draggedRoi.SpeakerRegion.Height, viewport);
            }
            else
            {
                _roiDragMode = _roiCurrentRect.Contains(point) ? RoiDragMode.Move : RoiDragMode.Draw;
                if (_roiDragMode == RoiDragMode.Draw) _roiOriginalRect = new Rect(point, new Size(0, 0));
            }
        }
        _roiPointerStart = point;
        if (!_markingSpeakerRegion && _roiDragMode != RoiDragMode.Draw && !_draggingSpeakerRegion)
            _roiOriginalRect = _roiCurrentRect;
        _roiCurrentRect = _roiOriginalRect;
        _roiDragging = true;
        UpdateRoiOverlay(_roiOriginalRect);
        RoiCanvas.CaptureMouse();
        e.Handled = true;
    }

    private static (CaptureRoiRegion Region, bool Speaker, bool Resize)? FindSelectedRoiGrip(
        CaptureRoiRegion region, Point point, Rect viewport, bool preferSpeaker = true)
    {
        if (region.Locked) return null;
        (bool Speaker, bool Resize, double Distance)? closest = null;
        var dialogueRect = ToCanvasRect(region.X, region.Y, region.Width, region.Height, viewport);
        var speakerRect = region.SpeakerEnabled
            ? ToCanvasRect(region.SpeakerRegion.X, region.SpeakerRegion.Y, region.SpeakerRegion.Width, region.SpeakerRegion.Height, viewport)
            : Rect.Empty;
        if (preferSpeaker && region.SpeakerEnabled) Consider(speakerRect, speaker: true);
        Consider(dialogueRect, speaker: false);
        if (!preferSpeaker && region.SpeakerEnabled) Consider(speakerRect, speaker: true);
        return closest is { } grip ? (region, grip.Speaker, grip.Resize) : null;

        void Consider(Rect rect, bool speaker)
        {
            ConsiderPoint(rect.TopLeft, resize: false);
            ConsiderPoint(rect.BottomRight, resize: true);

            void ConsiderPoint(Point corner, bool resize)
            {
                var dx = point.X - corner.X;
                var dy = point.Y - corner.Y;
                var distance = dx * dx + dy * dy;
                if (distance <= 15 * 15 && (closest is null || distance < closest.Value.Distance))
                    closest = (speaker, resize, distance);
            }
        }
    }

    private void RoiCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_roiDragging || e.LeftButton != MouseButtonState.Pressed)
        {
            var hoverViewport = GetVideoViewport();
            var hoverRegion = _roiRegions.FirstOrDefault(region => region.RoiId == _selectedRoiId && region.Enabled && region.Visible);
            var hoverGrip = !hoverViewport.IsEmpty && hoverRegion is not null
                ? FindSelectedRoiGrip(hoverRegion, ClampToViewport(e.GetPosition(RoiCanvas), hoverViewport), hoverViewport)
                : null;
            RoiCanvas.Cursor = hoverGrip.HasValue && hoverGrip.Value.Resize ? Cursors.SizeNWSE
                : hoverGrip.HasValue ? Cursors.SizeAll : Cursors.Arrow;
            return;
        }
        var viewport = GetVideoViewport();
        if (viewport.IsEmpty) return;
        var point = ClampToViewport(e.GetPosition(RoiCanvas), viewport);
        Rect updated;
        if (_roiDragMode == RoiDragMode.Move)
        {
            var dx = point.X - _roiPointerStart.X;
            var dy = point.Y - _roiPointerStart.Y;
            var x = Math.Clamp(_roiOriginalRect.X + dx, viewport.Left, viewport.Right - _roiOriginalRect.Width);
            var y = Math.Clamp(_roiOriginalRect.Y + dy, viewport.Top, viewport.Bottom - _roiOriginalRect.Height);
            updated = new Rect(x, y, _roiOriginalRect.Width, _roiOriginalRect.Height);
        }
        else if (_roiDragMode == RoiDragMode.Resize)
        {
            var right = Math.Clamp(point.X, _roiOriginalRect.Left + 8, viewport.Right);
            var bottom = Math.Clamp(point.Y, _roiOriginalRect.Top + 8, viewport.Bottom);
            updated = new Rect(_roiOriginalRect.TopLeft, new Point(right, bottom));
        }
        else
        {
            var left = Math.Min(_roiOriginalRect.Left, point.X);
            var top = Math.Min(_roiOriginalRect.Top, point.Y);
            updated = new Rect(left, top, Math.Abs(point.X - _roiOriginalRect.Left), Math.Abs(point.Y - _roiOriginalRect.Top));
        }
        _roiCurrentRect = updated;
        UpdateRoiOverlay(updated);
    }

    private void RoiCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_roiDragging) return;
        _roiDragging = false;
        RoiCanvas.ReleaseMouseCapture();
        var viewport = GetVideoViewport();
        var rectangle = _roiCurrentRect;
        if (!viewport.IsEmpty && rectangle.Width >= 8 && rectangle.Height >= 8 && _draggedRoi is not null)
        {
            var box = new CaptureRoiBox
            {
                X = Math.Clamp((rectangle.Left - viewport.Left) / viewport.Width * 100, 0, 100),
                Y = Math.Clamp((rectangle.Top - viewport.Top) / viewport.Height * 100, 0, 100),
                Width = Math.Clamp(rectangle.Width / viewport.Width * 100, 0.1, 100),
                Height = Math.Clamp(rectangle.Height / viewport.Height * 100, 0.1, 100)
            };
            box.Width = Math.Min(box.Width, 100 - box.X); box.Height = Math.Min(box.Height, 100 - box.Y);
            if (_draggingSpeakerRegion)
            {
                _draggedRoi.SpeakerRegion = box;
                _draggedRoi.SpeakerEnabled = true;
                _markingSpeakerRegion = false;
            }
            else { _draggedRoi.X = box.X; _draggedRoi.Y = box.Y; _draggedRoi.Width = box.Width; _draggedRoi.Height = box.Height; }
            SaveRoiConfiguration();
        }
        else { _markingSpeakerRegion = false; }
        _draggedRoi = null;
        _draggingSpeakerRegion = false;
        UpdateRoiOverlay();
        e.Handled = true;
    }

    private static Point ClampToViewport(Point point, Rect viewport) =>
        new(Math.Clamp(point.X, viewport.Left, viewport.Right), Math.Clamp(point.Y, viewport.Top, viewport.Bottom));

    private sealed record CaptureCardSize(
        double WidthValue, GridUnitType WidthUnit,
        double HeightValue, GridUnitType HeightUnit,
        double MinimumWidth, double MinimumHeight);

    private enum RoiDragMode { Draw, Move, Resize }

    private sealed class ProjectVideoOption(ProjectVideoProgressItem video, CaptureSession? preferredSession)
    {
        public ProjectVideoProgressItem Video { get; } = video;
        public string ProjectVideoId => Video.ProjectVideoId;
        public string Identity => Video.SourceKey;
        public string Title => Video.Title;
        public CaptureSession? PreferredSession { get; set; } = preferredSession;
        public string Label => Video.SourceType == "game"
            ? $"{Title} · {Video.EventsTotal} legendas"
            : $"{Video.Label} · {Title} · {Video.BlocksCompleted}/{Video.BlocksTotal} blocos";
        public override string ToString() => Label;
    }

    private void AddRoi_Click(object sender, RoutedEventArgs e)
    {
        if (_roiRegions.Count >= 8) return;
        var index = _roiRegions.Count;
        var region = new CaptureRoiRegion
        {
            Name = $"ROI {index + 1}",
            X = Math.Max(0, 8 - index * 2),
            Y = Math.Max(0, 63 - index * 6),
            Color = new[] { "#E43C46", "#36B8D4", "#9C6AE8", "#48C984", "#E4A83C", "#D45EA8", "#51A3E0", "#E36B35" }[index],
            Enabled = true, Visible = true
        };
        _roiRegions.Add(region);
        GrowCaptureCardForNewRoi();
        _selectedRoiId = region.RoiId;
        RuntimeRoiSelector.SelectedItem = region;
        SaveRoiConfiguration();
        UpdateRoiCount();
        UpdateRoiOverlay();
        SetStatus($"{region.Name} criada. Arraste-a na prévia para definir a área.");
    }

    private void GrowCaptureCardForNewRoi()
    {
        const string contentId = "capture-video-roi";
        var size = _captureCardSizes.GetValueOrDefault(contentId) ?? DefaultCaptureCardSize(contentId);
        size = size with
        {
            HeightValue = size.HeightValue + (size.HeightUnit == GridUnitType.Pixel ? 42 : 0.15)
        };
        SetCaptureCardSize(contentId, size);

        var pane = FindCaptureAnchorable(VideoPanel, contentId)?.Parent as LayoutAnchorablePane;
        if (pane?.SelectedContent is LayoutAnchorable { ContentId: contentId })
            ApplyCaptureCardSize(contentId, pane);
        _captureLayoutSaveTimer.Stop();
        _captureLayoutSaveTimer.Start();
    }

    private void RoiName_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CaptureRoiRegion region }) _selectedRoiId = region.RoiId;
        UpdateRoiOverlay();
    }

    private void RoiName_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box && box.DataContext is CaptureRoiRegion region)
        {
            if (string.IsNullOrWhiteSpace(region.Name)) region.Name = $"ROI {_roiRegions.IndexOf(region) + 1}";
            SaveRoiConfiguration(); UpdateRoiCount(); UpdateRoiOverlay();
        }
    }

    private void RuntimeRoiSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RuntimeRoiSelector.SelectedItem is not CaptureRoiRegion region) return;
        _selectedRoiId = region.RoiId;
        UpdateRoiCount();
        UpdateRoiOverlay();
        _ = LoadRuntimeRoiCharacterProfilesAsync(region);
    }

    private async Task LoadRuntimeRoiCharacterProfilesAsync(CaptureRoiRegion region)
    {
        var generation = ++_runtimeRoiProfileLoadGeneration;
        RuntimeCharacterVoiceStatusText.Text = "Carregando personagens desta área…";
        _runtimeRoiCharacterProfiles.Clear();
        try
        {
            var profiles = await _api.GetRoiCharactersAsync(region.RoiId);
            if (profiles.Count == 0)
            {
                try
                {
                    await _api.SyncRoiCharactersFromEventsAsync(region.RoiId);
                    profiles = await _api.GetRoiCharactersAsync(region.RoiId);
                }
                catch { /* An ROI vazia continua configurável sem sincronização de eventos. */ }
            }
            var overview = await _api.GetDubbingOverviewAsync();
            var dubbingCharacters = overview.TryGetProperty("characters", out var characterArray) &&
                                    characterArray.ValueKind == JsonValueKind.Array
                ? characterArray.EnumerateArray().ToArray()
                : [];

            if (generation != _runtimeRoiProfileLoadGeneration || _selectedRoiId != region.RoiId) return;
            foreach (var profile in profiles)
            {
                var dubbingCharacter = dubbingCharacters.FirstOrDefault(candidate =>
                    string.Equals(ReadString(candidate, "legacy_character_profile_id"), profile.CharacterId, StringComparison.OrdinalIgnoreCase));
                profile.VoiceOptions.Clear();
                if (dubbingCharacter.ValueKind != JsonValueKind.Object)
                {
                    profile.VoiceMappingMessage = "Sincronize este personagem na Dublagem para associar uma voz.";
                    profile.VoiceSelectionEnabled = false;
                }
                else
                {
                    profile.DubbingCharacterId = ReadString(dubbingCharacter, "character_id");
                    var nameVerified = dubbingCharacter.TryGetProperty("name_verified", out var verified) && verified.ValueKind == JsonValueKind.True;
                    var selectedVoice = ReadString(dubbingCharacter, "default_voice_profile_id");
                    profile.InitialVoiceProfileId = selectedVoice;
                    profile.SelectedVoiceProfileId = selectedVoice;
                    profile.VoiceOptions.Add(new CaptureRoiVoiceOption(null, "Sem perfil padrão"));
                    var voiceCount = 0;
                    if (dubbingCharacter.TryGetProperty("voice_profiles", out var voices) && voices.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var voice in voices.EnumerateArray())
                        {
                            if (!voice.TryGetProperty("active", out var active) || active.ValueKind != JsonValueKind.True) continue;
                            var voiceId = ReadString(voice, "voice_profile_id");
                            if (string.IsNullOrWhiteSpace(voiceId)) continue;
                            var name = ReadString(voice, "name") ?? "Perfil de voz";
                            var ready = voice.TryGetProperty("ready", out var readyValue) && readyValue.ValueKind == JsonValueKind.True;
                            profile.VoiceOptions.Add(new CaptureRoiVoiceOption(voiceId, ready ? name : $"{name} · incompleto"));
                            voiceCount++;
                        }
                    }
                    profile.VoiceSelectionEnabled = nameVerified && voiceCount > 0 && !string.IsNullOrWhiteSpace(profile.DubbingCharacterId);
                    profile.VoiceMappingMessage = !nameVerified
                        ? "Abra Configurar personagem e voz e confirme o nome para liberar a associação."
                        : voiceCount == 0
                            ? "Cadastre um perfil vocal na tela Dublagem para escolher a voz."
                            : "A escolha salva o perfil padrão usado pela Dublagem.";
                }
                _runtimeRoiCharacterProfiles.Add(profile);
            }
            RuntimeCharacterVoiceStatusText.Text = profiles.Count == 0
                ? "Nenhum personagem reconhecido nesta área. Use Configurar personagem e voz para cadastrar."
                : $"{profiles.Count} personagem(ns) vinculado(s) a esta área.";
        }
        catch (Exception exception)
        {
            if (generation != _runtimeRoiProfileLoadGeneration) return;
            RuntimeCharacterVoiceStatusText.Text = "Não foi possível carregar os personagens agora.";
            RuntimeCharacterVoiceStatusText.ToolTip = exception.Message;
        }
    }

    private async void RuntimeCharacterVoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: CaptureRoiCharacterProfile profile } selector ||
            !profile.VoiceSelectionEnabled || string.IsNullOrWhiteSpace(profile.DubbingCharacterId))
            return;
        var selectedVoice = selector.SelectedValue as string;
        profile.SelectedVoiceProfileId = selectedVoice;
        if (string.Equals(selectedVoice, profile.InitialVoiceProfileId, StringComparison.Ordinal)) return;

        var canRestore = profile.VoiceSelectionEnabled;
        profile.VoiceSelectionEnabled = false;
        profile.VoiceMappingMessage = "Salvando voz padrão…";
        try
        {
            await _api.AssignDubbingCharacterVoiceAsync(profile.DubbingCharacterId, selectedVoice);
            profile.InitialVoiceProfileId = selectedVoice;
            profile.VoiceMappingMessage = "Voz padrão salva para este personagem.";
        }
        catch (Exception exception)
        {
            profile.SelectedVoiceProfileId = profile.InitialVoiceProfileId;
            profile.VoiceMappingMessage = $"Não foi possível salvar a voz: {exception.Message}";
        }
        finally
        {
            profile.VoiceSelectionEnabled = canRestore;
        }
    }

    private void RuntimeRoiPrevious_Click(object sender, RoutedEventArgs e) =>
        StepRuntimeRoi(-1);

    private void RuntimeRoiNext_Click(object sender, RoutedEventArgs e) =>
        StepRuntimeRoi(1);

    private void StepRuntimeRoi(int direction)
    {
        if (_roiRegions.Count == 0) return;
        var index = RuntimeRoiSelector.SelectedIndex;
        if (index < 0) index = 0;
        index = (index + direction + _roiRegions.Count) % _roiRegions.Count;
        RuntimeRoiSelector.SelectedIndex = index;
    }

    private void RuntimeRoiGeometry_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CaptureRoiRegion region }) return;
        if (!ValidRoiBox(region.X, region.Y, region.Width, region.Height))
        {
            SetRuntimeError($"A moldura de {region.DisplayName} deve ficar dentro de 0% a 100%, com largura e altura maiores que zero.");
            return;
        }
        RuntimeErrorText.Visibility = Visibility.Collapsed;
        _selectedRoiId = region.RoiId;
        SaveRoiConfiguration();
        UpdateRoiOverlay();
    }

    private void RuntimeRoiSpeaker_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CaptureRoiRegion region }) return;
        _selectedRoiId = region.RoiId;
        SaveRoiConfiguration();
        UpdateRoiOverlay();
    }

    private void RoiEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: CaptureRoiRegion region })
        {
            _selectedRoiId = region.RoiId;
            SaveRoiConfiguration(); UpdateRoiOverlay();
        }
    }

    private void RoiVisibility_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CaptureRoiRegion region }) return;
        region.Visible = !region.Visible;
        if (sender is Button button) { button.Content = region.Visible ? "◉" : "◎"; button.ToolTip = region.Visible ? "Ocultar contorno; o OCR continua ativo" : "Mostrar contorno na prévia"; }
        _selectedRoiId = region.RoiId;
        SaveRoiConfiguration(); UpdateRoiOverlay();
    }

    private void RoiColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CaptureRoiRegion region } button) return;
        _selectedRoiId = region.RoiId;
        var menu = new ContextMenu();
        foreach (var value in new[] { "#E43C46", "#36B8D4", "#9C6AE8", "#48C984", "#E4A83C", "#D45EA8", "#51A3E0", "#E36B35", "#E9F0FA" })
        {
            var item = new MenuItem { Header = value, Foreground = CreateRoiBrush(value, 255), Tag = value };
            item.Click += (_, _) => { region.Color = value; if (button is Button colorButton) colorButton.Foreground = CreateRoiBrush(value, 255); SaveRoiConfiguration(); UpdateRoiOverlay(); };
            menu.Items.Add(item);
        }
        menu.PlacementTarget = button; menu.IsOpen = true;
    }

    private void LockAllRois_Click(object sender, RoutedEventArgs e)
    {
        var lockRegions = _roiRegions.Any(region => !region.Locked);
        foreach (var region in _roiRegions) region.Locked = lockRegions;
        UpdateRoiCount();
        SaveRoiConfiguration(); UpdateRoiOverlay();
    }

    private void DeleteRoi_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CaptureRoiRegion region }) return;
        if (_roiRegions.Count <= 1)
        {
            MessageBox.Show("Mantenha pelo menos uma região de diálogo no projeto.", "DubSync · Regiões de diálogo", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (MessageBox.Show($"Remover {region.Name} das próximas análises? As sessões e falas já processadas serão mantidas.", "Remover região", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _roiRegions.Remove(region);
        if (_selectedRoiId == region.RoiId) _selectedRoiId = _roiRegions.FirstOrDefault()?.RoiId;
        RuntimeRoiSelector.SelectedItem = _roiRegions.FirstOrDefault(item => item.RoiId == _selectedRoiId);
        SaveRoiConfiguration(); UpdateRoiCount(); UpdateRoiOverlay();
    }

    private async void RoiSettings_Click(object sender, RoutedEventArgs e)
    {
        // The per-ROI gear carries its region in DataContext. The larger
        // "Configurar personagem e voz" button lives outside that template,
        // so resolve it from the current selection instead of silently doing nothing.
        var region = (sender as FrameworkElement)?.DataContext as CaptureRoiRegion
            ?? RuntimeRoiSelector.SelectedItem as CaptureRoiRegion
            ?? _roiRegions.FirstOrDefault(item => item.RoiId == _selectedRoiId)
            ?? _roiRegions.FirstOrDefault();
        if (region is null)
        {
            SetRuntimeError("Adicione ou selecione uma área de captura antes de configurar personagem e voz.");
            return;
        }
        _selectedRoiId = region.RoiId;
        try { await _api.SyncRoiCharactersFromEventsAsync(region.RoiId); }
        catch { /* A edição da ROI permanece disponível mesmo que a sincronização de perfis não esteja ativa. */ }
        var dialog = new RoiSettingsWindow(_api, region) { Owner = Window.GetWindow(this) };
        var result = dialog.ShowDialog();
        await LoadRuntimeRoiCharacterProfilesAsync(region);
        if (result != true) return;
        ApplyRoiChanges(region, dialog.WorkingRegion);
        SaveRoiConfiguration();
        if (dialog.MarkSpeakerRegionRequested)
        {
            _selectedRoiId = region.RoiId;
            _markingSpeakerRegion = true;
            SetStatus($"Arraste sobre a prévia para marcar a área do nome de personagem em {region.Name}.");
        }
        UpdateRoiOverlay();
    }

    private static void ApplyRoiChanges(CaptureRoiRegion target, CaptureRoiRegion source)
    {
        target.Name = source.Name; target.X = source.X; target.Y = source.Y; target.Width = source.Width; target.Height = source.Height;
        target.Color = source.Color; target.Enabled = source.Enabled; target.Visible = source.Visible; target.Locked = source.Locked;
        target.LifetimeEnabled = source.LifetimeEnabled;
        target.LifetimeWindows = new ObservableCollection<CaptureRoiLifetimeWindow>(source.LifetimeWindows.Select(item => item.Copy()));
        target.MotionEnabled = source.MotionEnabled;
        target.MotionKeyframes = new ObservableCollection<CaptureRoiMotionKeyframe>(source.MotionKeyframes.Select(item => item.Copy()));
        target.SpeakerEnabled = source.SpeakerEnabled; target.SpeakerRegion = source.SpeakerRegion.Copy();
        target.CharacterDetectionEnabled = source.CharacterDetectionEnabled; target.PrefixBeforeColon = source.CharacterDetectionEnabled;
        target.CharacterDelimiter = source.CharacterDelimiter;
        target.CharacterColorDetectionEnabled = source.CharacterColorDetectionEnabled;
        target.ColorRules = new ObservableCollection<CaptureRoiColorRule>(source.ColorRules.Select(item => item.Copy()));
    }

    private List<Dictionary<string, object?>> BuildCaptureRegions(bool allowGlobalColorRules = false)
    {
        var enabled = _roiRegions.Where(region => region.Enabled).ToList();
        if (enabled.Count == 0) throw new InvalidOperationException("Ative pelo menos uma região de diálogo antes de iniciar a captura.");
        var result = new List<Dictionary<string, object?>>();
        foreach (var region in enabled)
        {
            if (string.IsNullOrWhiteSpace(region.Name) || !ValidRoiBox(region.X, region.Y, region.Width, region.Height))
                throw new InvalidOperationException($"A geometria de {region.DisplayName} precisa ficar dentro de 0%–100%, com largura e altura maiores que zero.");
            if (region.SpeakerEnabled && !ValidRoiBox(region.SpeakerRegion.X, region.SpeakerRegion.Y, region.SpeakerRegion.Width, region.SpeakerRegion.Height))
                throw new InvalidOperationException($"A área de personagem de {region.DisplayName} precisa ficar dentro de 0%–100%.");
            if (region.LifetimeEnabled && (region.LifetimeWindows.Count == 0 || region.LifetimeWindows.Any(window => window.Start < 0 || window.End <= window.Start)))
                throw new InvalidOperationException($"Configure períodos de início e fim válidos para {region.DisplayName}.");
            if (region.MotionEnabled && (region.MotionKeyframes.Count == 0 || region.MotionKeyframes.Any(keyframe => keyframe.Time < 0 || !ValidRoiBox(keyframe.X, keyframe.Y, keyframe.Width, keyframe.Height))))
                throw new InvalidOperationException($"Configure tempos e posições válidas para o movimento de {region.DisplayName}.");
            if (region.ColorRules.Any(rule => string.IsNullOrWhiteSpace(rule.Name) || !System.Text.RegularExpressions.Regex.IsMatch(rule.Color, "^#[0-9a-fA-F]{6}$") || rule.Tolerance is < 0 or > 441))
                throw new InvalidOperationException($"As regras de cor de {region.DisplayName} precisam de nome, cor HEX e tolerância entre 0 e 441.");
            if (region.CharacterColorDetectionEnabled && region.ColorRules.Count == 0 && !allowGlobalColorRules)
                throw new InvalidOperationException($"Adicione ao menos uma associação de personagem e cor antes de ativar a detecção por cor em {region.DisplayName}.");
            region.PrefixBeforeColon = region.CharacterDetectionEnabled;
            if (region.CharacterDetectionEnabled && (string.IsNullOrWhiteSpace(region.CharacterDelimiter) || region.CharacterDelimiter.Trim().Length != 1))
                throw new InvalidOperationException($"Informe um único caractere divisor para {region.DisplayName}, como ‘:’.");

            object? speaker = region.SpeakerEnabled ? new { x = region.SpeakerRegion.X / 100, y = region.SpeakerRegion.Y / 100, width = region.SpeakerRegion.Width / 100, height = region.SpeakerRegion.Height / 100 } : null;
            result.Add(new Dictionary<string, object?>
            {
                ["roi_id"] = region.RoiId, ["name"] = region.Name.Trim(), ["enabled"] = true, ["locked"] = region.Locked,
                ["x"] = region.X / 100, ["y"] = region.Y / 100, ["width"] = region.Width / 100, ["height"] = region.Height / 100,
                ["lifetime"] = new { enabled = region.LifetimeEnabled, windows = region.LifetimeWindows.Select(window => new { mode = window.Mode, start = window.Start, end = window.End }).ToArray() },
                ["motion"] = new { enabled = region.MotionEnabled, keyframes = region.MotionKeyframes.Select(keyframe => new { mode = keyframe.Mode, time = keyframe.Time, x = keyframe.X / 100, y = keyframe.Y / 100, width = keyframe.Width / 100, height = keyframe.Height / 100 }).ToArray() },
                ["speaker_enabled"] = region.SpeakerEnabled, ["speaker_region"] = speaker,
                ["character_detection"] = new Dictionary<string, object?>
                {
                    ["enabled"] = region.CharacterDetectionEnabled, ["prefix_before_colon"] = region.CharacterDetectionEnabled,
                    ["delimiter"] = region.CharacterDelimiter.Trim(),
                    ["color_enabled"] = region.CharacterColorDetectionEnabled,
                    ["color_rules"] = region.ColorRules.Select(rule => (object)new { name = rule.Name.Trim(), color = rule.Color.ToUpperInvariant(), tolerance = rule.Tolerance }).ToArray()
                }
            });
        }
        SaveRoiConfiguration();
        return result;
    }

    private static bool ValidRoiBox(double x, double y, double width, double height) =>
        double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(width) && double.IsFinite(height) &&
        x >= 0 && y >= 0 && width > 0 && height > 0 && x + width <= 100.0001 && y + height <= 100.0001;

    private async void Preview_Click(object sender, RoutedEventArgs e) => await PreviewSourceAsync();

    private async Task PreviewSourceAsync()
    {
        if (_youtubeSourceSelected)
        {
            if (_selectedSession is not { SourceType: "youtube", ReadyForCalibration: true })
            {
                SetError("Prepare o vídeo do YouTube e aguarde o download terminar antes de pré-visualizar.");
                return;
            }
            await PreviewSessionSourceAsync(_selectedSession);
            return;
        }

        var path = FilePathInput.Text.Trim();
        if (path.Length == 0)
        {
            SetError("Escolha ou informe o caminho de um vídeo local.");
            return;
        }
        if (!TryReadNumber(StartInput.Text, out var start) || start < 0)
        {
            SetError("O início deve ser um número de segundos igual ou maior que zero.");
            return;
        }

        try
        {
            SetBusy(true, "Buscando o frame e a duração do vídeo…");
            LoadVideoFile(path);
            await PreviewStillFrameAtAsync(start);
            if (_mediaOpened) VideoPlayer.Position = TimeSpan.FromSeconds(start);
            UpdateRoiOverlay();
        }
        catch (Exception exception)
        {
            SetError(exception.Message);
        }
        finally { SetBusy(false); }
    }

    private async void StartCapture_Click(object sender, RoutedEventArgs e)
    {
        if (!_youtubeSourceSelected && string.IsNullOrWhiteSpace(FilePathInput.Text))
        {
            SetError("Escolha um vídeo antes de iniciar a análise.");
            return;
        }
        if (!TryReadNumber(StartInput.Text, out var start) || start < 0 ||
            !TryReadNumber(BlockMinutesInput.Text, out var minutes) || minutes <= 0 || minutes > 240)
        {
            SetError("Informe início válido e tamanho de bloco entre 0 e 240 minutos.");
            return;
        }
        List<Dictionary<string, object?>> regions;
        try { regions = BuildCaptureRegions(); }
        catch (Exception exception) { SetError(exception.Message); return; }
        var language = LanguageInput.Text.Trim();
        if (language.Length < 2 || language.Length > 16)
        {
            SetError("Informe um código de idioma como en, pt-BR ou es-MX.");
            return;
        }

        try
        {
            SetBusy(true, "Iniciando o bloco…");
            System.Text.Json.JsonElement response;
            if (_youtubeSourceSelected)
            {
                if (_selectedSession is null || !_selectedSession.CanStartYoutubeAnalysis)
                    throw new InvalidOperationException("Prepare um vídeo do YouTube e aguarde o download antes de iniciar a análise.");
                if (Math.Abs(start - _selectedSession.SourceStart) > 0.001 ||
                    Math.Abs(minutes * 60 - _selectedSession.RequestedDuration) > 0.001)
                    throw new InvalidOperationException("O início ou o tamanho do bloco mudou depois do download. Clique em Preparar vídeo do YouTube novamente para aplicar os novos valores.");
                response = await _api.PostAsync(
                    $"api/youtube/{Uri.EscapeDataString(_selectedSession.SessionId)}/start",
                    new { screen_bbox = (object?)null, regions });
            }
            else
            {
                var body = new
                {
                    path = FilePathInput.Text.Trim(),
                    start,
                    duration = minutes * 60,
                    language,
                    regions,
                    project_video_id = _selectedProjectVideoId
                };
                response = await _api.PostAsync("api/file/start", body);
            }
            var sessionId = response.TryGetProperty("session_id", out var idValue) ? idValue.GetString() : null;
            await RefreshSessionsAsync(false, sessionId);
            SetStatus(_youtubeSourceSelected
                ? "A análise do bloco do YouTube foi iniciada na sessão local."
                : "O bloco foi enviado ao processamento. A API continuará trabalhando em segundo plano.");
            ClearError();
            _pollTimer.Start();
        }
        catch (Exception exception)
        {
            SetError(exception.Message);
        }
        finally { SetBusy(false); }
    }

    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSession is null) return;
        if (_selectedSession.SourceType == "game")
        {
            await ShowRealCaptureAsync();
            SetRuntimeError("Use os controles da Captura Real para pausar a sessão do jogo.");
            return;
        }
        try
        {
            var isYoutube = _selectedSession.SourceType == "youtube";
            var route = isYoutube ? "api/youtube" : "api/file";
            await _api.PostEmptyAsync($"{route}/{Uri.EscapeDataString(_selectedSession.SessionId)}/pause");
            SetStatus(isYoutube
                ? "Pausa solicitada. A fala atual do YouTube será concluída antes de pausar."
                : "Pausa solicitada. A leitura atual será concluída e o ponto seguro ficará salvo.");
            _pollTimer.Start();
            await RefreshSessionsAsync(false, _selectedSession.SessionId);
        }
        catch (Exception exception) { SetError(exception.Message); }
    }

    private async void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedSession is null) return;
        if (_selectedSession.SourceType == "game")
        {
            await PrepareRuntimeResumeSessionAsync(_selectedSession);
            return;
        }
        try
        {
            var sessionId = _selectedSession.SessionId;
            var route = _selectedSession.SourceType == "youtube" ? "api/youtube" : "api/file";
            await _api.PostEmptyAsync($"{route}/{Uri.EscapeDataString(sessionId)}/resume");
            SetStatus(_selectedSession.SourceType == "youtube"
                ? "O processamento do vídeo do YouTube está sendo retomado."
                : "O bloco está continuando a partir do ponto de pausa salvo.");
            _pollTimer.Start();
            await RefreshSessionsAsync(false, sessionId);
        }
        catch (Exception exception) { SetError(exception.Message); }
    }

    private async Task PrepareRuntimeResumeSessionAsync(CaptureSession session)
    {
        JsonElement status;
        try
        {
            // The session list can be stale (for example, the game may have been
            // paused or the service restarted after the list was loaded). Resolve
            // the exact selected session before changing the visible capture panel.
            status = await _api.GetRuntimeStatusAsync(session.SessionId);
        }
        catch (Exception exception)
        {
            SetError($"Não foi possível verificar a sessão selecionada: {exception.Message}. Nenhum dado foi alterado.");
            return;
        }

        var state = ReadString(status, "state");
        var recoverable = ReadBoolean(status, "runtime_resume_available") ||
                          ReadBoolean(status, "recoverable") || state == "paused";
        if (!recoverable)
        {
            SetError("Esta sessão de jogo não tem um ponto de retomada disponível. As outras sessões foram preservadas.");
            return;
        }

        var needsWindowRebind = status.TryGetProperty("needs_window_rebind", out var rebindValue) &&
                                rebindValue.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? rebindValue.GetBoolean()
            : session.NeedsWindowRebind;
        var needsSourceRebind = status.TryGetProperty("needs_source_rebind", out var sourceRebindValue) &&
                                sourceRebindValue.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? sourceRebindValue.GetBoolean()
            : needsWindowRebind;
        var savedCaptureSource = ReadRuntimeCaptureSource(status) ?? session.CaptureSource;

        if (_runtimeSessionId is not null && _runtimeSessionId != session.SessionId &&
            (_runtimeState is "preparing" or "running" or "pausing" or "stopping"))
        {
            SetError("Outra Captura Real está ativa. Pause ou encerre-a antes de preparar uma sessão diferente.");
            return;
        }

        if (_runtimeSessionId is not null && _runtimeSessionId != session.SessionId &&
            _runtimeState == "paused" && !_runtimeNeedsWindowRebind && needsWindowRebind)
        {
            SetError("Há outra Captura Real pausada neste serviço. Retome ou encerre essa sessão antes de preparar uma sessão interrompida após reinício. Os dois checkpoints e seus diálogos permanecem preservados.");
            return;
        }

        var previousRuntimeSessionId = _runtimeSessionId;
        if (!string.IsNullOrWhiteSpace(previousRuntimeSessionId) && previousRuntimeSessionId != session.SessionId)
        {
            _runtimeOverlay?.Close();
            _runtimeOverlay = null;
        }

        _runtimeSessionId = session.SessionId;
        _runtimeResumeSession = session;
        _runtimeResumeAvailable = true;
        _runtimeNeedsWindowRebind = needsWindowRebind;
        _runtimeNeedsSourceRebind = needsSourceRebind;
        _runtimeRequireExplicitWindowSelection = needsWindowRebind;
        var checkpoint = status.TryGetProperty("checkpoint", out var checkpointValue) && checkpointValue.ValueKind == JsonValueKind.Object
            ? checkpointValue
            : status.TryGetProperty("runtime_checkpoint", out var runtimeCheckpointValue) ? runtimeCheckpointValue : default;
        _runtimeCheckpointSourceTime = ReadNullableDouble(checkpoint, "source_time")
            ?? session.RuntimeCheckpoint?.SourceTime
            ?? session.CurrentSourceTime;

        var window = status.TryGetProperty("runtime_window", out var savedWindow) && savedWindow.ValueKind == JsonValueKind.Object
            ? savedWindow
            : status.TryGetProperty("window", out var currentWindow) ? currentWindow : default;
        _runtimeSavedWindowTitle = ReadString(window, "title");
        _runtimeSavedProcessName = ReadString(window, "process_name");
        ApplyRuntimeSourceToControls(savedCaptureSource, needsSourceRebind);
        if (needsWindowRebind) GameWindowSelector.SelectedItem = null;
        SyncCaptureMonitorSession();

        var savedTime = _runtimeCheckpointSourceTime is { } value ? FormatTime(value) : "ponto salvo";
        var savedWindowLabel = string.Join(" · ", new[] { _runtimeSavedWindowTitle, _runtimeSavedProcessName }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        RuntimeRecoveryText.Text = $"Sessão {session.SessionId} · {savedTime}. " +
            (string.IsNullOrWhiteSpace(savedWindowLabel) ? "Janela anterior não informada. " : $"Janela anterior: {savedWindowLabel}. ") +
            (needsSourceRebind
                ? "Ao retomar, a tela disponível será detectada automaticamente. Cancelar mantém checkpoint, falas e imagens intactos."
                : "Esta sessão continua pausada no mesmo serviço e usará a fonte original. Cancelar mantém checkpoint, falas e imagens intactos.");
        RuntimeRecoveryPanel.Visibility = Visibility.Visible;

        var wasInitialized = _runtimeInitialized;
        await ShowRealCaptureAsync();
        if (wasInitialized)
        {
            await RefreshRuntimeWindowsAsync();
            _runtimePollTimer.Start();
            await RefreshRuntimeStatusAsync();
        }
    }

    private async void NextBlock_Click(object sender, RoutedEventArgs e)
    {
        if (CanCancelCurrentBlock(_selectedSession))
        {
            await CancelCurrentBlockAsync();
            return;
        }
        if (!TryReadNumber(BlockMinutesInput.Text, out var minutes) || minutes <= 0 || minutes > 240) return;
        if (_selectedSession is null || !CanAnalyzeNextBlock(_selectedSession))
        {
            SetError("Selecione um bloco de vídeo concluído que ainda tenha minutos disponíveis.");
            return;
        }
        if (_selectedSession.SourceType == "game")
        {
            await ShowRealCaptureAsync();
            SetRuntimeError("A Captura Real não cria o próximo bloco a partir de um vídeo gravado. Inicie uma nova sessão sem alterar a sessão interrompida.");
            return;
        }
        try
        {
            string? sessionId;
            SetBusy(true, "Iniciando a análise dos próximos minutos…");
            if (_selectedSession.SourceType == "youtube")
            {
                var previous = _selectedSession;
                var config = previous.Config;
                var url = ReadString(config, "url");
                if (string.IsNullOrWhiteSpace(url)) url = previous.SourceUri;
                var previousDuration = ReadDouble(config, "duration");
                if (previousDuration <= 0) previousDuration = previous.RequestedDuration;
                var nextStart = previous.SourceStart + previousDuration;
                var videoDuration = ReadDouble(config, "video_duration");
                if (videoDuration > 0 && nextStart >= videoDuration - 0.001)
                    throw new InvalidOperationException("A análise já alcançou o final do vídeo do YouTube.");

                SetVideoSourceMode(youtube: true);
                YoutubeUrlInput.Text = url;
                StartInput.Text = nextStart.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                var response = await _api.PrepareYoutubeAsync(url, nextStart, minutes * 60, previous.Language,
                    cookiesFromBrowser: SelectedYoutubeCookiesBrowser());
                sessionId = response.TryGetProperty("session_id", out var idValue) ? idValue.GetString() : null;
            }
            else
            {
                var response = await _api.PostAsync("api/file/next-block", new
                {
                    previous_session_id = _selectedSession.SessionId,
                    duration_seconds = minutes * 60
                });
                sessionId = response.TryGetProperty("session_id", out var idValue) ? idValue.GetString() : null;
            }
            SetStatus("O próximo bloco começou depois do ponto final do bloco selecionado.");
            await RefreshSessionsAsync(false, sessionId);
            _pollTimer.Start();
        }
        catch (Exception exception) { SetError(exception.Message); }
        finally { SetBusy(false); }
    }

    private bool CanCancelCurrentBlock(CaptureSession? session) =>
        session is { SourceType: "file" or "youtube" } && session.IsRunning;

    private async Task CancelCurrentBlockAsync()
    {
        var session = _selectedSession;
        if (!CanCancelCurrentBlock(session) || session is null) return;

        var choice = MessageBox.Show(Window.GetWindow(this),
            "Interromper a análise deste bloco?\n\n" +
            "Sim — interromper e limpar as legendas e evidências já coletadas neste bloco.\n" +
            "Não — interromper e manter os dados no último ponto seguro.\n" +
            "Cancelar — continuar a análise.",
            "Cancelar análise", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (choice == MessageBoxResult.Cancel) return;

        var clearData = choice == MessageBoxResult.Yes;
        var sessionId = session.SessionId;
        try
        {
            SetBusy(true, "Interrompendo a análise no próximo ponto seguro…");
            try
            {
                var route = session.SourceType == "youtube" ? "api/youtube" : "api/file";
                var action = session.SourceType == "youtube" ? "stop" : "pause";
                await _api.PostEmptyAsync($"{route}/{Uri.EscapeDataString(sessionId)}/{action}");
            }
            catch (InvalidOperationException)
            {
                // The block may have completed between the click and the stop request.
                var current = await GetCaptureSessionStateAsync(sessionId);
                if (current is not ("paused" or "stopped" or "failed" or "complete")) throw;
            }

            var finalState = await WaitForCaptureSessionToStopAsync(sessionId, TimeSpan.FromSeconds(90));
            string completionMessage;
            if (clearData)
            {
                var result = await _api.ClearCancelledCaptureEventsAsync(sessionId);
                var removed = result.TryGetProperty("deleted_events", out var deletedValue) && deletedValue.TryGetInt32(out var count)
                    ? count : 0;
                completionMessage = $"Análise interrompida. {removed} fala(s) e suas evidências foram removidas deste bloco.";
            }
            else
            {
                completionMessage = session.SourceType == "file" && finalState == "paused"
                    ? "Análise interrompida. As falas e evidências foram mantidas; o bloco ficou salvo no ponto seguro para continuar depois."
                    : "Análise interrompida. As falas e evidências existentes foram mantidas neste bloco.";
            }

            ClearError();
            await RefreshSessionsAsync(false, sessionId);
            if (clearData && _selectedSession?.SessionId == sessionId)
                await RefreshCaptureEventsAsync();
            SetStatus(completionMessage);
        }
        catch (TimeoutException exception)
        {
            SetError(exception.Message);
            SetStatus("A interrupção foi solicitada. Os dados foram mantidos enquanto o OCR termina o quadro atual.");
            _pollTimer.Start();
        }
        catch (Exception exception)
        {
            SetError(exception.Message);
        }
        finally { SetBusy(false); }
    }

    private async Task<string> WaitForCaptureSessionToStopAsync(string sessionId, TimeSpan timeout)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < timeout)
        {
            var state = await GetCaptureSessionStateAsync(sessionId);
            if (state is "paused" or "stopped" or "failed" or "complete") return state;
            await Task.Delay(750);
        }
        throw new TimeoutException("O OCR ainda está concluindo o quadro atual. A interrupção foi solicitada, mas os dados não foram limpos; tente novamente quando o bloco parar.");
    }

    private async Task<string> GetCaptureSessionStateAsync(string sessionId)
    {
        var sessions = await _api.GetSessionsAsync(_project.ProjectId);
        return sessions.FirstOrDefault(item => string.Equals(item.SessionId, sessionId, StringComparison.OrdinalIgnoreCase))?.State
            ?? throw new InvalidOperationException("O bloco não foi encontrado no projeto durante a interrupção.");
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshSessionsAsync(true);
        await RefreshProjectProgressAsync();
        if (_realCaptureSelected && string.IsNullOrWhiteSpace(_runtimeSessionId))
            await RestoreRuntimeSessionAsync();
    }

    public void OpenLegacyCapture()
    {
        try
        {
            var address = new Uri(_api.BaseAddress, $"projects/{Uri.EscapeDataString(_project.ProjectId)}/capture");
            Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception) { SetError($"Não foi possível abrir a captura clássica: {exception.Message}"); }
    }

    private void LegacyCapture_Click(object sender, RoutedEventArgs e) => OpenLegacyCapture();

    private async void RefreshGameWindows_Click(object sender, RoutedEventArgs e) => await RefreshRuntimeWindowsAsync();

    private async void RefreshRuntimeMonitors_Click(object sender, RoutedEventArgs e) => await RefreshRuntimeMonitorsAsync();

    private async Task RefreshRuntimeCaptureSourcesAsync()
    {
        try
        {
            var capabilities = await _api.GetRuntimeCaptureCapabilitiesAsync();
            var sourceCapabilities = capabilities.TryGetProperty("capture_sources", out var sources) ? sources : default;
            SetRuntimeSourceAvailable("monitor", sourceCapabilities, "Monitor inteiro");
            SetRuntimeSourceAvailable("custom_area", sourceCapabilities, "Área personalizada");
            var wgcAvailable = capabilities.TryGetProperty("windows_graphics_capture", out var wgc) && wgc.ValueKind == JsonValueKind.True;
            RuntimeSourceHelpText.Text = wgcAvailable
                ? "A tela do jogo será detectada automaticamente."
                : "A captura automática da tela ainda não está disponível neste serviço.";
            if (wgcAvailable) await RefreshRuntimeMonitorsAsync();
            else RuntimeSourceStatusText.Text = "Atualize o serviço DubSync para ativar a captura automática da tela.";
        }
        catch (Exception exception)
        {
            SetRuntimeSourceAvailable("monitor", default, "Monitor inteiro");
            SetRuntimeSourceAvailable("custom_area", default, "Área personalizada");
            RuntimeSourceHelpText.Text = "Não foi possível consultar a captura automática: " + exception.Message;
            RuntimeSourceStatusText.Text = "Não foi possível detectar a tela do jogo.";
        }
        UpdateRuntimeSourcePanels();
    }

    private void SetRuntimeSourceAvailable(string kind, JsonElement sourceCapabilities, string label)
    {
        var item = RuntimeSourceSelector.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(candidate => string.Equals(candidate.Tag?.ToString(), kind, StringComparison.Ordinal));
        if (item is null) return;
        var available = sourceCapabilities.ValueKind == JsonValueKind.Object &&
                        sourceCapabilities.TryGetProperty(kind, out var source) &&
                        source.ValueKind == JsonValueKind.Object &&
                        source.TryGetProperty("available", out var value) && value.ValueKind == JsonValueKind.True;
        item.IsEnabled = available;
        item.Content = available ? label : label + " · indisponível";
        if (!available && sourceCapabilities.ValueKind == JsonValueKind.Object &&
            sourceCapabilities.TryGetProperty(kind, out source) && source.ValueKind == JsonValueKind.Object &&
            source.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(reason.GetString()))
            item.ToolTip = reason.GetString();
        else item.ToolTip = null;
    }

    private async Task RefreshRuntimeMonitorsAsync()
    {
        var selectedIndex = (RuntimeMonitorSelector.SelectedItem as RuntimeMonitor)?.MonitorIndex;
        _refreshingRuntimeMonitors = true;
        try
        {
            var monitors = await _api.GetRuntimeCaptureMonitorsAsync();
            _runtimeMonitors.Clear();
            foreach (var monitor in monitors) _runtimeMonitors.Add(monitor);
            RuntimeMonitorSelector.SelectedItem = _runtimeMonitors.FirstOrDefault(monitor => monitor.MonitorIndex == selectedIndex)
                ?? _runtimeMonitors.FirstOrDefault();
            _runtimeRequireExplicitSourceSelection = false;
            RuntimeMonitorHelpText.Text = _runtimeMonitors.Count == 0
                ? "Nenhuma tela compatível foi encontrada. Atualize a lista ou confira o serviço DubSync."
                : "A tela principal disponível é selecionada automaticamente.";
            RuntimeSourceStatusText.Text = RuntimeMonitorSelector.SelectedItem is RuntimeMonitor selectedMonitor
                ? $"Tela detectada automaticamente: {selectedMonitor.Label} · {selectedMonitor.Width} × {selectedMonitor.Height}"
                : "Nenhuma tela compatível foi encontrada.";
        }
        catch (Exception exception)
        {
            _runtimeMonitors.Clear();
            RuntimeMonitorSelector.SelectedItem = null;
            RuntimeMonitorHelpText.Text = "Não foi possível listar monitores: " + exception.Message;
            RuntimeSourceStatusText.Text = "Não foi possível detectar a tela do jogo.";
        }
        finally
        {
            _refreshingRuntimeMonitors = false;
            UpdateRuntimeResumeControls();
        }
    }

    private void RuntimeSourceSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _runtimeCaptureSourceKind = (RuntimeSourceSelector.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "window";
        UpdateRuntimeSourcePanels();
        if (_runtimeCaptureSourceKind is "monitor" or "custom_area") _ = RefreshRuntimeMonitorsAsync();
        UpdateRuntimeResumeControls();
    }

    private void RuntimeMonitorSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshingRuntimeMonitors && RuntimeMonitorSelector.SelectedItem is RuntimeMonitor &&
            _runtimeNeedsSourceRebind)
            _runtimeRequireExplicitSourceSelection = false;
        UpdateRuntimeResumeControls();
    }

    private void UpdateRuntimeSourcePanels()
    {
        if (RuntimeSourceSelector is null || RuntimeWindowSourcePanel is null ||
            RuntimeMonitorSourcePanel is null || RuntimeCustomAreaPanel is null) return;
        var kind = (RuntimeSourceSelector.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "window";
        RuntimeWindowSourcePanel.Visibility = kind == "window" ? Visibility.Visible : Visibility.Collapsed;
        RuntimeMonitorSourcePanel.Visibility = kind is "monitor" or "custom_area" ? Visibility.Visible : Visibility.Collapsed;
        RuntimeCustomAreaPanel.Visibility = kind == "custom_area" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyRuntimeSourceToControls(RuntimeCaptureSource? source, bool requireRebind)
    {
        if (source is null) return;
        _runtimeSavedCaptureSource = source;
        _runtimeCaptureSourceKind = source.Kind is "monitor" or "custom_area" ? source.Kind : "window";
        _runtimeRequireExplicitSourceSelection = requireRebind;
        var sourceItem = RuntimeSourceSelector.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), _runtimeCaptureSourceKind, StringComparison.Ordinal));
        if (sourceItem?.IsEnabled == true) RuntimeSourceSelector.SelectedItem = sourceItem;
        if (source.AreaRect is { } area)
        {
            RuntimeAreaXInput.Text = area.X.ToString(System.Globalization.CultureInfo.InvariantCulture);
            RuntimeAreaYInput.Text = area.Y.ToString(System.Globalization.CultureInfo.InvariantCulture);
            RuntimeAreaWidthInput.Text = area.Width.ToString(System.Globalization.CultureInfo.InvariantCulture);
            RuntimeAreaHeightInput.Text = area.Height.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (requireRebind)
        {
            if (_runtimeCaptureSourceKind == "window") GameWindowSelector.SelectedItem = null;
            else RuntimeMonitorSelector.SelectedItem = null;
        }
        UpdateRuntimeSourcePanels();
        UpdateRuntimeResumeControls();
    }

    private async Task RefreshRuntimeWindowsAsync()
    {
        var selectedHandle = (GameWindowSelector.SelectedItem as RuntimeWindow)?.Handle;
        try
        {
            var windows = await _api.GetRuntimeWindowsAsync();
            _runtimeWindows.Clear();
            foreach (var window in windows) _runtimeWindows.Add(window);
            // Never silently bind a new capture to TextInputHost or another foreground system window.
            GameWindowSelector.SelectedItem = _runtimeRequireExplicitWindowSelection || _runtimeNeedsWindowRebind || _runtimeResumeAvailable
                ? null : _runtimeWindows.FirstOrDefault(window => window.Handle == selectedHandle);
            RuntimeErrorText.Visibility = Visibility.Collapsed;
            UpdateRuntimeResumeControls();
            if (_runtimeWindows.Count == 0)
                SetRuntimeError("Nenhuma janela visível foi encontrada. Abra o jogo em modo janela ou janela sem bordas e atualize a lista.");
        }
        catch (HttpRequestException exception) when ((int?)exception.StatusCode == 404)
        {
            if (_runtimeNeedsWindowRebind || _runtimeResumeAvailable) GameWindowSelector.SelectedItem = null;
            UpdateRuntimeResumeControls();
            SetRuntimeError("O serviço em execução ainda não oferece a Captura Real desta versão. Nenhuma sessão foi iniciada; atualize o serviço quando for seguro e tente novamente.");
        }
        catch (Exception exception)
        {
            if (_runtimeNeedsWindowRebind || _runtimeResumeAvailable) GameWindowSelector.SelectedItem = null;
            UpdateRuntimeResumeControls();
            SetRuntimeError(exception.Message);
        }
    }

    private void GameWindowSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GameWindowSelector.SelectedItem is RuntimeWindow)
            _runtimeRequireExplicitWindowSelection = false;
        UpdateRuntimeResumeControls();
    }

    private void AdjustRuntimeRoi_Click(object sender, RoutedEventArgs e)
    {
        if (_runtimeSetupOverlay is { IsLoaded: true })
        {
            _runtimeSetupOverlay.BeginRegionEditing();
            RuntimeErrorText.Visibility = Visibility.Collapsed;
            return;
        }
        if (_runtimeOverlay is null || !_runtimeOverlay.IsLoaded)
        {
            SetRuntimeError("Inicie ou retome a captura antes de posicionar a legenda sobre o jogo.");
            return;
        }
        _runtimeOverlay.BeginRegionEditing();
        RuntimeErrorText.Visibility = Visibility.Collapsed;
    }

    private async void RuntimePositionOverlay_Click(object sender, RoutedEventArgs e)
    {
        if (_runtimeSetupOverlay is { IsLoaded: true })
        {
            _runtimeSetupOverlay.Close();
            return;
        }
        var overlay = await EnsureRuntimeRoiOverlayAsync();
        overlay?.BeginRegionEditing();
    }

    private async void RuntimeAddDialogueOverlay_Click(object sender, RoutedEventArgs e)
    {
        var overlay = await EnsureRuntimeRoiOverlayAsync();
        overlay?.BeginDialogueRegionDrawing();
    }

    private async void RuntimeAddSpeakerOverlay_Click(object sender, RoutedEventArgs e)
    {
        var region = RuntimeRoiSelector.SelectedItem as CaptureRoiRegion ?? _roiRegions.FirstOrDefault();
        if (region is null)
        {
            SetRuntimeError("Adicione uma moldura de legenda antes de criar o identificador de personagem.");
            return;
        }
        if (!region.Enabled)
        {
            SetRuntimeError($"Ative a moldura {region.DisplayName} antes de adicionar o identificador de personagem.");
            return;
        }
        RuntimeRoiSelector.SelectedItem = region;
        _selectedRoiId = region.RoiId;
        var overlay = await EnsureRuntimeRoiOverlayAsync();
        overlay?.BeginSpeakerRegionDrawing(region.RoiId);
    }

    private async Task<RuntimeOverlayWindow?> EnsureRuntimeRoiOverlayAsync()
    {
        if (_runtimeOverlay is { IsLoaded: true }) return _runtimeOverlay;
        if (_runtimeSetupOverlay is { IsLoaded: true }) return _runtimeSetupOverlay;

        var monitor = RuntimeMonitorSelector.SelectedItem as RuntimeMonitor ?? _runtimeMonitors.FirstOrDefault();
        if (monitor is null)
        {
            await RefreshRuntimeMonitorsAsync();
            monitor = RuntimeMonitorSelector.SelectedItem as RuntimeMonitor ?? _runtimeMonitors.FirstOrDefault();
        }
        if (monitor is null || monitor.Width < 80 || monitor.Height < 80)
        {
            SetRuntimeError("Não encontrei uma tela para exibir a moldura. Use ↻ para detectar novamente e confira se o serviço DubSync está atualizado.");
            return null;
        }

        try
        {
            var bounds = new RuntimePixelRect { Left = monitor.Left, Top = monitor.Top, Width = monitor.Width, Height = monitor.Height };
            var initialRegions = JsonSerializer.SerializeToNode(BuildRuntimeOverlayRegions(), new JsonSerializerOptions(JsonSerializerDefaults.Web)) as JsonArray ?? [];
            var selectedId = (RuntimeRoiSelector.SelectedItem as CaptureRoiRegion)?.RoiId ?? _selectedRoiId;
            var overlay = RuntimeOverlayWindow.ShowForSetup(_api, bounds, initialRegions, selectedId,
                PersistRuntimeOverlayRois, StartRuntimeCaptureAsync);
            _runtimeSetupOverlay = overlay;
            overlay.Closed += (_, _) =>
            {
                if (!ReferenceEquals(_runtimeSetupOverlay, overlay)) return;
                _runtimeSetupOverlay = null;
                RuntimePositionOverlayButton.Content = "▣  Mostrar molduras no jogo";
                RuntimePositionOverlayButton.ToolTip = "Exibe as molduras por cima do jogo sem iniciar a captura nem o OCR.";
            };
            overlay.SetCompactMode(true);
            overlay.SelectSetupRegion(selectedId);
            overlay.BeginRegionEditing();
            RuntimePositionOverlayButton.Content = "▣  Ocultar molduras no jogo";
            RuntimePositionOverlayButton.ToolTip = "Fecha o overlay de posicionamento; as áreas salvas continuam no perfil local.";
            RuntimeErrorText.Visibility = Visibility.Collapsed;
            RuntimeSourceStatusText.Text = $"Molduras abertas em {monitor.Label}. Arraste sobre o jogo; use ✓ na barra flutuante para concluir.";
            return overlay;
        }
        catch (Exception exception)
        {
            SetRuntimeError("Não foi possível exibir a moldura sobre o jogo: " + exception.Message);
            return null;
        }
    }

    private List<Dictionary<string, object?>> BuildRuntimeOverlayRegions()
    {
        return _roiRegions.Select(region =>
        {
            object? speaker = region.SpeakerEnabled
                ? new { x = region.SpeakerRegion.X / 100, y = region.SpeakerRegion.Y / 100, width = region.SpeakerRegion.Width / 100, height = region.SpeakerRegion.Height / 100 }
                : null;
            return new Dictionary<string, object?>
            {
                ["roi_id"] = region.RoiId,
                ["name"] = region.Name,
                ["enabled"] = region.Enabled,
                ["locked"] = region.Locked,
                ["x"] = region.X / 100,
                ["y"] = region.Y / 100,
                ["width"] = region.Width / 100,
                ["height"] = region.Height / 100,
                ["speaker_enabled"] = region.SpeakerEnabled,
                ["speaker_region"] = speaker,
                ["character_detection"] = new Dictionary<string, object?>
                {
                    ["enabled"] = region.CharacterDetectionEnabled,
                    ["prefix_before_colon"] = region.CharacterDetectionEnabled,
                    ["color_enabled"] = region.CharacterColorDetectionEnabled,
                    ["color_rules"] = region.ColorRules.Select(rule => (object)new { name = rule.Name, color = rule.Color, tolerance = rule.Tolerance }).ToArray()
                }
            };
        }).ToList();
    }

    private void PersistRuntimeOverlayRois(JsonArray regions, string? selectedRoiId)
    {
        using var document = JsonDocument.Parse(regions.ToJsonString());
        var existing = _roiRegions.ToDictionary(region => region.RoiId, StringComparer.Ordinal);
        var updated = new List<CaptureRoiRegion>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var id = ReadString(item, "roi_id");
            if (string.IsNullOrWhiteSpace(id)) id = Guid.NewGuid().ToString();
            var region = existing.TryGetValue(id, out var current) ? current : new CaptureRoiRegion { RoiId = id };
            var name = ReadString(item, "name").Trim();
            if (!string.IsNullOrWhiteSpace(name)) region.Name = name;
            region.Enabled = ReadBoolean(item, "enabled");
            region.Locked = ReadBoolean(item, "locked");
            region.X = ReadDouble(item, "x") * 100;
            region.Y = ReadDouble(item, "y") * 100;
            region.Width = ReadDouble(item, "width") * 100;
            region.Height = ReadDouble(item, "height") * 100;
            region.Visible = true;
            region.SpeakerEnabled = ReadBoolean(item, "speaker_enabled");
            if (item.TryGetProperty("speaker_region", out var speaker) && speaker.ValueKind == JsonValueKind.Object)
            {
                region.SpeakerRegion.X = ReadDouble(speaker, "x") * 100;
                region.SpeakerRegion.Y = ReadDouble(speaker, "y") * 100;
                region.SpeakerRegion.Width = ReadDouble(speaker, "width") * 100;
                region.SpeakerRegion.Height = ReadDouble(speaker, "height") * 100;
            }
            if (item.TryGetProperty("character_detection", out var detection) && detection.ValueKind == JsonValueKind.Object)
                region.CharacterDetectionEnabled = ReadBoolean(detection, "enabled");
            updated.Add(region);
        }
        var updatedIds = updated.Select(region => region.RoiId).ToHashSet(StringComparer.Ordinal);
        foreach (var disabledRegion in existing.Values.Where(region => !region.Enabled && !updatedIds.Contains(region.RoiId)))
            updated.Add(disabledRegion);
        if (updated.Count == 0) return;

        _roiRegions.Clear();
        foreach (var region in updated) _roiRegions.Add(region);
        _selectedRoiId = updated.Any(region => region.RoiId == selectedRoiId) ? selectedRoiId : updated[0].RoiId;
        RuntimeRoiSelector.SelectedItem = updated.FirstOrDefault(region => region.RoiId == _selectedRoiId);
        SaveRoiConfiguration();
        UpdateRoiCount();
        UpdateRoiOverlay();
    }

    private void CompactRuntimeOverlay_Click(object sender, RoutedEventArgs e)
    {
        if (_runtimeOverlay is null || !_runtimeOverlay.IsLoaded)
        {
            SetRuntimeError("Inicie ou retome a captura antes de usar a barra compacta.");
            return;
        }
        _runtimeOverlay.SetCompactMode(!_runtimeOverlay.IsCompactMode);
        CompactRuntimeButton.Content = _runtimeOverlay.IsCompactMode
            ? "▤  Mostrar todas as ferramentas"
            : "▤  Ativar barra compacta no jogo";
        _runtimeOverlay.BeginRegionEditing();
        RuntimeErrorText.Visibility = Visibility.Collapsed;
    }

    private void OpenRuntimeAiSettings_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow mainWindow)
            mainWindow.OpenCaptureAiSettings();
    }

    private async void StartRuntimeCapture_Click(object sender, RoutedEventArgs e) => await StartRuntimeCaptureAsync();

    private async Task StartRuntimeCaptureAsync()
    {
        const string sourceKind = "monitor";
        RuntimeWindow? window = null;
        var monitor = RuntimeMonitorSelector.SelectedItem as RuntimeMonitor ?? _runtimeMonitors.FirstOrDefault();
        if (monitor is null)
        {
            SetRuntimeError("Não encontrei uma tela compatível para capturar. Use ↻ para detectar novamente e confira se o serviço DubSync está atualizado.");
            return;
        }
        Dictionary<string, int>? areaRect = null;
        List<Dictionary<string, object?>> regions;
        try { regions = BuildCaptureRegions(allowGlobalColorRules: true); }
        catch (Exception exception) { SetRuntimeError(exception.Message); return; }
        var language = RuntimeLanguageInput.Text.Trim();
        if (language.Length < 2 || language.Length > 16)
        {
            SetRuntimeError("Informe um código de idioma como en, pt-BR ou es-MX.");
            return;
        }
        var fpsItem = RuntimeFpsSelector.SelectedItem as ComboBoxItem;
        var rates = fpsItem?.Tag?.ToString()?.Split('|');
        if (rates is not { Length: 2 } ||
            !double.TryParse(rates[0], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var captureFps) ||
            !double.TryParse(rates[1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var analysisFps))
        {
            SetRuntimeError("Selecione um perfil de desempenho.");
            return;
        }

        var runtimeColorEnabled = RuntimeColorDetectionToggle.IsChecked == true;
        var colorRules = new List<object>();
        if (runtimeColorEnabled)
        {
            foreach (var rule in _runtimeCharacterColorRules)
            {
                var name = rule.Name.Trim();
                var color = rule.Color.Trim();
                if (name.Length == 0 || color.Length != 7 || color[0] != '#' || !color.Skip(1).All(Uri.IsHexDigit))
                {
                    SetRuntimeError("Cada regra por cor precisa de um personagem e uma cor HEX válida, como #FFD45A.");
                    return;
                }
                if (!TryReadNumber(rule.Tolerance, out var tolerance) || tolerance < 0 || tolerance > 441)
                {
                    SetRuntimeError("A tolerância de cor precisa ficar entre 0 e 441.");
                    return;
                }
                colorRules.Add(new { name, color = color.ToUpperInvariant(), tolerance });
            }
            var hasRegionColorRules = regions.Any(region =>
                region.TryGetValue("character_detection", out var value) &&
                value is Dictionary<string, object?> detection &&
                detection.TryGetValue("color_rules", out var rules) && rules is IEnumerable<object> items && items.Any());
            if (colorRules.Count == 0 && !hasRegionColorRules)
            {
                SetRuntimeError("Ative a detecção por cor somente depois de cadastrar ao menos uma associação entre personagem e cor.");
                return;
            }
        }

        foreach (var region in regions)
        {
            if (region["character_detection"] is not Dictionary<string, object?> detection) continue;
            var configuredPrefix = detection.TryGetValue("prefix_before_colon", out var prefixValue) && prefixValue is true;
            var configuredTextDetection = detection.TryGetValue("enabled", out var enabledValue) && enabledValue is true;
            var configuredColorDetection = detection.TryGetValue("color_enabled", out var colorEnabledValue) && colorEnabledValue is true;
            detection["enabled"] = configuredTextDetection || RuntimeCharacterPrefixToggle.IsChecked == true;
            detection["prefix_before_colon"] = configuredPrefix || RuntimeCharacterPrefixToggle.IsChecked == true;
            detection["color_enabled"] = configuredColorDetection || runtimeColorEnabled;
            if (runtimeColorEnabled && colorRules.Count > 0)
            {
                var existing = detection.TryGetValue("color_rules", out var existingValue) && existingValue is IEnumerable<object> rules
                    ? rules : Enumerable.Empty<object>();
                detection["color_rules"] = existing.Concat(colorRules).ToArray();
            }
        }

        if (_runtimeStartInProgress) return;
        var dialogOwner = _runtimeOverlay is { IsLoaded: true } ? (Window)_runtimeOverlay : Window.GetWindow(this);
        var createAnalysis = MessageBox.Show(dialogOwner,
            "Deseja criar nova análise de legendas?\n\nAs legendas encontradas serão salvas no projeto como uma nova Captura Real.",
            "Captura Real", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (createAnalysis != MessageBoxResult.Yes) return;
        _runtimeStartInProgress = true;
        try
        {
            StartRuntimeButton.IsEnabled = false;
            RuntimeRoiPreview.Source = null;
            RuntimeRoiPreview.Visibility = Visibility.Collapsed;
            RuntimeRoiPreviewPlaceholder.Text = "Aguardando o primeiro quadro da nova sessão…";
            RuntimeRoiPreviewPlaceholder.Visibility = Visibility.Visible;
            _lastRuntimePreviewAt = DateTimeOffset.MinValue;
            RuntimeStateText.Text = "Preparando captura automática da tela e molduras…";
            var capabilities = await _api.GetRuntimeCaptureCapabilitiesAsync();
            if (!capabilities.TryGetProperty("native_overlay", out var nativeOverlay) || nativeOverlay.ValueKind != JsonValueKind.True)
                throw new InvalidOperationException("O serviço conectado ainda não oferece o overlay nativo. Atualize o serviço DubSync quando for seguro e tente novamente.");
            if (!capabilities.TryGetProperty("windows_graphics_capture", out var graphicsCapture) || graphicsCapture.ValueKind != JsonValueKind.True)
                throw new InvalidOperationException("O serviço conectado ainda não tem Windows Graphics Capture instalado. Execute setup.ps1 e reinicie o serviço quando for seguro; nenhuma sessão foi iniciada.");
            if (sourceKind == "monitor")
            {
                var sources = capabilities.TryGetProperty("capture_sources", out var sourceCaps) ? sourceCaps : default;
                var available = sources.ValueKind == JsonValueKind.Object && sources.TryGetProperty(sourceKind, out var sourceCapability) &&
                                sourceCapability.ValueKind == JsonValueKind.Object && sourceCapability.TryGetProperty("available", out var availableValue) &&
                                availableValue.ValueKind == JsonValueKind.True;
                var reason = sources.ValueKind == JsonValueKind.Object && sources.TryGetProperty(sourceKind, out sourceCapability) &&
                             sourceCapability.ValueKind == JsonValueKind.Object && sourceCapability.TryGetProperty("reason", out var reasonValue)
                    ? reasonValue.GetString() : null;
                if (!available) throw new InvalidOperationException(string.IsNullOrWhiteSpace(reason)
                    ? "Esta fonte de captura não está disponível no serviço conectado. Nenhuma sessão foi iniciada."
                    : reason);
            }
            var startRequest = new
            {
                hwnd = window?.Handle,
                source_kind = sourceKind,
                monitor_index = monitor?.MonitorIndex,
                area_rect = areaRect,
                language,
                fps = analysisFps,
                capture_fps = captureFps,
                native_overlay = true,
                capture_backend = "windows_graphics_capture",
                new_real_analysis = true,
                regions
            };
            var response = await _api.PostAsync("api/runtime-capture/start", startRequest);
            _runtimeSessionId = response.TryGetProperty("session_id", out var idValue) ? idValue.GetString() : null;
            if (string.IsNullOrWhiteSpace(_runtimeSessionId))
                throw new InvalidOperationException("A API não retornou o identificador da sessão.");
            await RefreshSessionsAsync(showFailure: false, preferSessionId: _runtimeSessionId);
            _runtimeResumeAvailable = false;
            _runtimeNeedsWindowRebind = false;
            _runtimeNeedsSourceRebind = false;
            _runtimeRequireExplicitWindowSelection = false;
            _runtimeRequireExplicitSourceSelection = false;
            _runtimeResumeSession = null;
            _runtimeCaptureSourceKind = sourceKind;
            if (RuntimeSourceSelector.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == sourceKind) is { } sourceItem)
                RuntimeSourceSelector.SelectedItem = sourceItem;
            _runtimeSavedCaptureSource = ReadRuntimeCaptureSource(response);
            if (_runtimeSavedCaptureSource is { } captureSource)
                RuntimeSourceStatusText.Text = $"Capturando automaticamente: {captureSource.MonitorLabel}";
            RuntimeRecoveryPanel.Visibility = Visibility.Collapsed;
            SyncCaptureMonitorSession();
            _runtimeOverlay = ShowRuntimeOverlay(_runtimeSessionId, window?.Handle, _runtimeSavedCaptureSource);
            _runtimeOverlay.SetCompactMode(true);
            _runtimeOverlay.PrepareCompactCaptureUi();
            CompactRuntimeButton.Content = "▤  Mostrar todas as ferramentas";
            AdjustRuntimeRoiButton.IsEnabled = true;
            CompactRuntimeButton.IsEnabled = true;
            RuntimeErrorText.Visibility = Visibility.Collapsed;
            _runtimePollTimer.Start();
            _runtimeOverlay.HideMainApplication();
            _runtimeSetupOverlay?.Close();
            await RefreshRuntimeStatusAsync();
        }
        catch (Exception exception)
        {
            if (!string.IsNullOrWhiteSpace(_runtimeSessionId))
            {
                try { await _api.PostEmptyAsync($"api/runtime-capture/{Uri.EscapeDataString(_runtimeSessionId)}/stop"); }
                catch { }
                _runtimeSessionId = null;
                SyncCaptureMonitorSession(_selectedSession);
            }
            StartRuntimeButton.IsEnabled = true;
            SetRuntimeError(exception.Message);
        }
        finally
        {
            _runtimeStartInProgress = false;
        }
    }

    private RuntimeOverlayWindow ShowRuntimeOverlay(string sessionId, long? hwnd, RuntimeCaptureSource? source)
    {
        RuntimeOverlayWindow overlay;
        if (source is { Kind: "monitor" or "custom_area" })
        {
            if (source.CaptureRect is null || source.MonitorBounds is null)
                throw new InvalidOperationException("O serviço não retornou os limites físicos do monitor para posicionar o overlay.");
            overlay = RuntimeOverlayWindow.ShowForCaptureSource(_api, sessionId, source.CaptureRect,
                source.MonitorBounds, PersistRuntimeOverlayRois, _runtimeSpeechDisplayPreferences);
        }
        else
        {
            if (hwnd is not > 0) throw new InvalidOperationException("A sessão não retornou a janela do jogo para posicionar o overlay.");
            overlay = RuntimeOverlayWindow.ShowForSession(_api, sessionId, hwnd.Value,
                PersistRuntimeOverlayRois, _runtimeSpeechDisplayPreferences);
        }

        overlay.SharedOpacityChanged -= RuntimeOverlaySharedOpacityChanged;
        overlay.SharedOpacityChanged += RuntimeOverlaySharedOpacityChanged;
        RuntimeOverlaySharedOpacityChanged(overlay.OpacityPercent);
        return overlay;
    }

    private RuntimeSpeechDisplayPreferences LoadRuntimeSpeechDisplayPreferences()
    {
        try
        {
            if (File.Exists(_runtimeSpeechDisplayPreferencesPath))
                return (JsonSerializer.Deserialize<RuntimeSpeechDisplayPreferences>(
                    File.ReadAllText(_runtimeSpeechDisplayPreferencesPath)) ?? new()).Normalized();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        return new RuntimeSpeechDisplayPreferences();
    }

    private void ApplyRuntimeSpeechDisplayPreferencesToControls()
    {
        RuntimeSpeechOpacitySlider.Value = _runtimeSpeechDisplayPreferences.OpacityPercent;
        RuntimeSpeechOpacityText.Text = $"{_runtimeSpeechDisplayPreferences.OpacityPercent}%";
        RuntimeSpeechConfirmModeSelector.SelectedItem = RuntimeSpeechConfirmModeSelector.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag?.ToString() == _runtimeSpeechDisplayPreferences.AutoConfirmMode)
            ?? RuntimeSpeechConfirmModeSelector.Items.OfType<ComboBoxItem>().FirstOrDefault();
        RuntimeSpeechDurationSelector.SelectedItem = RuntimeSpeechDurationSelector.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => int.TryParse(item.Tag?.ToString(), out var seconds) &&
                                    seconds == _runtimeSpeechDisplayPreferences.DurationSeconds)
            ?? RuntimeSpeechDurationSelector.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == "5");
        UpdateRuntimeSpeechDisplayHelp();
    }

    private void RuntimeSpeechOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingRuntimeSpeechOpacity) return;
        SaveRuntimeSpeechDisplayPreferenceChanges();
    }

    private void RuntimeOverlaySharedOpacityChanged(int opacityPercent)
    {
        if (RuntimeSpeechOpacitySlider is null) return;
        opacityPercent = Math.Clamp(opacityPercent, 35, 100);
        _runtimeSpeechDisplayPreferences.OpacityPercent = opacityPercent;
        _syncingRuntimeSpeechOpacity = true;
        RuntimeSpeechOpacitySlider.Value = opacityPercent;
        RuntimeSpeechOpacityText.Text = $"{opacityPercent}%";
        _syncingRuntimeSpeechOpacity = false;
        _runtimeSpeechPreferenceSaveTimer.Stop();
        _runtimeSpeechPreferenceSaveTimer.Start();
    }

    private void RuntimeSpeechDisplaySelector_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        SaveRuntimeSpeechDisplayPreferenceChanges();

    private void SaveRuntimeSpeechDisplayPreferenceChanges()
    {
        if (RuntimeSpeechOpacitySlider is null || RuntimeSpeechConfirmModeSelector is null ||
            RuntimeSpeechDurationSelector is null) return;

        var mode = (RuntimeSpeechConfirmModeSelector.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "manual";
        var selectedDuration = (RuntimeSpeechDurationSelector.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var duration = int.TryParse(selectedDuration, out var parsedDuration) ? parsedDuration : 5;
        _runtimeSpeechDisplayPreferences = new RuntimeSpeechDisplayPreferences
        {
            OpacityPercent = (int)Math.Round(RuntimeSpeechOpacitySlider.Value),
            DurationSeconds = duration,
            AutoConfirmMode = mode
        }.Normalized();

        RuntimeSpeechOpacityText.Text = $"{_runtimeSpeechDisplayPreferences.OpacityPercent}%";
        RuntimeSpeechDurationSelector.IsEnabled = _runtimeSpeechDisplayPreferences.AutoConfirmMode == "timeout";
        UpdateRuntimeSpeechDisplayHelp();
        _runtimeSpeechPreferenceSaveTimer.Stop();
        _runtimeSpeechPreferenceSaveTimer.Start();
        _runtimeOverlay?.SetSpeechDisplaySettings(_runtimeSpeechDisplayPreferences);
    }

    private void UpdateRuntimeSpeechDisplayHelp()
    {
        var seconds = _runtimeSpeechDisplayPreferences.DurationSeconds;
        RuntimeSpeechDurationSelector.IsEnabled = _runtimeSpeechDisplayPreferences.AutoConfirmMode == "timeout";
        RuntimeSpeechConfirmHelpText.Text = _runtimeSpeechDisplayPreferences.AutoConfirmMode switch
        {
            "timeout" => $"A fala fica visível por {seconds} s e depois é aceita automaticamente, sem revisão manual.",
            "next" => "A fala atual é aceita quando uma nova fala for detectada. O texto OCR é salvo sem revisão manual.",
            _ => "Cada fala permanece visível até você confirmar, corrigir ou escolher Depois. Este é o modo padrão."
        };
    }

    private void SaveRuntimeSpeechDisplayPreferences()
    {
        try
        {
            var directory = Path.GetDirectoryName(_runtimeSpeechDisplayPreferencesPath);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            var temporaryPath = _runtimeSpeechDisplayPreferencesPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_runtimeSpeechDisplayPreferences));
            File.Move(temporaryPath, _runtimeSpeechDisplayPreferencesPath, overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static RuntimeCaptureSource? ReadRuntimeCaptureSource(JsonElement root)
    {
        var source = root.TryGetProperty("capture_source", out var direct) && direct.ValueKind == JsonValueKind.Object
            ? direct
            : root.TryGetProperty("config_json", out var config) && config.ValueKind == JsonValueKind.Object &&
              config.TryGetProperty("capture_source", out var configured) && configured.ValueKind == JsonValueKind.Object
                ? configured : default;
        return source.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<RuntimeCaptureSource>(source.GetRawText())
            : null;
    }

    private void AddRuntimeColorRule_Click(object sender, RoutedEventArgs e)
    {
        if (_runtimeCharacterColorRules.Count >= 32)
        {
            SetRuntimeError("A Captura Real aceita até 32 regras de cor por ROI.");
            return;
        }
        _runtimeCharacterColorRules.Add(new RuntimeCharacterColorRule());
        RuntimeErrorText.Visibility = Visibility.Collapsed;
    }

    private void RemoveRuntimeColorRule_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RuntimeCharacterColorRule rule })
            _runtimeCharacterColorRules.Remove(rule);
    }

    private async void CalibrateRuntime_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_runtimeSessionId))
        {
            SetRuntimeError("Inicie uma captura real antes de calibrar a ROI.");
            return;
        }

        var consent = MessageBox.Show(Window.GetWindow(this),
            "A calibração enviará até três frames recentes do jogo ao modelo de IA configurado no DubSync. " +
            "O modelo retorna uma sugestão de posição para a primeira ROI. Deseja autorizar o envio?",
            "Autorizar calibração por IA", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (consent != MessageBoxResult.Yes) return;

        CalibrateRuntimeButton.IsEnabled = false;
        RuntimeStateText.Text = "Analisando até três frames para sugerir a ROI…";
        try
        {
            var sessionId = _runtimeSessionId;
            var result = await _api.PostAsync(
                $"api/runtime-capture/{Uri.EscapeDataString(sessionId)}/calibrate",
                new { consent_to_send_frames = true });
            var suggestion = result.TryGetProperty("suggested_region", out var suggestionValue)
                ? suggestionValue : default;
            if (suggestion.ValueKind != JsonValueKind.Object)
            {
                var notes = ReadString(result, "notes");
                var samples = ReadCalibrationSamples(result);
                MessageBox.Show(Window.GetWindow(this),
                    "A IA não encontrou uma posição nova para a legenda." +
                    (string.IsNullOrWhiteSpace(notes) ? "" : $"\n\nObservação: {notes}") +
                    (string.IsNullOrWhiteSpace(samples) ? "" : $"\n\nAmostras: {samples}"),
                    "Calibração concluída", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var x = ReadDouble(suggestion, "x");
            var y = ReadDouble(suggestion, "y");
            var width = ReadDouble(suggestion, "width");
            var height = ReadDouble(suggestion, "height");
            var notesText = ReadString(result, "notes");
            var sampleText = ReadCalibrationSamples(result);
            var detail = $"Posição sugerida: X {x:P1}, Y {y:P1}, largura {width:P1}, altura {height:P1}." +
                         (string.IsNullOrWhiteSpace(sampleText) ? "" : $"\n\nTextos vistos: {sampleText}") +
                         (string.IsNullOrWhiteSpace(notesText) ? "" : $"\n\nObservação: {notesText}");
            if (MessageBox.Show(Window.GetWindow(this),
                    $"A calibração terminou. Aplicar a sugestão somente à primeira ROI? As outras áreas serão mantidas.\n\n{detail}",
                    "Aplicar ROI sugerida", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            if (x < 0 || y < 0 || width <= 0 || height <= 0 || x + width > 1.000001 || y + height > 1.000001)
                throw new InvalidOperationException("A sugestão da IA ficou fora dos limites da tela e não foi aplicada.");

            var status = await _api.GetRuntimeStatusAsync(sessionId);
            if (!status.TryGetProperty("regions", out var currentRegions) || currentRegions.ValueKind != JsonValueKind.Array || currentRegions.GetArrayLength() == 0)
                throw new InvalidOperationException("A sessão não retornou ROIs ativas para atualizar.");
            var regionsNode = System.Text.Json.Nodes.JsonNode.Parse(currentRegions.GetRawText())?.AsArray()
                ?? throw new InvalidOperationException("A lista de ROIs não pôde ser lida.");
            var firstRegion = regionsNode[0]?.AsObject()
                ?? throw new InvalidOperationException("A primeira ROI está vazia.");
            var oldX = firstRegion["x"]?.GetValue<double>() ?? 0;
            var oldY = firstRegion["y"]?.GetValue<double>() ?? 0;
            firstRegion["x"] = x;
            firstRegion["y"] = y;
            firstRegion["width"] = width;
            firstRegion["height"] = height;
            if (firstRegion["speaker_region"] is System.Text.Json.Nodes.JsonObject speakerRegion)
            {
                var speakerX = speakerRegion["x"]?.GetValue<double>() ?? oldX;
                var speakerY = speakerRegion["y"]?.GetValue<double>() ?? oldY;
                var speakerWidth = speakerRegion["width"]?.GetValue<double>() ?? 0;
                var speakerHeight = speakerRegion["height"]?.GetValue<double>() ?? 0;
                speakerRegion["x"] = Math.Clamp(speakerX + x - oldX, 0, Math.Max(0, 1 - speakerWidth));
                speakerRegion["y"] = Math.Clamp(speakerY + y - oldY, 0, Math.Max(0, 1 - speakerHeight));
            }

            await _api.PutAsync($"api/runtime-capture/{Uri.EscapeDataString(sessionId)}/regions", new { regions = regionsNode });
            RuntimeErrorText.Visibility = Visibility.Collapsed;
            MessageBox.Show(Window.GetWindow(this), "A sugestão foi aplicada à primeira ROI. A faixa sobre o jogo já exibe a nova posição.",
                "ROI atualizada", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            SetRuntimeError(exception.Message);
            RuntimeStateText.Text = "Não foi possível concluir a calibração";
        }
        finally
        {
            await RefreshRuntimeStatusAsync();
        }
    }

    private static string ReadCalibrationSamples(JsonElement result)
    {
        if (!result.TryGetProperty("samples", out var samples) || samples.ValueKind != JsonValueKind.Array) return "";
        return string.Join(" · ", samples.EnumerateArray()
            .Select(sample => ReadString(sample, "text"))
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Take(3));
    }

    private async void PauseRuntimeCapture_Click(object sender, RoutedEventArgs e)
    {
        if (_runtimeSessionId is null) return;
        await ChangeRuntimeStateAsync("pause");
    }

    private async void ResumeRuntimeCapture_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_runtimeSessionId)) return;
        var sessionId = _runtimeSessionId;
        var needsSourceRebind = _runtimeNeedsSourceRebind;
        var needsWindowRebind = _runtimeNeedsWindowRebind;
        JsonElement status;
        try
        {
            status = await _api.GetRuntimeStatusAsync(sessionId);
            if (status.TryGetProperty("needs_window_rebind", out var rebindValue) &&
                rebindValue.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                needsWindowRebind = rebindValue.GetBoolean();
                _runtimeNeedsWindowRebind = needsWindowRebind;
            }
            if (status.TryGetProperty("needs_source_rebind", out var sourceRebindValue) &&
                sourceRebindValue.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                needsSourceRebind = sourceRebindValue.GetBoolean();
                _runtimeNeedsSourceRebind = needsSourceRebind;
            }
        }
        catch (Exception exception)
        {
            SetRuntimeError($"Não foi possível verificar o estado salvo da sessão: {exception.Message}. Nenhum dado foi alterado.");
            UpdateRuntimeResumeControls();
            return;
        }

        var savedSource = ReadRuntimeCaptureSource(status) ?? _runtimeSavedCaptureSource ??
                          ReadRuntimeCaptureSource(_runtimeResumeSession?.Config ?? default);
        var sourceKind = savedSource?.Kind is "monitor" or "custom_area" ? savedSource.Kind : "window";
        // Reconnecting a previous window-based session now uses the automatically detected display.
        if (needsSourceRebind && sourceKind == "window")
            sourceKind = "monitor";
        _runtimeCaptureSourceKind = sourceKind;

        var selectedWindow = GameWindowSelector.SelectedItem as RuntimeWindow;
        var selectedMonitor = RuntimeMonitorSelector.SelectedItem as RuntimeMonitor;
        if (needsSourceRebind && selectedMonitor is null)
        {
            SetRuntimeError("Não encontrei uma tela compatível para retomar. Atualize a detecção; o checkpoint e as falas salvas continuam intactos.");
            UpdateRuntimeResumeControls();
            return;
        }

        long? targetHwnd = null;
        int? targetMonitorIndex = null;
        string targetWindowText;
        if (sourceKind == "window" && needsSourceRebind)
        {
            targetHwnd = selectedWindow!.Handle;
            targetWindowText = $"{selectedWindow.Title} · {selectedWindow.ProcessName}";
        }
        else if (sourceKind == "window")
        {
            var savedHwnd = ReadRuntimeHwnd(status) ?? ReadRuntimeHwnd(_runtimeResumeSession?.Config);
            if (savedHwnd is null || !IsWindow(new IntPtr(savedHwnd.Value)))
            {
                SetRuntimeError("A janela original da sessão não está mais aberta. O checkpoint e os eventos foram preservados; reabra o jogo ou use uma sessão separada.");
                UpdateRuntimeResumeControls();
                return;
            }
            targetHwnd = savedHwnd.Value;
            var statusWindow = status.TryGetProperty("window", out var activeWindow) && activeWindow.ValueKind == JsonValueKind.Object
                ? activeWindow
                : status.TryGetProperty("runtime_window", out var runtimeWindow) ? runtimeWindow : default;
            var statusTitle = ReadString(statusWindow, "title");
            var statusProcess = ReadString(statusWindow, "process_name");
            targetWindowText = string.Join(" · ", new[]
            {
                string.IsNullOrWhiteSpace(statusTitle) ? _runtimeSavedWindowTitle : statusTitle,
                string.IsNullOrWhiteSpace(statusProcess) ? _runtimeSavedProcessName : statusProcess
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
            if (string.IsNullOrWhiteSpace(targetWindowText)) targetWindowText = $"HWND {targetHwnd}";
        }
        else
        {
            targetMonitorIndex = needsSourceRebind ? selectedMonitor!.MonitorIndex : savedSource?.MonitorIndex;
            if (targetMonitorIndex is null)
            {
                SetRuntimeError("A sessão não contém a tela salva. O checkpoint foi preservado; atualize a detecção automática.");
                UpdateRuntimeResumeControls();
                return;
            }
            targetWindowText = needsSourceRebind ? selectedMonitor!.Label :
                (string.IsNullOrWhiteSpace(savedSource?.MonitorLabel) ? $"Monitor {targetMonitorIndex}" : savedSource.MonitorLabel);
        }

        var checkpointTime = _runtimeCheckpointSourceTime
            ?? _runtimeResumeSession?.RuntimeCheckpoint?.SourceTime
            ?? _runtimeResumeSession?.CurrentSourceTime
            ?? _runtimeResumeSession?.SourceStart;
        var frames = _runtimeResumeSession?.RuntimeCheckpoint?.FramesAnalyzed
            ?? _runtimeResumeSession?.Progress?.FramesAnalyzed;
        var events = _runtimeResumeSession?.RuntimeCheckpoint?.EventsCreated
            ?? _runtimeResumeSession?.Progress?.EventsCreated;
        var savedWindow = string.Join(" · ", new[] { _runtimeSavedWindowTitle, _runtimeSavedProcessName }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        var previousWindowText = sourceKind == "window"
            ? string.IsNullOrWhiteSpace(savedWindow) ? "não informado" : savedWindow
            : string.IsNullOrWhiteSpace(savedSource?.MonitorLabel) ? $"Monitor {savedSource?.MonitorIndex}" : savedSource.MonitorLabel;
        var prompt = $"Sessão: {sessionId}\n" +
                     $"Ponto salvo: {(checkpointTime is { } time ? FormatTime(time) : "não informado")}\n" +
                     $"Fonte salva: {previousWindowText}\n" +
                     $"Fonte que será usada: {targetWindowText}\n" +
                     $"Progresso salvo: {frames?.ToString("N0") ?? "—"} frames · {events?.ToString("N0") ?? "—"} falas\n\n" +
                     (needsSourceRebind
                         ? sourceKind == "custom_area"
                             ? "A captura será reconectada à tela detectada automaticamente; o recorte salvo será validado de novo. "
                             : "A captura será reconectada à tela detectada automaticamente e continuará do checkpoint. "
                         : "A captura será retomada na mesma fonte da sessão em memória; a seleção dos combos não altera o destino original. ") +
                     "Falas, imagens e checkpoint existentes serão preservados. " +
                     "Capturas de tela do jogo durante o período em que o DubSync esteve fechado não podem ser recuperadas.\n\nDeseja continuar?";
        if (MessageBox.Show(Window.GetWindow(this), prompt, "Confirmar retomada da Captura Real",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        ResumeRuntimeButton.IsEnabled = false;
        RuntimeStateText.Text = "Reconectando à tela detectada e retomando do ponto salvo…";
        RuntimeErrorText.Visibility = Visibility.Collapsed;
        try
        {
            JsonElement resumeResponse = default;
            if (needsSourceRebind)
                resumeResponse = await _api.ResumeRuntimeCaptureAsync(sessionId, sourceKind, targetHwnd, targetMonitorIndex);
            else
                await _api.PostEmptyAsync($"api/runtime-capture/{Uri.EscapeDataString(sessionId)}/resume");
            _runtimeNeedsWindowRebind = false;
            _runtimeNeedsSourceRebind = false;
            _runtimeRequireExplicitWindowSelection = false;
            _runtimeRequireExplicitSourceSelection = false;
            _runtimeResumeAvailable = false;
            _runtimeResumeSession = null;
            _runtimeState = "running";
            _runtimeSavedCaptureSource = ReadRuntimeCaptureSource(resumeResponse) ?? savedSource;
            if (RuntimeSourceSelector.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == sourceKind) is { } sourceItem)
                RuntimeSourceSelector.SelectedItem = sourceItem;
            RuntimeSourceStatusText.Text = $"Capturando automaticamente: {targetWindowText}";
            RuntimeRecoveryPanel.Visibility = Visibility.Collapsed;
            SyncCaptureMonitorSession();
            if (needsSourceRebind) _runtimeOverlay?.Close();
            _runtimeOverlay = ShowRuntimeOverlay(sessionId, targetHwnd, _runtimeSavedCaptureSource);
            _runtimeOverlay.SetCompactMode(true);
            CompactRuntimeButton.Content = "▤  Mostrar todas as ferramentas";
            _runtimeOverlay.BeginRegionEditing();
            _runtimePollTimer.Start();
            await RefreshRuntimeStatusAsync();
            await RefreshSessionsAsync(false, sessionId);
        }
        catch (Exception exception)
        {
            SetRuntimeError(exception.Message);
            UpdateRuntimeResumeControls();
        }
    }

    private void UpdateRuntimeResumeControls()
    {
        if (ResumeRuntimeButton is null) return;
        var hasSource = !_runtimeNeedsSourceRebind || RuntimeMonitorSelector?.SelectedItem is RuntimeMonitor;
        var canResume = !string.IsNullOrWhiteSpace(_runtimeSessionId) &&
                        (!_runtimeNeedsSourceRebind || hasSource) &&
                        (_runtimeResumeAvailable || _runtimeState == "paused");
        ResumeRuntimeButton.IsEnabled = canResume;
        ResumeRuntimeButton.Content = _runtimeCheckpointSourceTime is { } time
            ? $"▶  Retomar de {FormatTime(time)}"
            : "▶  Retomar bloco salvo";
        ResumeRuntimeButton.ToolTip = _runtimeNeedsSourceRebind
            ? _runtimeNeedsWindowRebind
                ? "Selecione explicitamente uma janela atual; a confirmação preserva os dados salvos se você cancelar."
                : "Selecione explicitamente o monitor salvo; a área será validada novamente antes de retomar."
            : "A retomada usa a fonte original salva no job; a seleção dos combos não altera o destino.";
    }

    private async Task ChangeRuntimeStateAsync(string action)
    {
        try
        {
            await _api.PostEmptyAsync($"api/runtime-capture/{Uri.EscapeDataString(_runtimeSessionId!)}/{action}");
            await RefreshRuntimeStatusAsync();
        }
        catch (Exception exception) { SetRuntimeError(exception.Message); }
    }

    private async void StopRuntimeCapture_Click(object sender, RoutedEventArgs e)
    {
        if (_runtimeSessionId is null) return;
        try
        {
            await _api.PostEmptyAsync($"api/runtime-capture/{Uri.EscapeDataString(_runtimeSessionId)}/stop");
            RuntimeStateText.Text = "Salvando a fala atual e encerrando…";
            _runtimePollTimer.Start();
            await RefreshRuntimeStatusAsync();
        }
        catch (Exception exception) { SetRuntimeError(exception.Message); }
    }

    private async Task RefreshRuntimeStatusAsync()
    {
        if (_runtimeRefreshing || string.IsNullOrWhiteSpace(_runtimeSessionId)) return;
        _runtimeRefreshing = true;
        try
        {
            var status = await _api.GetRuntimeStatusAsync(_runtimeSessionId);
            var state = ReadString(status, "state");
            _runtimeState = state;
            var progress = status.TryGetProperty("progress", out var progressValue) ? progressValue : default;
            var stage = ReadString(progress, "activity_message");
            var frames = ReadInt(progress, "frames_analyzed");
            var ocr = ReadInt(progress, "ocr_calls");
            var events = ReadInt(progress, "events_created");
            var checkpoint = status.TryGetProperty("checkpoint", out var checkpointValue) && checkpointValue.ValueKind == JsonValueKind.Object
                ? checkpointValue
                : status.TryGetProperty("runtime_checkpoint", out var runtimeCheckpointValue) ? runtimeCheckpointValue : default;
            var sessionRecoverable = ReadBoolean(status, "runtime_resume_available") || ReadBoolean(status, "recoverable");
            _runtimeResumeAvailable = sessionRecoverable || state == "paused" ||
                                      _runtimeResumeSession?.RuntimeResumeAvailable == true;
            if (status.TryGetProperty("needs_window_rebind", out var needsRebindValue))
                _runtimeNeedsWindowRebind = needsRebindValue.ValueKind == JsonValueKind.True;
            if (status.TryGetProperty("needs_source_rebind", out var needsSourceRebindValue))
                _runtimeNeedsSourceRebind = needsSourceRebindValue.ValueKind == JsonValueKind.True;
            var source = ReadRuntimeCaptureSource(status);
            if (source is not null)
            {
                _runtimeSavedCaptureSource = source;
                _runtimeCaptureSourceKind = source.Kind is "monitor" or "custom_area" ? source.Kind : "window";
            }
            _runtimeCheckpointSourceTime = ReadNullableDouble(checkpoint, "source_time")
                ?? _runtimeResumeSession?.RuntimeCheckpoint?.SourceTime
                ?? ReadNullableDouble(status, "current_source_time");
            if (ReadInt(checkpoint, "frames_analyzed") is var savedFrames && savedFrames > 0 && frames == 0) frames = savedFrames;
            if (ReadInt(checkpoint, "events_created") is var savedEvents && savedEvents > 0 && events == 0) events = savedEvents;
            var framesDropped = ReadInt(progress, "frames_dropped");
            var detectionMs = ReadNullableDouble(progress, "detection_ms_avg");
            var ocrMs = ReadNullableDouble(progress, "ocr_ms_avg");
            var analysisFps = ReadDouble(status, "analysis_fps");
            if (analysisFps <= 0) analysisFps = ReadDouble(status, "fps");
            var captureFps = ReadDouble(status, "capture_fps");
            if (captureFps <= 0) captureFps = analysisFps;
            var analysisActual = ReadNullableDouble(status, "analysis_fps_actual");
            var captureActual = ReadNullableDouble(status, "capture_fps_actual");
            var cpuPercent = ReadNullableDouble(status, "cpu_percent");
            var gpuPercent = ReadNullableDouble(status, "gpu_percent");
            var memoryMb = ReadNullableDouble(status, "memory_mb");
            var statusWindow = status.TryGetProperty("window", out var currentWindow) && currentWindow.ValueKind == JsonValueKind.Object
                ? currentWindow
                : status.TryGetProperty("runtime_window", out var savedWindow) ? savedWindow : default;
            var title = ReadString(statusWindow, "title");
            if (!string.IsNullOrWhiteSpace(title)) _runtimeSavedWindowTitle = title;
            var processName = ReadString(statusWindow, "process_name");
            if (!string.IsNullOrWhiteSpace(processName)) _runtimeSavedProcessName = processName;
            var sourceLabel = string.IsNullOrWhiteSpace(title) ? _runtimeSavedCaptureSource?.MonitorLabel : title;
            RuntimeStateText.Text = $"{RuntimeStateLabel(state)}{(string.IsNullOrWhiteSpace(sourceLabel) ? "" : " · " + sourceLabel)}";
            RuntimeStatsText.Text = string.IsNullOrWhiteSpace(stage)
                ? $"{frames:N0} quadros analisados · {ocr:N0} OCR · {events:N0} falas"
                : $"{stage} · {frames:N0} quadros analisados · {ocr:N0} OCR · {events:N0} falas";
            RuntimeFpsText.Text = captureFps > 0 && analysisFps > 0
                ? $"Alvo: Captura {captureFps:0.#} · Análise {analysisFps:0.#} FPS"
                : "Alvo: Captura — · Análise — FPS";
            RuntimeCaptureActualMetric.Text = FormatMetric(captureActual, "FPS");
            RuntimeAnalysisActualMetric.Text = FormatMetric(analysisActual, "FPS");
            RuntimeDetectionMetric.Text = FormatMetric(detectionMs, "ms", "0.00");
            RuntimeOcrMetric.Text = FormatMetric(ocrMs, "ms", "0.0");
            RuntimeCpuMetric.Text = FormatMetric(cpuPercent, "%");
            RuntimeGpuMetric.Text = FormatMetric(gpuPercent, "%");
            RuntimeMemoryMetric.Text = FormatMetric(memoryMb, "MB");
            RuntimeDroppedMetric.Text = framesDropped.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
            var active = state is "preparing" or "running" or "paused" or "stopping";
            RuntimeProgress.IsIndeterminate = state is "preparing" or "running" or "pausing" or "stopping";
            RuntimeProgress.Value = state == "complete" ? 100 : 0;
            PauseRuntimeButton.IsEnabled = state == "running";
            StopRuntimeButton.IsEnabled = state is "preparing" or "running" or "pausing" or "paused";
            CalibrateRuntimeButton.IsEnabled = state is "running" or "paused";
            AdjustRuntimeRoiButton.IsEnabled = active && _runtimeOverlay is { IsLoaded: true };
            CompactRuntimeButton.IsEnabled = active && _runtimeOverlay is { IsLoaded: true };
            if (_runtimeOverlay is not null)
                CompactRuntimeButton.Content = _runtimeOverlay.IsCompactMode
                    ? "▤  Mostrar todas as ferramentas"
                    : "▤  Ativar barra compacta no jogo";
            StartRuntimeButton.IsEnabled = !active;
            StartRuntimeButton.Content = _runtimeResumeAvailable
                ? "◎  Iniciar nova sessão"
                : "▶  Iniciar captura e posicionar área";
            StartRuntimeButton.ToolTip = _runtimeResumeAvailable
                ? "Cria outra sessão sem apagar o checkpoint, as falas ou as imagens da sessão salva."
                : null;
            RuntimeRecoveryPanel.Visibility = _runtimeResumeAvailable ? Visibility.Visible : Visibility.Collapsed;
            if (_runtimeResumeAvailable)
            {
                var savedAt = _runtimeCheckpointSourceTime is { } sourceTime ? FormatTime(sourceTime) : "ponto salvo";
                var priorWindow = string.Join(" · ", new[] { _runtimeSavedWindowTitle, _runtimeSavedProcessName }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
                RuntimeRecoveryText.Text = $"Sessão {_runtimeSessionId} · {savedAt}. " +
                    (string.IsNullOrWhiteSpace(priorWindow) ? "Janela anterior não informada. " : $"Janela anterior: {priorWindow}. ") +
                    (_runtimeNeedsSourceRebind
                        ? _runtimeNeedsWindowRebind
                            ? "Selecione explicitamente a janela atual do jogo para retomar; cancelar preserva esta sessão e as falas/imagens já gravadas. "
                            : "Selecione explicitamente o monitor atual para retomar; a área salva será validada; cancelar preserva esta sessão e as falas/imagens já gravadas. "
                        : "A retomada usará a fonte original enquanto esta sessão permanecer em memória; cancelar preserva esta sessão e as falas/imagens já gravadas. ") +
                    "Iniciar uma nova sessão não apaga esta.";
            }
            UpdateRuntimeResumeControls();
            if (state is "complete" or "failed" or "stopped" or "runtime_interrupted") _runtimePollTimer.Stop();
            else if (!_runtimePollTimer.IsEnabled) _runtimePollTimer.Start();

            RuntimeErrorText.Visibility = Visibility.Collapsed;
            await RefreshRuntimeRoiPreviewAsync();
            if (_selectedSession?.SessionId == _runtimeSessionId &&
                (_captureEvents.Count != events ||
                 DateTimeOffset.UtcNow - _lastRuntimeTimelineRefreshAt >= TimeSpan.FromSeconds(5)))
            {
                await RefreshPlaybackEventsAsync(_selectedSession, forceRefresh: true);
                _lastRuntimeTimelineRefreshAt = DateTimeOffset.UtcNow;
            }
        }
        catch (Exception exception)
        {
            if (RuntimeStateText is not null) RuntimeStateText.Text = "Sem resposta da sessão de captura";
            SetRuntimeError(exception.Message);
            UpdateRuntimeResumeControls();
            if (_runtimeResumeAvailable) _runtimePollTimer.Stop();
        }
        finally { _runtimeRefreshing = false; }
    }

    private async Task RefreshRuntimeRoiPreviewAsync()
    {
        if (string.IsNullOrWhiteSpace(_runtimeSessionId) || DateTimeOffset.UtcNow - _lastRuntimePreviewAt < TimeSpan.FromSeconds(2)) return;
        _lastRuntimePreviewAt = DateTimeOffset.UtcNow;
        try
        {
            var imageBytes = await _api.GetRuntimePreviewAsync(_runtimeSessionId);
            if (imageBytes is null || imageBytes.Length == 0)
            {
                RuntimeRoiPreview.Source = null;
                RuntimeRoiPreview.Visibility = Visibility.Collapsed;
                RuntimeRoiPreviewPlaceholder.Text = "Sem quadro ou ROI adequada. Use uma ROI de diálogo menor que a tela inteira para visualizar só a legenda.";
                RuntimeRoiPreviewPlaceholder.Visibility = Visibility.Visible;
                return;
            }

            using var stream = new MemoryStream(imageBytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 720;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            RuntimeRoiPreview.Source = bitmap;
            RuntimeRoiPreview.Visibility = Visibility.Visible;
            RuntimeRoiPreviewPlaceholder.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // A prévia é auxiliar: falha nela não deve interromper métricas, eventos ou controles da sessão.
            if (RuntimeRoiPreview.Source is null)
            {
                RuntimeRoiPreviewPlaceholder.Text = "A prévia da ROI está indisponível; a captura continua normalmente.";
                RuntimeRoiPreviewPlaceholder.Visibility = Visibility.Visible;
            }
        }
    }

    private static string RuntimeStateLabel(string state) => state switch
    {
        "preparing" => "Preparando captura…",
        "running" => "Capturando e analisando legendas",
        "pausing" => "Finalizando análise do quadro atual…",
        "paused" => "Captura pausada",
        "runtime_interrupted" => "Sessão interrompida · ponto salvo para retomar",
        "stopping" => "Salvando a fala atual…",
        "complete" => "Captura encerrada",
        "failed" => "Falha na captura",
        "stopped" => "Captura interrompida",
        _ => string.IsNullOrWhiteSpace(state) ? "Aguardando início" : state
    };

    private static string ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private static long? ReadRuntimeHwnd(JsonElement? element)
    {
        if (element is not JsonElement json || json.ValueKind != JsonValueKind.Object) return null;
        var direct = ReadHwndProperty(json);
        if (direct.HasValue) return direct;
        foreach (var name in new[] { "window", "runtime_window", "config_json", "config" })
        {
            if (!json.TryGetProperty(name, out var child) || child.ValueKind != JsonValueKind.Object) continue;
            var nested = ReadHwndProperty(child);
            if (nested.HasValue) return nested;
        }
        return null;
    }

    private static long? ReadHwndProperty(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("hwnd", out var hwnd)) return null;
        if (hwnd.TryGetInt64(out var number)) return number;
        return hwnd.ValueKind == JsonValueKind.String && long.TryParse(hwnd.GetString(),
            System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out number)
            ? number : null;
    }

    private static int ReadInt(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.TryGetInt32(out var number)
            ? number : 0;

    private static bool ReadBoolean(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        (value.ValueKind is JsonValueKind.True or JsonValueKind.False) && value.GetBoolean();

    private static double ReadDouble(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.TryGetDouble(out var number)
            ? number : 0;

    private static double? ReadNullableDouble(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.TryGetDouble(out var number)
            ? number : null;

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hwnd);

    private static string FormatMetric(double? value, string unit, string format = "0.#") => value is { } number && double.IsFinite(number)
        ? $"{number.ToString(format, System.Globalization.CultureInfo.InvariantCulture)} {unit}" : $"— {unit}";

    private void SetRuntimeError(string message)
    {
        RuntimeErrorText.Text = message;
        RuntimeErrorText.Visibility = Visibility.Visible;
        _runtimeSetupOverlay?.SetStatusMessage(message);
    }

    private async Task RefreshSessionsAsync(bool showFailure, string? preferSessionId = null)
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var oldSelectedId = _selectedSession?.SessionId;
            var items = (await _api.GetSessionsAsync(_project.ProjectId))
                .Where(item => string.IsNullOrWhiteSpace(item.ProjectVideoId)
                    || !_deletedProjectVideoIds.Contains(item.ProjectVideoId)).ToList();
            var selectedId = preferSessionId ?? oldSelectedId ?? _captureTimelinePreferences.LastSessionId;
            _sessions.Clear();
            foreach (var item in items) _sessions.Add(item);
            SessionSummaryText.Text = _sessions.Count == 0
                ? "Nenhum bloco foi capturado neste projeto ainda."
                : $"{_sessions.Count} sessão(ões) · dados carregados da API do projeto";

            var nextSelectedSession = _sessions.FirstOrDefault(item => item.SessionId == selectedId) ?? _sessions.FirstOrDefault();
            if (_selectedSession?.SessionId != nextSelectedSession?.SessionId)
                SaveCaptureTimelinePreferences();
            _selectedSession = nextSelectedSession;
            if (!string.IsNullOrWhiteSpace(_selectedSession?.ProjectVideoId))
                _selectedProjectVideoId = _selectedSession.ProjectVideoId;
            SessionList.SelectedItem = _selectedSession;
            await RefreshProjectVideoOptionsAsync();
            SyncCaptureMonitorSession(_selectedSession);
            if (_selectedSession?.SessionId != oldSelectedId)
                ApplySessionSourceMode(_selectedSession);
            UpdateSelectedSession(blockChanged: _selectedSession?.SessionId != oldSelectedId);
            await RefreshCaptureVideoPlanAsync();
            if (_selectedSession is not null) await RefreshPlaybackEventsAsync(_selectedSession);
            else ClearPlaybackEvents();
            if (_selectedSession is not null && _selectedSession.SourceType != "game")
            {
                var needsPreview = _selectedSession.SourceType == "youtube"
                    ? _selectedSession.ReadyForCalibration && _previewSessionId != _selectedSession.SessionId
                    : _previewSessionId != _selectedSession.SessionId || PreviewImage.Source is null;
                if (needsPreview) await PreviewSessionSourceAsync(_selectedSession,
                    atBlockStart: _selectedSession.SessionId != oldSelectedId);
            }
            if (_sessions.Any(session => session.IsRunning) && _loaded) _pollTimer.Start();
        }
        catch (Exception exception)
        {
            if (showFailure) SetError(exception.Message);
            SessionSummaryText.Text = "Não foi possível consultar as sessões do projeto.";
        }
        finally { _refreshing = false; }
    }

    private async void SessionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingProjectVideoSelector) return;
        var previousId = _selectedSession?.SessionId;
        var nextSession = SessionList.SelectedItem as CaptureSession;
        if (previousId != nextSession?.SessionId)
            SaveCaptureTimelinePreferences();
        _selectedSession = nextSession;
        if (!string.IsNullOrWhiteSpace(nextSession?.ProjectVideoId))
            _selectedProjectVideoId = nextSession.ProjectVideoId;
        SyncProjectVideoSelectorToSelectedSession();
        SyncCaptureMonitorSession(_selectedSession);
        UpdateSelectedSession(blockChanged: _selectedSession?.SessionId != previousId);
        if (_refreshing) return;
        await RefreshCaptureVideoPlanAsync();
        if (_selectedSession?.SessionId != previousId)
            ApplySessionSourceMode(_selectedSession);
        if (_selectedSession is not null)
        {
            await RefreshPlaybackEventsAsync(_selectedSession);
            if (_selectedSession.SourceType != "game")
                await PreviewSessionSourceAsync(_selectedSession, atBlockStart: true);
        }
        else ClearPlaybackEvents();
    }

    private void ApplySessionSourceMode(CaptureSession? session)
    {
        if (session is null) return;
        if (session.SourceType == "youtube")
        {
            SetVideoSourceMode(youtube: true);
            var url = ReadString(session.Config, "url");
            YoutubeUrlInput.Text = string.IsNullOrWhiteSpace(url) ? session.SourceUri : url;
            StartInput.Text = session.SourceStart.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            BlockMinutesInput.Text = (session.RequestedDuration / 60).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            LanguageInput.Text = session.Language;
        }
        else if (session.SourceType == "file")
        {
            SetVideoSourceMode(youtube: false);
            var path = GetSessionVideoPath(session);
            if (!string.IsNullOrWhiteSpace(path)) FilePathInput.Text = path;
            StartInput.Text = session.SourceStart.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            BlockMinutesInput.Text = (session.RequestedDuration / 60).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            LanguageInput.Text = session.Language;
        }
    }

    private async void ProjectVideoSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingProjectVideoSelector || _refreshing || ProjectVideoSelector.SelectedItem is not ProjectVideoOption option)
            return;
        _selectedProjectVideoId = option.ProjectVideoId;
        if (option.PreferredSession is { } preferred)
        {
            if (_selectedSession?.SessionId == preferred.SessionId) return;
            var session = _sessions.FirstOrDefault(item => item.SessionId == preferred.SessionId);
            if (session is not null) SessionList.SelectedItem = session;
            return;
        }
        await LoadProjectVideoWithoutSessionsAsync(option);
    }

    private async void DeleteProjectVideo_Click(object sender, RoutedEventArgs e)
    {
        if (ProjectVideoSelector.SelectedItem is not ProjectVideoOption option) return;
        var kind = option.Video.SourceType == "game" ? "análise de Captura Real" : "vídeo";
        var blocks = option.Video.BlocksTotal;
        var captions = option.Video.EventsTotal;
        var message = $"Excluir definitivamente esta {kind}?\n\n{option.Title}\n\n" +
                      $"Serão apagados {blocks} bloco(s), {captions} legenda(s), revisões e dados de dublagem exclusivos desta parte. " +
                      "Outras partes e arquivos de vídeo originais do computador serão preservados.\n\n" +
                      "Esta ação não pode ser desfeita.";
        if (MessageBox.Show(Window.GetWindow(this), message, "Excluir vídeo e dados",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        try
        {
            SetBusy(true, $"Excluindo {option.Title}…");
            var result = await _api.DeleteProjectVideoAsync(_project.ProjectId, option.ProjectVideoId);
            _deletedProjectVideoIds.Add(option.ProjectVideoId);
            foreach (var session in _sessions.Where(item => item.ProjectVideoId == option.ProjectVideoId).ToList())
                _sessions.Remove(session);
            if (_selectedSession?.ProjectVideoId == option.ProjectVideoId)
            {
                _selectedSession = null;
                SessionList.SelectedItem = null;
                SyncCaptureMonitorSession(null);
                ClearPlaybackEvents();
            }
            _projectVideoOptions.Remove(option);
            var nextOption = _projectVideoOptions.FirstOrDefault();
            _selectedProjectVideoId = nextOption?.ProjectVideoId;
            _syncingProjectVideoSelector = true;
            ProjectVideoSelector.SelectedItem = nextOption;
            DeleteProjectVideoButton.IsEnabled = nextOption is not null;
            _syncingProjectVideoSelector = false;
            await RefreshProjectVideoOptionsAsync();
            await RefreshSessionsAsync(showFailure: true);
            if (_selectedSession is null && ProjectVideoSelector.SelectedItem is ProjectVideoOption next)
                await LoadProjectVideoWithoutSessionsAsync(next);
            if (result.TryGetProperty("cleanup_errors", out var cleanup) && cleanup.ValueKind == JsonValueKind.Array
                && cleanup.GetArrayLength() > 0)
            {
                SetError($"{option.Title} saiu do projeto, mas alguns arquivos não puderam ser removidos: " +
                         string.Join("; ", cleanup.EnumerateArray().Select(item => item.GetString())));
            }
            else
            {
                SetStatus($"{option.Title} e seus dados foram excluídos.");
                ClearError();
            }
        }
        catch (Exception exception) { SetError(exception.Message); }
        finally { SetBusy(false); }
    }

    private async Task LoadProjectVideoWithoutSessionsAsync(ProjectVideoOption option)
    {
        var previousId = _selectedSession?.SessionId;
        _selectedProjectVideoId = option.ProjectVideoId;
        _syncingProjectVideoSelector = true;
        SessionList.SelectedItem = null;
        _syncingProjectVideoSelector = false;
        _selectedSession = null;
        SyncCaptureMonitorSession(null);
        if (option.Video.SourceType == "game")
        {
            VideoDurationText.Text = $"{option.Title} · {option.Video.EventsTotal} legendas salvas. Selecione uma fala na linha do tempo para revisar.";
        }
        else if (option.Video.SourceType == "youtube")
        {
            SetVideoSourceMode(youtube: true);
            YoutubeUrlInput.Text = option.Video.SourceUri;
            YoutubeSourceStatusText.Text = "Esta parte ainda não tem sessão de download. Prepare o vídeo para carregar a prévia.";
            VideoDurationText.Text = "Duração disponível após preparar o vídeo do YouTube.";
        }
        else
        {
            SetVideoSourceMode(youtube: false);
            FilePathInput.Text = option.Video.SourceUri;
            StartInput.Text = "0";
            BlockMinutesInput.Text = Math.Clamp(option.Video.BlockDurationSeconds / 60, 1, 240)
                .ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            LanguageInput.Text = _project.CaptureLanguage;
            VideoDurationText.Text = option.Video.DurationSeconds is { } seconds
                ? $"Vídeo {option.Video.SequenceNumber} · {FormatTime(seconds)} · pronto para capturar."
                : "Vídeo local pronto para capturar.";
        }
        UpdateSelectedSession(blockChanged: previousId is not null);
        await RefreshCaptureVideoPlanAsync();
        ClearPlaybackEvents();
        if (option.Video.SourceType == "file") await PreviewSourceAsync();
    }

    private async Task RefreshProjectVideoOptionsAsync()
    {
        if (ProjectVideoSelector.IsDropDownOpen) return;
        var selectedVideoId = _selectedSession?.ProjectVideoId;
        if (string.IsNullOrWhiteSpace(selectedVideoId)) selectedVideoId = _selectedProjectVideoId;
        var selectedIdentity = _selectedSession is null ? null : GetSessionVideoIdentity(_selectedSession);
        _projectVideoProgress = await _api.GetProjectVideoProgressAsync(_project.ProjectId);
        var options = _projectVideoProgress.Videos
            .Where(video => !_deletedProjectVideoIds.Contains(video.ProjectVideoId))
            .Select(video =>
        {
            var sessions = _sessions.Where(session =>
                string.Equals(session.ProjectVideoId, video.ProjectVideoId, StringComparison.OrdinalIgnoreCase)).ToList();
            var preferred = sessions
                .OrderByDescending(session => session.IsRunning)
                .ThenByDescending(session => session.CanContinue)
                .ThenByDescending(session => session.CreatedAt ?? DateTimeOffset.MinValue)
                .ThenByDescending(session => session.SourceStart)
                .FirstOrDefault();
            return new ProjectVideoOption(video, preferred);
        }).ToList();

        var signature = string.Join(Environment.NewLine, options.Select(option =>
            option.ProjectVideoId + "|" + option.Label + "|" + option.PreferredSession?.SessionId));
        var currentSignature = string.Join(Environment.NewLine, _projectVideoOptions.Select(option =>
            option.ProjectVideoId + "|" + option.Label + "|" + option.PreferredSession?.SessionId));
        if (signature != currentSignature)
        {
            _projectVideoOptions.Clear();
            foreach (var option in options) _projectVideoOptions.Add(option);
        }
        else
        {
            foreach (var option in options)
            {
                var current = _projectVideoOptions.FirstOrDefault(item => item.ProjectVideoId == option.ProjectVideoId);
                if (current is not null) current.PreferredSession = option.PreferredSession;
            }
        }

        ProjectVideoHintText.Text = _projectVideoOptions.Count == 0
            ? "Adicione um vídeo local ou do YouTube para iniciar a sequência deste projeto."
            : "Selecione uma parte para carregar seus blocos e falas. Cada parte mantém seus próprios dados no projeto.";
        _syncingProjectVideoSelector = true;
        var selected = _projectVideoOptions.FirstOrDefault(option => option.ProjectVideoId == selectedVideoId)
            ?? _projectVideoOptions.FirstOrDefault(option =>
                string.Equals(option.Identity, selectedIdentity, StringComparison.OrdinalIgnoreCase));
        ProjectVideoSelector.SelectedItem = selected;
        if (selected is not null) _selectedProjectVideoId = selected.ProjectVideoId;
        DeleteProjectVideoButton.IsEnabled = selected is not null;
        _syncingProjectVideoSelector = false;
    }

    private void SyncProjectVideoSelectorToSelectedSession()
    {
        if (_selectedSession is null) return;
        var option = !string.IsNullOrWhiteSpace(_selectedSession.ProjectVideoId)
            ? _projectVideoOptions.FirstOrDefault(item => item.ProjectVideoId == _selectedSession.ProjectVideoId)
            : _projectVideoOptions.FirstOrDefault(item =>
                string.Equals(item.Identity, GetSessionVideoIdentity(_selectedSession), StringComparison.OrdinalIgnoreCase));
        if (option is null || ReferenceEquals(ProjectVideoSelector.SelectedItem, option)) return;
        _selectedProjectVideoId = option.ProjectVideoId;
        _syncingProjectVideoSelector = true;
        ProjectVideoSelector.SelectedItem = option;
        _syncingProjectVideoSelector = false;
    }

    private static string GetSessionVideoIdentity(CaptureSession session)
    {
        var videoId = ReadString(session.Config, "video_id");
        if (!string.IsNullOrWhiteSpace(videoId)) return "youtube:" + videoId;
        var path = GetSessionVideoPath(session);
        if (!string.IsNullOrWhiteSpace(path))
        {
            try { return "file:" + Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant(); }
            catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
            {
                return "file:" + path.Trim().ToUpperInvariant();
            }
        }
        return session.SourceType + ":" + session.SourceUri;
    }

    private async Task RefreshPlaybackEventsAsync(CaptureSession session, bool forceRefresh = false)
    {
        if (!forceRefresh && _playbackEventsSessionId == session.SessionId) return;
        if (_selectedSession?.SessionId != session.SessionId) return;
        PrepareCaptureTimelineState(session);
        try
        {
            var events = await _api.GetEventsAsync(session.SessionId);
            List<CaptureTimelineMarker> markers;
            try { markers = (await _api.GetCaptureMarkersAsync(session.SessionId)).ToList(); }
            catch { markers = []; }
            List<CaptureRoiCharacterProfile> characterColors;
            try { characterColors = (await _api.GetRoiCharacterColorsAsync()).ToList(); }
            catch { characterColors = []; }
            if (_selectedSession?.SessionId != session.SessionId) return;

            var selectedId = _selectedCaptureEvent?.EventId;
            await RefreshCaptureEventGridAsync(session.SessionId, selectedId ?? events.FirstOrDefault()?.EventId);
            if (_selectedSession?.SessionId != session.SessionId) return;

            SynchronizeCaptureEventCollection(_captureEvents, events);
            var eventById = _captureEvents.ToDictionary(item => item.EventId, StringComparer.Ordinal);
            _playbackEvents = events
                .Where(item => item.ReviewStatus is not ("discarded" or "merged"))
                .OrderBy(item => item.StartTime)
                .Select(item => eventById[item.EventId])
                .ToList();
            _captureTimelineMarkers = markers;
            _captureTimelineCharacterColors = characterColors;
            foreach (var item in _captureEvents) item.CharacterColor = CaptureTimelineSpeakerColor(item).ToString();
            foreach (var item in _captureEventGridEvents) item.CharacterColor = CaptureTimelineSpeakerColor(item).ToString();
            var visibleEventIds = _playbackEvents.Select(item => item.EventId).ToHashSet(StringComparer.Ordinal);
            _captureTimelineSelectedIds.RemoveWhere(id => !visibleEventIds.Contains(id));
            _playbackEventsSessionId = session.SessionId;
            UpdateDialogueStatusPanel();
            DrawCaptureTimeline();
            UpdatePlaybackCaption(_browserActive ? _browserTime : _mediaOpened ? VideoPlayer.Position.TotalSeconds : PlayerTimeline.Value);
            QueueCaptureTimelineStateRestore(session);
        }
        catch
        {
            if (_selectedSession?.SessionId != session.SessionId) return;
            if (_playbackEventsSessionId != session.SessionId)
            {
                _captureEventHeading.Text = "Não foi possível carregar os eventos deste bloco.";
                UpdateDialogueStatusPanel();
            }
            else
            {
                SetStatus("Não foi possível atualizar os diálogos; os dados já exibidos foram mantidos.");
            }
            QueueCaptureTimelineStateRestore(session);
        }
    }

    private async Task RefreshCaptureEventsAsync()
    {
        if (_selectedSession is null)
        {
            _captureEventHeading.Text = "Selecione um bloco para consultar os diálogos.";
            return;
        }
        await RefreshPlaybackEventsAsync(_selectedSession, forceRefresh: true);
    }

    private async Task RefreshProjectProgressAsync()
    {
        try
        {
            var project = (await _api.GetProjectsAsync()).FirstOrDefault(item => item.ProjectId == _project.ProjectId);
            if (project is null) return;
            _captureProjectStageStats.Text = $"{project.StageLabel} · {project.Summary.Dialogues:N0} diálogos";
            _captureProjectStageStats.ToolTip = $"Etapa: {project.StageLabel} · {project.Summary.Dialogues:N0} diálogos " +
                $"({project.Summary.Reviewed:N0} revisados) · {project.Summary.Characters:N0} personagens · " +
                $"{project.Summary.ApprovedTakes:N0}/{project.Summary.Takes:N0} takes aprovados";
        }
        catch (Exception exception)
        {
            _captureProjectStageStats.Text = $"Não foi possível atualizar os indicadores: {exception.Message}";
        }
    }

    private sealed record CaptureProgressBlock(int Index, double Start, double End, CaptureSession? Session, CaptureVideoSector Sector);

    private async Task RefreshCaptureVideoPlanAsync()
    {
        var selectedId = _selectedSession?.SessionId;
        if (selectedId is null || _selectedSession?.SourceType == "game")
        {
            _captureVideoPlan = null;
            _captureProgressBlocks = [];
            RenderCaptureProjectProgress();
            return;
        }
        try
        {
            var plan = await _api.GetCaptureVideoPlanAsync(selectedId);
            if (_selectedSession?.SessionId != selectedId) return;
            _captureVideoPlan = plan;
            _captureProgressBlocks = BuildCaptureProgressBlocks(plan);
            RenderCaptureProjectProgress();
        }
        catch (Exception exception)
        {
            if (_selectedSession?.SessionId != selectedId) return;
            _captureVideoPlan = null;
            _captureProgressBlocks = [];
            _captureProgressHeading.Text = "Não foi possível carregar os blocos";
            _captureProgressHeading.ToolTip = exception.Message;
            _captureProgressTrack.Children.Clear();
            _captureBlockSelector.Items.Clear();
            _captureBlockSelector.IsEnabled = false;
            _capturePreviousBlockButton.IsEnabled = false;
            _captureProgressTrack.ToolTip = exception.Message;
        }
    }

    private List<CaptureProgressBlock> BuildCaptureProgressBlocks(CaptureVideoPlan plan)
    {
        var blocks = new List<CaptureProgressBlock>();
        var nextIndex = 1;
        foreach (var sector in plan.Sectors.OrderBy(item => item.Index))
        {
            var sectorEnd = sector.Offset + sector.Duration;
            var captured = plan.Sessions.Where(item => item.SectorIndex == sector.Index)
                .OrderBy(item => item.ProjectStart).ToList();
            var cursor = sector.Offset + (sector.Index == 1 && captured.Count > 0 ? captured[0].SourceStart : 0);
            foreach (var session in captured)
            {
                var start = sector.Offset + session.SourceStart;
                var duration = ReadDouble(session.Config, "duration");
                if (duration <= 0) duration = session.RequestedDuration;
                var end = Math.Min(sectorEnd > sector.Offset ? sectorEnd : double.PositiveInfinity, start + duration);
                if (end <= start) continue;
                var configuredIndex = (int)ReadDouble(session.Config, "block_index");
                var index = configuredIndex > 0 ? configuredIndex : nextIndex;
                blocks.Add(new CaptureProgressBlock(index, start, end, session, sector));
                nextIndex = Math.Max(nextIndex, index + 1);
                cursor = Math.Max(cursor, end);
            }
            var step = sector.BlockDurationSeconds;
            if (step <= 0 && captured.Count > 0) step = ReadDouble(captured[^1].Config, "block_duration_requested");
            if (step <= 0 && TryReadNumber(BlockMinutesInput.Text, out var minutes) && minutes > 0) step = minutes * 60;
            if (step <= 0) step = 1200;
            for (var count = 0; cursor < sectorEnd - 0.01 && count < 5000; count++)
            {
                var end = Math.Min(sectorEnd, cursor + step);
                blocks.Add(new CaptureProgressBlock(nextIndex++, cursor, end, null, sector));
                cursor = end;
            }
        }
        return blocks.OrderBy(item => item.Start).ToList();
    }

    private void RenderCaptureProjectProgress()
    {
        _captureProgressRuler.Children.Clear();
        var blocks = _captureProgressBlocks;
        var totalDuration = Math.Max(1, Math.Max(_captureVideoPlan?.VideoDuration ?? 0, blocks.LastOrDefault()?.End ?? 0));
        for (var index = 0; index <= 4; index++)
            _captureProgressRuler.Children.Add(new TextBlock
            {
                Text = FormatTime(totalDuration * index / 4), FontSize = 8, Foreground = Brush("#83A0B8"),
                HorizontalAlignment = index == 4 ? HorizontalAlignment.Right : HorizontalAlignment.Left
            });
        if (blocks.Count == 0)
        {
            _captureProgressHeading.Text = _selectedSession?.SourceType == "game"
                ? "A captura real não usa blocos de vídeo" : "Selecione um vídeo para montar os blocos";
            _captureProgressHeading.ToolTip = null;
            _capturePreviousBlockButton.IsEnabled = false;
            _captureProgressTrack.Children.Clear();
            _captureBlockSelector.Items.Clear();
            _captureBlockSelector.IsEnabled = false;
            return;
        }
        var selected = blocks.FirstOrDefault(item => item.Session?.SessionId == _selectedSession?.SessionId);
        var complete = blocks.Count(item => item.Session?.IsComplete == true);
        var fractional = blocks.Where(item => item.Session is { IsComplete: false })
            .Sum(item => CaptureBlockFraction(item));
        var percent = (complete + fractional) / blocks.Count * 100;
        _captureProgressHeading.Text = $"{percent:0.0}% · {complete}/{blocks.Count} blocos concluídos";
        _captureProgressHeading.ToolTip = selected is null
            ? $"Duração total: {FormatTime(totalDuration)}"
            : $"Vídeo {selected.Sector.Index} · Bloco {selected.Index}/{blocks.Count} · " +
                $"{FormatTime(selected.Start - selected.Sector.Offset)}–{FormatTime(selected.End - selected.Sector.Offset)} · {selected.Session!.StateLabel}";
        var selectedPosition = selected is null ? -1 : blocks.IndexOf(selected);
        _capturePreviousBlockButton.IsEnabled = selectedPosition > 0 &&
            blocks.Take(selectedPosition).Any(item => item.Session is not null) && _selectedSession?.IsRunning != true;
        _captureProgressTrack.ToolTip = "Clique em um bloco existente para abrir sua sessão. Blocos futuros mostram o planejamento.";
        _syncingCaptureBlockSelector = true;
        _captureBlockSelector.Items.Clear();
        ComboBoxItem? selectedOption = null;
        foreach (var block in blocks)
        {
            var state = block.Session?.State switch
            {
                "complete" => "✓",
                "paused" => "Ⅱ",
                "failed" or "stopped" or "runtime_interrupted" => "!",
                "queued" or "preparing" or "running" or "processing" or "pausing" => "▶",
                _ => "○"
            };
            var option = new ComboBoxItem
            {
                Content = $"{state} Vídeo {block.Sector.Index} · B{block.Index}/{blocks.Count} · " +
                    $"{FormatTime(block.Start - block.Sector.Offset)}–{FormatTime(block.End - block.Sector.Offset)}",
                ToolTip = $"Vídeo {block.Sector.Index} · Bloco {block.Index}/{blocks.Count} · " +
                    $"{FormatTime(block.Start - block.Sector.Offset)}–{FormatTime(block.End - block.Sector.Offset)} · " +
                    (block.Session?.StateLabel ?? "Planejado"),
                Tag = block,
                IsEnabled = block.Session is not null
            };
            _captureBlockSelector.Items.Add(option);
            if (block == selected) selectedOption = option;
        }
        _captureBlockSelector.SelectedItem = selectedOption;
        _captureBlockSelector.IsEnabled = blocks.Any(item => item.Session is not null);
        _captureBlockSelector.ToolTip = selectedOption?.ToolTip ?? "Escolha um bloco salvo para carregar a prévia, diálogos e revisão";
        _syncingCaptureBlockSelector = false;
        DrawCaptureProjectProgress();
    }

    private void CaptureBlockSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCaptureBlockSelector || _captureBlockSelector.SelectedItem is not ComboBoxItem { Tag: CaptureProgressBlock block }) return;
        OpenCaptureProgressBlock(block);
    }

    private static double CaptureBlockFraction(CaptureProgressBlock block)
    {
        var session = block.Session;
        if (session is null || !session.IsRunning && !session.IsPaused) return 0;
        var current = session.Progress?.CurrentSourceTime ?? session.CurrentSourceTime ?? session.SourceStart;
        return Math.Clamp((current - session.SourceStart) / Math.Max(0.001, block.End - block.Start), 0, 1);
    }

    private void DrawCaptureProjectProgress()
    {
        if (_captureProgressTrack is null) return;
        _captureProgressTrack.Children.Clear();
        var width = _captureProgressTrack.ActualWidth;
        if (width <= 0 || _captureProgressBlocks.Count == 0) return;
        var total = Math.Max(1, Math.Max(_captureVideoPlan?.VideoDuration ?? 0, _captureProgressBlocks[^1].End));
        for (var index = 1; index < 4; index++)
        {
            var line = new Rectangle { Width = 1, Height = 17, Fill = Brush("#3C526A"), IsHitTestVisible = false };
            Canvas.SetLeft(line, width * index / 4); _captureProgressTrack.Children.Add(line);
        }
        foreach (var block in _captureProgressBlocks)
        {
            var left = Math.Clamp(block.Start / total * width, 0, width);
            var segmentWidth = Math.Max(2, Math.Min(width - left, (block.End - block.Start) / total * width));
            var isSelected = block.Session?.SessionId == _selectedSession?.SessionId;
            var color = block.Session?.State switch
            {
                "complete" => "#20BD89",
                "paused" => "#D8A64C",
                "failed" or "stopped" or "runtime_interrupted" => "#B85460",
                "queued" or "preparing" or "running" or "processing" or "pausing" => "#3C9BE4",
                _ => "#26384D"
            };
            var segment = new Border
            {
                Width = segmentWidth, Height = 11, Background = Brush(color),
                BorderBrush = Brush(isSelected ? "#E2F5FF" : "#344F68"),
                BorderThickness = new Thickness(isSelected ? 2 : 1), CornerRadius = new CornerRadius(2),
                Cursor = block.Session is null ? Cursors.Arrow : Cursors.Hand,
                ToolTip = $"Vídeo {block.Sector.Index} · Bloco {block.Index} · " +
                    $"{FormatTime(block.Start - block.Sector.Offset)}–{FormatTime(block.End - block.Sector.Offset)} · " +
                    (block.Session?.StateLabel ?? "Planejado; ainda não analisado")
            };
            if (block.Session is { IsComplete: false } && CaptureBlockFraction(block) is var fraction && fraction > 0)
                segment.Child = new Border { Width = Math.Max(1, segmentWidth * fraction - 2), Background = Brush("#58D9D1"), HorizontalAlignment = HorizontalAlignment.Left };
            segment.MouseLeftButtonUp += (_, e) => { OpenCaptureProgressBlock(block); e.Handled = true; };
            Canvas.SetLeft(segment, left); Canvas.SetTop(segment, 3);
            _captureProgressTrack.Children.Add(segment);
        }
        foreach (var sector in _captureVideoPlan?.Sectors.Skip(1) ?? [])
        {
            var marker = new Rectangle { Width = 2, Height = 17, Fill = Brush("#8CAAC1"), IsHitTestVisible = false,
                ToolTip = $"Início do vídeo {sector.Index}: {Path.GetFileName(sector.Path)}" };
            Canvas.SetLeft(marker, sector.Offset / total * width); _captureProgressTrack.Children.Add(marker);
        }
        var selected = _captureProgressBlocks.FirstOrDefault(item => item.Session?.SessionId == _selectedSession?.SessionId);
        if (selected is not null)
        {
            var playhead = new Rectangle { Width = 3, Height = 17, Fill = Brush("#4CA8FF"), IsHitTestVisible = false };
            Canvas.SetLeft(playhead, selected.Start / total * width); _captureProgressTrack.Children.Add(playhead);
        }
    }

    private void OpenCaptureProgressBlock(CaptureProgressBlock block)
    {
        if (block.Session is null)
        {
            SetStatus($"Bloco {block.Index} planejado ({FormatTime(block.Start - block.Sector.Offset)}–{FormatTime(block.End - block.Sector.Offset)}). Use Próximo bloco na Fonte de vídeo após concluir o anterior.");
            return;
        }
        if (_selectedSession?.IsRunning == true && _selectedSession.SessionId != block.Session.SessionId)
        {
            SetStatus("Aguarde a análise atual terminar antes de abrir outro bloco.");
            return;
        }
        var session = _sessions.FirstOrDefault(item => item.SessionId == block.Session.SessionId);
        if (session is not null) SessionList.SelectedItem = session;
    }

    private void CapturePreviousBlock_Click(object sender, RoutedEventArgs e)
    {
        var selectedPosition = _captureProgressBlocks.FindIndex(item => item.Session?.SessionId == _selectedSession?.SessionId);
        if (selectedPosition <= 0 || _selectedSession?.IsRunning == true) return;
        var previous = _captureProgressBlocks.Take(selectedPosition).LastOrDefault(item => item.Session is not null);
        if (previous is not null) OpenCaptureProgressBlock(previous);
    }

    private void UpdateCaptureProcessingPanel(CaptureSession? session)
    {
        if (session is null)
        {
            _captureStageText.Text = "Selecione um bloco para ver o processamento.";
            _captureProcessingProgress.Value = 0;
            _captureProcessingStats.Text = "Nenhum bloco selecionado.";
            _captureFineSweepButton.Visibility = Visibility.Collapsed;
            _captureFineSweepStatus.Visibility = Visibility.Collapsed;
            _captureFineSweepSessionId = null;
            _captureFineSweepEventIds.Clear();
            foreach (var item in _captureEventGridEvents) item.IsFineSweepDivergence = false;
            _captureEventGridView?.Refresh();
            _fineSweepPollTimer.Stop();
            UpdateCapturePipeline(null);
            return;
        }
        var progress = session.Progress;
        var sourceTime = progress?.CurrentSourceTime ?? session.CurrentSourceTime ?? session.SourceStart;
        var percent = session.IsComplete ? 100 : progress?.Percent ??
            (session.RequestedDuration > 0 ? (sourceTime - session.SourceStart) / session.RequestedDuration * 100 : 0);
        _captureProcessingProgress.Value = Math.Clamp(percent, 0, 100);
        var orderedSessions = _sessions.OrderBy(item => item.SourceStart).ToList();
        var blockNumber = Math.Max(1, orderedSessions.FindIndex(item => item.SessionId == session.SessionId) + 1);
        _captureStageText.Text = $"Bloco {blockNumber} · {FormatTime(session.SourceStart)}–{FormatTime(session.SourceStart + session.RequestedDuration)} · {session.StateLabel}";
        var activity = !string.IsNullOrWhiteSpace(progress?.ActivityMessage) ? progress.ActivityMessage : session.State switch
        {
            "complete" => "Este bloco foi concluído; eventos e imagens permanecem salvos no projeto.",
            "paused" => "Bloco pausado; use Continuar do ponto salvo para retomar.",
            "failed" or "stopped" or "runtime_interrupted" => "Bloco interrompido; os dados já salvos foram preservados.",
            _ => "Aguardando atividade"
        };
        var sourceSummary = session.SourceType switch
        {
            "youtube" => "Vídeo baixado do YouTube · análise visual local, sem áudio.",
            "file" => "Arquivo de vídeo local · análise visual e OCR.",
            "game" => "Captura Real do jogo · análise visual e OCR, sem áudio.",
            _ => "Análise visual do bloco."
        };
        _captureProcessingStats.Text = $"Quadros {progress?.FramesAnalyzed ?? session.FramesCaptured:N0}/{progress?.FramesSeen ?? session.FramesCaptured:N0}  ·  " +
            $"OCR {progress?.OcrCalls ?? 0:N0} ({progress?.OcrFailures ?? 0:N0} falhas)  ·  " +
            $"Diálogos {_captureEvents.Count:N0}  ·  {percent:0.#}%";
        _captureProcessingStats.ToolTip = $"{sourceSummary}\n{activity}\n" +
            $"Quadros: {progress?.FramesAnalyzed ?? session.FramesCaptured:N0} analisados / {progress?.FramesSeen ?? session.FramesCaptured:N0} vistos · " +
            $"OCR: {progress?.OcrCalls ?? 0:N0} ({progress?.OcrFailures ?? 0:N0} falhas) · " +
            $"Diálogos criados: {progress?.EventsCreated ?? _captureEvents.Count:N0} · {percent:0.#}%";
        var canFineSweep = session.IsComplete && session.SourceType != "game" && !string.IsNullOrWhiteSpace(GetSessionVideoPath(session));
        _captureFineSweepButton.Visibility = canFineSweep ? Visibility.Visible : Visibility.Collapsed;
        _captureFineSweepButton.IsEnabled = canFineSweep;
        UpdateCapturePipeline(session);

        if (_captureFineSweepSessionId != session.SessionId)
        {
            _captureFineSweepSessionId = session.SessionId;
            _captureFineSweepStatus.Text = "";
            _captureFineSweepStatus.Visibility = Visibility.Collapsed;
            _fineSweepPollTimer.Stop();
            if (canFineSweep) _ = RefreshCaptureFineSweepAsync(session.SessionId);
        }
    }

    private void UpdateCapturePipeline(CaptureSession? session)
    {
        var isGame = session?.SourceType == "game";
        var labels = isGame
            ? new[] { "Capturando janela do jogo", "Amostrando frames", "Detectando texto nas ROIs", "OCR e personagem", "Salvando diálogos", "Conferência rápida" }
            : new[] { "Download do vídeo", "Processando frames (8 FPS)", "Detectando regiões de texto", "Executando OCR", "Gerando eventos", "Resultado" };
        var done = -1;
        var active = -1;
        var failed = -1;
        var activeStatus = "Executando";
        var state = session?.State ?? "ready";
        var stage = session?.Progress?.Stage?.Trim().ToLowerInvariant() ?? "";

        if (session is not null)
        {
            if (state == "downloading") { active = 0; activeStatus = "Baixando"; }
            else if (state == "preparing")
            {
                done = session.Config.ValueKind == JsonValueKind.Object && session.Config.TryGetProperty("downloaded_path", out var downloaded) &&
                    downloaded.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(downloaded.GetString()) ? 0 : -1;
                active = done == 0 ? 1 : 0;
                activeStatus = "Preparando";
            }
            else if (state is "running" or "processing")
            {
                done = 0;
                if (stage is "loading_ocr" or "indexing_timestamps")
                {
                    active = 1;
                    activeStatus = stage == "loading_ocr" ? "Carregando OCR" : "Indexando timestamps";
                }
                else if (stage == "opening_decoder") { done = 1; active = 2; activeStatus = "Abrindo vídeo"; }
                else if (stage == "analysis")
                {
                    if ((session.Progress?.OcrCalls ?? 0) > 0) { done = 2; active = 3; activeStatus = "Executando OCR"; }
                    else { done = 1; active = 2; activeStatus = "Detectando texto"; }
                }
                else if (stage == "finalizing") { done = 3; active = 4; activeStatus = "Gerando eventos"; }
                else { active = 1; activeStatus = "Executando"; }
            }
            else if (state == "paused") { done = 1; active = 2; activeStatus = "Pausado"; }
            else if (state == "complete") done = labels.Length - 1;
            else if (state is "failed" or "stopped" or "runtime_interrupted")
            {
                failed = stage switch
                {
                    "analysis" => (session.Progress?.OcrCalls ?? 0) > 0 ? 3 : 2,
                    "finalizing" => 4,
                    "loading_ocr" or "indexing_timestamps" => 1,
                    "opening_decoder" => 2,
                    _ => session.Config.ValueKind == JsonValueKind.Object && session.Config.TryGetProperty("downloaded_path", out var path) &&
                        !string.IsNullOrWhiteSpace(path.ToString()) ? 1 : 0
                };
                done = Math.Max(-1, failed - 1);
            }
            else if (state == "queued") { active = 0; activeStatus = "Na fila"; }
        }

        for (var index = 0; index < _capturePipelineSteps.Count; index++)
        {
            var (icon, label, status) = _capturePipelineSteps[index];
            label.Text = labels[index];
            if (index == failed)
            {
                icon.Text = "!"; icon.Foreground = Brush("#EF5350");
                status.Text = state == "failed" ? "Erro" : "Interrompido"; status.Foreground = Brush("#EF7772");
            }
            else if (index <= done)
            {
                icon.Text = "✓"; icon.Foreground = Brush("#1CB777");
                status.Text = "Concluído"; status.Foreground = Brush("#4ED39A");
            }
            else if (index == active)
            {
                icon.Text = "◌"; icon.Foreground = Brush("#4AA3FF");
                status.Text = activeStatus; status.Foreground = Brush("#8CC8FF");
            }
            else
            {
                icon.Text = "◌"; icon.Foreground = Brush("#75869A");
                status.Text = "Aguardando"; status.Foreground = Brush("#91A9BF");
            }
        }
    }

    private async void CaptureFineSweep_Click(object sender, RoutedEventArgs e)
    {
        var session = _selectedSession;
        if (session is null || !session.IsComplete || session.SourceType == "game") return;
        _captureFineSweepButton.IsEnabled = false;
        try
        {
            var response = await _api.PostAsync($"api/sessions/{Uri.EscapeDataString(session.SessionId)}/fine-sweep", new { });
            if (_selectedSession?.SessionId != session.SessionId) return;
            UpdateCaptureFineSweepStatus(response);
            _fineSweepPollTimer.Start();
        }
        catch (Exception exception)
        {
            _captureFineSweepStatus.Text = exception.Message;
            _captureFineSweepStatus.Foreground = Brush("#EF7772");
            _captureFineSweepStatus.Visibility = Visibility.Visible;
        }
        finally
        {
            _captureFineSweepButton.IsEnabled = _selectedSession?.IsComplete == true &&
                !_captureFineSweepStatus.Text.StartsWith("Pente fino em andamento", StringComparison.Ordinal);
        }
    }

    private async Task RefreshCaptureFineSweepAsync(string sessionId)
    {
        if (_captureFineSweepRefreshing || _selectedSession?.SessionId != sessionId) return;
        _captureFineSweepRefreshing = true;
        try
        {
            var response = await _api.GetJsonAsync($"api/sessions/{Uri.EscapeDataString(sessionId)}/fine-sweep");
            if (_selectedSession?.SessionId == sessionId) UpdateCaptureFineSweepStatus(response);
        }
        catch (Exception exception)
        {
            if (_selectedSession?.SessionId == sessionId)
            {
                _captureFineSweepStatus.Text = $"Pente fino indisponível: {exception.Message}";
                _captureFineSweepStatus.Foreground = Brush("#EF7772");
                _captureFineSweepStatus.Visibility = Visibility.Visible;
            }
        }
        finally { _captureFineSweepRefreshing = false; }
    }

    private void UpdateCaptureFineSweepStatus(JsonElement response)
    {
        if (!response.TryGetProperty("run", out var run) || run.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            _captureFineSweepEventIds.Clear();
            foreach (var item in _captureEventGridEvents.Where(item => item.SessionId == _captureFineSweepSessionId))
                item.IsFineSweepDivergence = false;
            _captureEventGridView?.Refresh();
            RefreshCaptureEventFilters();
            _captureFineSweepStatus.Text = "";
            _captureFineSweepStatus.Visibility = Visibility.Collapsed;
            _fineSweepPollTimer.Stop();
            return;
        }
        var state = ReadString(run, "state");
        var findings = run.TryGetProperty("findings_json", out var findingsValue) && findingsValue.ValueKind == JsonValueKind.Array
            ? findingsValue : default;
        _captureFineSweepEventIds.Clear();
        if (findings.ValueKind == JsonValueKind.Array)
        {
            foreach (var finding in findings.EnumerateArray())
            {
                var eventId = ReadString(finding, "event_id");
                if (!string.IsNullOrWhiteSpace(eventId)) _captureFineSweepEventIds.Add(eventId);
            }
        }
        foreach (var item in _captureEventGridEvents.Where(item => item.SessionId == _captureFineSweepSessionId))
            item.IsFineSweepDivergence = _captureFineSweepEventIds.Contains(item.EventId);
        _captureEventGridView?.Refresh();
        RefreshCaptureEventFilters();
        var count = findings.ValueKind == JsonValueKind.Array ? findings.GetArrayLength() : 0;
        var percent = ReadDouble(run, "progress_percent");
        var checkedFrames = ReadInt(run, "checked_frames");
        var ocrCalls = ReadInt(run, "ocr_calls");
        _captureFineSweepStatus.Foreground = state == "failed" ? Brush("#EF7772") : Brush("#A9BACD");
        _captureFineSweepStatus.Text = state switch
        {
            "running" => $"Pente fino em andamento · {percent:0.#}% · {checkedFrames:N0} frames · {ocrCalls:N0} OCR",
            "complete" => $"Pente fino concluído · {count:N0} indício(s). Nenhum texto salvo foi alterado.",
            _ => ReadString(run, "error") is { Length: > 0 } error ? $"Pente fino interrompido · {error}" : "Pente fino interrompido."
        };
        var findingDetails = new List<string>();
        if (state == "complete" && count > 0)
        {
            findingDetails = findings.EnumerateArray().Take(10).Select(item =>
                $"{FormatTime(ReadDouble(item, "source_time"))} · {ReadString(item, "observed_text")}").ToList();
        }
        _captureFineSweepStatus.ToolTip = findingDetails.Count > 0 ? string.Join(Environment.NewLine, findingDetails) : _captureFineSweepStatus.Text;
        _captureFineSweepStatus.Visibility = Visibility.Visible;
        _captureFineSweepButton.IsEnabled = _selectedSession?.IsComplete == true && state != "running";
        if (state == "running") _fineSweepPollTimer.Start();
        else _fineSweepPollTimer.Stop();
    }

    private void UpdateDialogueStatusPanel()
    {
        var events = _captureEvents.Where(item => item.ReviewStatus != "merged").ToArray();
        var total = events.Length;
        var green = events.Count(item => item.ReviewStatus is "accepted" or "corrected");
        var pending = events.Count(item => item.ReviewStatus == "pending" && item.Confidence >= 0.68);
        var low = events.Count(item => item.ReviewStatus == "pending" && item.Confidence < 0.68);
        var discarded = events.Count(item => item.ReviewStatus == "discarded");
        var active = green + pending + low;
        var missingCharacter = events.Count(item => item.ReviewStatus != "discarded" && string.IsNullOrWhiteSpace(item.Character));
        var greenPercent = active > 0 ? green * 100d / active : 0;
        _captureDialogueGreenRatio.Text = $"{green:N0} / {active:N0}";
        _captureDialogueGreenPercent.Text = $"{Math.Round(greenPercent):0}%";
        _captureDialogueGreenProgress.Value = greenPercent;
        var segments = new[] { green, pending, low, discarded };
        for (var index = 0; index < segments.Length; index++)
            _captureDialogueStackedTrack.ColumnDefinitions[index].Width = new GridLength(total > 0 ? segments[index] : 0, GridUnitType.Star);

        UpdateCaptureDialogueBreakdown("green", green, total);
        UpdateCaptureDialogueBreakdown("pending", pending, total);
        UpdateCaptureDialogueBreakdown("low", low, total);
        UpdateCaptureDialogueBreakdown("discarded", discarded, total);
        _captureDialogueTotal.Text = total > 0
            ? $"Total: {total:N0} · {active:N0} ativos para revisão · {discarded:N0} descartados."
            : "Nenhum diálogo encontrado nesta sessão.";
        _captureDialogueCharacterCoverage.Text = active == 0
            ? "Nenhuma fala ativa para verificar personagem."
            : missingCharacter > 0
                ? $"⚠ Sem personagem: {missingCharacter:N0} de {active:N0} falas ativas ({Math.Round(missingCharacter * 100d / active):0}%)."
                : $"✓ Personagem atribuído em todas as {active:N0} falas ativas.";
        _captureDialogueCharacterCoverage.Foreground = Brush(missingCharacter > 0 ? "#FFB45F" : "#70D9A5");
        _captureDialogueScope.Text = _selectedSession is null
            ? "Selecione um bloco para ver o status dos diálogos."
            : "Sessão selecionada · independente dos filtros da lista";
    }

    private void UpdateCaptureDialogueBreakdown(string key, int count, int total)
    {
        var percent = total > 0 ? Math.Round(count * 100d / total) : 0;
        _captureDialogueBreakdownValues[key].Text = $"{count:N0} · {percent:0}%";
    }

    private void UpdateSessionStatusPanel()
    {
        var session = _selectedSession;
        if (session is null)
        {
            SetCaptureSessionMetric("state", "Pronto");
            SetCaptureSessionMetric("block", "—");
            SetCaptureSessionMetric("time", "00:00 / 00:00");
            SetCaptureSessionMetric("frames", "0");
            SetCaptureSessionMetric("analyzed", "0");
            SetCaptureSessionMetric("fps", "—");
            SetCaptureSessionMetric("sync", "—");
            SetCaptureSessionMetric("file", "—");
            _captureSessionDetail.Text = "Aguardando a configuração da fonte.";
            _captureSessionDetail.Visibility = Visibility.Visible;
            _captureSessionError.Text = "";
            _captureSessionError.Visibility = Visibility.Collapsed;
            _captureActivityStage.Text = "Aguardando";
            _captureSessionActivityProgress.Value = 0;
            _captureActivitySummary.Text = "Inicie uma análise para acompanhar os frames.";
            _captureActivityFrame.Text = "—";
            _captureActivityFramesReadLabel.Text = "Lidos ";
            _captureActivityFramesRead.Text = "0";
            _captureActivityFramesTotal.Text = "—";
            _captureActivityFramesAnalyzed.Text = "0";
            _captureActivityOcrCalls.Text = "0";
            _captureActivityOcrFailures.Text = "0";
            _captureActivityEvents.Text = "0";
            _captureActivityDuplicates.Text = "0";
            _captureActivityLastOcr.Text = "Último OCR: aguardando uma consulta com texto.";
            _captureActivityHistory.Text = "A atividade recente aparecerá aqui.";
            return;
        }

        var progressData = session.Progress ?? session.Stats;
        var current = progressData?.CurrentSourceTime ?? session.CurrentSourceTime ?? session.SourceStart;
        var end = session.SourceStart + session.RequestedDuration;
        var config = session.Config;
        var block = session.SourceType == "game" ? "Captura Real"
            : ReadDouble(config, "block_index") > 0 ? $"Bloco {ReadDouble(config, "block_index"):0}"
            : !string.IsNullOrWhiteSpace(ReadString(config, "downloaded_path")) ? "Vídeo local"
            : session.CurrentSegment is > 0 ? $"Segmento {session.CurrentSegment}"
            : "—";
        var timingQuality = string.IsNullOrWhiteSpace(session.TimingQuality) ? "—" : session.TimingQuality;
        if (session.TimingErrorMs is > 0) timingQuality += $" (±{Math.Round(session.TimingErrorMs.Value):0} ms)";
        var file = session.SourceType == "game"
            ? string.Join(" · ", new[] { ReadString(config, "process_name"), ReadString(config, "window_title") }.Where(value => !string.IsNullOrWhiteSpace(value)))
            : !string.IsNullOrWhiteSpace(session.CurrentFile) ? session.CurrentFile
            : !string.IsNullOrWhiteSpace(ReadString(config, "video_title")) ? ReadString(config, "video_title")
            : Path.GetFileName(ReadString(config, "downloaded_path")) is { Length: > 0 } downloadedName ? downloadedName
            : Path.GetFileName(ReadString(config, "path")) is { Length: > 0 } sourceName ? sourceName
            : "—";
        var stateLabel = session.SourceType == "game"
            ? session.State switch
            {
                "preparing" => "Preparando Captura Real", "running" or "processing" => "Capturando jogo",
                "pausing" => "Pausando captura", "paused" => "Captura pausada", "stopping" => "Encerrando captura",
                "complete" => "Captura concluída", "failed" => "Captura falhou", "stopped" => "Interrompida",
                _ => "Pronto"
            }
            : session.State == "preparing" && session.ReadyForCalibration ? "Pronto para calibrar e iniciar"
            : session.State switch
            {
                "queued" => "Na fila", "downloading" => "Baixando vídeo", "preparing" => "Preparando vídeo",
                "running" or "processing" => "Analisando vídeo", "pausing" => "Salvando pausa", "paused" => "Pausada",
                "stopping" => "Encerrando", "complete" => "Concluída", "failed" => "Falhou", "stopped" => "Interrompida",
                _ => "Pronto"
            };
        SetCaptureSessionMetric("state", stateLabel);
        _captureSessionMetricValues["state"].Foreground = Brush(session.State switch
        {
            "complete" => "#4BD590", "failed" => "#EB4C55", "stopped" or "runtime_interrupted" => "#FF8F96",
            "downloading" => "#F1CA63", "running" or "processing" => "#65B2FF", _ => "#D7E0ED"
        });
        SetCaptureSessionMetric("block", block);
        SetCaptureSessionMetric("time", $"{FormatCaptureStatusTime(current)} / {FormatCaptureStatusTime(end)}");
        SetCaptureSessionMetric("frames", (progressData?.FramesSeen ?? session.FramesCaptured).ToString("N0"));
        SetCaptureSessionMetric("analyzed", (progressData?.FramesAnalyzed ?? 0).ToString("N0"));
        SetCaptureSessionMetric("fps", (session.EffectiveFps ?? session.AnalysisFpsActual ?? progressData?.EffectiveFps) is { } fps && fps > 0 ? fps.ToString("0.0") : "—");
        SetCaptureSessionMetric("sync", timingQuality);
        SetCaptureSessionMetric("file", string.IsNullOrWhiteSpace(file) ? "—" : file);
        _captureSessionMetricValues["file"].ToolTip = string.IsNullOrWhiteSpace(file) ? null : file;

        _captureSessionDetail.Text = !string.IsNullOrWhiteSpace(session.Detail) ? session.Detail : "";
        _captureSessionDetail.Visibility = string.IsNullOrWhiteSpace(session.Detail) ? Visibility.Collapsed : Visibility.Visible;
        _captureSessionError.Text = session.Error ?? "";
        _captureSessionError.Visibility = string.IsNullOrWhiteSpace(session.Error) ? Visibility.Collapsed : Visibility.Visible;

        var stage = string.IsNullOrWhiteSpace(progressData?.Stage)
            ? session.State switch
            {
                "running" or "processing" => (progressData?.FramesSeen ?? 0) == 0 ? "indexing_timestamps" : "analysis",
                "complete" => "complete",
                _ => session.State
            }
            : progressData!.Stage;
        var stageLabel = stage switch
        {
            "idle" => "Aguardando", "queued" => "Na fila", "downloading" => "Baixando vídeo",
            "preparing" => "Preparando vídeo", "loading_ocr" => "Carregando OCR",
            "indexing_timestamps" => "Indexando timestamps", "opening_decoder" => "Abrindo decodificador",
            "analysis" => "Analisando frames", "finalizing" => "Finalizando eventos", "complete" => "Concluída",
            "pausing" => "Salvando pausa", "paused" => "Pausada", "failed" => "Falha",
            "stopped" or "runtime_interrupted" => "Interrompida", "stopping" => "Encerrando",
            _ => session.StateLabel
        };
        _captureActivityStage.Text = stageLabel;
        _captureActivityStage.Foreground = Brush(stage switch
        {
            "complete" => "#60D79A", "failed" => "#FF7780", "indexing_timestamps" => "#F0C54C",
            "analysis" or "opening_decoder" => "#65B2FF", _ => "#91A0B4"
        });

        var framesSeen = progressData?.FramesSeen ?? session.FramesCaptured;
        var framesTotal = progressData?.FramesTotal ?? 0;
        var framesAnalyzed = progressData?.FramesAnalyzed ?? 0;
        var calls = progressData?.OcrCalls ?? 0;
        var failures = progressData?.OcrFailures ?? 0;
        var eventsCreated = progressData?.EventsCreated ?? 0;
        var duplicates = progressData?.EventsDeduplicated ?? 0;
        var indexed = progressData?.FramesIndexed ?? 0;
        var indexEstimate = progressData?.EstimatedIndexFrames ?? 0;
        var indexing = stage == "indexing_timestamps";
        var activityPercent = stage switch
        {
            "complete" or "opening_decoder" or "finalizing" => 100,
            "indexing_timestamps" => progressData?.IndexProgressPercent ?? 0,
            "analysis" when framesTotal > 0 => Math.Clamp(framesSeen * 100d / framesTotal, 0, 100),
            _ => 0
        };
        _captureSessionActivityProgress.Value = Math.Clamp(activityPercent, 0, 100);
        _captureActivityFrame.Text = progressData?.CurrentFrameId is { } frameId
            ? $"#{frameId + 1:N0}"
            : indexing && indexed > 0 ? $"#{indexed:N0} (índice)" : "—";
        _captureActivityFramesReadLabel.Text = indexing ? "Indexados " : "Lidos ";
        _captureActivityFramesRead.Text = (indexing ? indexed : framesSeen).ToString("N0");
        var frameTotal = indexing ? indexEstimate : framesTotal;
        _captureActivityFramesTotal.Text = frameTotal > 0 ? $"{(indexing ? "~" : "")}{frameTotal:N0}" : "—";
        _captureActivityFramesAnalyzed.Text = framesAnalyzed.ToString("N0");
        _captureActivityOcrCalls.Text = calls.ToString("N0");
        _captureActivityOcrFailures.Text = failures.ToString("N0");
        _captureActivityEvents.Text = eventsCreated.ToString("N0");
        _captureActivityDuplicates.Text = duplicates.ToString("N0");

        var summary = progressData?.ActivityMessage ?? "";
        if (indexing)
        {
            var percentText = progressData?.IndexProgressPercent is { } indexPercent ? $" ({indexPercent:0.#}%)" : "";
            summary = indexed > 0
                ? $"Indexando timestamps: {indexed:N0} / {(indexEstimate > 0 ? $"~{indexEstimate:N0}" : "estimativa indisponível")}{percentText}."
                : string.IsNullOrWhiteSpace(summary) ? "Iniciando ffprobe para indexar os timestamps dos frames." : summary;
        }
        else if (stage == "analysis")
        {
            var totalText = framesTotal > 0 ? $" / {framesTotal:N0}" : "";
            summary = $"{framesSeen:N0}{totalText} frames lidos · {framesAnalyzed:N0} amostrados · {calls:N0} consultas OCR" +
                (progressData?.CurrentSourceTime is { } sourceTime ? $" · fonte {FormatCaptureStatusTime(sourceTime)}" : "") + ".";
        }
        else if (stage == "complete")
            summary = $"Concluída · {eventsCreated:N0} diálogos encontrados · {framesAnalyzed:N0} frames amostrados.";
        _captureActivitySummary.Text = string.IsNullOrWhiteSpace(summary) ? "Aguardando atualização do processamento." : summary;
        _captureActivitySummary.ToolTip = _captureActivitySummary.Text;

        var lastOcr = progressData?.LastOcrText?.Trim() ?? "";
        _captureActivityLastOcr.Text = lastOcr.Length > 0
            ? $"Último OCR · {lastOcr} · {(string.IsNullOrWhiteSpace(progressData?.CurrentRegion) ? "ROI" : progressData.CurrentRegion)}" +
              (progressData?.LastOcrSourceTime is { } ocrTime ? $" · {FormatCaptureStatusTime(ocrTime)}" : "") +
              (progressData?.LastOcrConfidence is { } confidence ? $" · {Math.Round(confidence * 100):0}%" : "")
            : indexing ? "OCR ainda não começou; o DubSync está indexando os timestamps do vídeo."
            : "Último OCR: aguardando uma consulta com texto.";
        _captureActivityLastOcr.ToolTip = _captureActivityLastOcr.Text;
        var activityHistory = progressData?.RecentActivity?.Where(item => !string.IsNullOrWhiteSpace(item.Message))
            .TakeLast(5).Reverse().Select(item =>
            {
                var time = item.At?.ToLocalTime().ToString("HH:mm:ss") ?? "";
                return string.IsNullOrWhiteSpace(time) ? item.Message : $"{time} · {item.Message}";
            }).ToArray() ?? [];
        _captureActivityHistory.Text = activityHistory.Length > 0
            ? string.Join(Environment.NewLine, activityHistory)
            : !string.IsNullOrWhiteSpace(progressData?.ActivityMessage) ? progressData.ActivityMessage
            : "A atividade recente aparecerá aqui.";
        _captureActivityHistory.ToolTip = _captureActivityHistory.Text;
    }

    private void SetCaptureSessionMetric(string key, string value) => _captureSessionMetricValues[key].Text = value;

    private static string FormatCaptureStatusTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "—";
        var time = TimeSpan.FromSeconds(seconds);
        return $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
    }

    private async void CaptureEvent_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_captureEventGridSelectionUpdating) return;
        if (_captureEventGrid.SelectedItem is ReviewEvent selected) await DisplayCaptureEventAsync(selected);
        else if (_captureActiveDialogueSelection && _selectedCaptureEvent is not null) await DisplayCaptureEventAsync(null);
    }

    private void SelectCaptureEventInGrid(ReviewEvent item, bool revealIfFiltered = false)
    {
        var gridItem = _captureEventGridEvents.FirstOrDefault(candidate => candidate.EventId == item.EventId);
        if (gridItem is null) return;
        var visible = _captureEventGrid.Items.Cast<object>().OfType<ReviewEvent>().Any(candidate => candidate.EventId == item.EventId);
        if (!visible && revealIfFiltered)
        {
            _captureEventSessionFilterManuallyChanged = true;
            _captureEventSessionFilter.SelectedValue = item.SessionId;
            _captureEventStatusFilter.SelectedValue = "";
            _captureEventCharacterFilter.SelectedValue = "";
            _captureEventEmotionFilter.SelectedValue = "";
            _captureEventConfidenceFilter.Text = "0";
            RefreshCaptureEventFilters();
            visible = _captureEventGrid.Items.Cast<object>().OfType<ReviewEvent>().Any(candidate => candidate.EventId == item.EventId);
        }
        if (!visible) return;
        _captureEventGrid.SelectedItem = gridItem;
        _captureEventGrid.ScrollIntoView(gridItem);
    }

    private async Task UpdateCaptureReviewOptionsAsync(ReviewEvent? selectedEvent)
    {
        _captureCharacterOptionsPopup.IsOpen = false;
        var detectedCharacter = selectedEvent is null ? null : GetCaptureDetectedCharacter(selectedEvent);
        var options = selectedEvent is null
            ? Array.Empty<CaptureReviewCharacterOption>()
            : await LoadCaptureReviewCharactersAsync(selectedEvent, detectedCharacter?.Name, detectedCharacter?.ProfileId);
        _captureCurrentReviewCharacterOptions = options;
        RefreshCaptureCharacterOptionsPopup(options);

        var effectiveName = !string.IsNullOrWhiteSpace(selectedEvent?.Character)
            ? selectedEvent.Character : detectedCharacter?.Name;
        var effectiveProfileId = !string.IsNullOrWhiteSpace(selectedEvent?.CharacterProfileId)
            ? selectedEvent.CharacterProfileId : detectedCharacter?.ProfileId;
        var selectedCharacter = options.FirstOrDefault(option =>
                !string.IsNullOrWhiteSpace(effectiveProfileId) &&
                string.Equals(option.CharacterId, effectiveProfileId, StringComparison.OrdinalIgnoreCase))
            ?? options.FirstOrDefault(option => SameCaptureCharacterName(option.Label, effectiveName));
        _captureCharacterSelector.Text = selectedCharacter?.Label ?? effectiveName ?? "";
        ApplyCaptureReviewCharacter(selectedCharacter);

        var emotions = new List<string> { "Normal", "Alegre", "Triste", "Raiva", "Medo", "Surpresa" };
        var existingEmotion = selectedEvent?.Emotion?.Trim();
        if (!string.IsNullOrWhiteSpace(existingEmotion) && !emotions.Contains(existingEmotion, StringComparer.OrdinalIgnoreCase))
            emotions.Add(existingEmotion);
        _captureSelectedEmotion = string.IsNullOrWhiteSpace(existingEmotion)
            ? "Normal" : emotions.First(value => string.Equals(value, existingEmotion, StringComparison.OrdinalIgnoreCase));
        _captureEmotionDisplay.Text = _captureSelectedEmotion;
        RefreshCaptureEmotionOptions(emotions);
    }

    private void RefreshCaptureEmotionOptions(IEnumerable<string> emotions)
    {
        _captureEmotionOptionsPopup.IsOpen = false;
        _captureEmotionOptionsList.Children.Clear();
        foreach (var emotion in emotions)
        {
            var label = new TextBlock
            {
                Text = emotion, FontSize = 10, Foreground = Brush("#D7E2EF"),
                VerticalAlignment = VerticalAlignment.Center
            };
            var option = new Button
            {
                Content = label, HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Padding = new Thickness(9, 5, 24, 5), MinWidth = 118, MinHeight = 27,
                ToolTip = emotion
            };
            option.Click += (_, _) =>
            {
                _captureSelectedEmotion = emotion;
                _captureEmotionDisplay.Text = emotion;
                _captureEmotionOptionsPopup.IsOpen = false;
            };
            _captureEmotionOptionsList.Children.Add(option);
        }
    }

    private async Task<IReadOnlyList<CaptureReviewCharacterOption>> LoadCaptureReviewCharactersAsync(
        ReviewEvent item, string? suggestedCharacter, string? suggestedProfileId)
    {
        IReadOnlyList<CaptureRoiCharacterProfile> profiles = [];
        var roiId = item.RegionId?.Trim();
        if (!string.IsNullOrWhiteSpace(roiId))
        {
            if (!_captureReviewCharactersByRoi.TryGetValue(roiId, out var cached))
            {
                try
                {
                    var syncNow = _captureReviewSyncedRois.Add(roiId);
                    if (syncNow)
                    {
                        await _api.SyncRoiCharactersFromEventsAsync(roiId);
                        try
                        {
                            var refreshedEvents = await _api.GetEventsAsync(item.SessionId);
                            var refreshedItem = refreshedEvents.FirstOrDefault(eventItem => eventItem.EventId == item.EventId);
                            if (refreshedItem is not null)
                            {
                                item.Character = refreshedItem.Character;
                                item.CharacterProfileId = refreshedItem.CharacterProfileId;
                            }
                        }
                        catch { }
                    }
                    cached = await _api.GetRoiCharactersAsync(roiId);
                }
                catch
                {
                    _captureReviewSyncedRois.Remove(roiId);
                    cached = [];
                }
                _captureReviewCharactersByRoi[roiId] = cached;
            }
            profiles = cached;
        }

        if (profiles.Count == 0)
            profiles = _captureTimelineCharacterColors;

        var uniqueProfiles = profiles
            .Where(profile => !string.IsNullOrWhiteSpace(profile.CharacterId) &&
                (!string.IsNullOrWhiteSpace(profile.Name) || !string.IsNullOrWhiteSpace(profile.Alias)))
            .GroupBy(profile => profile.CharacterId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        var options = await Task.WhenAll(uniqueProfiles.Select(async profile =>
        {
            var label = string.IsNullOrWhiteSpace(profile.Alias) ? profile.Name.Trim() : profile.Alias.Trim();
            var photo = await LoadCaptureCharacterPhotoAsync(profile);
            var color = IsCaptureHexColor(profile.Color) ? profile.Color : "#4B8EE8";
            return new CaptureReviewCharacterOption(profile.CharacterId, label, color, Brush(color), photo);
        }));

        var profileForSuggestion = uniqueProfiles.FirstOrDefault(profile =>
            (!string.IsNullOrWhiteSpace(suggestedProfileId) &&
             string.Equals(profile.CharacterId, suggestedProfileId, StringComparison.OrdinalIgnoreCase)) ||
            SameCaptureCharacterName(profile.Name, suggestedCharacter) || SameCaptureCharacterName(profile.Alias, suggestedCharacter));
        var character = !string.IsNullOrWhiteSpace(item.Character) ? item.Character.Trim() : suggestedCharacter?.Trim();
        if (!string.IsNullOrWhiteSpace(character) &&
            !options.Any(option => SameCaptureCharacterName(option.Label, character)) &&
            !(profileForSuggestion is not null && options.Any(option => option.CharacterId == profileForSuggestion.CharacterId)))
        {
            var profile = profileForSuggestion ?? uniqueProfiles.FirstOrDefault(candidate =>
                SameCaptureCharacterName(candidate.Name, character) || SameCaptureCharacterName(candidate.Alias, character));
            var fallbackColor = profile is not null && IsCaptureHexColor(profile.Color) ? profile.Color : "#4B8EE8";
            options = options.Append(new CaptureReviewCharacterOption(
                profile?.CharacterId ?? item.CharacterProfileId ?? suggestedProfileId ?? "", character, fallbackColor, Brush(fallbackColor),
                profile is null ? null : await LoadCaptureCharacterPhotoAsync(profile))).ToArray();
        }

        return options.OrderBy(option => option.Label, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private void RefreshCaptureCharacterOptionsPopup(IReadOnlyList<CaptureReviewCharacterOption> options)
    {
        _captureCharacterOptionsList.Children.Clear();
        if (options.Count == 0)
        {
            _captureCharacterOptionsList.Children.Add(new TextBlock
            {
                Text = "Nenhum personagem cadastrado", Foreground = Brush("#91A9BF"), FontSize = 9,
                Padding = new Thickness(9, 7, 9, 7)
            });
            return;
        }

        foreach (var option in options)
        {
            var avatar = new Grid { Width = 24, Height = 24, Margin = new Thickness(0, 0, 7, 0) };
            avatar.Children.Add(new Border { Background = Brush("#263A52"), CornerRadius = new CornerRadius(12) });
            avatar.Children.Add(new TextBlock
            {
                Text = "\uE77B", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13,
                Foreground = option.Foreground, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (option.Photo is not null)
                avatar.Children.Add(new Image { Source = option.Photo, Stretch = System.Windows.Media.Stretch.UniformToFill });
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(avatar);
            row.Children.Add(new TextBlock
            {
                Text = option.Label, Foreground = option.Foreground, FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
            });
            var button = new Button
            {
                Content = row, HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Padding = new Thickness(7, 4, 7, 4), MinHeight = 31,
                ToolTip = option.Label
            };
            button.Click += (_, _) =>
            {
                _captureCharacterSelector.Text = option.Label;
                _captureCharacterSelector.CaretIndex = _captureCharacterSelector.Text.Length;
                ApplyCaptureReviewCharacter(option);
                _captureCharacterOptionsPopup.IsOpen = false;
            };
            _captureCharacterOptionsList.Children.Add(button);
        }
    }

    private CaptureDetectedCharacter? GetCaptureDetectedCharacter(ReviewEvent item)
    {
        if (_captureDetectedCharacterOverrides.TryGetValue(item.EventId, out var overridden)) return overridden;
        if (item.OcrObservations.ValueKind != JsonValueKind.Array) return null;
        foreach (var observation in item.OcrObservations.EnumerateArray().Reverse())
        {
            if (!observation.TryGetProperty("speaker", out var speaker) || speaker.ValueKind != JsonValueKind.Object)
                continue;
            var name = speaker.TryGetProperty("candidate", out var candidate) && candidate.ValueKind == JsonValueKind.String
                ? candidate.GetString()?.Trim() : null;
            var profileId = speaker.TryGetProperty("profile_id", out var id) && id.ValueKind == JsonValueKind.String
                ? id.GetString() : null;
            if (!string.IsNullOrWhiteSpace(name)) return new CaptureDetectedCharacter(name, profileId);
        }
        return null;
    }

    private async Task<ImageSource?> LoadCaptureCharacterPhotoAsync(CaptureRoiCharacterProfile profile)
    {
        if (_captureReviewCharacterPhotos.TryGetValue(profile.CharacterId, out var cached)) return cached;
        ImageSource? image = null;
        if (profile.PhotoBytes > 0 || !string.IsNullOrWhiteSpace(profile.PhotoName) || !string.IsNullOrWhiteSpace(profile.PhotoUrl))
        {
            try
            {
                var bytes = await _api.GetRoiCharacterPhotoAsync(profile.CharacterId);
                if (bytes.Length > 0)
                {
                    using var stream = new MemoryStream(bytes);
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.StreamSource = stream;
                    bitmap.DecodePixelWidth = 72;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    image = bitmap;
                }
            }
            catch { }
        }
        _captureReviewCharacterPhotos[profile.CharacterId] = image;
        return image;
    }

    private void ApplyCaptureReviewCharacter(CaptureReviewCharacterOption? option)
    {
        _captureCharacterAvatarImage.Source = option?.Photo;
        _captureCharacterAvatarImage.Visibility = option?.Photo is null ? Visibility.Collapsed : Visibility.Visible;
        _captureCharacterAvatarFallback.Visibility = option?.Photo is null ? Visibility.Visible : Visibility.Collapsed;
        var foreground = option?.Foreground ?? Brush("#D7E2EF");
        _captureCharacterAvatarFallback.Foreground = option?.Foreground ?? Brushes.White;
        _captureCharacterSelector.Foreground = foreground;
    }

    private static bool SameCaptureCharacterName(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool IsCaptureHexColor(string? value) =>
        value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);

    private async Task DisplayCaptureEventAsync(ReviewEvent? item)
    {
        _selectedCaptureEvent = item;
        var enabled = item is not null;
        _captureOriginalTextButton.IsEnabled = _captureCorrectedText.IsEnabled = _captureCharacterSelector.IsEnabled =
            _captureEmotionButton.IsEnabled = _captureEmotionValueButton.IsEnabled = enabled;
        if (item is null)
        {
            _captureEventEvidenceLoad?.Cancel();
            _captureOriginalText.Text = _captureCorrectedText.Text = "";
            _captureOriginalTextTooltipText.Text = "Selecione uma fala para visualizar o texto original do OCR.";
            await UpdateCaptureReviewOptionsAsync(null);
            _captureReviewTimes.Text = "Início — · Fim —";
            _captureReviewIdentity.Text = "Selecione uma fala na lista ou na timeline";
            _captureReviewConfidence.Text = "Confiança OCR  —";
            _captureReviewActions.IsEnabled = false;
            _captureMergePreviousButton.IsEnabled = _captureMergeNextButton.IsEnabled = _captureSplitButton.IsEnabled = false;
            _captureEventImage.Source = null;
            _captureEventImageCaption.Text = "Selecione uma evidência";
            _captureEventEvidenceCount.Text = "Evidências";
            _captureEventImageThumbnails.Children.Clear();
            _captureEventDetailHeading.Text = "Selecione uma fala na lista de eventos";
            _captureEventOcrText.Text = "Selecione um evento para ver o texto OCR.";
            _captureEventMetadata.Text = "Selecione um evento para consultar os metadados.";
            return;
        }
        _captureOriginalText.Text = item.OriginalText;
        _captureOriginalTextTooltipText.Text = string.IsNullOrWhiteSpace(item.OriginalText)
            ? "O OCR não retornou texto original para esta fala."
            : item.OriginalText;
        _captureCorrectedText.Text = item.CorrectedText ?? item.ProcessedText ?? item.OriginalText;
        await UpdateCaptureReviewOptionsAsync(item);
        if (!ReferenceEquals(_selectedCaptureEvent, item)) return;
        _captureReviewTimes.Text = $"Início {item.StartTime.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)} s · Fim {(item.EndTime?.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) ?? "—")} s";
        _captureReviewIdentity.Text = $"Evento #{item.Sequence}";
        _captureReviewConfidence.Text = $"Confiança OCR  {item.ConfidenceLabel}";
        _captureReviewActions.IsEnabled = true;
        UpdateCaptureReviewActionAvailability(item);
        _captureEventDetailHeading.Text = $"Ocorrência {item.OccurrenceLabel} · {item.TimeLabel}–{item.EndLabel} · {item.StatusLabel}";
        _captureEventOcrText.Text = $"OCR original:\n{item.OriginalText}\n\nTexto processado:\n{item.ProcessedText ?? "—"}\n\nTexto corrigido:\n{item.CorrectedText ?? "—"}";
        _captureEventMetadata.Text = $"Evento: {item.EventId}\nSessão: {item.SessionId}\nOcorrência: {item.OccurrenceLabel}\n" +
            $"Início: {item.StartTime:0.000} s · fim: {item.EndTime?.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) ?? "—"} s\n" +
            $"Personagem: {item.CharacterLabel} · emoção: {item.Emotion ?? "—"}\nConfiança OCR: {item.ConfidenceLabel} · status: {item.StatusLabel}";
        await LoadCaptureEventEvidenceAsync(item);
        if (item.SessionId == _selectedSession?.SessionId)
        {
            DrawCaptureTimeline();
            var pixelsPerSecond = _selectedSession is { RequestedDuration: > 0 } session
                ? _captureTimelineCanvas.Width / session.RequestedDuration : _captureTimelinePixelsPerSecond;
            var offset = Math.Max(0, (item.StartTime - (_selectedSession?.SourceStart ?? 0)) * pixelsPerSecond - _captureTimelineScroll.ViewportWidth / 3);
            _captureTimelineScroll.ScrollToHorizontalOffset(offset);
        }
    }

    private void UpdateCaptureReviewActionAvailability(ReviewEvent item)
    {
        var index = _playbackEvents.FindIndex(eventItem => eventItem.EventId == item.EventId);
        _captureMergePreviousButton.IsEnabled = index > 0 && _playbackEvents[index - 1].SessionId == item.SessionId;
        _captureMergeNextButton.IsEnabled = index >= 0 && index + 1 < _playbackEvents.Count &&
            _playbackEvents[index + 1].SessionId == item.SessionId;
        _captureSplitButton.IsEnabled = item.SessionId == _selectedSession?.SessionId && item.EndTime is { } end && end > item.StartTime;
    }

    private bool ShowCaptureReviewInputDialog(string title, string description,
        IReadOnlyList<(string Label, string Value)> fields, out string[] values)
    {
        values = [];
        var dialog = new Window
        {
            Title = title, Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = fields.Count > 1 ? 510 : 390, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, Background = Brush("#101B2A"), Foreground = Brush("#E5EDF7"),
            ShowInTaskbar = false
        };
        var body = new StackPanel { Margin = new Thickness(16) };
        body.Children.Add(new TextBlock
        {
            Text = description, FontSize = 10, Foreground = Brush("#A9BACD"), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });
        var fieldGrid = new Grid();
        for (var index = 0; index < fields.Count; index++)
        {
            fieldGrid.ColumnDefinitions.Add(new ColumnDefinition());
            if (index > 0) fieldGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        }
        var inputs = new List<TextBox>();
        for (var index = 0; index < fields.Count; index++)
        {
            var input = new TextBox
            {
                Text = fields[index].Value, MinHeight = 30, FontSize = 11, Padding = new Thickness(8, 5, 8, 5),
                BorderThickness = new Thickness(0), Background = Brushes.Transparent, VerticalContentAlignment = VerticalAlignment.Center
            };
            inputs.Add(input);
            var field = new StackPanel();
            field.Children.Add(new TextBlock { Text = fields[index].Label, FontSize = 9, Foreground = Brush("#A9BACD"), Margin = new Thickness(0, 0, 0, 4) });
            field.Children.Add(new Border
            {
                Background = Brush("#0B1421"), BorderBrush = Brush("#344660"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5), Child = input
            });
            Grid.SetColumn(field, index * 2);
            fieldGrid.Children.Add(field);
        }
        body.Children.Add(fieldGrid);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var cancel = CaptureReviewActionButton("Cancelar", "#1B2A3D", "#3A526D", 84, (_, _) => dialog.DialogResult = false);
        var save = CaptureReviewActionButton("Continuar", "#1769C2", "#3988E7", 92, (_, _) =>
        {
            dialog.Tag = inputs.Select(input => input.Text.Trim()).ToArray();
            dialog.DialogResult = true;
        }, emphasized: true);
        actions.Children.Add(cancel);
        actions.Children.Add(save);
        body.Children.Add(actions);
        dialog.Content = body;
        if (dialog.ShowDialog() != true || dialog.Tag is not string[] result) return false;
        values = result;
        return true;
    }

    private bool ShowCaptureReviewTextDialog(string title, string text, bool editable, out string value)
    {
        value = text;
        var dialog = new Window
        {
            Title = title, Owner = Window.GetWindow(this), WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 680, Height = 330, MinWidth = 520, MinHeight = 240, ResizeMode = ResizeMode.CanResizeWithGrip,
            Background = Brush("#101B2A"), Foreground = Brush("#E5EDF7"), ShowInTaskbar = false
        };
        var body = new Grid { Margin = new Thickness(14) };
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var editor = new TextBox
        {
            Text = text, IsReadOnly = !editable, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            FontSize = 12, Padding = new Thickness(9), BorderThickness = new Thickness(0),
            Background = Brushes.Transparent, VerticalContentAlignment = VerticalAlignment.Top
        };
        body.Children.Add(new Border
        {
            Background = Brush("#0B1421"), BorderBrush = Brush("#344660"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(1), Child = editor
        });
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var cancel = CaptureReviewActionButton(editable ? "Cancelar" : "Fechar", "#1B2A3D", "#3A526D", 84,
            (_, _) => dialog.DialogResult = false);
        actions.Children.Add(cancel);
        if (editable)
        {
            var apply = CaptureReviewActionButton("Aplicar", "#1769C2", "#3988E7", 92, (_, _) =>
            {
                dialog.Tag = editor.Text;
                dialog.DialogResult = true;
            }, emphasized: true);
            actions.Children.Add(apply);
        }
        body.Children.Add(actions);
        Grid.SetRow(actions, 1);
        dialog.Content = body;
        if (dialog.ShowDialog() == true && dialog.Tag is string result)
        {
            value = result;
            return true;
        }
        return false;
    }

    private async Task AdjustCaptureEventTimesAsync()
    {
        var item = _selectedCaptureEvent;
        var session = _selectedSession;
        if (item is null || session is null) return;
        if (!ShowCaptureReviewInputDialog("Ajustar tempos", "Informe o início e o fim da fala em segundos.",
                [("Início (s)", item.StartTime.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)),
                 ("Fim (s)", item.EndTime?.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) ?? "")], out var values)) return;
        if (!TryReadNumber(values[0], out var start) || !TryReadNumber(values[1], out var end) ||
            start < session.SourceStart || end <= start || end > session.SourceStart + session.RequestedDuration)
        {
            _captureReviewMessage.Text = "Início e fim devem ficar dentro do bloco, e o fim deve ser posterior ao início.";
            return;
        }
        try
        {
            await _api.ReviewEventAsync(item.EventId, "update", new
            {
                start_time = Math.Round(start, 3), end_time = Math.Round(end, 3)
            });
            await RefreshCaptureEventsAsync();
            _captureReviewMessage.Text = "Tempos atualizados.";
        }
        catch (Exception exception) { _captureReviewMessage.Text = $"Não foi possível ajustar os tempos: {exception.Message}"; }
    }

    private async Task MergeAdjacentCaptureEventAsync(int direction)
    {
        var item = _selectedCaptureEvent;
        if (item is null) return;
        var index = _playbackEvents.FindIndex(eventItem => eventItem.EventId == item.EventId);
        var adjacentIndex = index + direction;
        if (index < 0 || adjacentIndex < 0 || adjacentIndex >= _playbackEvents.Count) return;
        var adjacent = _playbackEvents[adjacentIndex];
        if (!string.Equals(adjacent.SessionId, item.SessionId, StringComparison.Ordinal)) return;
        var ids = direction < 0 ? new[] { adjacent.EventId, item.EventId } : new[] { item.EventId, adjacent.EventId };
        var directionText = direction < 0 ? "anterior" : "próxima";
        if (MessageBox.Show(Window.GetWindow(this), $"Juntar esta fala à fala {directionText}? Os eventos originais serão preservados no histórico.",
                "Juntar falas", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            await _api.PostAsync("api/events/merge", new { event_ids = ids });
            await RefreshCaptureEventsAsync();
            await RefreshProjectProgressAsync();
            _captureReviewMessage.Text = "Falas unidas; os registros originais foram preservados.";
        }
        catch (Exception exception) { _captureReviewMessage.Text = $"Não foi possível juntar as falas: {exception.Message}"; }
    }

    private async Task SplitCaptureEventAsync()
    {
        var item = _selectedCaptureEvent;
        if (item?.EndTime is not { } end || end <= item.StartTime) return;
        var playerTime = _browserActive ? _browserTime : _mediaOpened ? VideoPlayer.Position.TotalSeconds : PlayerTimeline.Value;
        var initial = playerTime > item.StartTime && playerTime < end ? playerTime : item.StartTime + (end - item.StartTime) / 2;
        if (!ShowCaptureReviewInputDialog("Dividir fala", "O ponto precisa ficar entre o início e o fim. As evidências e o OCR serão preservados.",
                [("Dividir em (s)", initial.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture))], out var values)) return;
        if (!TryReadNumber(values[0], out var splitTime) || splitTime <= item.StartTime || splitTime >= end)
        {
            _captureReviewMessage.Text = "O ponto de divisão deve ficar entre o início e o fim da fala.";
            return;
        }
        try
        {
            await _api.PostAsync($"api/events/{Uri.EscapeDataString(item.EventId)}/split", new { split_time = Math.Round(splitTime, 3) });
            await RefreshCaptureEventsAsync();
            await RefreshProjectProgressAsync();
            _captureReviewMessage.Text = "Fala dividida; evidências e OCR preservados.";
        }
        catch (Exception exception) { _captureReviewMessage.Text = $"Não foi possível dividir a fala: {exception.Message}"; }
    }

    private async Task ReplaceCaptureEventTextAsync()
    {
        if (!ShowCaptureReviewInputDialog("Substituir texto no projeto", "Pré-visualize as ocorrências antes de aplicar a troca às falas e linhas de dublagem deste projeto.",
                [("Localizar", ""), ("Substituir por", "")], out var values)) return;
        if (string.IsNullOrWhiteSpace(values[0]))
        {
            _captureReviewMessage.Text = "Informe o texto que deseja localizar.";
            return;
        }
        try
        {
            var request = new { find_text = values[0], replace_text = values[1] };
            var preview = await _api.PostAsync("api/events/replace/preview", request);
            var dialogues = preview.TryGetProperty("dialogues", out var dialogueValue) ? dialogueValue.GetInt32() : 0;
            var occurrences = preview.TryGetProperty("occurrences", out var occurrenceValue) ? occurrenceValue.GetInt32() : 0;
            var dubbingLines = preview.TryGetProperty("dubbing_lines", out var linesValue) ? linesValue.GetInt32() : 0;
            if (dialogues == 0)
            {
                _captureReviewMessage.Text = "Nenhuma ocorrência encontrada.";
                return;
            }
            if (MessageBox.Show(Window.GetWindow(this),
                    $"A troca afeta {occurrences} ocorrência(s) em {dialogues} fala(s) e {dubbingLines} linha(s) de dublagem. Aplicar ao projeto?",
                    "Confirmar substituição", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            await _api.PostAsync("api/events/replace", request);
            await RefreshCaptureEventsAsync();
            await RefreshProjectProgressAsync();
            _captureReviewMessage.Text = $"Substituição aplicada: {occurrences} ocorrência(s).";
        }
        catch (Exception exception) { _captureReviewMessage.Text = $"Não foi possível substituir o texto: {exception.Message}"; }
    }

    private static readonly IReadOnlyDictionary<string, string> CaptureEvidenceLabels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["pre_1000"] = "−1000 ms",
        ["pre_500"] = "−500 ms",
        ["pre_250"] = "−250 ms",
        ["start"] = "Início",
        ["best"] = "Estável",
        ["end"] = "Fim",
        ["post_250"] = "+250 ms",
        ["crop"] = "Crop (legenda)",
        ["ocr_retry_crop"] = "Recorte da nova leitura",
        ["ocr_retry_frame"] = "Frame da nova leitura",
        ["ocr_retry_speaker_crop"] = "Personagem · nova leitura",
        ["speaker_crop_original"] = "Recorte do personagem",
        ["best_at_activation"] = "Melhor imagem na ativação",
        ["crop_at_activation"] = "Recorte na ativação",
        ["best_final"] = "Melhor quadro final",
        ["resume_crop_original"] = "Recorte após retomada"
    };

    private sealed record CaptureReviewCharacterOption(
        string CharacterId, string Label, string Color, Brush Foreground, ImageSource? Photo);
    private sealed record CaptureDetectedCharacter(string Name, string? ProfileId);

    private sealed record CaptureEvidenceAsset(string Kind, string Path, string Label);

    private static List<CaptureEvidenceAsset> CaptureEvidenceFor(ReviewEvent item)
    {
        var result = new List<CaptureEvidenceAsset>();
        var knownPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? kind, string? path, string? label = null)
        {
            if (string.IsNullOrWhiteSpace(path) || !knownPaths.Add(path)) return;
            kind = string.IsNullOrWhiteSpace(kind) ? "evidence" : kind;
            label ??= CaptureEvidenceLabels.TryGetValue(kind, out var knownLabel)
                ? knownLabel
                : System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(kind.Replace('_', ' '));
            result.Add(new CaptureEvidenceAsset(kind, path, label));
        }

        if (item.OcrObservations.ValueKind == JsonValueKind.Array)
        {
            var latestRetry = item.OcrObservations.EnumerateArray().Reverse().FirstOrDefault(observation =>
                observation.ValueKind == JsonValueKind.Object &&
                observation.TryGetProperty("source", out var source) && source.GetString() == "manual_retry");
            if (latestRetry.ValueKind == JsonValueKind.Object &&
                latestRetry.TryGetProperty("image_assets", out var retryAssets) && retryAssets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in retryAssets.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object) continue;
                    var kind = asset.TryGetProperty("kind", out var kindValue) ? kindValue.GetString() : null;
                    var path = asset.TryGetProperty("path", out var pathValue) ? pathValue.GetString() : null;
                    Add(kind, path);
                }
            }
        }

        Add("crop", item.CropPath);
        if (item.Assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in item.Assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object) continue;
                var kind = asset.TryGetProperty("kind", out var kindValue) ? kindValue.GetString() : null;
                var path = asset.TryGetProperty("path", out var pathValue) ? pathValue.GetString() : null;
                Add(kind, path);
            }
        }

        // Older sessions can have only the dedicated path columns populated.
        Add("start", item.StartFramePath);
        Add("pre_250", item.BeforeFramePath);
        Add("best", item.BestFramePath);
        Add("end", item.EndFramePath);
        return result;
    }

    private async Task LoadCaptureEventEvidenceAsync(ReviewEvent item)
    {
        _captureEventEvidenceLoad?.Cancel();
        var load = new CancellationTokenSource();
        _captureEventEvidenceLoad = load;
        var token = load.Token;
        _captureEventImage.Source = null;
        _captureEventImageCaption.Text = "Carregando imagens de evidência…";
        _captureEventImageThumbnails.Children.Clear();
        var assets = CaptureEvidenceFor(item);
        _captureEventEvidenceCount.Text = assets.Count == 1 ? "1 imagem de evidência" : $"{assets.Count} imagens de evidência";
        if (assets.Count == 0)
        {
            _captureEventImageCaption.Text = "Sem imagem disponível para este evento";
            _captureEventImageThumbnails.Children.Add(new TextBlock
            {
                Text = "Nenhuma evidência visual foi salva para esta fala.",
                Foreground = Brush("#91A6BF"), FontSize = 9, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8), VerticalAlignment = VerticalAlignment.Center
            });
            return;
        }

        var buttons = new List<Button>(assets.Count);
        foreach (var asset in assets)
        {
            var thumbnail = new Image { Height = 43, Stretch = System.Windows.Media.Stretch.Uniform, Margin = new Thickness(1) };
            var label = new TextBlock
            {
                Text = asset.Label, Foreground = Brush("#B8C8DA"), FontSize = 8,
                TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis,
                TextAlignment = TextAlignment.Center, MaxHeight = 23, VerticalAlignment = VerticalAlignment.Center
            };
            var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(thumbnail);
            content.Children.Add(label);
            var button = new Button
            {
                Content = content, Tag = asset.Path,
                Background = Brush("#101B2A"), BorderBrush = Brush("#344760"),
                BorderThickness = new Thickness(1), Padding = new Thickness(3), Margin = new Thickness(2),
                MinHeight = 72, ToolTip = asset.Label, FontSize = 8, FontWeight = FontWeights.Normal
            };
            button.Click += async (_, _) => await ShowCaptureEventEvidenceAsync(item, asset, button);
            buttons.Add(button);
            _captureEventImageThumbnails.Children.Add(button);
        }

        for (var index = 0; index < assets.Count; index++)
        {
            if (token.IsCancellationRequested || _selectedCaptureEvent?.EventId != item.EventId) return;
            try
            {
                var bytes = await _api.GetEventAssetAsync(_project.ProjectId, item.SessionId, assets[index].Path, token);
                if (token.IsCancellationRequested || _selectedCaptureEvent?.EventId != item.EventId) return;
                var thumbnail = DecodeCaptureEvidenceImage(bytes, 150);
                if (buttons[index].Content is StackPanel stack && stack.Children[0] is Image thumbImage)
                    thumbImage.Source = thumbnail;
                if (index == 0)
                {
                    buttons[index].Background = Brush("#123D70");
                    buttons[index].BorderBrush = Brush("#3B96F4");
                    _captureEventImage.Source = DecodeCaptureEvidenceImage(bytes);
                    _captureEventImageCaption.Text = assets[index].Label;
                }
            }
            catch (OperationCanceledException) { return; }
            catch
            {
                if (buttons[index].Content is StackPanel stack && stack.Children[1] is TextBlock label)
                    label.Text = $"{assets[index].Label}\nIndisponível";
            }
        }
    }

    private async Task ShowCaptureEventEvidenceAsync(ReviewEvent item, CaptureEvidenceAsset asset, Button button)
    {
        if (_selectedCaptureEvent?.EventId != item.EventId) return;
        foreach (var thumbnail in _captureEventImageThumbnails.Children.OfType<Button>())
        {
            var active = ReferenceEquals(thumbnail, button);
            thumbnail.Background = Brush(active ? "#123D70" : "#101B2A");
            thumbnail.BorderBrush = Brush(active ? "#3B96F4" : "#344760");
        }
        _captureEventImageCaption.Text = asset.Label;
        try
        {
            var token = _captureEventEvidenceLoad?.Token ?? CancellationToken.None;
            var bytes = await _api.GetEventAssetAsync(_project.ProjectId, item.SessionId, asset.Path, token);
            if (!token.IsCancellationRequested && _selectedCaptureEvent?.EventId == item.EventId)
                _captureEventImage.Source = DecodeCaptureEvidenceImage(bytes);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (_selectedCaptureEvent?.EventId == item.EventId)
            {
                _captureEventImage.Source = null;
                _captureEventImageCaption.Text = $"{asset.Label} · imagem indisponível";
            }
        }
    }

    private static BitmapImage DecodeCaptureEvidenceImage(byte[] bytes, int? decodePixelWidth = null)
    {
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        if (decodePixelWidth is > 0) bitmap.DecodePixelWidth = decodePixelWidth.Value;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void DrawCaptureTimeline()
    {
        if (_captureTimelineCanvas is null) return;
        _captureTimelineCanvas.Children.Clear();
        _captureTimelinePlayhead = null;
        var session = _selectedSession;
        if (session?.SourceType == "game")
        {
            DrawRealCaptureTimeline();
            return;
        }
        var duration = session?.RequestedDuration ?? 0;
        if (session is null || duration <= 0)
        {
            _captureTimelineCanvas.Width = 900;
            _captureTimelineCanvas.Children.Add(new TextBlock { Text = "Selecione um bloco com duração para visualizar os eventos no tempo.", Foreground = Brush("#A9BACD"), Margin = new Thickness(8) });
            UpdateCaptureTimelineNavigatorPlayhead();
            return;
        }
        var timelineWidth = Math.Clamp(duration * _captureTimelinePixelsPerSecond,
            Math.Max(900, _captureTimelineScroll.ViewportWidth), 20000);
        if (Math.Abs(_captureTimelineCanvas.Width - timelineWidth) > 1) _captureTimelineCanvas.Width = timelineWidth;
        var sourceStart = session.SourceStart;
        var tickSeconds = new[] { 5d, 10, 15, 30, 60, 120, 300, 600, 1200 }
            .FirstOrDefault(step => step * timelineWidth / duration >= 90);
        if (tickSeconds <= 0) tickSeconds = 1800;
        for (var seconds = 0d; seconds <= duration + 0.01; seconds += tickSeconds)
        {
            var x = seconds / duration * timelineWidth;
            var tick = new Rectangle { Width = 1, Height = 53, Fill = Brush("#1B2C40"), IsHitTestVisible = false };
            Canvas.SetLeft(tick, x); Canvas.SetTop(tick, 15); _captureTimelineCanvas.Children.Add(tick);
            var label = new TextBlock { Text = FormatTime(sourceStart + seconds), FontSize = 9, Foreground = Brush("#9CB6CD"), IsHitTestVisible = false };
            Canvas.SetLeft(label, Math.Max(2, x + 3)); Canvas.SetTop(label, 1); _captureTimelineCanvas.Children.Add(label);
        }
        var trackLine = new Rectangle { Width = timelineWidth, Height = 1, Fill = Brush("#2E84C8"),
            Opacity = 0.85, IsHitTestVisible = false };
        Canvas.SetLeft(trackLine, 0); Canvas.SetTop(trackLine, 57); _captureTimelineCanvas.Children.Add(trackLine);
        var timelineDragTargets = new List<(string EventId, Rectangle Bar, Rectangle Stem,
            System.Windows.Shapes.Ellipse Head, Thumb Move, Thumb Start, Thumb End)>();
        void BringTimelineEventToFront(string eventId)
        {
            foreach (var targets in timelineDragTargets)
            {
                var active = targets.EventId == eventId;
                Panel.SetZIndex(targets.Bar, active ? 9 : 1);
                Panel.SetZIndex(targets.Stem, active ? 10 : 2);
                Panel.SetZIndex(targets.Head, active ? 11 : 3);
                Panel.SetZIndex(targets.Move, active ? 12 : 4);
                Panel.SetZIndex(targets.Start, active ? 13 : 6);
                Panel.SetZIndex(targets.End, active ? 13 : 6);
            }
        }
        for (var index = 0; index < _captureEvents.Count; index++)
        {
            var item = _captureEvents[index];
            var relativeStart = item.StartTime >= sourceStart ? item.StartTime - sourceStart : item.StartTime;
            var relativeEnd = item.EndTime is { } end ? (end >= sourceStart ? end - sourceStart : end) : relativeStart + 1.2;
            if (relativeEnd < 0 || relativeStart > duration) continue;
            var x = Math.Clamp(relativeStart / duration * timelineWidth, 0, timelineWidth);
            var width = Math.Clamp(Math.Max(0.05, relativeEnd - relativeStart) / duration * timelineWidth,
                3, Math.Max(3, timelineWidth - x));
            var selected = _captureTimelineSelectedIds.Contains(item.EventId) || item == _selectedCaptureEvent;
            var confirmed = item.ReviewStatus is "accepted" or "corrected";
            var pinColor = CaptureTimelineSpeakerColor(item);
            var normalizedStart = item.StartTime >= sourceStart ? item.StartTime : sourceStart + item.StartTime;
            var normalizedEnd = item.EndTime is { } eventEnd
                ? (eventEnd >= sourceStart ? eventEnd : sourceStart + eventEnd)
                : normalizedStart + 1.2;
            var minimumEventDuration = Math.Min(0.05, duration);
            var rangeEnd = sourceStart + duration;
            normalizedStart = Math.Clamp(normalizedStart, sourceStart, Math.Max(sourceStart, rangeEnd - minimumEventDuration));
            normalizedEnd = Math.Clamp(normalizedEnd, normalizedStart + minimumEventDuration, rangeEnd);
            var bar = new Rectangle
            {
                Width = width, Height = 15,
                Fill = Brush(confirmed ? "#159668" : "#8392A2"),
                Stroke = selected ? Brush("#F2FAFF") : Brush(confirmed ? "#57D8A1" : "#B5C2CE"),
                StrokeThickness = selected ? 2 : 1, Opacity = item.ReviewStatus == "discarded" ? 0.45 : 1,
                RadiusX = 2, RadiusY = 2,
                ToolTip = $"{item.TimeLabel}–{item.EndLabel} · {item.CharacterLabel} · {item.StatusLabel}\n{item.TextForList}",
                IsHitTestVisible = false
            };
            void SelectTimelineEvent(object? _, MouseButtonEventArgs e)
            {
                if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
                {
                    if (!_captureTimelineSelectedIds.Add(item.EventId)) _captureTimelineSelectedIds.Remove(item.EventId);
                }
                else { _captureTimelineSelectedIds.Clear(); _captureTimelineSelectedIds.Add(item.EventId); }
                SelectCaptureEventInGrid(item, revealIfFiltered: true);
                if (_captureSelectionMovesPlayhead) SeekPreviewToEvent(item);
                DrawCaptureTimeline();
                e.Handled = true;
            }
            bar.MouseLeftButtonUp += SelectTimelineEvent;
            Canvas.SetLeft(bar, x);
            Canvas.SetTop(bar, 43);
            Panel.SetZIndex(bar, selected ? 5 : 1);
            _captureTimelineCanvas.Children.Add(bar);
            var stem = new Rectangle { Width = 1.5, Height = 11, Fill = pinColor, IsHitTestVisible = false };
            Canvas.SetLeft(stem, x - 0.75); Canvas.SetTop(stem, 32);
            Panel.SetZIndex(stem, selected ? 6 : 2); _captureTimelineCanvas.Children.Add(stem);
            var head = new System.Windows.Shapes.Ellipse
            {
                Width = 9, Height = 9, Fill = pinColor, Stroke = Brush("#EDF7FF"), StrokeThickness = 1.2,
                ToolTip = $"Início exato: {item.TimeLabel} · {item.CharacterLabel}\n{item.TextForList}", Cursor = Cursors.Hand
            };
            head.MouseLeftButtonUp += SelectTimelineEvent;
            Canvas.SetLeft(head, x - 4.5); Canvas.SetTop(head, 24);
            Panel.SetZIndex(head, selected ? 7 : 3); _captureTimelineCanvas.Children.Add(head);

            var moveTarget = new Thumb
            {
                Width = Math.Max(22, width), Height = 15, Background = Brush("Transparent"),
                Template = (ControlTemplate)FindResource("CaptureTimelineEventHitTargetTemplate"),
                Focusable = false, IsTabStop = false, Cursor = Cursors.SizeAll,
                ToolTip = "Clique ou arraste o centro para mover a fala. Use as extremidades para ajustar início e fim."
            };
            var gripWidth = Math.Min(14, Math.Max(3, width / 3));
            var startGrip = new Thumb
            {
                Width = gripWidth, Height = 15, Background = Brush("Transparent"),
                Template = (ControlTemplate)FindResource("CaptureTimelineResizeGripTemplate"),
                Focusable = false, IsTabStop = false, Cursor = Cursors.SizeWE,
                ToolTip = "Arraste para ajustar o início da fala."
            };
            var endGrip = new Thumb
            {
                Width = gripWidth, Height = 15, Background = Brush("Transparent"),
                Template = (ControlTemplate)FindResource("CaptureTimelineResizeGripTemplate"),
                Focusable = false, IsTabStop = false, Cursor = Cursors.SizeWE,
                ToolTip = "Arraste para ajustar o fim da fala."
            };
            UpdateCaptureTimelineEventHitTargets(moveTarget, startGrip, endGrip, bar);
            Canvas.SetTop(moveTarget, 43);
            Canvas.SetTop(startGrip, 43);
            Canvas.SetTop(endGrip, 43);
            Panel.SetZIndex(moveTarget, selected ? 8 : 4);
            Panel.SetZIndex(startGrip, selected ? 10 : 6);
            Panel.SetZIndex(endGrip, selected ? 10 : 6);
            _captureTimelineCanvas.Children.Add(moveTarget);
            _captureTimelineCanvas.Children.Add(startGrip);
            _captureTimelineCanvas.Children.Add(endGrip);
            timelineDragTargets.Add((item.EventId, bar, stem, head, moveTarget, startGrip, endGrip));

            var pointerDownCanvasX = 0d;
            var draggedPixels = 0d;
            var proposedStart = normalizedStart;
            var proposedEnd = normalizedEnd;
            var editMode = CaptureTimelineEditMode.Move;
            var isDragging = false;
            var hasMoved = false;
            var dragCanceled = false;
            void AttachDragBehavior(Thumb target, CaptureTimelineEditMode targetMode)
            {
                target.PreviewMouseLeftButtonDown += (_, e) =>
                {
                    pointerDownCanvasX = e.GetPosition(_captureTimelineCanvas).X;
                    hasMoved = false;
                    dragCanceled = false;
                    proposedStart = normalizedStart;
                    proposedEnd = normalizedEnd;
                };
                target.DragStarted += (_, _) =>
                {
                    isDragging = true;
                    hasMoved = false;
                    draggedPixels = 0;
                    proposedStart = normalizedStart;
                    proposedEnd = normalizedEnd;
                    editMode = targetMode;
                    if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0)
                    {
                        if (!_captureTimelineSelectedIds.Add(item.EventId)) _captureTimelineSelectedIds.Remove(item.EventId);
                    }
                    else
                    {
                        _captureTimelineSelectedIds.Clear();
                        _captureTimelineSelectedIds.Add(item.EventId);
                    }
                    SelectCaptureEventInGrid(item, revealIfFiltered: true);
                    bar.Stroke = Brush("#F2FAFF");
                    bar.StrokeThickness = 2;
                    BringTimelineEventToFront(item.EventId);
                };
                target.DragDelta += (_, _) =>
                {
                    // Use the absolute pointer position in timeline-canvas coordinates. Thumb
                    // deltas are relative and can drift when the event bar changes under capture.
                    draggedPixels = Mouse.GetPosition(_captureTimelineCanvas).X - pointerDownCanvasX;
                    hasMoved |= Math.Abs(draggedPixels) >= 1;
                    var secondsPerPixel = duration / Math.Max(1, timelineWidth);
                    var deltaSeconds = draggedPixels * secondsPerPixel;
                    var originalDuration = Math.Max(minimumEventDuration, normalizedEnd - normalizedStart);
                    switch (editMode)
                    {
                        case CaptureTimelineEditMode.Move:
                            proposedStart = Math.Clamp(normalizedStart + deltaSeconds, sourceStart, rangeEnd - originalDuration);
                            proposedEnd = proposedStart + originalDuration;
                            break;
                        case CaptureTimelineEditMode.ResizeStart:
                            proposedStart = Math.Clamp(normalizedStart + deltaSeconds, sourceStart, normalizedEnd - minimumEventDuration);
                            proposedEnd = normalizedEnd;
                            break;
                        default:
                            proposedStart = normalizedStart;
                            proposedEnd = Math.Clamp(normalizedEnd + deltaSeconds, normalizedStart + minimumEventDuration, rangeEnd);
                            break;
                    }
                    proposedStart = Math.Round(proposedStart, 3);
                    proposedEnd = Math.Round(proposedEnd, 3);
                    UpdateCaptureTimelineEventDragVisual(bar, stem, head, proposedStart, proposedEnd,
                        sourceStart, duration, timelineWidth);
                };
                target.DragCompleted += async (_, e) =>
                {
                    isDragging = false;
                    target.Cursor = targetMode == CaptureTimelineEditMode.Move ? Cursors.SizeAll : Cursors.SizeWE;
                    if (e.Canceled || !hasMoved || (Math.Abs(proposedStart - normalizedStart) < 0.001 &&
                                      Math.Abs(proposedEnd - normalizedEnd) < 0.001))
                    {
                        if (e.Canceled)
                        {
                            dragCanceled = true;
                            DrawCaptureTimeline();
                        }
                        else if (hasMoved) DrawCaptureTimeline();
                        return;
                    }
                    try
                    {
                        var changes = new Dictionary<string, object?>
                        {
                            ["start_time"] = proposedStart
                        };
                        if (item.EndTime is not null || editMode != CaptureTimelineEditMode.Move)
                            changes["end_time"] = proposedEnd;
                        await _api.ReviewEventAsync(item.EventId, "update", changes);
                        UpdateCaptureTimelineEventHitTargets(moveTarget, startGrip, endGrip, bar);
                        BringTimelineEventToFront(item.EventId);
                        _captureTimelineSelectedIds.Clear();
                        _captureTimelineSelectedIds.Add(item.EventId);
                        var savedEnd = item.EndTime is not null || editMode != CaptureTimelineEditMode.Move
                            ? proposedEnd : (double?)null;
                        normalizedStart = proposedStart;
                        normalizedEnd = proposedEnd;
                        ApplyCaptureEventTimesToUi(item, proposedStart, savedEnd, redrawTimeline: false);
                        bar.ToolTip = $"{item.TimeLabel}–{item.EndLabel} · {item.CharacterLabel}\n{item.TextForList}";
                        head.ToolTip = $"Início exato: {item.TimeLabel} · {item.CharacterLabel}\n{item.TextForList}";
                        SeekCapturePreview(proposedStart);
                        var message = editMode switch
                        {
                            CaptureTimelineEditMode.ResizeStart => $"Início da fala ajustado para {FormatTime(proposedStart)}.",
                            CaptureTimelineEditMode.ResizeEnd => $"Fim da fala ajustado para {FormatTime(proposedEnd)}.",
                            _ => $"Fala deslocada para {FormatTime(proposedStart)}–{FormatTime(proposedEnd)}."
                        };
                        SetStatus(message);
                    }
                    catch (Exception exception)
                    {
                        await RefreshCaptureEventsAsync();
                        _captureTimelineSelectedIds.Clear();
                        _captureTimelineSelectedIds.Add(item.EventId);
                        DrawCaptureTimeline();
                        SetStatus($"Não foi possível ajustar a fala: {exception.Message}");
                    }
                };
                target.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, e) =>
                {
                    if (!isDragging && !hasMoved && !dragCanceled)
                        SelectTimelineEvent(target, e);
                    e.Handled = true;
                }), handledEventsToo: true);
            }

            AttachDragBehavior(moveTarget, CaptureTimelineEditMode.Move);
            AttachDragBehavior(startGrip, CaptureTimelineEditMode.ResizeStart);
            AttachDragBehavior(endGrip, CaptureTimelineEditMode.ResizeEnd);
        }
        foreach (var marker in _captureTimelineMarkers)
        {
            if (marker.SourceTime < sourceStart || marker.SourceTime > sourceStart + duration) continue;
            var x = (marker.SourceTime - sourceStart) / duration * timelineWidth;
            var pin = new Rectangle { Width = 10, Height = 10, Fill = Brush("#E7B65C"), Stroke = Brush("#FFF3CC"), StrokeThickness = 1,
                ToolTip = $"{marker.Label} · {FormatTime(marker.SourceTime)} · duplo clique para remover", Cursor = Cursors.Hand };
            pin.MouseLeftButtonUp += async (_, e) =>
            {
                e.Handled = true;
                if (e.ClickCount >= 2) await RemoveCaptureAudioMarkerAsync(marker);
                else SeekCapturePreview(marker.SourceTime);
            };
            Canvas.SetLeft(pin, x - 5); Canvas.SetTop(pin, 62); _captureTimelineCanvas.Children.Add(pin);
        }
        _captureTimelinePlayhead = new Rectangle { Width = 2, Height = 72, Fill = Brush("#329BFF"), IsHitTestVisible = false };
        Panel.SetZIndex(_captureTimelinePlayhead, 10);
        _captureTimelineCanvas.Children.Add(_captureTimelinePlayhead);
        UpdateCaptureTimelinePlayhead();
        SyncCaptureTimelineNavigator();
    }

    private void DrawRealCaptureTimeline()
    {
        var scale = Math.Max(30, _captureTimelinePixelsPerSecond * 18);
        var ordered = _captureEvents.OrderBy(item => item.Sequence).ThenBy(item => item.CapturedAt).ToList();
        var positions = new List<(ReviewEvent Event, double Start, double Width)>();
        var cursor = 0d;
        foreach (var item in ordered)
        {
            var seconds = Math.Clamp((item.EndTime ?? item.StartTime + 1.2) - item.StartTime, 1.2, 15);
            var width = Math.Max(120, seconds * scale);
            positions.Add((item, cursor, width));
            cursor += width + scale; // One second of empty space between captions.
        }
        _captureTimelineCanvas.Width = Math.Max(900, cursor + 20);
        if (positions.Count == 0)
        {
            _captureTimelineCanvas.Children.Add(new TextBlock
            {
                Text = "Aguardando legendas da Captura Real…",
                Foreground = Brush("#A9BACD"), Margin = new Thickness(8)
            });
            return;
        }
        foreach (var (item, start, width) in positions)
        {
            var selected = _captureTimelineSelectedIds.Contains(item.EventId) || item == _selectedCaptureEvent;
            var confirmed = item.ReviewStatus is "accepted" or "corrected";
            var time = DateTimeOffset.TryParse(item.CapturedAt, out var captured)
                ? captured.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss") : item.TimeLabel;
            var caption = new TextBlock
            {
                Text = $"#{item.Sequence} · {time}", FontSize = 9,
                Foreground = Brush("#A9C3D4"), IsHitTestVisible = false
            };
            Canvas.SetLeft(caption, start + 3);
            Canvas.SetTop(caption, 9);
            _captureTimelineCanvas.Children.Add(caption);
            var bar = new Border
            {
                Width = width, Height = 22,
                Background = Brush(confirmed ? "#159668" : "#8392A2"),
                BorderBrush = Brush(selected ? "#F2FAFF" : "#B5C2CE"),
                BorderThickness = new Thickness(selected ? 2 : 1),
                CornerRadius = new CornerRadius(3),
                Opacity = item.ReviewStatus == "discarded" ? 0.45 : 1,
                ToolTip = $"#{item.Sequence} · {time} · {item.StatusLabel}\n{item.TextForList}" +
                    (item.GameTriggerIds.Count > 0 ? $"\nID do jogo: {string.Join(", ", item.GameTriggerIds)}" : ""),
                Child = new TextBlock
                {
                    Text = item.TextForList, TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(4, 2, 4, 0), Foreground = Brushes.White,
                    IsHitTestVisible = false
                }
            };
            bar.MouseLeftButtonUp += (_, e) =>
            {
                _captureTimelineSelectedIds.Clear();
                _captureTimelineSelectedIds.Add(item.EventId);
                SelectCaptureEventInGrid(item, revealIfFiltered: true);
                DrawCaptureTimeline();
                e.Handled = true;
            };
            Canvas.SetLeft(bar, start);
            Canvas.SetTop(bar, 38);
            _captureTimelineCanvas.Children.Add(bar);
        }
        SyncCaptureTimelineNavigator();
    }

    private static void UpdateCaptureTimelineEventDragVisual(Rectangle bar, Rectangle stem,
        System.Windows.Shapes.Ellipse head, double start, double end, double sourceStart, double duration, double timelineWidth)
    {
        var x = Math.Clamp((start - sourceStart) / duration * timelineWidth, 0, timelineWidth);
        var width = Math.Clamp(Math.Max(0.05, end - start) / duration * timelineWidth,
            3, Math.Max(3, timelineWidth - x));
        bar.Width = width;
        Canvas.SetLeft(bar, x);
        Canvas.SetLeft(stem, x - 0.75);
        Canvas.SetLeft(head, x - 4.5);
        // Keep the Thumb stationary while it owns capture; the bar and its visible
        // endpoints follow the absolute pointer position until the drag completes.
    }

    private static void UpdateCaptureTimelineEventHitTargets(Thumb moveTarget, Thumb startGrip, Thumb endGrip, Rectangle bar)
    {
        var x = Canvas.GetLeft(bar);
        var width = bar.Width;
        var moveWidth = Math.Max(22, width);
        var gripWidth = Math.Min(14, Math.Max(3, width / 3));
        moveTarget.Width = moveWidth;
        startGrip.Width = gripWidth;
        endGrip.Width = gripWidth;
        Canvas.SetLeft(moveTarget, x - (moveWidth - width) / 2);
        Canvas.SetLeft(startGrip, x - gripWidth / 2);
        Canvas.SetLeft(endGrip, x + width - gripWidth / 2);
    }

    private Brush CaptureTimelineSpeakerColor(ReviewEvent item)
    {
        var profile = _captureTimelineCharacterColors.FirstOrDefault(character =>
            !string.IsNullOrWhiteSpace(item.CharacterProfileId) &&
            string.Equals(character.CharacterId, item.CharacterProfileId, StringComparison.OrdinalIgnoreCase));
        if (profile is null && !string.IsNullOrWhiteSpace(item.Character))
        {
            var name = NormalizeTimelineCharacterName(item.Character);
            var matches = _captureTimelineCharacterColors.Where(character =>
                NormalizeTimelineCharacterName(character.Name) == name ||
                NormalizeTimelineCharacterName(character.Alias) == name).ToList();
            if (!string.IsNullOrWhiteSpace(item.RegionId))
                profile = matches.FirstOrDefault(character =>
                    string.Equals(character.RoiId, item.RegionId, StringComparison.OrdinalIgnoreCase));
            if (profile is null && matches.Select(character => character.Color).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
                profile = matches.FirstOrDefault();
        }
        var color = profile?.Color;
        return color is { Length: 7 } && color[0] == '#' && color[1..].All(Uri.IsHexDigit)
            ? Brush(color) : Brush("#A9C3D4");
    }

    private static string NormalizeTimelineCharacterName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var clean = new string(value.Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant()
            .Where(character => char.IsLetterOrDigit(character) || character == '_' || char.IsWhiteSpace(character)).ToArray());
        return string.Join(' ', clean.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private void UpdateCaptureTimelinePlayhead()
    {
        if (_captureTimelinePlayhead is null || _selectedSession is null || _selectedSession.RequestedDuration <= 0)
        {
            UpdateCaptureTimelineNavigatorPlayhead();
            return;
        }
        var position = (PlayerTimeline.Value - _selectedSession.SourceStart) /
            _selectedSession.RequestedDuration * _captureTimelineCanvas.Width;
        Canvas.SetLeft(_captureTimelinePlayhead, Math.Clamp(position, 0, _captureTimelineCanvas.Width));
        Canvas.SetTop(_captureTimelinePlayhead, 0);
        UpdateCaptureTimelineNavigatorPlayhead();
        if (_captureTimelineFollowing && position >= 0)
            _captureTimelineScroll.ScrollToHorizontalOffset(Math.Max(0, position - _captureTimelineScroll.ViewportWidth / 3));
    }

    private void UpdateCaptureTimelineNavigatorPlayhead()
    {
        if (_captureTimelineNavigatorOverlay is null || _captureTimelineNavigatorPlayhead is null) return;
        var session = _selectedSession;
        if (session is null || session.RequestedDuration <= 0 || _captureTimelineNavigatorOverlay.ActualWidth <= 0)
        {
            _captureTimelineNavigatorPlayhead.Visibility = Visibility.Collapsed;
            return;
        }
        var relative = (PlayerTimeline.Value - session.SourceStart) / session.RequestedDuration;
        _captureTimelineNavigatorPlayhead.Visibility = relative is >= 0 and <= 1
            ? Visibility.Visible : Visibility.Collapsed;
        Canvas.SetLeft(_captureTimelineNavigatorPlayhead,
            Math.Clamp(relative * _captureTimelineNavigatorOverlay.ActualWidth - 1, 0,
                Math.Max(0, _captureTimelineNavigatorOverlay.ActualWidth - 2)));
        Canvas.SetTop(_captureTimelineNavigatorPlayhead, 1);
    }

    private void CaptureTimelineCanvas_Click(object sender, MouseButtonEventArgs e)
    {
        if (_selectedSession is null || _selectedSession.RequestedDuration <= 0) return;
        var sourceTime = _selectedSession.SourceStart +
            Math.Clamp(e.GetPosition(_captureTimelineCanvas).X / Math.Max(1, _captureTimelineCanvas.Width), 0, 1) * _selectedSession.RequestedDuration;
        SeekCapturePreview(sourceTime);
    }

    private void CaptureTimelineScroll_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || _captureTimelineScroll.ExtentWidth <= _captureTimelineScroll.ViewportWidth)
            return;

        _captureTimelineMiddleDragStartPoint = e.GetPosition(_captureTimelineScroll);
        _captureTimelineMiddleDragStartOffset = _captureTimelineScroll.HorizontalOffset;
        _captureTimelineMiddleDragging = _captureTimelineScroll.CaptureMouse();
        if (_captureTimelineMiddleDragging)
            _captureTimelineScroll.Cursor = Cursors.Hand;
        e.Handled = true;
    }

    private void CaptureTimelineScroll_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_captureTimelineMiddleDragging || e.MiddleButton != MouseButtonState.Pressed)
            return;

        var currentPoint = e.GetPosition(_captureTimelineScroll);
        var horizontalDelta = currentPoint.X - _captureTimelineMiddleDragStartPoint.X;
        _captureTimelineScroll.ScrollToHorizontalOffset(_captureTimelineMiddleDragStartOffset - horizontalDelta);
        e.Handled = true;
    }

    private void CaptureTimelineScroll_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || !_captureTimelineMiddleDragging)
            return;

        EndCaptureTimelineMiddleDrag(releaseMouse: true);
        e.Handled = true;
    }

    private void CaptureTimelineScroll_LostMouseCapture(object sender, MouseEventArgs e) =>
        EndCaptureTimelineMiddleDrag(releaseMouse: false);

    private void EndCaptureTimelineMiddleDrag(bool releaseMouse)
    {
        if (!_captureTimelineMiddleDragging) return;
        _captureTimelineMiddleDragging = false;
        _captureTimelineScroll.Cursor = null;
        if (releaseMouse && _captureTimelineScroll.IsMouseCaptured)
            _captureTimelineScroll.ReleaseMouseCapture();
    }

    private void SeekCapturePreview(double sourceTime)
    {
        var value = ClampPlayerTimelineValue(sourceTime);
        PlayerTimeline.Value = value;
        if (_browserActive) SeekBrowser(value);
        else if (_mediaOpened) VideoPlayer.Position = TimeSpan.FromSeconds(value);
        else if (_mediaFailed)
        {
            if (_isPlaying) StartFfmpegPlayback(value);
            else _ = PreviewStillFrameAtAsync(value);
        }
        UpdateCaptureTimelinePlayhead();
    }

    private double CaptureTimelineStep()
    {
        if (!TryReadNumber(_captureTimelineStepInput.Text, out var step) || step <= 0)
        {
            _captureTimelineStepInput.Text = "1";
            return 1;
        }
        return Math.Min(step, 120);
    }

    private void NavigateCaptureDialogue(int direction)
    {
        var now = PlayerTimeline.Value;
        var candidates = _captureEvents.Where(item => item.ReviewStatus != "discarded").OrderBy(item => item.StartTime).ToList();
        if (candidates.Count == 0) return;
        var target = direction < 0 ? candidates.LastOrDefault(item => item.StartTime < now - 0.04) ?? candidates[0]
            : candidates.FirstOrDefault(item => item.StartTime > now + 0.04) ?? candidates[^1];
        _captureTimelineSelectedIds.Clear(); _captureTimelineSelectedIds.Add(target.EventId);
        SelectCaptureEventInGrid(target, revealIfFiltered: true);
        if (_captureSelectionMovesPlayhead) SeekCapturePreview(target.StartTime);
        DrawCaptureTimeline();
    }

    private void ToggleCapturePinSelection()
    {
        if (_captureTimelineSelectedIds.Count == _captureEvents.Count) _captureTimelineSelectedIds.Clear();
        else foreach (var item in _captureEvents) _captureTimelineSelectedIds.Add(item.EventId);
        DrawCaptureTimeline();
    }

    private void ZoomCaptureTimeline(double factor)
    {
        _captureTimelinePixelsPerSecond = Math.Clamp(_captureTimelinePixelsPerSecond * factor, 0.2, 30);
        DrawCaptureTimeline();
        ScheduleSaveCaptureTimelinePreferences();
    }

    private void FitCaptureTimeline()
    {
        if (_selectedSession is null || _selectedSession.RequestedDuration <= 0) return;
        _captureTimelinePixelsPerSecond = Math.Max(0.2, _captureTimelineScroll.ViewportWidth / _selectedSession.RequestedDuration);
        DrawCaptureTimeline();
        _captureTimelineScroll.ScrollToHorizontalOffset(0);
        ScheduleSaveCaptureTimelinePreferences();
    }

    private CaptureTimelinePreferences LoadCaptureTimelinePreferences()
    {
        try
        {
            if (!File.Exists(_captureTimelinePreferencesPath)) return new CaptureTimelinePreferences();
            var saved = JsonSerializer.Deserialize<CaptureTimelinePreferences>(File.ReadAllText(_captureTimelinePreferencesPath));
            if (saved is null) return new CaptureTimelinePreferences();
            saved.Sessions ??= new Dictionary<string, CaptureTimelineViewState>(StringComparer.Ordinal);
            saved.Sessions = new Dictionary<string, CaptureTimelineViewState>(saved.Sessions, StringComparer.Ordinal);
            foreach (var (sessionId, state) in saved.Sessions.ToArray())
            {
                if (string.IsNullOrWhiteSpace(sessionId) || state is null ||
                    !double.IsFinite(state.PixelsPerSecond) || !double.IsFinite(state.LeftOffsetSeconds) ||
                    !double.IsFinite(state.PlayheadOffsetSeconds))
                {
                    saved.Sessions.Remove(sessionId);
                    continue;
                }
                state.PixelsPerSecond = Math.Clamp(state.PixelsPerSecond, 0.2, 30);
                state.LeftOffsetSeconds = Math.Max(0, state.LeftOffsetSeconds);
                state.PlayheadOffsetSeconds = Math.Max(0, state.PlayheadOffsetSeconds);
            }
            return saved;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        return new CaptureTimelinePreferences();
    }

    private void PrepareCaptureTimelineState(CaptureSession session)
    {
        if (string.Equals(_captureTimelineStateSessionId, session.SessionId, StringComparison.Ordinal)) return;

        _captureTimelineStateSessionId = session.SessionId;
        _captureTimelineRestorePending = true;
        _captureTimelinePendingLeftOffsetSeconds = 0;
        _captureTimelinePendingPlayheadOffsetSeconds = 0;
        _captureTimelinePlayheadRestorePending = false;
        if (_captureTimelinePreferences.Sessions.TryGetValue(session.SessionId, out var saved))
        {
            _captureTimelinePixelsPerSecond = Math.Clamp(saved.PixelsPerSecond, 0.2, 30);
            _captureTimelinePendingLeftOffsetSeconds = Math.Clamp(saved.LeftOffsetSeconds, 0, session.RequestedDuration);
            _captureTimelinePendingPlayheadOffsetSeconds = Math.Clamp(saved.PlayheadOffsetSeconds, 0, session.RequestedDuration);
            _captureTimelinePlayheadRestorePending = true;
        }
        _captureTimelinePreferences.LastSessionId = session.SessionId;
    }

    private void QueueCaptureTimelineStateRestore(CaptureSession session)
    {
        if (!_captureTimelineRestorePending || _captureTimelineStateSessionId != session.SessionId) return;

        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
        {
            if (!_captureTimelineRestorePending || _selectedSession?.SessionId != session.SessionId ||
                _captureTimelineStateSessionId != session.SessionId || session.RequestedDuration <= 0)
                return;

            _captureTimelineScroll.UpdateLayout();
            var desiredOffset = _captureTimelinePendingLeftOffsetSeconds / session.RequestedDuration * _captureTimelineCanvas.Width;
            var maximumOffset = Math.Max(0, _captureTimelineScroll.ExtentWidth - _captureTimelineScroll.ViewportWidth);
            _captureTimelineStateRestoring = true;
            _captureTimelineScroll.ScrollToHorizontalOffset(Math.Clamp(desiredOffset, 0, maximumOffset));
            _captureTimelineStateRestoring = false;
            _captureTimelineRestorePending = false;
            SyncCaptureTimelineNavigator();
            ScheduleSaveCaptureTimelinePreferences();
        }));
    }

    private void ScheduleSaveCaptureTimelinePreferences()
    {
        if (_captureTimelineStateSaveTimer is null || _captureTimelineRestorePending || _captureTimelineStateRestoring ||
            _captureTimelinePlayheadRestoring ||
            _selectedSession is not { RequestedDuration: > 0 } session ||
            _captureTimelineStateSessionId != session.SessionId)
            return;

        _captureTimelineStateSaveTimer.Stop();
        _captureTimelineStateSaveTimer.Start();
    }

    private void SaveCaptureTimelinePreferences()
    {
        _captureTimelineStateSaveTimer?.Stop();
        if (_captureTimelineRestorePending || _captureTimelineStateRestoring ||
            _captureTimelinePlayheadRestoring ||
            _selectedSession is not { RequestedDuration: > 0 } session ||
            _captureTimelineStateSessionId != session.SessionId || _captureTimelineCanvas is null || _captureTimelineScroll is null)
            return;

        var duration = session.RequestedDuration;
        var canvasWidth = Math.Max(1, _captureTimelineCanvas.Width);
        _captureTimelinePreferences.LastSessionId = session.SessionId;
        _captureTimelinePreferences.Sessions[session.SessionId] = new CaptureTimelineViewState
        {
            PixelsPerSecond = Math.Clamp(canvasWidth / duration, 0.2, 30),
            LeftOffsetSeconds = Math.Clamp(_captureTimelineScroll.HorizontalOffset * duration / canvasWidth, 0, duration),
            PlayheadOffsetSeconds = Math.Clamp(PlayerTimeline.Value - session.SourceStart, 0, duration)
        };

        try
        {
            var directory = Path.GetDirectoryName(_captureTimelinePreferencesPath)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = _captureTimelinePreferencesPath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_captureTimelinePreferences,
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, _captureTimelinePreferencesPath, overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void CaptureView_Unloaded(object sender, RoutedEventArgs e)
    {
        EndCaptureTimelineMiddleDrag(releaseMouse: true);
        SaveCaptureTimelinePreferences();
        _runtimeSpeechPreferenceSaveTimer.Stop();
        SaveRuntimeSpeechDisplayPreferences();
    }

    private void SyncCaptureTimelineNavigator()
    {
        if (_captureTimelineNavigator is null || _captureTimelineScroll is null) return;
        _updatingCaptureNavigator = true;
        var range = Math.Max(0, _captureTimelineScroll.ExtentWidth - _captureTimelineScroll.ViewportWidth);
        _captureTimelineNavigator.Value = range > 0 ? _captureTimelineScroll.HorizontalOffset / range : 0;
        _captureTimelineNavigator.IsEnabled = range > 0;
        _updatingCaptureNavigator = false;
    }

    private void CaptureTimelineNavigator_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingCaptureNavigator || _captureTimelineScroll is null) return;
        var range = Math.Max(0, _captureTimelineScroll.ExtentWidth - _captureTimelineScroll.ViewportWidth);
        _captureTimelineScroll.ScrollToHorizontalOffset(e.NewValue * range);
        ScheduleSaveCaptureTimelinePreferences();
    }

    private async Task AddCaptureAudioMarkerAsync()
    {
        var session = _selectedSession;
        if (session is null) { SetStatus("Selecione um bloco antes de adicionar o início de áudio."); return; }
        var atTime = PlayerTimeline.Value;
        var end = session.SourceStart + session.RequestedDuration;
        if (atTime < session.SourceStart || atTime > end)
        {
            SetStatus("Posicione o cursor dentro do bloco selecionado.");
            return;
        }
        try
        {
            await _api.PostAsync($"api/sessions/{Uri.EscapeDataString(session.SessionId)}/markers",
                new { source_time = atTime, kind = "audio_start", label = "Início de áudio" });
            _captureTimelineMarkers = (await _api.GetCaptureMarkersAsync(session.SessionId)).ToList();
            DrawCaptureTimeline();
            SetStatus($"Início de áudio marcado em {FormatTime(atTime)}.");
        }
        catch (Exception exception) { SetStatus($"Não foi possível marcar o áudio: {exception.Message}"); }
    }

    private async Task RemoveCaptureAudioMarkerAsync(CaptureTimelineMarker marker)
    {
        if (MessageBox.Show(Window.GetWindow(this),
            $"Remover o marcador de início de áudio em {FormatTime(marker.SourceTime)}?",
            "Remover marcador", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            await _api.DeleteCaptureMarkerAsync(marker.MarkerId);
            _captureTimelineMarkers.RemoveAll(item => item.MarkerId == marker.MarkerId);
            DrawCaptureTimeline();
            SetStatus("Marcador removido.");
        }
        catch (Exception exception) { SetStatus($"Não foi possível remover o marcador: {exception.Message}"); }
    }

    private async Task AddCaptureDialogueAsync()
    {
        var session = _selectedSession;
        if (session is null) { SetStatus("Selecione um bloco antes de adicionar uma fala."); return; }
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var startValue = Math.Clamp(PlayerTimeline.Value, session.SourceStart,
            Math.Max(session.SourceStart, session.SourceStart + session.RequestedDuration - 0.1));
        var endValue = Math.Min(session.SourceStart + session.RequestedDuration, startValue + 3);
        var dialog = new Window
        {
            Title = "Adicionar diálogo", Width = 430, SizeToContent = SizeToContent.Height,
            MinHeight = 320, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this), Background = Brush("#101B2C"),
            Foreground = Brush("#E6F0FA"), ResizeMode = ResizeMode.NoResize
        };
        var body = new StackPanel { Margin = new Thickness(18) };
        TextBox Field(string label, string value, bool multiline = false)
        {
            body.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 9, 0, 4), Foreground = Brush("#A9BED3") });
            var field = new TextBox { Text = value, MinHeight = multiline ? 78 : 28,
                TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                AcceptsReturn = multiline, VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled };
            body.Children.Add(field);
            return field;
        }
        var startText = Field("Início (segundos)", startValue.ToString("0.000", culture));
        var endText = Field("Fim (segundos)", endValue.ToString("0.000", culture));
        var characterText = Field("Personagem", _selectedCaptureEvent?.Character ?? "");
        var dialogueText = Field("Texto da fala", "", multiline: true);
        var message = new TextBlock { Foreground = Brush("#FFB0A9"), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0) };
        body.Children.Add(message);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        buttons.Children.Add(CaptureActionButton("Cancelar", (_, _) => dialog.DialogResult = false));
        buttons.Children.Add(CaptureActionButton("Salvar diálogo", (_, _) =>
        {
            if (!TryReadNumber(startText.Text, out var start) || !TryReadNumber(endText.Text, out var end) ||
                start < session.SourceStart || end <= start || end > session.SourceStart + session.RequestedDuration)
            {
                message.Text = "Início e fim devem estar dentro do bloco; o fim deve ser posterior ao início.";
                return;
            }
            if (string.IsNullOrWhiteSpace(characterText.Text) || string.IsNullOrWhiteSpace(dialogueText.Text))
            {
                message.Text = "Informe o personagem e o texto da fala.";
                return;
            }
            dialog.Tag = new { session_id = session.SessionId, start_time = start, end_time = end,
                character = characterText.Text.Trim(), text = dialogueText.Text.Trim() };
            dialog.DialogResult = true;
        }, primary: true));
        body.Children.Add(buttons);
        dialog.Content = body;
        if (dialog.ShowDialog() != true || dialog.Tag is null) return;
        try
        {
            await _api.PostAsync("api/events/manual", dialog.Tag);
            await RefreshCaptureEventsAsync();
            SetStatus("Diálogo adicionado ao bloco.");
        }
        catch (Exception exception) { SetStatus($"Não foi possível adicionar o diálogo: {exception.Message}"); }
    }

    private async Task DuplicateCaptureDialogueAsync()
    {
        var item = _selectedCaptureEvent;
        var session = _selectedSession;
        if (item is null || session is null) { SetStatus("Selecione uma fala para duplicar."); return; }
        var atTime = PlayerTimeline.Value;
        if (atTime < session.SourceStart || atTime >= session.SourceStart + session.RequestedDuration)
        {
            SetStatus("Posicione o cursor dentro do bloco para duplicar a fala."); return;
        }
        try
        {
            await _api.PostAsync($"api/events/{Uri.EscapeDataString(item.EventId)}/duplicate", new { at_time = atTime });
            await RefreshCaptureEventsAsync();
            SetStatus($"Fala duplicada em {FormatTime(atTime)}.");
        }
        catch (Exception exception) { SetStatus($"Não foi possível duplicar a fala: {exception.Message}"); }
    }

    private async Task MoveCapturePinsAsync(double offset)
    {
        var session = _selectedSession;
        if (session is null) return;
        var selected = _captureEvents.Where(item => _captureTimelineSelectedIds.Contains(item.EventId)).ToList();
        if (selected.Count == 0 && _selectedCaptureEvent is { } current) selected.Add(current);
        if (selected.Count == 0) { SetStatus("Selecione uma fala ou seus pinos na timeline."); return; }
        var low = session.SourceStart;
        var high = low + session.RequestedDuration;
        if (selected.Any(item => item.StartTime + offset < low ||
            (item.EndTime ?? item.StartTime) + offset > high))
        {
            SetStatus("O deslocamento ultrapassaria os limites do bloco."); return;
        }
        try
        {
            foreach (var item in selected)
            {
                var newStart = Math.Round(item.StartTime + offset, 3);
                var newEnd = item.EndTime is { } existingEnd ? Math.Round(existingEnd + offset, 3) : (double?)null;
                await _api.ReviewEventAsync(item.EventId, "update", new Dictionary<string, object?>
                {
                    ["start_time"] = newStart,
                    ["end_time"] = newEnd
                });
            }
            foreach (var item in selected)
            {
                var newStart = Math.Round(item.StartTime + offset, 3);
                var newEnd = item.EndTime is { } existingEnd ? Math.Round(existingEnd + offset, 3) : (double?)null;
                ApplyCaptureEventTimesToUi(item, newStart, newEnd, redrawTimeline: false, refreshViews: false);
            }
            RefreshCaptureEventFilters();
            UpdateDialogueStatusPanel();
            DrawCaptureTimeline();
            SetStatus($"{selected.Count} fala(s) deslocada(s) {Math.Abs(offset):0.###} s para {(offset < 0 ? "a esquerda" : "a direita")}.");
        }
        catch (Exception exception)
        {
            await RefreshCaptureEventsAsync();
            SetStatus($"Não foi possível deslocar todas as falas: {exception.Message}");
        }
    }

    private void ApplyCaptureEventTimesToUi(ReviewEvent item, double startTime, double? endTime,
        bool redrawTimeline, bool refreshViews = true)
    {
        var updated = new HashSet<ReviewEvent>();
        void Apply(ReviewEvent candidate)
        {
            if (candidate.EventId == item.EventId && updated.Add(candidate)) candidate.UpdateTimes(startTime, endTime);
        }

        Apply(item);
        foreach (var candidate in _captureEvents) Apply(candidate);
        foreach (var candidate in _captureEventGridEvents) Apply(candidate);
        if (_selectedCaptureEvent?.EventId == item.EventId) Apply(_selectedCaptureEvent);
        if (refreshViews)
        {
            RefreshCaptureEventFilters();
            UpdateDialogueStatusPanel();
        }
        if (_selectedCaptureEvent?.EventId == item.EventId)
        {
            _captureReviewTimes.Text = $"Início {startTime.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)} s · Fim {(endTime?.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) ?? "—")} s";
            _captureReviewTimes.ToolTip = $"Início {startTime:0.000} s · Fim {(endTime?.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) ?? "—")} s";
        }
        if (redrawTimeline) DrawCaptureTimeline();
    }

    private void SeekPreviewToEvent(ReviewEvent item)
    {
        var value = ClampPlayerTimelineValue(item.StartTime);
        PlayerTimeline.Value = value;
        if (_browserActive) SeekBrowser(value);
        else if (_mediaOpened) VideoPlayer.Position = TimeSpan.FromSeconds(value);
        else if (_mediaFailed)
        {
            if (_isPlaying) StartFfmpegPlayback(value);
            else _ = PreviewStillFrameAtAsync(value);
        }
    }

    private async Task SaveCaptureEventAsync(string action)
    {
        var item = _selectedCaptureEvent;
        if (item is null) return;
        var permanentDiscard = false;
        if (action == "discard")
        {
            try
            {
                var removal = await GetCaptureRemovalPreferencesAsync();
                permanentDiscard = removal.Permanent;
                if (removal.Confirm && !ConfirmCaptureEventRemoval(1, permanentDiscard)) return;
            }
            catch (Exception exception)
            {
                _captureReviewMessage.Text = $"Não foi possível ler as opções de remoção: {exception.Message}";
                return;
            }
        }
        var changes = new Dictionary<string, object?>();
        if (action != "discard")
        {
            var corrected = _captureCorrectedText.Text.Trim();
            if (action == "correct" && corrected.Length == 0) { _captureReviewMessage.Text = "Informe o texto corrigido antes de salvar."; return; }
            changes["character"] = _captureCharacterSelector.Text.Trim();
            var emotion = _captureSelectedEmotion;
            changes["emotion"] = string.Equals(emotion, "Normal", StringComparison.OrdinalIgnoreCase) ? "" : emotion?.Trim() ?? "";
            if (corrected.Length > 0) changes["corrected_text"] = corrected;
        }
        try
        {
            if (action == "discard" && permanentDiscard)
                await _api.DeleteEventAsync(item.EventId);
            else
                await _api.ReviewEventAsync(item.EventId, action, changes);
            if (!string.IsNullOrWhiteSpace(item.RegionId))
                _captureReviewCharactersByRoi.Remove(item.RegionId);
            var message = action switch
            {
                "accept" => "Diálogo confirmado.",
                "discard" when permanentDiscard => "Diálogo excluído definitivamente do projeto.",
                "discard" => "Diálogo descartado; o registro permanece no banco.",
                _ => "Correção salva no banco do projeto."
            };
            _captureReviewMessage.Text = message;
            if (_selectedSession is not null) await RefreshPlaybackEventsAsync(_selectedSession, forceRefresh: true);
            await RefreshProjectProgressAsync();
        }
        catch (Exception exception) { _captureReviewMessage.Text = $"Não foi possível salvar: {exception.Message}"; }
    }

    private async Task RetryCaptureEventOcrAsync()
    {
        var item = _selectedCaptureEvent;
        if (item is null) return;
        var playheadTime = _browserActive ? _browserTime : _mediaOpened ? VideoPlayer.Position.TotalSeconds : PlayerTimeline.Value;
        var atTime = item.EndTime is { } endTime && playheadTime >= item.StartTime && playheadTime <= endTime
            ? playheadTime
            : item.StartTime;
        try
        {
            var result = await _api.PostAsync($"api/events/{Uri.EscapeDataString(item.EventId)}/retry-ocr", new { at_time = atTime });
            var text = result.TryGetProperty("processed_text", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : "";
            string? detectedCharacter = null;
            string? detectedProfileId = null;
            if (result.TryGetProperty("speaker", out var speaker) && speaker.ValueKind == JsonValueKind.Object)
            {
                detectedCharacter = speaker.TryGetProperty("candidate", out var candidate) && candidate.ValueKind == JsonValueKind.String
                    ? candidate.GetString()?.Trim() : null;
                detectedProfileId = speaker.TryGetProperty("profile_id", out var profileId) && profileId.ValueKind == JsonValueKind.String
                    ? profileId.GetString() : null;
                if (!string.IsNullOrWhiteSpace(detectedCharacter))
                    _captureDetectedCharacterOverrides[item.EventId] = new CaptureDetectedCharacter(detectedCharacter, detectedProfileId);
            }
            if (!string.IsNullOrWhiteSpace(item.RegionId))
            {
                _captureReviewCharactersByRoi.Remove(item.RegionId);
                _captureReviewSyncedRois.Remove(item.RegionId);
            }
            _playbackEventsSessionId = null;
            await RefreshPlaybackEventsAsync(_selectedSession!);
            if (!string.IsNullOrWhiteSpace(text)) _captureCorrectedText.Text = text;
            if (!string.IsNullOrWhiteSpace(detectedCharacter))
                _captureReviewMessage.Text = $"OCR executado no quadro {FormatTime(atTime)} e identificou {detectedCharacter}. Confira o personagem e salve ou confirme a fala.";
            else
                _captureReviewMessage.Text = string.IsNullOrWhiteSpace(text)
                    ? $"OCR executado no quadro {FormatTime(atTime)} e registrado no histórico, mas não encontrou texto. Os dados atuais foram preservados."
                    : $"Nova leitura do quadro {FormatTime(atTime)} registrada. Confira o texto sugerido e clique em Corrigir texto se estiver correto.";
        }
        catch (Exception exception) { _captureReviewMessage.Text = $"Falha ao refazer OCR: {exception.Message}"; }
    }

    private void ClearPlaybackEvents()
    {
        _playbackEventsSessionId = null;
        _playbackEvents = [];
        _captureTimelineMarkers = [];
        _captureTimelineCharacterColors = [];
        _captureTimelineSelectedIds.Clear();
        _captureEvents.Clear();
        _captureEventHeading.Text = "Selecione um bloco para consultar os diálogos.";
        _ = DisplayCaptureEventAsync(null);
        DrawCaptureTimeline();
        UpdatePlaybackCaption(_browserActive ? _browserTime : _mediaOpened ? VideoPlayer.Position.TotalSeconds : PlayerTimeline.Value);
    }

    private void UpdateActiveCaptureDialogueSelection(double sourceTime)
    {
        if (!_captureActiveDialogueSelection) return;

        ReviewEvent? active = null;
        if (_selectedSession is not null &&
            _playbackEventsSessionId == _selectedSession.SessionId &&
            IsSelectedCaptureVideoLoaded())
        {
            for (var index = 0; index < _playbackEvents.Count; index++)
            {
                var item = _playbackEvents[index];
                var inferredEnd = item.EndTime ?? item.StartTime + 1.2;
                if (sourceTime >= item.StartTime && sourceTime <= inferredEnd &&
                    !string.IsNullOrWhiteSpace(item.TextForList))
                    active = item;
            }
        }

        var selectedId = (_captureEventGrid.SelectedItem as ReviewEvent)?.EventId;
        var selectionMatches = _selectedCaptureEvent?.EventId == active?.EventId &&
            selectedId == active?.EventId &&
            _captureTimelineSelectedIds.Count == (active is null ? 0 : 1) &&
            (active is null || _captureTimelineSelectedIds.Contains(active.EventId));
        if (selectionMatches) return;

        _captureTimelineSelectedIds.Clear();
        if (active is null)
        {
            _captureEventGrid.SelectedItem = null;
            if (_selectedCaptureEvent is not null) _ = DisplayCaptureEventAsync(null);
        }
        else
        {
            _captureTimelineSelectedIds.Add(active.EventId);
            SelectCaptureEventInGrid(active);
        }
        DrawCaptureTimeline();
    }

    private bool IsSelectedCaptureVideoLoaded()
    {
        var sessionPath = _selectedSession is null ? null : GetSessionVideoPath(_selectedSession);
        if (string.IsNullOrWhiteSpace(sessionPath) || string.IsNullOrWhiteSpace(_loadedVideoPath) ||
            !Path.IsPathRooted(sessionPath) || !Path.IsPathRooted(_loadedVideoPath))
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(sessionPath), Path.GetFullPath(_loadedVideoPath), StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private void UpdatePlaybackCaption(double sourceTime)
    {
        UpdateActiveCaptureDialogueSelection(sourceTime);
        if (PlaybackCaptionPanel is null) return;
        if (!_showCaptureCaptions)
        {
            PlaybackCaptionPanel.Visibility = Visibility.Collapsed;
            MirrorBrowserCaption(null, null);
            return;
        }
        if (!IsSelectedCaptureVideoLoaded())
        {
            PlaybackCaptionPanel.Visibility = Visibility.Collapsed;
            MirrorBrowserCaption(null, null);
            return;
        }

        ReviewEvent? active = null;
        for (var index = 0; index < _playbackEvents.Count; index++)
        {
            var item = _playbackEvents[index];
            var inferredEnd = item.EndTime ?? (index + 1 < _playbackEvents.Count
                ? _playbackEvents[index + 1].StartTime : double.PositiveInfinity);
            if (sourceTime >= item.StartTime && sourceTime <= inferredEnd && !string.IsNullOrWhiteSpace(item.TextForList))
                active = item;
        }

        if (active is null)
        {
            PlaybackCaptionPanel.Visibility = Visibility.Collapsed;
            MirrorBrowserCaption(null, null);
            return;
        }
        PlaybackCaptionSpeaker.Text = active.Character ?? "";
        PlaybackCaptionSpeaker.Visibility = string.IsNullOrWhiteSpace(active.Character) ? Visibility.Collapsed : Visibility.Visible;
        PlaybackCaptionText.Text = active.TextForList;
        PlaybackCaptionPanel.Visibility = Visibility.Visible;
        MirrorBrowserCaption(active.Character, active.TextForList);
    }

    private async Task PreviewSessionSourceAsync(CaptureSession session, bool atBlockStart = false)
    {
        if (session.SourceType == "youtube" && !session.ReadyForCalibration)
        {
            if (_previewSessionId != session.SessionId)
                ResetVideoPreview(session.State is "downloading" or "queued"
                    ? "Baixando o vídeo do YouTube…"
                    : "Aguardando a preparação do vídeo do YouTube…");
            UpdateYoutubeStatus(session);
            return;
        }

        var path = GetSessionVideoPath(session);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            if (_previewSessionId != session.SessionId)
                ResetVideoPreview(session.SourceType == "youtube" && (session.State is "downloading" or "queued")
                    ? "Baixando o vídeo do YouTube…"
                    : "O vídeo desta sessão ainda não está disponível.");
            if (session.SourceType == "youtube") UpdateYoutubeStatus(session);
            return;
        }

        FilePathInput.Text = path;
        LoadVideoFile(path);

        if (_previewSessionId != session.SessionId && !_browserActive && _mediaFailed && _isPlaying)
            StopFfmpegPlayback();

        var restoreSavedPlayhead = _captureTimelinePlayheadRestorePending &&
            _captureTimelineStateSessionId == session.SessionId;
        var seconds = restoreSavedPlayhead
            ? session.SourceStart + Math.Clamp(_captureTimelinePendingPlayheadOffsetSeconds, 0, session.RequestedDuration)
            : atBlockStart ? session.SourceStart
            : (session.Progress?.CurrentSourceTime ?? session.CurrentSourceTime ?? session.SourceStart);
        if (session.Config.ValueKind == JsonValueKind.Object &&
            session.Config.TryGetProperty("video_duration", out var configuredDuration) &&
            configuredDuration.TryGetDouble(out var totalDuration) && totalDuration > 0)
        {
            _previewDuration = totalDuration;
        }
        UpdatePlayerTimelineScope(resetToBlockStart: atBlockStart, forceSelectedSession: true);
        _captureTimelinePlayheadRestoring = restoreSavedPlayhead;
        try { PlayerTimeline.Value = ClampPlayerTimelineValue(seconds); }
        finally { _captureTimelinePlayheadRestoring = false; }
        UpdatePlayerTimeLabel(seconds);
        try
        {
            if (!_browserUnavailable)
                ActivateBrowserSession(session, path, seconds);
            else
            {
                await PreviewStillFrameAtAsync(seconds);
                if (_mediaOpened) VideoPlayer.Position = TimeSpan.FromSeconds(seconds);
            }
            _previewSessionId = session.SessionId;
            if (restoreSavedPlayhead)
            {
                _captureTimelinePlayheadRestorePending = false;
                ScheduleSaveCaptureTimelinePreferences();
            }
            if (session.SourceType == "youtube") UpdateYoutubeStatus(session);
            UpdateRoiOverlay();
        }
        catch
        {
            // A sessão ainda aparece e pode ser retomada mesmo quando a prévia do arquivo não está disponível.
        }
    }

    private static string? GetSessionVideoPath(CaptureSession session)
    {
        if (session.Config.ValueKind != JsonValueKind.Object) return session.SourceUri;
        foreach (var key in new[] { "downloaded_path", "path" })
        {
            if (session.Config.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(value.GetString())) return value.GetString();
        }
        return session.SourceUri;
    }

    private void UpdateSelectedSession(bool blockChanged = false)
    {
        if (blockChanged)
        {
            PausePreviewForBlockSwitch();
            UpdatePlayerTimelineScope(resetToBlockStart: true, forceSelectedSession: _selectedSession is not null);
        }

        var session = _selectedSession;
        if (session is null)
        {
            SelectedSessionText.Text = "Nenhum bloco selecionado";
            ProgressStatsText.Text = "";
            SessionProgress.Value = 0;
            PauseButton.IsEnabled = ResumeButton.IsEnabled = NextBlockButton.IsEnabled = false;
            UpdateCaptureProcessingPanel(null);
            UpdateSessionStatusPanel();
            UpdateDialogueStatusPanel();
            DrawCaptureTimeline();
            UpdateSourceActionAvailability();
            UpdatePlayerTimelineScope();
            return;
        }

        var current = session.Progress?.CurrentSourceTime ?? session.CurrentSourceTime ?? session.SourceStart;
        SelectedSessionText.Text = $"{session.StateLabel} · {FormatTime(current)}";
        var progress = session.Progress;
        ProgressStatsText.Text = progress is null ? "" : $"{progress.FramesAnalyzed:N0} quadros · {progress.OcrCalls:N0} OCR · {progress.EventsCreated:N0} falas";
        SessionProgress.Value = session.IsComplete ? 100 : session.RequestedDuration > 0
            ? Math.Clamp((current - session.SourceStart) / session.RequestedDuration * 100, 0, 100) : 0;
        UpdateCaptureProcessingPanel(session);
        UpdateSessionStatusPanel();
        UpdateDialogueStatusPanel();
        DrawCaptureTimeline();
        var isGame = session.SourceType == "game";
        PauseButton.IsEnabled = !isGame && (session.SourceType == "youtube"
            ? session.State == "processing"
            : session.IsRunning);
        ResumeButton.IsEnabled = isGame
            ? session.RuntimeResumeAvailable && (session.State is "paused" or "runtime_interrupted")
            : session.CanContinue && session.CanContinueYoutube;
        ResumeButton.Content = isGame
            ? "↗  Retomar na Captura Real"
            : session.SourceType == "youtube" && !session.AnalysisStarted
                ? "↻  Retomar download" : "↻  Continuar do ponto salvo";
        ResumeButton.ToolTip = isGame
            ? session.NeedsWindowRebind
                ? "Abre a Captura Real para esta sessão; após reiniciar, selecione explicitamente a janela atual do jogo."
                : "Abre a Captura Real para esta sessão; se ela ainda estiver pausada neste serviço, a retomada usa o HWND original."
            : null;
        if (session.SourceType == "youtube") UpdateYoutubeStatus(session);
        UpdateSourceActionAvailability();
    }

    private void UpdateYoutubeStatus(CaptureSession session)
    {
        if (session.State is "queued" or "downloading")
        {
            var percent = session.Progress?.Percent;
            YoutubeSourceStatusText.Text = percent is not null
                ? $"Baixando… {percent:0.#}% · o progresso fica salvo nesta sessão."
                : "Baixando o vídeo para a biblioteca local…";
            return;
        }

        if (session.CanStartYoutubeAnalysis)
        {
            var title = ReadString(session.Config, "video_title");
            if (string.IsNullOrWhiteSpace(title)) title = "Vídeo preparado";
            var width = ReadInt(session.Config, "video_width");
            var height = ReadInt(session.Config, "video_height");
            var dimensions = width > 0 && height > 0 ? $" · {width} × {height}" : "";
            YoutubeSourceStatusText.Text = $"{title}{dimensions} · pronto para pré-visualizar e analisar este bloco.";
            return;
        }

        YoutubeSourceStatusText.Text = session.State switch
        {
            "preparing" when session.AnalysisStarted => "Iniciando análise do bloco…",
            "complete" => "Extração concluída. Use Próximo bloco para continuar no mesmo vídeo.",
            "paused" => "Sessão pausada; o conteúdo baixado e o progresso foram preservados.",
            "failed" or "stopped" => session.Progress?.ActivityMessage is { Length: > 0 } detail
                ? detail : "Sessão interrompida. Use Retomar para continuar quando possível.",
            _ => session.Progress?.ActivityMessage is { Length: > 0 } activity
                ? activity : "Sessão do YouTube selecionada."
        };
    }

    private void SetPreview(string? dataUri, string description)
    {
        if (string.IsNullOrWhiteSpace(dataUri))
        {
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PreviewPlaceholder.Visibility = Visibility.Visible;
            PreviewMetaText.Text = "Frame indisponível";
            return;
        }
        var comma = dataUri.IndexOf(',');
        var base64 = comma >= 0 ? dataUri[(comma + 1)..] : dataUri;
        var bytes = Convert.FromBase64String(base64);
        var image = new BitmapImage();
        using (var stream = new MemoryStream(bytes))
        {
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
        }
        PreviewImage.Source = image;
        PreviewImage.Visibility = _browserActive || _mediaOpened ? Visibility.Collapsed : Visibility.Visible;
        PreviewPlaceholder.Visibility = _browserActive || _mediaOpened || PreviewImage.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
        PreviewMetaText.Text = description;
        UpdateRoiOverlay();
    }

    private void ResetVideoPreview(string description)
    {
        _proxyBuildCancellation?.Cancel();
        _proxyBuildSessionId = null;
        _browserActive = false;
        _browserSessionId = null;
        _browserVideoPath = null;
        _browserPendingPlay = false;
        BrowserCommand("pause()");
        BrowserVideoPlayer.Visibility = Visibility.Collapsed;
        RoiCanvas.IsHitTestVisible = true;
        _ffmpegPreview.Stop();
        CancelStillPreviewRequest();
        VideoPlayer.Stop();
        VideoPlayer.Source = null;
        _mediaOpened = false;
        _mediaFailed = false;
        _isPlaying = false;
        _loadedVideoPath = null;
        _previewDuration = 0;
        _naturalWidth = _naturalHeight = 0;
        _previewSessionId = null;
        _playerTimer.Stop();
        PlayPauseButton.Content = "▶";
        PlayPauseButton.IsEnabled = false;
        PlayerTimeline.IsEnabled = false;
        PlaybackSpeed.IsEnabled = true;
        PlayerTimeline.Minimum = 0;
        PlayerTimeline.Value = 0;
        PlayerTimeline.Maximum = 1;
        PlayerTimeText.Text = "00:00 / 00:00";
        VideoDurationText.Text = "Duração do vídeo ainda não consultada.";
        PlayerModeText.Text = "Reprodução sincronizada do arquivo · a extração respeita início, duração e ROI informados";
        PreviewImage.Source = null;
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewPlaceholder.Visibility = Visibility.Visible;
        PreviewMetaText.Text = description;
        PlaybackCaptionPanel.Visibility = Visibility.Collapsed;
        UpdateRoiOverlay();
        UpdatePlayerTimelineScope(resetToBlockStart: true, forceSelectedSession: _selectedSession is not null);
    }

    private void SetBusy(bool busy, string? message = null)
    {
        _isBusy = busy;
        UpdateSourceActionAvailability();
        if (busy && message is not null) SetStatus(message);
    }

    private void UpdateSourceActionAvailability()
    {
        if (StartCaptureButton is null || PreviewSourceButton is null || PrepareYoutubeButton is null || StopYoutubeButton is null) return;

        var hasLocalPath = !string.IsNullOrWhiteSpace(FilePathInput.Text);
        var readyYoutube = _selectedSession is { SourceType: "youtube", CanStartYoutubeAnalysis: true };
        var previewableYoutube = _selectedSession is { SourceType: "youtube", ReadyForCalibration: true };
        StartCaptureButton.IsEnabled = !_isBusy && (_youtubeSourceSelected ? readyYoutube : hasLocalPath);
        PreviewSourceButton.IsEnabled = !_isBusy && (_youtubeSourceSelected ? previewableYoutube : hasLocalPath);
        PrepareYoutubeButton.IsEnabled = !_isBusy && _youtubeSourceSelected;
        var canCancel = CanCancelCurrentBlock(_selectedSession);
        NextBlockButton.Content = canCancel ? "■  Cancelar" : BuildNextBlockButtonLabel();
        NextBlockButton.ToolTip = canCancel
            ? "Interrompe o processamento do bloco e permite limpar ou manter os dados já coletados."
            : "Analisa a duração informada a partir do fim do bloco selecionado. Os blocos já concluídos são mantidos.";
        NextBlockButton.IsEnabled = !_isBusy && (canCancel || CanAnalyzeNextBlock(_selectedSession));
        StopYoutubeButton.IsEnabled = !_isBusy && _youtubeSourceSelected && _selectedSession is
            { SourceType: "youtube", State: "queued" or "downloading" or "preparing" or "running" or "processing" or "pausing" or "paused" };

        if (!_youtubeSourceSelected)
        {
            StartCaptureButton.Content = "▶  Iniciar bloco";
            return;
        }

        StartCaptureButton.Content = _selectedSession switch
        {
            { CanStartYoutubeAnalysis: true } => "▶  Iniciar análise do bloco",
            { State: "queued" or "downloading" } => "◌  Aguardando download",
            { State: "preparing", ReadyForCalibration: false } => "◌  Preparando vídeo",
            { AnalysisStarted: true, IsComplete: true } => "✓  Bloco concluído",
            { AnalysisStarted: true } => "◌  Análise em andamento",
            _ => "▶  Prepare o vídeo do YouTube"
        };
    }

    private bool CanAnalyzeNextBlock(CaptureSession? session)
    {
        if (session is null || !session.IsComplete || session.SourceType is not ("file" or "youtube") ||
            !TryReadNumber(BlockMinutesInput.Text, out var minutes) || minutes <= 0 || minutes > 240)
            return false;

        var alreadyHasNextBlock = _sessions.Any(item =>
            string.Equals(ReadString(item.Config, "previous_session_id"), session.SessionId, StringComparison.OrdinalIgnoreCase));
        if (alreadyHasNextBlock) return false;

        var duration = ReadDouble(session.Config, "duration");
        if (duration <= 0) duration = session.RequestedDuration;
        var videoDuration = ReadDouble(session.Config, "video_duration");
        var nextStart = session.SourceStart + duration;
        return videoDuration <= 0 || nextStart < videoDuration - 0.001;
    }

    private void SetStatus(string message)
    {
        SelectedSessionText.Text = message;
    }

    private void SetError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void ClearError() => ErrorText.Visibility = Visibility.Collapsed;

    public void ShowVideoCapture()
    {
        SetCaptureModeVisuals(realCapture: false);
        _captureModeChanged?.Invoke("video");
    }

    public async Task ShowRealCaptureAsync()
    {
        SetCaptureModeVisuals(realCapture: true);
        _captureModeChanged?.Invoke("real");
        await InitializeRealCaptureAsync();
    }

    private void SetCaptureModeVisuals(bool realCapture)
    {
        _realCaptureSelected = realCapture;
        VideoPanel.Visibility = realCapture ? Visibility.Collapsed : Visibility.Visible;
        RealCapturePanel.Visibility = realCapture ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task InitializeRealCaptureAsync()
    {
        if (_runtimeInitialized) return;
        _runtimeInitialized = true;
        VideoPlayer.Pause();
        _isPlaying = false;
        PlayPauseButton.Content = "▶";
        await RefreshRuntimeWindowsAsync();
        await RefreshRuntimeCaptureSourcesAsync();
        if (string.IsNullOrWhiteSpace(_runtimeSessionId)) await RestoreRuntimeSessionAsync();
        if (!string.IsNullOrWhiteSpace(_runtimeSessionId))
        {
            _runtimePollTimer.Start();
            await RefreshRuntimeStatusAsync();
        }
    }

    private async Task RestoreRuntimeSessionAsync()
    {
        try
        {
            var sessions = await _api.GetSessionsAsync(_project.ProjectId);
            var recoverable = sessions
                .Where(session => session.SourceType == "game" && session.RuntimeResumeAvailable)
                .OrderByDescending(session => session.RuntimeCheckpoint?.SavedAt ?? "")
                .FirstOrDefault();
            if (recoverable is not null)
            {
                _runtimeResumeSession = recoverable;
                _runtimeSessionId = recoverable.SessionId;
                _runtimeResumeAvailable = true;
                _runtimeSavedCaptureSource = recoverable.CaptureSource ?? ReadRuntimeCaptureSource(recoverable.Config);
                _runtimeCaptureSourceKind = _runtimeSavedCaptureSource?.Kind is "monitor" or "custom_area"
                    ? _runtimeSavedCaptureSource.Kind : "window";
                _runtimeNeedsSourceRebind = recoverable.NeedsSourceRebind || recoverable.RuntimeResumeAvailable;
                _runtimeNeedsWindowRebind = recoverable.NeedsWindowRebind || _runtimeCaptureSourceKind == "window";
                _runtimeRequireExplicitWindowSelection = _runtimeNeedsWindowRebind;
                _runtimeRequireExplicitSourceSelection = _runtimeNeedsSourceRebind;
                _runtimeCheckpointSourceTime = recoverable.RuntimeCheckpoint?.SourceTime ?? recoverable.CurrentSourceTime;
                _runtimeSavedWindowTitle = recoverable.RuntimeWindow?.Title ?? "";
                _runtimeSavedProcessName = recoverable.RuntimeWindow?.ProcessName ?? "";
                ApplyRuntimeSourceToControls(_runtimeSavedCaptureSource, _runtimeNeedsSourceRebind);
                if (_runtimeNeedsWindowRebind) GameWindowSelector.SelectedItem = null;
                RuntimeRecoveryPanel.Visibility = Visibility.Visible;
                var checkpointText = _runtimeCheckpointSourceTime is { } savedTime ? FormatTime(savedTime) : "ponto salvo";
                var savedWindow = string.Join(" · ", new[] { _runtimeSavedWindowTitle, _runtimeSavedProcessName }
                    .Where(value => !string.IsNullOrWhiteSpace(value)));
                var savedSourceLabel = _runtimeCaptureSourceKind == "window"
                    ? string.IsNullOrWhiteSpace(savedWindow) ? "Janela anterior não informada" : $"Janela anterior: {savedWindow}"
                    : string.IsNullOrWhiteSpace(_runtimeSavedCaptureSource?.MonitorLabel)
                        ? $"Monitor anterior: {_runtimeSavedCaptureSource?.MonitorIndex}"
                        : $"Monitor anterior: {_runtimeSavedCaptureSource.MonitorLabel}";
                var savedFrames = recoverable.RuntimeCheckpoint?.FramesAnalyzed ?? recoverable.FramesCaptured;
                var savedEvents = recoverable.RuntimeCheckpoint?.EventsCreated ?? recoverable.Progress?.EventsCreated ?? 0;
                RuntimeRecoveryText.Text = $"Sessão {_runtimeSessionId} · {checkpointText}. " +
                    savedSourceLabel + ". " +
                    "A tela será detectada automaticamente ao retomar; o checkpoint e as falas existentes serão preservados. " +
                    "Cancelar mantém o checkpoint e as falas/imagens salvas; uma nova captura também preserva esta sessão.";
                RuntimeStateText.Text = "Captura interrompida · ponto salvo para retomar";
                RuntimeStatsText.Text = $"{savedFrames:N0} frames · {savedEvents:N0} falas salvas · " +
                    $"ponto {checkpointText}";
                SyncCaptureMonitorSession();
                UpdateRuntimeResumeControls();
                await RefreshRuntimeStatusAsync();
                return;
            }

            var previous = sessions.FirstOrDefault(session => session.SourceType == "game" &&
                session.State is "preparing" or "running" or "paused" or "stopping");
            if (previous is null) return;
            _runtimeResumeSession = previous;
            _runtimeSessionId = previous.SessionId;
            _runtimeResumeAvailable = previous.State == "paused";
            _runtimeSavedCaptureSource = previous.CaptureSource ?? ReadRuntimeCaptureSource(previous.Config);
            _runtimeCaptureSourceKind = _runtimeSavedCaptureSource?.Kind is "monitor" or "custom_area"
                ? _runtimeSavedCaptureSource.Kind : "window";
            _runtimeNeedsWindowRebind = false;
            _runtimeNeedsSourceRebind = false;
            _runtimeRequireExplicitWindowSelection = false;
            _runtimeRequireExplicitSourceSelection = false;
            ApplyRuntimeSourceToControls(_runtimeSavedCaptureSource, false);
            _runtimeCheckpointSourceTime = previous.RuntimeCheckpoint?.SourceTime ?? previous.CurrentSourceTime;
            _runtimeSavedWindowTitle = previous.RuntimeWindow?.Title ?? "";
            _runtimeSavedProcessName = previous.RuntimeWindow?.ProcessName ?? "";
            SyncCaptureMonitorSession();
            try
            {
                var status = await _api.GetRuntimeStatusAsync(previous.SessionId);
                if ((previous.State is "preparing" or "running" or "stopping") &&
                    status.TryGetProperty("config_json", out var config) &&
                    string.Equals(ReadString(config, "runtime_overlay"), "native", StringComparison.OrdinalIgnoreCase))
                {
                    _runtimeSavedCaptureSource = ReadRuntimeCaptureSource(status) ?? ReadRuntimeCaptureSource(config) ?? _runtimeSavedCaptureSource;
                    _runtimeOverlay = ShowRuntimeOverlay(previous.SessionId, ReadRuntimeHwnd(status), _runtimeSavedCaptureSource);
                }
                await RefreshRuntimeStatusAsync();
            }
            catch
            {
                RuntimeStateText.Text = "Sessão de jogo salva; não foi possível consultar o estado do serviço.";
                RuntimeStatsText.Text = "As falas e imagens existentes permanecem no projeto. Atualize o serviço e selecione a sessão para verificar se há checkpoint retomável.";
            }
        }
        catch (Exception exception) { SetRuntimeError(exception.Message); }
    }

    private void SyncCaptureMonitorSession(CaptureSession? session = null)
    {
        if (_captureMonitorState is null) return;
        if (!string.IsNullOrWhiteSpace(_runtimeSessionId))
            _captureMonitorState.SetSession(_runtimeSessionId, "game");
        else
            _captureMonitorState.SetSession(session?.SessionId, session?.SourceType);
    }

    private static bool TryReadNumber(string text, out double value)
    {
        return double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out value)
            || double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static string FormatTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) return "—";
        var value = TimeSpan.FromSeconds(seconds);
        return value.TotalHours >= 1 ? value.ToString(@"h\:mm\:ss") : value.ToString(@"mm\:ss");
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }
}

public sealed class RuntimeCharacterColorRule
{
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#FFFFFF";
    public string Tolerance { get; set; } = "100";
}
