using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace DubSync.Desktop.Services;

/// <summary>Applies the shared semantic typography profile to native WPF text.</summary>
public static class FontScalingService
{
    private sealed record FontBaseline(double Size, string Role);

    private static readonly ConditionalWeakTable<DependencyObject, FontBaseline> Baselines = new();
    private static Dictionary<string, double> _currentSizes = FontSizeProfile.CreateDefault();

    static FontScalingService()
    {
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((_, e) =>
            {
                if (e.OriginalSource is DependencyObject element) ApplyLoadedElement(element);
            }), true);
    }

    public static void Apply(DependencyObject root, IReadOnlyDictionary<string, double> sizes)
    {
        _currentSizes = FontSizeProfile.Normalize(sizes);
        var elements = Enumerate(root).ToArray();
        var profile = elements.Select(element => (Element: element, Baseline: GetBaseline(element))).ToArray();
        foreach (var (element, baseline) in profile)
            element.SetCurrentValue(TextElement.FontSizeProperty, _currentSizes[baseline.Role]);
    }

    public static void ApplyLoadedElement(DependencyObject element)
    {
        var baseline = GetBaseline(element);
        element.SetCurrentValue(TextElement.FontSizeProperty, _currentSizes[baseline.Role]);
    }

    private static FontBaseline GetBaseline(DependencyObject element)
    {
        if (Baselines.TryGetValue(element, out var existing)) return existing;

        var size = (double)element.GetValue(TextElement.FontSizeProperty);
        size = double.IsFinite(size) && size > 0 ? size : 13.0;
        var inherited = DependencyPropertyHelper.GetValueSource(element, TextElement.FontSizeProperty).BaseValueSource == BaseValueSource.Inherited;
        var role = Classify(element, size, inherited);
        var baseline = new FontBaseline(size, role);
        Baselines.Add(element, baseline);
        return baseline;
    }

    private static string Classify(DependencyObject element, double size, bool inherited)
    {
        var name = element switch
        {
            FrameworkElement framework => $"{framework.Name} {framework.Uid} {framework.Tag}",
            FrameworkContentElement content => content.Name,
            _ => ""
        };
        var parents = Ancestors(element).ToArray();
        var descriptor = string.Join(" ", new[] { name }.Concat(parents.Select(parent => parent switch
        {
            FrameworkElement framework => $"{framework.Name} {framework.Uid} {framework.Tag}",
            FrameworkContentElement content => content.Name,
            _ => ""
        }))).ToLowerInvariant();
        var explicitRole = descriptor.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(part => part.StartsWith("font-role:", StringComparison.Ordinal))?.Replace("font-role:", "", StringComparison.Ordinal);
        if (FontSizeProfile.IsRole(explicitRole)) return explicitRole!;

        if (descriptor.Contains("icon", StringComparison.Ordinal) || descriptor.Contains("glyph", StringComparison.Ordinal)
            || descriptor.Contains("symbol", StringComparison.Ordinal)) return "icon";
        if (descriptor.Contains("timecode", StringComparison.Ordinal) || descriptor.Contains("timestamp", StringComparison.Ordinal)
            || descriptor.Contains("monospace", StringComparison.Ordinal) || descriptor.Contains("code", StringComparison.Ordinal)) return "monospace";
        if (descriptor.Contains("tooltip", StringComparison.Ordinal) || descriptor.Contains("description", StringComparison.Ordinal)
            || descriptor.Contains("help", StringComparison.Ordinal) || descriptor.Contains("hint", StringComparison.Ordinal)
            || descriptor.Contains("note", StringComparison.Ordinal) || descriptor.Contains("metadata", StringComparison.Ordinal)) return "description";

        if (element is ButtonBase or MenuItem or TabItem || parents.Any(parent => parent is ButtonBase or MenuItem or TabItem)) return "button";
        if (element is TextBoxBase or ComboBox or PasswordBox) return "field";
        if (element is DataGridCell or DataGridColumnHeader or DataGridRow
            || element is ListBoxItem or ListViewItem or TreeViewItem) return "data";
        if (element is Selector) return "data";
        if (element is Control fontControl && fontControl.FontFamily.Source.Contains("Mono", StringComparison.OrdinalIgnoreCase)) return "monospace";

        var weight = element switch
        {
            Control styledControl => styledControl.FontWeight,
            TextBlock styledTextBlock => styledTextBlock.FontWeight,
            _ => FontWeights.Normal
        };
        if (descriptor.Contains("title", StringComparison.Ordinal) || descriptor.Contains("heading", StringComparison.Ordinal))
            return !inherited && size >= 22 ? "title" : "panel_title";
        if (!inherited && size >= 22) return "title";
        if (weight >= FontWeights.SemiBold && (!inherited && size >= 13 || inherited)) return "panel_title";
        if (weight >= FontWeights.SemiBold && !inherited && size >= 11) return "subtitle";
        if (element is TextBox or ComboBox or PasswordBox or Label) return "field";
        if (element is TextBlock textBlock && IsFieldLabel(textBlock)) return "field";
        if (descriptor.Contains("status", StringComparison.Ordinal) || descriptor.Contains("counter", StringComparison.Ordinal)
            || descriptor.Contains("time", StringComparison.Ordinal) || descriptor.Contains("fps", StringComparison.Ordinal)) return "metadata";
        if (!inherited && size <= 9.25) return "description";
        return "body";
    }

    private static bool IsFieldLabel(TextBlock textBlock)
    {
        if (GetParent(textBlock) is not Panel panel) return false;
        var index = panel.Children.IndexOf(textBlock);
        if (index < 0 || index + 1 >= panel.Children.Count) return false;
        return panel.Children[index + 1] is TextBoxBase or Selector or PasswordBox or CheckBox;
    }

    private static DependencyObject? GetParent(DependencyObject element)
    {
        if (element is FrameworkContentElement content && content.Parent is not null) return content.Parent;
        if (element is FrameworkElement framework && framework.Parent is not null) return framework.Parent;
        if (element is Visual or Visual3D)
        {
            try { return VisualTreeHelper.GetParent(element); }
            catch (InvalidOperationException) { }
        }
        return null;
    }

    private static IEnumerable<DependencyObject> Ancestors(DependencyObject element)
    {
        var seen = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        var current = GetParent(element);
        for (var depth = 0; current is not null && depth < 8 && seen.Add(current); depth++)
        {
            yield return current;
            current = GetParent(current);
        }
    }

    private static IEnumerable<DependencyObject> Enumerate(DependencyObject root)
    {
        var pending = new Stack<DependencyObject>();
        var seen = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!seen.Add(current)) continue;
            yield return current;

            if (current is Visual or Visual3D)
            {
                var count = VisualTreeHelper.GetChildrenCount(current);
                for (var index = count - 1; index >= 0; index--)
                    pending.Push(VisualTreeHelper.GetChild(current, index));
            }

            if (current is FrameworkElement or FrameworkContentElement)
            {
                foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>())
                    pending.Push(child);
            }
        }
    }
}
