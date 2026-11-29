using EveBoardComputer.Computer;

namespace EveBoardComputer.Tests.Computer;

public sealed class SpeechServiceTests
{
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
