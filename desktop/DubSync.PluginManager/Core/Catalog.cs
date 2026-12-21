using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DubSync.PluginManager.Core;

public sealed class ManagerException(string message) : Exception(message);

public sealed class CatalogGame
{
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("steam_app_id")] public string? SteamAppId { get; set; }
    [JsonPropertyName("epic_app_name")] public string? EpicAppName { get; set; }
    [JsonPropertyName("folders")] public List<string> Folders { get; set; } = [];
    /// <summary>Folder inside the store's game folder that the pack paths are relative to.</summary>
    [JsonPropertyName("subfolder")] public string Subfolder { get; set; } = "";
}

public sealed class CatalogDub
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("language")] public string Language { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; set; }
    [JsonPropertyName("lines")] public int Lines { get; set; }
    [JsonPropertyName("files")] public int Files { get; set; }
    [JsonPropertyName("size_bytes")] public long SizeBytes { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("game")] public CatalogGame Game { get; set; } = new();
    [JsonIgnore] public string Repository { get; set; } = "";
    [JsonIgnore] public string Location { get; set; } = "";
}

public sealed class CatalogFile
{
    [JsonPropertyName("format")] public string Format { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("dubs")] public List<CatalogDub> Dubs { get; set; } = [];
}

/// <summary>Reads catalogs and packs from a GitHub repository, an HTTPS address or a local folder.</summary>
public sealed partial class RepositoryClient
{
    public const string CatalogFormat = "dubsync-catalog/1";
    private const long MaxCatalogBytes = 8 * 1024 * 1024;
    private const long MaxPackBytes = 4L * 1024 * 1024 * 1024;

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(30) };

    public RepositoryClient() => _http.DefaultRequestHeaders.UserAgent.ParseAdd("DubSyncPlugins/0.1");

    [GeneratedRegex(@"^(?:https?://(?:www\.)?github\.com/)?([A-Za-z0-9_.-]+)/([A-Za-z0-9_.-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,95}$")]
    private static partial Regex SafeName();

    /// <summary>Turns what the person typed into the address of its catalog.json.</summary>
    public static string CatalogLocation(string repository)
    {
        repository = repository.Trim().Trim('"');
        if (repository.Length == 0) throw new ManagerException("Informe o endereço do repositório.");
        if (Path.IsPathFullyQualified(repository))
            return repository.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? repository : Path.Combine(repository, "catalog.json");
        var github = GitHubPattern().Match(repository);
        if (github.Success)
            return $"https://raw.githubusercontent.com/{github.Groups[1].Value}/{github.Groups[2].Value}/HEAD/catalog.json";
        if (!Uri.TryCreate(repository, UriKind.Absolute, out var uri) || !IsAllowed(uri))
            throw new ManagerException("Use um repositório do GitHub (usuario/repositorio), um endereço https:// ou uma pasta.");
        return uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? repository : repository.TrimEnd('/') + "/catalog.json";
    }

    private static bool IsAllowed(Uri uri) => uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);

    public async Task<CatalogFile> LoadAsync(string repository, CancellationToken cancel = default)
    {
        var location = CatalogLocation(repository);
        string text;
        if (Path.IsPathFullyQualified(location))
        {
            if (!File.Exists(location)) throw new ManagerException("Essa pasta não tem o arquivo catalog.json.");
            if (new FileInfo(location).Length > MaxCatalogBytes) throw new ManagerException("O catálogo é grande demais.");
            text = await File.ReadAllTextAsync(location, cancel);
        }
        else
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var response = await _http.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    throw new ManagerException("Não achei o catalog.json. Confira o endereço e se o repositório é público.");
                if (!response.IsSuccessStatusCode) throw new ManagerException($"O repositório respondeu com erro {(int)response.StatusCode}.");
                if (response.Content.Headers.ContentLength > MaxCatalogBytes) throw new ManagerException("O catálogo é grande demais.");
                text = await response.Content.ReadAsStringAsync(limit.Token);
            }
            catch (HttpRequestException) { throw new ManagerException("Sem conexão com o repositório."); }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new ManagerException("O repositório demorou para responder."); }
        }
        CatalogFile? catalog;
        try { catalog = JsonSerializer.Deserialize<CatalogFile>(text); }
        catch (JsonException) { throw new ManagerException("O catalog.json está inválido."); }
        if (catalog is null || catalog.Format != CatalogFormat) throw new ManagerException("Este catálogo não é do formato do DubSync.");
        catalog.Dubs = [.. (catalog.Dubs ?? []).Where(dub => dub?.Game is not null && SafeName().IsMatch(dub.Id ?? "")
            && SafeName().IsMatch(dub.Version ?? "") && dub.Sha256?.Length == 64 && !string.IsNullOrEmpty(dub.Url))];
        foreach (var dub in catalog.Dubs)
        {
            dub.Game.Folders ??= [];
            dub.Game.Subfolder ??= "";
            dub.Repository = repository;
            dub.Location = location;
        }
        return catalog;
    }

    /// <summary>Downloads the pack to a temporary file and checks it against the catalog.</summary>
    public async Task<string> DownloadAsync(CatalogDub dub, string folder, IProgress<double>? progress, CancellationToken cancel = default)
    {
        Directory.CreateDirectory(folder);
        var destination = Path.Combine(folder, $"{dub.Id}-{dub.Version}-{Guid.NewGuid():N}.zip");
        try
        {
            if (Path.IsPathFullyQualified(dub.Location))
            {
                var source = GamePaths.Inside(Path.GetDirectoryName(dub.Location)!, dub.Url);
                if (!File.Exists(source)) throw new ManagerException("O pacote não está na pasta do repositório.");
                await using var input = File.OpenRead(source);
                await CopyAsync(input, destination, input.Length, progress, cancel);
            }
            else
            {
                if (!Uri.TryCreate(new Uri(dub.Location), dub.Url, out var uri) || !IsAllowed(uri))
                    throw new ManagerException("O endereço do pacote não é seguro (precisa ser https).");
                try
                {
                    using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancel);
                    if (!response.IsSuccessStatusCode) throw new ManagerException($"Não consegui baixar o pacote (erro {(int)response.StatusCode}).");
                    await using var input = await response.Content.ReadAsStreamAsync(cancel);
                    await CopyAsync(input, destination, response.Content.Headers.ContentLength ?? dub.SizeBytes, progress, cancel);
                }
                catch (Exception error) when (error is HttpRequestException or HttpIOException) { throw new ManagerException("A conexão caiu durante o download."); }
            }
            if (!string.Equals(await GamePaths.HashAsync(destination, cancel), dub.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new ManagerException("O pacote baixado não confere com o catálogo. Nada foi instalado.");
            return destination;
        }
        catch
        {
            File.Delete(destination);
            throw;
        }
    }

    private static async Task CopyAsync(Stream input, string destination, long total, IProgress<double>? progress, CancellationToken cancel)
    {
        await using var output = File.Create(destination);
        var buffer = new byte[256 * 1024];
        long done = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancel)) > 0)
        {
            done += read;
            if (done > MaxPackBytes) throw new ManagerException("O pacote é grande demais.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancel);
            if (total > 0) progress?.Report(Math.Min(1, (double)done / total));
        }
    }
}
