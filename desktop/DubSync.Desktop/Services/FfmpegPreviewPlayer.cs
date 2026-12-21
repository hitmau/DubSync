using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DubSync.Desktop.Services;

/// <summary>Decodes a bounded preview stream when Windows Media Foundation cannot play the source codec.</summary>
internal sealed class FfmpegPreviewPlayer : IDisposable
{
    private const double DisplayFramesPerSecond = 24;
    private readonly Dispatcher _dispatcher;
    private readonly Action<BitmapSource, double> _showFrame;
    private readonly Action<string?> _finished;
    private CancellationTokenSource? _cancellation;
    private Process? _process;
    private int _generation;

    public FfmpegPreviewPlayer(Dispatcher dispatcher, Action<BitmapSource, double> showFrame, Action<string?> finished)
    {
        _dispatcher = dispatcher;
        _showFrame = showFrame;
        _finished = finished;
    }

    public static string? FindExecutable()
    {
        var configured = Environment.GetEnvironmentVariable("DUBSYNC_FFMPEG");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(local)) return local;
        const string common = @"C:\ffmpeg\bin\ffmpeg.exe";
        if (File.Exists(common)) return common;
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            try
            {
                var candidate = Path.Combine(folder, "ffmpeg.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    public static async Task<(double Duration, int Width, int Height)?> ProbeAsync(string path)
    {
        var ffmpeg = FindExecutable();
        if (ffmpeg is null || !File.Exists(path)) return null;
        var ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
        if (!File.Exists(ffprobe)) return null;
        var info = new ProcessStartInfo(ffprobe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-v", "error", "-select_streams", "v:0",
            "-show_entries", "format=duration:stream=width,height", "-of", "json", path })
            info.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(info);
            if (process is null) return null;
            var output = process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) return null;
            using var data = JsonDocument.Parse(await output);
            var root = data.RootElement;
            var durationText = root.GetProperty("format").GetProperty("duration").GetString();
            if (!double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out var duration))
                return null;
            var stream = root.GetProperty("streams")[0];
            return (duration, stream.GetProperty("width").GetInt32(), stream.GetProperty("height").GetInt32());
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or
            System.ComponentModel.Win32Exception or JsonException or KeyNotFoundException)
        {
            return null;
        }
    }

    public static async Task<BitmapSource?> ReadStillAsync(string path, double seconds,
        int sourceWidth, int sourceHeight, CancellationToken cancellationToken)
    {
        var executable = FindExecutable();
        if (executable is null || !File.Exists(path)) return null;
        var width = Math.Max(2, Math.Min(960, sourceWidth > 0 ? sourceWidth : 960));
        width -= width % 2;
        var height = Math.Max(2, (int)Math.Round(width * (double)(sourceHeight > 0 ? sourceHeight : 9) /
            (sourceWidth > 0 ? sourceWidth : 16) / 2) * 2);
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-ss",
            Math.Max(0, seconds).ToString("0.###", CultureInfo.InvariantCulture), "-i", path,
            "-an", "-sn", "-dn", "-frames:v", "1", "-vf",
            $"scale={width}:{height}:flags=fast_bilinear", "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1" })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info);
        if (process is null) return null;
        try
        {
            var errors = process.StandardError.ReadToEndAsync(cancellationToken);
            var pixels = new byte[checked(width * height * 4)];
            await process.StandardOutput.BaseStream.ReadExactlyAsync(pixels, cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            await errors;
            if (process.ExitCode != 0) return null;
            var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            frame.Freeze();
            return frame;
        }
        catch (Exception exception) when (exception is EndOfStreamException or IOException or InvalidOperationException or
            ObjectDisposedException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
        finally
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or
                System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException) { }
        }
    }

    public bool Start(string path, double startSeconds, double durationSeconds, double speed,
        int sourceWidth, int sourceHeight)
    {
        Stop();
        var executable = FindExecutable();
        if (executable is null || !File.Exists(path)) return false;
        var width = Math.Max(2, Math.Min(960, sourceWidth > 0 ? sourceWidth : 960));
        width -= width % 2;
        var height = Math.Max(2, (int)Math.Round(width * (double)(sourceHeight > 0 ? sourceHeight : 9) /
            (sourceWidth > 0 ? sourceWidth : 16) / 2) * 2);
        var sourceRate = DisplayFramesPerSecond / Math.Clamp(speed, 0.5, 20);
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-ss",
            Math.Max(0, startSeconds).ToString("0.###", CultureInfo.InvariantCulture),
            "-i", path, "-an", "-sn", "-dn", "-vf",
            $"fps={sourceRate.ToString("0.###", CultureInfo.InvariantCulture)},scale={width}:{height}:flags=fast_bilinear",
            "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1"
        }) info.ArgumentList.Add(argument);
        try
        {
            var process = Process.Start(info);
            if (process is null) return false;
            var cancellation = new CancellationTokenSource();
            _process = process;
            _cancellation = cancellation;
            var generation = ++_generation;
            _ = Task.Run(() => ReadFramesAsync(process, cancellation, generation, width, height,
                startSeconds, durationSeconds, speed));
            return true;
        }
        catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception)
        {
            _finished(exception.Message);
            return false;
        }
    }

    private async Task ReadFramesAsync(Process process, CancellationTokenSource cancellationSource, int generation,
        int width, int height, double startSeconds, double durationSeconds, double speed)
    {
        var cancellation = cancellationSource.Token;
        string? error = null;
        var frameSize = checked(width * height * 4);
        var buffer = new byte[frameSize];
        var clock = Stopwatch.StartNew();
        var frameIndex = 0L;
        Task<string>? errors = null;
        try
        {
            errors = process.StandardError.ReadToEndAsync(cancellation);
            while (!cancellation.IsCancellationRequested)
            {
                try { await process.StandardOutput.BaseStream.ReadExactlyAsync(buffer, cancellation); }
                catch (EndOfStreamException) { break; }
                var sourceTime = startSeconds + frameIndex * speed / DisplayFramesPerSecond;
                if (durationSeconds > 0 && sourceTime > durationSeconds + 0.05)
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    break;
                }
                var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, buffer, width * 4);
                frame.Freeze();
                await _dispatcher.InvokeAsync(() =>
                {
                    if (generation == _generation) _showFrame(frame, sourceTime);
                }, DispatcherPriority.Render, cancellation);
                frameIndex++;
                var delay = TimeSpan.FromSeconds(frameIndex / DisplayFramesPerSecond) - clock.Elapsed;
                if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellation);
            }
            if (!cancellation.IsCancellationRequested)
            {
                await process.WaitForExitAsync(cancellation);
                var details = await errors;
                if (process.ExitCode != 0 && !string.IsNullOrWhiteSpace(details)) error = details.Trim();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException or
            System.Runtime.InteropServices.COMException)
        {
            error = exception.Message;
        }
        finally
        {
            if (generation == _generation && !cancellation.IsCancellationRequested && !_dispatcher.HasShutdownStarted)
                await _dispatcher.InvokeAsync(() => _finished(error));
            if (generation == _generation)
            {
                _cancellation = null;
                _process = null;
            }
            process.Dispose();
            cancellationSource.Dispose();
        }
    }

    public void Stop()
    {
        _generation++;
        var cancellation = _cancellation;
        var process = _process;
        _cancellation = null;
        _process = null;
        try { cancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        try { process?.Kill(entireProcessTree: true); }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or
            System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException) { }
    }

    public void Dispose() => Stop();
}
