using EveBoardComputer.Computer;
using Microsoft.Extensions.Logging.Abstractions;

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
    public void Wav_RoundTrips_AndPiperOutputIsReadOnlyWhenComplete()
    {
        short[] pcm = [0, 100, -100, 2000];
        var wav = VoiceOutput.Wav(pcm);

        Assert.Equal(pcm, VoiceOutput.ReadWavMono16(wav));
        Assert.True(PiperProcess.WavComplete(wav));
        Assert.False(PiperProcess.WavComplete(wav[..^2])); // Piper still writing
    }

    [Fact]
    public void VoiceSpec_KeyFollowsTheSettings()
    {
        var hazel = new VoiceOutput.VoiceSpec("windows", "Microsoft Hazel", 0);
        Assert.Equal(ClipCache.Key("windows", "Microsoft Hazel", 0), hazel.Key);
        Assert.NotEqual(hazel.Key, (hazel with { Rate = 1 }).Key);
        Assert.Equal("1.05", hazel.LengthScale);
        Assert.Equal("0.8", new VoiceOutput.VoiceSpec("piper", "en_GB-alan-medium", 10).LengthScale);
    }

    [Fact]
    public void Resolve_FallsBackToWindowsWhenPiperIsMissing()
    {
        var folder = Path.Combine(Path.GetTempPath(), "evebc-nopiper-" + Guid.NewGuid().ToString("N"));
        using var voice = new VoiceOutput(NullLogger.Instance, Path.Combine(folder, "clips"));

        var spec = voice.Resolve(new ComputerConfig { VoiceEngine = "piper", PiperPath = folder, PiperVoice = "en_GB-alan-medium" });

        Assert.Equal("windows", spec!.Engine);
    }
}
