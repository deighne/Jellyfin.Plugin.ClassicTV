using System.Reflection;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Jellyfin.Plugin.ClassicTV.Guide;

/// <summary>
/// Renders Prevue-style 1280x720 RGB24 video frames (stationary 1/3 header + scrolling 2/3 grid)
/// using SixLabors.ImageSharp and embedded TrueType fonts.
/// </summary>
public sealed class GuideFrameRenderer
{
    public const int Width = 1280;
    public const int Height = 720;
    public const int Fps = 30;
    public const int HeaderHeight = 240;
    public const int ColumnBarHeight = 36;
    public const int ViewportHeight = Height - HeaderHeight - ColumnBarHeight; // 444
    public const int RowHeight = 88;
    public const double ScrollPxPerFrame = 1.0; // 30 px/s integer step (no interlace judder)
    public const int RowStrideBytes = Width * 3;
    public const int ViewportBytes = Width * ViewportHeight * 3;

    private static readonly Color NavyBg = Color.ParseHex("#0A1931");
    private static readonly Color RowAltBg = Color.ParseHex("#10213D");
    private static readonly Color HeaderBg = Color.ParseHex("#071124");
    private static readonly Color CardBg = Color.ParseHex("#122645");
    private static readonly Color ColumnBarBg = Color.ParseHex("#18325C");
    private static readonly Color GoldText = Color.ParseHex("#FFD700");
    private static readonly Color WhiteText = Color.ParseHex("#FFFFFF");
    private static readonly Color CyanText = Color.ParseHex("#93C5FD");
    private static readonly Color MutedText = Color.ParseHex("#94A3B8");

    private readonly FontFamily _regularFamily;
    private readonly FontFamily _boldFamily;
    private readonly Dictionary<string, byte[]?> _thumbCache = new(StringComparer.Ordinal);
    private readonly TimeZoneInfo _localTz;

    public GuideFrameRenderer()
    {
        var collection = new FontCollection();
        _regularFamily = LoadEmbeddedFont(collection, "Arial.ttf");
        _boldFamily = LoadEmbeddedFont(collection, "Arial-Bold.ttf");
        try
        {
            _localTz = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
        }
        catch
        {
            _localTz = TimeZoneInfo.Local;
        }
    }

    private static FontFamily LoadEmbeddedFont(FontCollection collection, string fileName)
    {
        var asm = Assembly.GetExecutingAssembly();
        string? resName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));
        if (resName is null)
            throw new InvalidOperationException($"Embedded font resource '{fileName}' not found.");

        using Stream? stream = asm.GetManifestResourceStream(resName);
        if (stream is null)
            throw new InvalidOperationException($"Failed to open embedded font '{resName}'.");

        return collection.Add(stream);
    }

    /// <summary>
    /// Renders the stationary top 1/3 header + column bar (<c>1280 x 276</c>) as RGB24 bytes.
    /// </summary>
    public byte[] RenderTopRegionRgb24(
        long wallTimeUnix,
        GuidePassPlan pass,
        int featuredChannelIndex,
        Func<string, string?>? resolveImagePath = null)
    {
        int totalH = HeaderHeight + ColumnBarHeight;
        using var img = new Image<Rgb24>(Width, totalH, HeaderBg);

        var localDt = TimeZoneInfo.ConvertTimeFromUtc(
            DateTimeOffset.FromUnixTimeSeconds(wallTimeUnix).UtcDateTime,
            _localTz);
        string clockText = localDt.ToString("ddd MMM d  h:mm tt").ToUpperInvariant();

        var titleFont = _boldFamily.CreateFont(26);
        var clockFont = _boldFamily.CreateFont(21);
        var cardTitleFont = _boldFamily.CreateFont(24);
        var cardSubFont = _regularFamily.CreateFont(18);
        var cardLabelFont = _boldFamily.CreateFont(17);
        var colFont = _boldFamily.CreateFont(16);

        float clockW = TextMeasurer.MeasureSize(clockText, new TextOptions(clockFont)).Width;
        float clockX = Math.Max(680f, Width - 28f - clockW);

        img.Mutate(ctx =>
        {
            // Clean borderless top bar
            ctx.DrawText("CLASSIC TV", titleFont, GoldText, new PointF(28, 22));
            ctx.DrawText("TV GUIDE", titleFont, WhiteText, new PointF(206, 22));
            ctx.DrawText(clockText, clockFont, GoldText, new PointF(clockX, 25));

            // Borderless featured card with subtle gold left accent bar
            ctx.Fill(CardBg, new RectangleF(24, 68, Width - 48, 152));
            ctx.Fill(GoldText, new RectangleF(24, 68, 4, 152));

            if (pass.Slots.Count > 0)
            {
                var feat = pass.Slots[Math.Abs(featuredChannelIndex) % pass.Slots.Count];
                byte[]? thumbRgb = GetThumbRgb24(feat.CurrentItemId, 224, 126, resolveImagePath);
                if (thumbRgb is not null)
                {
                    using var thumbImg = Image.LoadPixelData<Rgb24>(thumbRgb, 224, 126);
                    ctx.DrawImage(thumbImg, new Point(42, 81), 1f);
                }
                else
                {
                    ctx.Fill(NavyBg, new RectangleF(42, 81, 224, 126));
                }

                string chLabel = feat.ChannelNumber > 0 ? $"CH {feat.ChannelNumber:D2}" : "CH --";
                ctx.DrawText($"NOW AIRING ON {chLabel} — {feat.ChannelName.ToUpperInvariant()}", cardLabelFont, GoldText, new PointF(288, 84));
                ctx.DrawText(Truncate(feat.CurrentTitle, 52), cardTitleFont, WhiteText, new PointF(288, 114));

                string remText = feat.MinutesRemaining > 0 ? $"{feat.MinutesRemaining}m left" : string.Empty;
                string nextLine = string.IsNullOrWhiteSpace(feat.NextTitle)
                    ? (string.IsNullOrEmpty(remText) ? "Live" : remText)
                    : (string.IsNullOrEmpty(remText)
                        ? $"Next: {Truncate(feat.NextTitle, 56)}"
                        : $"Next: {Truncate(feat.NextTitle, 48)}  •  {remText}");
                ctx.DrawText(nextLine, cardSubFont, CyanText, new PointF(288, 158));
            }

            // Column bar at y = 240..276
            ctx.Fill(ColumnBarBg, new RectangleF(0, HeaderHeight, Width, ColumnBarHeight));
            ctx.DrawText("CH", colFont, GoldText, new PointF(32, HeaderHeight + 9));
            ctx.DrawText("CHANNEL", colFont, GoldText, new PointF(92, HeaderHeight + 9));
            ctx.DrawText("NOW PLAYING / UP NEXT", colFont, GoldText, new PointF(450, HeaderHeight + 9));
        });

        byte[] bytes = new byte[Width * totalH * 3];
        img.CopyPixelDataTo(bytes);
        return bytes;
    }

    /// <summary>
    /// Renders a doubled vertical scroll strip (<c>1280 x (2 * channels * RowHeight)</c>) as RGB24 bytes
    /// so any frame offset wraps seamlessly without modulo tearing.
    /// </summary>
    public byte[] RenderDoubledScrollStripRgb24(
        GuidePassPlan pass,
        Func<string, string?>? resolveImagePath = null)
    {
        int rowCount = Math.Max(6, pass.Slots.Count);
        int singleHeight = rowCount * RowHeight;
        using var strip = new Image<Rgb24>(Width, singleHeight, NavyBg);

        var badgeFont = _boldFamily.CreateFont(26);
        var chNameFont = _boldFamily.CreateFont(19);
        var titleFont = _boldFamily.CreateFont(21);
        var subFont = _regularFamily.CreateFont(17);

        strip.Mutate(ctx =>
        {
            for (int i = 0; i < pass.Slots.Count; i++)
            {
                var slot = pass.Slots[i];
                int y = i * RowHeight;
                if (i % 2 == 1)
                    ctx.Fill(RowAltBg, new RectangleF(0, y, Width, RowHeight));

                // Borderless channel number + name
                string numStr = slot.ChannelNumber > 0 ? slot.ChannelNumber.ToString("D2") : "--";
                ctx.DrawText(numStr, badgeFont, GoldText, new PointF(32, y + 29));
                ctx.DrawText(Truncate(slot.ChannelName.ToUpperInvariant(), 16), chNameFont, WhiteText, new PointF(92, y + 32));

                // Borderless 112x63 (16:9) thumbnail
                byte[]? thumbRgb = GetThumbRgb24(slot.CurrentItemId, 112, 63, resolveImagePath);
                if (thumbRgb is not null)
                {
                    using var thumbImg = Image.LoadPixelData<Rgb24>(thumbRgb, 112, 63);
                    ctx.DrawImage(thumbImg, new Point(318, y + 12), 1f);
                }
                else
                {
                    ctx.Fill(CardBg, new RectangleF(318, y + 12, 112, 63));
                }

                // Current Show — Episode + right-aligned time left + Next Up
                ctx.DrawText(Truncate(slot.CurrentTitle, 46), titleFont, WhiteText, new PointF(450, y + 15));
                if (slot.MinutesRemaining > 0)
                {
                    string remStr = $"{slot.MinutesRemaining}m left";
                    float remW = TextMeasurer.MeasureSize(remStr, new TextOptions(subFont)).Width;
                    ctx.DrawText(remStr, subFont, GoldText, new PointF(Width - 28f - remW, y + 18));
                }
                string nextText = string.IsNullOrWhiteSpace(slot.NextTitle) ? string.Empty : $"Next: {Truncate(slot.NextTitle, 56)}";
                if (!string.IsNullOrEmpty(nextText))
                {
                    ctx.DrawText(nextText, subFont, CyanText, new PointF(450, y + 49));
                }
            }
        });

        int singleBytes = Width * singleHeight * 3;
        byte[] doubled = new byte[singleBytes * 2];
        strip.CopyPixelDataTo(doubled.AsSpan(0, singleBytes));
        Buffer.BlockCopy(doubled, 0, doubled, singleBytes, singleBytes);
        return doubled;
    }

    /// <summary>
    /// Copies the stationary top region and the current viewport slice of the doubled scroll strip
    /// into <paramref name="frameOutput"/> (<c>1280 * 720 * 3</c> bytes).
    /// </summary>
    public static void ComposeFrame(
        ReadOnlySpan<byte> topRegionRgb,
        ReadOnlySpan<byte> doubledStripRgb,
        int singleStripHeight,
        int frameIndex,
        Span<byte> frameOutput)
    {
        topRegionRgb.CopyTo(frameOutput);
        int yOff = (int)(frameIndex * ScrollPxPerFrame) % Math.Max(1, singleStripHeight);
        int startByte = yOff * RowStrideBytes;
        doubledStripRgb.Slice(startByte, ViewportBytes).CopyTo(frameOutput.Slice(topRegionRgb.Length));
    }

    private byte[]? GetThumbRgb24(string itemId, int targetW, int targetH, Func<string, string?>? resolveImagePath)
    {
        if (string.IsNullOrWhiteSpace(itemId) || resolveImagePath is null)
            return null;

        string key = $"{itemId}:{targetW}x{targetH}";
        if (_thumbCache.TryGetValue(key, out byte[]? cached))
            return cached;

        byte[]? result = null;
        try
        {
            string? path = resolveImagePath(itemId);
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                using var loaded = Image.Load<Rgb24>(path);
                loaded.Mutate(ctx => ctx.Resize(new ResizeOptions
                {
                    Size = new Size(targetW, targetH),
                    Mode = ResizeMode.Crop,
                }));
                result = new byte[targetW * targetH * 3];
                loaded.CopyPixelDataTo(result);
            }
        }
        catch
        {
            result = null;
        }

        if (_thumbCache.Count > 512)
            _thumbCache.Clear();
        _thumbCache[key] = result;
        return result;
    }

    private static string Truncate(string text, int maxLen)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLen)
            return text;
        return text[..(maxLen - 1)] + "…";
    }
}
