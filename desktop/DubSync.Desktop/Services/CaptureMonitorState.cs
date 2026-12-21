namespace DubSync.Desktop.Services;

/// <summary>
/// Small in-process context shared by the Capture document and its dockable monitor.
/// It carries selection only; capture sessions remain owned by the existing service.
/// </summary>
public sealed class CaptureMonitorState
{
    public string? ProjectId { get; private set; }
    public string ProjectName { get; private set; } = "Nenhum projeto";
    public string? SessionId { get; private set; }
    public string SourceType { get; private set; } = "";

    public event EventHandler? Changed;

    public void SetProject(string? projectId, string? projectName)
    {
        if (string.Equals(ProjectId, projectId, StringComparison.Ordinal) &&
            string.Equals(ProjectName, projectName ?? "Nenhum projeto", StringComparison.Ordinal)) return;
        ProjectId = projectId;
        ProjectName = string.IsNullOrWhiteSpace(projectName) ? "Nenhum projeto" : projectName;
        SessionId = null;
        SourceType = "";
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetSession(string? sessionId, string? sourceType)
    {
        if (string.Equals(SessionId, sessionId, StringComparison.Ordinal) &&
            string.Equals(SourceType, sourceType ?? "", StringComparison.OrdinalIgnoreCase)) return;
        SessionId = sessionId;
        SourceType = sourceType ?? "";
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
