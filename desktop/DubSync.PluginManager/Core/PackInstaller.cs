using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DubSync.PluginManager.Core;

public sealed record InstallResult(int Installed, List<string> Skipped);

/// <summary>
/// Installs and restores voice packs. Shares the backup folder and state file with DubSync, so both
/// recognise what the other one did. Only audio files that already exist in the game are replaced.
/// </summary>
public static class PackInstaller
{
    public const string BackupFolder = "_DubSync_originais";
    public const string StateFile = "dubsync-instalado.json";
    private const string PackFormat = "dubsync-voice-pack/1";
    private const long MaxEntryBytes = 2L * 1024 * 1024 * 1024;
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".ogg", ".wav", ".mp3", ".flac", ".opus", ".wem", ".bnk", ".fsb", ".bank", ".adx", ".hca", ".acb", ".awb", ".xma", ".xwb" };

    private sealed record PackFile(string Path, string Sha256, string OriginalSha256);

    private static string StatePath(string root) => Path.Combine(root, BackupFolder, StateFile);

    private static JsonObject ReadState(string root)
    {
        try { return JsonNode.Parse(File.ReadAllText(StatePath(root))) as JsonObject ?? []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return []; }
    }

    /// <summary>Installed version of a dub, or null. States written before per-dub tracking hold one pack only.</summary>
    public static string? InstalledVersion(string root, string dubId)
    {
        var state = ReadState(root);
        var version = state["dubs"] is JsonObject dubs ? dubs[dubId]?["version"] : state["pack_id"];
        return version?.ToString();
    }

    private static Dictionary<string, string> InstalledHashes(JsonObject state, string dubId)
    {
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (state["dubs"] is JsonObject dubs && dubs[dubId] is JsonObject dub && dub["hashes"] is JsonObject saved)
            foreach (var (path, hash) in saved) hashes[path] = hash?.ToString() ?? "";
        return hashes;
    }

    public static async Task<InstallResult> InstallAsync(string zipPath, string root, CatalogDub dub, IProgress<double>? progress = null, CancellationToken cancel = default)
    {
        using var archive = OpenArchive(zipPath);
        var manifestEntry = archive.Entries.Where(entry => entry.Name == "manifest.json").OrderBy(entry => entry.FullName.Length).FirstOrDefault()
            ?? throw new ManagerException("O pacote não tem manifesto. Nada foi instalado.");
        var prefix = manifestEntry.FullName[..^"manifest.json".Length];
        var files = await ReadManifestAsync(archive, manifestEntry, cancel);
        var state = ReadState(root);
        var backup = Path.Combine(root, BackupFolder);
        var ready = new List<(PackFile File, ZipArchiveEntry Entry, string Target, string Saved, bool RefreshBackup)>();
        var skipped = new List<string>();
        var replaced = InstalledHashes(state, dub.Id);
        var done = 0;
        try
        {
            // Decide everything before touching the game.
            foreach (var file in files)
            {
                var target = GamePaths.Inside(root, file.Path);
                var saved = GamePaths.Inside(backup, file.Path);
                if (!AudioExtensions.Contains(Path.GetExtension(target)) || target.StartsWith(backup + "\\", StringComparison.OrdinalIgnoreCase))
                    throw new ManagerException($"O pacote tenta trocar um arquivo que não é de áudio ({file.Path}). Nada foi instalado.");
                var entry = archive.GetEntry($"{prefix}arquivos/{file.Path}") ?? throw new ManagerException($"Falta {file.Path} no pacote. Nada foi instalado.");
                if (!File.Exists(target)) skipped.Add($"{file.Path}: não existe neste jogo");
                else if (Same(await GamePaths.HashAsync(target, cancel), file.OriginalSha256)) ready.Add((file, entry, target, saved, true));
                else if (File.Exists(saved) && Same(await GamePaths.HashAsync(saved, cancel), file.OriginalSha256)) ready.Add((file, entry, target, saved, false));
                else skipped.Add($"{file.Path}: a versão do seu jogo é diferente da usada na dublagem");
            }
            if (ready.Count == 0)
                throw new ManagerException("Esta dublagem não serve para a versão instalada do jogo. Nada foi trocado.");

            // Files the previous version replaced and this one no longer does go back to the original.
            foreach (var gone in replaced.Keys.Except(files.Select(file => file.Path), StringComparer.OrdinalIgnoreCase).ToList())
            {
                await RestoreFileAsync(root, backup, gone, replaced[gone], cancel);
                replaced.Remove(gone);
            }
            foreach (var (file, entry, target, saved, refresh) in ready)
            {
                cancel.ThrowIfCancellationRequested();
                var temporary = target + ".dubsync-tmp";
                try
                {
                    await using (var input = entry.Open())
                    await using (var output = File.Create(temporary)) await input.CopyToAsync(output, cancel);
                    if (!Same(await GamePaths.HashAsync(temporary, cancel), file.Sha256))
                        throw new ManagerException($"{file.Path} está corrompido no pacote.");
                    if (refresh)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                        File.Copy(target, saved, true);
                    }
                    File.Move(temporary, target, true);
                }
                finally { File.Delete(temporary); }
                replaced[file.Path] = file.Sha256;
                done++;
                progress?.Report((double)done / ready.Count);
            }
            WriteState(root, state, dub.Id, dub.Version, replaced);
        }
        catch (Exception error)
        {
            // Keep a trail of what was already replaced, so it can be restored or finished later.
            if (done > 0)
                try { WriteState(root, state, dub.Id, "incompleto", replaced); }
                catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }
            if (error is IOException or UnauthorizedAccessException)
                throw new ManagerException("Não consegui gravar na pasta do jogo. Feche o jogo e tente de novo.");
            throw;
        }
        return new(done, skipped);
    }

    private static ZipArchive OpenArchive(string path)
    {
        try { return ZipFile.OpenRead(path); }
        catch (InvalidDataException) { throw new ManagerException("O pacote não é um ZIP válido. Nada foi instalado."); }
    }

    private static async Task<List<PackFile>> ReadManifestAsync(ZipArchive archive, ZipArchiveEntry entry, CancellationToken cancel)
    {
        if (entry.Length > 64 * 1024 * 1024 || archive.Entries.Any(item => item.Length > MaxEntryBytes))
            throw new ManagerException("O pacote tem um arquivo grande demais. Nada foi instalado.");
        List<PackFile> files;
        try
        {
            await using var stream = entry.Open();
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancel);
            if (document.RootElement.GetProperty("format").GetString() != PackFormat) throw new ManagerException("Este pacote é de um formato que não conheço.");
            files = [.. document.RootElement.GetProperty("files").EnumerateArray().Select(file => new PackFile(
                file.GetProperty("path").GetString() ?? "", file.GetProperty("sha256").GetString() ?? "", file.GetProperty("original_sha256").GetString() ?? ""))];
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ManagerException("O manifesto do pacote está inválido. Nada foi instalado.");
        }
        return files.Count > 0 ? files : throw new ManagerException("O pacote está vazio.");
    }

    /// <summary>Puts the originals back. Files the game itself updated since then are left alone.</summary>
    public static async Task<int> RestoreAsync(string root, string dubId, CancellationToken cancel = default)
    {
        var state = ReadState(root);
        var backup = Path.Combine(root, BackupFolder);
        var restored = 0;
        try
        {
            if (state["dubs"] is JsonObject dubs)
            {
                foreach (var (path, hash) in InstalledHashes(state, dubId))
                    if (await RestoreFileAsync(root, backup, path, hash, cancel)) restored++;
                dubs.Remove(dubId);
                if (dubs.Count == 0) File.Delete(StatePath(root));
                else SaveState(root, state);
            }
            else if (Directory.Exists(backup))
            {
                foreach (var saved in Directory.GetFiles(backup, "*", SearchOption.AllDirectories).Where(file => Path.GetFileName(file) != StateFile))
                    if (await RestoreFileAsync(root, backup, Path.GetRelativePath(backup, saved), "", cancel)) restored++;
                File.Delete(StatePath(root));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new ManagerException("Não consegui gravar na pasta do jogo. Feche o jogo e tente de novo.");
        }
        return restored;
    }

    private static async Task<bool> RestoreFileAsync(string root, string backup, string relative, string installedHash, CancellationToken cancel)
    {
        var target = GamePaths.Inside(root, relative);
        var saved = GamePaths.Inside(backup, relative);
        if (!File.Exists(saved)) return false;
        if (installedHash.Length > 0 && File.Exists(target) && !Same(await GamePaths.HashAsync(target, cancel), installedHash)) return false;
        File.Copy(saved, target, true);
        return true;
    }

    private static void WriteState(string root, JsonObject state, string dubId, string version, Dictionary<string, string> hashes)
    {
        var now = DateTimeOffset.UtcNow.ToString("o");
        if (state["dubs"] is not JsonObject dubs) state["dubs"] = dubs = [];
        var saved = new JsonObject();
        foreach (var (path, hash) in hashes) saved[path] = hash;
        dubs[dubId] = new JsonObject { ["version"] = version, ["installed_at"] = now, ["files"] = hashes.Count, ["hashes"] = saved };
        state["pack_id"] = version;
        state["installed_at"] = now;
        state["files"] = hashes.Count;
        SaveState(root, state);
    }

    private static void SaveState(string root, JsonObject state)
    {
        Directory.CreateDirectory(Path.Combine(root, BackupFolder));
        File.WriteAllText(StatePath(root), state.ToJsonString());
    }

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
