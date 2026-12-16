using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.ClassicTV.Schedule;

namespace Jellyfin.Plugin.ClassicTV.Guide;

/// <summary>Resolved now/next guide entry for a single channel at a scroll pass timestamp.</summary>
public sealed record GuideChannelSlot(
    string ChannelId,
    int ChannelNumber,
    string ChannelName,
    string CurrentItemId,
    string CurrentTitle,
    int MinutesRemaining,
    string NextItemId,
    string NextTitle,
    bool IsOffline);

/// <summary>All channel slots for a single vertical scroll pass inside a 15-minute chunk.</summary>
public sealed record GuidePassPlan(
    long PassTimeUnix,
    IReadOnlyList<GuideChannelSlot> Slots);

/// <summary>Complete pre-computed schedule plan and deterministic signature for a 900 s guide chunk.</summary>
public sealed record GuideChunkPlan(
    long ChunkStartUnix,
    int DurationSeconds,
    IReadOnlyList<ChannelConfig> Channels,
    IReadOnlyList<GuidePassPlan> Passes,
    string Signature);

/// <summary>
/// Pure schedule planner for the TV Guide channel.
/// Evaluates <see cref="ScheduleEngine"/> directly in memory using <see cref="DurationCache"/>
/// snapshots and computes deterministic SHA-256 signatures for chunk invalidation.
/// </summary>
public static class GuideSchedulePlanner
{
    public const string LayoutVersion = "v3-ep-polish";
    public const int DefaultPassCount = 16;

    /// <summary>
    /// Combines show title and episode title as <c>Show — Episode</c> without duplicating
    /// identical names (e.g. movies or specials where episode name == title).
    /// </summary>
    public static string FormatProgramTitle(string title, string? episodeTitle)
    {
        string ep = (episodeTitle ?? string.Empty).Trim();
        if (ep.Length > 0 && !string.Equals(ep, (title ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return $"{title} — {ep}";
        }
        return title ?? string.Empty;
    }

    /// <summary>
    /// Returns enabled, non-guide channels ordered by channel number (unassigned 0s last, then name).
    /// </summary>
    public static IReadOnlyList<ChannelConfig> FilterChannels(IEnumerable<ChannelConfig> channels) =>
        channels
            .Where(c => c.Enabled && !c.Guide)
            .OrderBy(c => c.Number > 0 ? 0 : 1)
            .ThenBy(c => c.Number > 0 ? c.Number : int.MaxValue)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Computes all scroll-pass slots and a deterministic SHA-256 signature for the chunk
    /// starting at <paramref name="chunkStartUnix"/>.
    /// </summary>
    public static GuideChunkPlan PlanChunk(
        IEnumerable<ChannelConfig> allChannels,
        long chunkStartUnix,
        IReadOnlyDictionary<string, double> durations,
        IReadOnlyDictionary<string, string?> ratings,
        int durationSeconds = GuideResolver.ChunkDurationSeconds,
        int passCount = DefaultPassCount,
        Func<string, string?>? resolveEpisodeTitle = null)
    {
        if (passCount < 1)
            passCount = 1;

        var epCache = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? CachedEpisodeTitle(string itemId)
        {
            if (resolveEpisodeTitle is null || string.IsNullOrWhiteSpace(itemId))
                return null;
            if (!epCache.TryGetValue(itemId, out string? ep))
            {
                ep = resolveEpisodeTitle(itemId);
                epCache[itemId] = ep;
            }
            return ep;
        }

        var channels = FilterChannels(allChannels);
        var prepared = channels
            .Select(ch =>
            {
                var pruned = ScheduleEngine.PruneMissingEpisodes(ch, durations);
                return ScheduleEngine.PruneByRating(pruned, ratings);
            })
            .ToList();

        double passStep = (double)durationSeconds / passCount;
        var passes = new List<GuidePassPlan>(passCount);

        for (int p = 0; p < passCount; p++)
        {
            long passTime = chunkStartUnix + (long)Math.Round(p * passStep);
            var slots = new List<GuideChannelSlot>(channels.Count);

            for (int c = 0; c < channels.Count; c++)
            {
                var ch = channels[c];
                var schedulable = prepared[c];

                if (!string.IsNullOrWhiteSpace(ch.MirrorUser))
                {
                    slots.Add(new GuideChannelSlot(
                        ch.Id,
                        ch.Number,
                        ch.Name,
                        string.Empty,
                        $"Mirror: {ch.MirrorUser}",
                        0,
                        string.Empty,
                        string.Empty,
                        IsOffline: false));
                    continue;
                }

                var cur = ScheduleEngine.ComputeSchedule(schedulable, passTime, durations);
                if (cur.IsOffline)
                {
                    slots.Add(new GuideChannelSlot(
                        ch.Id,
                        ch.Number,
                        ch.Name,
                        string.Empty,
                        "Off Air",
                        0,
                        string.Empty,
                        string.Empty,
                        IsOffline: true));
                    continue;
                }

                double remSec = Math.Max(0.0, cur.Duration - cur.StartOffset);
                int remMin = (int)Math.Ceiling(remSec / 60.0);
                long nextTime = passTime + (long)Math.Ceiling(Math.Max(1.0, remSec)) + 1;
                var next = ScheduleEngine.ComputeSchedule(schedulable, nextTime, durations);

                string curTitle = FormatProgramTitle(cur.Title, CachedEpisodeTitle(cur.JellyfinId));
                string nextTitle = next.IsOffline
                    ? "Off Air"
                    : FormatProgramTitle(next.Title, CachedEpisodeTitle(next.JellyfinId));

                slots.Add(new GuideChannelSlot(
                    ch.Id,
                    ch.Number,
                    ch.Name,
                    cur.JellyfinId,
                    curTitle,
                    remMin,
                    next.IsOffline ? string.Empty : next.JellyfinId,
                    nextTitle,
                    IsOffline: false));
            }

            passes.Add(new GuidePassPlan(passTime, slots));
        }

        string sig = ComputeSignature(channels, passes);
        return new GuideChunkPlan(chunkStartUnix, durationSeconds, channels, passes, sig);
    }

    internal static string ComputeSignature(
        IReadOnlyList<ChannelConfig> channels,
        IReadOnlyList<GuidePassPlan> passes)
    {
        var sb = new StringBuilder();
        sb.Append(LayoutVersion).Append('|');
        foreach (var ch in channels)
        {
            sb.Append(ch.Id).Append(':')
              .Append(ch.Number.ToString(CultureInfo.InvariantCulture)).Append(':')
              .Append(ch.Name).Append(';');
        }
        sb.Append('|');
        foreach (var pass in passes)
        {
            foreach (var s in pass.Slots)
            {
                sb.Append(s.ChannelId).Append('=')
                  .Append(s.CurrentItemId).Append('/')
                  .Append(s.NextItemId).Append(';');
            }
            sb.Append('#');
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexStringLower(hash);
    }
}
