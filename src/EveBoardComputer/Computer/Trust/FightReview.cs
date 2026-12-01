namespace EveBoardComputer.Computer;

public sealed record FightEstimate(DateTime At, string? Tank, double? IncomingDps, double? OutgoingDps, double? TimeToHull)
{
    public double? RangeKm { get; init; }
    public string? Application { get; init; }
    public int? GrazedPercent { get; init; }
    public int? MissedPercent { get; init; }
    public string? NpcCounts { get; init; }
    public string? NpcDamage { get; init; }
    public double? CapEmptySeconds { get; init; }
    public double? NeutralizedGj { get; init; }

    internal static FightEstimate? From(IReadOnlyList<FightSample> samples)
    {
        var first = samples.FirstOrDefault();
        if (first is null) return null;
        // A single hit, or a short burst before the damage window has filled, is poor rate evidence.
        var mature = samples.Where(s => (s.At - first.At).TotalSeconds >= FightState.DamageWindowSeconds).ToList();
        var sample = mature.Where(s => s.Tank is not null).MinBy(s => s.TankPct)
            ?? mature.Where(s => s.IncomingDps > 0 || s.OutgoingDps is > 0).MaxBy(s => s.IncomingDps)
            ?? samples.Where(s => s.Tank is not null).MinBy(s => s.TankPct)
            ?? samples.LastOrDefault(s => s.Shots is { Shots: >= 8 } || s.NeutralizedGj > 0
                || s.EnemyCounts?.Any(c => c.Confident) == true || s.NpcDamage is not null);
        if (sample is null) return null;
        var hasWindow = (sample.At - first.At).TotalSeconds >= FightState.DamageWindowSeconds;
        var range = samples.LastOrDefault(s => s.Range is { Confident: true })?.Range;
        var shots = samples.LastOrDefault(s => s.Shots is { Shots: >= 8 })?.Shots;
        var npcs = samples.LastOrDefault(s => s.EnemyCounts?.Any(c => c.Confident) == true)?.EnemyCounts;
        var cap = samples.Where(s => s.Capacitor is { Usage: > 0, SecondsLeft: not null }).MinBy(s => s.Capacitor!.SecondsLeft)?.Capacitor;
        var neuted = samples.Max(s => s.NeutralizedGj);
        return new(sample.At, sample.Tank, hasWindow && sample.IncomingDps > 0 ? Math.Round(sample.IncomingDps) : null,
            hasWindow && sample.OutgoingDps is > 0 ? Math.Round(sample.OutgoingDps.Value) : null,
            hasWindow && sample.TimeToHull is { } seconds ? Math.Round(seconds) : null)
        {
            RangeKm = range?.Km,
            Application = range?.Regime,
            GrazedPercent = shots is { Hits: > 0 } ? (int)Math.Round(shots.WeakOfHits * 100) : null,
            MissedPercent = shots is not null ? (int)Math.Round(100.0 * shots.Misses / shots.Shots) : null,
            NpcCounts = npcs is null ? null : string.Join(", ", npcs.Where(c => c.Confident).Take(3).Select(c => c.Label)),
            NpcDamage = samples.LastOrDefault(s => s.NpcDamage is not null)?.NpcDamage,
            CapEmptySeconds = cap?.SecondsLeft,
            NeutralizedGj = neuted is > 0 ? neuted : null
        };
    }
}

public sealed record FightReview(string Id, long? PilotId, string? Pilot, string? Ship, string? System, DateTime? Start, DateTime At,
    string Outcome, string? KillmailId, string? Attackers, long? DamageTaken, long? DamageDealt, IReadOnlyList<AutopsyEvent> Timeline,
    FightEstimate? Estimate, string? Counterfactual, string? Change)
{
    public bool KillmailOnly => Start is null && KillmailId is not null;
    public FightEvidence? Evidence { get; init; }
    public IReadOnlyList<DebriefCall> Duels { get; init; } = [];

    internal const string LossPrefix = "loss-";

    internal static FightReview Build(Debrief? fight, Autopsy? loss)
    {
        var timeline = fight?.Timeline.ToList() ?? loss?.Timeline.Where(e => !e.Context && !e.Estimated).Select(FightCallText.HistoricalTimeline).OfType<AutopsyEvent>().ToList() ?? [];
        if (fight is not null)
        {
            timeline.AddRange(fight.Calls.Where(c => c.Rule != "fight.duel" && !FightCallText.Retired(c.Rule))
                .Select(c => new AutopsyEvent(c.At, FightCallText.ForDisplay(c.Rule, c.Said), c.Outcome, c.Why)));
            if (fight.LeftAt is { } exit) timeline.Add(new(exit, fight.Ending));
            else if (loss is null) timeline.Add(new(fight.End, fight.Ending));
            if (loss is not null) timeline.Add(new(loss.At, "Ship destroyed"));
        }
        else if (loss is { RecordedAt: null })
            timeline = [new(loss.At, "Ship destroyed")];
        var counterfactual = loss?.Counterfactual is { } summary ? FightCallText.HistoricalSummary(summary) : null;
        var finding = loss is null ? fight?.Change.Select(FightCallText.FindingForDisplay).FirstOrDefault(line => line is not null) : null;
        var evidence = loss?.Evidence ?? fight?.Evidence;
        if (loss is not null && evidence is not null && !evidence.Markers.Any(m => m.Kind == FightMarker.Loss))
            evidence = evidence.Through(loss.At, FightMarker.Loss);
        if (evidence is not null)
            timeline.AddRange(evidence.Markers.Where(m => m.Until is not null || m.Kind == FightMarker.ShieldDepleted)
                .Select(m => new AutopsyEvent(m.At, m.Until is { } until && until > m.At
                    ? $"{m.Label} · until {EveTime.ElapsedSeconds(evidence.Start, until)}" : m.Label)
                    { Estimated = m.Kind == FightMarker.ShieldDepleted }));
        return new(fight?.Id ?? LossPrefix + loss!.Id, fight?.Encounter?.CharacterId ?? loss?.PilotId, fight?.Pilot ?? loss?.Pilot,
            fight?.Ship ?? loss?.Ship, fight?.System ?? loss?.System, fight?.Start ?? loss?.RecordedAt,
            loss?.At ?? fight!.LeftAt ?? fight.End, loss is not null || fight?.Lost == true ? "Ship lost" : fight!.Ending,
            loss?.Id ?? fight?.AutopsyId, loss?.Attackers, evidence?.DamageIn, evidence?.DamageOut,
            timeline.Where(e => loss is null || e.At <= (evidence?.End ?? loss.At)).OrderBy(e => e.At).TakeLast(30).ToList(),
            evidence?.HasLogGap == true ? null : loss is null ? fight?.Estimate : loss.Estimate ?? (fight?.Estimate is { } e && e.At <= loss.At ? e : null),
            evidence?.HasLogGap == true ? null : counterfactual, finding)
        {
            Evidence = evidence,
            Duels = fight?.Calls.Where(c => c.Rule == "fight.duel" && (loss is null || c.At <= loss.At)).ToList() ?? loss?.Duels ?? []
        };
    }

    internal static List<AutopsyEvent> TurningPoints(IReadOnlyList<FightSample> samples, IReadOnlyList<DebriefCall> calls)
    {
        var timeline = new List<AutopsyEvent>();
        if (samples.FirstOrDefault() is { } first) timeline.Add(new(first.At, "Combat logged"));
        if (samples.FirstOrDefault(s => s.Player is not null) is { } contact
            && !calls.Any(c => c.Rule is "fight.player" or "fight.under_fire"))
            timeline.Add(new(contact.At, $"Player contact · {contact.Player}"));
        var lastTackler = (string?)null;
        foreach (var sample in samples)
        {
            if (sample.Tackler == lastTackler) continue;
            if (sample.Tackler is null)
                timeline.Add(new(sample.At, "Tackle signal expired"));
            else if (!calls.Any(c => c.At == sample.At && c.Rule == "fight.tackle"))
                timeline.Add(new(sample.At, $"Tackle attempt · {sample.Tackler}"));
            lastTackler = sample.Tackler;
        }
        return timeline.OrderBy(e => e.At).TakeLast(24).ToList();
    }
}
