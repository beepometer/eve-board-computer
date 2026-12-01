namespace EveBoardComputer.Computer;

public sealed partial class VoiceOutput
{
    private const int Rate = ClipCache.Rate;

    internal static short[] TrimSilence(short[] pcm, int threshold = 250)
    {
        var first = Array.FindIndex(pcm, s => Math.Abs((int)s) > threshold);
        if (first < 0) return pcm;
        var last = Array.FindLastIndex(pcm, s => Math.Abs((int)s) > threshold);
        var margin = Rate * 15 / 1000;
        var start = Math.Max(0, first - margin);
        var end = Math.Min(pcm.Length, last + 1 + margin);
        return pcm[start..end];
    }

    /// <summary>Pieces in order with a pause between them.</summary>
    internal static short[] Join(IReadOnlyList<short[]> parts, int gapMs)
    {
        var gap = Rate * gapMs / 1000;
        var result = new short[parts.Sum(p => p.Length) + gap * Math.Max(0, parts.Count - 1)];
        var pos = 0;
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0) pos += gap;
            parts[i].CopyTo(result, pos);
            pos += parts[i].Length;
        }
        return result;
    }

    private static short[] Scale(short[] pcm, double volume)
    {
        var result = new short[pcm.Length];
        for (var i = 0; i < pcm.Length; i++)
            result[i] = (short)Math.Clamp(pcm[i] * volume, short.MinValue, short.MaxValue);
        return result;
    }

    private static short[] FadeEdges(short[] pcm)
    {
        var fade = Math.Min(pcm.Length / 2, Rate / 200); // 5 ms: no clicks
        for (var i = 0; i < fade; i++)
        {
            var g = (double)i / fade;
            pcm[i] = (short)(pcm[i] * g);
            pcm[^(i + 1)] = (short)(pcm[^(i + 1)] * g);
        }
        return pcm;
    }

    internal static byte[] Wav(short[] pcm)
    {
        var dataBytes = pcm.Length * 2;
        var wav = new byte[44 + dataBytes];
        using var ms = new MemoryStream(wav);
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8);
        w.Write(36 + dataBytes);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(Rate);
        w.Write(Rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(dataBytes);
        w.Flush();
        Buffer.BlockCopy(pcm, 0, wav, 44, dataBytes);
        return wav;
    }

}
