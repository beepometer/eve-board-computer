using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

public sealed record WatchRuleDraft(long PilotId, Guid TripId, string Trigger, int MaxJumps, string Delivery, DateTimeOffset? ExpiresAt);

public sealed record WatchMatch(string Title, string Place, string Source, int Jumps, DateTime EvidenceAt,
    long System, long Other);

public sealed record WatchRuleView(Guid Id, long PilotId, string Pilot, Guid TripId, string Destination,
    string Trigger, int MaxJumps, string Delivery, DateTime ExpiresAt, string Actor, string State, WatchMatch? LastMatch)
{
    internal bool Desktop => Delivery is "desktop" or "both";
    internal bool Phone => Delivery is "phone" or "both";
}

/// <summary>Evaluates locally armed rules against each pilot's remaining gate crossings.</summary>
internal sealed class AssistantWatches(ComputerOptions options, SettingsStore settings, RouteFeature routes,
    KillfeedFeature killfeed, ChatIntelFeature chat, AlertBus alerts, WriteReceipts receipts, TimeProvider time) : IBoardFeature
{
    internal const string AlertRule = "assistant.watch";
    internal const string FreshCamp = "fresh_camp";
    private static readonly TimeSpan Freshness = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(20);
    private readonly AssistantFile _file = new(options.Folder, "assistant-watches.json");
    private List<Rule>? _rules;

    private sealed record Rule(Guid Id, WatchRuleDraft Draft, DateTime ExpiresAt,
        string Actor, string State, Dictionary<string, DateTime>? NotifiedUntil = null);
    private sealed record Signal(long System, long Other, string Title, string Source, DateTime At, double? Confidence = null);
    private readonly record struct Crossing(long From, long To, int Jumps)
    {
        internal bool Matches(long system, long other) => (From == system && To == other) || (From == other && To == system);
        internal string Key => FormattableString.Invariant($"{Math.Min(From, To)}:{Math.Max(From, To)}");
    }

    public string Name => "assistant watches";
    private DateTime Now => time.GetUtcNow().UtcDateTime;

    internal WatchRuleView Propose(WatchRuleDraft draft, string actor)
    {
        if (draft.PilotId <= 0 || draft.TripId == Guid.Empty)
            throw new ArgumentException("Use the pilot_id and trip_id from eve_computer route.");
        if (draft.Trigger != FreshCamp || draft.MaxJumps is < 1 or > 10)
            throw new ArgumentException("Use fresh_camp with 1–10 jumps.");
        if (draft.Delivery is not ("desktop" or "phone" or "both"))
            throw new ArgumentException("Use desktop, phone or both.");

        return routes.ForWatchTrip(draft.PilotId, refresh: true, (fix, trip) =>
        {
            if (fix.Who?.CharacterId != draft.PilotId)
                throw new EngineCharacterMismatchException("The pilot is not linked.");
            if (trip is not { Tracking: true } || trip.Id != draft.TripId)
                throw new ArgumentException("Trip changed. Read eve_computer route again.");

            var now = Now;
            var expires = draft.ExpiresAt?.UtcDateTime ?? now + RouteWatch.Idle;
            if (expires <= now || expires > now.AddHours(24))
                throw new ArgumentException("Expiry must be within the next 24 hours.");

            var existing = ForTrip(draft.PilotId, trip, now).ToList();
            if (existing.Find(rule => rule.Draft == draft) is { } previous) return CurrentViews([previous], fix, trip, now).Single();
            if (existing.Count >= 6) throw new InvalidOperationException("Six watches on this trip.");
            var rule = new Rule(Guid.NewGuid(), draft, expires,
                WriteReceipt.AssistantActor(WriteSource.Assistant, actor)!, "proposed");
            Save(Rules.Append(rule), now);
            Record(rule, "Proposed", actor, WriteSource.Assistant);
            return View(rule, fix, trip);
        });
    }

    internal void SetState(long pilotId, Guid id, string expected, string state)
    {
        if ((expected, state) is not (("proposed", "armed") or ("proposed", "dismissed")
            or ("armed", "paused") or ("paused", "armed")))
            throw new ArgumentException("Invalid watch state.");

        routes.ForWatchTrip(pilotId, refresh: true, (fix, trip) =>
        {
            if (fix.Who?.CharacterId != pilotId)
                throw new EngineCharacterMismatchException("The pilot is not linked.");
            var now = Now;
            var current = trip is null ? null : ForTrip(pilotId, trip, now).FirstOrDefault(rule => rule.Id == id);
            if (current is null || current.State != expected)
                throw new InvalidOperationException("Watch changed.");
            var updated = Rules.Where(rule => rule.Id != id);
            Save(state == "dismissed" ? updated : updated.Append(current with { State = state }), now);
            Record(current, state switch { "armed" => "Armed", "paused" => "Paused", _ => "Dismissed" },
                "You", WriteSource.Manual);
            return true;
        });
    }

    internal WatchRuleView[] Views(long pilotId) => routes.ForWatchTrip(pilotId, refresh: false, (fix, trip) =>
    {
        var now = Now;
        return trip is null || fix.Who?.CharacterId != pilotId ? []
            : CurrentViews(ForTrip(pilotId, trip, now), fix, trip, now).ToArray();
    });

    internal WatchRuleView? CurrentAlert(long pilotId, bool phone, Guid? id = null)
        => Views(pilotId).Where(view => (id is null || view.Id == id) && (phone ? view.Phone : view.Desktop)
            && view.LastMatch is not null).MaxBy(view => view.LastMatch!.EvidenceAt);

    internal WatchRuleView? DesktopAlert(long pilotId, Guid id, string? place, DateTime evidenceAt)
        => routes.ForWatchTrip(pilotId, refresh: false, (fix, trip) =>
        {
            if (trip is null || fix.Who?.CharacterId != pilotId || !CanMatch(fix, trip)) return null;
            var now = Now;
            var rule = ForTrip(pilotId, trip, now).FirstOrDefault(rule =>
                rule.Id == id && rule.State == "armed" && rule.Draft.Delivery is "desktop" or "both");
            if (rule is null) return null;
            var hit = Matches(rule, fix, trip, CurrentSignals(fix, now)).Select(match => match.Hit)
                .FirstOrDefault(hit => hit.EvidenceAt == evidenceAt && hit.Place == place);
            return hit is null ? null : View(rule, fix, trip, hit);
        });

    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), time, stop);
            using var owner = settings.Ownership.TryEnter();
            if (owner is not null) Step();
        }
    }

    internal void Step() => routes.ForWatchTrips((fix, trip) =>
    {
        if (fix.Who is not { } pilot || trip is null || !CanMatch(fix, trip)) return;
        var now = Now;
        var armed = ForTrip(pilot.CharacterId, trip, now).Where(rule => rule.State == "armed").ToList();
        if (armed.Count == 0) return;

        var signals = CurrentSignals(fix, now);
        foreach (var rule in armed)
        {
            var notified = rule.NotifiedUntil?.Where(entry => entry.Value > now).ToDictionary() ?? [];
            var changed = false;
            var matches = new List<(WatchMatch Hit, double? Confidence)>();
            foreach (var (crossing, hit, confidence) in Matches(rule, fix, trip, signals).Reverse())
            {
                var previous = notified.GetValueOrDefault(crossing.Key);
                var until = hit.EvidenceAt + Quiet;
                if (until <= previous) continue;
                notified[crossing.Key] = until;
                changed = true;
                if (previous > now) continue;

                matches.Add((hit, confidence));
            }
            if (!changed) continue;
            var updated = rule with { NotifiedUntil = notified };
            Save(Rules.Select(row => row.Id == rule.Id ? updated : row), now);
            foreach (var (hit, confidence) in matches)
                alerts.Raise(2, "intel", $"{RouteFeature.CampAhead} · {hit.Title} · {hit.Place} · {JumpLabel(hit.Jumps)} · {hit.Source} · {pilot.Name} · {rule.Actor} watch",
                    facts: new AlertFacts(AlertRule, confidence, hit.System, hit.Place,
                        new { WatchId = rule.Id, rule.Draft.TripId, hit.Jumps, hit.Source, hit.EvidenceAt }, pilot.CharacterId));
        }
    });

    private Signal[] CurrentSignals(PilotFix fix, DateTime now) => Signals(fix, now).OrderByDescending(signal => signal.At).ToArray();

    private static IEnumerable<(Crossing Crossing, WatchMatch Hit, double? Confidence)> Matches(Rule rule, PilotFix fix,
        RouteFeature.WatchTrip trip, Signal[] signals)
    {
        foreach (var crossing in Crossings(trip.Route, rule.Draft.MaxJumps))
        {
            var signal = signals.FirstOrDefault(evidence => crossing.Matches(evidence.System, evidence.Other));
            if (signal is null) continue;
            var place = $"{fix.Sde!.Systems[signal.System].Name} / {fix.Sde.Systems[signal.Other].Name} gate";
            yield return (crossing, new(signal.Title, place, signal.Source, crossing.Jumps, signal.At, signal.System, signal.Other),
                signal.Confidence);
        }
    }

    private IEnumerable<WatchRuleView> CurrentViews(IEnumerable<Rule> rules, PilotFix fix, RouteFeature.WatchTrip trip, DateTime now)
    {
        Signal[]? signals = null;
        foreach (var rule in rules)
        {
            var hit = rule.State == "armed" && CanMatch(fix, trip)
                ? Matches(rule, fix, trip, signals ??= CurrentSignals(fix, now)).FirstOrDefault().Hit : null;
            yield return View(rule, fix, trip, hit);
        }
    }

    private IEnumerable<Signal> Signals(PilotFix fix, DateTime now)
    {
        if (settings.Current.Killfeed && fix.Sde is { } map)
        {
            var legs = routes.WatchFor(fix).Current is { } route
                ? RouteWatch.TravelLegs(route.Systems, route.Index, route.JumpsLeft) : [];
            foreach (var verdict in killfeed.RouteCamps(legs, map, now))
            {
                var camp = verdict.Evidence;
                if (verdict.Actionable && Fresh(camp.LastKill, now) && map.GateDestinations.TryGetValue(camp.GateId, out var other))
                    yield return new(camp.SystemId, other, "Likely camp", GateReport.CampSource(camp), camp.LastKill, camp.Probability);
            }
        }
        foreach (var report in chat.Gates(fix.Who!.CharacterId, now))
            if (report.Hostile && Fresh(report.At, now))
                yield return new(report.System, report.Other, "Hostiles reported", report.Channel, report.At);
    }

    private static IEnumerable<Crossing> Crossings(RouteWatch.State route, int maxJumps)
    {
        var count = Math.Min(maxJumps, route.JumpsLeft);
        for (var jump = 1; jump <= count; jump++)
            yield return new(route.Systems[route.Index + jump - 1], route.Systems[route.Index + jump], jump);
    }

    private bool CanMatch(PilotFix fix, RouteFeature.WatchTrip trip)
        => trip.Tracking && fix.Online && settings.Current is { Enabled: true } config
            && (config.Killfeed || config.ChatIntel) && config.Events.GetValueOrDefault("intel")?.Enabled != false;

    private static bool Fresh(DateTime at, DateTime now) => at <= now && now - at < Freshness;

    internal static string JumpLabel(int jumps) => jumps == 1 ? "1 jump" : $"{jumps} jumps";

    private WatchRuleView View(Rule rule, PilotFix fix, RouteFeature.WatchTrip trip, WatchMatch? match = null)
        => new(rule.Id, rule.Draft.PilotId, fix.Who!.Name, trip.Id, trip.Destination, rule.Draft.Trigger,
            rule.Draft.MaxJumps, rule.Draft.Delivery, rule.ExpiresAt, rule.Actor,
            rule.State == "armed" && !CanMatch(fix, trip) ? "waiting" : rule.State, match);

    private IEnumerable<Rule> ForTrip(long pilot, RouteFeature.WatchTrip trip, DateTime now)
        => Rules.Where(rule => rule.ExpiresAt > now && rule.Draft.PilotId == pilot && rule.Draft.TripId == trip.Id);

    // All access happens under RouteFeature's trip lock so evaluating and pausing cannot race.
    private List<Rule> Rules => _rules ??= _file.Locked(path => AssistantFile.Read<List<Rule>>(path) ?? []);

    private void Save(IEnumerable<Rule> rows, DateTime now)
    {
        var alive = rows.Where(rule => rule.ExpiresAt > now).ToList();
        _file.Locked(path => { AssistantFile.Write(path, alive); return true; });
        _rules = alive;
    }

    private void Record(Rule rule, string outcome, string actor, WriteSource source)
        => receipts.Record(actor, rule.Draft.PilotId, "assistant_watch", rule.Id.ToString(), "Fresh camp", outcome, source);
}
