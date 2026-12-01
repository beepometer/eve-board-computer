using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using EveBoardComputer.Computer;
using EveBoardComputer.Dogma;
using EveBoardComputer.Logs;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services.Abyss;

internal sealed record AbyssLogRoom(int Index, DateTime Start, DateTime? End, Dictionary<string, int> MinimumCounts,
    long DamageTaken = 0, double? MinHullPct = null, double? MinArmorPct = null,
    double? MinShieldPct = null, string? HpSource = null, string? StartSource = null, string? EndSource = null,
    DateTime? LastNpcAt = null);
internal sealed record AbyssRoomResumption(AbyssLogRoom Previous, DateTime PreviousEnd, AbyssLogRoom Next);
internal sealed record AbyssLoadout(string Key, long Hull, int Build, string Trace, string? Mode,
    FitParser.ParsedModule[] Modules, FitParser.ParsedDrone[] Drones, Dictionary<long, long> Cargo,
    DateTimeOffset? AssetSnapshotAt = null, DateTimeOffset? ChargeSnapshotAt = null)
{
    public static AbyssLoadout Capture(FitAnalysisService.PreparedFit fit, FitEngine engine, string trace,
        IReadOnlyDictionary<long, int>? supplies = null)
    {
        var cargo = new Dictionary<long, long>(fit.Fit.Cargo);
        if (supplies is not null)
            foreach (var (id, count) in supplies) cargo[id] = count;
        var modules = fit.Fit.Modules.OrderBy(m => m.Flag, StringComparer.Ordinal).ToArray();
        var drones = fit.Fit.Drones.OrderBy(d => d.TypeId).ToArray();
        var source = new
        {
            fit.Fit.ShipTypeId, modules, drones, cargo = cargo.OrderBy(p => p.Key),
            skills = engine.Skills.OrderBy(s => s.TypeId).Select(s => new { s.TypeId, Level = engine.Get(s, 280) }),
            implants = engine.Implants.Select(i => i.TypeId).Order(),
            boosters = fit.Fit.Boosters.Order(), fit.Mode, fit.Sde.Build
        };
        return new(Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(source))),
            fit.Fit.ShipTypeId, fit.Sde.Build, trace, fit.Mode, modules, drones, cargo,
            fit.Fit.AssetSnapshotAt, fit.Fit.ChargeSnapshotAt);
    }
}

internal sealed record AbyssLogRun(DateTime Start, int? Tier, string? Weather, long? SystemId, bool EntryMarked, bool? Solo,
    string? Mode, string Outcome, DateTime LastEvidence, DateTime? End, List<AbyssLogRoom> Rooms, AbyssLoadout? Fit = null,
    bool? FleetActivation = null, int? Entrants = null, string? FilamentSource = null,
    long? LossKillmailId = null, string? LossCause = null, string? LossCauseEvidence = null,
    AbyssRoomResumption? Resumption = null);

internal sealed record AbyssRunReview(DateTime ObservedAt, int? Tier, string? Weather, string Outcome,
    double? ElapsedS, AbyssRoomSplit[] Rooms, bool EntryMarked, DateTime LastEvidence, double? ObservedElapsedS,
    string? FilamentSource, long? LossKillmailId, string? LossCause, string? LossCauseEvidence)
{
    internal static AbyssRunReview From(AbyssLogRun run)
    {
        double? Split(DateTime start, DateTime? end) => end is { } at && at >= start ? (at - start).TotalSeconds : null;
        var finished = run.Outcome is "completed" or "escaped" or "lost";
        // An exit or loss can close the log record even if a room transition was missed.
        var rooms = run.Rooms.Select((room, i) => new AbyssRoomSplit(room.Index > 0 ? room.Index : null,
            room.Index > 0 && room.StartSource != "combat_gap" && room.EndSource != "last_room_evidence" &&
                (i < run.Rooms.Count - 1 || room.Index == 3 && finished) ? Split(room.Start, room.End) : null,
            room.Start, room.End, room.StartSource, room.EndSource, room.MinimumCounts, room.DamageTaken, i + 1)).ToArray();
        return new(run.Start, run.Tier, run.Weather, finished ? run.Outcome : "end_unobserved",
            run.EntryMarked && finished ? Split(run.Start, run.End) : null, rooms, run.EntryMarked, run.LastEvidence,
            finished && !run.EntryMarked ? Split(run.Start, run.End) : null, run.FilamentSource, run.LossKillmailId,
            run.LossCause, run.LossCauseEvidence);
    }
}

internal sealed record AbyssRoomSplit(int? Room, double? ElapsedS, DateTime Start, DateTime? End,
    string? StartSource, string? EndSource, IReadOnlyDictionary<string, int> MinimumCounts, long DamageTaken, int Sequence);

internal sealed record AbyssLoss(long KillId, DateTime At, long Hull, string Trace, long[] Npcs, string Source);
internal sealed record AbyssPersonal(int Runs, int Comparable, IReadOnlyDictionary<string, int> Outcomes,
    int IdentifiedRooms, int ReachedRooms, IReadOnlyDictionary<string, int> FirstRoomTypes, int OccupancyUnknown);

/// <summary>Local-only evidence shared by the engine writer and the read-only MCP process.</summary>
public sealed partial class AbyssHistory(ComputerOptions options)
{
    private static readonly TimeSpan RunLimit = TimeSpan.FromMinutes(20);
    // Keep recordings eligible for late log evidence, and avoid reopening on a lingering pocket fix.
    private static readonly TimeSpan RunEvidenceWindow = RunLimit + TimeSpan.FromMinutes(3);
    private static readonly TimeSpan PositionReopenDelay = RunLimit + TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ActivationWindow = TimeSpan.FromMinutes(2);
    // NPC volleys normally recur within seconds. Allow a full minute of silence before looking for a new roster.
    private static readonly TimeSpan RoomCombatGap = TimeSpan.FromMinutes(1);
    // The opening volleys can name a shared NPC before showing a new one. Bound how far back to move damage.
    private static readonly TimeSpan ResumeWindow = TimeSpan.FromSeconds(15);
    // CCP SDE type for the environmental final blow on a warp-field collapse.
    private const long UnstableAbyssalDepths = 47465;

    private readonly object _gate = new();
    private readonly Dictionary<long, List<AbyssLogRun>> _runs = [];
    private readonly Dictionary<long, string> _lastFile = [];
    private readonly Dictionary<long, long> _lastSystem = [];
    private static readonly ConditionalWeakTable<SdeLite, HashSet<string>> NpcNames = new();
    private readonly Dictionary<long, (DateTime At, int Tier, string Weather, bool? Fleet)> _filaments = [];
    private readonly Dictionary<long, (DateTime At, string Mode)> _modes = [];
    private List<AbyssLoss>? _losses;
    private long? _followed;
    private string FollowedPath => Path.Combine(options.Folder, "abyss-followed.json");
    private string RunPath(long pilot) => Path.Combine(options.Folder, $"abyss-runs-{pilot}.json");
    private string LossPath => Path.Combine(options.Folder, "abyss-losses.json");

    internal static bool IsPocket(SdeLite? sde, long id) => sde?.Systems.GetValueOrDefault(id) is { } system
        && system.RegionId is >= 12000001 and <= 12000005 && id is >= 32000001 and <= 32000200;

    private static long? PocketByName(SdeLite? sde, string? name)
        => name is not null && sde?.SystemByName.TryGetValue(name, out var id) == true && IsPocket(sde, id) ? id : null;

    internal static bool IsNpc(SdeLite? sde, long id) => sde?.Types.GetValueOrDefault(id)?.GroupId is 1982 or 1997;

    internal static string? Trace(SdeLite sde, long hull)
    {
        var group = sde.Types.GetValueOrDefault(hull)?.GroupId;
        foreach (var (id, trace) in new[] { (57L, "cruiser"), (233L, "destroyer"), (92L, "frigate") })
            if (sde.TypeLists.GetValueOrDefault(id) is { } list &&
                (list.Types.Contains(hull) || group is { } g && list.Groups.Contains(g))) return trace;
        return null;
    }

    internal long? FollowedPilot() => Read<long>(FollowedPath).FirstOrDefault() is > 0 and var pilot ? pilot : null;

    internal void RememberFollowed(long pilot)
    {
        lock (_gate)
        {
            _followed ??= FollowedPilot();
            if (_followed == pilot) return;
            Save(FollowedPath, new[] { pilot });
            _followed = pilot;
        }
    }

    internal DateTime? TrackPosition(long pilot, SdeLite? sde, long system, DateTime now)
    {
        if (sde is null || system <= 0) return null;
        lock (_gate)
        {
            if (_lastSystem.GetValueOrDefault(pilot) == system) return null;
            _lastSystem[pilot] = system;
            return IsPocket(sde, system) ? Observe(pilot, null, [], sde, system, now) : null;
        }
    }

    internal DateTime? Observe(long pilot, string? file, IReadOnlyList<string> raw, SdeLite? sde, long? system, DateTime now,
        DateTime? positionAt = null)
    {
        if (sde is null) return null;
        lock (_gate)
        {
            var rows = RunsForWrite(pilot);
            var run = rows.LastOrDefault(r => r.End is null);
            var original = run;
            var changed = false;
            DateTime? opened = null;
            if (file is not null)
            {
                if (_lastFile.TryGetValue(pilot, out var previous) && string.CompareOrdinal(file, previous) < 0)
                    return null;
                _lastFile[pilot] = file;
            }
            var names = NpcNames.GetValue(sde, map => map.Types.Where(t => IsNpc(map, t.Key)).Select(t => t.Value.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase));

            foreach (var line in raw.Select(EveLogService.ParseGameLine).OfType<LogLine>())
            {
                var text = line.Text;
                if (rows.LastOrDefault()?.End is { } savedEnd && line.Time <= savedEnd)
                    continue;

                if (line.Category != "combat" && ConfirmedActivation().IsMatch(text) &&
                    Filament().Match(text) is { Success: true } filament)
                {
                    var tier = AbyssData.TierNumber(filament.Groups[1].Value);
                    if (tier.HasValue)
                    {
                        bool? fleet = text.Contains("fleet", StringComparison.OrdinalIgnoreCase) ? true
                            : text.Contains("solo", StringComparison.OrdinalIgnoreCase) ? false : null;
                        var weather = filament.Groups[2].Value.ToLowerInvariant();
                        if (run is null || line.Time - run.Start > RunEvidenceWindow)
                            _filaments[pilot] = (line.Time, tier.Value, weather, fleet);
                        else if (run.Tier is null && line.Time <= run.Start && run.Start - line.Time <= ActivationWindow)
                            run = run with { Tier = tier, Weather = weather, FleetActivation = fleet, FilamentSource = "activation_log" };
                    }
                }
                if (run is not null && line.Time < run.LastEvidence) continue;
                if (run is not null && line.Time - run.Start > RunEvidenceWindow)
                    End("unfinished", run.LastEvidence);

                if (line.Category != "combat" && TacticalMode().Match(text) is { Success: true } tactical)
                {
                    var mode = tactical.Groups[1].Value.ToLowerInvariant();
                    if (run is null) _modes[pilot] = (line.Time, mode);
                    else if (run.Mode is null) run = run with { Mode = mode };
                }

                var travel = Jump().Match(text);
                if (travel.Success)
                {
                    var from = PocketByName(sde, travel.Groups[1].Value);
                    var to = PocketByName(sde, travel.Groups[2].Value);
                    if (from is null && to is not null) Open(line.Time, to, marked: true);
                    else if (from is not null && to is null && run is not null) End("escaped", line.Time);
                    // A same-pocket transition is only a room marker when the conduit was confirmed.
                    continue;
                }

                if (run is null && line.Category != "combat" && Entry().IsMatch(text))
                    Open(line.Time, IsPocket(sde, system ?? 0) ? system : null, marked: true);
                if (line.Category == "combat")
                {
                    if (GamelogAnalyzer.TryReadHit(text) is { } hit)
                        RecordCombat(line.Time, hit.Incoming ? hit.Amount : 0, hit.Actor);
                    else if (CombatLogEffect.Parse(text) is { } effect)
                        RecordCombat(line.Time, 0, effect.Source, effect.Target);
                    else if (IncomingMiss().Match(text) is { Success: true } incoming && IsKnownNpc(incoming.Groups[1].Value))
                        RecordCombat(line.Time, 0, incoming.Groups[1].Value);
                    else if (OutgoingMiss().Match(text) is { Success: true } outgoing && IsKnownNpc(outgoing.Groups[1].Value))
                        RecordCombat(line.Time, 0, outgoing.Groups[1].Value);
                    continue;
                }
                if (run is null) continue;
                if (EnterRoom().IsMatch(text))
                {
                    var last = run.Rooms[^1];
                    if (run.Rooms.Count < 3 && line.Time > last.Start)
                    {
                        run.Rooms[^1] = last with { End = line.Time, EndSource = "transfer_log" };
                        run.Rooms.Add(new(last.Index == 0 ? 0 : last.Index + 1, line.Time, null, [], StartSource: "transfer_log"));
                        run = run with { LastEvidence = line.Time, Resumption = null };
                    }
                }
                else if (Completed().IsMatch(text))
                    End("completed", line.Time);
                else if (Lost().IsMatch(text))
                    End("lost", line.Time);
                else if (line.Category == "notify" && text.StartsWith("Cargo is too far away. Ship is on automatic approach to cargo.",
                    StringComparison.OrdinalIgnoreCase))
                    run = run with { LastEvidence = line.Time };
            }

            if (CanOpenFromPosition())
                Open(positionAt ?? now, system, marked: false);
            if (run is { SystemId: null } && IsPocket(sde, system ?? 0))
                run = run with { SystemId = system };
            if (run is not null && (changed || original != run))
            {
                if (rows.LastOrDefault()?.Start == run.Start) rows[^1] = run;
                else rows.Add(run);
                changed = true;
            }
            if (changed) Save(RunPath(pilot), rows);
            return opened;

            bool IsKnownNpc(string name) => names.Contains(name) || name is "Karybdis Tyrannos" or "Scylla Tyrannos";

            bool CanOpenFromPosition() => run is null && opened is null && IsPocket(sde, system ?? 0) &&
                (rows.LastOrDefault()?.End is not { } lastEnd || now - lastEnd > PositionReopenDelay);

            void RecordCombat(DateTime at, long damageTaken, params string[] actors)
            {
                var npcs = actors.Where(IsKnownNpc).ToArray();
                if (npcs.Length > 0 && CanOpenFromPosition() && now - at < RunLimit)
                {
                    // The first NPC event can reach the log in the same poll as the first pocket fix.
                    if (positionAt is { } observed && observed <= at)
                        Open(observed, system, marked: false);
                    else
                        Open(at, system, marked: false, inferredSource: "first_npc");
                }
                if (run is null) return;
                var current = run.Rooms[^1];
                var resumed = run.Resumption;
                if (resumed is not null && at - resumed.Next.Start > ResumeWindow) resumed = null;
                if (npcs.Length > 0 && run.Rooms.Count < 3 && current.LastNpcAt is { } last && at - last >= RoomCombatGap)
                    resumed = new(current with { MinimumCounts = new(current.MinimumCounts, StringComparer.OrdinalIgnoreCase) },
                        run.LastEvidence, new(current.Index == 0 ? 0 : current.Index + 1, at, null,
                            new(StringComparer.OrdinalIgnoreCase), StartSource: "combat_gap"));
                if (resumed is not null)
                {
                    foreach (var npc in npcs) resumed.Next.MinimumCounts.TryAdd(npc, 1);
                    if (npcs.Any(npc => !resumed.Previous.MinimumCounts.Keys.Contains(npc, StringComparer.OrdinalIgnoreCase)))
                    {
                        run.Rooms[^1] = resumed.Previous with { End = resumed.PreviousEnd, EndSource = "last_room_evidence" };
                        current = resumed.Next with { DamageTaken = current.DamageTaken - resumed.Previous.DamageTaken };
                        run.Rooms.Add(current);
                        resumed = null;
                    }
                }
                foreach (var npc in npcs) current.MinimumCounts.TryAdd(npc, 1);
                if (npcs.Length > 0) current = current with { LastNpcAt = at };
                run.Rooms[^1] = current with { DamageTaken = current.DamageTaken + damageTaken };
                run = run with { LastEvidence = at, Resumption = resumed };
            }

            void Open(DateTime at, long? location, bool marked, string inferredSource = "pocket_position")
            {
                if (run?.Start == at || rows.Any(r => r.Start == at)) return;
                if (run is not null) End("unfinished", run.LastEvidence);
                var hasLabel = _filaments.TryGetValue(pilot, out var hint)
                    && hint.At <= at && at - hint.At <= ActivationWindow;
                var label = hasLabel ? _filaments[pilot] : default;
                _filaments.Remove(pilot);
                var mode = _modes.Remove(pilot, out var observed) && observed.At <= at &&
                    at - observed.At <= TimeSpan.FromMinutes(2) ? observed.Mode : null;
                run = new(at, hasLabel ? label.Tier : null, hasLabel ? label.Weather : null, location, marked,
                    null, mode, "unfinished", at, null,
                    [new(marked ? 1 : 0, at, null, [], StartSource: marked ? "entry_log" : inferredSource)],
                    FleetActivation: hasLabel ? label.Fleet : null,
                    FilamentSource: hasLabel ? "activation_log" : null);
                opened = at;
                changed = true;
            }

            void End(string outcome, DateTime at)
            {
                if (run is null) return;
                run.Rooms[^1] = run.Rooms[^1] with { End = at, EndSource = outcome == "unfinished" ? "last_room_evidence" : "end_log",
                    MinHullPct = outcome == "lost" ? 0 : run.Rooms[^1].MinHullPct,
                    HpSource = outcome == "lost" ? "ship_loss" : run.Rooms[^1].HpSource };
                var stopped = run with { End = at, LastEvidence = at, Outcome = outcome, Resumption = null };
                if (outcome == "lost")
                {
                    var (cause, evidence) = ClassifyLoss(run, at, false, false, "loss_log");
                    stopped = stopped with { LossCause = cause, LossCauseEvidence = evidence };
                }
                if (rows.LastOrDefault()?.Start == stopped.Start) rows[^1] = stopped;
                else rows.Add(stopped);
                run = null;
                changed = true;
            }
        }
    }

    internal AbyssLogRun? ForCapture(long pilot, DateTime start)
    {
        lock (_gate)
            return RunsForWrite(pilot).LastOrDefault(r => r.Start == start && r.End is null && r.Fit is null);
    }

    internal void SaveFit(long pilot, DateTime start, AbyssLoadout fit)
    {
        lock (_gate)
        {
            var rows = RunsForWrite(pilot);
            var i = rows.FindLastIndex(r => r.Start == start);
            if (i < 0 || rows[i].End is not null) return;
            rows[i] = rows[i] with { Fit = fit with { Mode = rows[i].Mode }, Solo = fit.Trace == "cruiser" ? true : null,
                Entrants = fit.Trace == "cruiser" ? 1 : rows[i].Entrants };
            Save(RunPath(pilot), rows);
        }
    }

    internal void SampleHp(long pilot, DateTime at, double? shield, double? armor, double? hull)
    {
        if (shield is null && armor is null && hull is null) return;
        lock (_gate)
        {
            var rows = RunsForWrite(pilot);
            if (rows.LastOrDefault() is not { End: null } run || at > run.Start + RunLimit ||
                run.Rooms.LastOrDefault() is not { } room || at < room.Start)
                return;
            double? Floor(double? previous, double? sample) => sample is >= 0 and <= 1
                ? Math.Min(previous ?? 100, sample.Value * 100) : previous;
            run.Rooms[^1] = Sample(room);
            if (run.Resumption is { } resumed && at >= resumed.Next.Start && at - resumed.Next.Start <= ResumeWindow)
                rows[^1] = run with { Resumption = resumed with { Next = Sample(resumed.Next) } };
            Save(RunPath(pilot), rows);

            AbyssLogRoom Sample(AbyssLogRoom target) => target with
            {
                MinShieldPct = Floor(target.MinShieldPct, shield), MinArmorPct = Floor(target.MinArmorPct, armor),
                MinHullPct = Floor(target.MinHullPct, hull), HpSource = "pilot_anchor"
            };
        }
    }

    internal void MarkIdle(long pilot, DateTime now)
    {
        lock (_gate)
        {
            var rows = RunsForWrite(pilot);
            if (rows.LastOrDefault() is not { End: null } run || now - run.Start <= RunEvidenceWindow) return;
            rows[^1] = run with { End = run.LastEvidence, Resumption = null };
            Save(RunPath(pilot), rows);
        }
    }

    internal void ObserveKill(LiveKill kill, SdeLite? sde, long? followed)
    {
        if (kill.Esi is not { Victim: { } victim } mail) return;
        ObserveKill(kill.KillmailId, mail.KillmailTime, mail.SolarSystemId, victim.ShipTypeId, victim.CharacterId,
            mail.Attackers.Select(a => (a.CharacterId, a.ShipTypeId, a.FinalBlow)), victim.Items, sde, followed,
            $"CCP / {kill.FeedName}");
    }

    internal void ObserveKill(Killmail mail, SdeLite? sde, long pilot)
    {
        if (mail.Victim is not { } victim || victim.CharacterId != pilot) return;
        ObserveKill(mail.KillmailId, mail.KillmailTime, mail.SolarSystemId, victim.ShipTypeId, victim.CharacterId,
            (mail.Attackers ?? []).Select(a => (a.CharacterId, a.ShipTypeId, (bool?)a.FinalBlow)), victim.Items, sde, pilot, "CCP / ESI");
    }

    private void ObserveKill(long id, DateTime at, long system, long hull, long? victim,
        IEnumerable<(long? CharacterId, long? ShipTypeId, bool? FinalBlow)> attackers, List<KillmailItem>? items,
        SdeLite? sde, long? followed, string source)
    {
        if (sde is null || !IsPocket(sde, system) || Trace(sde, hull) is not { } trace) return;
        at = at.ToUniversalTime();
        var participants = attackers.ToArray();
        var npcs = participants.Where(a => a.CharacterId is null && a.ShipTypeId is { } type && IsNpc(sde, type))
            .Select(a => a.ShipTypeId!.Value).Distinct().Order().ToArray();
        lock (_gate)
        {
            if (npcs.Length > 0 && participants.All(a => a.CharacterId is null))
            {
                _losses ??= Read<AbyssLoss>(LossPath);
                if (!_losses.Any(k => k.KillId == id))
                {
                    var loss = new AbyssLoss(id, at, hull, trace, npcs, source);
                    Save(LossPath, [.. _losses, loss]);
                    _losses.Add(loss);
                }
            }

            // A loss can arrive after the pilot selection has changed.
            if (victim is not { } pilot || pilot != followed && !_runs.ContainsKey(pilot)) return;
            var rows = RunsForWrite(pilot);
            var i = rows.FindLastIndex(r => r.SystemId == system &&
                (r.Outcome == "unfinished" || r.Outcome == "escaped" && r.End >= at
                    || r.Outcome == "lost" && (r.LossKillmailId == id || r.LossKillmailId is null && r.End is { } logEnd &&
                        (logEnd - at).Duration() <= AbyssLossRecording.ClockTolerance)) &&
                at >= r.Start && at - r.Start <= RunEvidenceWindow && (r.Fit is null || r.Fit.Hull == hull));
            if (i < 0) return;

            var run = rows[i];
            var label = run.Tier is null && run.Weather is null && items is not null
                ? ConsumedFilament(run.Fit, items, sde, trace) : null;
            var evidenceEnd = run.LastEvidence > at && run.LastEvidence - at <= AbyssLossRecording.ClockTolerance ? run.LastEvidence : at;
            var finisher = participants.FirstOrDefault(a => a.FinalBlow == true);
            if (finisher.FinalBlow != true && participants is [{ FinalBlow: not false } only]) finisher = only;
            var collapse = finisher is { CharacterId: null, ShipTypeId: UnstableAbyssalDepths };
            var combatFinisher = !collapse && (finisher.CharacterId is > 0 || finisher.ShipTypeId is > 0);
            var (cause, evidence) = ClassifyLoss(run, at, collapse, combatFinisher, "killmail");
            // A later feed can have fewer attacker fields than the first one.
            if (run.LossCauseEvidence == "killmail_unstable_abyssal_depths" ||
                evidence is null or "killmail" && run.LossCauseEvidence == "killmail_final_blow")
                (cause, evidence) = (run.LossCause, run.LossCauseEvidence);
            var rooms = run.Rooms.ToList();
            var roomIndex = rooms.FindLastIndex(r => r.Start <= at);
            if (roomIndex >= 0)
                rooms[roomIndex] = rooms[roomIndex] with { End = evidenceEnd, EndSource = "killmail", MinHullPct = 0, HpSource = "ship_loss" };
            var updated = run with
            {
                Outcome = "lost", End = at, LastEvidence = evidenceEnd, Rooms = rooms, LossKillmailId = id,
                LossCause = cause, LossCauseEvidence = evidence, Resumption = null,
                Tier = run.Tier ?? label?.Tier, Weather = run.Weather ?? label?.Weather,
                FilamentSource = label is null ? run.FilamentSource : "cargo_delta",
                Fit = run.Fit is null ? null : run.Fit with { Mode = run.Mode }
            };
            var saved = rows.ToArray();
            saved[i] = updated;
            Save(RunPath(pilot), saved);
            rows[i] = updated;
        }
    }

    private static (string? Cause, string? Evidence) ClassifyLoss(AbyssLogRun run, DateTime at, bool collapse,
        bool combatFinisher, string source)
    {
        if (collapse) return ("timer_expired", "killmail_unstable_abyssal_depths");
        if (combatFinisher) return ("destroyed", "killmail_final_blow");
        // An ESI entry is an upper bound on when the run started. The measured interval is a lower bound.
        if (at - run.Start >= RunLimit) return ("timer_expired", run.EntryMarked ? "entry_clock" : "observed_clock_lower_bound");
        return run.EntryMarked ? ("destroyed", source) : (null, null);
    }

    private static (int Tier, string Weather)? ConsumedFilament(AbyssLoadout? fit, List<KillmailItem> items,
        SdeLite sde, string trace)
    {
        if (fit is null) return null;
        const int cargoFlag = 5;
        var remaining = items.Where(i => i.Flag == cargoFlag).GroupBy(i => i.ItemTypeId)
            .ToDictionary(g => g.Key, g => g.Sum(i => (i.QuantityDestroyed ?? 0) + (i.QuantityDropped ?? 0)));
        var required = AbyssTrace.All.Single(t => t.Name == trace).Filaments;
        var changes = fit.Cargo.Where(stack => sde.Types.GetValueOrDefault(stack.Key)?.GroupId == 1979 &&
            stack.Value > remaining.GetValueOrDefault(stack.Key)).ToArray();
        if (changes.Length != 1 || changes[0].Value - remaining.GetValueOrDefault(changes[0].Key) != required)
            return null;

        var match = Filament().Match(sde.Types[changes[0].Key].Name);
        return match.Success && AbyssData.TierNumber(match.Groups[1].Value) is { } tier
            ? (tier, match.Groups[2].Value.ToLowerInvariant()) : null;
    }

    internal IReadOnlyList<AbyssLoss> Losses(string trace, long hull) => Read<AbyssLoss>(LossPath)
        .Where(r => r.Trace == trace).OrderByDescending(r => r.Hull == hull).ThenByDescending(r => r.At).Take(8).ToArray();

    internal AbyssRunReview? LastRun(long pilot)
        => Runs(pilot).MaxBy(r => r.Start) is { } run ? AbyssRunReview.From(run) : null;

    internal IReadOnlyList<AbyssLogRun> Runs(long pilot) => Read<AbyssLogRun>(RunPath(pilot));

    internal static AbyssPersonal Summarize(IReadOnlyList<AbyssLogRun> runs, int tier, string weather,
        AbyssLoadout fit, Func<string, string?> family)
    {
        var cell = runs.Where(r => r.Tier == tier && r.Weather == weather).ToArray();
        // Old Solo flags on multi-seat traces were inferred from activation wording.
        static int? Occupancy(AbyssLogRun run) => run.Entrants ?? (run.Fit?.Trace == "cruiser" ? 1 : null);
        var comparable = cell.Where(r => r.EntryMarked && Occupancy(r) == 1 &&
            r.Fit is { ChargeSnapshotAt: { } observed } recorded && observed > r.Start && recorded.Key == fit.Key
            && (fit.Mode is null || r.Mode == fit.Mode)).ToArray();
        var outcomes = cell.GroupBy(r => r.Outcome).ToDictionary(g => g.Key, g => g.Count());
        var rooms = cell.SelectMany(r => r.Rooms).Where(r => r.Index > 0).ToArray();
        var first = rooms.Where(r => r.Index == 1).Select(RoomType).OfType<string>()
            .GroupBy(r => r).ToDictionary(g => g.Key, g => g.Count());
        return new(cell.Length, comparable.Length, outcomes, rooms.Count(r => RoomType(r) is not null), rooms.Length, first, cell.Count(r => Occupancy(r) is null));

        string? RoomType(AbyssLogRoom room)
        {
            var found = room.MinimumCounts.Keys.Select(family).OfType<string>().Distinct().ToArray();
            return found.Length == 0 ? null : found.Length == 1 ? found[0] : "mixed";
        }
    }

    private List<AbyssLogRun> RunsForWrite(long pilot)
    {
        if (!_runs.TryGetValue(pilot, out var rows)) _runs[pilot] = rows = Read<AbyssLogRun>(RunPath(pilot));
        return rows;
    }

    internal static List<T> Read<T>(string path)
    {
        try
        {
            // A concurrent tray write atomically replaces the file, including while Windows has a reader open.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<List<T>>(stream) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    internal static void Save<T>(string path, IReadOnlyList<T> rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(rows));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    [GeneratedRegex(@"^Jumping from (.+?) to (.+?)[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex Jump();

    [GeneratedRegex(@"\b(Tranquil|Calm|Agitated|Fierce|Raging|Chaotic|Cataclysmic) (Dark|Electrical|Exotic|Firestorm|Gamma) Filament\b", RegexOptions.IgnoreCase)]
    private static partial Regex Filament();

    [GeneratedRegex(@"^(?:You (?:have )?activated\b|(?:The )?Abyssal filament (?:has been )?activated\b)", RegexOptions.IgnoreCase)]
    private static partial Regex ConfirmedActivation();

    [GeneratedRegex(@"^(?:You (?:have )?entered (?:the )?Abyssal Deadspace|Abyssal Deadspace entered)[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex Entry();

    [GeneratedRegex(@"^(?:You (?:jump|jumped|have jumped|pass|passed) through (?:the )?Transfer Conduit|Transfer Conduit jump complete)[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex EnterRoom();

    [GeneratedRegex(@"^(?:You (?:jump|jumped|have jumped|pass|passed) through (?:the )?Origin Conduit|You (?:have )?successfully exited (?:the )?Abyssal Deadspace)[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex Completed();

    [GeneratedRegex(@"^(?:Your ship (?:has been |was )?destroyed(?: in (?:the )?Abyssal Deadspace)?|You died in (?:the )?Abyssal Deadspace)[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex Lost();

    [GeneratedRegex(@"^(?:You (?:have )?activated (?:the )?|Switched to )(Defense|Sharpshooter|Propulsion) Mode[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex TacticalMode();

    [GeneratedRegex(@"^(.+?) misses you completely\b", RegexOptions.IgnoreCase)]
    private static partial Regex IncomingMiss();

    [GeneratedRegex(@"^Your .+? misses (.+?) completely\b", RegexOptions.IgnoreCase)]
    private static partial Regex OutgoingMiss();
}
