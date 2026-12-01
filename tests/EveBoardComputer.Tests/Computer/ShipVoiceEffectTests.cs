using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

public sealed class ShipVoiceEffectTests
{
    private const int Rate = 24000;

    [Theory]
    [InlineData(200, false)]
    [InlineData(160, true)]
    public void ImpulseHasADryPeakADelayedCopyAndAReverbTail(int highPass, bool deEss)
    {
        var input = new float[Rate];
        input[0] = 1;
        var pcm = ShipVoiceEffect.Render(input, Rate, highPass, deEss);

        Assert.Equal(ClipCache.Rate, pcm.Length);
        var peak = pcm.Max(sample => Math.Abs((int)sample));
        Assert.Equal((int)Math.Round(0.89 * short.MaxValue), peak);
        Assert.Contains(pcm[..100], sample => Math.Abs(sample) > 10_000);
        var delay = (int)(0.011 * ClipCache.Rate);
        Assert.Contains(pcm[delay..(delay + 100)], sample => Math.Abs(sample) > 2000);
        Assert.Contains(pcm[1000..3500], sample => Math.Abs(sample) > 100);
        Assert.All(pcm[^1000..], sample => Assert.InRange(sample, -1, 1));
    }

    [Fact]
    public void SilenceAndSteadyDcDoNotProduceSteadyOutput()
    {
        var silence = ShipVoiceEffect.Render(new float[100], Rate, 200, false);
        Assert.Equal(92, silence.Length);
        Assert.All(silence, sample => Assert.Equal(0, sample));

        var dc = Enumerable.Repeat(0.75f, Rate).ToArray();
        var pcm = ShipVoiceEffect.Render(dc, Rate, 160, true);
        Assert.Contains(pcm[..500], sample => Math.Abs(sample) > 1000);
        Assert.All(pcm[^1000..], sample => Assert.InRange(sample, -1, 1));
    }

    [Fact]
    public void TheSameInputIsDeterministicAndTheTwoPresetsDiffer()
    {
        var input = Enumerable.Range(0, Rate / 2)
            .Select(i => (float)(0.4 * Math.Sin(i * Math.Tau * 600 / Rate) + 0.6 * Math.Sin(i * Math.Tau * 6500 / Rate)))
            .ToArray();
        var george = ShipVoiceEffect.Render((float[])input.Clone(), Rate, 200, false);
        Assert.Equal(george, ShipVoiceEffect.Render((float[])input.Clone(), Rate, 200, false));
        Assert.NotEqual(george, ShipVoiceEffect.Render(input, Rate, 160, true));
    }
}
