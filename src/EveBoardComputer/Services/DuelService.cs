using System.Text;
using EveBoardComputer.Dogma;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>
/// "Can I win this?" against a player (flight assistant phase D): their likely fits come from
/// their own lost ships of that hull (public killmails carry the whole fit), else from recent
/// losses of the hull by anyone. Each fit runs through the fitting engine against the pilot's
/// current ship, both ways: time to kill each other with the other's damage mix, tackle, neuts,
/// speed. Paper numbers: range, tracking, heat and piloting decide the rest. Shared by eve_duel
/// and the board computer's duel call.
/// </summary>
public static class DuelService
{
    public sealed record Side(double Dps, double Ehp, double RepairEhp, double Speed, double[] DamageMix);

    public sealed record Candidate(string Source, DateTime When, string Fit, Side Them, Side Me, double TheyKillMeS, double IKillThemS,
        bool Scram, bool Point, bool Web, bool Neut, string Verdict);

    public sealed record Result(string Pilot, string Ship, List<Candidate> Fits, string Verdict, string Spoken);

    public static async Task<Result> RunAsync(DogmaService dogmaService, SdeService sdeService, CharacterDataService me, SearchService search,
        GameplayService gameplay, ZkillClient zkill, string? pilot, string ship, int count, string? character, CancellationToken ct)
    {
        var sde = await sdeService.GetAsync(ct);
        var fits = new FitAnalysisService(dogmaService, sdeService, me);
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
        var mine = await StatsAsync(fits, "current", "mine", who.Name, null, ct);
        var candidates = new List<Candidate>();
        foreach (var (kill, source) in losses)
        {
            if (kill.Zkb?.Hash is not { } hash || await gameplay.GetKillmailAsync(kill.KillmailId, hash, ct) is not { Victim: { } victim } km)
                continue;
            var eft = EftFromKillmail(victim, sde);
            // Each side's tank against the other's actual damage mix
            var theirsRaw = await StatsAsync(fits, eft, "all5", who.Name, Mix(mine), ct);
            var mineVs = await StatsAsync(fits, "current", "mine", who.Name, Mix(theirsRaw), ct);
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

    private static double[] Mix(FitReport stats)
    {
        var v = stats.Damage.ByTypeDps.ToArray();
        var sum = v.Sum();
        return sum <= 0 ? [0.25, 0.25, 0.25, 0.25] : v.Select(x => Math.Round(x / sum, 3)).ToArray();
    }

    private static Side SideOf(FitReport stats)
        => new(stats.Damage.Dps, stats.Tank.Ehp, stats.Tank.ActiveRepEhpPerSecond, stats.Navigation.Speed(), Mix(stats));

    private static async Task<FitReport> StatsAsync(FitAnalysisService fits, string fit, string skills, string character, double[]? enemy, CancellationToken ct)
        => (await fits.AnalyzeAsync(new FitAnalysisRequest(fit, skills, enemy, Character: character), ct)).Fit.Stats;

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
