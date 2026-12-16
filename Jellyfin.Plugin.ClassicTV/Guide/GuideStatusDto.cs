using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.ClassicTV.Guide;

/// <summary>Live status snapshot of the integrated TV Guide renderer and chunk cache.</summary>
public sealed record GuideStatusDto(
    [property: JsonPropertyName("cacheDir")] string CacheDir,
    [property: JsonPropertyName("currentChunkId")] string CurrentChunkId,
    [property: JsonPropertyName("activeChunkReady")] bool ActiveChunkReady,
    [property: JsonPropertyName("isFallback")] bool IsFallback,
    [property: JsonPropertyName("fallbackAgeSeconds")] long FallbackAgeSeconds,
    [property: JsonPropertyName("renderingInProgress")] bool RenderingInProgress,
    [property: JsonPropertyName("renderingChunkId")] string? RenderingChunkId,
    [property: JsonPropertyName("chunksTotal")] int ChunksTotal,
    [property: JsonPropertyName("forwardChunks")] int ForwardChunks,
    [property: JsonPropertyName("targetChunks")] int TargetChunks,
    [property: JsonPropertyName("forwardHours")] double ForwardHours,
    [property: JsonPropertyName("totalSizeMb")] double TotalSizeMb,
    [property: JsonPropertyName("lastRenderSeconds")] double? LastRenderSeconds,
    [property: JsonPropertyName("lastError")] string? LastError);
