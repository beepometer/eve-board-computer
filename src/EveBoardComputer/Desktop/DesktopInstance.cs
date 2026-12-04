using System.IO.Pipes;

namespace EveBoardComputer.Desktop;

internal static class DesktopInstance
{
    // The Windows mutex and auto-reset event are also used by the default WinForms host.
    internal static int Run(string name, Action show, Func<int> start)
    {
        using var single = new Mutex(true, OperatingSystem.IsWindows() ? @"Local\" + name + "Tray"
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

        using var stop = new CancellationTokenSource();
        var listener = signal is null ? ListenAsync(pipe, show, stop.Token) : Task.CompletedTask;
        var wait = signal is null ? null : ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => show(), null, -1, false);
        try
        {
            return start();
        }
        finally
        {
            wait?.Unregister(null);
            stop.Cancel();
            listener.GetAwaiter().GetResult();
        }
    }

    private static async Task ListenAsync(string pipe, Action show, CancellationToken stop)
    {
        try
        {
            using var server = new NamedPipeServerStream(pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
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
