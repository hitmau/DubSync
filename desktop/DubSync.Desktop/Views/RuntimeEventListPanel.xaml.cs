using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DubSync.Desktop.Models;
using DubSync.Desktop.Services;

namespace DubSync.Desktop.Views;

/// <summary>
/// Reusable presentation for runtime-captured dialogue events.
/// Owns only list presentation and selection forwarding; capture/API state stays with the host.
/// </summary>
public partial class RuntimeEventListPanel : UserControl
{
    private readonly ObservableCollection<RuntimePendingEvent> _events = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private DubSyncApiClient? _api;
    private CaptureMonitorState? _captureState;
    private bool _refreshing;

    public static readonly DependencyProperty ItemsSourceProperty = DependencyProperty.Register(
        nameof(ItemsSource), typeof(IEnumerable), typeof(RuntimeEventListPanel), new PropertyMetadata(null, OnItemsSourceChanged));

    public static readonly DependencyProperty SelectedItemProperty = DependencyProperty.Register(
        nameof(SelectedItem), typeof(object), typeof(RuntimeEventListPanel), new FrameworkPropertyMetadata(
            null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public IEnumerable? ItemsSource
    {
        get => (IEnumerable?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public object? SelectedItem
    {
        get => GetValue(SelectedItemProperty);
        set => SetValue(SelectedItemProperty, value);
    }

    /// <summary>Raised after the selected event changes; inspect <see cref="SelectedItem"/> for the current item.</summary>
    public event SelectionChangedEventHandler? SelectionChanged;

    public RuntimeEventListPanel()
    {
        InitializeComponent();
        ItemsSource = _events;
        _timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += Panel_Loaded;
        Unloaded += Panel_Unloaded;
        RefreshEmptyState();
    }

    public void ConfigurePolling(DubSyncApiClient api, CaptureMonitorState captureState)
    {
        if (_captureState is not null) _captureState.Changed -= CaptureState_Changed;
        _api = api;
        _captureState = captureState;
        if (IsLoaded)
        {
            _captureState.Changed += CaptureState_Changed;
            _ = RefreshAsync();
        }
    }

    public void UpdateApiClient(DubSyncApiClient api)
    {
        _api = api;
        _ = RefreshAsync();
    }

    private async void Panel_Loaded(object sender, RoutedEventArgs e)
    {
        if (_captureState is not null)
        {
            _captureState.Changed -= CaptureState_Changed;
            _captureState.Changed += CaptureState_Changed;
        }
        _timer.Start();
        await RefreshAsync();
    }

    private void Panel_Unloaded(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        if (_captureState is not null) _captureState.Changed -= CaptureState_Changed;
    }

    private void CaptureState_Changed(object? sender, EventArgs e) => _ = RefreshAsync();

    private async Task RefreshAsync()
    {
        if (_refreshing || _api is null || _captureState is null) return;
        _refreshing = true;
        var sessionId = _captureState.SessionId;
        var projectId = _captureState.ProjectId;
        try
        {
            if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(sessionId) ||
                !string.Equals(_captureState.SourceType, "game", StringComparison.OrdinalIgnoreCase))
            {
                _events.Clear();
                EmptyState.Text = "Inicie a Captura Real para acompanhar os diálogos pendentes.";
                return;
            }

            var pending = await _api.GetRuntimePendingAsync(sessionId);
            if (!string.Equals(_captureState.SessionId, sessionId, StringComparison.Ordinal) ||
                !string.Equals(_captureState.ProjectId, projectId, StringComparison.Ordinal)) return;
            SyncEvents(pending.Events);
            EmptyState.Text = "Nenhuma fala pendente. Os novos diálogos aparecerão aqui.";
        }
        catch
        {
            if (!string.Equals(_captureState.SessionId, sessionId, StringComparison.Ordinal)) return;
            EmptyState.Text = "Eventos temporariamente indisponíveis. As ocorrências já salvas permanecem no projeto.";
        }
        finally
        {
            _refreshing = false;
            RefreshEmptyState();
        }
    }

    private void SyncEvents(IReadOnlyList<RuntimePendingEvent> incoming)
    {
        for (var index = 0; index < incoming.Count; index++)
        {
            var item = incoming[index];
            if (index < _events.Count && _events[index].EventId == item.EventId)
            {
                if (_events[index].Sequence != item.Sequence || _events[index].StartTime != item.StartTime ||
                    !string.Equals(_events[index].Text, item.Text, StringComparison.Ordinal) ||
                    !string.Equals(_events[index].Character, item.Character, StringComparison.Ordinal))
                    _events[index] = item;
                continue;
            }

            var oldIndex = -1;
            for (var candidate = index + 1; candidate < _events.Count; candidate++)
                if (_events[candidate].EventId == item.EventId) { oldIndex = candidate; break; }
            if (oldIndex >= 0)
            {
                var existing = _events[oldIndex];
                _events.RemoveAt(oldIndex);
                _events.Insert(index, existing);
                _events[index] = item;
            }
            else
            {
                _events.Insert(index, item);
            }
        }
        while (_events.Count > incoming.Count) _events.RemoveAt(_events.Count - 1);
    }

    private static void OnItemsSourceChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        if (dependencyObject is not RuntimeEventListPanel panel) return;
        if (e.OldValue is INotifyCollectionChanged oldCollection)
            oldCollection.CollectionChanged -= panel.ItemsSource_CollectionChanged;
        if (e.NewValue is INotifyCollectionChanged newCollection)
            newCollection.CollectionChanged += panel.ItemsSource_CollectionChanged;
        panel.RefreshEmptyState();
    }

    private void ItemsSource_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (Dispatcher.CheckAccess()) RefreshEmptyState();
        else _ = Dispatcher.InvokeAsync(RefreshEmptyState);
    }

    private void RefreshEmptyState()
    {
        if (EmptyState is not null)
            EmptyState.Visibility = ItemsSource?.Cast<object>().Any() == true ? Visibility.Collapsed : Visibility.Visible;
    }

    private void EventList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SelectionChanged?.Invoke(this, e);
    }
}
