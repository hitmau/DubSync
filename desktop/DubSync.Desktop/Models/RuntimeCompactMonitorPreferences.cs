namespace DubSync.Desktop.Models;

public sealed class RuntimeCompactMonitorPreferences
{
    public int OpacityPercent { get; set; } = 92;

    public RuntimeCompactMonitorPreferences Normalized() => new()
    {
        OpacityPercent = Math.Clamp(OpacityPercent, 35, 100)
    };
}
