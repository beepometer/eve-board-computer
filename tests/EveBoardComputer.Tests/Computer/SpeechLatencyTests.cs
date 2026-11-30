using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

/// <summary>Pure parts of the fast urgent speech path (no audio is played).</summary>
public sealed class SpeechLatencyTests
{
    [Fact]
    public void TrimSilence_KeepsASmallMargin()
    {
        var pcm = new short[22050];
        for (var i = 5000; i < 6000; i++) pcm[i] = 1000;

        var trimmed = VoiceOutput.TrimSilence(pcm);

        var margin = 22050 * 15 / 1000;
        Assert.Equal(1000 + 2 * margin, trimmed.Length);
        Assert.Equal(new short[10], VoiceOutput.TrimSilence(new short[10])); // all quiet: unchanged
    }

    [Fact]
    public void Join_PutsAPauseBetweenPieces()
    {
        var joined = VoiceOutput.Join([[1, 1], [2]], gapMs: 10);

        Assert.Equal(2 + 220 + 1, joined.Length);
        Assert.Equal(1, joined[1]);
        Assert.Equal(0, joined[100]);
        Assert.Equal(2, joined[^1]);
    }

    [Fact]
    public void Wav_EncodesMonoPcmForWindowsPlayback()
    {
        short[] pcm = [0, 100, -100, 2000];
        var wav = VoiceOutput.Wav(pcm);

        Assert.Equal("RIFF"u8.ToArray(), wav[..4]);
        Assert.Equal("data"u8.ToArray(), wav[36..40]);
        Assert.Equal(ClipCache.Rate, BitConverter.ToInt32(wav, 24));
        Assert.Equal(pcm.Length * 2, BitConverter.ToInt32(wav, 40));
        Assert.Equal(pcm, Enumerable.Range(0, pcm.Length).Select(i => BitConverter.ToInt16(wav, 44 + i * 2)));
    }
}
