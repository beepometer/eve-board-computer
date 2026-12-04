using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using EveBoardComputer.Setup;

namespace EveBoardComputer.Desktop;

internal sealed class MacDesktopAlerts : IDesktopAlerts
{
    private delegate void Response(long token, int result);
    private static readonly ConcurrentDictionary<long, (Action? Invoke, TaskCompletionSource End)> Pending = new();
    private static readonly Response Callback = (token, result) =>
    {
        if (Pending.TryGetValue(token, out var entry))
        {
            if (result < 0) entry.End.TrySetException(new UnauthorizedAccessException("Notifications unavailable"));
            else entry.Invoke?.Invoke();
        }
    };
    private static long _next = DateTime.UtcNow.Ticks;

    public async Task ShowAsync(BoardNotice notice, Action invoke, CancellationToken stop)
    {
        var token = Interlocked.Increment(ref _next);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending[token] = (notice.Button is null ? null : invoke, end);
        try
        {
            Notify(token, notice.Title, notice.NativeBody, notice.Button, Callback);
            await end.Task.WaitAsync(stop);
        }
        finally
        {
            Pending.TryRemove(token, out _);
            Remove(token);
        }
    }

    [DllImport(MacBoard.Library, EntryPoint = "ebc_notify")]
    private static extern void Notify(long token, string title, string body, string? button, Response callback);
    [DllImport(MacBoard.Library, EntryPoint = "ebc_remove")] private static extern void Remove(long token);
}
