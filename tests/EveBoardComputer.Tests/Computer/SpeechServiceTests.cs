using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

public sealed class SpeechServiceTests
{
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
