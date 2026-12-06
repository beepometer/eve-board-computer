namespace EveBoardComputer.Computer;

public sealed partial class ThreatField
{
    private static bool Hauler(Kill k) => k.VictimGroupId is 28 or 380 or 513 or 902 or 1202;
    private static bool Traveller(Kill k) => Hauler(k) || k.VictimGroupId is CapsuleGroup or 31 or 830 or 1022
        // Exploration frigates share their SDE group with combat frigates.
        || k.VictimType is 586 or 605 or 607 or 29248 or 33468 or 77114 or 72903 or 72904 or 72907 or 72913;

    // Once the ship mail is available its hull identifies the trip. A fighter's pod on
    // the same gate is still one pilot, and is not evidence of a second traveller.
    private static bool TravellerLoss(Kill kill, HashSet<long?> shipPilots) =>
        Traveller(kill) && !(kill.Pod && kill.VictimId.HasValue && shipPilots.Contains(kill.VictimId));

    private static bool BubbleShip(Attacker a) => a.ShipGroupId is 541 or 894;
    private sealed record Loss(Kill Kill, HashSet<long> Pilots)
    {
        internal Loss(Kill kill) : this(kill, kill.Attackers.Select(a => a.CharacterId).OfType<long>().Where(id => id > 0).ToHashSet()) { }

        internal bool Attacked(Kill victim) => victim.VictimId is long id && id > 0 && Pilots.Contains(id)
            || Kill.Attackers.Any(a => SameSide(a.CorporationId, a.AllianceId, victim));
    }

    // Starter and other NPC corporations don't establish that two pilots fly together.
    private static bool SameSide(long? corp, long? alliance, Kill k) =>
        alliance is > 0 && alliance == k.VictimAlliance || corp >= 98_000_000 && corp == k.VictimCorp;

    private static bool Independent(Kill a, Kill b) => a.VictimId > 0 && b.VictimId > 0 && a.VictimId != b.VictimId
        && !SameSide(a.VictimCorp, a.VictimAlliance, b);

    private static bool SameHunters(Loss a, Loss b) => Independent(a.Kill, b.Kill) && Jaccard(a.Pilots, b.Pilots) >= 0.5;

    private readonly GateCampHistory _history = new();

    internal (List<Kill> Sightings, GateCampHistory.Snapshot History) Checkpoint(DateTime now)
    {
        lock (_kills) return (_kills.Where(k => k.KillmailId > 0 && now - k.Time <= Memory).ToList(), _history.Save(now));
    }
    internal void RestoreHistory(GateCampHistory.Snapshot saved, DateTime now) { lock (_kills) _history.Restore(saved, now); }

    private Kill Learn(Kill kill)
    {
        if (kill.GateId is not long gate || kill.VictimId is not > 0) return kill;
        var receipt = kill.Received ?? kill.Time;
        _history.Prune(receipt);
        var nearby = _kills.Where(k => k.GateId == gate && k.SystemId == kill.SystemId).ToList();
        if (!nearby.Any(k => k.VictimId == kill.VictimId && (k.Time - kill.Time).Duration() < TimeSpan.FromMinutes(30)))
            _history.Count(gate, kill.Time);

        var current = new Loss(kill);
        var known = _history.Known(gate, current.Pilots, kill.Time);
        var shipPilots = nearby.Where(k => !k.Pod).Select(k => k.VictimId).ToHashSet();
        if (!kill.Pod) shipPilots.Add(kill.VictimId);
        if (TravellerLoss(kill, shipPilots))
        {
            var others = nearby.Where(k => (k.Time - kill.Time).Duration() < TimeSpan.FromMinutes(30)).Select(k => new Loss(k)).ToList();
            if (!others.Any(l => current.Attacked(l.Kill) || l.Attacked(kill)))
            {
                var match = others.FirstOrDefault(l => TravellerLoss(l.Kill, shipPilots) && SameHunters(l, current));
                if (match is not null)
                    _history.Remember(gate, match.Kill.Time > kill.Time ? match.Kill.Time : kill.Time, current.Pilots);
            }
        }
        return known ? kill with { KnownCampers = true } : kill;
    }

    internal const int CampWindowMinutes = 45;
    internal static readonly TimeSpan EstablishedCampFreshness = TimeSpan.FromMinutes(35);

    public List<Camp> Camps(DateTime now, int minutes = CampWindowMinutes)
        => Camps(Recent(now.AddMinutes(-minutes)).Where(k => k.Time <= now), now);

    internal List<Camp> CampsForRoute(DateTime now)
        => Camps(Recent(now - Memory).Where(k => k.Time <= now), now, retainEstablished: true);

    internal List<Camp> Camps(IEnumerable<Kill> recentKills, DateTime now, bool retainEstablished = false)
    {
        var kills = recentKills.OrderBy(k => k.Time).ToList();
        return kills.Where(k => k.GateId.HasValue).GroupBy(k => (k.SystemId, Gate: k.GateId!.Value))
            .Select(g =>
            {
                var losses = g.Select(k => new Loss(k)).ToList();
                if (!retainEstablished || now - losses[0].Kill.Time <= TimeSpan.FromMinutes(CampWindowMinutes))
                    return ScoreGate(g.Key.SystemId, g.Key.Gate, losses, kills, now, retainEstablished);
                var recent = losses.Where(loss => now - loss.Kill.Time <= TimeSpan.FromMinutes(CampWindowMinutes)).ToList();
                var current = recent.Count == 0 ? null : ScoreGate(g.Key.SystemId, g.Key.Gate, recent, kills, now, retainEstablished);
                if (Retained(current)) return current;
                var extended = ScoreGate(g.Key.SystemId, g.Key.Gate, losses, kills, now, retainEstablished: true);
                return Retained(extended) ? extended : current;
            }).OfType<Camp>().OrderByDescending(c => c.Probability).ToList();

        bool Retained(Camp? camp) => camp is { Established: true, Probability: >= 0.7 }
            && now - camp.LastKill < EstablishedCampFreshness;
    }

    private Camp ScoreGate(long system, long gate, List<Loss> losses, List<Kill> all, DateTime now, bool retainEstablished)
    {
        var last = losses[^1].Kill;
        var span = (int)Math.Ceiling((last.Time - losses[0].Kill.Time).TotalMinutes);
        List<string> reasons = [$"{losses.Count:N0} observed {(losses.Count == 1 ? "kill" : "kills")}"];
        if (losses.Count > 1) reasons.Add(span > 0 ? $"{span} min span" : "<1 min span");
        double score = -1.5;
        void Adjust(double shift, string reason) { score += shift; reasons.Add(reason); }

        var ambushes = new List<Loss>();
        var fleet = false;
        var breaking = false;
        foreach (var loss in losses)
        {
            var opponents = ambushes.Where(previous => previous.Attacked(loss.Kill)).ToList();
            if (opponents.Count == 0) ambushes.Add(loss);
            else
            {
                breaking = true;
                if (loss.Pilots.Count >= 3 && opponents.Any(p => p.Pilots.Count >= 3 && loss.Attacked(p.Kill)))
                    fleet = true;
            }
        }
        var victims = ambushes.Select(l => l.Kill.VictimId).OfType<long>().Where(id => id > 0).Distinct().Count();
        var shipPilots = ambushes.Where(l => !l.Kill.Pod).Select(l => l.Kill.VictimId).ToHashSet();
        // For repeated hunters and camper memory, use the ship mail when its pod also appears.
        var interceptions = ambushes.Where(l => !l.Kill.Pod || l.Kill.VictimId is null || !shipPilots.Contains(l.Kill.VictimId)).ToList();
        var travellers = interceptions.Where(l => Traveller(l.Kill)).ToList();
        if (victims == 1 && losses.Count > 1) reasons.Add("one intercepted pilot");
        var lastAmbush = ambushes[^1];
        var elsewhere = victims < 2 ? null : all.LastOrDefault(k => k.SystemId != system && k.Time > lastAmbush.Kill.Time
            && k.Attackers.Any(a => a.CharacterId is { } id && lastAmbush.Pilots.Contains(id)));
        // Two separate traveller interceptions link a sustained camp when the same
        // hunters stayed on this gate long enough to intercept another traveller.
        var latestWasTraveller = travellers.Any(loss => loss.Kill.VictimId == lastAmbush.Kill.VictimId);
        var established = retainEstablished && !breaking && elsewhere is null
            && interceptions.Any(earlier => lastAmbush.Kill.Time - earlier.Kill.Time >= TimeSpan.FromMinutes(10)
                && SameHunters(lastAmbush, earlier)
                && (victims >= 4 || (latestWasTraveller && Traveller(earlier.Kill)
                    && lastAmbush.Kill.Time - earlier.Kill.Time < TimeSpan.FromMinutes(30))));
        // For a sustained camp, measure the repeated interceptions at the time of its latest activity.
        var recentSince = established && now - lastAmbush.Kill.Time < EstablishedCampFreshness
            ? lastAmbush.Kill.Time : now;
        var recent = interceptions.Where(l => recentSince - l.Kill.Time < TimeSpan.FromMinutes(30)).ToList();
        if (recent.Any(a => recent.Any(b => Independent(a.Kill, b.Kill))))
            Adjust(2, "distinct intercepted pilots");
        if (victims >= 4) Adjust(0.8, "four or more victims");
        if (recent.Any(a => recent.Any(b => SameHunters(a, b))))
        {
            Adjust(1.5, "same attackers");
            var recentTravellers = travellers.Where(l => recentSince - l.Kill.Time < TimeSpan.FromMinutes(30)).ToList();
            if (recentTravellers.Any(a => recentTravellers.Any(b => SameHunters(a, b))))
                Adjust(0.8, "repeat traveller interceptions");
        }

        var (smart, signature) = ScoreHulls(ambushes, travellers, Adjust);
        if (victims >= 2 && ambushes.Where(l => !l.Kill.Pod).Select(l => l.Kill.VictimGroupId).Distinct().Count() >= 2)
            Adjust(0.7, "mixed victims");

        if (now - lastAmbush.Kill.Time > TimeSpan.FromMinutes(40)) Adjust(-2.5, "gate quiet over 40 min");
        if (elsewhere is not null) Adjust(-1.5, "attackers seen elsewhere");
        if (breaking) Adjust(-2.5, "camp breaking: attacker losses");
        if (fleet) Adjust(-5, "two-sided fleet fight");

        double? gatePrior;
        bool known;
        lock (_kills)
        {
            known = interceptions.Any(l => l.Kill.KnownCampers || _history.Known(gate, l.Pilots, l.Kill.Time));
            gatePrior = _history.Prior(gate, now);
        }
        if (known) Adjust(1.1, "known campers at this gate");
        var prior = gatePrior ?? Prior(system, now);
        // A quiet historical hour can temper a fresh, specific ambush signature down to advisory.
        if (signature) prior = Math.Max(prior, -0.5);
        if (prior != 0) Adjust(prior, (gatePrior.HasValue ? "gate " : "system ") +
            (prior > 0 ? "usually busy at this hour" : "usually quiet at this hour"));

        var attackers = ambushes.SelectMany(l => l.Kill.Attackers).ToList();
        var hulls = attackers.Select(a => a.Ship).OfType<string>().GroupBy(s => s)
            .OrderByDescending(g => g.Count()).Select(g => g.Key).Take(4).ToList();
        var pods = losses.Count(l => l.Kill.Pod);
        return new(system, gate, Math.Round(1 / (1 + Math.Exp(-score)), 2), losses.Count - pods, pods,
            attackers.Select(a => a.CharacterId).OfType<long>().Distinct().Count(), smart, hulls, lastAmbush.Kill.Time,
            string.Join(" · ", reasons), losses.Max(l => l.Kill.EnrichedAt ?? l.Kill.Received), losses.Count, elsewhere?.SystemId, elsewhere?.Time)
            { Interceptions = victims, SpanMinutes = span, Established = established };
    }

    private static (bool Smartbombs, bool Signature) ScoreHulls(List<Loss> ambushes, List<Loss> travellers,
        Action<double, string> adjust)
    {
        var smart = ambushes.Any(l => l.Kill.Attackers.Any(a => a.Smartbomb));
        var signature = false;
        if (smart)
        {
            var fragile = ambushes.Any(l => l.Kill.VictimGroupId is 31 or CapsuleGroup && l.Kill.Attackers.Any(a => a.Smartbomb));
            signature = fragile;
            adjust(fragile ? 2.0 : 1.5, fragile ? "smartbombs on shuttle or pod" : "smartbombs");
        }
        var gank = ambushes.Where(l => l.Kill.HighSec == true && Hauler(l.Kill)).ToList();
        if (gank.Any(l => l.Kill.Ganked))
        {
            signature = true;
            adjust(2, "high-sec hauler labelled ganked");
        }
        else if (gank.Any(l => l.Kill.Attackers.Where(a => a.ShipGroupId is 420 or 1305 or 1201)
            .Select(a => a.CharacterId).OfType<long>().Distinct().Count() >= 3))
        {
            signature = true;
            adjust(2, "coordinated gank hulls on high-sec hauler");
        }

        if (ambushes.Any(l => l.Kill.Attackers.Any(BubbleShip)))
        {
            adjust(0.7, "interdictor or HIC");
            if (travellers.Any(l => l.Kill.HighSec == false && l.Pilots.Count >= 2 && l.Kill.Attackers.Any(BubbleShip)))
            {
                signature = true;
                adjust(1.3, "interdiction group on low/null traveller");
            }
        }
        if (ambushes.Any(l => l.Kill.Attackers.Any(a => a.ShipGroupId is { } sg && GateTankers.Contains(sg))))
            adjust(0.8, "gate-tanking hull");
        return (smart, signature);
    }
}
