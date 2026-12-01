using EveBoardComputer.Auth;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services.Abyss;

internal sealed record AbyssCargoChange(long TypeId, string Name, string Kind, long QuantityDelta, double? UnitIsk, double? ValueIsk);
internal sealed record AbyssCargoReport(string Status, DateTimeOffset? EntrySnapshotAt, DateTimeOffset? PostRunSnapshotAt = null,
    AbyssCargoChange[]? Changes = null, double? LootIsk = null, double? ConsumedIsk = null, string? PriceBasis = null,
    string? ValuationStatus = null)
{
    internal static TimeSpan EntryWindow { get; } = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan PostRunWindow = TimeSpan.FromMinutes(2);
    internal const string Evidence = "Net ship inventory changes may include transfers. Loaded charges are included. A snapshot taken after entry may miss filament use and early consumption.";

    internal static AbyssCargoReport Initial(AbyssLogRun run)
    {
        var fit = run.Fit;
        var status = run.Outcome switch
        {
            "lost" => "unavailable_ship_lost",
            "unfinished" => "unavailable_end_unconfirmed",
            _ when fit is null => "unavailable_entry_fit",
            _ when fit.AssetSnapshotAt is null => "unavailable_entry_asset_timestamp",
            _ when (fit.AssetSnapshotAt!.Value.UtcDateTime - run.Start).Duration() > EntryWindow => "unavailable_entry_asset_cache_timing",
            _ when fit.ShipItemId is null => "unavailable_entry_ship_inventory",
            _ => "pending"
        };
        return new(status, fit?.AssetSnapshotAt);
    }

    internal static async Task<AbyssCargoReport> ReadAsync(AbyssLogRun run, CharacterDataService me, StoredCharacter? who,
        SdeLite? sde, TimeProvider time, CancellationToken ct)
    {
        var initial = Initial(run);
        if (initial.Status != "pending") return initial;
        if (who is null) return initial with { Status = "unavailable_esi_authorization" };
        if (sde is null) return initial with { Status = "unavailable_static_data" };
        if (time.GetUtcNow().UtcDateTime - run.End!.Value > PostRunWindow)
            return initial with { Status = "unavailable_post_run_asset_cache_timing" };

        var page = await CharacterDataService.TryReadAsync(
            () => me.GetCompletePagesAsync<CharAsset>(who, "assets", a => a.ItemId, ct), ct);
        if (page?.Data is not { } assets)
            return initial with { Status = "unavailable_complete_asset_snapshot" };

        var delta = Compare(run, sde, assets, page.ModifiedAt, time.GetUtcNow().UtcDateTime);
        if (delta.Changes is not { } changes) return delta;
        if (changes.Length == 0) return Value(delta, changes, null);
        var prices = await CharacterDataService.TryReadAsync(
            () => me.Market.ReferencePricesAsync(Services.PriceBasis.Estimate, ct), ct);
        return Value(delta, changes, prices);
    }

    internal static AbyssCargoReport Compare(AbyssLogRun run, SdeLite sde, IReadOnlyList<CharAsset> assets,
        DateTimeOffset? modified, DateTime now)
    {
        var report = Initial(run) with { PostRunSnapshotAt = modified };
        if (report.Status != "pending") return report;
        var end = run.End!.Value;
        if (modified is not { } at || at.UtcDateTime <= end || at.UtcDateTime > now ||
            at.UtcDateTime - end > PostRunWindow || at <= report.EntrySnapshotAt)
            return report with { Status = "unavailable_post_run_asset_cache_timing" };

        var fit = run.Fit!;
        if (!assets.Any(a => a.ItemId == fit.ShipItemId && a.TypeId == fit.Hull))
            return report with { Status = "unavailable_post_run_ship_inventory" };

        var after = FitParser.FromAssets(new() { ShipItemId = fit.ShipItemId!.Value, ShipTypeId = fit.Hull }, assets, sde);
        if (after.Unknown.Count > 0 || !after.Modules.Select(m => (m.Flag, m.TypeId)).ToHashSet()
            .SetEquals(fit.Modules.Select(m => (m.Flag, m.TypeId))))
            return report with { Status = "unavailable_post_run_fit_changed_or_incomplete" };

        var beforeTotals = Inventory(fit.Cargo, fit.Modules);
        var afterTotals = Inventory(after.Cargo, after.Modules);
        var changes = beforeTotals.Keys.Union(afterTotals.Keys).Order()
            .Select(id => (Id: id, Delta: afterTotals.GetValueOrDefault(id) - beforeTotals.GetValueOrDefault(id)))
            .Where(x => x.Delta != 0).Select(x => new AbyssCargoChange(x.Id, sde.TypeName(x.Id), Kind(x.Id, x.Delta),
                x.Delta, null, null)).ToArray();
        return report with { Status = "observed_net_delta", Changes = changes };

        string Kind(long id, long delta)
        {
            if (delta > 0) return "cargo_gained";
            var group = sde.Types.GetValueOrDefault(id)?.GroupId;
            if (group == 1979) return "filament";
            if (id == 28668) return "repair_paste";
            if (group == 303) return "booster";
            return group is { } g && sde.Groups.GetValueOrDefault(g)?.CategoryId == 8 ? "charge" : "cargo_removed";
        }

        static Dictionary<long, long> Inventory(Dictionary<long, long> cargo, IEnumerable<FitParser.ParsedModule> modules)
        {
            var total = new Dictionary<long, long>(cargo);
            foreach (var module in modules)
                if (module.ChargeTypeId is { } charge && module.LoadedQuantity is > 0 and var quantity)
                    total[charge] = total.GetValueOrDefault(charge) + quantity;
            return total;
        }
    }

    internal static AbyssCargoReport Value(AbyssCargoReport report, AbyssCargoChange[] changes, Dictionary<long, double>? prices)
    {
        var valued = changes.Select(c => prices?.GetValueOrDefault(c.TypeId) is > 0 and var price
            ? c with { UnitIsk = price, ValueIsk = Math.Abs(c.QuantityDelta) * price } : c).ToArray();
        return report with
        {
            Changes = valued, PriceBasis = "esi_average_or_adjusted",
            ValuationStatus = valued.All(c => c.ValueIsk.HasValue) ? "complete"
                : valued.Any(c => c.ValueIsk.HasValue) ? "partial" : "unavailable",
            LootIsk = Total(valued.Where(c => c.QuantityDelta > 0)),
            ConsumedIsk = Total(valued.Where(c => c.Kind is "filament" or "repair_paste" or "booster" or "charge"))
        };

        static double? Total(IEnumerable<AbyssCargoChange> changes)
        {
            var rows = changes.ToArray();
            return rows.All(c => c.ValueIsk.HasValue) ? rows.Sum(c => c.ValueIsk!.Value) : null;
        }
    }
}
