namespace DubSync.Desktop.Models;

public sealed class RuntimeSpeechDisplayPreferences
{
    public int OpacityPercent { get; set; } = 92;
    public int DurationSeconds { get; set; } = 5;
    public string AutoConfirmMode { get; set; } = "manual";

    public RuntimeSpeechDisplayPreferences Normalized() => new()
    {
        OpacityPercent = Math.Clamp(OpacityPercent, 35, 100),
        DurationSeconds = Math.Clamp(DurationSeconds, 1, 30),
        AutoConfirmMode = AutoConfirmMode is "timeout" or "next" ? AutoConfirmMode : "manual"
    };
}
