using System.Diagnostics;
using Jellyfin.Plugin.ClassicTV.Schedule;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ClassicTV.Guide;

/// <summary>
/// In-process background worker that pre-renders 15-minute Prevue-style TV Guide chunks
/// directly from <see cref="ScheduleEngine"/> and <see cref="DurationCache"/>, replacing the
/// external <c>com.classictv.guide_renderer</c> daemon.
/// </summary>
public sealed class GuideRenderWorker : BackgroundService
{
    public const int TargetForwardChunks = 16; // 4.0 hours
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StartupWaitStep = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StartupMaxWait = TimeSpan.FromSeconds(90);

    private readonly DurationCache _durationCache;
    private readonly GuideFrameRenderer _frameRenderer;
    private readonly GuideFfmpegRunner _ffmpegRunner;
    private readonly ILibraryManager? _libraryManager;
    private readonly IMediaEncoder? _mediaEncoder;
    private readonly ILogger<GuideRenderWorker> _logger;
    private readonly string _cacheDir;
    private readonly SemaphoreSlim _wakeSignal = new(1, 1);

    private volatile bool _renderingInProgress;
    private volatile string? _renderingChunkId;
    private double? _lastRenderSeconds;
    private volatile string? _lastError;

    public GuideRenderWorker(
        DurationCache durationCache,
        GuideFrameRenderer frameRenderer,
        GuideFfmpegRunner ffmpegRunner,
        ILogger<GuideRenderWorker> logger,
        ILibraryManager? libraryManager = null,
        IMediaEncoder? mediaEncoder = null,
        string? cacheDir = null)
    {
        _durationCache = durationCache;
        _frameRenderer = frameRenderer;
        _ffmpegRunner = ffmpegRunner;
        _logger = logger;
        _libraryManager = libraryManager;
        _mediaEncoder = mediaEncoder;
        _cacheDir = cacheDir ?? GuideResolver.DefaultCacheDirectory;
    }

    /// <summary>
    /// Wakes the render loop immediately so schedule or duration changes are reflected
    /// without waiting for the next periodic poll.
    /// </summary>
    public void RequestInvalidation(string reason)
    {
        _logger.LogInformation("ClassicTV GuideRenderWorker invalidation requested: {Reason}", reason);
        if (_wakeSignal.CurrentCount == 0)
        {
            try { _wakeSignal.Release(); } catch (SemaphoreFullException) { }
        }
    }

    /// <summary>Returns a live snapshot of guide cache health and active rendering state.</summary>
    public GuideStatusDto GetStatus(long? nowUnixOverride = null)
    {
        long now = nowUnixOverride ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var cache = GuideResolver.InspectCache(now, _cacheDir, TargetForwardChunks);
        return new GuideStatusDto(
            CacheDir: _cacheDir,
            CurrentChunkId: cache.CurrentChunkId,
            ActiveChunkReady: cache.ActiveChunkReady,
            IsFallback: cache.IsFallback,
            FallbackAgeSeconds: cache.FallbackAgeSeconds,
            RenderingInProgress: _renderingInProgress,
            RenderingChunkId: _renderingChunkId,
            ChunksTotal: cache.ChunksTotal,
            ForwardChunks: cache.ForwardChunks,
            TargetChunks: TargetForwardChunks,
            ForwardHours: Math.Round(cache.ForwardChunks * 0.25, 2),
            TotalSizeMb: Math.Round(cache.TotalBytes / (1024.0 * 1024.0), 1),
            LastRenderSeconds: _lastRenderSeconds,
            LastError: _lastError);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("ClassicTV GuideRenderWorker starting (cacheDir={CacheDir})", _cacheDir);

        // Wait for RefreshDurationsTask's StartupTrigger to finish its full library pass
        // before rendering, so PruneMissingEpisodes doesn't mark channels Off Air.
        var waited = TimeSpan.Zero;
        while (!stoppingToken.IsCancellationRequested && !_durationCache.IsInitialized && waited < StartupMaxWait)
        {
            await Task.Delay(StartupWaitStep, stoppingToken).ConfigureAwait(false);
            waited += StartupWaitStep;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunCycleAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                _logger.LogError(ex, "ClassicTV GuideRenderWorker cycle failed");
            }

            try
            {
                await _wakeSignal.WaitAsync(IdlePollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        _logger.LogInformation("ClassicTV GuideRenderWorker stopped");
    }

    internal async Task RunCycleAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_cacheDir);
        CleanupStaleTempFiles(_cacheDir);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long currentChunkStart = (now / GuideResolver.ChunkDurationSeconds) * GuideResolver.ChunkDurationSeconds;
        PruneExpiredChunks(_cacheDir, currentChunkStart);

        var config = Plugin.Instance?.Configuration;
        var channels = config?.ParsedChannels?.Channels;
        if (channels is null || channels.Count == 0)
            return;

        var durations = _durationCache.AsReadOnlyDictionary();
        var ratings = _durationCache.AsRatingsReadOnlyDictionary();
        string audioPath = GuideAudioProvider.EnsureAudioFile(Path.Combine(_cacheDir, "audio"));
        string ffmpegPath = GuideFfmpegRunner.FindFfmpegBinary(_mediaEncoder?.EncoderPath);

        for (int i = 0; i < TargetForwardChunks; i++)
        {
            ct.ThrowIfCancellationRequested();

            long chunkStart = currentChunkStart + (i * GuideResolver.ChunkDurationSeconds);
            string chunkId = $"guide-{chunkStart}";
            string mp4Path = Path.Combine(_cacheDir, $"{chunkId}.mp4");
            string sigPath = Path.Combine(_cacheDir, $"{chunkId}.sig");

            var plan = GuideSchedulePlanner.PlanChunk(
                channels,
                chunkStart,
                durations,
                ratings,
                resolveEpisodeTitle: ResolveEpisodeTitle);
            if (plan.Channels.Count == 0)
                return;

            if (File.Exists(mp4Path) && File.Exists(sigPath))
            {
                string existingSig = (await File.ReadAllTextAsync(sigPath, ct).ConfigureAwait(false)).Trim();
                if (string.Equals(existingSig, plan.Signature, StringComparison.Ordinal))
                    continue;
            }

            await RenderSingleChunkAsync(plan, chunkId, mp4Path, sigPath, audioPath, ffmpegPath, ct)
                .ConfigureAwait(false);
        }
    }

    private async Task RenderSingleChunkAsync(
        GuideChunkPlan plan,
        string chunkId,
        string mp4Path,
        string sigPath,
        string audioPath,
        string ffmpegPath,
        CancellationToken ct)
    {
        string tmpPath = Path.Combine(_cacheDir, $"{chunkId}.tmp.mp4");
        var sw = Stopwatch.StartNew();
        _renderingChunkId = chunkId;
        _renderingInProgress = true;

        try
        {
            var args = GuideFfmpegRunner.BuildArguments(
                GuideFrameRenderer.Width,
                GuideFrameRenderer.Height,
                GuideFrameRenderer.Fps,
                plan.DurationSeconds,
                audioPath,
                tmpPath,
                OperatingSystem.IsMacOS());

            // Pre-render the 16 scroll strips (~1 per 56.25s pass) before piping frames.
            var strips = new List<byte[]>(plan.Passes.Count);
            int singleStripHeight = Math.Max(6, plan.Channels.Count) * GuideFrameRenderer.RowHeight;
            foreach (var pass in plan.Passes)
            {
                ct.ThrowIfCancellationRequested();
                strips.Add(_frameRenderer.RenderDoubledScrollStripRgb24(pass, ResolveItemImagePath));
            }

            int totalFrames = plan.DurationSeconds * GuideFrameRenderer.Fps;
            double passDurationSec = (double)plan.DurationSeconds / plan.Passes.Count;

            await _ffmpegRunner.EncodeChunkAsync(
                ffmpegPath,
                args,
                tmpPath,
                mp4Path,
                (stdin, token) => Task.Run(() =>
                {
                    long lastMinute = -1;
                    int lastFeat = -1;
                    int lastPassIdx = -1;
                    byte[] topRegion = Array.Empty<byte>();

                    for (int f = 0; f < totalFrames; f++)
                    {
                        token.ThrowIfCancellationRequested();
                        double elapsedSec = (double)f / GuideFrameRenderer.Fps;
                        long wallT = plan.ChunkStartUnix + (long)elapsedSec;
                        int passIdx = Math.Min(plan.Passes.Count - 1, (int)(elapsedSec / passDurationSec));
                        long minuteBucket = wallT / 60;
                        int featIdx = (int)(elapsedSec / 15.0) % Math.Max(1, plan.Channels.Count);

                        if (minuteBucket != lastMinute || featIdx != lastFeat || passIdx != lastPassIdx)
                        {
                            topRegion = _frameRenderer.RenderTopRegionRgb24(
                                wallT,
                                plan.Passes[passIdx],
                                featIdx,
                                ResolveItemImagePath);
                            lastMinute = minuteBucket;
                            lastFeat = featIdx;
                            lastPassIdx = passIdx;
                        }

                        int yOff = (int)(f * GuideFrameRenderer.ScrollPxPerFrame) % Math.Max(1, singleStripHeight);
                        int startByte = yOff * GuideFrameRenderer.RowStrideBytes;
                        stdin.Write(topRegion, 0, topRegion.Length);
                        stdin.Write(strips[passIdx], startByte, GuideFrameRenderer.ViewportBytes);
                    }
                }, token),
                ct).ConfigureAwait(false);

            await File.WriteAllTextAsync(sigPath, plan.Signature + "\n", ct).ConfigureAwait(false);
            sw.Stop();
            _lastRenderSeconds = Math.Round(sw.Elapsed.TotalSeconds, 1);
            _lastError = null;
            _logger.LogInformation("ClassicTV: rendered {ChunkId} in {Elapsed}s", chunkId, _lastRenderSeconds);
        }
        finally
        {
            _renderingInProgress = false;
            _renderingChunkId = null;
        }
    }

    private string? ResolveEpisodeTitle(string itemId)
    {
        if (_libraryManager is null || !Guid.TryParse(itemId, out Guid guid))
            return null;

        return _libraryManager.GetItemById(guid)?.Name;
    }

    private string? ResolveItemImagePath(string itemId)
    {
        if (_libraryManager is null || !Guid.TryParse(itemId, out Guid guid))
            return null;

        BaseItem? item = _libraryManager.GetItemById(guid);
        if (item is null)
            return null;

        string? img = item.GetImagePath(ImageType.Primary, 0);
        if (!string.IsNullOrWhiteSpace(img) && File.Exists(img))
            return img;

        if (item is Episode ep && ep.Series is not null)
        {
            string? seriesImg = ep.Series.GetImagePath(ImageType.Primary, 0);
            if (!string.IsNullOrWhiteSpace(seriesImg) && File.Exists(seriesImg))
                return seriesImg;
        }

        return null;
    }

    private static void CleanupStaleTempFiles(string cacheDir)
    {
        foreach (string tmp in Directory.EnumerateFiles(cacheDir, "*.tmp.mp4"))
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    private void PruneExpiredChunks(string cacheDir, long currentChunkStart)
    {
        foreach (string filePath in Directory.EnumerateFiles(cacheDir, "guide-*.mp4"))
        {
            string? norm = GuideResolver.NormalizeChunkId(Path.GetFileName(filePath));
            if (norm is null)
                continue;
            if (!long.TryParse(norm.AsSpan("guide-".Length), out long ts))
                continue;

            if (ts + GuideResolver.ChunkDurationSeconds < currentChunkStart)
            {
                try
                {
                    File.Delete(filePath);
                    string sig = Path.Combine(cacheDir, $"{norm}.sig");
                    if (File.Exists(sig)) File.Delete(sig);
                    _logger.LogInformation("ClassicTV: pruned expired guide chunk {ChunkId}", norm);
                }
                catch
                {
                    // best effort
                }
            }
        }
    }

    public override void Dispose()
    {
        _wakeSignal.Dispose();
        base.Dispose();
    }
}
