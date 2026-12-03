using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Setup;

internal sealed class McpDataSetup(IServiceProvider services, IHostApplicationLifetime lifetime, ILogger<McpDataSetup> logger)
{
    private readonly object _gate = new();
    private Task? _download;

    internal static Action? DownloadStarter(IServiceProvider services)
        => services.GetService<McpDataSetup>() is { } setup ? setup.Start : null;

    private void Start()
    {
        var stop = lifetime.ApplicationStopping;
        lock (_gate)
            if (_download is not { IsCompleted: false } && !stop.IsCancellationRequested)
                _download = Task.Run(() => DownloadAsync(stop), stop);
    }

    private async Task DownloadAsync(CancellationToken stop)
    {
        try { await services.GetRequiredService<DataSetup>().EnsureRequiredAsync(stop); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Static data download failed");
        }
    }
}
