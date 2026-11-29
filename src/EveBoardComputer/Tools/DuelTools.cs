using System.ComponentModel;
using System.Text;
using System.Text.Json;
using EveBoardComputer.Dogma;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// "Can I win this?" against a player (flight assistant phase D): their likely fits come from
/// their own lost ships of that hull (public killmails carry the whole fit), else from recent
/// losses of the hull by anyone. Each fit runs through the fitting engine against the pilot's
/// current ship, both ways: time to kill each other with the other's damage mix, tackle, neuts,
/// speed. Paper numbers: range, tracking, heat and piloting decide the rest.
/// </summary>
[McpServerToolType]
public static class DuelTools
{
    public sealed record Side(double Dps, double Ehp, double RepairEhp, double Speed, double[] DamageMix);

    public sealed record Candidate(string Source, DateTime When, string Fit, Side Them, Side Me, double TheyKillMeS, double IKillThemS,
        bool Scram, bool Point, bool Web, bool Neut, string Verdict);

    public sealed record Result(string Pilot, string Ship, List<Candidate> Fits, string Verdict, string Spoken);

    [McpServerTool(Name = "eve_duel"), Description("Can I win a fight against this player? Takes a pilot name and the hull they fly (from Local, d-scan or the combat log). Their likely fits come from their own lost ships of that hull on zKillboard (else from recent losses of the hull by anyone); each runs through the fitting engine against your current ship, both ways: time to kill each other with each side's real damage mix and repairs, tackle (scram/point/web), neuts, speed. Gives a verdict per fit and overall. Paper numbers: range, tracking, overheating and piloting decide the rest.")]
    public static Task<string> Duel(
        DogmaService dogma, SdeService sdeService, CharacterDataService me, SearchService search, GameplayService gameplay, ZkillClient zkill,
        [Description("The other pilot's name (optional: without it, recent losses of the hull by anyone are used)")] string? pilot = null,
        [Description("The hull they fly, e.g. 'Comet'")] string ship = "",
        [Description("Fits to compare (default 3)")] int fits = 3,
        [Description("Optional: your character name or ID")] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var r = await RunAsync(dogma, sdeService, me, search, gameplay, zkill, pilot, ship, Math.Clamp(fits, 1, 5), character, ct);
            return new
            {
                pilot = r.Pilot, ship = r.Ship, verdict = r.Verdict,
                fits = r.Fits.Select(f => new
                {
                    source = f.Source, lost = f.When.ToString("yyyy-MM-dd"), verdict = f.Verdict,
                    they_kill_you_s = double.IsInfinity(f.TheyKillMeS) ? (double?)null : Math.Round(f.TheyKillMeS),
                    you_kill_them_s = double.IsInfinity(f.IKillThemS) ? (double?)null : Math.Round(f.IKillThemS),
                    their_dps = Math.Round(f.Them.Dps), their_ehp_vs_you = Math.Round(f.Them.Ehp), their_speed = Math.Round(f.Them.Speed),
                    your_dps = Math.Round(f.Me.Dps), your_ehp_vs_them = Math.Round(f.Me.Ehp), your_speed = Math.Round(f.Me.Speed),
                    tackle = string.Join(", ", new[] { f.Scram ? "scram" : null, f.Point ? "point" : null, f.Web ? "web" : null, f.Neut ? "neut" : null }.Where(x => x is not null)),
                    fit = f.Fit
                }),
                note = "Their skills are assumed all V (the worst case for you); damage is on paper, before range, tracking and heat."
            };
        });

    internal static async Task<Result> RunAsync(DogmaService dogmaService, SdeService sdeService, CharacterDataService me, SearchService search,
        GameplayService gameplay, ZkillClient zkill, string? pilot, string ship, int count, string? character, CancellationToken ct)
    {
        var sde = await sdeService.GetAsync(ct);
        // Several types can share a name ("Comet" is also a charge): pick the published ship
        var hull = sde.Types.Where(kv => kv.Value.Published && kv.Value.Name.Equals(ship.Trim(), StringComparison.OrdinalIgnoreCase)
                                         && sde.Groups.GetValueOrDefault(kv.Value.GroupId)?.CategoryId == 6)
                       .Select(kv => kv.Key).FirstOrDefault();
        if (hull == 0)
        {
            // "Comet" → "Federation Navy Comet": a unique ship whose name contains it
            var partial = sde.Types.Where(kv => kv.Value.Published && sde.Groups.GetValueOrDefault(kv.Value.GroupId)?.CategoryId == 6
                                                && kv.Value.Name.Contains(ship.Trim(), StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).Take(2).ToList();
            hull = partial.Count == 1 ? partial[0] : throw new ArgumentException($"'{ship}' is not a ship{(partial.Count > 1 ? " (several match: give the full name)" : "")}.");
        }
        long? pilotId = null;
        if (!string.IsNullOrWhiteSpace(pilot))
            pilotId = (await search.ResolveNamesToIdsAsync([pilot.Trim()], ct))?.Characters?.FirstOrDefault()?.Id
                      ?? throw new ArgumentException($"No pilot named '{pilot}'.");

        // Their fits: their own losses of this hull first, then anyone's
        var losses = new List<(ZkillKill Kill, string Source)>();
        if (pilotId is { } pid)
            losses.AddRange((await zkill.LossesAsync($"characterID/{pid}/shipTypeID/{hull}", ct)).Take(count).Select(k => (k, "their own loss")));
        if (losses.Count < count)
            losses.AddRange((await zkill.LossesAsync($"shipTypeID/{hull}", ct)).Take(count - losses.Count).Select(k => (k, "recent loss of this hull")));
        if (losses.Count == 0)
            throw new ArgumentException($"No recent {ship} losses on zKillboard to learn a fit from.");

        var who = me.ResolveCharacter(character);
        var mine = await StatsAsync(dogmaService, sdeService, me, "current", "mine", who.Name, null, ct);
        var candidates = new List<Candidate>();
        foreach (var (kill, source) in losses)
        {
            if (kill.Zkb?.Hash is not { } hash || await gameplay.GetKillmailAsync(kill.KillmailId, hash, ct) is not { Victim: { } victim } km)
                continue;
            var eft = EftFromKillmail(victim, sde);
            // Each side's tank against the other's actual damage mix
            var theirsRaw = await StatsAsync(dogmaService, sdeService, me, eft, "all5", who.Name, Mix(mine), ct);
            var mineVs = await StatsAsync(dogmaService, sdeService, me, "current", "mine", who.Name, Mix(theirsRaw), ct);
            var them = SideOf(theirsRaw);
            var meSide = SideOf(mineVs);
            var modules = eft.Split('\n').Select(l => l.Split(',')[0].Trim()).ToList();
            bool Has(string group) => modules.Any(m => sde.TypeByName.TryGetValue(m, out var t) && sde.Groups.GetValueOrDefault(sde.Types[t].GroupId)?.Name == group);
            var scram = modules.Any(m => m.Contains("Scrambler", StringComparison.OrdinalIgnoreCase));
            var point = !scram && Has("Warp Scrambler");
            candidates.Add(Judge(source, km.KillmailTime, eft, them, meSide, scram, point, Has("Stasis Web"), Has("Energy Neutralizer")));
        }
        if (candidates.Count == 0)
            throw new ArgumentException("Could not read their fits from the killmails.");
        var wins = candidates.Count(c => c.Verdict.StartsWith("you win"));
        var losesN = candidates.Count(c => c.Verdict.StartsWith("you lose"));
        var verdict = wins == candidates.Count ? "You win against every fit seen."
            : losesN == candidates.Count ? "You lose against every fit seen."
            : $"Depends on the fit: you win against {wins} of {candidates.Count}.";
        var holds = candidates.Any(c => c.Scram || c.Point);
        var fastest = candidates.Max(c => c.Them.Speed) > candidates[0].Me.Speed * 1.15;
        var spoken = (wins == candidates.Count ? "You likely win." : losesN == candidates.Count ? "You likely lose." : "Coin flip.")
                     + (losesN > 0 && holds ? " He can hold you." : "") + (losesN > 0 && !holds && !fastest ? " You can leave." : "")
                     + (candidates.Any(c => c.Neut) ? " Neuts." : "");
        return new Result(pilot ?? "(any pilot)", sde.Types[hull].Name, candidates, verdict, spoken);
    }

    internal static Candidate Judge(string source, DateTime when, string eft, Side them, Side me, bool scram, bool point, bool web, bool neut)
    {
        var theyKillMe = Ttk(me.Ehp, them.Dps, me.RepairEhp);
        var iKillThem = Ttk(them.Ehp, me.Dps, them.RepairEhp);
        var verdict = iKillThem < 0.8 * theyKillMe ? "you win"
            : iKillThem > 1.25 * theyKillMe ? "you lose"
            : "coin flip";
        if (neut && verdict != "you win") verdict += " (neuts will shut your repairer down)";
        return new Candidate(source, when, eft, them, me, theyKillMe, iKillThem, scram, point, web, neut, verdict);
    }

    /// <summary>Seconds to break an EHP pool against a damage rate minus repairs (infinite: never).</summary>
    internal static double Ttk(double ehp, double dps, double repairs) => dps - repairs <= 1 ? double.PositiveInfinity : ehp / (dps - repairs);

    private static double[] Mix(JsonElement stats)
    {
        var t = stats.GetProperty("damage").GetProperty("by_type_dps");
        var v = new[] { t.GetProperty("em").GetDouble(), t.GetProperty("thermal").GetDouble(), t.GetProperty("kinetic").GetDouble(), t.GetProperty("explosive").GetDouble() };
        var sum = v.Sum();
        return sum <= 0 ? [0.25, 0.25, 0.25, 0.25] : v.Select(x => Math.Round(x / sum, 3)).ToArray();
    }

    private static Side SideOf(JsonElement stats)
    {
        var tank = stats.GetProperty("tank");
        var nav = stats.GetProperty("navigation");
        var speed = nav.TryGetProperty("velocity_with_prop", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : nav.GetProperty("max_velocity").GetDouble();
        return new Side(stats.GetProperty("damage").GetProperty("dps").GetDouble(), tank.GetProperty("ehp").GetDouble(),
            tank.TryGetProperty("active_rep_ehp_per_s", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble() : 0, speed, Mix(stats));
    }

    private static async Task<JsonElement> StatsAsync(DogmaService dogma, SdeService sde, CharacterDataService me, string fit, string skills, string character, double[]? enemy, CancellationToken ct)
    {
        var profile = enemy is null ? null : string.Join(",", enemy.Select(x => x.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var json = await FitTools.FitStatsTool(dogma, sde, me, fit, skills, enemy: profile, character: character, ct: ct);
        if (!json.StartsWith('{')) throw new ArgumentException(json);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("fit").GetProperty("stats").Clone();
    }

    /// <summary>A lost ship's fit as EFT text, from the killmail's items and their slot flags.</summary>
    internal static string EftFromKillmail(KillmailVictim victim, SdeLite sde)
    {
        string Name(long t) => sde.Types.GetValueOrDefault(t)?.Name ?? $"type {t}";
        bool IsCharge(long t) => sde.Types.TryGetValue(t, out var ty) && sde.Groups.GetValueOrDefault(ty.GroupId)?.CategoryId == 8;
        var items = victim.Items ?? [];
        var sb = new StringBuilder($"[{Name(victim.ShipTypeId)}, Lost]\n");
        foreach (var (from, to) in new[] { (11, 18), (19, 26), (27, 34), (92, 99), (125, 132) })
        {
            foreach (var flag in Enumerable.Range(from, to - from + 1))
            {
                var here = items.Where(i => i.Flag == flag).ToList();
                var module = here.FirstOrDefault(i => !IsCharge(i.ItemTypeId));
                if (module is null) continue;
                var charge = here.FirstOrDefault(i => IsCharge(i.ItemTypeId));
                sb.Append(Name(module.ItemTypeId)).Append(charge is null ? "" : ", " + Name(charge.ItemTypeId)).Append('\n');
            }
            sb.Append('\n');
        }
        foreach (var d in items.Where(i => i.Flag == 87).GroupBy(i => i.ItemTypeId))
            sb.Append($"{Name(d.Key)} x{d.Sum(i => (i.QuantityDestroyed ?? 0) + (i.QuantityDropped ?? 0))}\n");
        return sb.ToString().TrimEnd();
    }
}
