using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ClassicTV.Guide;

/// <summary>
/// Executes <c>ffmpeg</c> to encode raw 1280x720 RGB24 guide frames and loop audio into
/// a faststart H.264/AAC MP4 chunk, enforcing strict per-chunk and finalization timeouts.
/// </summary>
public sealed class GuideFfmpegRunner
{
    private readonly ILogger<GuideFfmpegRunner> _logger;

    public static readonly TimeSpan DefaultRenderTimeout = TimeSpan.FromSeconds(1200);
    public static readonly TimeSpan DefaultFinalizeTimeout = TimeSpan.FromSeconds(180);

    public GuideFfmpegRunner(ILogger<GuideFfmpegRunner> logger)
    {
        _logger = logger;
    }

    public static string FindFfmpegBinary(string? preferredPath = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredPath) && File.Exists(preferredPath))
            return preferredPath;

        string? env = Environment.GetEnvironmentVariable("FFMPEG_BIN");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return env;

        foreach (string candidate in new[]
        {
            "/Applications/Jellyfin.app/Contents/MacOS/ffmpeg",
            "/usr/local/bin/ffmpeg",
            "/opt/homebrew/bin/ffmpeg",
            "/usr/bin/ffmpeg",
        })
        {
            if (File.Exists(candidate))
                return candidate;
        }

        return "ffmpeg";
    }

    public static IReadOnlyList<string> BuildArguments(
        int width,
        int height,
        int fps,
        int durationSeconds,
        string audioPath,
        string outputPath,
        bool isMacOs)
    {
        var args = new List<string>
        {
            "-y",
            "-hide_banner",
            "-loglevel", "warning",
            "-f", "rawvideo",
            "-pix_fmt", "rgb24",
            "-s", $"{width}x{height}",
            "-r", fps.ToString(),
            "-i", "pipe:0",
            "-stream_loop", "-1",
            "-i", audioPath,
            "-t", durationSeconds.ToString(),
            "-map", "0:v:0",
            "-map", "1:a:0",
        };

        if (isMacOs)
        {
            args.AddRange(["-c:v", "h264_videotoolbox", "-allow_sw", "1", "-b:v", "1800k", "-pix_fmt", "yuv420p"]);
        }
        else
        {
            args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-pix_fmt", "yuv420p"]);
        }

        args.AddRange(
        [
            "-g", (fps * 2).ToString(),
            "-c:a", "aac",
            "-b:a", "128k",
            "-ar", "44100",
            "-ac", "2",
            "-movflags", "+faststart",
            outputPath,
        ]);

        return args;
    }

    /// <summary>
    /// Encodes a guide chunk by invoking <paramref name="writeFrames"/> against <c>ffmpeg</c> stdin.
    /// Deletes any temporary file on error, cancellation, or timeout.
    /// </summary>
    public async Task EncodeChunkAsync(
        string ffmpegPath,
        IReadOnlyList<string> arguments,
        string tmpOutputPath,
        string finalOutputPath,
        Func<Stream, CancellationToken, Task> writeFrames,
        CancellationToken cancellationToken,
        TimeSpan? renderTimeout = null,
        TimeSpan? finalizeTimeout = null)
    {
        TimeSpan totalTimeout = renderTimeout ?? DefaultRenderTimeout;
        TimeSpan exitTimeout = finalizeTimeout ?? DefaultFinalizeTimeout;

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string arg in arguments)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start ffmpeg at '{ffmpegPath}'.");

        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(totalTimeout);

        try
        {
            await writeFrames(process.StandardInput.BaseStream, timeoutCts.Token).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            process.StandardInput.Close();

            using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            exitCts.CancelAfter(exitTimeout);
            await process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            KillQuietly(process);
            DeleteQuietly(tmpOutputPath);
            throw new TimeoutException($"ffmpeg timed out rendering {Path.GetFileName(finalOutputPath)}.");
        }
        catch
        {
            KillQuietly(process);
            DeleteQuietly(tmpOutputPath);
            throw;
        }

        string stderr = await stderrTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            DeleteQuietly(tmpOutputPath);
            _logger.LogError("ffmpeg failed (rc={ExitCode}): {Stderr}", process.ExitCode, stderr.Trim());
            throw new InvalidOperationException($"ffmpeg exited with code {process.ExitCode}.");
        }

        var fi = new FileInfo(tmpOutputPath);
        if (!fi.Exists || fi.Length < 100_000)
        {
            DeleteQuietly(tmpOutputPath);
            throw new InvalidOperationException($"Encoded guide chunk missing or too small: {tmpOutputPath}");
        }

        File.Move(tmpOutputPath, finalOutputPath, overwrite: true);
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // best effort
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // best effort
        }
    }
}
