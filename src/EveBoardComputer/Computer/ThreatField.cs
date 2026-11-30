namespace EveBoardComputer.Computer;

/// <summary>
/// Threats before contact (flight assistant phase B), from the live killfeed: probable gate camps
/// and roaming gangs with an earliest arrival time. Pure: fed kills, asked questions; the board
/// computer supplies jump distances. Numbers are starting values to tune on real data.
/// The hour-of-week hazard prior (<see cref="Services.HazardProfile"/>), when given, shifts the camp
/// and gang scores: a gate in a system that is usually busy at this hour starts likelier.
/// </summary>
public sealed class ThreatField
{
    /// <param name="hazard">System and time → the prior's log-odds shift (0 = no opinion); null: no prior.</param>
    public ThreatField(Func<long, DateTime, double>? hazard = null) => _hazard = hazard;

    private readonly Func<long, DateTime, double>? _hazard;

    public sealed record Attacker(long? CharacterId, long? CorporationId, long? AllianceId, long? ShipGroupId, string? Ship, bool Smartbomb);

    public sealed record Kill(DateTime Time, long SystemId, long? GateId, long VictimGroupId, string Victim, bool Pod, List<Attacker> Attackers,
        DateTime? Received = null, bool Nearby = true)
    {
        public long KillmailId { get; init; }
    }

    public sealed record Camp(long SystemId, long GateId, double Probability, int Kills, int Pods, int Pilots, bool Smartbombs,
        List<string> Ships, DateTime LastKill, string Reasons, DateTime? Received, int ObservedKills,
        long? Elsewhere, DateTime? ElsewhereAt)
    {
        internal int SpanMinutes { get; init; }
    }

    /// <param name="Probability">That this is a live roaming gang still hunting (pilots, kills, trail, recency, the hour's prior).</param>
    public sealed record Gang(string Key, long? AllianceId, long? CorporationId, int Pilots, List<string> Ships, long LastSystem,
        DateTime LastSeen, List<(long System, DateTime Time)> Trail, double SecondsPerJump, double Probability,
        Kill LastKill, long FirstPilot, IReadOnlyCollection<long> LastPilots);

    /// <summary>The prior's shift for a system now (0 without a prior or a profile).</summary>
    private double Prior(long systemId, DateTime now) => _hazard?.Invoke(systemId, now) ?? 0;

    /// <summary>Kills remembered since a time (the last hour at most), oldest first.</summary>
    public List<Kill> Recent(DateTime since)
    {
        lock (_kills) return _kills.Where(k => k.Time >= since).OrderBy(k => k.Time).ToList();
    }

    // Hull groups (SDE): fast roamers jump quicker; gate-gun tankers say "camp"
    private static readonly HashSet<long> Fast = [25, 324, 420, 541, 830, 831, 834, 893, 1283, 1305, 1527, 1534];
    private static readonly HashSet<long> Cruisers = [26, 358, 832, 833, 894, 906, 963, 1972];
    private static readonly HashSet<long> GateTankers = [27, 381, 419, 963, 894, 1201];
    public const long CapsuleGroup = 29;

    private readonly List<Kill> _kills = [];
    internal static readonly TimeSpan Memory = TimeSpan.FromMinutes(60);

    public int Count { get { lock (_kills) return _kills.Count; } }

    public void Add(Kill kill)
    {
        lock (_kills)
        {
            _kills.Add(kill);
            _kills.RemoveAll(k => kill.Time - k.Time > Memory);
        }
    }

    internal void AddGate(long killmailId, long gateId)
    {
        lock (_kills)
        {
            var index = _kills.FindIndex(kill => kill.KillmailId == killmailId && kill.GateId is null);
            if (index >= 0) _kills[index] = _kills[index] with { GateId = gateId };
        }
    }

    // ---- gate camps ----

    /// <summary>Gates with recent kills, scored as a camp (logistic over the classic camp signs).</summary>
    public List<Camp> Camps(DateTime now, int minutes = 45)
    {
        List<Kill> recentKills;
        lock (_kills) recentKills = _kills.Where(k => k.Time <= now && now - k.Time <= TimeSpan.FromMinutes(minutes)).ToList();
        return Camps(recentKills, now);
    }

    internal List<Camp> Camps(IEnumerable<Kill> recentKills, DateTime now)
    {
        var camps = new List<Camp>();
        foreach (var g in recentKills.Where(k => k.GateId is not null).GroupBy(k => (k.SystemId, Gate: k.GateId!.Value)))
        {
            var list = g.OrderBy(k => k.Time).ToList();
            var ships = list.Where(k => !k.Pod).ToList();
            var pods = list.Count(k => k.Pod);
            var span = (int)Math.Ceiling((list[^1].Time - list[0].Time).TotalMinutes);
            var reasons = new List<string> { $"{list.Count:N0} observed {(list.Count == 1 ? "kill" : "kills")}" };
            if (list.Count > 1) reasons.Add(span > 0 ? $"{span} min span" : "<1 min span");
            double score = -1.5;
            var recent = list.Where(k => now - k.Time < TimeSpan.FromMinutes(30)).ToList();
            if (recent.Count >= 2) score += 2.0;
            if (list.Count >= 4) score += 0.8;
            // The same people on every kill: a camp holds the gate, a roam passes through
            var sets = list.Select(k => k.Attackers.Where(a => a.CharacterId is not null).Select(a => a.CharacterId!.Value).ToHashSet()).Where(s => s.Count > 0).ToList();
            if (sets.Count >= 2 && Pairs(sets).Any(p => Jaccard(p.Item1, p.Item2) >= 0.5)) { score += 1.5; reasons.Add("same attackers"); }
            if (pods > 0 && list.Where(k => k.Pod).Any(p => ships.Any(s => (p.Time - s.Time).Duration() < TimeSpan.FromMinutes(2))))
            { score += 1.0; reasons.Add("pod losses"); }
            var smart = list.Any(k => k.Attackers.Any(a => a.Smartbomb));
            if (smart) { score += 1.5; reasons.Add("smartbombs"); }
            if (list.Any(k => k.Attackers.Any(a => a.ShipGroupId is { } sg && GateTankers.Contains(sg)))) score += 0.8;
            if (list.Any(k => k.Attackers.Any(a => a.ShipGroupId == 541))) reasons.Add("interdictor");
            if (ships.Select(k => k.VictimGroupId).Distinct().Count() >= 2) { score += 0.7; reasons.Add("mixed victims"); }
            var quiet = now - list[^1].Time;
            if (quiet > TimeSpan.FromMinutes(40)) score -= 2.5;
            var last = list[^1];
            var lastPilots = last.Attackers.Select(a => a.CharacterId).OfType<long>().ToHashSet();
            var elsewhere = list.Count < 2 ? null : recentKills
                .Where(k => k.SystemId != g.Key.SystemId && k.Time > last.Time
                    && k.Attackers.Any(a => a.CharacterId is { } id && lastPilots.Contains(id)))
                .MaxBy(k => k.Time);
            if (elsewhere is not null) score -= 1.5;
            var prior = Prior(g.Key.SystemId, now);
            score += prior;
            if (prior >= 0.5) reasons.Add("usually busy at this hour");
            else if (prior <= -0.5) reasons.Add("usually quiet at this hour");
            var p = 1 / (1 + Math.Exp(-score));
            var pilots = list.SelectMany(k => k.Attackers).Where(a => a.CharacterId is not null).Select(a => a.CharacterId).Distinct().Count();
            var hulls = list.SelectMany(k => k.Attackers).Where(a => a.Ship is not null).GroupBy(a => a.Ship!)
                .OrderByDescending(x => x.Count()).Select(x => x.Key).Take(4).ToList();
            camps.Add(new Camp(g.Key.SystemId, g.Key.Gate, Math.Round(p, 2), ships.Count, pods, pilots, smart, hulls, last.Time, string.Join(" · ", reasons), last.Received, list.Count, elsewhere?.SystemId, elsewhere?.Time)
                { SpanMinutes = span });
        }
        return camps.OrderByDescending(c => c.Probability).ToList();
    }

    private static IEnumerable<(HashSet<long>, HashSet<long>)> Pairs(List<HashSet<long>> sets)
    {
        for (var i = 0; i < sets.Count; i++)
            for (var j = i + 1; j < sets.Count; j++)
                yield return (sets[i], sets[j]);
    }

    internal static double Jaccard(HashSet<long> a, HashSet<long> b)
        => a.Count + b.Count == 0 ? 0 : a.Intersect(b).Count() / (double)a.Union(b).Count();

    // ---- gangs ----

    private sealed record Sighting(Kill Kill, HashSet<long> Pilots, List<Attacker> Attackers);

    /// <summary>Recent groups linked by shared attackers on successive sightings.</summary>
    public List<Gang> Gangs(DateTime now)
    {
        List<Kill> kills;
        lock (_kills) kills = _kills.Where(k => k.Nearby && now - k.Time < TimeSpan.FromMinutes(45)).OrderBy(k => k.Time).ToList();
        var organizations = new Dictionary<string, List<List<Sighting>>>();
        foreach (var k in kills)
        {
            var groups = k.Attackers.Where(a => a.CharacterId is not null && (a.AllianceId ?? a.CorporationId) is not null)
                .GroupBy(a => a.AllianceId is { } al ? $"a{al}" : $"c{a.CorporationId}");
            foreach (var group in groups)
            {
                var pilots = group.Select(a => a.CharacterId!.Value).ToHashSet();
                if (!organizations.TryGetValue(group.Key, out var tracks)) organizations[group.Key] = tracks = [];
                var track = tracks.Where(t => t[^1].Pilots.Overlaps(pilots))
                    .OrderByDescending(t => Jaccard(t[^1].Pilots, pilots)).ThenByDescending(t => t[^1].Kill.Time).FirstOrDefault();
                if (track is null) tracks.Add(track = []);
                track.Add(new Sighting(k, pilots, group.ToList()));
            }
        }

        return organizations.SelectMany(org => org.Value.Select(track =>
        {
            var attackers = track.SelectMany(s => s.Attackers).ToList();
            var pilots = track.SelectMany(s => s.Pilots).Distinct().Count();
            var groups = attackers.Select(a => a.ShipGroupId).OfType<long>().ToList();
            var perJump = groups.Count == 0 ? 60 : groups.All(Fast.Contains) ? 45 : groups.Any(x => !Fast.Contains(x) && !Cruisers.Contains(x)) ? 75 : 60;
            var ships = attackers.Select(a => a.Ship).OfType<string>().GroupBy(ship => ship)
                .OrderByDescending(g => g.Count()).Select(g => g.Key).Take(4).ToList();
            var trail = new List<(long System, DateTime Time)>();
            foreach (var sighting in track)
            {
                var point = (sighting.Kill.SystemId, sighting.Kill.Time);
                if (trail.Count > 0 && trail[^1].System == point.SystemId) trail[^1] = point;
                else trail.Add(point);
            }

            var last = track[^1].Kill;
            var alliance = attackers[0].AllianceId;
            return new Gang(org.Key, alliance, alliance is null ? attackers[0].CorporationId : null,
                pilots, ships, last.SystemId, last.Time, trail, perJump,
                GangProbability(pilots, trail.Count, now - last.Time, Prior(last.SystemId, now)),
                last, track[0].Pilots.Min(), track[^1].Pilots);
        })).OrderByDescending(g => g.LastSeen).ToList();
    }

    /// <summary>
    /// A logistic over the signs of a live roam: more pilots, a trail over several systems, seen
    /// recently; plus half the hour's prior where it was last seen (busy space keeps gangs around).
    /// </summary>
    internal static double GangProbability(int pilots, int systems, TimeSpan sinceSeen, double prior)
    {
        var score = -1.0 + Math.Min(1.5, 0.5 * (pilots - 1));
        if (systems >= 2) score += 0.8;
        if (systems >= 3) score += 0.5;
        if (sinceSeen > TimeSpan.FromMinutes(20)) score -= 1.5;
        else if (sinceSeen < TimeSpan.FromMinutes(5)) score += 0.5;
        score += 0.5 * prior;
        return Math.Round(1 / (1 + Math.Exp(-score)), 2);
    }

    /// <summary>
    /// What a gang means for the pilot: jumps away, whether it is closing in (its trail gets
    /// nearer on its latest usable leg), and the earliest it could arrive (jumps × seconds per jump − time since last seen).
    /// </summary>
    public static (int Jumps, bool Closing, TimeSpan Earliest)? Approach(Gang gang, Func<long, int?> jumpsTo, DateTime now)
    {
        if (jumpsTo(gang.LastSystem) is not { } jumps) return null;
        var distances = gang.Trail.Select(t => jumpsTo(t.System)).Where(d => d is not null).Select(d => d!.Value).ToList();
        var closing = distances.Count >= 2 && distances[^1] < distances[^2];
        var earliest = TimeSpan.FromSeconds(Math.Max(0, jumps * gang.SecondsPerJump - (now - gang.LastSeen).TotalSeconds));
        return (jumps, closing, earliest);
    }
}
