using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DubSync.Desktop.Services;

// A disposable viewing copy only. OCR, timestamps, ROIs and project data always use the source video.
internal static class BrowserPreviewProxy
{
    public static string CachePath(string sourcePath, double start, double duration)
    {
        var file = new FileInfo(sourcePath);
        var identity = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{start:R}|{duration:R}|720p30-h264-v1";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24];
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DubSync", "preview-cache");
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, $"{hash}.mp4");
    }

    public static bool IsReady(string path) => File.Exists(path) && new FileInfo(path).Length > 64 * 1024;

    public static async Task<bool> BuildAsync(string sourcePath, double start, double duration,
        string targetPath, CancellationToken cancellationToken)
    {
        var ffmpeg = FfmpegPreviewPlayer.FindExecutable();
        if (ffmpeg is null || !File.Exists(sourcePath) || duration < 1) return false;
        if (IsReady(targetPath)) return true;

        var temporaryPath = targetPath + ".partial.mp4";
        try
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            if (!await EncodeAsync(ffmpeg, sourcePath, start, duration, temporaryPath, hardware: true, cancellationToken))
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
                if (!await EncodeAsync(ffmpeg, sourcePath, start, duration, temporaryPath, hardware: false, cancellationToken))
                    return false;
            }
            if (new FileInfo(temporaryPath).Length < 64 * 1024) return false;
            File.Move(temporaryPath, targetPath, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return IsReady(targetPath); }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try { File.Delete(temporaryPath); } catch (IOException) { }
            }
        }
    }

    private static async Task<bool> EncodeAsync(string ffmpeg, string sourcePath, double start,
        double duration, string outputPath, bool hardware, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(ffmpeg)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        foreach (var item in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-ss",
                     start.ToString("0.###", CultureInfo.InvariantCulture), "-i", sourcePath, "-t",
                     duration.ToString("0.###", CultureInfo.InvariantCulture), "-vf",
                     "scale=1280:-2:flags=fast_bilinear,fps=30", "-an", "-c:v" })
            info.ArgumentList.Add(item);
        if (hardware)
        {
            foreach (var item in new[] { "h264_amf", "-quality", "speed", "-b:v", "4M" })
                info.ArgumentList.Add(item);
        }
        else
        {
            foreach (var item in new[] { "libx264", "-preset", "ultrafast", "-crf", "25" })
                info.ArgumentList.Add(item);
        }
        foreach (var item in new[] { "-g", "60", "-bf", "0", "-pix_fmt", "yuv420p",
                     "-movflags", "+faststart", "-y", outputPath })
            info.ArgumentList.Add(item);
        using var process = Process.Start(info);
        if (process is null) return false;
        try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (InvalidOperationException) { }
        using var registration = cancellationToken.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        });
        var errorRead = process.StandardError.ReadToEndAsync(cancellationToken);
        var outputRead = process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        await Task.WhenAll(errorRead, outputRead);
        return process.ExitCode == 0 && File.Exists(outputPath);
    }
}
