using System.IO.Pipes;

namespace EveBoardComputer.Desktop;

internal static class DesktopInstance
{
    internal static int Run(string name, Action show, Func<Action, int> start)
    {
        using var single = new Mutex(true, OperatingSystem.IsWindows() ? @"Local\" + name + "Desktop"
            : $"{name}Desktop-{Environment.UserName}", out var first);
        var pipe = $"{name}-desktop-{Environment.UserName}";
        using var signal = OperatingSystem.IsWindows()
            ? new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\" + name + "Show") : null;
        if (!first)
        {
            if (signal is not null) signal.Set();
            else
            {
                using var client = new NamedPipeClientStream(".", pipe, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                client.Connect(5000);
            }
            return 0;
        }

        // Let the OS queue activations during startup. Call show only once Avalonia is ready.
        using var server = signal is null ? new NamedPipeServerStream(pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly) : null;
        using var stop = new CancellationTokenSource();
        var listener = Task.CompletedTask;
        RegisteredWaitHandle? wait = null;
        try
        {
            return start(() =>
            {
                if (server is not null) listener = ListenAsync(server, show, stop.Token);
                else wait = ThreadPool.RegisterWaitForSingleObject(signal!, (_, _) => show(), null, -1, false);
            });
        }
        finally
        {
            wait?.Unregister(null);
            stop.Cancel();
            listener.GetAwaiter().GetResult();
        }
    }

    private static async Task ListenAsync(NamedPipeServerStream server, Action show, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                server.Disconnect();
                show();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}
