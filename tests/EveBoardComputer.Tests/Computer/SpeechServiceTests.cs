using EveBoardComputer.Computer;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Computer;

public sealed class SpeechServiceTests
{
    [Fact]
    public void TrayMuteExpiresWithoutChangingSpeechPreferences()
    {
        using var settings = new SettingsStore(null);
        settings.Update(c => c.Voice = true);
        var time = new FakeTimeProvider();
        var speech = new SpeechService(settings, new ComputerOptions(), NullLogger<SpeechService>.Instance, time);

        speech.MuteAlertsFor(TimeSpan.FromMinutes(30));
        Assert.Equal(time.GetUtcNow().UtcDateTime.AddMinutes(30), speech.AlertsMutedUntil);
        Assert.True(speech.IsMuted);
        speech.ResumeSpeech();
        Assert.True(speech.IsMuted);

        time.Advance(TimeSpan.FromMinutes(30));
        Assert.Null(speech.AlertsMutedUntil);
        Assert.False(speech.IsMuted);
        speech.MuteAlertsFor(TimeSpan.FromMinutes(30));
        speech.ResumeAlerts();
        Assert.Null(speech.AlertsMutedUntil);
        Assert.True(settings.Current.Voice);
    }

    [Fact]
    public void TemporaryMute_ExpiresOrClearsWithoutChangingOptIn()
    {
        using var settings = new SettingsStore(null);
        var options = new ComputerOptions();
        var time = new FakeTimeProvider();
        var speech = new SpeechService(settings, options, NullLogger<SpeechService>.Instance, time);
        settings.Update(c => c.Voice = true);

        speech.MuteFor(TimeSpan.FromMinutes(10));
        Assert.True(speech.IsMuted);
        Assert.True(settings.Current.Voice);
        Assert.False(new SpeechService(settings, options, NullLogger<SpeechService>.Instance, time).IsMuted);

        settings.Update(c => c.Voice = false);
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.False(speech.IsMuted);
        Assert.False(settings.Current.Voice);

        speech.MuteFor(TimeSpan.FromMinutes(10));
        speech.ResumeSpeech();
        Assert.False(speech.IsMuted);
        Assert.False(settings.Current.Voice);
    }

    [Theory]
    [InlineData("tray")]
    [InlineData("computer")]
    public async Task DisabledAudioHasNoSessionAndReenablingStartsWithAnEmptyQueue(string host)
    {
        using var settings = new SettingsStore(null);
        Assert.False(settings.Current.Voice);
        Assert.False(settings.Current.Chimes);
        Assert.False(settings.Current.DuckEve);
        Assert.False(settings.Current.VoiceCommands);
        Assert.Equal(2, settings.Current.SpeakPriority);
        settings.Update(c => c.VoiceEngine = "piper");
        var options = new ComputerOptions { Host = host };
        var speech = new SpeechService(settings, options, NullLogger<SpeechService>.Instance);
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource<SpeechService.AudioSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = new TaskCompletionSource<SpeechService.AudioSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runs = 0;
        var playback = speech.RunAudioAsync(Run, stop.Token);
        try
        {
            Assert.False(started.Task.IsCompleted);
            Assert.Throws<ToolUserException>(() => speech.Say("Disabled."));
            speech.Enqueue(new("Disabled alert.", 2, "combat", DateTime.UtcNow));

            settings.Update(c => c.Voice = true);
            var first = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(first.Queue.Reader.TryPeek(out _));
            speech.Say("Queued before disable.");
            Assert.True(first.Queue.Reader.TryPeek(out _));

            settings.Update(c => c.Voice = false);
            await finishing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Throws<ToolUserException>(() => speech.Say("Disabled again."));
            settings.Update(c => c.Voice = true);
            var next = await restarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotSame(first, next);
            Assert.False(first.Queue.Reader.TryPeek(out _));
            Assert.False(next.Queue.Reader.TryPeek(out _));
        }
        finally
        {
            stop.Cancel();
            await playback.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task Run(SpeechService.AudioSession session, CancellationToken ct)
        {
            (Interlocked.Increment(ref runs) == 1 ? started : restarted).SetResult(session);
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { finishing.TrySetResult(); }
        }
    }

    [Fact]
    public async Task PlaybackRestoresVolumeWhenNotableSpeechIsDeferredAndExpires()
    {
        var now = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        var arbiter = new SpeechArbiter();
        arbiter.Add(new("Tackled.", 2, "combat", now), -1);
        arbiter.Add(new("Skill done.", 1, "skills", now), -1);
        var played = new List<string>();
        var ducked = false;

        await SpeechService.PlayBatchAsync(arbiter.Take(now.AddSeconds(1), inCombat: true), Play, Restore);
        Assert.Equal(1, arbiter.Pending);
        Assert.False(ducked);

        await SpeechService.PlayBatchAsync(arbiter.Take(now.AddMinutes(3), inCombat: true), Play, Restore);
        Assert.Equal(0, arbiter.Pending);
        Assert.Equal(["Tackled."], played);
        Assert.False(ducked);

        Task<bool> Play(string text, int _)
        {
            ducked = true;
            played.Add(text);
            return Task.FromResult(true);
        }
        void Restore() => ducked = false;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkerFailure_WaitsForSiblingToExitBeforeReportingFailure(bool intakeFails)
    {
        var siblingStopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var letSiblingExit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("Worker failed");
        var workers = intakeFails
            ? SpeechService.RunWorkersAsync(Fail, Wait, CancellationToken.None)
            : SpeechService.RunWorkersAsync(Wait, Fail, CancellationToken.None);

        try
        {
            await siblingStopping.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(workers.IsCompleted);
        }
        finally
        {
            letSiblingExit.TrySetResult();
        }
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => workers));

        Task Fail(CancellationToken _) => throw failure;
        async Task Wait(CancellationToken stop)
        {
            try { await Task.Delay(Timeout.Infinite, stop); }
            finally
            {
                siblingStopping.TrySetResult();
                await letSiblingExit.Task;
            }
        }
    }
}
