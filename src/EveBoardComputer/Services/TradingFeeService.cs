using EveBoardComputer.Auth;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;
using static EveBoardComputer.Services.CharacterDataService;

namespace EveBoardComputer.Services;

public sealed record TradingFees(decimal BrokerRate, decimal RelistDiscount, decimal SalesTax)
{
    public decimal RelistFee(decimal oldValue, decimal newValue) =>
        Math.Max(100m, BrokerRate * (Math.Max(0, newValue - oldValue) + (1 - RelistDiscount) * newValue));
}

/// <summary>Market fee estimates for a character and venue. The ledger uses posted charges.</summary>
public sealed class TradingFeeService(CharacterDataService me)
{
    private const long Accounting = 16622, BrokerRelations = 3446, AdvancedBrokerRelations = 16597;
    private const decimal StructureSurcharge = 0.005m;

    internal sealed class PilotRates(CharacterDataService me, StoredCharacter who, CharSkills skills)
    {
        private readonly Dictionary<long, TradingFees?> _stations = [];
        private SdeLite? _sde;
        private List<StrategyTools.Standing>? _standings;
        private bool _loadedNpcInputs;

        public decimal SalesTax => SalesTaxRate(Level(skills, Accounting));

        public async Task<TradingFees?> AtAsync(long locationId, decimal? structureOwnerRate, CancellationToken ct)
        {
            if (locationId >= SearchService.FirstPlayerItemId)
                return structureOwnerRate is >= 0 and <= 1 ? Rates(skills, structureOwnerRate.Value + StructureSurcharge) : null;

            if (_stations.TryGetValue(locationId, out var fees)) return fees;
            if (!_loadedNpcInputs)
            {
                _sde = await TryReadAsync(() => me.Universe.LiteAsync(ct), ct);
                var page = await TryReadAsync(() => me.GetPageAsync<List<StrategyTools.Standing>>(who, "standings", ct), ct);
                _standings = page is not null && IsFresh(page) ? page.Data : null;
                _loadedNpcInputs = true;
            }
            if (_sde is null || _standings is null) return null;
            var station = await TryReadAsync(() => me.Universe.GetStationAsync(locationId, ct), ct);
            if (station?.Owner is { } owner && _sde.CorpNames.ContainsKey(owner))
            {
                decimal Standing(long id, string kind) =>
                    (decimal)(_standings.FirstOrDefault(s => s.FromId == id && s.FromType == kind)?.Value ?? 0);
                var faction = _sde.CorpFaction.GetValueOrDefault(owner);
                fees = NpcRates(skills, Standing(faction, "faction"), Standing(owner, "npc_corp"));
            }
            return _stations[locationId] = fees;
        }
    }

    internal async Task<PilotRates?> ForPilotAsync(StoredCharacter who, CancellationToken ct)
    {
        var skills = await TryReadAsync(() => me.GetPageAsync<CharSkills>(who, "skills", ct), ct);
        return skills?.Data is { } available && IsFresh(skills) ? new(me, who, available) : null;
    }

    public async Task<TradingFees?> AtAsync(StoredCharacter who, long locationId, decimal? structureOwnerRate,
        CancellationToken ct)
    {
        var pilot = await ForPilotAsync(who, ct);
        return pilot is null ? null : await pilot.AtAsync(locationId, structureOwnerRate, ct);
    }

    internal static TradingFees NpcRates(CharSkills skills, decimal factionStanding, decimal corporationStanding)
        => Rates(skills, Math.Max(0.01m, 0.03m - 0.003m * Level(skills, BrokerRelations)
            - 0.0003m * factionStanding - 0.0002m * corporationStanding));

    private static TradingFees Rates(CharSkills skills, decimal brokerRate) =>
        new(brokerRate, 0.5m + 0.06m * Level(skills, AdvancedBrokerRelations), SalesTaxRate(Level(skills, Accounting)));

    internal static decimal SalesTaxRate(int accounting) => 0.075m * (1 - 0.11m * accounting);

    private static int Level(CharSkills skills, long id) => skills.Skills.FirstOrDefault(s => s.SkillId == id)?.ActiveLevel ?? 0;
}
