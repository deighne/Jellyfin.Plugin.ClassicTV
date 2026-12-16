using Jellyfin.Plugin.ClassicTV.Api;
using Jellyfin.Plugin.ClassicTV.Guide;
using Jellyfin.Plugin.ClassicTV.Schedule;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.ClassicTV.Tests.Guide;

public sealed class GuideStatusTests
{
    [Fact]
    public void GetGuideStatus_ReportsActiveFallbackAndForwardCounts()
    {
        string dir = Path.Combine(Path.GetTempPath(), "classictv-gstatus-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long currentStart = (now / GuideResolver.ChunkDurationSeconds) * GuideResolver.ChunkDurationSeconds;
            long oldStart = currentStart - (3 * GuideResolver.ChunkDurationSeconds);

            // Only an old chunk exists -> fallback should be true with age = 3 * 900s
            File.WriteAllBytes(Path.Combine(dir, $"guide-{oldStart}.mp4"), new byte[2048]);

            var controller = new ClassicTvController(
                new ScheduleCache(),
                new DurationCache(),
                NullLogger<ClassicTvController>.Instance,
                guideCacheDir: dir);

            var ok = Assert.IsType<OkObjectResult>(controller.GetGuideStatus().Result);
            var dto = Assert.IsType<GuideStatusDto>(ok.Value);

            Assert.Equal($"guide-{currentStart}", dto.CurrentChunkId);
            Assert.False(dto.ActiveChunkReady);
            Assert.True(dto.IsFallback);
            Assert.Equal(3 * GuideResolver.ChunkDurationSeconds, dto.FallbackAgeSeconds);
            Assert.Equal(1, dto.ChunksTotal);
            Assert.Equal(0, dto.ForwardChunks);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
