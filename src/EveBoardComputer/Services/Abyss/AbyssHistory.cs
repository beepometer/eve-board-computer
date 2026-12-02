using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Globalization;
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
    DateTime? LastNpcAt = null, int? ReportEventOffset = null);
internal sealed record AbyssRoomResumption(AbyssLogRoom Previous, DateTime PreviousEnd, AbyssLogRoom Next);
internal sealed record AbyssLoadout(string Key, long Hull, int Build, string Trace, string? Mode,
    FitParser.ParsedModule[] Modules, FitParser.ParsedDrone[] Drones, Dictionary<long, long> Cargo,
    DateTimeOffset? AssetSnapshotAt = null, DateTimeOffset? ChargeSnapshotAt = null, long? ShipItemId = null,
    Dictionary<long, int>? Skills = null, long[]? Implants = null, long[]? Boosters = null)
{
    public string? CapacitorKey { get; init; }

    public static AbyssLoadout Capture(FitAnalysisService.PreparedFit fit, FitEngine engine, string trace,
        IReadOnlyDictionary<long, int>? supplies = null)
    {
        var cargo = new Dictionary<long, long>(fit.Fit.Cargo);
        if (supplies is not null)
            foreach (var (id, count) in supplies) cargo[id] = count;
        var modules = fit.Fit.Modules.OrderBy(m => m.Flag, StringComparer.Ordinal).ToArray();
        var drones = fit.Fit.Drones.OrderBy(d => d.TypeId).ToArray();
        var skills = engine.Skills.OrderBy(s => s.TypeId).ToDictionary(s => s.TypeId, s => (int)engine.Get(s, 280));
        var implants = engine.Implants.Select(i => i.TypeId).Order().ToArray();
        var boosters = fit.Fit.Boosters.Order().ToArray();
        var source = new
        {
            fit.Fit.ShipTypeId, modules, drones, cargo = cargo.OrderBy(p => p.Key),
            skills = skills.Select(s => new { TypeId = s.Key, Level = s.Value }),
            implants, boosters, fit.Mode, fit.Sde.Build
        };
        return new(Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(source))),
            fit.Fit.ShipTypeId, fit.Sde.Build, trace, fit.Mode, modules, drones, cargo,
            fit.Fit.AssetSnapshotAt, fit.Fit.ChargeSnapshotAt,
            fit.Fit.ShipInAssetSnapshot ? fit.Fit.ShipItemId : null, skills, implants, boosters)
        {
            // The calibrated spokes depend on the hull and its fitted capacitor capacity.
            CapacitorKey = FormattableString.Invariant($"{fit.Fit.ShipTypeId}:{engine.Get(engine.Ship, 482):R}")
        };
    }
}

internal sealed record AbyssLogRun(DateTime Start, int? Tier, string? Weather, long? SystemId, bool EntryMarked, bool? Solo,
    string? Mode, string Outcome, DateTime LastEvidence, DateTime? End, List<AbyssLogRoom> Rooms, AbyssLoadout? Fit = null,
    bool? FleetActivation = null, int? Entrants = null, string? FilamentSource = null,
    long? LossKillmailId = null, string? LossCause = null, string? LossCauseEvidence = null,
    AbyssRoomResumption? Resumption = null, List<AbyssReportEvent>? ReportEvents = null,
    string? ReportEndSource = null, AbyssRunReport? Report = null, AbyssReportSample[]? ReportSamples = null,
    DateTime? InferredStart = null)
{
    // The run and its HUD journal keep the same identity when an entry log corrects the clock.
    internal DateTime RecordingKey => InferredStart ?? Start;
}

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
            run.EntryMarked && finished && run.ReportEndSource != "position_exit" ? Split(run.Start, run.End) : null, rooms, run.EntryMarked, run.LastEvidence,
            run.ReportEndSource == "position_exit" ? Split(run.Start, run.LastEvidence)
                : finished && !run.EntryMarked ? Split(run.Start, run.End) : null, run.FilamentSource, run.LossKillmailId,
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
    private string RunDirectory(long pilot) => Path.Combine(options.Folder, $"abyss-runs-{pilot}");
    private string RunPath(long pilot, DateTime key) => Path.Combine(RunDirectory(pilot),
        key.Ticks.ToString(CultureInfo.InvariantCulture) + ".json");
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
            if (IsPocket(sde, system))
            {
                if (_lastSystem.GetValueOrDefault(pilot) == system) return null;
                var opened = Observe(pilot, null, [], sde, system, now, positionAt: now);
                _lastSystem[pilot] = system;
                return opened;
            }
            var rows = RunsForWrite(pilot);
            if (sde.Systems.ContainsKey(system) && rows.LastOrDefault() is { SystemId: { } pocket } run &&
                (run.End is null || run.ReportEndSource == "observation_deadline") &&
                IsPocket(sde, pocket) && now > run.LastEvidence && now - run.Start <= RunEvidenceWindow)
            {
                var ended = Close(run, "escaped", now, "position_exit");
                SaveRun(pilot, rows, rows.Count - 1, ended);
            }
            _lastSystem[pilot] = system;
            return null;
        }
    }

    internal DateTime? Observe(long pilot, string? file, IReadOnlyList<string> raw, SdeLite? sde, long? system, DateTime now,
        DateTime? positionAt = null, string? listener = null)
    {
        if (sde is null) return null;
        lock (_gate)
        {
            var rows = RunsForWrite(pilot);
            var run = rows.LastOrDefault(r => r.End is null);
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
                var saved = rows.LastOrDefault();
                // A real end marker may arrive after an inferred exit or after observation stopped.
                var travel = Jump().Match(text);
                var from = travel.Success ? PocketByName(sde, travel.Groups[1].Value) : null;
                var to = travel.Success ? PocketByName(sde, travel.Groups[2].Value) : null;
                var exit = from is not null && to is null;
                var completed = Completed().IsMatch(text);
                var lost = Lost().IsMatch(text);
                var endMarker = exit || completed || lost;
                if (run is { ReportEndSource: "position_exit", End: { } exitAt } && line.Time > exitAt && !endMarker)
                {
                    Store(Close(run, run.Outcome, exitAt, "position_exit"));
                    run = null;
                    saved = rows.LastOrDefault();
                }
                var reportEvent = AbyssReportEvent.Read(line, IsKnownNpc, listener);
                if (run is null && saved is { End: not null } &&
                    saved.ReportEndSource is "position_exit" or "observation_deadline" &&
                    line.Time >= saved.LastEvidence && line.Time - saved.Start <= RunEvidenceWindow)
                {
                    if (endMarker)
                        run = saved;
                    else if (saved.ReportEndSource == "position_exit" && line.Time > saved.LastEvidence &&
                        line.Time <= saved.End && reportEvent is not null)
                        run = saved;
                    else if (saved.ReportEndSource == "observation_deadline" && line.Time > saved.LastEvidence &&
                        (!IsPocket(sde, system ?? 0) || system == saved.SystemId || saved.SystemId is null) &&
                        reportEvent is { Npc: true } or { LootActivity: true })
                    {
                        var rooms = saved.Rooms.ToList();
                        rooms[^1] = rooms[^1] with { End = null, EndSource = null };
                        run = saved with { End = null, Rooms = rooms, Report = null, ReportEndSource = null };
                    }
                }
                if (run is null && saved?.End is { } savedEnd && line.Time <= savedEnd) continue;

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
                var entryNotice = line.Category != "combat" && Entry().IsMatch(text);
                var entryJump = from is null && to is not null;
                if ((entryNotice || entryJump) && run is { EntryMarked: false, End: null } inferred &&
                    line.Time <= inferred.Start && inferred.Start - line.Time <= RunEvidenceWindow &&
                    (to is null || inferred.SystemId is null || inferred.SystemId == to) &&
                    (rows.FindLast(r => r.RecordingKey != inferred.RecordingKey)?.End is not { } previousEnd || previousEnd < line.Time))
                {
                    var rooms = inferred.Rooms.Select(NumberRoom).ToList();
                    var resumed = inferred.Resumption;
                    run = inferred with
                    {
                        Start = line.Time, EntryMarked = true, SystemId = to ?? inferred.SystemId, Rooms = rooms,
                        LastEvidence = inferred.LastEvidence == inferred.Start && inferred.ReportEvents is not { Count: > 0 }
                            ? line.Time : inferred.LastEvidence,
                        InferredStart = inferred.RecordingKey,
                        Resumption = resumed is null ? null : resumed with
                        {
                            Previous = NumberRoom(resumed.Previous, rooms.Count - 1),
                            Next = NumberRoom(resumed.Next, rooms.Count)
                        }
                    };
                    continue;

                    AbyssLogRoom NumberRoom(AbyssLogRoom room, int index) => index == 0
                        ? room with { Index = 1, Start = line.Time, StartSource = "entry_log" }
                        : room with { Index = index + 1 };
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

                if (travel.Success)
                {
                    if (entryJump) Open(line.Time, to, marked: true);
                    else if (exit && run is not null) End("escaped", line.Time);
                    // A same-pocket transition is only a room marker when the conduit was confirmed.
                    continue;
                }

                if (run is null && entryNotice)
                    Open(line.Time, IsPocket(sde, system ?? 0) ? system : null, marked: true);
                if (reportEvent is { } evidence)
                {
                    if (evidence.Kind == AbyssEventKind.Loot)
                    {
                        if (run is not null) run = run with { LastEvidence = line.Time };
                    }
                    else
                        RecordCombat(line.Time, evidence.Kind == AbyssEventKind.IncomingHit ? evidence.Damage : 0,
                            evidence.Npc ? evidence.Actor : null);
                    if (run is not null)
                    {
                        if (run.ReportEvents is null || ReferenceEquals(run.ReportEvents, saved?.ReportEvents))
                            run = run with { ReportEvents = run.ReportEvents?.ToList() ?? [] };
                        run.ReportEvents!.Add(evidence);
                    }
                    continue;
                }
                if (run is null) continue;
                if (EnterRoom().IsMatch(text))
                {
                    var last = run.Rooms[^1];
                    if (run.Rooms.Count < 3 && line.Time > last.Start)
                    {
                        var rooms = run.Rooms.ToList();
                        rooms[^1] = last with { End = line.Time, EndSource = "transfer_log" };
                        rooms.Add(new(last.Index == 0 ? 0 : last.Index + 1, line.Time, null, new(StringComparer.OrdinalIgnoreCase),
                            StartSource: "transfer_log", ReportEventOffset: run.ReportEvents?.Count ?? 0));
                        run = run with { Rooms = rooms, LastEvidence = line.Time, Resumption = null };
                    }
                }
                else if (completed)
                    End("completed", line.Time);
                else if (lost)
                    End("lost", line.Time);
            }

            if (CanOpenFromPosition())
                Open(positionAt ?? now, system, marked: false);
            if (run is { SystemId: null } && IsPocket(sde, system ?? 0))
                run = run with { SystemId = system };
            if (run is not null && !ReferenceEquals(rows.LastOrDefault(), run))
            {
                if (run is { ReportEndSource: "position_exit", End: { } observedExit })
                    run = Close(run, run.Outcome, observedExit, "position_exit");
                Store(run);
            }
            return opened;

            void Store(AbyssLogRun observed)
            {
                if (rows.LastOrDefault()?.RecordingKey == observed.RecordingKey)
                    SaveRun(pilot, rows, rows.Count - 1, observed);
                else
                {
                    WriteRun(pilot, observed);
                    rows.Add(observed);
                }
            }

            bool IsKnownNpc(string name) => names.Contains(name) || name is "Karybdis Tyrannos" or "Scylla Tyrannos";

            bool CanOpenFromPosition()
            {
                if (run is not null || opened is not null || !IsPocket(sde, system ?? 0)) return false;
                if (rows.LastOrDefault()?.End is not { } end) return true;
                if ((positionAt ?? now) <= end) return false;
                return now - end > PositionReopenDelay || positionAt is not null &&
                    _lastSystem.TryGetValue(pilot, out var previous) && sde.Systems.ContainsKey(previous) && !IsPocket(sde, previous);
            }

            void RecordCombat(DateTime at, long damageTaken, string? npc)
            {
                if (npc is not null && CanOpenFromPosition() && now - at < RunLimit)
                {
                    // The first NPC event can reach the log in the same poll as the first pocket fix.
                    if (positionAt is { } observed && observed <= at)
                        Open(observed, system, marked: false);
                    else
                        Open(at, system, marked: false, inferredSource: "first_npc");
                }
                if (run is null) return;
                var rooms = run.Rooms.ToList();
                var current = rooms[^1];
                var resumed = run.Resumption;
                if (resumed is not null && at - resumed.Next.Start > ResumeWindow) resumed = null;
                if (npc is not null && run.Rooms.Count < 3 && current.LastNpcAt is { } last && at - last >= RoomCombatGap)
                    resumed = new(current with { MinimumCounts = new(current.MinimumCounts, StringComparer.OrdinalIgnoreCase) },
                        run.LastEvidence, new(current.Index == 0 ? 0 : current.Index + 1, at, null,
                            new(StringComparer.OrdinalIgnoreCase),
                            StartSource: "combat_gap", ReportEventOffset: run.ReportEvents?.Count ?? 0));
                if (resumed is not null)
                {
                    if (npc is not null && !resumed.Next.MinimumCounts.ContainsKey(npc))
                        resumed = resumed with { Next = resumed.Next with
                        {
                            MinimumCounts = new(resumed.Next.MinimumCounts, StringComparer.OrdinalIgnoreCase) { [npc] = 1 }
                        } };
                    if (npc is not null && !resumed.Previous.MinimumCounts.Keys.Contains(npc, StringComparer.OrdinalIgnoreCase))
                    {
                        rooms[^1] = resumed.Previous with { End = resumed.PreviousEnd, EndSource = "last_room_evidence" };
                        current = resumed.Next with { DamageTaken = current.DamageTaken - resumed.Previous.DamageTaken };
                        rooms.Add(current);
                        resumed = null;
                    }
                }
                if (npc is not null)
                {
                    if (!current.MinimumCounts.ContainsKey(npc))
                        current = current with { MinimumCounts = new(current.MinimumCounts, StringComparer.OrdinalIgnoreCase) { [npc] = 1 } };
                    current = current with { LastNpcAt = at };
                }
                rooms[^1] = current with { DamageTaken = current.DamageTaken + damageTaken };
                run = run with { Rooms = rooms, LastEvidence = at, Resumption = resumed };
            }

            void Open(DateTime at, long? location, bool marked, string inferredSource = "pocket_position")
            {
                if (run?.Start == at || rows.Any(r => r.Start == at || r.RecordingKey == at)) return;
                if (run is not null) End("unfinished", run.LastEvidence);
                var hasLabel = _filaments.TryGetValue(pilot, out var hint)
                    && hint.At <= at && at - hint.At <= ActivationWindow;
                var label = hasLabel ? _filaments[pilot] : default;
                _filaments.Remove(pilot);
                var mode = _modes.Remove(pilot, out var observed) && observed.At <= at &&
                    at - observed.At <= TimeSpan.FromMinutes(2) ? observed.Mode : null;
                run = new(at, hasLabel ? label.Tier : null, hasLabel ? label.Weather : null, location, marked,
                    null, mode, "unfinished", at, null,
                    [new(marked ? 1 : 0, at, null, new(StringComparer.OrdinalIgnoreCase),
                        StartSource: marked ? "entry_log" : inferredSource, ReportEventOffset: 0)],
                    FleetActivation: hasLabel ? label.Fleet : null,
                    FilamentSource: hasLabel ? "activation_log" : null);
                opened = at;
            }

            void End(string outcome, DateTime at)
            {
                if (run is null) return;
                var stopped = Close(run, outcome, at, outcome == "unfinished" ? "observation_deadline" : "end_log");
                Store(stopped);
                run = null;
            }
        }
    }

    private static AbyssLogRun Close(AbyssLogRun run, string outcome, DateTime at, string source)
    {
        var rooms = run.Rooms.ToList();
        rooms[^1] = rooms[^1] with
        {
            End = at, EndSource = outcome == "unfinished" ? "last_room_evidence" : source,
            MinHullPct = outcome == "lost" ? 0 : rooms[^1].MinHullPct,
            HpSource = outcome == "lost" ? "ship_loss" : rooms[^1].HpSource
        };
        var (cause, evidence) = outcome == "lost" ? ClassifyLoss(run, at, false, false, "loss_log") : (null, null);
        var stopped = run with { Outcome = outcome, End = at, Rooms = rooms, LossCause = cause, LossCauseEvidence = evidence,
            Resumption = null, ReportEndSource = source, LastEvidence = source == "position_exit" ? run.LastEvidence : at };
        stopped = ClipHudSamples(stopped);
        var report = AbyssRunReport.Build(stopped);
        return stopped with { Report = report, ReportEvents = outcome == "completed" ? null : stopped.ReportEvents };
    }

    private void SaveRun(long pilot, List<AbyssLogRun> rows, int index, AbyssLogRun run)
    {
        WriteRun(pilot, run);
        rows[index] = run;
    }

    private void WriteRun(long pilot, AbyssLogRun run)
    {
        // Report samples are projected from the run's copy on read.
        var stored = run.Report is { } report ? run with { Report = report with { Samples = null! } } : run;
        Write(RunPath(pilot, run.RecordingKey), stored);
    }

    internal (DateTime Start, int Room, DateTime? RoomStart)? ActiveRun(long pilot, DateTime now)
    {
        lock (_gate)
        {
            if (ActiveRunRecord(pilot, now) is not { } run) return null;
            var room = run.Rooms.LastOrDefault();
            return (run.Start, room?.Index ?? 0, room?.Start);
        }
    }

    private AbyssLogRun? ActiveRunRecord(long pilot, DateTime now)
    {
        var runs = _runs.TryGetValue(pilot, out var active) ? active : Runs(pilot);
        return runs.LastOrDefault() is { End: null } run && now >= run.Start && now < HudDeadline(run.Start) ? run : null;
    }

    internal (long Pilot, AbyssLogRun Run)? PendingReport(long? followed)
    {
        lock (_gate)
        {
            if (followed is { } id) RunsForWrite(id);
            foreach (var (pilot, runs) in _runs)
                if (runs.LastOrDefault(r => r.Report is { } report &&
                    (report.Cargo.Status == "pending" || report.Rooms.Any(room => room.Model?.Status is null or "pending"))) is { } run)
                    return (pilot, run);
            return null;
        }
    }

    internal void SaveReportDetails(long pilot, AbyssLogRun snapshot, AbyssCargoReport cargo, AbyssReportRoom[] rooms)
    {
        lock (_gate)
        {
            var rows = RunsForWrite(pilot);
            var index = rows.FindLastIndex(r => r.Start == snapshot.Start);
            if (index < 0 || rows[index].Report is not { } current ||
                !ReferenceEquals(current.Rooms, snapshot.Report!.Rooms) || current.Cargo != snapshot.Report.Cargo)
                return;
            if (cargo.Changes is not null && cargo.PostRunSnapshotAt is { } at &&
                index + 1 < rows.Count && rows[index + 1].Start <= at.UtcDateTime)
                cargo = AbyssCargoReport.Initial(snapshot) with
                {
                    Status = "unavailable_snapshot_overlaps_next_run", PostRunSnapshotAt = at
                };
            SaveRun(pilot, rows, index, rows[index] with { Report = current with { Cargo = cargo, Rooms = rooms } });
        }
    }

    /// <summary>Append timestamped HUD observations for the run the sampler is following.</summary>
    internal void AppendReportSamples(long pilot, DateTime start, IReadOnlyList<AbyssReportSample> samples)
    {
        lock (_gate)
        {
            var rows = RunsForWrite(pilot);
            var index = rows.FindLastIndex(r => r.Start == start || r.RecordingKey == start);
            if (index < 0) return;
            var run = rows[index];
            var existing = run.ReportSamples ?? [];
            var seen = existing.Select(s => (s.Source, s.At)).ToHashSet();
            var additions = samples.Where(s => s.At.UtcDateTime >= run.Start &&
                (s.Source == AbyssHudJournal.Source ? s.At.UtcDateTime <= HudCutoff(run)
                    : run.End is not { } end || s.At.UtcDateTime <= end) &&
                (s.Source != AbyssHudJournal.Source || seen.Add((s.Source, s.At)))).ToArray();
            if (additions.Length == 0) return;
            var merged = existing.Concat(additions).OrderBy(s => s.At).ToArray();
            SaveRun(pilot, rows, index, run with
            {
                ReportSamples = merged, Report = run.Report is { } report ? report with { Samples = merged } : null
            });
        }
    }

    // An observation timeout uses last log evidence as its ledger end. HUD acquisition can
    // continue through log silence up to the clock limit, pending stronger exit/loss evidence.
    internal static DateTime HudDeadline(DateTime start) => start + RunLimit;

    private static DateTime HudCutoff(AbyssLogRun run)
        => run.End is { } end && run.ReportEndSource != "observation_deadline" && end < HudDeadline(run.Start)
            ? end : HudDeadline(run.Start);

    internal AbyssHudState HudState(AbyssHudPilot? pilot, DateTime now)
    {
        lock (_gate)
        {
            var run = pilot is not null ? ActiveRunRecord(pilot.Id, now) : null;
            return new(pilot, run?.Start, run?.Rooms.LastOrDefault()?.Start, run?.RecordingKey);
        }
    }

    internal string? HudCapacitorKey(AbyssHudRunKey key)
    {
        lock (_gate)
            return RunsForWrite(key.Pilot).FindLast(r => r.RecordingKey == key.Start)?.Fit?.CapacitorKey;
    }

    private static AbyssLogRun ClipHudSamples(AbyssLogRun run)
    {
        var cutoff = HudCutoff(run);
        return run.ReportSamples?.Any(s => s.Source == AbyssHudJournal.Source && s.At.UtcDateTime > cutoff) == true
            ? run with { ReportSamples = run.ReportSamples.Where(s => s.Source != AbyssHudJournal.Source || s.At.UtcDateTime <= cutoff).ToArray() }
            : run;
    }

    internal DateTime? HudClosedAt(AbyssHudRunKey key)
    {
        lock (_gate)
            return RunsForWrite(key.Pilot).FindLast(r => r.RecordingKey == key.Start) is { End: not null } run
                ? HudCutoff(run) : null;
    }

    internal AbyssHpSample[] HudReviewSamples(long? pilot, AbyssReviewInput input)
    {
        if (pilot is not { } id || EveLogService.GameLogCharacterId(input.File) != id) return [];
        var runs = Runs(id).Where(r => r.Start <= input.Exit.UtcDateTime && HudCutoff(r) >= input.Entry.UtcDateTime).ToArray();
        if (runs.Length != 1) return [];
        var run = runs[0];
        var cutoff = HudCutoff(run);
        return (run.ReportSamples ?? []).Where(s => s.Source == AbyssHudJournal.Source &&
            s.At >= input.Entry && s.At <= input.Exit && s.At.UtcDateTime >= run.Start && s.At.UtcDateTime <= cutoff &&
            (s.ArmorPct is >= 0 and <= 100 || s.HullPct is >= 0 and <= 100))
            .Select(s => new AbyssHpSample(s.At, s.ArmorPct is >= 0 and <= 100 ? s.ArmorPct : null,
                s.HullPct is >= 0 and <= 100 ? s.HullPct : null)).ToArray();
    }

    internal AbyssLogRun? ForCapture(long pilot, DateTime start)
    {
        lock (_gate)
            return RunsForWrite(pilot).LastOrDefault(r => (r.Start == start || r.RecordingKey == start) && r.End is null && r.Fit is null);
    }

    internal void SaveFit(long pilot, DateTime start, AbyssLoadout fit)
    {
        lock (_gate)
        {
            var rows = RunsForWrite(pilot);
            var i = rows.FindLastIndex(r => r.Start == start || r.RecordingKey == start);
            if (i < 0 || rows[i].End is not null) return;
            var run = rows[i];
            SaveRun(pilot, rows, i, run with { Fit = fit with { Mode = run.Mode }, Solo = fit.Trace == "cruiser" ? true : null,
                Entrants = fit.Trace == "cruiser" ? 1 : run.Entrants });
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
            var rooms = run.Rooms.ToList();
            rooms[^1] = Sample(room);
            run = run with { Rooms = rooms };
            if (run.Resumption is { } resumed && at >= resumed.Next.Start && at - resumed.Next.Start <= ResumeWindow)
                run = run with { Resumption = resumed with { Next = Sample(resumed.Next) } };
            SaveRun(pilot, rows, rows.Count - 1, run);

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
            if (rows.LastOrDefault() is not { End: null } run || now - run.Start < RunLimit) return;
            var ended = Close(run, "unfinished", run.LastEvidence, "observation_deadline");
            SaveRun(pilot, rows, rows.Count - 1, ended);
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
                _losses ??= ReadValue<List<AbyssLoss>>(LossPath) ?? [];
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
            var i = rows.FindLastIndex(r => r.SystemId == system && MatchesLoss(r));
            if (i < 0)
            {
                i = rows.FindLastIndex(r => r.SystemId is null && MatchesLoss(r));
                if (i < 0 || i > 0 && rows.FindLastIndex(i - 1, r => r.SystemId is null && MatchesLoss(r)) >= 0) return;
            }

            bool MatchesLoss(AbyssLogRun r) =>
                (r.Outcome == "unfinished" || r.Outcome == "escaped" && r.End >= at
                    || r.Outcome == "lost" && (r.LossKillmailId == id || r.LossKillmailId is null && r.End is { } logEnd &&
                        (logEnd - at).Duration() <= AbyssLossRecording.ClockTolerance)) &&
                at >= r.Start && at - r.Start <= RunEvidenceWindow && (r.Fit is null || r.Fit.Hull == hull);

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
                Outcome = "lost", End = at, SystemId = system, LastEvidence = evidenceEnd, Rooms = rooms, LossKillmailId = id,
                LossCause = cause, LossCauseEvidence = evidence, Resumption = null,
                Tier = run.Tier ?? label?.Tier, Weather = run.Weather ?? label?.Weather,
                FilamentSource = label is null ? run.FilamentSource : "cargo_delta",
                Fit = run.Fit is null ? null : run.Fit with { Mode = run.Mode },
                ReportEndSource = "killmail"
            };
            if (run.LossKillmailId == id && updated with { Rooms = run.Rooms } == run && rooms.SequenceEqual(run.Rooms))
                return;
            updated = ClipHudSamples(updated);
            SaveRun(pilot, rows, i, updated with { Report = AbyssRunReport.Build(updated) });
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

    internal IReadOnlyList<AbyssLogRun> Runs(long pilot) => ReadRuns(pilot, tolerant: true);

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
        if (!_runs.TryGetValue(pilot, out var rows)) _runs[pilot] = rows = ReadRuns(pilot, tolerant: false);
        return rows;
    }

    private List<AbyssLogRun> ReadRuns(long pilot, bool tolerant)
    {
        string[] paths;
        try { paths = Directory.GetFiles(RunDirectory(pilot), "*.json"); }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception ex) when (tolerant && ex is (IOException or UnauthorizedAccessException)) { return []; }
        var runs = new List<AbyssLogRun>(paths.Length);
        foreach (var path in paths)
        {
            var run = ReadValue<AbyssLogRun>(path, tolerant);
            if (run is not null)
                runs.Add(run.Report is { } report ? run with { Report = report with { Samples = run.ReportSamples ?? [] } } : run);
        }
        runs.Sort((a, b) => a.Start.CompareTo(b.Start));
        return runs;
    }

    internal static List<T> Read<T>(string path) => ReadValue<List<T>>(path, tolerant: true) ?? [];

    private static T? ReadValue<T>(string path, bool tolerant = false) where T : class
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(stream) ?? throw new JsonException("Expected a saved record.");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (tolerant && ex is (IOException or JsonException or UnauthorizedAccessException)) { return null; }
        catch (JsonException ex) { throw new IOException($"Could not read Abyss history at {path}", ex); }
    }

    internal static void Save<T>(string path, IReadOnlyList<T> rows) => Write(path, rows);

    private static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(value, CompactJson.Options));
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

}
