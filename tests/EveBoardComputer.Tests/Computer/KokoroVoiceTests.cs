using System.Collections.Concurrent;
using EveBoardComputer.Computer;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Computer;

public sealed class KokoroVoiceTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("evebc-voice-test-");

    [Fact]
    public void MissingOrFailedModelUsesSystemSpeechImmediately()
    {
        var kokoro = new FakeSynthesizer();
        using var output = new VoiceOutput(NullLogger.Instance, _folder.FullName, kokoro);
        var systemCalls = 0;
        bool SystemSpeech() { systemCalls++; return true; }

        Assert.True(output.Speak("Scrambled.", "George", _ => throw new InvalidOperationException(), SystemSpeech, () => false));
        kokoro.Prepared.SetResult(false);
        Assert.True(output.Speak("Scrambled.", "George", _ => throw new InvalidOperationException(), SystemSpeech, () => false));
        Assert.Equal(2, systemCalls);
        Assert.True(kokoro.PrepareCalls > 0);
        Assert.Empty(kokoro.Calls);
        Assert.Empty(_folder.EnumerateFileSystemInfos());
    }

    [Fact]
    public void SystemVoiceNeverPreparesKokoro()
    {
        var kokoro = new FakeSynthesizer { IsReady = true };
        using var output = new VoiceOutput(NullLogger.Instance, _folder.FullName, kokoro);

        Assert.True(output.Speak("Scrambled.", "System", _ => throw new InvalidOperationException(), () => true, () => false));
        Assert.Equal(0, kokoro.PrepareCalls);
        Assert.Empty(kokoro.Calls);
    }

    [Fact]
    public void NeuralClipsAreSplicedAndCachedPerVoice()
    {
        var kokoro = new FakeSynthesizer { IsReady = true };
        using var output = new VoiceOutput(NullLogger.Instance, _folder.FullName, kokoro);
        const string line = "Scrambled. Hostile in Tama.";
        var systemCalls = 0;
        bool SystemSpeech() { systemCalls++; return true; }
        short[] Render(string voice)
        {
            short[]? result = null;
            Assert.True(output.Speak(line, voice, pcm => { result = pcm; return true; }, SystemSpeech, () => false));
            return Assert.IsType<short[]>(result);
        }

        Assert.Equal(new short[] { 26, 26 }, Render("George")[..2]);
        Assert.Equal(new short[] { 6, 6 }, Render("Nicole")[..2]);
        var repeated = Render("George");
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
        Assert.True(output.Speak("Hostile in Tama.", "Nicole", _ => false, () => true, () => false));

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
    public void FailedSynthesisFallsBackAndAnInterruptedLineStaysSilent()
    {
        var kokoro = new FakeSynthesizer { IsReady = true, FailSynthesis = true };
        using var output = new VoiceOutput(NullLogger.Instance, _folder.FullName, kokoro);
        var fallbackCalls = 0;
        bool SystemSpeech() { fallbackCalls++; return true; }

        Assert.True(output.Speak("Scrambled.", "George", _ => false, SystemSpeech, () => false));
        Assert.False(output.Speak("Scrambled.", "George", _ => false, SystemSpeech, () => true));
        Assert.Equal(1, fallbackCalls);
        Assert.Single(kokoro.Calls);
    }

    public void Dispose() => _folder.Delete(recursive: true);

    private sealed class FakeSynthesizer : IKokoroSynthesizer
    {
        public bool IsReady { get; set; }
        public bool FailSynthesis { get; init; }
        public int PrepareCalls { get; private set; }
        public ConcurrentQueue<(string Text, KokoroVoice Voice)> Calls { get; } = new();
        public TaskCompletionSource<bool> Prepared { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> PrepareAsync()
        {
            PrepareCalls++;
            return Prepared.Task;
        }

        public short[]? Synthesize(string text, KokoroVoice voice, CancellationToken stop)
        {
            Calls.Enqueue((text, voice));
            return FailSynthesis ? null : [(short)voice.Id, (short)voice.Id];
        }
    }
}
