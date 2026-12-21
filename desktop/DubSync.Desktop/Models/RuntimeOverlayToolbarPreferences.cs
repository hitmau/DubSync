namespace DubSync.Desktop.Models;

public sealed class RuntimeOverlayToolbarPreferences
{
    public bool ShowButtonLabels { get; set; }
    public bool CompactShowButtonLabels { get; set; }
    public int OpacityPercent { get; set; } = 94;

    public RuntimeOverlayToolbarPreferences Normalized() => new()
    {
        ShowButtonLabels = ShowButtonLabels,
        CompactShowButtonLabels = CompactShowButtonLabels,
        OpacityPercent = Math.Clamp(OpacityPercent, 35, 100)
    };
}
