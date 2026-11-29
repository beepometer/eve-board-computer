using System.Text;
using EveBoardComputer.Dogma;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>
/// "Can I win this?" against a player (flight assistant phase D): their likely fits come from
/// their own lost ships of that hull (public killmails carry the whole fit), else from recent
/// losses of the hull by anyone. Each fit runs through the fitting engine against the pilot's
/// current ship, both ways: each side's tank against the other's damage mix, repairs, tackle,
/// neuts, speed. The verdict is a win chance (<see cref="DuelModel.Simulate"/>): damage applied at
/// the range the faster ship picks (tracking, falloff, explosion radius and velocity against
/// signature and speed), over the candidate fits, heat, their skills (from character age) and hit
/// quality, times a bait penalty (their corp's usual gang size, other players on you, corp mates
/// in Local). Shared by eve_duel and the board computer's duel call.
/// </summary>
public static class DuelService
{
    public sealed record Side(double Dps, double Ehp, double RepairEhp, double Speed, double[] DamageMix);

    /// <param name="PWin">Your win chance against this fit (before the bait penalty).</param>
    /// <param name="Range">Where the fight likely happens and what lands there.</param>
    /// <param name="Weight">Prior weight of the fit (source, recency, what the fight showed).</param>
    /// <param name="TheyKillMeAppliedS">Time to kill at the planned range with applied damage (NaN: not worked out).</param>
    public sealed record Candidate(string Source, DateTime When, string Fit, Side Them, Side Me, double TheyKillMeS, double IKillThemS,
        bool Scram, bool Point, bool Web, bool Neut, string Verdict,
        double? PWin = null, DuelModel.RangePlan? Range = null, double Weight = 1,
        double TheyKillMeAppliedS = double.NaN, double IKillThemAppliedS = double.NaN);

    /// <param name="PWin">Your win chance, bait penalty included; PWinLow/PWinHigh its spread.</param>
    /// <param name="PWinDuel">The win chance one against one (no bait penalty).</param>
    /// <param name="TheirSkill">The skill multiplier used for them (null: unknown age, drawn from 0.85/0.95/1.0).</param>
    public sealed record Result(string Pilot, string Ship, List<Candidate> Fits, string Verdict, string Spoken,
        double PWin = 0.5, double PWinLow = 0.5, double PWinHigh = 0.5, double PWinDuel = 0.5,
        DuelModel.Bait? Bait = null, double? TheirSkill = null, int? TheirAgeDays = null)
    {
        internal long? OpponentId { get; init; }
    }

    /// <summary>What the caller knows of the fight: other players shooting you, Local, what they hit you with.</summary>
    public sealed record Context(int OthersInFight = 0, IReadOnlyList<string>? Local = null, DuelModel.Observed? Seen = null);

    private const string OwnLoss = "their own loss";

    /// <summary>Kills sampled for the corp's usual gang size.</summary>
    private const int GangSample = 8;

    public static async Task<Result> RunAsync(DogmaService dogmaService, SdeService sdeService, CharacterDataService me, SearchService search,
        GameplayService gameplay, ZkillClient zkill, string? pilot, string ship, int count, string? character, CancellationToken ct,
        Context? context = null)
    {
        context ??= new Context();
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

        // Their public sheet: age (skills) and corporation (bait)
        var chars = new CharacterService(me.Client);
        CharacterPublicInfo? info = null;
        if (pilotId is { } id)
            try { info = await chars.GetCharacterAsync(id, ct); }
            catch (Exception e) when (e is Esi.EsiApiException or HttpRequestException) { /* public data unavailable: skills unknown, no corp */ }
        int? ageDays = info is null ? null : (int)(DateTime.UtcNow - info.Birthday).TotalDays;
        var theirSkill = DuelModel.SkillFromAge(ageDays);

        // Their fits: their own losses of this hull first, then anyone's
        var personal = pilotId is { } pid
            ? await zkill.LossesAsync($"characterID/{pid}/shipTypeID/{hull}", ct)
            : [];
        var losses = await SampleLossesAsync(personal, () => zkill.LossesAsync($"shipTypeID/{hull}", ct),
            (id, hash) => gameplay.GetKillmailAsync(id, hash, ct), hull, count);
        if (losses.Count == 0)
            throw new ArgumentException($"No usable recent {ship} losses on zKillboard.");

        var who = me.ResolveCharacter(character);
        var mine = await StatsAsync(fits, "current", "mine", who.Name, null, ct);
        var (myScram, myWeb) = await MyTackleAsync(me, who, sde, ct);
        var candidates = new List<Candidate>();
        var priors = new List<DuelModel.Prior>();
        foreach (var (km, source) in losses)
        {
            var eft = EftFromKillmail(km.Victim!, sde);
            // Each side's tank against the other's actual damage mix
            var theirsRaw = await StatsAsync(fits, eft, "all5", who.Name, Mix(mine), ct);
            var mineVs = await StatsAsync(fits, "current", "mine", who.Name, Mix(theirsRaw), ct);
            var them = SideOf(theirsRaw);
            var meSide = SideOf(mineVs);
            var modules = eft.Split('\n').Select(l => l.Split(',')[0].Trim()).ToList();
            bool Has(string group) => modules.Any(m => sde.TypeByName.TryGetValue(m, out var t) && sde.Groups.GetValueOrDefault(sde.Types[t].GroupId)?.Name == group);
            var scram = modules.Any(m => m.Contains("Scrambler", StringComparison.OrdinalIgnoreCase));
            var point = !scram && Has("Warp Scrambler");
            var web = Has("Stasis Web");
            var paper = Judge(source, km.KillmailTime, eft, them, meSide, scram, point, web, Has("Energy Neutralizer"));

            var themShip = DuelModel.ShipOf(theirsRaw, scram, web);
            var meShip = DuelModel.ShipOf(mineVs, myScram, myWeb);
            var resistFactor = mineVs.Tank.Ehp > 0 ? mineVs.Tank.Hp / mineVs.Tank.Ehp : 1;
            var weight = DuelModel.PriorWeight(source == OwnLoss, km.KillmailTime, DateTime.UtcNow)
                         * DuelModel.Likelihood(theirsRaw, eft, resistFactor, context.Seen);
            var plan = DuelModel.PlanRange(meShip, DuelModel.Skilled(themShip, theirSkill ?? 0.95));
            candidates.Add(paper with
            {
                Range = plan, Weight = weight,
                TheyKillMeAppliedS = Ttk(meSide.Ehp, plan.TheirDpsApplied, meSide.RepairEhp),
                IKillThemAppliedS = Ttk(them.Ehp, plan.YourDpsApplied, them.RepairEhp)
            });
            priors.Add(new DuelModel.Prior(themShip, meShip, weight));
        }
        var odds = DuelModel.Simulate(priors, theirSkill);
        candidates = candidates.Select((c, i) => WithOdds(c, odds.PerCandidate[i])).ToList();
        var bait = await BaitAsync(chars, search, gameplay, zkill, pilotId, info, context, ct);
        var (verdict, spoken) = Summarize(candidates, odds, bait);
        return new Result(pilot ?? "(any pilot)", sde.Types[hull].Name, candidates, verdict, spoken,
            Math.Round(odds.PWin * bait.Penalty, 3), Math.Round(odds.Low * bait.Penalty, 3), Math.Round(odds.High * bait.Penalty, 3),
            Math.Round(odds.PWin, 3), bait, theirSkill, ageDays) { OpponentId = pilotId };
    }

    internal static async Task<List<(Killmail Mail, string Source)>> SampleLossesAsync(
        IReadOnlyList<ZkillKill> personal, Func<Task<List<ZkillKill>>> publicLosses,
        Func<long, string, Task<Killmail?>> fetch, long shipTypeId, int count)
    {
        var personalIds = personal.Select(k => k.KillmailId).ToHashSet();
        var included = new HashSet<long>();
        var attempted = new HashSet<(long, string)>();
        var sample = new List<(Killmail, string)>();

        async Task AddAsync(IEnumerable<ZkillKill> losses)
        {
            foreach (var kill in losses)
            {
                if (sample.Count >= count) break;
                if (included.Contains(kill.KillmailId) || kill.Zkb?.Hash is not { Length: > 0 } hash
                    || !attempted.Add((kill.KillmailId, hash))) continue;
                Killmail? mail;
                try { mail = await fetch(kill.KillmailId, hash); }
                catch (Esi.EsiApiException) { continue; }
                if (mail?.Victim?.ShipTypeId != shipTypeId) continue;
                included.Add(kill.KillmailId);
                sample.Add((mail, personalIds.Contains(kill.KillmailId) ? OwnLoss : "recent loss of this hull"));
            }
        }

        await AddAsync(personal);
        if (sample.Count < count)
            await AddAsync(await publicLosses());
        return sample;
    }

    /// <summary>
    /// The overall verdict (the per-fit count as before, then the win chance and its spread, the
    /// likely fit's range story and bait) and the spoken line, both driven by the win chance.
    /// </summary>
    internal static (string Verdict, string Spoken) Summarize(List<Candidate> candidates, DuelModel.Odds odds, DuelModel.Bait bait)
    {
        var p = odds.PWin * bait.Penalty;
        var wins = candidates.Count(c => c.Verdict.StartsWith("you win"));
        var losesN = candidates.Count(c => c.Verdict.StartsWith("you lose"));
        var likely = candidates.MaxBy(c => c.Weight)!;
        var verdict = (wins == candidates.Count ? "You win against every fit seen."
                          : losesN == candidates.Count ? "You lose against every fit seen."
                          : $"Depends on the fit: you win against {wins} of {candidates.Count}.")
                      + $" Win chance {Pct(p)} ({Math.Round(odds.Low * bait.Penalty * 100):0}-{Pct(odds.High * bait.Penalty)})."
                      + (likely.Range is { } r ? $" Likely fit: {string.Join("; ", r.Notes)}." : "")
                      + (bait.Likely ? $" Bait likely: {bait.Why}." : bait.Why is { } w ? $" Careful: {w}." : "");
        var holds = candidates.Any(c => c.Scram || c.Point);
        var fastest = candidates.Max(c => c.Them.Speed) > candidates[0].Me.Speed * 1.15;
        var outranged = likely.Range is { YouControl: false } lr && lr.Notes.Any(n => n.StartsWith("you cannot apply"));
        var spoken = DuelModel.VerdictOf(p) switch { "you win" => "You likely win.", "you lose" => "You likely lose.", _ => "Coin flip." }
                     + (bait.Likely ? " Bait likely." : "")
                     + (outranged ? " He out-ranges you." : "")
                     + (losesN > 0 && holds ? " He can hold you." : "") + (losesN > 0 && !holds && !fastest ? " You can leave." : "")
                     + (candidates.Any(c => c.Neut) ? " Neuts." : "");
        return (verdict, spoken);
    }

    private static string Pct(double p) => $"{Math.Round(p * 100):0}%";

    /// <summary>The per-fit verdict from its win chance (the neut warning kept).</summary>
    internal static Candidate WithOdds(Candidate c, double pWin)
    {
        var verdict = DuelModel.VerdictOf(pWin);
        if (c.Neut && verdict != "you win") verdict += " (neuts will shut your repairer down)";
        return c with { PWin = Math.Round(pWin, 3), Verdict = verdict };
    }

    /// <summary>Your own scram and web (best effort: without the fit, none).</summary>
    private static async Task<(bool Scram, bool Web)> MyTackleAsync(CharacterDataService me, Auth.StoredCharacter who, SdeLite sde, CancellationToken ct)
    {
        try
        {
            var parsed = await FitParser.CurrentShipAsync(me, who, sde, ct);
            var types = parsed.Modules.Select(m => sde.Types.GetValueOrDefault(m.TypeId)).OfType<SdeType>().ToList();
            return (types.Any(t => t.Name.Contains("Scrambler", StringComparison.OrdinalIgnoreCase)),
                types.Any(t => sde.Groups.GetValueOrDefault(t.GroupId)?.Name == "Stasis Web"));
        }
        catch (Exception e) when (e is ArgumentException or Esi.EsiApiException or HttpRequestException)
        {
            return (false, false);
        }
    }

    /// <summary>
    /// Bait signs, best effort within a few seconds: the median number of player attackers on their
    /// corporation's recent kills (ESI killmails), other players already on you, and their corp or
    /// alliance mates among the Local names given.
    /// </summary>
    private static async Task<DuelModel.Bait> BaitAsync(CharacterService chars, SearchService search, GameplayService gameplay, ZkillClient zkill,
        long? pilotId, CharacterPublicInfo? info, Context context, CancellationToken ct)
    {
        var gangs = new List<int>();
        var mates = 0;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        if (info is { CorporationId: > 0 } && !IsNpcCorp(info.CorporationId))
        {
            try
            {
                var kills = (await zkill.KillsAsync($"corporationID/{info.CorporationId}", cts.Token))
                    .Where(k => k.Zkb?.Npc != true && k.Zkb?.Hash is not null).Take(GangSample).ToList();
                var mails = await Task.WhenAll(kills.Select(k => gameplay.GetKillmailAsync(k.KillmailId, k.Zkb!.Hash!, cts.Token)));
                gangs.AddRange(GangSizes(mails));
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or Esi.EsiApiException or UpstreamUnavailableException)
            { /* zKillboard or ESI slow: judge on what there is */ }
        }
        if (info is not null && context.Local is { Count: > 0 } local)
        {
            try
            {
                var ids = ((await search.ResolveNamesToIdsAsync(local.Distinct(StringComparer.OrdinalIgnoreCase).Take(500).ToList(), cts.Token))?.Characters ?? [])
                    .Select(c => c.Id).Where(i => i != pilotId).ToList();
                if (ids.Count > 0)
                    mates = (await chars.GetAffiliationsAsync(ids, cts.Token) ?? [])
                        .Count(a => a.CorporationId == info.CorporationId || (info.AllianceId is { } al && a.AllianceId == al));
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException or Esi.EsiApiException)
            { /* Local not resolvable: no count */ }
        }
        return DuelModel.JudgeBait(gangs, context.OthersInFight, mates);
    }

    /// <summary>Player attackers per killmail (NPCs and structures do not count).</summary>
    internal static IEnumerable<int> GangSizes(IEnumerable<Killmail?> mails)
        => mails.Where(m => m?.Attackers is { Count: > 0 }).Select(m => m!.Attackers!.Count(a => a.CharacterId is not null)).Where(n => n > 0);

    /// <summary>NPC corporations (starter corps) say nothing about a gang.</summary>
    private static bool IsNpcCorp(long corporationId) => corporationId is >= 1_000_000 and < 2_000_000;

    /// <summary>The paper verdict: both clocks from paper DPS (the per-fit verdict is then set from the win chance).</summary>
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
