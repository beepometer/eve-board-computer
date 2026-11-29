using EveBoardComputer.Auth;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class BoardComputer
{
    private readonly HashSet<long> _contractsSeen = [];
    private bool _contractsPrimed;

    /// <summary>
    /// The wishlist: new public contracts holding a watched ship or item at a good price, near the
    /// pilot or at the hubs. The first check reports what is already up in one line; later ones each new find.
    /// </summary>
    private async Task WatchContractsAsync(StoredCharacter who, CancellationToken stop)
    {
        if (_contracts is null || _httpFactory is null || _sde is null || string.IsNullOrWhiteSpace(_config.ContractWatch)) return;
        try
        {
            var o = new ContractTools.Options(_config.ContractWatch, Math.Clamp(_config.ContractJumps, 0, 30), "jita,amarr", 0, 0,
                _config.ContractMaxPrice, false, "jita", 40, TimeSpan.FromMinutes(3));
            var r = await ContractTools.FindAsync(_contracts, _sde, _universe, _me, _httpFactory, o, who.Name, stop);
            var good = r.Deals.Where(d => d.Appraisal.Warnings.Count(w => w.StartsWith("You must also") || w.StartsWith("The title")) == 0
                    && (d.Appraisal.DiscountPct >= _config.ContractMinDiscount || (_config.ContractMaxPrice is { } max && d.Appraisal.Price <= max)))
                .ToList();
            var fresh = good.Where(d => _contractsSeen.Add(d.ContractId)).ToList();
            if (!_contractsPrimed)
            {
                _contractsPrimed = true;
                if (fresh.Count > 0)
                    Raise(1, "market", $"Contract watch: {fresh.Count} good contract(s) up for {_config.ContractWatch}. Ask Claude for eve_contract_deals to see them.",
                        $"{fresh.Count} good contracts are up for your watch list.");
                return;
            }
            foreach (var d in fresh.Take(3))
            {
                var what = d.Appraisal.Included.OrderByDescending(l => (l.UnitValue ?? 0) * l.Quantity).First().Name;
                var where = _sde.Systems.GetValueOrDefault(d.SystemId)?.Name ?? d.Location;
                var jumps = d.Jumps is { } j ? $", {j} jump{(j == 1 ? "" : "s")}" : "";
                Raise(1, "market",
                    $"Contract: {what}{(d.Appraisal.Included.Count > 1 ? $" + {d.Appraisal.Included.Count - 1} more" : "")} for {ContractAppraiser.Isk(d.Appraisal.Price)} in {d.Location} ({d.Appraisal.DiscountPct:0}% under parts{jumps}). Contract {d.ContractId}.",
                    $"Contract find. {what} in {where}, {d.Appraisal.DiscountPct:0} percent under market{jumps}.",
                    key: $"contract:{d.ContractId}", cooldown: TimeSpan.FromDays(30));
            }
        }
        catch (Exception ex) when (ex is Esi.EsiApiException or HttpRequestException or ArgumentException or System.Text.Json.JsonException or TaskCanceledException)
        {
            _logger.LogDebug(ex, "Contract watch failed");
        }
    }
}
