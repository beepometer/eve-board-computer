using System.Text.RegularExpressions;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>Fit input for the fitting engine: EFT text, the ship being flown, system effects.</summary>
public static class FitParser
{
    public sealed record ParsedModule(long TypeId, string Flag, ModuleState State, long? ChargeTypeId, long? LoadedQuantity = null);
    public sealed record ParsedDrone(long TypeId, int Quantity);
    public sealed record ParsedFit(long ShipTypeId, string Name, List<ParsedModule> Modules, List<ParsedDrone> Drones, List<string> Unknown)
    {
        public List<FitItemResolution> Resolutions { get; init; } = [];
        internal Dictionary<long, long> Cargo { get; } = [];
        internal DateTimeOffset? AssetSnapshotAt { get; init; }
        internal DateTimeOffset? ChargeSnapshotAt { get; init; }
        internal long? ShipItemId { get; init; }
        internal bool ShipInAssetSnapshot { get; init; }

        internal bool HasChargeDataAfter(DateTime boundary, DateTime now)
            => ChargeSnapshotAt is { } at && at > boundary && at <= now && Unknown.Count == 0;
        public List<long> Implants { get; } = [];
        public List<long> Boosters { get; } = [];
    }

    internal sealed class UnknownHull(FitInput input) : ArgumentException($"Unknown ship '{input.HullName}'.")
    {
        internal FitInput Input { get; } = input;
    }

    /// <summary>
    /// "Wolf-Rayet C4", "C4 Wolf-Rayet", "Class 4 Wolf Rayet Effects", a J-system name, or any
    /// system-effect type name → the system effect type in CCP's data.
    /// </summary>
    public static long ResolveEnvironment(string text, SdeLite sde)
    {
        var t = text.Trim();
        if (sde.TypeByName.TryGetValue(t, out var exact)) return exact;
        string? name = null;
        var match = Regex.Match(t, @"(?i)\b(?:c|class\s*)([1-6])\b");
        if (match.Success)
        {
            var normalized = t.Replace("-", " ");
            var effect = new[] { "Wolf Rayet", "Pulsar", "Magnetar", "Black Hole", "Cataclysmic Variable", "Red Giant" }
                .FirstOrDefault(e => normalized.Contains(e, StringComparison.OrdinalIgnoreCase));
            if (effect is not null) name = $"Class {match.Groups[1].Value} {effect} Effects";
        }
        else if (WormholeData.Load() is { } wormholes && wormholes.SystemsByName.TryGetValue(t, out var system))
            name = wormholes.EffectTypeName(system.Effect, system.Class);

        if (name is null)
            throw new ArgumentException($"'{text}': give a wormhole effect and class (e.g. 'Wolf-Rayet C4'), a J-system with an effect, or a system effect name.");
        return sde.TypeByName.TryGetValue(name, out var id) ? id : throw new ArgumentException($"No system effect named '{name}' in the static data.");
    }

    /// <summary>
    /// Parse EFT text. Modules go to the slot their type actually uses (as the game and Pyfa do),
    /// so a fit with an empty section or modules in the wrong block still lands correctly;
    /// section order is only the fallback when slot data is missing.
    /// </summary>
    public static ParsedFit Parse(string eft, SdeLite sde, DogmaData? dogma = null)
    {
        var input = FitEft.Parse(eft, sde);
        if (input.Hull is not { } hull) throw new UnknownHull(input);
        var fit = new ParsedFit(hull.Id, input.Name ?? hull.Name, [], [], input.Unknown) { Resolutions = input.Resolutions };
        var resolver = FitItemResolver.For(sde);
        var slotCounters = new Dictionary<string, int>();
        string[] sections = ["LoSlot", "MedSlot", "HiSlot", "RigSlot", "SubSystemSlot"];
        foreach (var line in input.Lines)
        {
            if (line.EmptySlot is { } empty)
            {
                slotCounters[empty] = slotCounters.GetValueOrDefault(empty) + 1;
                continue;
            }
            if (line.Item is not { } item) continue;

            var category = resolver.Category(item.Id);
            if (category is 18 or 87)
            {
                fit.Drones.Add(new(item.Id, checked((int)Math.Min(line.Quantity, int.MaxValue))));
                continue;
            }
            if (line.Stack || category == 8)
            {
                var existing = fit.Cargo.GetValueOrDefault(item.Id);
                fit.Cargo[item.Id] = existing + Math.Min(line.Quantity, long.MaxValue - existing);
                continue;
            }
            if (category == 20 && dogma?.TypeAttributes.GetValueOrDefault(item.Id) is { } attributes)
            {
                if (attributes.ContainsKey(331)) fit.Implants.Add(item.Id); // implantness
                if (attributes.ContainsKey(1087)) fit.Boosters.Add(item.Id); // boosterness
                continue;
            }

            var family = SlotOf(dogma, item.Id) ?? (category == 32 ? "SubSystemSlot" : null);
            if (family is null && (category is null or 7 or 66) && line.Section < sections.Length)
                family = sections[line.Section];
            if (family is null) continue;
            for (var i = 0; i < line.Quantity; i++)
            {
                var slot = slotCounters.GetValueOrDefault(family);
                slotCounters[family] = slot + 1;
                fit.Modules.Add(new(item.Id, $"{family}{slot}", line.Offline ? ModuleState.Offline : ModuleState.Active, line.Charge?.Id));
            }
        }
        return fit;
    }

    internal static string? SlotOf(DogmaData? dogma, long typeId)
    {
        if (dogma?.TypeEffects.GetValueOrDefault(typeId) is not { } effects) return null;
        foreach (var id in effects)
            switch (dogma.Effects.GetValueOrDefault(id)?.Name)
            {
                case "loPower": return "LoSlot";
                case "medPower": return "MedSlot";
                case "hiPower": return "HiSlot";
                case "rigSlot": return "RigSlot";
                case "subSystem": return "SubSystemSlot";
            }
        return null;
    }

    /// <summary>The ship the character is flying, from assets (modules, loaded charges, drones).</summary>
    public static async Task<ParsedFit> CurrentShipAsync(CharacterDataService me, Auth.StoredCharacter who, SdeLite sde, CancellationToken ct)
    {
        var shipPage = await me.GetPageAsync<CharShip>(who, "ship", ct);
        var ship = shipPage.Data ?? throw new ArgumentException("Could not read the current ship.");
        var assetPage = await me.GetCompletePagesAsync<CharAsset>(who, "assets", a => a.ItemId, ct)
            ?? throw new InvalidDataException("Current ship inventory is incomplete.");
        var assets = assetPage.Data!;
        var shipInAssets = assets.Any(a => a.ItemId == ship.ShipItemId && a.TypeId == ship.ShipTypeId);
        if (!shipInAssets && !assets.Any(a => a.LocationId == ship.ShipItemId))
            throw new ToolUserException("Current fit unavailable. The ship is missing from the asset snapshot.");
        // Serving a still-valid cached page does not date the fit. Both the ship identity and
        // the assets must carry a generation timestamp before absence of a charge can be confirmed.
        DateTimeOffset? chargeAt = null;
        if (assetPage.ModifiedAt is { } assetAt && shipPage.ModifiedAt is { } shipAt && CharacterDataService.IsFresh(shipPage) && shipInAssets)
            chargeAt = assetAt < shipAt ? assetAt : shipAt;
        return FromAssets(ship, assets, sde) with
        {
            AssetSnapshotAt = assetPage.ModifiedAt, ChargeSnapshotAt = chargeAt, ShipInAssetSnapshot = shipInAssets
        };
    }

    internal static ParsedFit FromAssets(CharShip ship, IReadOnlyList<CharAsset> assets, SdeLite sde)
    {
        long? Category(long id) => sde.Types.TryGetValue(id, out var type)
            ? sde.Groups.GetValueOrDefault(type.GroupId)?.CategoryId : null;

        var inside = assets.Where(a => a.LocationId == ship.ShipItemId).ToList();
        var slots = inside.Where(a => Eft.IsModuleFlag(a.LocationFlag)).ToLookup(a => a.LocationFlag, StringComparer.Ordinal);
        var slotRowsByOwner = assets.Where(a => Eft.IsModuleFlag(a.LocationFlag)).ToLookup(a => (a.LocationId, a.LocationFlag));
        var fit = new ParsedFit(ship.ShipTypeId, ship.ShipName, [], [], []) { ShipItemId = ship.ShipItemId };

        foreach (var slot in slots)
        {
            var modules = slot.Where(row => Category(row.TypeId) is 7 or 32 or 66).ToArray();
            if (modules.Length != 1 || slot.Any(row => Category(row.TypeId) is not (7 or 8 or 32 or 66)))
            {
                fit.Unknown.Add(slot.Key);
                continue;
            }
            var module = modules[0];
            var charges = slot.Where(row => Category(row.TypeId) == 8)
                .Concat(slotRowsByOwner[(module.ItemId, slot.Key)]).ToArray();
            var chargeIds = charges.Select(row => row.TypeId).Distinct().ToArray();
            if (chargeIds.Length > 1 || charges.Any(row => Category(row.TypeId) != 8 || row.Quantity <= 0))
            {
                fit.Unknown.Add(slot.Key);
                fit.Modules.Add(new(module.TypeId, slot.Key, ModuleState.Active, null));
                continue;
            }
            fit.Modules.Add(new(module.TypeId, slot.Key, ModuleState.Active, chargeIds.Length == 1 ? chargeIds[0] : null,
                charges.Length > 0 ? charges.Sum(row => row.Quantity) : null));
        }

        foreach (var stack in inside.Where(a => a.LocationFlag == "DroneBay").GroupBy(a => a.TypeId))
            fit.Drones.Add(new(stack.Key, (int)stack.Sum(a => Math.Max(1, a.Quantity))));
        foreach (var stack in inside.Where(a => a.LocationFlag == "Cargo").GroupBy(a => a.TypeId))
        {
            if (Category(stack.Key) is null || stack.Any(a => a.Quantity <= 0)) fit.Unknown.Add($"Cargo type {stack.Key}");
            fit.Cargo[stack.Key] = stack.Sum(a => Math.Max(0, a.Quantity));
        }
        return fit;
    }
}
