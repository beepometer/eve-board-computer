using System.Globalization;
using System.Text.RegularExpressions;
using EveBoardComputer.Logs;

namespace EveBoardComputer.Services.Abyss;

internal enum AbyssEventKind { IncomingHit, IncomingMiss, OutgoingHit, OutgoingMiss, Neut, Scram, Point, Web, Loot, HostileContact }

internal sealed partial record AbyssReportEvent(DateTime At, AbyssEventKind Kind, string Actor, bool Npc = false,
    long Damage = 0, string? Weapon = null, string? Quality = null, double? Gj = null, bool LootTarget = false)
{
    internal bool Shot => Kind is AbyssEventKind.IncomingHit or AbyssEventKind.IncomingMiss
        or AbyssEventKind.OutgoingHit or AbyssEventKind.OutgoingMiss;
    internal bool LootActivity => Kind == AbyssEventKind.Loot || LootTarget;

    internal static AbyssReportEvent? Read(LogLine line, Func<string, bool> isNpc, string? listener)
    {
        var (at, text) = (line.Time, line.Text);
        if (line.Category == "combat")
        {
            if (GamelogAnalyzer.TryReadHit(text) is { } hit)
                return new(at, hit.Incoming ? AbyssEventKind.IncomingHit : AbyssEventKind.OutgoingHit,
                    hit.Actor, isNpc(hit.Actor), hit.Amount, hit.Weapon, hit.Quality, LootTarget: !hit.Incoming && IsLoot(hit.Actor));
            if (IncomingMiss().Match(text) is { Success: true } incoming)
                return new(at, AbyssEventKind.IncomingMiss, incoming.Groups[1].Value, isNpc(incoming.Groups[1].Value));
            if (OutgoingMiss().Match(text) is { Success: true } outgoing)
            {
                var actor = outgoing.Groups[2].Value;
                return new(at, AbyssEventKind.OutgoingMiss, actor, isNpc(actor), Weapon: outgoing.Groups[1].Value,
                    LootTarget: IsLoot(actor));
            }
            if (Neutralized().Match(text) is { Success: true } neut && isNpc(neut.Groups[2].Value) &&
                double.TryParse(neut.Groups[1].Value, CultureInfo.InvariantCulture, out var gj))
                return new(at, AbyssEventKind.Neut, neut.Groups[2].Value, true, Gj: gj);
        }
        if (line.Category is "combat" or "notify" or "warning" && CombatLogEffect.Parse(text) is { } effect)
        {
            if (isNpc(effect.Source) && effect.IsIncoming(listener))
                return new(at, effect.Kind switch
                {
                    "scram" => AbyssEventKind.Scram, "point" => AbyssEventKind.Point, "web" => AbyssEventKind.Web,
                    _ => AbyssEventKind.Neut
                }, effect.Source, true);
            if (isNpc(effect.Target))
                return new(at, AbyssEventKind.HostileContact, effect.Target, true);
        }
        if (line.Category == "notify" && LootNotice().IsMatch(text))
            return new(at, AbyssEventKind.Loot, "");
        return null;
    }

    private static bool IsLoot(string actor) => actor.StartsWith("Triglavian ", StringComparison.OrdinalIgnoreCase)
        && (actor.EndsWith(" Cache", StringComparison.OrdinalIgnoreCase)
            || actor.EndsWith(" Extraction SubNode", StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"^(.+?) misses you completely\b", RegexOptions.IgnoreCase)]
    private static partial Regex IncomingMiss();

    [GeneratedRegex(@"^Your (?:group of )?(.+?) misses (.+?) completely\b", RegexOptions.IgnoreCase)]
    private static partial Regex OutgoingMiss();

    [GeneratedRegex(@"^(\d+(?:\.\d+)?) GJ energy neutralized (.+?)(?: - .+)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Neutralized();

    [GeneratedRegex(@"^(?:Cargo is too far away\. Ship is on automatic approach to cargo\.|You must be within [\d,.]+ meters of the container to (?:open it|remove items from it)\.)$", RegexOptions.IgnoreCase)]
    private static partial Regex LootNotice();
}

internal sealed record AbyssReportSample(DateTimeOffset At, double? ShieldPct = null, double? ArmorPct = null,
    double? HullPct = null, double? CapPct = null, double? SpeedMps = null, AbyssReportTarget[]? Targets = null, string? Source = null);
internal sealed record AbyssReportTarget(string Name, long? TypeId = null, double? DistanceM = null);

internal sealed record AbyssDamageReport(string Actor, long Damage, int Hits, int Misses, double? Dps,
    long? MaxDamage10S, Dictionary<string, int> Quality, DateTime FirstShotAt, DateTime LastShotAt, bool Npc, string? Weapon = null);
internal sealed record AbyssEwarEvent(DateTime At, string Kind, double? NeutralizedGj);
internal sealed record AbyssEwarReport(string Npc, double? NeutralizedGj, AbyssEwarEvent[] Events);
internal sealed record AbyssKillEstimate(string Npc, DateTime LastHitAt, double SecondsFromFirstCombat);
internal sealed record AbyssLootWindow(DateTime FirstEvidence, DateTime LastEvidence, double ObservedSpanS);
internal sealed record AbyssCombatReport(DateTime? FirstShotAt, DateTime? LastShotAt, double? CombatS,
    long LoggedDamageTaken, long LoggedDamageDealt, double? IncomingHpS, double? AppliedDps, AbyssDamageReport[] Incoming, AbyssDamageReport[] Outgoing, AbyssEwarReport[] Ewar);
internal sealed record AbyssReportRoom(int Sequence, int? Room, DateTime Start, DateTime? End, string? StartSource, string? EndSource,
    Dictionary<string, int> MinimumCounts, AbyssCombatReport Combat, double? IdleOrLootS, AbyssLootWindow? LootWindow,
    double? ObservedClearS, AbyssKillEstimate[] KillEstimates, AbyssRoomModel? Model = null);
internal sealed record AbyssReportClock(DateTime EntryObservedAt, string? EntrySource, bool EntryMarked, DateTime? EndObservedAt,
    string? EndSource, int BudgetS, double? UsedS, double? UsedLowerBoundS, double? ObservedLootWindowS);
internal sealed record AbyssReportLoss(long? KillmailId, string? KillmailUrl, string? Cause, string? Evidence);
internal sealed record AbyssRunReport(AbyssReportClock Clock, AbyssReportRoom[] Rooms, AbyssCombatReport Combat,
    AbyssReportLoss? Loss, AbyssCargoReport Cargo, AbyssReportSample[] Samples)
{
    internal const string TimingEvidence = "Combat spans first to last logged NPC contact in each room. Quiet time includes travel and loot. Loot windows span logged cache and container activity. Actual looting duration is unknown.";
    internal const string KillEvidence = "Last outgoing hit before a name stops appearing, with later NPC activity or room progression. Target swaps, range, missing logs and identical names make kills uncertain.";

    internal static AbyssRunReport Build(AbyssLogRun run)
    {
        var events = run.ReportEvents ?? [];
        var rooms = new AbyssReportRoom[run.Rooms.Count];
        var combatSeconds = new List<double>();
        var assignedEvents = new List<AbyssReportEvent>();
        for (var i = 0; i < rooms.Length; i++)
        {
            var room = run.Rooms[i];
            var next = i + 1 < rooms.Length ? run.Rooms[i + 1] : null;
            var startOffset = room.ReportEventOffset ?? events.FindIndex(e => e.At >= room.Start);
            var endOffset = next?.ReportEventOffset ?? (next is null ? events.Count : events.FindIndex(e => e.At >= next.Start));
            var lines = startOffset < 0 ? [] : events.Skip(startOffset)
                .Take((endOffset < 0 ? events.Count : endOffset) - startOffset)
                .Where(e => room.End is null || e.At <= room.End).OrderBy(e => e.At).ToArray();
            assignedEvents.AddRange(lines);
            var contact = lines.Where(e => e.Npc).ToArray();
            var combat = Span(contact);
            if (combat is { } seconds) combatSeconds.Add(seconds);
            var progressed = next is not null || rooms.Length == 3 && run.Outcome == "completed";
            var loot = lines.Where(e => e.LootActivity).ToArray();
            rooms[i] = new(i + 1, room.Index > 0 ? room.Index : null, room.Start, room.End, room.StartSource, room.EndSource,
                room.MinimumCounts, Summarize(lines, combat),
                room.End is { } end && combat is { } duration ? (end - room.Start).TotalSeconds - duration : null,
                loot.Length > 0 ? new(loot[0].At, loot[^1].At, Span(loot)!.Value) : null,
                progressed ? combat : null,
                contact.GroupBy(e => e.Actor, StringComparer.OrdinalIgnoreCase).Select(g =>
                {
                    var hit = g.LastOrDefault(e => e.Kind == AbyssEventKind.OutgoingHit);
                    return hit is not null && hit.At == g.Last().At && (progressed || contact[^1].At > hit.At)
                        ? new AbyssKillEstimate(g.Key, hit.At, (hit.At - contact[0].At).TotalSeconds) : null;
                }).OfType<AbyssKillEstimate>().OrderBy(e => e.LastHitAt).ToArray(), new("pending"));
        }
        var review = AbyssRunReview.From(run);
        var lootWindows = rooms.Select(r => r.LootWindow).OfType<AbyssLootWindow>().ToArray();
        return new(new(run.Start, rooms.FirstOrDefault()?.StartSource, run.EntryMarked,
                run.Outcome == "unfinished" ? null : run.End, run.ReportEndSource, AbyssSimulation.Budget,
                review.ElapsedS, run.Outcome == "unfinished" && run.LastEvidence > run.Start
                    ? (run.LastEvidence - run.Start).TotalSeconds : review.ObservedElapsedS,
                lootWindows.Length > 0 ? lootWindows.Sum(w => w.ObservedSpanS) : null),
            rooms, Summarize(assignedEvents.OrderBy(e => e.At).ToArray(), combatSeconds.Count > 0 ? combatSeconds.Sum() : null),
            run.Outcome == "lost" ? new(run.LossKillmailId, run.LossKillmailId is { } id ? $"https://zkillboard.com/kill/{id}/" : null,
                run.LossCause, run.LossCauseEvidence) : null,
            AbyssCargoReport.Initial(run), run.ReportSamples ?? []);
    }

    private static double? Span(AbyssReportEvent[] events)
        => events.Length == 0 ? null : (events[^1].At - events[0].At).TotalSeconds;

    private static AbyssCombatReport Summarize(AbyssReportEvent[] events, double? seconds)
    {
        var shots = events.Where(e => e.Shot).ToArray();
        var hostileShots = shots.Where(e => e.Npc).ToArray();
        var incoming = shots.Where(e => e.Kind is AbyssEventKind.IncomingHit or AbyssEventKind.IncomingMiss)
            .GroupBy(e => e.Actor, StringComparer.OrdinalIgnoreCase)
            .Select(g => Damage(g, incoming: true)).OrderByDescending(g => g.Damage).ToArray();
        var outgoing = shots.Where(e => e.Kind is AbyssEventKind.OutgoingHit or AbyssEventKind.OutgoingMiss)
            .GroupBy(e => (e.Actor, e.Weapon)).Select(g => Damage(g, incoming: false)).OrderByDescending(g => g.Damage).ToArray();
        var ewar = events.Where(e => e.Kind is AbyssEventKind.Scram or AbyssEventKind.Point or AbyssEventKind.Web or AbyssEventKind.Neut)
            .GroupBy(e => e.Actor, StringComparer.OrdinalIgnoreCase)
            .Select(g => new AbyssEwarReport(g.Key, g.Any(e => e.Gj.HasValue) ? g.Sum(e => e.Gj) : null,
                g.Select(e => new AbyssEwarEvent(e.At, e.Kind.ToString().ToLowerInvariant(), e.Gj)).ToArray())).ToArray();
        return new(hostileShots.FirstOrDefault()?.At, hostileShots.LastOrDefault()?.At, seconds,
            incoming.Sum(r => r.Damage), outgoing.Sum(r => r.Damage), Rate(hostileShots.Where(e => e.Kind == AbyssEventKind.IncomingHit).Sum(e => e.Damage)),
            Rate(hostileShots.Where(e => e.Kind == AbyssEventKind.OutgoingHit).Sum(e => e.Damage)), incoming, outgoing, ewar);

        double? Rate(long damage) => seconds > 0 ? Math.Round(damage / seconds.Value, 2) : null;

        AbyssDamageReport Damage(IEnumerable<AbyssReportEvent> group, bool incoming)
        {
            var rows = group.ToArray();
            var hits = rows.Where(e => e.Kind is AbyssEventKind.IncomingHit or AbyssEventKind.OutgoingHit).ToArray();
            var damage = hits.Sum(e => e.Damage);
            return new(rows[0].Actor, damage, hits.Length, rows.Length - hits.Length, rows[0].Npc ? Rate(damage) : null,
                incoming ? Peak10(hits) : null,
                hits.Select(e => e.Quality).Where(q => !string.IsNullOrEmpty(q)).GroupBy(q => q!)
                    .ToDictionary(g => g.Key, g => g.Count()),
                rows[0].At, rows[^1].At, rows[0].Npc, incoming ? null : rows[0].Weapon);
        }
    }

    private static long Peak10(AbyssReportEvent[] hits)
    {
        long peak = 0, window = 0;
        var first = 0;
        foreach (var hit in hits)
        {
            window += hit.Damage;
            while (hit.At - hits[first].At >= TimeSpan.FromSeconds(10))
                window -= hits[first++].Damage;
            peak = Math.Max(peak, window);
        }
        return peak;
    }
}
