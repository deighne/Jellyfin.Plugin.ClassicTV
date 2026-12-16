using Jellyfin.Plugin.ClassicTV.Guide;
using Jellyfin.Plugin.ClassicTV.Schedule;
using Xunit;

namespace Jellyfin.Plugin.ClassicTV.Tests.Guide;

public sealed class GuideSchedulePlannerTests
{
    private static ChannelConfig MakeChannel(string id, string name, int number, bool enabled = true, bool guide = false) =>
        new()
        {
            Id = id,
            Name = name,
            Number = number,
            Enabled = enabled,
            Guide = guide,
            StartAnchor = "2024-01-01T00:00:00Z",
            Blocks =
            [
                new Block
                {
                    Name = "All Day",
                    StartHour = 0,
                    EndHour = 24,
                    Shows =
                    [
                        new Show
                        {
                            Name = "Test Show",
                            Weight = 1,
                            JellyfinIds = ["ep-1", "ep-2"],
                        },
                    ],
                },
            ],
        };

    [Fact]
    public void FilterChannels_ExcludesGuideAndDisabledAndSortsByNumber()
    {
        var channels = new[]
        {
            MakeChannel("guide", "TV Guide", 1, enabled: true, guide: true),
            MakeChannel("disabled", "Disabled", 2, enabled: false),
            MakeChannel("unassigned", "Unassigned", 0),
            MakeChannel("ch10", "Ten", 10),
            MakeChannel("ch3", "Three", 3),
        };

        var filtered = GuideSchedulePlanner.FilterChannels(channels);
        Assert.Equal(["ch3", "ch10", "unassigned"], filtered.Select(c => c.Id).ToArray());
    }

    [Fact]
    public void PlanChunk_SignatureChangesWhenDurationsChange()
    {
        var channels = new[] { MakeChannel("ch3", "Three", 3) };
        var ratings = new Dictionary<string, string?>();
        var d1 = new Dictionary<string, double> { ["ep-1"] = 600, ["ep-2"] = 600 };
        var d2 = new Dictionary<string, double> { ["ep-1"] = 1800, ["ep-2"] = 600 };

        long chunkStart = 1_795_987_800;
        var p1 = GuideSchedulePlanner.PlanChunk(channels, chunkStart, d1, ratings);
        var p2 = GuideSchedulePlanner.PlanChunk(channels, chunkStart, d2, ratings);

        Assert.Equal(GuideSchedulePlanner.DefaultPassCount, p1.Passes.Count);
        Assert.NotEqual(p1.Signature, p2.Signature);
    }

    [Fact]
    public void PlanChunk_FormatsShowAndEpisodeTitlesWithoutDuplication()
    {
        var channels = new[] { MakeChannel("ch3", "Sitcoms", 3) };
        var durations = new Dictionary<string, double> { ["ep-1"] = 600, ["ep-2"] = 600 };
        var ratings = new Dictionary<string, string?>();
        var epNames = new Dictionary<string, string?>
        {
            ["ep-1"] = "The Contest",
            ["ep-2"] = "Test Show", // identical to show name -> should not duplicate
        };

        var plan = GuideSchedulePlanner.PlanChunk(
            channels,
            1_795_987_800,
            durations,
            ratings,
            passCount: 1,
            resolveEpisodeTitle: id => epNames.TryGetValue(id, out string? n) ? n : null);

        var slot = Assert.Single(plan.Passes[0].Slots);
        Assert.Contains("Test Show — The Contest", new[] { slot.CurrentTitle, slot.NextTitle });
        Assert.Contains("Test Show", new[] { slot.CurrentTitle, slot.NextTitle });
        Assert.DoesNotContain("Test Show — Test Show", new[] { slot.CurrentTitle, slot.NextTitle });
    }
}
