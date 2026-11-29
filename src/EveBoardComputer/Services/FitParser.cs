using System.Text.RegularExpressions;
using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Services;

/// <summary>Fit input for the fitting engine: EFT text, the ship being flown, system effects.</summary>
public static partial class FitParser
{
    public sealed record ParsedModule(long TypeId, string Flag, ModuleState State, long? ChargeTypeId);
    public sealed record ParsedDrone(long TypeId, int Quantity);
    public sealed record ParsedFit(long ShipTypeId, string Name, List<ParsedModule> Modules, List<ParsedDrone> Drones, List<string> Unknown);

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
        string? SlotOf(long typeId)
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
        var slotCounters = new Dictionary<string, int>();
        long? Find(string n) => sde.TryResolveType(n, fuzzy: true)?.Id;
        bool IsDrone(long id) => sde.Types.TryGetValue(id, out var t) && sde.Groups.TryGetValue(t.GroupId, out var g) && g.CategoryId is 18 or 87;

        var lines = eft.Replace("\r", "").Split('\n').Select(l => l.Trim()).ToList();
        var header = lines.FirstOrDefault(l => l.StartsWith('[') && l.EndsWith(']') && !l.StartsWith("[Empty", StringComparison.OrdinalIgnoreCase))
                     ?? throw new ArgumentException("EFT text needs a header like [Ship, Fit name].");
        var parts = header.Trim('[', ']').Split(',', 2, StringSplitOptions.TrimEntries);
        var shipId = sde.ResolveType(parts[0], fuzzy: true, kind: "ship").Id;
        string[] sections = ["LoSlot", "MedSlot", "HiSlot", "RigSlot", "SubSystemSlot"];

        var modules = new List<ParsedModule>();
        var drones = new List<ParsedDrone>();
        var unknown = new List<string>();
        int section = 0, slot = 0;
        var sawItem = false;
        foreach (var l in lines.SkipWhile(l => l != header).Skip(1))
        {
            if (l.Length == 0)
            {
                if (sawItem) { section++; slot = 0; sawItem = false; }
                continue;
            }
            sawItem = true;
            if (l.StartsWith("[Empty", StringComparison.OrdinalIgnoreCase)) { slot++; continue; }
            var qty = Qty().Match(l);
            if (qty.Success)
            {
                if (Find(qty.Groups[1].Value) is { } id && IsDrone(id))
                    drones.Add(new ParsedDrone(id, int.Parse(qty.Groups[2].Value)));
                else if (Find(qty.Groups[1].Value) is null)
                    unknown.Add(qty.Groups[1].Value);
                continue; // cargo does not affect stats
            }
            var offline = l.EndsWith("/offline", StringComparison.OrdinalIgnoreCase);
            var text = offline ? l[..^"/offline".Length].Trim() : l;
            var comma = text.IndexOf(", ", StringComparison.Ordinal);
            var moduleName = comma > 0 && !sde.TypeByName.ContainsKey(text) ? text[..comma] : text;
            var chargeName = comma > 0 && !sde.TypeByName.ContainsKey(text) ? text[(comma + 2)..] : null;
            if (Find(moduleName) is not { } modId) { unknown.Add(moduleName); continue; }
            long? chargeId = null;
            if (chargeName is not null)
            {
                chargeId = Find(chargeName);
                if (chargeId is null) unknown.Add(chargeName);
            }
            var flag = SlotOf(modId) is { } kind
                ? $"{kind}{(slotCounters[kind] = slotCounters.GetValueOrDefault(kind, -1) + 1)}"
                : section < sections.Length ? $"{sections[section]}{slot}" : "Cargo";
            if (flag != "Cargo")
                modules.Add(new ParsedModule(modId, flag, offline ? ModuleState.Offline : ModuleState.Active, chargeId));
            slot++;
        }
        return new ParsedFit(shipId, parts.Length > 1 ? parts[1] : sde.Types[shipId].Name, modules, drones, unknown);
    }

    [GeneratedRegex(@"^(.+?)\s+x(\d+)$")]
    private static partial Regex Qty();

    /// <summary>The ship the character is flying, from assets (modules, loaded charges, drones).</summary>
    public static async Task<ParsedFit> CurrentShipAsync(CharacterDataService me, Auth.StoredCharacter who, SdeLite sde, CancellationToken ct)
    {
        var ship = await me.GetAsync<CharShip>(who, "ship", ct) ?? throw new ArgumentException("Could not read the current ship.");
        var assets = await me.GetAllPagesAsync<CharAsset>(who, "assets", 20, ct);
        var inside = assets.Where(a => a.LocationId == ship.ShipItemId).ToList();
        bool IsCharge(long id) => sde.Types.TryGetValue(id, out var t) && sde.Groups.TryGetValue(t.GroupId, out var g) && g.CategoryId == 8;
        var slots = inside.Where(a => a.LocationFlag.StartsWith("HiSlot") || a.LocationFlag.StartsWith("MedSlot") || a.LocationFlag.StartsWith("LoSlot")
                                      || a.LocationFlag.StartsWith("RigSlot") || a.LocationFlag.StartsWith("SubSystemSlot"))
            .GroupBy(a => a.LocationFlag);
        var modules = slots.Select(g =>
        {
            var module = g.FirstOrDefault(a => !IsCharge(a.TypeId));
            var charge = g.FirstOrDefault(a => IsCharge(a.TypeId));
            return module is null ? null : new ParsedModule(module.TypeId, g.Key, ModuleState.Active, charge?.TypeId);
        }).OfType<ParsedModule>().ToList();
        var drones = inside.Where(a => a.LocationFlag == "DroneBay").GroupBy(a => a.TypeId)
            .Select(g => new ParsedDrone(g.Key, (int)g.Sum(a => Math.Max(1, a.Quantity)))).ToList();
        return new ParsedFit(ship.ShipTypeId, ship.ShipName, modules, drones, []);
    }
}
