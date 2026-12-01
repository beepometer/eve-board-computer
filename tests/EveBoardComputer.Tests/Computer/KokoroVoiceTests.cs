using System.Collections.Concurrent;
using System.Diagnostics;
using EveBoardComputer.Computer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Computer;

public sealed class KokoroVoiceTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("evebc-voice-test-");

    [Fact]
    public async Task MissingOrFailedModelUsesSystemSpeechImmediately()
    {
        var kokoro = new FakeSynthesizer();
        using var output = new VoiceOutput(NullLogger.Instance, _folder.FullName, kokoro);
        var systemCalls = 0;
        bool SystemSpeech() { systemCalls++; return true; }

        Assert.True(await output.SpeakAsync("Scrambled.", "George", _ => throw new InvalidOperationException(), SystemSpeech, () => false));
        kokoro.Prepared.SetResult(false);
        Assert.True(await output.SpeakAsync("Scrambled.", "George", _ => throw new InvalidOperationException(), SystemSpeech, () => false));
        Assert.Equal(2, systemCalls);
        Assert.True(kokoro.PrepareCalls > 0);
        Assert.Empty(kokoro.Calls);
        Assert.Empty(_folder.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task SystemVoiceNeverPreparesKokoro()
    {
        var kokoro = new FakeSynthesizer { IsReady = true };
        using var output = new VoiceOutput(NullLogger.Instance, _folder.FullName, kokoro);

        Assert.True(await output.SpeakAsync("Scrambled.", "System", _ => throw new InvalidOperationException(), () => true, () => false));
        Assert.Equal(0, kokoro.PrepareCalls);
        Assert.Empty(kokoro.Calls);
    }

    [Fact]
    public async Task NeuralClipsAreSplicedAndCachedPerVoice()
    {
        var kokoro = new FakeSynthesizer { IsReady = true };
        using var output = new VoiceOutput(NullLogger.Instance, _folder.FullName, kokoro);
        const string line = "Scrambled. Hostile in Tama.";
        var systemCalls = 0;
        bool SystemSpeech() { systemCalls++; return true; }
        async Task<short[]> Render(string voice)
        {
            short[]? result = null;
            Assert.True(await output.SpeakAsync(line, voice, pcm => { result = pcm; return true; }, SystemSpeech, () => false));
            return Assert.IsType<short[]>(result);
        }

        Assert.Equal(new short[] { 26, 26 }, (await Render("George"))[..2]);
        Assert.Equal(new short[] { 6, 6 }, (await Render("Nicole"))[..2]);
        var repeated = await Render("George");
        Assert.Equal(4 + ClipCache.Rate / 4, repeated.Length);
        Assert.All(repeated[2..^2], sample => Assert.Equal(0, sample));
        Assert.Equal(new short[] { 26, 26 }, repeated[^2..]);
        Assert.Equal(new[] { "Scrambled.", "Hostile in Tama.", "Hostile in Tama." },
            kokoro.Calls.Where(c => c.Voice == KokoroVoice.George).Select(c => c.Text));
        Assert.Equal(0, systemCalls);
    }

    [Fact]
    public async Task FixedClipsPreRenderWhenModelBecomesReady()
    {
        var kokoro = new FakeSynthesizer();
        using var output = new VoiceOutput(NullLogger.Instance, _folder.FullName, kokoro);
        Assert.True(await output.SpeakAsync("Hostile in Tama.", "Nicole", _ => false, () => true, () => false));

        kokoro.IsReady = true;
        kokoro.Prepared.SetResult(true);
        var cache = new ClipCache(_folder.FullName);
        var key = ClipCache.Key("kokoro-v1.0-int8", KokoroVoice.Nicole.Speaker, "ship");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cache.Has(key, ClipCache.Phrases[^1]))
            await Task.Delay(10, deadline.Token);

        Assert.Empty(cache.Missing(key));
        Assert.Equal(ClipCache.Phrases.Count, kokoro.Calls.Count);
        Assert.All(kokoro.Calls, call => Assert.Equal(KokoroVoice.Nicole, call.Voice));
    }

    [Fact]
    public async Task FailedSynthesisFallsBackAndAnInterruptedLineStaysSilent()
    {
        var kokoro = new FakeSynthesizer { IsReady = true, FailSynthesis = true };
        using var output = new VoiceOutput(NullLogger.Instance, _folder.FullName, kokoro);
        var fallbackCalls = 0;
        bool SystemSpeech() { fallbackCalls++; return true; }

        Assert.True(await output.SpeakAsync("Scrambled.", "George", _ => false, SystemSpeech, () => false));
        Assert.False(await output.SpeakAsync("Scrambled.", "George", _ => false, SystemSpeech, () => true));
        Assert.Equal(1, fallbackCalls);
        Assert.Single(kokoro.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PcmPlaybackFailureSpeaksTheWholeLineWithTheSystemVoice(bool throws)
    {
        var kokoro = new FakeSynthesizer { IsReady = true };
        using var output = new VoiceOutput(NullLogger.Instance, _folder.FullName, kokoro);
        var fallbackCalls = 0;
        Assert.True(await output.SpeakAsync("Scrambled. Hostile in Tama.", "George", _ =>
        {
            if (throws) throw new IOException("No space left on device");
            return false;
        }, () => { fallbackCalls++; return true; }, () => false));
        Assert.Equal(1, fallbackCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UrgentSpeechFallsBackWhileNativeWorkIsStillRunning(bool prerender)
    {
        using var synth = new KokoroSynthesizer(new ComputerOptions { DataPath = _folder.FullName },
            null!, NullLogger<KokoroSynthesizer>.Instance);
        using var releaseBatch = new ManualResetEventSlim();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cut = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackResult = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backgroundText = prerender ? ClipCache.Phrases[0] : "A lower priority line.";
        var kokoro = new FakeSynthesizer
        {
            IsReady = true,
            Generate = (text, voice, interrupted) => synth.Render(voice, interrupted, (callback, _) =>
            {
                if (text != backgroundText) return ([0.2f, 0.3f, 0.4f], ShipVoiceEffect.InputRate);
                entered.SetResult();
                releaseBatch.Wait(deadline.Token);
                callbackResult.SetResult(callback(IntPtr.Zero, 0, 0.5f, IntPtr.Zero));
                // A canceled result must be discarded before DSP.
                return ([0.3f], 42);
            })
        };
        using var output = new VoiceOutput(NullLogger.Instance, _folder.FullName, kokoro);
        Task<bool>? low = null;
        try
        {
            if (prerender)
            {
                kokoro.Prepared.SetResult(true);
                output.Prepare("George");
            }
            else
            {
                low = output.SpeakAsync(backgroundText, "George", _ => throw new InvalidOperationException(),
                    () => throw new InvalidOperationException(), () => false, cut.Token);
            }
            await entered.Task.WaitAsync(deadline.Token);
            cut.Cancel();
            if (low is not null) Assert.False(await low.WaitAsync(deadline.Token));

            var elapsed = Stopwatch.StartNew();
            var fallbackCalls = 0;
            Assert.True(await output.SpeakAsync("An urgent alert.", "George",
                _ => throw new InvalidOperationException(), () =>
                {
                    fallbackCalls++;
                    Assert.False(callbackResult.Task.IsCompleted);
                    return true;
                }, () => false).WaitAsync(deadline.Token));
            Assert.Equal(1, fallbackCalls);
            Assert.InRange(elapsed.ElapsedMilliseconds, 100, 1000);
            releaseBatch.Set();
            Assert.Equal(0, await callbackResult.Task.WaitAsync(deadline.Token));
        }
        finally { releaseBatch.Set(); }
    }

    [Fact]
    public async Task PreRenderRetriesAFailedPhraseWithoutAnotherAlert()
    {
        var time = new FakeTimeProvider();
        var failed = ClipCache.Phrases[0];
        var attempts = 0;
        var kokoro = new FakeSynthesizer
        {
            IsReady = true,
            Generate = (text, _, _) => text == failed && Interlocked.Increment(ref attempts) == 1 ? null : [26, 26]
        };
        kokoro.Prepared.SetResult(true);
        using var output = new VoiceOutput(NullLogger.Instance, _folder.FullName, kokoro, time);
        output.Prepare("George");
        var cache = new ClipCache(_folder.FullName);
        var key = ClipCache.Key("kokoro-v1.0-int8", KokoroVoice.George.Speaker, "ship");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cache.Has(key, ClipCache.Phrases[^1]))
            await Task.Delay(10, deadline.Token);
        Assert.Equal(new[] { failed }, cache.Missing(key));
        while (!cache.Has(key, failed))
        {
            time.Advance(TimeSpan.FromSeconds(30));
            await Task.Delay(10, deadline.Token);
        }
        Assert.Equal(2, attempts);
        Assert.Equal(ClipCache.Phrases.Count + 1, kokoro.Calls.Count);
    }

    public void Dispose() => _folder.Delete(recursive: true);

    private sealed class FakeSynthesizer : IKokoroSynthesizer
    {
        public bool IsReady { get; set; }
        public bool FailSynthesis { get; init; }
        public Func<string, KokoroVoice, Func<bool>, short[]?>? Generate { get; init; }
        public int PrepareCalls { get; private set; }
        public ConcurrentQueue<(string Text, KokoroVoice Voice)> Calls { get; } = new();
        public TaskCompletionSource<bool> Prepared { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> PrepareAsync()
        {
            PrepareCalls++;
            return Prepared.Task;
        }

        public short[]? Synthesize(string text, KokoroVoice voice, Func<bool> interrupted)
        {
            Calls.Enqueue((text, voice));
            return Generate is { } generate ? generate(text, voice, interrupted)
                : FailSynthesis ? null : [(short)voice.Id, (short)voice.Id];
        }
    }
}
