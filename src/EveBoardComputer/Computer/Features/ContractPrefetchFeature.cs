using EveBoardComputer.Sde;
using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

internal sealed class ContractPrefetchFeature(SettingsStore settings, SdeService tables, EsiContractCache cache) : IBoardFeature
{
    public string Name => "contract prefetch";
    private bool Enabled => settings.Current is { Enabled: true, ContractSource: ContractSource.Esi };

    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            using var run = CancellationTokenSource.CreateLinkedTokenSource(stop);
            void Changed()
            {
                if (Enabled) return;
                // An update may already have captured this callback as the batch exits.
                try { run.Cancel(); } catch (ObjectDisposedException) { }
            }
            settings.Changed += Changed;
            try
            {
                if (Enabled)
                {
                    var sde = await tables.GetAsync(run.Token);
                    var hubs = new[] { TradeHubs.Resolve("jita"), TradeHubs.Resolve("amarr") };
                    var systems = hubs.SelectMany(h => Galaxy.Distances(sde, sde.StationSystem.GetValueOrDefault(h.StationId), 3, false).Keys);
                    var areas = cache.RequestedAreas().Prepend(ContractArea.Around(sde, systems, false, false)).ToList();
                    foreach (var region in areas.SelectMany(a => a.Regions).Distinct())
                    {
                        var requested = areas.Where(a => a.Regions.Contains(region)).ToArray();
                        await cache.PrefetchAsync(region, c => requested.Any(a => a.Contains(sde, c)), run.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested && !stop.IsCancellationRequested) { }
            finally { settings.Changed -= Changed; }
            await Task.Delay(TimeSpan.FromSeconds(15), stop);
        }
    }
}
