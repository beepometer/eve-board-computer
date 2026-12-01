using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

public sealed record WatchRuleDraft(long PilotId, Guid TripId, string Trigger, int MaxJumps, string Delivery, DateTimeOffset? ExpiresAt);

public sealed record WatchMatch(string Title, string Place, string Source, int Jumps, DateTime EvidenceAt,
    DateTime FiredAt, long System, long Other);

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
        string Actor, string State, WatchMatch? LastMatch = null, Dictionary<string, DateTime>? NotifiedUntil = null);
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
            if (existing.Find(rule => rule.Draft == draft) is { } previous) return View(previous, fix, trip);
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
        trip is null || fix.Who?.CharacterId != pilotId ? []
            : ForTrip(pilotId, trip, Now).Select(rule => View(rule, fix, trip)).ToArray());

    internal WatchRuleView? CurrentAlert(long pilotId, bool phone, Guid? id = null)
        => routes.ForWatchTrip(pilotId, refresh: false, (fix, trip) =>
        {
            if (trip is null || fix.Who?.CharacterId != pilotId || !CanMatch(fix, trip)) return null;
            var now = Now;
            return ForTrip(pilotId, trip, now)
                .Where(rule => rule.State == "armed" && (id is null || rule.Id == id))
                .Select(rule => View(rule, fix, trip))
                .Where(view => phone ? view.Phone : view.Desktop)
                .Select(view =>
                {
                    if (view.LastMatch is not { } hit || !Fresh(hit.EvidenceAt, now)) return null;
                    var crossing = Crossings(trip.Route, view.MaxJumps).FirstOrDefault(gate => gate.Matches(hit.System, hit.Other));
                    return crossing.Jumps > 0 ? view with { LastMatch = hit with { Jumps = crossing.Jumps } } : null;
                })
                .OfType<WatchRuleView>()
                .MaxBy(view => view.LastMatch!.FiredAt);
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

        var signals = Signals(fix, now).OrderByDescending(signal => signal.At).ToArray();
        foreach (var rule in armed)
        {
            var notified = rule.NotifiedUntil?.Where(entry => entry.Value > now).ToDictionary() ?? [];
            var changed = false;
            var matches = new List<(WatchMatch Hit, double? Confidence)>();
            // If several gates match at once, retain the nearest one on the board.
            foreach (var crossing in Crossings(trip.Route, rule.Draft.MaxJumps).Reverse())
            {
                var signal = signals.FirstOrDefault(evidence => crossing.Matches(evidence.System, evidence.Other));
                if (signal is null) continue;
                var previous = notified.GetValueOrDefault(crossing.Key);
                var until = signal.At + Quiet;
                if (until <= previous) continue;
                notified[crossing.Key] = until;
                changed = true;
                if (previous > now) continue;

                var place = $"{fix.Sde!.Systems[signal.System].Name} / {fix.Sde.Systems[signal.Other].Name} gate";
                matches.Add((new(signal.Title, place, signal.Source, crossing.Jumps, signal.At, now,
                    signal.System, signal.Other), signal.Confidence));
            }
            if (!changed) continue;
            var updated = rule with { NotifiedUntil = notified, LastMatch = matches.Count == 0 ? rule.LastMatch : matches[^1].Hit };
            Save(Rules.Select(row => row.Id == rule.Id ? updated : row), now);
            foreach (var (hit, confidence) in matches)
                alerts.Raise(2, "intel", $"{hit.Title} · {hit.Place} · {JumpLabel(hit.Jumps)} · {hit.Source} · {pilot.Name} · {rule.Actor} watch",
                    facts: new AlertFacts(AlertRule, confidence, hit.System, hit.Place,
                        new { WatchId = rule.Id, rule.Draft.TripId, hit.Jumps, hit.Source, hit.EvidenceAt, hit.FiredAt }, pilot.CharacterId));
        }
    });

    private IEnumerable<Signal> Signals(PilotFix fix, DateTime now)
    {
        if (settings.Current.Killfeed)
            foreach (var camp in killfeed.Threats.Camps(now))
                if (RouteService.CampRank(camp) == 3 && Fresh(camp.LastKill, now)
                    && fix.Sde!.GateDestinations.TryGetValue(camp.GateId, out var other))
                    yield return new(camp.SystemId, other, "Likely camp", "Killmails", camp.LastKill, camp.Probability);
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

    private WatchRuleView View(Rule rule, PilotFix fix, RouteFeature.WatchTrip trip)
        => new(rule.Id, rule.Draft.PilotId, fix.Who!.Name, trip.Id, trip.Destination, rule.Draft.Trigger,
            rule.Draft.MaxJumps, rule.Draft.Delivery, rule.ExpiresAt, rule.Actor,
            rule.State == "armed" && !CanMatch(fix, trip) ? "waiting" : rule.State, rule.LastMatch);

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
