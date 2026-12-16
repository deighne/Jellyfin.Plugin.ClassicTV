using System.Buffers.Binary;

namespace Jellyfin.Plugin.ClassicTV.Guide;

/// <summary>
/// Resolves or synthesizes the smooth-jazz background audio track for TV Guide chunks.
/// </summary>
public static class GuideAudioProvider
{
    private const int SampleRate = 44100;
    private const int Channels = 2;
    private const int BitsPerSample = 16;

    /// <summary>
    /// Returns an existing audio file in <paramref name="audioDir"/> if present,
    /// otherwise writes a 60-second synthesized smooth-jazz WAV loop.
    /// </summary>
    public static string EnsureAudioFile(string audioDir, int synthDurationSeconds = 60)
    {
        Directory.CreateDirectory(audioDir);

        foreach (string ext in new[] { "*.mp3", "*.m4a", "*.wav", "*.flac", "*.ogg" })
        {
            var existing = Directory.EnumerateFiles(audioDir, ext)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(p => new FileInfo(p).Length > 10_000);
            if (existing is not null)
                return existing;
        }

        string synthPath = Path.Combine(audioDir, "synthesized_smooth_jazz_60s.wav");
        if (File.Exists(synthPath) && new FileInfo(synthPath).Length > 100_000)
            return synthPath;

        string tmpPath = synthPath + ".tmp";
        WriteSmoothJazzWav(tmpPath, Math.Max(5, synthDurationSeconds));
        File.Move(tmpPath, synthPath, overwrite: true);
        return synthPath;
    }

    private static void WriteSmoothJazzWav(string path, int durationSeconds)
    {
        int totalSamples = SampleRate * durationSeconds;
        int dataBytes = totalSamples * Channels * (BitsPerSample / 8);

        // Warm 4-bar Rhodes-like chord progression (Fmaj7 -> Em7 -> Dm7 -> Cmaj7)
        double[][] chords =
        [
            [174.61, 220.00, 261.63, 329.63], // Fmaj7
            [164.81, 196.00, 246.94, 293.66], // Em7
            [146.83, 174.61, 220.00, 261.63], // Dm7
            [130.81, 164.81, 196.00, 246.94], // Cmaj7
        ];

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        Span<byte> header = stackalloc byte[44];
        "RIFF"u8.CopyTo(header[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..8], 36 + dataBytes);
        "WAVE"u8.CopyTo(header[8..12]);
        "fmt "u8.CopyTo(header[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(header[20..22], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(header[22..24], Channels);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..28], SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header[28..32], SampleRate * Channels * (BitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(header[32..34], Channels * (BitsPerSample / 8));
        BinaryPrimitives.WriteInt16LittleEndian(header[34..36], BitsPerSample);
        "data"u8.CopyTo(header[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(header[40..44], dataBytes);
        fs.Write(header);

        byte[] buffer = new byte[4096 * Channels * 2];
        int bufPos = 0;

        for (int i = 0; i < totalSamples; i++)
        {
            double t = (double)i / SampleRate;
            int bar = (int)(t / 3.75) % chords.Length;
            double barT = t % 3.75;
            double env = Math.Min(1.0, barT / 0.08) * Math.Exp(-barT * 0.35);

            double sample = 0.0;
            foreach (double freq in chords[bar])
            {
                sample += Math.Sin(2.0 * Math.PI * freq * t) * 0.14;
                sample += Math.Sin(2.0 * Math.PI * freq * 2.0 * t) * 0.03 * Math.Exp(-barT * 1.4);
            }

            // Soft bass root
            sample += Math.Sin(2.0 * Math.PI * (chords[bar][0] * 0.5) * t) * 0.16;

            // Gentle loop boundary fade (first/last 0.25s)
            double loopFade = 1.0;
            if (t < 0.25) loopFade = t / 0.25;
            else if (t > durationSeconds - 0.25) loopFade = (durationSeconds - t) / 0.25;

            double l = Math.Clamp(sample * env * loopFade * 0.65, -0.95, 0.95);
            double r = Math.Clamp(sample * env * loopFade * 0.62, -0.95, 0.95);

            short sl = (short)(l * short.MaxValue);
            short sr = (short)(r * short.MaxValue);

            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(bufPos, 2), sl);
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(bufPos + 2, 2), sr);
            bufPos += 4;

            if (bufPos == buffer.Length)
            {
                fs.Write(buffer, 0, bufPos);
                bufPos = 0;
            }
        }

        if (bufPos > 0)
            fs.Write(buffer, 0, bufPos);
    }
}
