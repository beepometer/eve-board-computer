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

    [Theory]
    // SciPy reference effect, resample_poly(y, 147, 160), then welch(y, 22050, nperseg=2048).
    [InlineData(200, false, 0.385574)]
    [InlineData(160, true, 0.439991)]
    public void PresenceBandShareMatchesScipyReference(int highPass, bool deEss, double expected)
    {
        var input = new float[Rate];
        for (var i = 0; i < input.Length; i++)
        {
            var t = Math.Tau * i / Rate;
            var envelope = 0.65 + 0.35 * Math.Sin(3 * t);
            input[i] = (float)(envelope * (0.44 * Math.Sin(220 * t) + 0.30 * Math.Sin(740 * t)
                + 0.20 * Math.Sin(3000 * t) + 0.22 * Math.Sin(4300 * t) + 0.32 * Math.Sin(6400 * t)));
        }

        var pcm = ShipVoiceEffect.Render(input, Rate, highPass, deEss);
        var presence = PresenceBandShare(pcm);
        Assert.InRange(presence, expected - 0.003, expected + 0.003);
    }

    private static double PresenceBandShare(short[] pcm)
    {
        const int size = 2048;
        var firstBin = (int)Math.Ceiling(2000.0 * size / ClipCache.Rate);
        var endBin = (int)Math.Ceiling(5000.0 * size / ClipCache.Rate);
        var window = Enumerable.Range(0, size).Select(i => 0.5 - 0.5 * Math.Cos(Math.Tau * i / size)).ToArray();
        var windowed = new double[size];
        var bandPower = 0.0;
        var totalPower = 0.0;
        for (var offset = 0; offset + size <= pcm.Length; offset += size / 2)
        {
            var mean = 0.0;
            for (var i = 0; i < size; i++) mean += pcm[offset + i];
            mean /= size;
            for (var i = 0; i < size; i++)
            {
                var sample = (pcm[offset + i] - mean) * window[i];
                windowed[i] = sample;
                totalPower += size * sample * sample; // Parseval's theorem.
            }

            // Goertzel recurrence for each DFT bin in the band. Double the power
            // to count both the positive and negative frequencies of the real signal.
            for (var bin = firstBin; bin < endBin; bin++)
            {
                var coefficient = 2 * Math.Cos(Math.Tau * bin / size);
                var previous = 0.0;
                var beforePrevious = 0.0;
                foreach (var sample in windowed)
                {
                    var next = sample + coefficient * previous - beforePrevious;
                    beforePrevious = previous;
                    previous = next;
                }
                bandPower += 2 * (previous * previous + beforePrevious * beforePrevious
                    - coefficient * previous * beforePrevious);
            }
        }
        return bandPower / totalPower;
    }
}
