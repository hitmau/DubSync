using System.Net.Http;
using System.Net.Http.Headers;
using System.IO;
using System.Net.Http.Json;
using DubSync.Desktop.Models;

namespace DubSync.Desktop.Services;

public sealed class DubSyncApiClient : IDisposable
{
    private const string ProjectHeader = "X-DubSync-Project";
    private readonly HttpClient _http;
    // For long jobs such as building a runtime package (audio conversion).
    private readonly HttpClient _longHttp;
    // Read by every outgoing request; replaced atomically when the project changes.
    private volatile string? _projectId;

    public int Port { get; }
    public Uri BaseAddress { get; }
    public string Endpoint => BaseAddress.ToString().TrimEnd('/');

    public DubSyncApiClient(int port)
    {
        Port = port;
        BaseAddress = new Uri($"http://127.0.0.1:{port}/", UriKind.Absolute);
        _http = CreateScopedClient(TimeSpan.FromSeconds(5));
        _longHttp = CreateScopedClient(TimeSpan.FromMinutes(30));
    }

    // HttpClient.DefaultRequestHeaders is not safe to mutate while timers and
    // views still have requests in flight. The project header is attached per
    // request instead, so switching projects never races with polling.
    public void SetProjectScope(string? projectId) =>
        _projectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId;

    private HttpClient CreateScopedClient(TimeSpan timeout) =>
        new(new ProjectScopeHandler(() => _projectId) { InnerHandler = new HttpClientHandler() })
        {
            BaseAddress = BaseAddress,
            Timeout = timeout
        };

    private sealed class ProjectScopeHandler(Func<string?> projectId) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var current = projectId();
            if (!string.IsNullOrWhiteSpace(current) && !request.Headers.Contains(ProjectHeader))
                request.Headers.TryAddWithoutValidation(ProjectHeader, current);
            return base.SendAsync(request, cancellationToken);
        }
    }

    public async Task<ApiHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        return await _http.GetFromJsonAsync<ApiHealth>("api/health", cancellationToken)
            ?? throw new InvalidOperationException("O serviço DubSync não retornou o estado de saúde.");
    }

    public async Task<IReadOnlyList<ProjectSummary>> GetProjectsAsync(CancellationToken cancellationToken = default)
    {
        var response = await _http.GetFromJsonAsync<ProjectListResponse>(
            "api/projects?status=all&sort=activity", cancellationToken)
            ?? throw new InvalidOperationException("O serviço DubSync não retornou a lista de projetos.");

        foreach (var project in response.Projects)
        {
            if (!string.IsNullOrWhiteSpace(project.CoverPath))
                project.CoverUrl = new Uri(BaseAddress,
                    $"api/projects/{Uri.EscapeDataString(project.ProjectId)}/cover").AbsoluteUri;
        }
        return response.Projects;
    }

    public async Task<ProjectSummary> OpenProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/projects/{Uri.EscapeDataString(projectId)}/open", new { }, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var opened = await response.Content.ReadFromJsonAsync<ProjectOpenResponse>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não confirmou a abertura do projeto.");
        if (!string.IsNullOrWhiteSpace(opened.Project.CoverPath))
            opened.Project.CoverUrl = new Uri(BaseAddress,
                $"api/projects/{Uri.EscapeDataString(opened.Project.ProjectId)}/cover").AbsoluteUri;
        return opened.Project;
    }

    public async Task<ProjectVideoProgressResponse> GetProjectVideoProgressAsync(string projectId,
        CancellationToken cancellationToken = default) =>
        await _http.GetFromJsonAsync<ProjectVideoProgressResponse>(
            $"api/projects/{Uri.EscapeDataString(projectId)}/videos", cancellationToken)
        ?? throw new InvalidOperationException("O DubSync não retornou o progresso dos vídeos do projeto.");

    public async Task<ProjectVideoCreateResponse> AddProjectVideoAsync(string projectId, string sourceType,
        string sourceUri, double blockDurationSeconds, string language,
        string cookiesFromBrowser = "none",
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/projects/{Uri.EscapeDataString(projectId)}/videos",
            new { source_type = sourceType, source_uri = sourceUri,
                  block_duration_seconds = blockDurationSeconds, language,
                  cookies_from_browser = cookiesFromBrowser }, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<ProjectVideoCreateResponse>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não confirmou a parte adicionada ao projeto.");
    }

    public async Task<System.Text.Json.JsonElement> DeleteProjectVideoAsync(string projectId, string projectVideoId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(
            $"api/projects/{Uri.EscapeDataString(projectId)}/videos/{Uri.EscapeDataString(projectVideoId)}",
            cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(
            cancellationToken: cancellationToken);
    }

    public async Task<ProjectSummary> CreateProjectAsync(ProjectCreateRequest project, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync("api/projects", project, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var created = await response.Content.ReadFromJsonAsync<ProjectSummary>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não retornou o projeto criado.");
        return AttachCoverUrl(created);
    }

    public async Task<ProjectSummary> UpdateProjectAsync(string projectId, ProjectUpdateRequest changes,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PatchAsJsonAsync(
            $"api/projects/{Uri.EscapeDataString(projectId)}", changes, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var updated = await response.Content.ReadFromJsonAsync<ProjectSummary>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não retornou as informações atualizadas do projeto.");
        return AttachCoverUrl(updated);
    }

    public Task<ProjectSummary> SetProjectStatusAsync(string projectId, string status,
        CancellationToken cancellationToken = default) =>
        ChangeProjectAsync($"api/projects/{Uri.EscapeDataString(projectId)}/status", new { status }, cancellationToken);

    public Task<ProjectSummary> ArchiveProjectAsync(string projectId, CancellationToken cancellationToken = default) =>
        ChangeProjectAsync($"api/projects/{Uri.EscapeDataString(projectId)}/archive", new { }, cancellationToken);

    public Task<ProjectSummary> RestoreProjectAsync(string projectId, CancellationToken cancellationToken = default) =>
        ChangeProjectAsync($"api/projects/{Uri.EscapeDataString(projectId)}/restore", new { }, cancellationToken);

    private async Task<ProjectSummary> ChangeProjectAsync(string route, object body, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync(route, body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var changed = await response.Content.ReadFromJsonAsync<ProjectSummary>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não confirmou a alteração do projeto.");
        return AttachCoverUrl(changed);
    }

    private ProjectSummary AttachCoverUrl(ProjectSummary project)
    {
        if (!string.IsNullOrWhiteSpace(project.CoverPath))
            project.CoverUrl = new Uri(BaseAddress,
                $"api/projects/{Uri.EscapeDataString(project.ProjectId)}/cover").AbsoluteUri;
        return project;
    }

    public async Task<IReadOnlyList<CaptureSession>> GetSessionsAsync(string projectId, CancellationToken cancellationToken = default)
    {
        var sessions = await _http.GetFromJsonAsync<CaptureSessionListResponse>(
            $"api/sessions?project_id={Uri.EscapeDataString(projectId)}", cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não retornou as sessões do projeto.");
        return sessions.Sessions;
    }

    public async Task<CaptureVideoPlan> GetCaptureVideoPlanAsync(string sessionId, CancellationToken cancellationToken = default) =>
        await _http.GetFromJsonAsync<CaptureVideoPlan>(
            $"api/sessions/{Uri.EscapeDataString(sessionId)}/video-plan", cancellationToken)
        ?? throw new InvalidOperationException("O DubSync não retornou o plano de blocos do vídeo.");

    public async Task<IReadOnlyList<CaptureTimelineMarker>> GetCaptureMarkersAsync(string sessionId,
        CancellationToken cancellationToken = default) =>
        (await _http.GetFromJsonAsync<CaptureTimelineMarkerList>(
            $"api/sessions/{Uri.EscapeDataString(sessionId)}/markers", cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não retornou os marcadores da sessão.")).Markers;

    public async Task DeleteCaptureMarkerAsync(string markerId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync($"api/markers/{Uri.EscapeDataString(markerId)}", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<System.Text.Json.JsonElement> ClearCancelledCaptureEventsAsync(string sessionId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(
            $"api/sessions/{Uri.EscapeDataString(sessionId)}/events", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlyList<ReviewEvent>> GetEventsAsync(string? sessionId = null, string? status = null,
        CancellationToken cancellationToken = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(sessionId)) query.Add($"session_id={Uri.EscapeDataString(sessionId)}");
        if (!string.IsNullOrWhiteSpace(status) && status != "all") query.Add($"status={Uri.EscapeDataString(status)}");
        var route = "api/events" + (query.Count > 0 ? "?" + string.Join("&", query) : "");
        var result = await _http.GetFromJsonAsync<EventListResponse>(route, cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não retornou os diálogos para revisão.");
        return result.Events;
    }

    public async Task<EventFilterOptions> GetEventFilterOptionsAsync(string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        var route = "api/events/filter-options";
        if (!string.IsNullOrWhiteSpace(sessionId))
            route += $"?session_id={Uri.EscapeDataString(sessionId)}";
        return await _http.GetFromJsonAsync<EventFilterOptions>(route, cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não retornou as opções de personagem e emoção.");
    }

    public async Task<System.Text.Json.JsonElement> ReviewEventAsync(string eventId, string action, object? changes = null,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/events/{Uri.EscapeDataString(eventId)}/review/{Uri.EscapeDataString(action)}",
            changes ?? new { }, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cancellationToken);
    }

    public async Task<System.Text.Json.JsonElement> DeleteEventAsync(string eventId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync($"api/events/{Uri.EscapeDataString(eventId)}", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cancellationToken);
    }

    public async Task<byte[]> GetEventAssetAsync(string projectId, string sessionId, string assetPath,
        CancellationToken cancellationToken = default)
    {
        var encodedPath = string.Join("/", assetPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
        var route = $"assets/{Uri.EscapeDataString(sessionId)}/{encodedPath}?project_id={Uri.EscapeDataString(projectId)}";
        using var response = await _longHttp.GetAsync(route, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task<FilePreview> GetFilePreviewAsync(string path, double start, CancellationToken cancellationToken = default)
    {
        var route = $"api/file-preview?path={Uri.EscapeDataString(path)}&start={start.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        using var response = await _http.GetAsync(route, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<FilePreview>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não retornou a prévia do vídeo.");
    }

    public async Task<IReadOnlyList<CaptureRoiCharacterProfile>> GetRoiCharactersAsync(string roiId,
        CancellationToken cancellationToken = default)
    {
        var response = await _http.GetFromJsonAsync<RoiCharacterListResponse>(
            $"api/roi-characters?roi_id={Uri.EscapeDataString(roiId)}", cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não retornou os personagens vinculados à ROI.");
        return response.Characters;
    }

    public async Task<System.Text.Json.JsonElement> GetRoiCharacterUsageAsync(string characterId,
        CancellationToken cancellationToken = default)
    {
        return await GetJsonAsync(
            $"api/roi-characters/{Uri.EscapeDataString(characterId)}/usage", cancellationToken);
    }

    public async Task<IReadOnlyList<CaptureRoiCharacterProfile>> GetRoiCharacterColorsAsync(
        CancellationToken cancellationToken = default)
    {
        var response = await _http.GetFromJsonAsync<RoiCharacterListResponse>(
            "api/roi-characters/colors", cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não retornou as cores dos personagens.");
        return response.Characters;
    }

    public async Task SyncRoiCharactersFromEventsAsync(string roiId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsync(
            $"api/roi-characters/{Uri.EscapeDataString(roiId)}/sync-from-events", content: null, cancellationToken: cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<System.Text.Json.JsonElement> GetDubbingOverviewAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync("api/dubbing/overview", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cancellationToken);
    }

    public async Task<System.Text.Json.JsonElement> AssignDubbingCharacterVoiceAsync(
        string characterId, string? voiceProfileId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PutAsJsonAsync(
            $"api/dubbing/characters/{Uri.EscapeDataString(characterId)}/voice-profile",
            new { voice_profile_id = voiceProfileId }, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cancellationToken);
    }

    public async Task<System.Text.Json.JsonElement> VerifyDubbingCharacterIdentityAsync(
        string characterId, string name, string? displayName, string? notes = null,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PutAsJsonAsync(
            $"api/dubbing/characters/{Uri.EscapeDataString(characterId)}",
            new
            {
                name,
                display_name = string.IsNullOrWhiteSpace(displayName) ? name : displayName,
                aliases = Array.Empty<string>(),
                notes = notes ?? "",
                name_verified = true,
                active = true,
            }, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cancellationToken);
    }

    public async Task<byte[]> GetRoiCharacterPhotoAsync(string characterId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync($"api/roi-characters/{Uri.EscapeDataString(characterId)}/photo", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<CaptureRoiCharacterProfile>> SaveRoiCharactersAsync(string roiId,
        IEnumerable<CaptureRoiCharacterProfile> characters, CancellationToken cancellationToken = default)
    {
        var body = new
        {
            characters = characters.Select(character => new
            {
                character_id = character.CharacterId,
                name = character.Name,
                alias = character.Alias,
                color = character.Color,
                notes = character.Notes
            }).ToArray()
        };
        using var response = await _http.PutAsJsonAsync(
            $"api/roi-characters/{Uri.EscapeDataString(roiId)}", body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var saved = await response.Content.ReadFromJsonAsync<RoiCharacterListResponse>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não confirmou os personagens da ROI.");
        return saved.Characters;
    }

    public async Task<System.Text.Json.JsonElement> UploadRoiCharacterAssetAsync(string characterId, string filePath,
        bool isPhoto, CancellationToken cancellationToken = default)
    {
        var fileName = Path.GetFileName(filePath);
        var route = isPhoto
            ? $"api/roi-characters/{Uri.EscapeDataString(characterId)}/photo"
            : $"api/roi-characters/{Uri.EscapeDataString(characterId)}/audio-reference";
        var contentType = isPhoto
            ? Path.GetExtension(filePath).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".webp" => "image/webp",
                _ => "application/octet-stream"
            }
            : Path.GetExtension(filePath).Equals(".wav", StringComparison.OrdinalIgnoreCase)
                ? "audio/wav" : "audio/mpeg";

        using var uploadClient = CreateScopedClient(TimeSpan.FromHours(1));
        await using var stream = File.OpenRead(filePath);
        using var content = new StreamContent(stream);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var request = new HttpRequestMessage(HttpMethod.Put, route) { Content = content };
        request.Headers.TryAddWithoutValidation("X-File-Name", Uri.EscapeDataString(fileName));
        using var response = await uploadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cancellationToken);
    }

    public Task<System.Text.Json.JsonElement> PrepareYoutubeAsync(string url, double start, double duration,
        string language, int segmentDurationSeconds = 60, string cookiesFromBrowser = "none",
        CancellationToken cancellationToken = default) =>
        PostAsync("api/youtube/prepare", new
        {
            url,
            start,
            duration,
            language,
            segment_duration_seconds = segmentDurationSeconds,
            cookies_from_browser = cookiesFromBrowser
        }, cancellationToken);

    public async Task<IReadOnlyList<RuntimeWindow>> GetRuntimeWindowsAsync(CancellationToken cancellationToken = default)
    {
        var result = await _http.GetFromJsonAsync<RuntimeWindowListResponse>(
            "api/runtime-capture/processes", cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não retornou as janelas disponíveis.");
        return result.Windows;
    }

    public async Task<IReadOnlyList<RuntimeMonitor>> GetRuntimeCaptureMonitorsAsync(CancellationToken cancellationToken = default)
    {
        var result = await _http.GetFromJsonAsync<RuntimeMonitorListResponse>(
            "api/runtime-capture/monitors", cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não retornou a lista de monitores.");
        return result.Monitors;
    }

    public async Task<System.Text.Json.JsonElement> GetRuntimeCaptureCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync("api/runtime-capture/capabilities", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cancellationToken);
    }

    public async Task<RuntimePendingEventList> GetRuntimePendingAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        return await _http.GetFromJsonAsync<RuntimePendingEventList>(
            $"api/runtime-capture/{Uri.EscapeDataString(sessionId)}/pending", cancellationToken)
            ?? throw new InvalidOperationException("O DubSync não retornou os textos recentes.");
    }

    public async Task<byte[]?> GetRuntimePreviewAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync(
            $"api/runtime-capture/{Uri.EscapeDataString(sessionId)}/preview", cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent) return null;
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public async Task<RuntimeDialogueMatchResponse?> GetRuntimeDialogueMatchAsync(string sessionId, string eventId,
        CancellationToken cancellationToken = default)
    {
        return await _http.GetFromJsonAsync<RuntimeDialogueMatchResponse>(
            $"api/runtime-capture/{Uri.EscapeDataString(sessionId)}/match/{Uri.EscapeDataString(eventId)}",
            cancellationToken);
    }

    public async Task<RuntimeTakeAudio> PostRuntimeTakePlaybackAsync(string sessionId, string eventId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(
            $"api/runtime-capture/{Uri.EscapeDataString(sessionId)}/events/{Uri.EscapeDataString(eventId)}/take-playback",
            new { confirmed = true }, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var takeId = response.Headers.TryGetValues("X-DubSync-Take-Id", out var takeValues)
            ? takeValues.FirstOrDefault() ?? "" : "";
        if (string.IsNullOrWhiteSpace(takeId))
            throw new InvalidOperationException("A API não identificou o take aprovado para reprodução.");
        return new RuntimeTakeAudio
        {
            TakeId = takeId,
            Audio = await response.Content.ReadAsByteArrayAsync(cancellationToken)
        };
    }

    public async Task<System.Text.Json.JsonElement> GetRuntimeStatusAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync(
            $"api/runtime-capture/{Uri.EscapeDataString(sessionId)}/status", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cancellationToken);
    }

    public async Task<System.Text.Json.JsonElement> GetJsonAsync(string route, CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync(route, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cancellationToken);
    }

    public Task<System.Text.Json.JsonElement> ResumeRuntimeCaptureAsync(string sessionId, long hwnd,
        CancellationToken cancellationToken = default) =>
        PostAsync($"api/runtime-capture/{Uri.EscapeDataString(sessionId)}/resume", new { hwnd }, cancellationToken);

    public Task<System.Text.Json.JsonElement> ResumeRuntimeCaptureAsync(string sessionId, string sourceKind,
        long? hwnd, int? monitorIndex, CancellationToken cancellationToken = default) =>
        PostAsync($"api/runtime-capture/{Uri.EscapeDataString(sessionId)}/resume",
            new { hwnd, source_kind = sourceKind, monitor_index = monitorIndex }, cancellationToken);

    public async Task<System.Text.Json.JsonElement> PostAsync(string route, object body, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync(route, body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cancellationToken);
    }

    public async Task<System.Text.Json.JsonElement> PutAsync(string route, object body, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PutAsJsonAsync(route, body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cancellationToken);
    }

    public async Task<System.Text.Json.JsonElement> PostLongAsync(string route, object body, CancellationToken cancellationToken = default)
    {
        using var response = await _longHttp.PostAsJsonAsync(route, body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cancellationToken);
    }

    public async Task<System.Text.Json.JsonElement> DeleteJsonAsync(string route, CancellationToken cancellationToken = default)
    {
        using var response = await _http.DeleteAsync(route, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        return string.IsNullOrWhiteSpace(text) ? default : System.Text.Json.JsonDocument.Parse(text).RootElement.Clone();
    }

    public async Task<byte[]> GetBytesAsync(string route, CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync(route, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public Task<System.Text.Json.JsonElement> PostEmptyAsync(string route, CancellationToken cancellationToken = default) =>
        PostAsync(route, new { }, cancellationToken);

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var message = body;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("detail", out var detail))
                message = detail.ValueKind == System.Text.Json.JsonValueKind.String ? detail.GetString() ?? body : detail.ToString();
            else if (document.RootElement.TryGetProperty("message", out var text))
                message = text.GetString() ?? body;
        }
        catch (System.Text.Json.JsonException) { }

        if (string.IsNullOrWhiteSpace(message)) message = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
        throw new InvalidOperationException(message);
    }

    public void Dispose() => _http.Dispose();
}

public sealed class ProjectCreateRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("game_title")]
    public string GameTitle { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("slug")]
    public string Slug { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("game_version")]
    public string? GameVersion { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("platform")]
    public string Platform { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("narrative_type")]
    public string NarrativeType { get; set; } = "unknown";

    [System.Text.Json.Serialization.JsonPropertyName("original_language")]
    public string OriginalLanguage { get; set; } = "en";

    [System.Text.Json.Serialization.JsonPropertyName("capture_language")]
    public string CaptureLanguage { get; set; } = "en";

    [System.Text.Json.Serialization.JsonPropertyName("dub_language")]
    public string DubLanguage { get; set; } = "pt-BR";

    [System.Text.Json.Serialization.JsonPropertyName("notes")]
    public string Notes { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("cover_data")]
    public string? CoverData { get; set; }
}

public sealed class ProjectUpdateRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("game_title")]
    public string GameTitle { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("game_version")]
    public string? GameVersion { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("platform")]
    public string Platform { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("narrative_type")]
    public string NarrativeType { get; set; } = "unknown";

    [System.Text.Json.Serialization.JsonPropertyName("original_language")]
    public string OriginalLanguage { get; set; } = "en";

    [System.Text.Json.Serialization.JsonPropertyName("capture_language")]
    public string CaptureLanguage { get; set; } = "en";

    [System.Text.Json.Serialization.JsonPropertyName("dub_language")]
    public string DubLanguage { get; set; } = "pt-BR";

    [System.Text.Json.Serialization.JsonPropertyName("notes")]
    public string Notes { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("cover_data")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CoverData { get; set; }
}
