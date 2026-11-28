using System.ComponentModel;
using System.Text.RegularExpressions;
using eve_mcp_server.Dogma;
using eve_mcp_server.Sde;
using eve_mcp_server.Services;
using ModelContextProtocol.Server;

namespace eve_mcp_server.Tools;

/// <summary>Fit simulation: DPS, tank, capacitor, speed and targeting from the SDE's dogma data.</summary>
[McpServerToolType]
public static partial class FitTools
{
    [McpServerTool(Name = "eve_fit_stats"), Description("Simulate a fit like Pyfa: DPS/volley by weapon and damage type (turrets, missiles, drones) with ranges, EHP and resists per layer (optionally against an enemy's damage profile), active/passive repair, capacitor stability, speed with prop module, align time, signature, lock range, plus CPU/powergrid/calibration and slot use. Fit: EFT text, or 'current' for the ship the character is flying. Skills: 'mine' (active levels), 'trained' (what Omega gives), or 'all5'. Optionally compare with a second EFT.")]
    public static Task<string> FitStatsTool(
        DogmaService dogmaService,
        SdeService sdeService,
        CharacterDataService me,
        [Description("EFT fit text, or 'current' for the ship being flown")] string fit,
        [Description("'mine' (default when logged in), 'trained', or 'all5'")] string skills = "mine",
        [Description("Optional: enemy faction for EHP (e.g. 'Guristas', 'Blood Raiders') or weights 'em,th,kin,exp' like '0,0.4,0.6,0'")] string? enemy = null,
        [Description("Optional: a second EFT fit to compare against")] string? compareWith = null,
        [Description("Optional: character name or ID")] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var dogma = await dogmaService.GetAsync(ct);
            var sde = await sdeService.GetAsync(ct);

            // Skills
            SkillLevels? levels = null;
            List<long> implants = [];
            string skillNote;
            var mode = skills.Trim().ToLowerInvariant();
            Auth.StoredCharacter? who = null;
            if (mode != "all5")
            {
                try
                {
                    who = me.ResolveCharacter(character);
                    levels = (await StrategyTools.LoadSkillsAsync(me, who, ct)).Levels;
                    implants = await me.GetAsync<List<long>>(who, "implants", ct) ?? [];
                }
                catch (ArgumentException)
                {
                    mode = "all5";
                }
            }
            skillNote = mode switch
            {
                "all5" => "all skills V",
                "trained" => $"{who?.Name}'s trained levels (as Omega)",
                _ => $"{who?.Name}'s active levels"
            };

            var profile = ParseProfile(enemy);

            async Task<object> Run(string eft)
            {
                var parsed = eft.Trim().Equals("current", StringComparison.OrdinalIgnoreCase)
                    ? await CurrentShip(me, who ?? me.ResolveCharacter(character), sde, ct)
                    : Parse(eft, sde);
                var engine = new FitEngine(dogma, sde, parsed.ShipTypeId);
                foreach (var m in parsed.Modules)
                    engine.AddModule(m.TypeId, m.Flag, m.State, m.ChargeTypeId);
                foreach (var d in parsed.Drones)
                    engine.AddDrone(d.TypeId, d.Quantity);
                foreach (var skill in sde.Skills.Keys.Where(s => sde.Types.GetValueOrDefault(s)?.Published == true))
                {
                    var lvl = mode switch
                    {
                        "all5" => 5,
                        "trained" => levels?.Trained.GetValueOrDefault(skill) ?? 0,
                        _ => levels?.Active.GetValueOrDefault(skill) ?? 0
                    };
                    engine.AddSkill(skill, lvl);
                }
                if (mode != "all5")
                    foreach (var i in implants)
                        engine.AddImplant(i);
                engine.Wire();
                return new { name = parsed.Name, unknown = parsed.Unknown.Count > 0 ? parsed.Unknown : null, stats = FitStats.Compute(engine, profile) };
            }

            var a = await Run(fit);
            if (compareWith is null)
                return new { skills = skillNote, fit = a, note = "Engine applies CCP's dogma modifiers from the SDE with stacking penalties. Reactive hardener adaptation, overheating, boosters and fleet boosts are not modelled." };
            var b = await Run(compareWith);
            return new { skills = skillNote, a, b };
        });

    internal static double[]? ParseProfile(string? enemy)
    {
        if (string.IsNullOrWhiteSpace(enemy)) return null;
        var parts = enemy.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 4 && parts.All(p => double.TryParse(p, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)))
            return parts.Select(p => double.Parse(p, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var deals = AdvisorTools.DamageDealtBy(enemy);
        if (deals is null) throw new ArgumentException($"Unknown enemy '{enemy}'. Use a faction name or weights 'em,th,kin,exp'.");
        // "Kinetic > Thermal" → 60% / 40%
        var names = deals.Split('>', StringSplitOptions.TrimEntries);
        var w = new double[4];
        int Index(string n) => n.ToLowerInvariant() switch { "em" => 0, "thermal" => 1, "kinetic" => 2, _ => 3 };
        w[Index(names[0])] += 0.6;
        if (names.Length > 1) w[Index(names[1])] += 0.4;
        return w;
    }

    // ---- fit input ----

    internal sealed record ParsedModule(long TypeId, string Flag, ModuleState State, long? ChargeTypeId);
    internal sealed record ParsedDrone(long TypeId, int Quantity);
    internal sealed record ParsedFit(long ShipTypeId, string Name, List<ParsedModule> Modules, List<ParsedDrone> Drones, List<string> Unknown);

    internal static ParsedFit Parse(string eft, SdeLite sde)
    {
        var planner = new SkillPlanner(sde);
        long? Find(string n) => sde.TypeByName.TryGetValue(n.Trim(), out var id) ? id : planner.FindType(n.Trim())?.Id;
        bool IsDrone(long id) => sde.Types.TryGetValue(id, out var t) && sde.Groups.TryGetValue(t.GroupId, out var g) && g.CategoryId is 18 or 87;

        var lines = eft.Replace("\r", "").Split('\n').Select(l => l.Trim()).ToList();
        var header = lines.FirstOrDefault(l => l.StartsWith('[') && l.EndsWith(']') && !l.StartsWith("[Empty", StringComparison.OrdinalIgnoreCase))
                     ?? throw new ArgumentException("EFT text needs a header like [Ship, Fit name].");
        var parts = header.Trim('[', ']').Split(',', 2, StringSplitOptions.TrimEntries);
        var shipId = Find(parts[0]) ?? throw new ArgumentException($"Unknown ship '{parts[0]}'.");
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
            var flag = section < sections.Length ? $"{sections[section]}{slot}" : "Cargo";
            if (flag != "Cargo")
                modules.Add(new ParsedModule(modId, flag, offline ? ModuleState.Offline : ModuleState.Active, chargeId));
            slot++;
        }
        return new ParsedFit(shipId, parts.Length > 1 ? parts[1] : sde.Types[shipId].Name, modules, drones, unknown);
    }

    [GeneratedRegex(@"^(.+?)\s+x(\d+)$")]
    private static partial Regex Qty();

    /// <summary>The ship the character is flying, from assets (modules, loaded charges, drones).</summary>
    private static async Task<ParsedFit> CurrentShip(CharacterDataService me, Auth.StoredCharacter who, SdeLite sde, CancellationToken ct)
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
