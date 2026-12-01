using System.Text;
using EveBoardComputer.Dogma;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>Compares the current ship with sampled killmail fits using modeled damage application and tank.</summary>
public static class DuelService
{
    public sealed record Side(double Dps, double Ehp, double RepairEhp, double Speed, double[] DamageMix);

    public sealed record Candidate(string Source, DateTime When, string Fit, Side Them, Side Me, double TheyKillMeS, double IKillThemS,
        bool Scram, bool Point, bool Web, bool Neut, DuelModel.RangePlan? Range = null, double Weight = 1,
        double TheyKillMeAppliedS = double.NaN, double IKillThemAppliedS = double.NaN)
    {
        internal List<string> Unknown { get; init; } = [];
        internal List<FitItemResolution> Resolutions { get; init; } = [];
    }

    public sealed record Result(string Pilot, string Ship, List<Candidate> Fits,
        NearbyEvidence? Nearby = null, double? TheirSkill = null, int? TheirAgeDays = null);

    public sealed record NearbyEvidence(int? CorpMedianAttackers, int CorpKillsSampled, int OthersInFight, int CorpMatesInLocal);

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

        // Their public sheet supplies age and corporation.
        var chars = new CharacterService(me.Client);
        CharacterPublicInfo? info = null;
        if (pilotId is { } id)
            try { info = await chars.GetCharacterAsync(id, ct); }
            catch (Exception e) when (e is Esi.EsiApiException or HttpRequestException) { /* public data unavailable: skills unknown, no corp */ }
        int? ageDays = info is null ? null : (int)(DateTime.UtcNow - info.Birthday).TotalDays;
        var theirSkill = DuelModel.SkillFromAge(ageDays);

        // Filter the opponent's recent losses by hull locally.
        var personal = pilotId is { } pid
            ? await zkill.LossesAsync($"characterID/{pid}", ct)
            : [];
        var losses = await SampleLossesAsync(personal, () => zkill.LossesAsync($"shipTypeID/{hull}", ct),
            (id, hash) => gameplay.GetKillmailAsync(id, hash, ct), hull, count);
        if (losses.Count == 0)
            throw new ArgumentException($"No usable recent {ship} losses on zKillboard.");

        var who = me.ResolveCharacter(character);
        var mine = (await fits.CurrentShipAsync(who.Name, null, ct)).Stats;
        var (myScram, myWeb) = await MyTackleAsync(me, who, sde, ct);
        var candidates = new List<Candidate>();
        foreach (var (km, source) in losses)
        {
            var eft = EftFromKillmail(km.Victim!, sde);
            // Each side's tank against the other's actual damage mix
            var theirFit = (await fits.AnalyzeAsync(new FitAnalysisRequest(eft, "all5", Mix(mine)), ct)).Fit;
            var theirsRaw = theirFit.Stats;
            var mineVs = (await fits.CurrentShipAsync(who.Name, Mix(theirsRaw), ct)).Stats;
            var them = SideOf(theirsRaw);
            var meSide = SideOf(mineVs);
            var modules = eft.Split('\n').Select(l => l.Split(',')[0].Trim()).ToList();
            bool Has(string group) => modules.Any(m => sde.TypeByName.TryGetValue(m, out var t) && sde.Groups.GetValueOrDefault(sde.Types[t].GroupId)?.Name == group);
            var scram = modules.Any(m => m.Contains("Scrambler", StringComparison.OrdinalIgnoreCase));
            var point = !scram && Has("Warp Scrambler");
            var web = Has("Stasis Web");
            var paper = CompareTank(source, km.KillmailTime, eft, them, meSide, scram, point, web, Has("Energy Neutralizer"));

            var themShip = DuelModel.ShipOf(theirsRaw, scram, web);
            var meShip = DuelModel.ShipOf(mineVs, myScram, myWeb);
            var resistFactor = mineVs.Tank.Ehp > 0 ? mineVs.Tank.Hp / mineVs.Tank.Ehp : 1;
            var weight = DuelModel.PriorWeight(source == OwnLoss, km.KillmailTime, DateTime.UtcNow)
                         * DuelModel.Likelihood(theirsRaw, eft, resistFactor, context.Seen);
            var scaled = DuelModel.Skilled(themShip, theirSkill ?? 0.95);
            var plan = DuelModel.PlanRange(meShip, scaled);
            candidates.Add(paper with
            {
                Range = plan, Weight = weight, Unknown = theirFit.Unknown, Resolutions = theirFit.Resolutions,
                TheyKillMeAppliedS = Ttk(meSide.Ehp, plan.TheirDpsApplied, meSide.RepairEhp),
                IKillThemAppliedS = Ttk(scaled.Ehp, plan.YourDpsApplied, scaled.Reps)
            });
        }
        var nearby = await ReadNearbyAsync(chars, search, gameplay, zkill, pilotId, info, context, ct);
        return new Result(pilot ?? "(any pilot)", sde.Types[hull].Name,
            candidates.OrderByDescending(c => c.Weight).ToList(), nearby, theirSkill, ageDays);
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
                if (kill.Victim?.ShipTypeId is > 0 and var hull && hull != shipTypeId) continue;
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
    /// Nearby evidence, best effort within a few seconds: the median number of player attackers on their
    /// corporation's recent kills (ESI killmails), other players already on you, and their corp or
    /// alliance mates among the Local names given.
    /// </summary>
    private static async Task<NearbyEvidence> ReadNearbyAsync(CharacterService chars, SearchService search, GameplayService gameplay, ZkillClient zkill,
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
        return new NearbyEvidence(gangs.Count == 0 ? null : gangs.Order().ElementAt(gangs.Count / 2),
            gangs.Count, context.OthersInFight, mates);
    }

    /// <summary>Player attackers per killmail (NPCs and structures do not count).</summary>
    internal static IEnumerable<int> GangSizes(IEnumerable<Killmail?> mails)
        => mails.Where(m => m?.Attackers is { Count: > 0 }).Select(m => m!.Attackers!.Count(a => a.CharacterId is not null)).Where(n => n > 0);

    /// <summary>NPC corporations (starter corps) say nothing about a gang.</summary>
    private static bool IsNpcCorp(long corporationId) => corporationId is >= 1_000_000 and < 2_000_000;

    internal static Candidate CompareTank(string source, DateTime when, string eft, Side them, Side me,
        bool scram, bool point, bool web, bool neut)
        => new(source, when, eft, them, me, Ttk(me.Ehp, them.Dps, me.RepairEhp),
            Ttk(them.Ehp, me.Dps, them.RepairEhp), scram, point, web, neut);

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
