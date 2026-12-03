using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Setup;

internal sealed class McpDataSetup(DataSetup setup, ILogger<McpDataSetup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (setup.SdeInstalled && setup.StaticsInstalled) return;
        try { await setup.EnsureRequiredAsync(stoppingToken); }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Static data download failed");
        }
    }
}
