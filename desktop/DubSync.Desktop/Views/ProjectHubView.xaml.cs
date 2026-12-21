using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DubSync.Desktop.Models;

namespace DubSync.Desktop.Views;

public partial class ProjectHubView : UserControl
{
    private readonly ObservableCollection<ProjectSummary> _visibleProjects = [];
    private ObservableCollection<ProjectSummary>? _projects;
    private string _selectedStatus = "all";
    private string _sortMode = "recent";

    public event EventHandler? RefreshRequested;
    public event EventHandler<ProjectSummary>? OpenProjectRequested;
    public event EventHandler? NewProjectRequested;
    public event EventHandler<ProjectMenuActionEventArgs>? ProjectMenuActionRequested;

    private UniformGrid? _cardGrid;
    private string _barMode = ProjectCardBarModes.Current;
    // Mode to restore when the "Mostrar barras" button turns the bars back on.
    private string _lastVisibleBarMode = ProjectCardBarModes.Current;
    private bool _loadingBarMode;

    public ProjectHubView()
    {
        InitializeComponent();
        ProjectCards.ItemsSource = _visibleProjects;
        _loadingBarMode = true;
        foreach (var (key, label) in ProjectCardBarModes.Options)
            BarModeBox.Items.Add(new ComboBoxItem { Content = label, Tag = key });
        _loadingBarMode = false;
        DataContextChanged += Root_DataContextChanged;
        PreviewKeyDown += Root_PreviewKeyDown;
    }

    private void Root_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SearchBox.IsKeyboardFocusWithin && SearchBox.Text.Length > 0)
        {
            SearchBox.Clear();
            e.Handled = true;
        }
    }

    private void CardGrid_Loaded(object sender, RoutedEventArgs e)
    {
        _cardGrid = sender as UniformGrid;
        UpdateProjectPanel();
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateProjectPanel();

    private void Root_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_projects is not null)
            _projects.CollectionChanged -= Projects_CollectionChanged;

        var window = e.NewValue as MainWindow;
        _projects = window?.Projects;
        if (_projects is not null)
            _projects.CollectionChanged += Projects_CollectionChanged;
        if (window is not null)
            ApplyBarMode(window.ProjectCardBarMode, persist: false);

        RefreshFilteredProjects();
        UpdateProjectPanel();
    }

    private void Projects_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => Dispatcher.InvokeAsync(() =>
        {
            RefreshFilteredProjects();
            UpdateProjectPanel();
        });

    private const double MinCardWidth = 330;
    private const int MaxColumns = 4;

    private void UpdateProjectPanel()
    {
        // Responsive grid: as many columns as fit with a comfortable minimum card width.
        // The column count depends only on the width, so cards keep the same size when a
        // filter leaves just one or two results.
        var available = Math.Max(0, (PageRoot?.ActualWidth ?? ActualWidth) + 14);
        var columns = (int)Math.Clamp(Math.Floor(available / MinCardWidth), 1, MaxColumns);
        if (_cardGrid is not null && _cardGrid.Columns != columns)
            _cardGrid.Columns = columns;

        // The decorative artwork is the first thing to go on narrow windows.
        if (HeroArt is not null)
            HeroArt.Visibility = ActualWidth < 900 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshFilteredProjects()
    {
        if (_visibleProjects is null)
            return;

        var allProjects = _projects?.ToList() ?? [];
        var query = SearchBox?.Text?.Trim() ?? "";
        if (SearchPlaceholder is not null)
            SearchPlaceholder.Visibility = string.IsNullOrWhiteSpace(query) ? Visibility.Visible : Visibility.Collapsed;
        IEnumerable<ProjectSummary> filtered = allProjects;

        if (!string.IsNullOrWhiteSpace(query))
        {
            filtered = filtered.Where(project =>
                project.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || project.GameTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || project.Slug.Contains(query, StringComparison.CurrentCultureIgnoreCase));
        }

        if (_selectedStatus != "all")
            filtered = filtered.Where(project => string.Equals(project.Status, _selectedStatus, StringComparison.OrdinalIgnoreCase));

        filtered = _sortMode == "name"
            ? filtered.OrderBy(project => project.Name, StringComparer.CurrentCultureIgnoreCase)
            : filtered.OrderByDescending(GetActivitySortKey);

        _visibleProjects.Clear();
        foreach (var project in filtered)
        {
            project.BarMode = _barMode;
            _visibleProjects.Add(project);
        }

        if (ProjectTotalText is not null)
            ProjectTotalText.Text = allProjects.Count.ToString(CultureInfo.CurrentCulture);

        if (NoMatchesText is not null)
            NoMatchesText.Visibility = allProjects.Count > 0 && _visibleProjects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        UpdateProjectPanel();
    }

    private static long GetActivitySortKey(ProjectSummary project)
    {
        var activity = project.Summary.LastActivity ?? project.LastOpenedAt;
        return DateTimeOffset.TryParse(activity, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
            ? parsed.UtcTicks
            : 0;
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e) => RefreshFilteredProjects();

    private void Sort_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SortBox?.SelectedItem is ComboBoxItem item && item.Tag is string mode)
            _sortMode = mode;
        RefreshFilteredProjects();
    }

    private void FilterTab_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string status })
            return;

        _selectedStatus = status;
        if (IsLoaded)
            RefreshFilteredProjects();
    }

    private void Card_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && (sender as FrameworkElement)?.Tag is ProjectSummary project)
        {
            e.Handled = true;
            OpenProjectRequested?.Invoke(this, project);
        }
    }

    private void ApplyBarMode(string? mode, bool persist)
    {
        var valid = ProjectCardBarModes.Options.Any(option => option.Key == mode) ? mode! : ProjectCardBarModes.Current;
        _barMode = valid;
        if (valid != ProjectCardBarModes.None)
            _lastVisibleBarMode = valid;
        foreach (var project in _visibleProjects)
        {
            project.BarsExpanded = false;
            project.BarMode = valid;
        }

        _loadingBarMode = true;
        BarModeBox.SelectedItem = BarModeBox.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == valid);
        _loadingBarMode = false;
        BarsToggleButton.Content = valid == ProjectCardBarModes.None ? "Mostrar barras" : "Ocultar barras";

        if (persist && DataContext is MainWindow window)
            window.ProjectCardBarMode = valid;
    }

    private void BarMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingBarMode || BarModeBox.SelectedItem is not ComboBoxItem { Tag: string mode })
            return;
        ApplyBarMode(mode, persist: true);
    }

    private void BarsToggle_Click(object sender, RoutedEventArgs e) =>
        ApplyBarMode(_barMode == ProjectCardBarModes.None ? _lastVisibleBarMode : ProjectCardBarModes.None, persist: true);

    private void ToggleBars_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ProjectSummary project })
            project.BarsExpanded = !project.BarsExpanded;
        e.Handled = true;
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke(this, EventArgs.Empty);
    private void NewProject_Click(object sender, RoutedEventArgs e) => NewProjectRequested?.Invoke(this, EventArgs.Empty);

    private void ProjectMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not ProjectSummary project)
            return;

        var menu = new ContextMenu
        {
            Style = (Style)FindResource("ProjectContextMenuStyle")
        };
        if (FindResource("ProjectMenuItemStyle") is Style menuItemStyle)
            menu.ItemContainerStyle = menuItemStyle;
        AddMenuItem(menu, project, "Abrir projeto", "open");
        AddMenuItem(menu, project, "Editar informações", "edit");
        AddMenuItem(menu, project, "Duplicar configuração", "duplicate");

        if (string.Equals(project.Status, "archived", StringComparison.OrdinalIgnoreCase))
        {
            AddMenuItem(menu, project, "Restaurar projeto", "restore").Margin = new Thickness(0, 6, 0, 0);
        }
        else
        {
            AddMenuItem(menu, project,
                string.Equals(project.Status, "paused", StringComparison.OrdinalIgnoreCase) ? "Retomar projeto" : "Pausar projeto",
                string.Equals(project.Status, "paused", StringComparison.OrdinalIgnoreCase) ? "activate" : "pause")
                .Margin = new Thickness(0, 6, 0, 0);
            AddMenuItem(menu, project,
                string.Equals(project.Status, "completed", StringComparison.OrdinalIgnoreCase) ? "Reabrir projeto" : "Marcar concluído",
                string.Equals(project.Status, "completed", StringComparison.OrdinalIgnoreCase) ? "activate" : "complete");
            var archiveItem = AddMenuItem(menu, project, "Arquivar projeto", "archive");
            archiveItem.Foreground = new SolidColorBrush(Color.FromRgb(239, 139, 147));
        }
        button.ContextMenu = menu;
        menu.PlacementTarget = button;
        menu.IsOpen = true;
    }

    private MenuItem AddMenuItem(ContextMenu menu, ProjectSummary project, string label, string action)
    {
        var item = new MenuItem
        {
            Header = label,
            Tag = new ProjectMenuActionEventArgs(project, action)
        };
        item.Click += MenuAction_Click;
        menu.Items.Add(item);
        return item;
    }

    private void MenuAction_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ProjectMenuActionEventArgs action)
            ProjectMenuActionRequested?.Invoke(this, action);
    }

    private void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ProjectSummary project)
            OpenProjectRequested?.Invoke(this, project);
    }
}

public sealed class ProjectMenuActionEventArgs(ProjectSummary project, string action) : EventArgs
{
    public ProjectSummary Project { get; } = project;
    public string Action { get; } = action;
}
