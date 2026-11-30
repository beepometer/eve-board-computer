using System.Text.RegularExpressions;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;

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
        string? effect = null;
        int? cls = null;
        if (WormholeData.Load()?.SystemsByName.TryGetValue(t, out var js) == true)
        {
            effect = js.Effect;
            cls = js.Class;
        }
        else
        {
            var m = Regex.Match(t, @"(?i)\b(?:c|class\s*)([1-6])\b");
            if (m.Success) cls = int.Parse(m.Groups[1].Value);
            effect = new[] { "Wolf-Rayet", "Wolf Rayet", "Pulsar", "Magnetar", "Black Hole", "Cataclysmic Variable", "Red Giant" }
                .FirstOrDefault(e => t.Contains(e, StringComparison.OrdinalIgnoreCase) || t.Replace("-", " ").Contains(e.Replace("-", " "), StringComparison.OrdinalIgnoreCase));
        }
        if (effect is null || cls is null or < 1 or > 6)
            throw new ArgumentException($"'{text}': give a wormhole effect and class (e.g. 'Wolf-Rayet C4'), a J-system with an effect, or a system effect name.");
        var name = $"Class {cls} {effect.Replace("-", " ")} Effects";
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
    public static async Task<ParsedFit> CurrentShipAsync(CharacterDataService me, Auth.StoredCharacter who, SdeLite sde, CancellationToken ct, bool requireComplete = false)
    {
        var ship = await me.GetAsync<CharShip>(who, "ship", ct) ?? throw new ArgumentException("Could not read the current ship.");
        var assets = requireComplete
            ? (await me.GetCompletePagesAsync<CharAsset>(who, "assets", a => a.ItemId, ct))?.Data
                ?? throw new InvalidDataException("Current ship inventory is incomplete.")
            : await me.GetAllPagesAsync<CharAsset>(who, "assets", 20, ct);
        var inside = assets.Where(a => a.LocationId == ship.ShipItemId).ToList();
        bool IsCharge(long id) => sde.Types.TryGetValue(id, out var t) && sde.Groups.TryGetValue(t.GroupId, out var g) && g.CategoryId == 8;
        var slots = inside.Where(a => a.LocationFlag.StartsWith("HiSlot") || a.LocationFlag.StartsWith("MedSlot") || a.LocationFlag.StartsWith("LoSlot")
                                      || a.LocationFlag.StartsWith("RigSlot") || a.LocationFlag.StartsWith("SubSystemSlot"))
            .GroupBy(a => a.LocationFlag);
        var modules = slots.Select(g =>
        {
            var module = g.FirstOrDefault(a => !IsCharge(a.TypeId));
            var charge = g.FirstOrDefault(a => IsCharge(a.TypeId));
            return module is null ? null : new ParsedModule(module.TypeId, g.Key, ModuleState.Active, charge?.TypeId, charge?.Quantity);
        }).OfType<ParsedModule>().ToList();
        var drones = inside.Where(a => a.LocationFlag == "DroneBay").GroupBy(a => a.TypeId)
            .Select(g => new ParsedDrone(g.Key, (int)g.Sum(a => Math.Max(1, a.Quantity)))).ToList();
        var fit = new ParsedFit(ship.ShipTypeId, ship.ShipName, modules, drones, []);
        foreach (var stack in inside.Where(a => a.LocationFlag == "Cargo").GroupBy(a => a.TypeId))
            fit.Cargo[stack.Key] = stack.Sum(a => Math.Max(0, a.Quantity));
        return fit;
    }
}
