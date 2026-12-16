using Jellyfin.Plugin.ClassicTV.Guide;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.ClassicTV.Tests.Guide;

public sealed class GuideRendererTests
{
    [Fact]
    public void GuideAudioProvider_GeneratesValidWavWhenEmpty()
    {
        string dir = Path.Combine(Path.GetTempPath(), "classictv-audio-" + Guid.NewGuid().ToString("N"));
        try
        {
            string wavPath = GuideAudioProvider.EnsureAudioFile(dir, synthDurationSeconds: 5);
            Assert.True(File.Exists(wavPath));
            var info = new FileInfo(wavPath);
            // 5s * 44100 * 2ch * 2bytes + 44 header
            Assert.True(info.Length >= 44100 * 5 * 4);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void GuideFrameRenderer_ComposesFullRgb24FrameWithoutArt()
    {
        var renderer = new GuideFrameRenderer();
        var pass = new GuidePassPlan(
            1_795_987_800,
            [
                new GuideChannelSlot("ch2", 2, "Anime", "ep-1", "Dragon Ball Z", 14, "ep-2", "YuYu Hakusho", false),
                new GuideChannelSlot("ch3", 3, "Nick", "ep-3", "SpongeBob", 8, "ep-4", "Rugrats", false),
            ]);

        byte[] top = renderer.RenderTopRegionRgb24(1_795_987_800, pass, 0);
        byte[] strip = renderer.RenderDoubledScrollStripRgb24(pass);
        byte[] frame = new byte[GuideFrameRenderer.Width * GuideFrameRenderer.Height * 3];

        int singleHeight = Math.Max(6, pass.Slots.Count) * GuideFrameRenderer.RowHeight;
        GuideFrameRenderer.ComposeFrame(top, strip, singleHeight, frameIndex: 15, frame);

        Assert.Equal(GuideFrameRenderer.Width * GuideFrameRenderer.Height * 3, frame.Length);
        Assert.Contains(frame, b => b != 0);
    }

    [Fact]
    public async Task GuideFfmpegRunner_TimeoutCleansTmpFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), "classictv-ffmpeg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir, "guide-test.tmp.mp4");
        string final = Path.Combine(dir, "guide-test.mp4");
        await File.WriteAllBytesAsync(tmp, new byte[1024]);

        try
        {
            var runner = new GuideFfmpegRunner(NullLogger<GuideFfmpegRunner>.Instance);
            await Assert.ThrowsAsync<TimeoutException>(() =>
                runner.EncodeChunkAsync(
                    "/bin/sleep",
                    ["10"],
                    tmp,
                    final,
                    async (_, ct) => await Task.Delay(TimeSpan.FromSeconds(5), ct),
                    CancellationToken.None,
                    renderTimeout: TimeSpan.FromMilliseconds(150)));

            Assert.False(File.Exists(tmp));
            Assert.False(File.Exists(final));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }
}
