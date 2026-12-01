using System.Buffers;
using System.Numerics;

namespace EveBoardComputer.Computer;

internal static class ShipVoiceEffect
{
    internal const int InputRate = 24000;
    internal const double OutputPeak = 0.89;
    private const double Epsilon = 1e-9;
    // 22,050 / 24,000 reduces to 147 / 160.
    private const int OutputPhases = ClipCache.Rate / 150;
    private const int InputStep = InputRate / 150;
    private const int ResampleRadius = 32;
    private const int ResampleTaps = 2 * ResampleRadius;
    private static readonly double[] ResampleKernel = CreateResampleKernel();
    private static readonly double[] ImpulseResponse = CreateImpulseResponse();

    internal static void CompensateSherpaSpectrum(float[] audio)
    {
        // Sherpa's int8 export has less upper-mid and treble energy than the
        // reference Kokoro export. Correct the dry signal before the ship effect.
        var shelf = Biquad.HighShelf(1500, 3, InputRate);
        var presence = Biquad.PeakingEq(2500, 0.7, 3.5, InputRate);
        for (var i = 0; i < audio.Length; i++)
            audio[i] = (float)presence.Filter(shelf.Filter(audio[i]));
    }

    /// <summary>Process the owned synthesis buffer at its native rate, then convert to mono PCM.</summary>
    internal static short[] Render(float[] audio, int rate, int highPass, bool deEss)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(rate, InputRate);
        var length = (int)Math.Round(audio.Length * (double)ClipCache.Rate / rate);
        var pcm = new short[length];
        if (length == 0) return pcm;

        var band = new BandPass(highPass, 7500, rate);
        var presence = Biquad.Peak(3000, 1.2, rate);
        var deEsser = new BandPass(5000, 9000, rate);
        var peak = 0.0;
        for (var i = 0; i < audio.Length; i++)
        {
            if (!float.IsFinite(audio[i])) throw new InvalidDataException("Kokoro returned non-finite samples.");
            var y = band.Filter(audio[i]);
            y += 0.5 * presence.Filter(y);
            if (deEss) y -= 0.55 * deEsser.Filter(y);
            audio[i] = (float)y;
            peak = Math.Max(peak, Math.Abs(y));
        }
        if (peak == 0) return pcm;

        const double threshold = 0.25, ratio = 3;
        var decay = Math.Exp(-1 / (0.005 * rate));
        var envelope = 0.0;
        for (var i = 0; i < audio.Length; i++)
        {
            var y = audio[i] / peak;
            envelope = decay * envelope + (1 - decay) * Math.Abs(y);
            if (envelope > threshold)
                y *= (threshold + (envelope - threshold) / ratio) / (envelope + Epsilon);
            audio[i] = (float)y;
        }

        var delay = (int)(0.011 * rate);
        for (var i = audio.Length - 1; i >= delay; i--)
            audio[i] += 0.22f * audio[i - delay];
        ReverbAndSaturate(audio);

        ResampleToPcm(audio, pcm);
        return pcm;
    }

    private static void ResampleToPcm(float[] audio, short[] pcm)
    {
        var resampled = ArrayPool<double>.Shared.Rent(pcm.Length);
        try
        {
            var peak = 0.0;
            var index = 0;
            var phase = 0;
            for (var i = 0; i < pcm.Length; i++)
            {
                var first = index - ResampleRadius + 1;
                var start = Math.Max(first, 0);
                var end = Math.Min(first + ResampleTaps, audio.Length);
                var weights = phase * ResampleTaps + start - first;
                var sample = 0.0;
                for (var j = start; j < end; j++)
                    sample += audio[j] * ResampleKernel[weights++];

                resampled[i] = sample;
                peak = Math.Max(peak, Math.Abs(sample));
                phase += InputStep;
                index += phase / OutputPhases;
                phase %= OutputPhases;
            }
            if (peak == 0) return;

            var gain = OutputPeak * short.MaxValue / peak;
            for (var i = 0; i < pcm.Length; i++)
                pcm[i] = (short)Math.Round(gain * resampled[i]);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(resampled);
        }
    }

    private static double[] CreateResampleKernel()
    {
        // A Blackman-windowed sinc keeps the speech bands flat while rolling off
        // before the 11,025 Hz output Nyquist frequency.
        const double cutoff = 10400.0 / InputRate;
        var kernel = new double[OutputPhases * ResampleTaps];
        for (var phase = 0; phase < OutputPhases; phase++)
        {
            var weights = kernel.AsSpan(phase * ResampleTaps, ResampleTaps);
            var sum = 0.0;
            for (var tap = 0; tap < weights.Length; tap++)
            {
                var offset = tap - ResampleRadius + 1 - phase / (double)OutputPhases;
                var angle = Math.PI * offset / ResampleRadius;
                var window = 0.42 + 0.5 * Math.Cos(angle) + 0.08 * Math.Cos(2 * angle);
                var sinc = offset == 0 ? 2 * cutoff : Math.Sin(Math.Tau * cutoff * offset) / (Math.PI * offset);
                weights[tap] = window * sinc;
                sum += weights[tap];
            }
            for (var tap = 0; tap < weights.Length; tap++)
                weights[tap] /= sum;
        }
        return kernel;
    }

    private static void ReverbAndSaturate(float[] audio)
    {
        var irLength = ImpulseResponse.Length;
        var fftLength = (int)BitOperations.RoundUpToPowerOf2((uint)(audio.Length + irLength - 1));
        var pool = ArrayPool<Complex>.Shared;
        var fftBuffer = pool.Rent(fftLength);
        var irBuffer = pool.Rent(fftLength);
        try
        {
            var fft = fftBuffer.AsSpan(0, fftLength);
            var ir = irBuffer.AsSpan(0, fftLength);
            fft.Clear();
            ir.Clear();
            var dryPeak = 0.0;
            for (var i = 0; i < audio.Length; i++)
            {
                fft[i] = audio[i];
                dryPeak = Math.Max(dryPeak, Math.Abs(audio[i]));
            }

            for (var i = 0; i < irLength; i++) ir[i] = ImpulseResponse[i];
            Transform(fft, inverse: false);
            Transform(ir, inverse: false);
            for (var i = 0; i < fftLength; i++) fft[i] *= ir[i];
            Transform(fft, inverse: true);

            var wetPeak = 0.0;
            for (var i = 0; i < audio.Length; i++)
                wetPeak = Math.Max(wetPeak, Math.Abs(fft[i].Real));
            var wetGain = 0.12 / (wetPeak + Epsilon * fftLength);
            var dryGain = 1 / (dryPeak + Epsilon);
            var saturation = Math.Tanh(1.6);
            for (var i = 0; i < audio.Length; i++)
                audio[i] = (float)(Math.Tanh(1.6 * (audio[i] * dryGain + fft[i].Real * wetGain)) / saturation);
        }
        finally
        {
            pool.Return(irBuffer);
            pool.Return(fftBuffer);
        }
    }

    private static double[] CreateImpulseResponse()
    {
        // The 24 kHz reference's noise sequence, stored as little-endian floats:
        // np.random.default_rng(1).standard_normal(8400).astype('<f4').tofile('ShipVoiceNoise.f32')
        var ir = new double[(int)(0.35 * InputRate)];
        using var noise = new BinaryReader(typeof(ShipVoiceEffect).Assembly.GetManifestResourceStream("ship-voice-noise.f32")!);
        for (var i = 0; i < ir.Length; i++)
        {
            var sample = noise.ReadSingle();
            if (i >= (int)(0.02 * InputRate))
                ir[i] = sample * Math.Exp(-i / (0.07 * InputRate));
        }
        return ir;
    }

    // In-place radix-2 FFT. The inverse's scale cancels in wet peak normalization.
    private static void Transform(Span<Complex> data, bool inverse)
    {
        for (int i = 1, j = 0; i < data.Length; i++)
        {
            var bit = data.Length >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (data[i], data[j]) = (data[j], data[i]);
        }

        for (var half = 1; half < data.Length; half *= 2)
        {
            var root = Complex.FromPolarCoordinates(1, (inverse ? Math.PI : -Math.PI) / half);
            for (var start = 0; start < data.Length; start += 2 * half)
            {
                var rotation = Complex.One;
                for (var j = start; j < start + half; j++)
                {
                    var even = data[j];
                    var odd = data[j + half] * rotation;
                    data[j] = even + odd;
                    data[j + half] = even - odd;
                    rotation *= root;
                }
            }
        }
    }

    private struct BandPass
    {
        private Biquad _first;
        private Biquad _second;

        // Transform the pairs of a second-order Butterworth prototype to bandpass,
        // prewarping both edges for the bilinear transform. Each section has zeros at ±1.
        internal BandPass(double low, double high, int rate)
        {
            var lower = Math.Tan(Math.PI * low / rate);
            var upper = Math.Tan(Math.PI * high / rate);
            var width = upper - lower;
            var pole = new Complex(-1, 1) * (width / Math.Sqrt(2));
            var root = Complex.Sqrt(pole * pole - 4 * lower * upper);
            var a = (pole + root) / 2;
            var b = (pole - root) / 2;
            var denominator = ((1 - a) * (1 - b)).Magnitude;
            var gain = width / denominator;
            _first = Biquad.BandSection((1 + a) / (1 - a), gain);
            _second = Biquad.BandSection((1 + b) / (1 - b), gain);
        }

        internal double Filter(double x) => _second.Filter(_first.Filter(x));
    }

    // Direct form II transposed, with a0 normalized to 1.
    private struct Biquad(double b0, double b1, double b2, double a1, double a2)
    {
        private double _z1, _z2;

        internal static Biquad BandSection(Complex pole, double gain)
            => new(gain, 0, -gain, -2 * pole.Real, pole.Real * pole.Real + pole.Imaginary * pole.Imaginary);

        internal static Biquad Peak(double frequency, double q, int rate)
        {
            var w = Math.Tau * frequency / rate;
            var gain = 1 / (1 + Math.Tan(w / (2 * q)));
            return new(1 - gain, 0, gain - 1, -2 * gain * Math.Cos(w), 2 * gain - 1);
        }

        internal static Biquad HighShelf(double frequency, double decibels, int rate)
        {
            var gain = Math.Pow(10, decibels / 40);
            var w = Math.Tau * frequency / rate;
            var sum = gain + 1;
            var difference = gain - 1;
            var cosine = Math.Cos(w);
            var slope = Math.Sin(w) * Math.Sqrt(2 * gain);
            var a0 = sum - difference * cosine + slope;
            return new(gain * (sum + difference * cosine + slope) / a0,
                -2 * gain * (difference + sum * cosine) / a0,
                gain * (sum + difference * cosine - slope) / a0,
                2 * (difference - sum * cosine) / a0, (sum - difference * cosine - slope) / a0);
        }

        internal static Biquad PeakingEq(double frequency, double q, double decibels, int rate)
        {
            var gain = Math.Pow(10, decibels / 40);
            var w = Math.Tau * frequency / rate;
            var width = Math.Sin(w) / (2 * q);
            var middle = -2 * Math.Cos(w);
            var a0 = 1 + width / gain;
            return new((1 + width * gain) / a0, middle / a0, (1 - width * gain) / a0,
                middle / a0, (1 - width / gain) / a0);
        }

        internal double Filter(double x)
        {
            var y = b0 * x + _z1;
            _z1 = b1 * x - a1 * y + _z2;
            _z2 = b2 * x - a2 * y;
            return y;
        }
    }
}
