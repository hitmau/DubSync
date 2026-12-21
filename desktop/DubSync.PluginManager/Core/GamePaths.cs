using System.IO;
using System.Security.Cryptography;

namespace DubSync.PluginManager.Core;

public static class GamePaths
{
    /// <summary>Resolves a relative path and refuses anything that leaves the root folder.</summary>
    public static string Inside(string root, string relative)
    {
        relative = (relative ?? "").Replace('/', '\\');
        var parts = relative.Split('\\');
        if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Contains(':')
            || parts.Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')))
            throw new ManagerException("O pacote tem um caminho de arquivo inválido. Nada foi instalado.");
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + "\\";
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ManagerException("O pacote tem um caminho de arquivo inválido. Nada foi instalado.");
        return full;
    }

    public static async Task<string> HashAsync(string path, CancellationToken cancel = default)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel));
    }
}
