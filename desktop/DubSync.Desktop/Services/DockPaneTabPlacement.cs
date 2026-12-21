using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AvalonDock;
using AvalonDock.Controls;

namespace DubSync.Desktop.Services;

/// <summary>
/// Keeps the tabs for grouped tool windows above their content, regardless of
/// which side of the workspace the pane is docked to.
/// </summary>
internal static class DockPaneTabPlacement
{
    private const string PaneHoverBorderName = "CapturePaneHoverBorder";
    private static readonly ConditionalWeakTable<DockingManager, DockVisualState> VisualStates = new();

    public static void PlaceTabsAbove(DockingManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);

        var visualState = VisualStates.GetValue(manager, static _ => new DockVisualState());
        RegisterVisualRefresh(manager, visualState);

        var themedStyle = manager.AnchorablePaneControlStyle
            ?? manager.TryFindResource("AnchorablePaneControlStyle") as Style;
        var tabsAboveTemplate = manager.TryFindResource("AnchorablePaneTabsAboveTemplate") as ControlTemplate;

        if (themedStyle is null || tabsAboveTemplate is null)
        {
            manager.Loaded -= Manager_Loaded;
            manager.Loaded += Manager_Loaded;
            return;
        }

        if (HasTopTabStripSetter(themedStyle) && HasTabsAboveTemplate(themedStyle, tabsAboveTemplate))
        {
            manager.AnchorablePaneControlStyle = themedStyle;
            ApplyResizeStyles(manager, visualState);
            QueueVisualRefresh(manager, visualState);
            return;
        }

        var topTabsStyle = new Style(typeof(LayoutAnchorablePaneControl), themedStyle);
        topTabsStyle.Setters.Add(new Setter(TabControl.TabStripPlacementProperty, Dock.Top));
        topTabsStyle.Setters.Add(new Setter(Control.TemplateProperty, tabsAboveTemplate));
        manager.AnchorablePaneControlStyle = topTabsStyle;
        ApplyResizeStyles(manager, visualState);
        QueueVisualRefresh(manager, visualState);
    }

    private static void RegisterVisualRefresh(DockingManager manager, DockVisualState state)
    {
        if (state.LifecycleRegistered) return;
        state.LifecycleRegistered = true;

        manager.Loaded += (_, _) =>
        {
            PlaceTabsAbove(manager);
            QueueVisualRefresh(manager, state);
        };
        manager.LayoutChanged += (_, _) => QueueVisualRefresh(manager, state);
    }

    private static void ApplyResizeStyles(DockingManager manager, DockVisualState state)
    {
        if (state.ResizeStylesApplied) return;
        var horizontalTemplate = manager.TryFindResource("CaptureHorizontalDockResizeTemplate") as ControlTemplate;
        var verticalTemplate = manager.TryFindResource("CaptureVerticalDockResizeTemplate") as ControlTemplate;
        if (horizontalTemplate is null || verticalTemplate is null) return;

        manager.GridSplitterHeight = 16;
        manager.GridSplitterWidth = 16;
        manager.GridSplitterHorizontalStyle = CreateResizeStyle(
            manager.GridSplitterHorizontalStyle, horizontalTemplate, Cursors.SizeNS,
            "Arraste para ajustar a altura dos cards");
        manager.GridSplitterVerticalStyle = CreateResizeStyle(
            manager.GridSplitterVerticalStyle, verticalTemplate, Cursors.SizeWE,
            "Arraste para ajustar a largura dos cards");
        state.ResizeStylesApplied = true;
    }

    private static Style CreateResizeStyle(Style? baseStyle, ControlTemplate template, Cursor cursor, string tooltip)
    {
        var style = new Style(typeof(LayoutGridResizerControl), baseStyle);
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        style.Setters.Add(new Setter(FrameworkElement.CursorProperty, cursor));
        style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, tooltip));
        style.Setters.Add(new Setter(ToolTipService.InitialShowDelayProperty, 450));
        style.Setters.Add(new Setter(ToolTipService.ShowDurationProperty, 12000));
        return style;
    }

    private static void QueueVisualRefresh(DockingManager manager, DockVisualState state)
    {
        if (state.RefreshQueued || !manager.Dispatcher.CheckAccess() || !manager.IsLoaded) return;
        state.RefreshQueued = true;
        manager.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            state.RefreshQueued = false;
            if (manager.IsLoaded) AttachVisualHandlers(manager, state);
        }));
    }

    private static void AttachVisualHandlers(DockingManager manager, DockVisualState state)
    {
        foreach (var pane in FindVisualChildren<LayoutAnchorablePaneControl>(manager))
        {
            if (!state.Panes.Add(pane)) continue;
            pane.MouseEnter += (_, _) => UpdatePaneOutline(pane, state);
            pane.MouseLeave += (_, _) => UpdatePaneOutline(pane, state);
            pane.ApplyTemplate();
            UpdatePaneOutline(pane, state);
        }

        foreach (var resizer in FindVisualChildren<LayoutGridResizerControl>(manager))
        {
            if (!state.Resizers.Add(resizer)) continue;
            resizer.MouseEnter += (_, _) => ActivateResizeHandle(manager, state, resizer);
            resizer.MouseLeave += (_, _) => ClearResizeHandle(state, resizer);
            resizer.DragStarted += (_, _) => ActivateResizeHandle(manager, state, resizer);
            resizer.DragCompleted += (_, _) => ClearResizeHandle(state, resizer);
            resizer.ToolTip ??= resizer.ActualWidth >= resizer.ActualHeight
                ? "Arraste para ajustar a altura dos cards"
                : "Arraste para ajustar a largura dos cards";
        }
    }

    private static void ActivateResizeHandle(DockingManager manager, DockVisualState state, LayoutGridResizerControl resizer)
    {
        state.ActiveResizer = resizer;
        state.ResizeAdjacentPanes.Clear();
        foreach (var pane in FindAdjacentPanes(manager, state.Panes, resizer))
            state.ResizeAdjacentPanes.Add(pane);
        UpdateAllPaneOutlines(state);
    }

    private static void ClearResizeHandle(DockVisualState state, LayoutGridResizerControl resizer)
    {
        if (!ReferenceEquals(state.ActiveResizer, resizer) || resizer.IsDragging) return;
        state.ActiveResizer = null;
        state.ResizeAdjacentPanes.Clear();
        UpdateAllPaneOutlines(state);
    }

    private static IEnumerable<LayoutAnchorablePaneControl> FindAdjacentPanes(
        DockingManager manager, IEnumerable<LayoutAnchorablePaneControl> panes, LayoutGridResizerControl resizer)
    {
        if (!TryGetBounds(resizer, manager, out var splitterBounds)) yield break;
        var isHorizontalDivider = splitterBounds.Width >= splitterBounds.Height;
        LayoutAnchorablePaneControl? before = null;
        LayoutAnchorablePaneControl? after = null;
        var beforeGap = double.PositiveInfinity;
        var afterGap = double.PositiveInfinity;
        var splitterCenterX = splitterBounds.Left + splitterBounds.Width / 2;
        var splitterCenterY = splitterBounds.Top + splitterBounds.Height / 2;

        foreach (var pane in panes)
        {
            if (!pane.IsVisible || !TryGetBounds(pane, manager, out var paneBounds)) continue;
            if (isHorizontalDivider)
            {
                var overlap = Math.Min(paneBounds.Right, splitterBounds.Right) - Math.Max(paneBounds.Left, splitterBounds.Left);
                if (overlap < Math.Min(paneBounds.Width, splitterBounds.Width) * 0.4) continue;
                if (paneBounds.Bottom <= splitterCenterY)
                {
                    var gap = splitterCenterY - paneBounds.Bottom;
                    if (gap < beforeGap) { before = pane; beforeGap = gap; }
                }
                else if (paneBounds.Top >= splitterCenterY)
                {
                    var gap = paneBounds.Top - splitterCenterY;
                    if (gap < afterGap) { after = pane; afterGap = gap; }
                }
            }
            else
            {
                var overlap = Math.Min(paneBounds.Bottom, splitterBounds.Bottom) - Math.Max(paneBounds.Top, splitterBounds.Top);
                if (overlap < Math.Min(paneBounds.Height, splitterBounds.Height) * 0.4) continue;
                if (paneBounds.Right <= splitterCenterX)
                {
                    var gap = splitterCenterX - paneBounds.Right;
                    if (gap < beforeGap) { before = pane; beforeGap = gap; }
                }
                else if (paneBounds.Left >= splitterCenterX)
                {
                    var gap = paneBounds.Left - splitterCenterX;
                    if (gap < afterGap) { after = pane; afterGap = gap; }
                }
            }
        }

        if (before is not null) yield return before;
        if (after is not null && !ReferenceEquals(after, before)) yield return after;
    }

    private static bool TryGetBounds(FrameworkElement element, Visual relativeTo, out Rect bounds)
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

    private static void UpdateAllPaneOutlines(DockVisualState state)
    {
        foreach (var pane in state.Panes) UpdatePaneOutline(pane, state);
    }

    private static void UpdatePaneOutline(LayoutAnchorablePaneControl pane, DockVisualState state)
    {
        if (!pane.IsLoaded) return;
        pane.ApplyTemplate();
        if (pane.Template.FindName(PaneHoverBorderName, pane) is not Border outline) return;

        var isHighlighted = pane.IsMouseOver || state.ResizeAdjacentPanes.Contains(pane);
        outline.BorderBrush = isHighlighted
            ? new SolidColorBrush(Color.FromRgb(235, 246, 255))
            : new SolidColorBrush(Color.FromRgb(38, 58, 82));
        // Keep the border thickness fixed so hover never changes card dimensions.
        outline.BorderThickness = new Thickness(1);
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var parent = pending.Pop();
            var childCount = VisualTreeHelper.GetChildrenCount(parent);
            for (var index = 0; index < childCount; index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is T match) yield return match;
                pending.Push(child);
            }
        }
    }

    private sealed class DockVisualState
    {
        public bool LifecycleRegistered { get; set; }
        public bool ResizeStylesApplied { get; set; }
        public bool RefreshQueued { get; set; }
        public LayoutGridResizerControl? ActiveResizer { get; set; }
        public HashSet<LayoutAnchorablePaneControl> Panes { get; } = [];
        public HashSet<LayoutGridResizerControl> Resizers { get; } = [];
        public HashSet<LayoutAnchorablePaneControl> ResizeAdjacentPanes { get; } = [];
    }

    private static bool HasTopTabStripSetter(Style style)
    {
        for (var current = style; current is not null; current = current.BasedOn)
        {
            foreach (var setter in current.Setters.OfType<Setter>())
            {
                if (setter.Property == TabControl.TabStripPlacementProperty && setter.Value is Dock.Top)
                    return true;
            }
        }

        return false;
    }

    private static bool HasTabsAboveTemplate(Style style, ControlTemplate template)
    {
        for (var current = style; current is not null; current = current.BasedOn)
        {
            foreach (var setter in current.Setters.OfType<Setter>())
            {
                if (setter.Property == Control.TemplateProperty && ReferenceEquals(setter.Value, template))
                    return true;
            }
        }

        return false;
    }

    private static void Manager_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not DockingManager manager) return;
        manager.Loaded -= Manager_Loaded;
        PlaceTabsAbove(manager);
    }
}
