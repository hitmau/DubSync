using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using DubSync.Desktop.Models;
using DubSync.Desktop.Services;

namespace DubSync.Desktop.Views;

public partial class RuntimeOverlayWindow : Window
{
    [Flags]
    private enum ResizeEdges
    {
        None = 0,
        Left = 1,
        Top = 2,
        Right = 4,
        Bottom = 8
    }

    private static readonly Dictionary<string, RuntimeOverlayWindow> LiveWindows = new(StringComparer.Ordinal);
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const uint WdaNone = 0;
    private const uint WdaExcludeFromCapture = 0x00000011;
    private const int MonitorDefaultToNearest = 2;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpFrameChanged = 0x0020;
    private static readonly nint HwndTopmost = new(-1);

    private readonly DubSyncApiClient _api;
    private readonly string _sessionId;
    private readonly nint _gameHwnd;
    private readonly PixelRect? _captureRect;
    private readonly PixelRect? _monitorRect;
    private readonly RuntimeOverlayToolbarWindow _toolbar;
    private readonly bool _setupMode;
    private readonly Action<JsonArray, string?>? _persistLocalRegions;
    private readonly Func<Task>? _startCapture;
    private RuntimeSpeechDisplayPreferences _speechDisplayPreferences = new();
    private readonly Queue<RuntimePendingEvent> _pendingSpeech = new();
    private readonly HashSet<string> _notifiedEvents = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _followTimer;
    private readonly DispatcherTimer _refreshTimer;
    private RuntimeCompactMonitorWindow? _compactMonitor;
    private JsonArray _regions = [];
    private int _selectedIndex = -1;
    private bool _selectedSpeaker;
    private bool _editing;
    private bool _saving;
    private bool _toolbarMoved;
    private bool _paused;
    private RuntimeSpeechReviewWindow? _speechPopup;
    private string? _drawMode;
    private Point _pointerStart;
    private Box _dragOrigin;
    private Box _previewBox;
    private bool _dragging;
    private ResizeEdges _resizeEdges;
    private bool _creating;
    private bool _closed;
    private bool _speechLookupInProgress;
    private bool _confirmSpeechAfterLookup;
    private bool _roiFramesVisible = true;
    private bool _speechPopupVisible = true;
    private bool _compactMonitorPositioned;
    private WindowState _mainAppRestoreState = WindowState.Normal;
    private double _clientWidth = 1;
    private double _clientHeight = 1;
    private double _scale = 1;
    private double _toolbarOffsetX = 12;
    private double _toolbarOffsetY = 46;

    public static RuntimeOverlayWindow ShowForSession(DubSyncApiClient api, string sessionId, long gameHwnd,
        Action<JsonArray, string?>? persistLocalRegions = null,
        RuntimeSpeechDisplayPreferences? speechDisplayPreferences = null)
    {
        return ShowForTarget(api, sessionId, new IntPtr(gameHwnd), null, null,
            persistLocalRegions, speechDisplayPreferences);
    }

    public static RuntimeOverlayWindow ShowForCaptureSource(DubSyncApiClient api, string sessionId,
        RuntimePixelRect captureBounds, RuntimePixelRect monitorBounds,
        Action<JsonArray, string?>? persistLocalRegions = null,
        RuntimeSpeechDisplayPreferences? speechDisplayPreferences = null)
    {
        ArgumentNullException.ThrowIfNull(captureBounds);
        ArgumentNullException.ThrowIfNull(monitorBounds);
        return ShowForTarget(api, sessionId, 0, ToPixelRect(captureBounds), ToPixelRect(monitorBounds),
            persistLocalRegions, speechDisplayPreferences);
    }

    public static RuntimeOverlayWindow ShowForSetup(DubSyncApiClient api, RuntimePixelRect monitorBounds,
        JsonArray regions, string? selectedRoiId, Action<JsonArray, string?> persistLocalRegions,
        Func<Task>? startCapture = null)
    {
        ArgumentNullException.ThrowIfNull(monitorBounds);
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(persistLocalRegions);
        const string setupKey = "setup:monitor";
        if (LiveWindows.TryGetValue(setupKey, out var current) && !current._closed)
            current.Close();
        var bounds = ToPixelRect(monitorBounds);
        var overlay = new RuntimeOverlayWindow(api, "", 0, bounds, bounds, setupMode: true,
            initialRegions: regions, selectedRoiId: selectedRoiId,
            persistLocalRegions: persistLocalRegions, startCapture: startCapture);
        LiveWindows[setupKey] = overlay;
        overlay.Closed += (_, _) => LiveWindows.Remove(setupKey);
        overlay.Show();
        return overlay;
    }

    public bool IsCompactMode => _toolbar.IsCompact;
    public bool IsToolbarDocked => _toolbar.IsDocked;
    public bool IsSetupMode => _setupMode;
    public int OpacityPercent => _toolbar.OpacityPercent;
    public event Action<int>? SharedOpacityChanged;

    public void SetCompactMode(bool compact)
    {
        _toolbar.SetCompactMode(compact);
        _toolbar.SetCompactOptions(_roiFramesVisible, _speechPopupVisible);
        _toolbar.SetCompactMonitorVisible(_compactMonitor?.IsVisible == true);
        _toolbar.SetMainApplicationVisible(IsMainApplicationVisible());
    }

    public void HideMainApplication()
    {
        if (Application.Current?.MainWindow is not Window mainWindow) return;
        if (mainWindow.IsVisible && mainWindow.WindowState != WindowState.Minimized)
            _mainAppRestoreState = mainWindow.WindowState;
        // Minimize can minimize every top-level WPF window in the process,
        // including the compact capture toolbar and monitor. Hide only the
        // main window so the floating capture controls stay on screen.
        mainWindow.Hide();
        _toolbar.SetMainApplicationVisible(false);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(EnsureCompactCaptureVisible));
    }

    public void PrepareCompactCaptureUi()
    {
        if (_closed || _setupMode) return;

        _toolbar.SetCompactMode(true);
        _toolbar.SetCompactOptions(_roiFramesVisible, _speechPopupVisible);
        if (!IsVisible) Show();
        FollowGameWindow();

        // Materialize the monitor before the setup overlay is closed. This
        // makes the handoff atomic from the player's perspective: at least
        // one compact control bar remains on screen throughout startup.
        ShowCompactMonitor();
        if (!_toolbar.IsVisible) _toolbar.Show();
        _toolbar.Topmost = true;
    }

    public void ShowMainApplication()
    {
        if (Application.Current?.MainWindow is not Window mainWindow) return;
        mainWindow.Show();
        mainWindow.WindowState = _mainAppRestoreState == WindowState.Minimized
            ? WindowState.Normal : _mainAppRestoreState;
        mainWindow.Activate();
        mainWindow.Focus();
        _toolbar.SetMainApplicationVisible(true);
    }

    private void EnsureCompactCaptureVisible()
    {
        if (_closed || _setupMode) return;
        _toolbar.SetCompactMode(true);
        _toolbar.SetCompactOptions(_roiFramesVisible, _speechPopupVisible);
        _toolbar.SetCompactMonitorVisible(_compactMonitor?.IsVisible == true);
        _toolbar.SetMainApplicationVisible(IsMainApplicationVisible());
        FollowGameWindow();
    }

    private void ToggleRoiFrames()
    {
        _roiFramesVisible = !_roiFramesVisible;
        if (!_roiFramesVisible)
        {
            _editing = false;
            _drawMode = null;
            _dragging = false;
            _creating = false;
            ApplyInputMode();
        }
        RenderRegions();
        _toolbar.SetCompactOptions(_roiFramesVisible, _speechPopupVisible);
        _toolbar.SetCompactMonitorVisible(_compactMonitor?.IsVisible == true);
        _toolbar.SetStatus(_roiFramesVisible ? "Molduras visíveis · OCR ativo" : "Molduras ocultas · OCR continua ativo",
            _editing, SelectedBool("locked"), SelectedBool("enabled"), _paused);
    }

    private void ToggleSpeechPopup()
    {
        _speechPopupVisible = !_speechPopupVisible;
        if (_speechPopup is not null)
        {
            _speechPopup.SetOverlayVisible(_speechPopupVisible);
            if (_speechPopupVisible)
            {
                PositionSpeechPopup();
                _speechPopup.Show();
            }
            else _speechPopup.Hide();
        }
        else if (_speechPopupVisible) TryShowPendingSpeech();
        _toolbar.SetCompactOptions(_roiFramesVisible, _speechPopupVisible);
        _toolbar.SetCompactMonitorVisible(_compactMonitor?.IsVisible == true);
        _toolbar.SetStatus(_speechPopupVisible ? "Tela da legenda encontrada visível" : "Tela da legenda encontrada oculta",
            _editing, SelectedBool("locked"), SelectedBool("enabled"), _paused);
    }

    private void ShowCompactMonitor()
    {
        if (_setupMode || string.IsNullOrWhiteSpace(_sessionId) || _closed) return;
        if (_compactMonitor is null)
        {
            _compactMonitor = new RuntimeCompactMonitorWindow(_api, _sessionId, visible =>
                _toolbar.SetCompactMonitorVisible(visible), percent => _toolbar.SetOpacityPercent(percent));
            _compactMonitor.SourceInitialized += (_, _) => ApplyDisplayAffinity(_compactMonitor);
            _compactMonitor.SetOpacityPercent(_toolbar.OpacityPercent);
        }
        if (!_compactMonitorPositioned)
        {
            _compactMonitor.Left = Left + Math.Max(12, Width - 350);
            _compactMonitor.Top = Top + 58;
            _compactMonitorPositioned = true;
        }
        _compactMonitor.SetVisible(true);
        _toolbar.SetCompactMonitorVisible(true);
    }

    private void ToggleCompactMonitor()
    {
        if (_compactMonitor?.IsVisible == true)
        {
            _compactMonitor.SetVisible(false);
            return;
        }
        ShowCompactMonitor();
        if (_compactMonitor is null)
            _toolbar.SetStatus("O monitor compacto estará disponível após iniciar a captura.", _editing,
                SelectedBool("locked"), SelectedBool("enabled"), _paused);
    }

    private void ToggleMainApplication()
    {
        if (Application.Current?.MainWindow is not Window mainWindow) return;
        if (!mainWindow.IsVisible || mainWindow.WindowState == WindowState.Minimized)
        {
            ShowMainApplication();
        }
        else
        {
            _mainAppRestoreState = mainWindow.WindowState;
            mainWindow.Hide();
        }
        _toolbar.SetMainApplicationVisible(IsMainApplicationVisible());
    }

    private static bool IsMainApplicationVisible() =>
        Application.Current?.MainWindow is Window mainWindow && mainWindow.IsVisible &&
        mainWindow.WindowState != WindowState.Minimized;

    public void SetStatusMessage(string message)
    {
        if (_closed) return;
        _toolbar.SetStatus(message, _editing, SelectedBool("locked"), SelectedBool("enabled"), _paused);
    }

    public void SetSpeechDisplaySettings(RuntimeSpeechDisplayPreferences preferences)
    {
        _speechDisplayPreferences = NormalizeSpeechDisplayPreferences(preferences);
        _toolbar.SetOpacityPercent(_speechDisplayPreferences.OpacityPercent);
        _speechPopup?.ApplyDisplaySettings(_speechDisplayPreferences);
    }

    private static RuntimeSpeechDisplayPreferences NormalizeSpeechDisplayPreferences(RuntimeSpeechDisplayPreferences? preferences)
    {
        if (preferences is null) return new RuntimeSpeechDisplayPreferences();
        var normalized = preferences.Normalized();
        preferences.OpacityPercent = normalized.OpacityPercent;
        preferences.DurationSeconds = normalized.DurationSeconds;
        preferences.AutoConfirmMode = normalized.AutoConfirmMode;
        return preferences;
    }

    private void ApplySharedOverlayOpacity(int percent)
    {
        percent = Math.Clamp(percent, 35, 100);
        _speechDisplayPreferences.OpacityPercent = percent;
        _speechPopup?.ApplyDisplaySettings(_speechDisplayPreferences);
        _compactMonitor?.SetOpacityPercent(percent);
        SharedOpacityChanged?.Invoke(percent);
    }

    public void BeginRegionEditing()
    {
        if (_closed) return;
        EnsureRoiFramesVisible();
        _editing = true;
        _drawMode = null;
        ApplyInputMode();
        if (_gameHwnd != 0 && IsWindow(_gameHwnd)) SetForegroundWindow(_gameHwnd);
        FollowGameWindow();
        RenderRegions();
        _toolbar.SetStatus("Arraste o centro para mover · use as alças das bordas para redimensionar · Esc conclui", true,
            SelectedBool("locked"), SelectedBool("enabled"), _paused);
        if (_toolbar.IsVisible && !_setupMode) _toolbar.Activate();
    }

    public void SelectSetupRegion(string? roiId)
    {
        if (!_setupMode || string.IsNullOrWhiteSpace(roiId)) return;
        var index = _regions.OfType<JsonObject>().ToList()
            .FindIndex(region => string.Equals(String(region, "roi_id"), roiId, StringComparison.Ordinal));
        if (index < 0) return;
        _selectedIndex = index;
        _selectedSpeaker = false;
        RenderRegions();
    }

    public void BeginDialogueRegionDrawing()
    {
        if (_closed) return;
        EnsureRoiFramesVisible();
        if (_regions.Count >= 8)
        {
            _toolbar.SetStatus("A Captura Real aceita até oito molduras de legenda.", _editing, null, null);
            return;
        }
        _editing = true;
        _drawMode = "dialogue";
        ApplyInputMode();
        _toolbar.SetStatus("＋ Legenda · arraste no jogo para desenhar a nova moldura.", true, null, null);
        RenderRegions();
    }

    public void BeginSpeakerRegionDrawing(string roiId)
    {
        if (_closed) return;
        EnsureRoiFramesVisible();
        var index = _regions.OfType<JsonObject>().ToList()
            .FindIndex(region => string.Equals(String(region, "roi_id"), roiId, StringComparison.Ordinal));
        if (index < 0)
        {
            _toolbar.SetStatus("Selecione uma moldura de legenda antes de adicionar o identificador de personagem.", _editing, null, null);
            return;
        }
        _selectedIndex = index;
        _selectedSpeaker = false;
        _editing = true;
        _drawMode = "speaker";
        ApplyInputMode();
        _toolbar.SetStatus("＋ Personagem · arraste a moldura sobre o nome do personagem.", true, null, null);
        RenderRegions();
    }

    private void EnsureRoiFramesVisible()
    {
        if (_roiFramesVisible) return;
        _roiFramesVisible = true;
        _toolbar.SetCompactOptions(_roiFramesVisible, _speechPopupVisible);
    }

    private static RuntimeOverlayWindow ShowForTarget(DubSyncApiClient api, string sessionId,
        nint gameHwnd, PixelRect? captureRect, PixelRect? monitorRect,
        Action<JsonArray, string?>? persistLocalRegions,
        RuntimeSpeechDisplayPreferences? speechDisplayPreferences)
    {
        if (LiveWindows.TryGetValue(sessionId, out var current) && !current._closed)
        {
            if (current._gameHwnd == gameHwnd && current._captureRect == captureRect && current._monitorRect == monitorRect)
            {
                if (speechDisplayPreferences is not null) current.SetSpeechDisplaySettings(speechDisplayPreferences);
                if (!current.IsVisible) current.Show();
                return current;
            }
            current.Close();
        }
        var overlay = new RuntimeOverlayWindow(api, sessionId, gameHwnd, captureRect, monitorRect,
            persistLocalRegions: persistLocalRegions, speechDisplayPreferences: speechDisplayPreferences);
        LiveWindows[sessionId] = overlay;
        overlay.Closed += (_, _) => LiveWindows.Remove(sessionId);
        overlay.Show();
        return overlay;
    }

    private static PixelRect ToPixelRect(RuntimePixelRect rect) => new(rect.Left, rect.Top, rect.Width, rect.Height);

    private readonly record struct Box(double X, double Y, double Width, double Height)
    {
        public double Right => X + Width;
        public double Bottom => Y + Height;
    }

    private sealed record OverlayLabel(string Text, Color Color, Box Box);

    public RuntimeOverlayWindow(DubSyncApiClient api, string sessionId, long gameHwnd)
        : this(api, sessionId, new IntPtr(gameHwnd), null, null)
    {
    }

    private RuntimeOverlayWindow(DubSyncApiClient api, string sessionId, nint gameHwnd,
        PixelRect? captureRect, PixelRect? monitorRect, bool setupMode = false,
        JsonArray? initialRegions = null, string? selectedRoiId = null,
        Action<JsonArray, string?>? persistLocalRegions = null,
        RuntimeSpeechDisplayPreferences? speechDisplayPreferences = null,
        Func<Task>? startCapture = null)
    {
        _api = api;
        _sessionId = sessionId;
        _gameHwnd = gameHwnd;
        _captureRect = captureRect;
        _monitorRect = monitorRect;
        _setupMode = setupMode;
        _persistLocalRegions = persistLocalRegions;
        _startCapture = startCapture;
        _speechDisplayPreferences = NormalizeSpeechDisplayPreferences(speechDisplayPreferences);
        if (initialRegions is not null) _regions = (JsonArray)initialRegions.DeepClone();
        _selectedIndex = _regions.OfType<JsonObject>().ToList()
            .FindIndex(region => string.Equals(String(region, "roi_id"), selectedRoiId, StringComparison.Ordinal));
        if (_selectedIndex < 0 && _regions.Count > 0) _selectedIndex = 0;
        InitializeComponent();
        // Keep overlays independent of the main window so minimizing the app
        // does not hide the moldures or compact capture controls.
        if (Application.Current?.MainWindow is Window mainWindow)
        {
            EventHandler? mainClosed = null;
            mainClosed = (_, _) => Close();
            mainWindow.Closed += mainClosed;
            Closed += (_, _) => mainWindow.Closed -= mainClosed;
            EventHandler stateChanged = (_, _) => _toolbar?.SetMainApplicationVisible(IsMainApplicationVisible());
            mainWindow.StateChanged += stateChanged;
            Closed += (_, _) => mainWindow.StateChanged -= stateChanged;
        }
        OverlayCanvas.SizeChanged += (_, _) => RenderRegions();
        _toolbar = new RuntimeOverlayToolbarWindow(HandleToolbarCommand);
        _toolbar.OpacityChanged += ApplySharedOverlayOpacity;
        ApplySharedOverlayOpacity(_toolbar.OpacityPercent);
        _toolbar.LocationChanged += (_, _) =>
        {
            if (_closed || !_toolbar.IsVisible || _toolbar.IsDocked || !TryGetClientRect(out var rect, out _)) return;
            _toolbarMoved = true;
            _toolbarOffsetX = _toolbar.Left - rect.Left / _scale;
            _toolbarOffsetY = _toolbar.Top - rect.Top / _scale;
        };
        _followTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _followTimer.Tick += (_, _) => FollowGameWindow();
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _refreshTimer.Tick += async (_, _) => await RefreshRuntimeAsync();
        SourceInitialized += (_, _) => { ApplyInputMode(); if (!_setupMode) ApplyDisplayAffinity(this); };
        _toolbar.SourceInitialized += (_, _) => { if (!_setupMode) ApplyDisplayAffinity(_toolbar); };
        _toolbar.Loaded += (_, _) => { if (!_setupMode) ApplyDisplayAffinity(_toolbar); };
        Closed += (_, _) => CloseOwnedWindows();
        Loaded += async (_, _) =>
        {
            _followTimer.Start();
            if (_setupMode)
            {
                _toolbar.SetSetupMode(true);
                _toolbar.SetCompactMode(true);
                _editing = true;
                ApplyInputMode();
                _toolbar.SetStatus("Molduras visíveis · arraste para posicionar · ✓ conclui", true,
                    SelectedBool("locked"), SelectedBool("enabled"));
                RenderRegions();
            }
            else _refreshTimer.Start();
            FollowGameWindow();
            if (!_setupMode)
            {
                await RefreshRuntimeAsync();
                ShowCompactMonitor();
            }
        };
    }

    private void CloseOwnedWindows()
    {
        _closed = true;
        _followTimer.Stop();
        _refreshTimer.Stop();
        _compactMonitor?.Close();
        _speechPopup?.Close();
        if (_toolbar.IsVisible) _toolbar.Close();
    }

    private void FollowGameWindow()
    {
        if (_closed) return;
        if (!TryGetClientRect(out var rect, out var dpi) || !IsGameOrDubSyncForeground())
        {
            Hide();
            _toolbar.Hide();
            _speechPopup?.SetOverlayVisible(false);
            _speechPopup?.Hide();
            return;
        }

        _scale = Math.Max(1, dpi) / 96.0;
        _clientWidth = rect.Width / _scale;
        _clientHeight = rect.Height / _scale;
        Left = rect.Left / _scale;
        Top = rect.Top / _scale;
        Width = Math.Max(1, _clientWidth);
        Height = Math.Max(1, _clientHeight);
        if (!_setupMode && WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        if (!_toolbar.IsDocked)
        {
            if (!_toolbarMoved)
            {
                _toolbarOffsetX = 12;
                _toolbarOffsetY = 46;
            }
            var toolbarLeft = Left + _toolbarOffsetX;
            var toolbarTop = Top + _toolbarOffsetY;
            if (Math.Abs(_toolbar.Left - toolbarLeft) > .5) _toolbar.Left = toolbarLeft;
            if (Math.Abs(_toolbar.Top - toolbarTop) > .5) _toolbar.Top = toolbarTop;
        }
        if (!_setupMode && _toolbar.WindowState == WindowState.Minimized)
            _toolbar.WindowState = WindowState.Normal;
        if (!_toolbar.IsVisible) _toolbar.Show();
        if (!_toolbar.Topmost) _toolbar.Topmost = true;
        if (_speechPopup is not null)
        {
            if (_speechPopupVisible)
            {
                PositionSpeechPopup();
                if (!_speechPopup.IsVisible) _speechPopup.Show();
                _speechPopup.SetOverlayVisible(true);
            }
            else
            {
                _speechPopup.SetOverlayVisible(false);
                _speechPopup.Hide();
            }
        }
        else if (_speechPopupVisible) TryShowPendingSpeech();
    }

    private bool TryGetClientRect(out PixelRect rect, out uint dpi)
    {
        rect = default;
        dpi = 96;
        if (_captureRect is { } capture && _monitorRect is { } monitor)
        {
            if (capture.Width < 80 || capture.Height < 80 || monitor.Width < 80 || monitor.Height < 80) return false;
            dpi = GetDpiForBounds(monitor);
            rect = capture;
            return true;
        }
        if (!IsWindow(_gameHwnd) || IsIconic(_gameHwnd) || !GetClientRect(_gameHwnd, out var client)) return false;
        var topLeft = new NativePoint { X = client.Left, Y = client.Top };
        var bottomRight = new NativePoint { X = client.Right, Y = client.Bottom };
        if (!ClientToScreen(_gameHwnd, ref topLeft) || !ClientToScreen(_gameHwnd, ref bottomRight)) return false;
        var width = bottomRight.X - topLeft.X;
        var height = bottomRight.Y - topLeft.Y;
        if (width < 80 || height < 80) return false;
        dpi = GetDpiForWindow(_gameHwnd);
        if (dpi < 48) dpi = 96;
        rect = new PixelRect(topLeft.X, topLeft.Y, width, height);
        return true;
    }

    private bool IsGameOrDubSyncForeground()
    {
        // Setup is an explicit, temporary positioning mode. Showing it only
        // after another app receives focus makes the button appear broken.
        if (_setupMode) return true;
        // Monitor overlays are tied to a physical screen rather than focus.
        // Keep them and their controls available while the app is minimized
        // or the player clicks another window on that display.
        if (_captureRect is not null && _monitorRect is not null) return true;
        var foreground = GetForegroundWindow();
        if (foreground == 0) return false;
        GetWindowThreadProcessId(foreground, out var processId);
        var ownProcessId = (uint)Process.GetCurrentProcess().Id;
        var mainWindow = Application.Current?.MainWindow as Window;
        var mainHandle = mainWindow is null ? 0 : new WindowInteropHelper(mainWindow).Handle;
        if (foreground == mainHandle && mainHandle != 0)
            return mainWindow?.WindowState != WindowState.Minimized;
        if (processId == GetProcessIdForWindow(_gameHwnd)) return true;
        if (processId != ownProcessId) return false;
        return true;
    }

    private static uint GetProcessIdForWindow(nint hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    private void ApplyInputMode()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        var style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        style |= WsExToolWindow;
        if (_editing) style &= ~(long)(WsExTransparent | WsExNoActivate);
        else style |= WsExTransparent | WsExNoActivate;
        SetWindowLongPtr(hwnd, GwlExStyle, new nint(style));
        // Positioning runs before OCR starts. Keeping this window capturable
        // makes its frame visible to remote desktop and screen-sharing users.
        SetWindowDisplayAffinity(hwnd, _setupMode ? WdaNone : WdaExcludeFromCapture);
        SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpFrameChanged);
    }

    private static void ApplyDisplayAffinity(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != 0) SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
    }

    private static uint GetDpiForBounds(PixelRect bounds)
    {
        var point = new NativePoint { X = bounds.Left + bounds.Width / 2, Y = bounds.Top + bounds.Height / 2 };
        var monitor = MonitorFromPoint(point, MonitorDefaultToNearest);
        if (monitor != 0 && GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 && dpiX >= 48) return dpiX;
        return 96;
    }

    private async Task RefreshRuntimeAsync()
    {
        if (_closed || _saving || _setupMode) return;
        try
        {
            var status = await _api.GetRuntimeStatusAsync(_sessionId);
            var state = String(status, "state");
            _paused = state == "paused";
            if (status.TryGetProperty("regions", out var regions) && regions.ValueKind == JsonValueKind.Array && !_dragging)
            {
                _regions = JsonNode.Parse(regions.GetRawText())?.AsArray() ?? [];
                _selectedIndex = Math.Clamp(_selectedIndex, -1, _regions.Count - 1);
            }
            UpdateToolbarStatus(state);
            RenderRegions();
            var pending = await _api.GetRuntimePendingAsync(_sessionId);
            var discoveredNewSpeech = false;
            foreach (var item in pending.Events.AsEnumerable().Reverse())
            {
                if (!_notifiedEvents.Add(item.EventId)) continue;
                _pendingSpeech.Enqueue(item);
                discoveredNewSpeech = true;
            }
            if (discoveredNewSpeech && _speechDisplayPreferences.AutoConfirmMode == "next")
            {
                if (_speechPopup is not null) await _speechPopup.AutoConfirmAsync();
                else if (_speechLookupInProgress) _confirmSpeechAfterLookup = true;
            }
            TryShowPendingSpeech();
            if (state is "complete" or "failed" or "stopped")
            {
                _refreshTimer.Stop();
                _ = Dispatcher.BeginInvoke(new Action(Close));
            }
        }
        catch (Exception exception)
        {
            _toolbar.SetStatus("A API da sessão não respondeu: " + exception.Message, _editing,
                SelectedBool("locked"), SelectedBool("enabled"));
        }
    }

    private async void TryShowPendingSpeech()
    {
        if (_closed || _speechPopup is not null || _speechLookupInProgress || _pendingSpeech.Count == 0 ||
            !_speechPopupVisible || !IsVisible || !IsGameOrDubSyncForeground()) return;
        var item = _pendingSpeech.Dequeue();
        _speechLookupInProgress = true;
        try
        {
            var matchResponse = await _api.GetRuntimeDialogueMatchAsync(_sessionId, item.EventId);
            item.DialogueMatch = matchResponse?.Match;
            item.TakePlayback = matchResponse?.TakePlayback;
        }
        catch
        {
            // A temporary catalog/API failure must not block the review popup.
            item.DialogueMatchUnavailable = true;
        }
        finally
        {
            _speechLookupInProgress = false;
        }
        if (_closed) return;
        if (!_speechPopupVisible)
        {
            _pendingSpeech.Enqueue(item);
            return;
        }
        _speechPopup = new RuntimeSpeechReviewWindow(_api, _sessionId, item, () =>
        {
            _speechPopup = null;
            if (!_closed) Dispatcher.BeginInvoke(new Action(TryShowPendingSpeech));
        }, _speechDisplayPreferences) { Owner = this };
        _speechPopup.SourceInitialized += (_, _) => ApplyDisplayAffinity(_speechPopup);
        PositionSpeechPopup();
        _speechPopup.Show();
        _speechPopup.SetOverlayVisible(true);
        ApplyDisplayAffinity(_speechPopup);
        if (_confirmSpeechAfterLookup)
        {
            _confirmSpeechAfterLookup = false;
            await _speechPopup.AutoConfirmAsync();
        }
    }

    private void PositionSpeechPopup()
    {
        if (_speechPopup is null) return;
        var left = Left + Math.Max(10, Width - _speechPopup.Width - 18);
        var top = Top + Math.Max(10, Height - _speechPopup.Height - 18);
        if (Math.Abs(_speechPopup.Left - left) > .5) _speechPopup.Left = left;
        if (Math.Abs(_speechPopup.Top - top) > .5) _speechPopup.Top = top;
    }

    private void UpdateToolbarStatus(string state)
    {
        if (_setupMode)
        {
            _toolbar.SetStatus(_editing
                ? "Posicionamento ativo · arraste o centro ou as bordas"
                : "Molduras salvas e visíveis sobre o jogo", _editing,
                SelectedBool("locked"), SelectedBool("enabled"));
            return;
        }
        var selected = SelectedRegion();
        var label = state switch
        {
            "running" => _editing ? "Capturando · ajuste de ROI" : "Capturando · clique passa para o jogo",
            "paused" => "Captura pausada",
            "preparing" => "Preparando captura",
            "stopping" => "Salvando evento e encerrando",
            _ => "Captura " + state
        };
        if (selected is not null) label += " · " + String(selected, "name");
        _toolbar.SetStatus(label, _editing, selected is null ? null : Bool(selected, "locked", false),
            selected is null ? null : Bool(selected, "enabled", true), _paused);
    }

    private void RenderRegions()
    {
        if (_closed || !OverlayCanvas.IsLoaded || OverlayCanvas.ActualWidth < 2 || OverlayCanvas.ActualHeight < 2) return;
        OverlayCanvas.Children.Clear();
        if (!_roiFramesVisible) return;
        var labels = new List<OverlayLabel>();
        var protectedBoxes = new List<Box>();
        for (var index = 0; index < _regions.Count; index++)
        {
            if (_regions[index] is not JsonObject region || !Bool(region, "enabled", true)) continue;
            var box = ReadBox(region);
            protectedBoxes.Add(box);
            var selected = index == _selectedIndex && !_selectedSpeaker;
            AddOutline(box, selected ? Color.FromRgb(58, 217, 191) : Color.FromRgb(81, 160, 212),
                selected ? 2.7 : 1.5, false, index, false);
            labels.Add(new OverlayLabel(
                $"{(Bool(region, "locked", false) ? "▣ " : "")}{String(region, "name")}",
                selected ? Color.FromRgb(58, 217, 191) : Color.FromRgb(81, 160, 212), box));
            if (Bool(region, "speaker_enabled", false) && region["speaker_region"] is JsonObject speaker)
            {
                var speakerBox = ReadBox(speaker);
                protectedBoxes.Add(speakerBox);
                var speakerSelected = index == _selectedIndex && _selectedSpeaker;
                AddOutline(speakerBox, speakerSelected ? Color.FromRgb(255, 197, 92) : Color.FromRgb(255, 197, 92),
                    speakerSelected ? 2.7 : 1.7, true, index, true);
                labels.Add(new OverlayLabel("PERSONAGEM", Color.FromRgb(255, 197, 92), speakerBox));
            }
        }
        if (_creating)
        {
            protectedBoxes.Add(_previewBox);
            AddOutline(_previewBox, Color.FromRgb(255, 197, 92), 2, true, -1, _drawMode == "speaker");
            labels.Add(new OverlayLabel(_drawMode == "speaker" ? "PERSONAGEM" : "NOVA ROI",
                Color.FromRgb(255, 197, 92), _previewBox));
        }
        RenderDynamicLabels(labels, protectedBoxes, OverlayCanvas.ActualWidth, OverlayCanvas.ActualHeight);
    }

    private void AddOutline(Box box, Color color, double thickness, bool dashed, int index, bool speaker)
    {
        var width = OverlayCanvas.ActualWidth;
        var height = OverlayCanvas.ActualHeight;
        var left = box.X * width;
        var top = box.Y * height;
        var rect = new Rectangle
        {
            Width = Math.Max(1, box.Width * width),
            Height = Math.Max(1, box.Height * height),
            Stroke = new SolidColorBrush(color),
            StrokeThickness = thickness,
            Fill = new SolidColorBrush(Color.FromArgb(24, color.R, color.G, color.B)),
            StrokeDashArray = dashed ? [5, 3] : null,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(rect, left);
        Canvas.SetTop(rect, top);
        OverlayCanvas.Children.Add(rect);
        if (_editing && index == _selectedIndex && speaker == _selectedSpeaker && !Bool(SelectedRegion()!, "locked", false))
        {
            // Separate grips make the subtitle ROI and its optional name area
            // independently editable even when their rectangles overlap.
            var gripLeft = box.X * width;
            var gripTop = box.Y * height;
            var right = box.Right * width;
            var bottom = box.Bottom * height;
            var centerX = (gripLeft + right) / 2;
            var centerY = (gripTop + bottom) / 2;
            AddCornerMarker(gripLeft - 5, gripTop - 5, width, height, color); // mover
            AddCornerMarker(centerX - 5, gripTop - 5, width, height, color);
            AddCornerMarker(right - 5, gripTop - 5, width, height, color);
            AddCornerMarker(right - 5, centerY - 5, width, height, color);
            AddCornerMarker(right - 5, bottom - 5, width, height, color);
            AddCornerMarker(centerX - 5, bottom - 5, width, height, color);
            AddCornerMarker(gripLeft - 5, bottom - 5, width, height, color);
            AddCornerMarker(gripLeft - 5, centerY - 5, width, height, color);
        }
    }

    private void RenderDynamicLabels(IReadOnlyList<OverlayLabel> labels, IReadOnlyList<Box> protectedBoxes,
        double canvasWidth, double canvasHeight)
    {
        var occupiedLabels = new List<Rect>();
        var protectedRects = protectedBoxes.Select(box => ToCanvasRect(box, canvasWidth, canvasHeight)).ToArray();

        // Place longer names first so short ROI labels can use the remaining gaps.
        foreach (var label in labels.OrderByDescending(item => item.Text.Length))
        {
            var maxWidth = Math.Max(1, canvasWidth - 4);
            var tag = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(220, 16, 27, 41)),
                BorderBrush = new SolidColorBrush(label.Color),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 2, 5, 2),
                IsHitTestVisible = false,
                MaxWidth = maxWidth,
                Child = new TextBlock
                {
                    Text = label.Text,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(label.Color),
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = Math.Max(1, maxWidth - 12)
                }
            };
            tag.Measure(new Size(maxWidth, Math.Max(1, canvasHeight)));
            var tagWidth = Math.Clamp(Math.Ceiling(tag.DesiredSize.Width), 1, maxWidth);
            var tagHeight = Math.Clamp(Math.Ceiling(tag.DesiredSize.Height), 1, Math.Max(1, canvasHeight));
            tag.Width = tagWidth;
            tag.Height = tagHeight;

            var box = ToCanvasRect(label.Box, canvasWidth, canvasHeight);
            var candidates = GetLabelCandidates(box, tagWidth, tagHeight, canvasWidth, canvasHeight);
            var best = candidates
                .Select((candidate, order) => new
                {
                    Bounds = candidate,
                    Score = ScoreLabelCandidate(candidate, protectedRects, occupiedLabels, order)
                })
                .MinBy(candidate => candidate.Score)!.Bounds;

            Canvas.SetLeft(tag, best.Left);
            Canvas.SetTop(tag, best.Top);
            OverlayCanvas.Children.Add(tag);
            occupiedLabels.Add(best);
        }
    }

    private static Rect ToCanvasRect(Box box, double canvasWidth, double canvasHeight) =>
        new(box.X * canvasWidth, box.Y * canvasHeight,
            Math.Max(0, box.Width * canvasWidth), Math.Max(0, box.Height * canvasHeight));

    private static IReadOnlyList<Rect> GetLabelCandidates(Rect box, double labelWidth, double labelHeight,
        double canvasWidth, double canvasHeight)
    {
        const double gap = 4;
        var minX = Math.Max(0, canvasWidth - labelWidth);
        var minY = Math.Max(0, canvasHeight - labelHeight);
        var left = box.Left;
        var right = box.Right - labelWidth;
        var centered = box.Left + (box.Width - labelWidth) / 2;
        var above = box.Top - labelHeight - gap;
        var below = box.Bottom + gap;
        var besideLeft = box.Left - labelWidth - gap;
        var besideRight = box.Right + gap;
        var middleY = box.Top + (box.Height - labelHeight) / 2;
        var bottomY = box.Bottom - labelHeight;

        Rect Candidate(double x, double y) => new(
            Math.Clamp(x, 0, minX), Math.Clamp(y, 0, minY), labelWidth, labelHeight);

        var candidates = new List<Rect>
        {
            Candidate(left, above), Candidate(right, above), Candidate(left, below), Candidate(right, below),
            Candidate(besideRight, box.Top), Candidate(besideRight, middleY), Candidate(besideRight, bottomY),
            Candidate(besideLeft, box.Top), Candidate(besideLeft, middleY), Candidate(besideLeft, bottomY),
            Candidate(centered, above), Candidate(centered, below)
        };

        // If nearby spots are covered by other ROIs, search stable positions
        // across the canvas before allowing a tag to cover another reading area.
        foreach (var yFraction in new[] { 0d, .25, .5, .75, 1d })
        foreach (var xFraction in new[] { 0d, .25, .5, .75, 1d })
            candidates.Add(Candidate(minX * xFraction, minY * yFraction));

        return candidates.Distinct().ToArray();
    }

    private static double ScoreLabelCandidate(Rect candidate, IReadOnlyList<Rect> protectedRects,
        IReadOnlyList<Rect> occupiedLabels, int order)
    {
        var score = order * .01;
        foreach (var protectedRect in protectedRects)
        {
            var overlap = candidate;
            overlap.Intersect(protectedRect);
            if (!overlap.IsEmpty) score += overlap.Width * overlap.Height * 1000;
        }
        foreach (var occupied in occupiedLabels)
        {
            var overlap = candidate;
            overlap.Intersect(occupied);
            if (!overlap.IsEmpty) score += overlap.Width * overlap.Height * 2000;
        }
        return score;
    }

    private void AddCornerMarker(double x, double y, double canvasWidth, double canvasHeight, Color color)
    {
        const double size = 10;
        var marker = new Rectangle
        {
            Width = size,
            Height = size,
            Fill = new SolidColorBrush(color),
            Stroke = Brushes.White,
            StrokeThickness = 1,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(marker, Math.Clamp(x, 0, Math.Max(0, canvasWidth - size)));
        Canvas.SetTop(marker, Math.Clamp(y, 0, Math.Max(0, canvasHeight - size)));
        OverlayCanvas.Children.Add(marker);
    }

    private void OverlayCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_editing) return;
        var point = e.GetPosition(OverlayCanvas);
        _pointerStart = point;
        if (_drawMode is not null)
        {
            _creating = true;
            _previewBox = new Box(point.X / _clientWidth, point.Y / _clientHeight, 0, 0);
            OverlayCanvas.CaptureMouse();
            RenderRegions();
            e.Handled = true;
            return;
        }

        var hit = HitTest(point);
        if (hit.Index < 0) return;
        _selectedIndex = hit.Index;
        _selectedSpeaker = hit.Speaker;
        if (SelectedBool("locked") == true)
        {
            UpdateToolbarStatus("running");
            e.Handled = true;
            return;
        }
        _dragOrigin = hit.Speaker ? ReadBox(SelectedRegion()?["speaker_region"] as JsonObject) : ReadBox(SelectedRegion());
        _resizeEdges = hit.ResizeEdges;
        _dragging = true;
        _creating = false;
        OverlayCanvas.CaptureMouse();
        RenderRegions();
        e.Handled = true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !_editing) return;
        _editing = false;
        _drawMode = null;
        _dragging = false;
        _creating = false;
        OverlayCanvas.ReleaseMouseCapture();
        ApplyInputMode();
        _toolbar.SetStatus("Ajuste de ROI encerrado", _editing, SelectedBool("locked"), SelectedBool("enabled"), _paused);
        RenderRegions();
        e.Handled = true;
    }

    private void OverlayCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        var point = e.GetPosition(OverlayCanvas);
        if (!_editing) return;
        if (!_dragging && !_creating)
        {
            var hover = HitTest(point);
            OverlayCanvas.Cursor = hover.Index < 0 ? Cursors.Arrow : CursorForResize(hover.ResizeEdges);
            return;
        }
        if (_creating)
        {
            var left = Math.Min(_pointerStart.X, point.X) / _clientWidth;
            var top = Math.Min(_pointerStart.Y, point.Y) / _clientHeight;
            var right = Math.Max(_pointerStart.X, point.X) / _clientWidth;
            var bottom = Math.Max(_pointerStart.Y, point.Y) / _clientHeight;
            _previewBox = Clamp(new Box(left, top, right - left, bottom - top));
        }
        else if (_selectedIndex >= 0 && SelectedRegion() is JsonObject region)
        {
            var dx = (point.X - _pointerStart.X) / _clientWidth;
            var dy = (point.Y - _pointerStart.Y) / _clientHeight;
            var next = _resizeEdges != ResizeEdges.None
                ? ResizeBox(_dragOrigin, _resizeEdges, dx, dy)
                : Clamp(_dragOrigin with { X = _dragOrigin.X + dx, Y = _dragOrigin.Y + dy });
            if (_selectedSpeaker && region["speaker_region"] is JsonObject speaker)
                WriteBox(speaker, next);
            else WriteBox(region, next);
        }
        RenderRegions();
    }

    private async void OverlayCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_editing || (!_dragging && !_creating)) return;
        OverlayCanvas.ReleaseMouseCapture();
        if (_creating)
        {
            if (_previewBox.Width < 0.012 || _previewBox.Height < 0.012)
            {
                _toolbar.SetStatus("A área ficou pequena. Arraste um retângulo maior.", _editing, null, null);
            }
            else if (_drawMode == "speaker")
            {
                    if (SelectedRegion() is JsonObject region && !Bool(region, "locked", false))
                {
                    region["speaker_enabled"] = true;
                    region["speaker_region"] = BoxNode(_previewBox);
                    _selectedSpeaker = true;
                    try { await SaveRegionsAsync(); }
                    catch (Exception exception) { _toolbar.SetStatus("Falha ao salvar a área de personagem: " + exception.Message, _editing, SelectedBool("locked"), SelectedBool("enabled")); }
                }
                else _toolbar.SetStatus("Selecione uma ROI de diálogo antes de marcar o personagem.", _editing, null, null);
            }
            else
            {
                var index = 1;
                var names = _regions.OfType<JsonObject>().Select(item => String(item, "name")).ToHashSet(StringComparer.OrdinalIgnoreCase);
                while (names.Contains($"ROI {index}")) index++;
                _regions.Add(new JsonObject
                {
                    ["roi_id"] = Guid.NewGuid().ToString(), ["name"] = $"ROI {index}",
                    ["x"] = _previewBox.X, ["y"] = _previewBox.Y, ["width"] = _previewBox.Width, ["height"] = _previewBox.Height,
                    ["enabled"] = true, ["locked"] = false,
                    ["lifetime"] = new JsonObject { ["enabled"] = false, ["windows"] = new JsonArray() },
                    ["motion"] = new JsonObject { ["enabled"] = false, ["keyframes"] = new JsonArray() },
                    ["speaker_enabled"] = false, ["speaker_region"] = null,
                    ["character_detection"] = new JsonObject { ["enabled"] = true, ["prefix_before_colon"] = true, ["color_enabled"] = false, ["color_rules"] = new JsonArray() }
                });
                _selectedIndex = _regions.Count - 1;
                _selectedSpeaker = false;
                try { await SaveRegionsAsync(); }
                catch (Exception exception) { _toolbar.SetStatus("Falha ao salvar a nova ROI: " + exception.Message, _editing, SelectedBool("locked"), SelectedBool("enabled")); }
            }
            _drawMode = null;
            _creating = false;
        }
        else if (_dragging)
        {
            _dragging = false;
            try { await SaveRegionsAsync(); }
            catch (Exception exception) { _toolbar.SetStatus("Falha ao salvar as dimensões da ROI: " + exception.Message, _editing, SelectedBool("locked"), SelectedBool("enabled")); }
        }
        RenderRegions();
        e.Handled = true;
    }

    private static Cursor CursorForResize(ResizeEdges edges)
    {
        if (edges == ResizeEdges.None) return Cursors.SizeAll;
        var horizontal = edges.HasFlag(ResizeEdges.Left) || edges.HasFlag(ResizeEdges.Right);
        var vertical = edges.HasFlag(ResizeEdges.Top) || edges.HasFlag(ResizeEdges.Bottom);
        if (horizontal && vertical)
        {
            var northwestSoutheast = edges.HasFlag(ResizeEdges.Left) == edges.HasFlag(ResizeEdges.Top);
            return northwestSoutheast ? Cursors.SizeNWSE : Cursors.SizeNESW;
        }
        return horizontal ? Cursors.SizeWE : Cursors.SizeNS;
    }

    private static Box ResizeBox(Box origin, ResizeEdges edges, double dx, double dy)
    {
        const double minSize = 0.01;
        var left = origin.X;
        var top = origin.Y;
        var right = origin.Right;
        var bottom = origin.Bottom;
        if (edges.HasFlag(ResizeEdges.Left)) left = Math.Clamp(left + dx, 0, right - minSize);
        if (edges.HasFlag(ResizeEdges.Right)) right = Math.Clamp(right + dx, left + minSize, 1);
        if (edges.HasFlag(ResizeEdges.Top)) top = Math.Clamp(top + dy, 0, bottom - minSize);
        if (edges.HasFlag(ResizeEdges.Bottom)) bottom = Math.Clamp(bottom + dy, top + minSize, 1);
        return new Box(left, top, right - left, bottom - top);
    }

    private (int Index, bool Speaker, ResizeEdges ResizeEdges) HitTest(Point point)
    {
        var x = point.X / _clientWidth;
        var y = point.Y / _clientHeight;
        var nearestGrip = (Index: -1, Speaker: false, ResizeEdges: ResizeEdges.None, Distance: double.MaxValue);
        if (_selectedIndex >= 0 && _selectedIndex < _regions.Count &&
            _regions[_selectedIndex] is JsonObject selected && Bool(selected, "enabled", true) && !Bool(selected, "locked", false))
        {
            ConsiderGrips(ReadBox(selected), _selectedIndex, false);
            if (Bool(selected, "speaker_enabled", false) && selected["speaker_region"] is JsonObject selectedSpeaker)
                ConsiderGrips(ReadBox(selectedSpeaker), _selectedIndex, true);
        }
        if (nearestGrip.Index >= 0) return (nearestGrip.Index, nearestGrip.Speaker, nearestGrip.ResizeEdges);

        for (var index = _regions.Count - 1; index >= 0; index--)
        {
            if (_regions[index] is not JsonObject region || !Bool(region, "enabled", true)) continue;
            if (Bool(region, "speaker_enabled", false) && region["speaker_region"] is JsonObject speaker && Contains(ReadBox(speaker), x, y))
                return (index, true, ResizeEdges.None);
            if (Contains(ReadBox(region), x, y)) return (index, false, ResizeEdges.None);
        }
        return (-1, false, ResizeEdges.None);

        void ConsiderGrips(Box box, int index, bool speaker)
        {
            var left = box.X * _clientWidth;
            var top = box.Y * _clientHeight;
            var right = box.Right * _clientWidth;
            var bottom = box.Bottom * _clientHeight;
            var centerX = (left + right) / 2;
            var centerY = (top + bottom) / 2;
            Consider(left, top, ResizeEdges.None); // mover
            Consider(centerX, top, ResizeEdges.Top);
            Consider(right, top, ResizeEdges.Top | ResizeEdges.Right);
            Consider(right, centerY, ResizeEdges.Right);
            Consider(right, bottom, ResizeEdges.Right | ResizeEdges.Bottom);
            Consider(centerX, bottom, ResizeEdges.Bottom);
            Consider(left, bottom, ResizeEdges.Left | ResizeEdges.Bottom);
            Consider(left, centerY, ResizeEdges.Left);

            void Consider(double gx, double gy, ResizeEdges edges)
            {
                var dx = point.X - gx;
                var dy = point.Y - gy;
                var distance = dx * dx + dy * dy;
                if (distance <= 15 * 15 && distance < nearestGrip.Distance)
                    nearestGrip = (index, speaker, edges, distance);
            }
        }
    }

    private void HandleToolbarCommand(string command)
    {
        _ = HandleToolbarCommandAsync(command);
    }

    private async Task HandleToolbarCommandAsync(string command)
    {
        try
        {
            switch (command)
            {
                case "edit":
                    _editing = !_editing;
                    _drawMode = null;
                    ApplyInputMode();
                    _toolbar.SetStatus(_editing ? "Ajuste ativo · arraste o centro para mover; alças das bordas redimensionam" : _setupMode ? "Molduras salvas e visíveis sobre o jogo" : "Clique passa para o jogo", _editing, SelectedBool("locked"), SelectedBool("enabled"));
                    RenderRegions();
                    break;
                case "dialogue":
                    BeginDialogueRegionDrawing();
                    break;
                case "speaker":
                    if (SelectedRegion() is null) { _toolbar.SetStatus("Selecione uma ROI de diálogo primeiro.", _editing, null, null); break; }
                    BeginSpeakerRegionDrawing(String(SelectedRegion()!, "roi_id"));
                    break;
                case "duplicate": DuplicateSelected(); await SaveRegionsAsync(); break;
                case "rename": if (RenameSelected()) await SaveRegionsAsync(); break;
                case "lock": if (ToggleSelected("locked")) await SaveRegionsAsync(); break;
                case "hide": if (ToggleSelected("enabled")) await SaveRegionsAsync(); break;
                case "delete": if (DeleteSelected()) await SaveRegionsAsync(); break;
                case "orientation": _toolbar.ToggleOrientation(); _toolbarMoved = false; break;
                case "compact": _toolbar.SetCompactMode(!_toolbar.IsCompact); _toolbarMoved = false; break;
                case "toggle-frames": ToggleRoiFrames(); break;
                case "toggle-caption": ToggleSpeechPopup(); break;
                case "toggle-monitor": ToggleCompactMonitor(); break;
                case "toggle-main": ToggleMainApplication(); break;
                case "done" when _setupMode:
                    await SaveRegionsAsync();
                    _editing = false;
                    _drawMode = null;
                    ApplyInputMode();
                    _toolbar.SetStatus("Molduras salvas e visíveis sobre o jogo", false, SelectedBool("locked"), SelectedBool("enabled"));
                    RenderRegions();
                    break;
                case "start" when _setupMode:
                    await SaveRegionsAsync();
                    if (_startCapture is null)
                    {
                        _toolbar.SetStatus("Ação de início indisponível; volte à tela Captura Real para iniciar.", _editing,
                            SelectedBool("locked"), SelectedBool("enabled"));
                        break;
                    }
                    _toolbar.SetStatus("Salvando as áreas e iniciando Captura Real…", _editing,
                        SelectedBool("locked"), SelectedBool("enabled"));
                    await _startCapture();
                    break;
                case "close" when _setupMode:
                    await SaveRegionsAsync();
                    Close();
                    break;
                case "pause":
                    await _api.PostEmptyAsync($"api/runtime-capture/{Uri.EscapeDataString(_sessionId)}/{(_paused ? "resume" : "pause")}");
                    await RefreshRuntimeAsync();
                    break;
                case "resume":
                    await _api.PostEmptyAsync($"api/runtime-capture/{Uri.EscapeDataString(_sessionId)}/resume");
                    await RefreshRuntimeAsync();
                    break;
                case "stop":
                    await _api.PostEmptyAsync($"api/runtime-capture/{Uri.EscapeDataString(_sessionId)}/stop");
                    _toolbar.SetStatus("Salvando a fala atual antes de encerrar…", _editing, null, null);
                    ShowMainApplication();
                    Close();
                    break;
            }
        }
        catch (Exception exception)
        {
            _toolbar.SetStatus("Não foi possível aplicar a ação: " + exception.Message, _editing,
                SelectedBool("locked"), SelectedBool("enabled"));
        }
    }

    private void DuplicateSelected()
    {
        if (SelectedRegion() is not JsonObject region) return;
        var clone = (JsonObject)region.DeepClone();
        clone["roi_id"] = Guid.NewGuid().ToString();
        clone["name"] = String(region, "name") + " cópia";
        var box = ReadBox(region);
        var dx = box.X + 0.025 > 1 - box.Width ? -0.025 : 0.025;
        var dy = box.Y + 0.025 > 1 - box.Height ? -0.025 : 0.025;
        WriteBox(clone, Clamp(box with { X = box.X + dx, Y = box.Y + dy }));
        if (clone["speaker_region"] is JsonObject speaker)
        {
            var speakerBox = ReadBox(speaker);
            WriteBox(speaker, Clamp(speakerBox with { X = speakerBox.X + dx, Y = speakerBox.Y + dy }));
        }
        _regions.Add(clone);
        _selectedIndex = _regions.Count - 1;
        // Duplicating a speaker sub-area duplicates its owning ROI and its speaker area.
    }

    private bool RenameSelected()
    {
        var region = SelectedRegion();
        if (region is null) return false;
        var dialog = new Window
        {
            Title = "Renomear ROI", Width = 360, Height = 142, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.ToolWindow, Owner = _toolbar,
            Topmost = true,
            Background = new SolidColorBrush(Color.FromRgb(19, 30, 44)), Foreground = Brushes.White
        };
        var input = new TextBox { Text = String(region, "name"), Margin = new Thickness(12), Padding = new Thickness(7) };
        var save = new Button { Content = "Salvar nome", IsDefault = true, Margin = new Thickness(12, 0, 12, 10), Padding = new Thickness(8) };
        save.Click += (_, _) => { dialog.DialogResult = true; dialog.Close(); };
        var layout = new DockPanel();
        DockPanel.SetDock(save, Dock.Bottom);
        layout.Children.Add(save); layout.Children.Add(input);
        dialog.Content = layout;
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(input.Text))
        {
            var name = input.Text.Trim();
            region["name"] = name[..Math.Min(name.Length, 48)];
            return true;
        }
        return false;
    }

    private bool ToggleSelected(string key)
    {
        if (SelectedRegion() is not JsonObject region) return false;
        if (key == "enabled" && Bool(region, key, true) && !HasOtherEnabledRegion(_selectedIndex))
        {
            _toolbar.SetStatus("Mantenha ao menos uma ROI de diálogo visível para a captura.", _editing, SelectedBool("locked"), SelectedBool("enabled"), _paused);
            return false;
        }
        if (key == "enabled") region[key] = !Bool(region, key, true);
        else region[key] = !Bool(region, key, false);
        return true;
    }

    private bool DeleteSelected()
    {
        if (SelectedRegion() is not JsonObject region) return false;
        if (_selectedSpeaker)
        {
            region["speaker_enabled"] = false;
            region["speaker_region"] = null;
            _selectedSpeaker = false;
        }
        else
        {
            if (_regions.Count <= 1 || (Bool(region, "enabled", true) && !HasOtherEnabledRegion(_selectedIndex)))
            {
                _toolbar.SetStatus("Mantenha pelo menos uma ROI de diálogo visível.", _editing, null, null, _paused);
                return false;
            }
            _regions.RemoveAt(_selectedIndex);
            _selectedIndex = Math.Min(_selectedIndex, _regions.Count - 1);
        }
        return true;
    }

    private bool HasOtherEnabledRegion(int exceptIndex) => _regions
        .Select((item, index) => (item, index))
        .Any(pair => pair.index != exceptIndex && pair.item is JsonObject region && Bool(region, "enabled", true));

    private async Task SaveRegionsAsync()
    {
        if (_saving) return;
        _saving = true;
        try
        {
            var payload = new JsonArray(_regions.Select(item => item?.DeepClone()).ToArray());
            if (_setupMode)
            {
                _persistLocalRegions?.Invoke(payload, SelectedRegion() is JsonObject selected ? String(selected, "roi_id") : null);
                _toolbar.SetStatus("Áreas salvas no perfil local", _editing, SelectedBool("locked"), SelectedBool("enabled"));
                return;
            }
            var response = await _api.PutAsync($"api/runtime-capture/{Uri.EscapeDataString(_sessionId)}/regions", new { regions = payload });
            if (response.TryGetProperty("regions", out var regions) && regions.ValueKind == JsonValueKind.Array)
                _regions = JsonNode.Parse(regions.GetRawText())?.AsArray() ?? payload;
            _persistLocalRegions?.Invoke(new JsonArray(_regions.Select(item => item?.DeepClone()).ToArray()),
                SelectedRegion() is JsonObject selectedRegion ? String(selectedRegion, "roi_id") : null);
            _toolbar.SetStatus("ROI salva · captura continua", _editing, SelectedBool("locked"), SelectedBool("enabled"));
        }
        finally
        {
            _saving = false;
            RenderRegions();
        }
    }

    private JsonObject? SelectedRegion() => _selectedIndex >= 0 && _selectedIndex < _regions.Count
        ? _regions[_selectedIndex] as JsonObject : null;

    private bool? SelectedBool(string key) => SelectedRegion() is JsonObject region ? Bool(region, key, key == "enabled") : null;

    private static Box ReadBox(JsonObject? region) => region is null ? new Box(0, 0, 0, 0) :
        new Box(Number(region, "x"), Number(region, "y"), Number(region, "width"), Number(region, "height"));

    private static void WriteBox(JsonObject target, Box box)
    {
        target["x"] = box.X; target["y"] = box.Y; target["width"] = box.Width; target["height"] = box.Height;
    }

    private static JsonObject BoxNode(Box box) => new() { ["x"] = box.X, ["y"] = box.Y, ["width"] = box.Width, ["height"] = box.Height };
    private static bool Contains(Box box, double x, double y) => x >= box.X && x <= box.Right && y >= box.Y && y <= box.Bottom;

    private static Box Clamp(Box box)
    {
        var width = Math.Clamp(box.Width, 0.01, 1.0);
        var height = Math.Clamp(box.Height, 0.01, 1.0);
        return new Box(Math.Clamp(box.X, 0, 1 - width), Math.Clamp(box.Y, 0, 1 - height), width, height);
    }

    private static bool Bool(JsonObject value, string key, bool fallback) => value[key] is JsonValue node && node.TryGetValue<bool>(out var result) ? result : fallback;
    private static double Number(JsonObject value, string key) => value[key] is JsonValue node && node.TryGetValue<double>(out var result) ? result : 0;
    private static string String(JsonElement value, string key) => value.TryGetProperty(key, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() ?? "" : "";
    private static string String(JsonObject value, string key) => value[key]?.GetValue<string>() ?? "";

    private readonly record struct PixelRect(int Left, int Top, int Width, int Height);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref NativePoint point);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(NativePoint point, int flags);
    [DllImport("Shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
}
