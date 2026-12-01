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
    double? MinShieldPct = null, string? HpSource = null);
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
    long? LossKillmailId = null);

internal sealed record AbyssRunReview(DateTime ObservedAt, int? Tier, string? Weather, string Outcome,
    double? ElapsedS, AbyssRoomSplit[] Rooms)
{
    internal static AbyssRunReview From(AbyssLogRun run)
    {
        double? Split(DateTime start, DateTime? end) => end is { } at && at >= start ? (at - start).TotalSeconds : null;
        var finished = run.Outcome is "completed" or "escaped" or "lost";
        // An exit or loss can close the log record even if a room transition was missed.
        var rooms = run.Rooms.Select((room, i) => new AbyssRoomSplit(room.Index > 0 ? room.Index : null,
            room.Index > 0 && (i < run.Rooms.Count - 1 || room.Index == 3 && finished)
                ? Split(room.Start, room.End) : null)).ToArray();
        return new(run.Start, run.Tier, run.Weather, finished ? run.Outcome : "end_unobserved",
            run.EntryMarked && finished ? Split(run.Start, run.End) : null, rooms);
    }
}

internal sealed record AbyssRoomSplit(int? Room, double? ElapsedS);

internal sealed record AbyssLoss(long KillId, DateTime At, long Hull, string Trace, long[] Npcs, string Source);
internal sealed record AbyssPersonal(int Runs, int Comparable, IReadOnlyDictionary<string, int> Outcomes,
    int IdentifiedRooms, int ReachedRooms, IReadOnlyDictionary<string, int> FirstRoomTypes, int OccupancyUnknown);

/// <summary>Local-only evidence shared by the engine writer and the read-only MCP process.</summary>
public sealed partial class AbyssHistory(ComputerOptions options)
{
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
        if (system <= 0) return null;
        lock (_gate)
        {
            if (_lastSystem.GetValueOrDefault(pilot) == system) return null;
            _lastSystem[pilot] = system;
            return IsPocket(sde, system) ? Observe(pilot, null, [], sde, system, now) : null;
        }
    }

    internal DateTime? Observe(long pilot, string? file, IReadOnlyList<string> raw, SdeLite? sde, long? system, DateTime now)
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
                if (run is not null && line.Time < run.LastEvidence ||
                    run is null && rows.LastOrDefault()?.End is { } savedEnd && line.Time <= savedEnd)
                    continue;
                if (run is not null && line.Time > run.Start.AddMinutes(23))
                    End("unfinished", run.LastEvidence);

                if (line.Category != "combat" && ConfirmedActivation().IsMatch(text) &&
                    Filament().Match(text) is { Success: true } filament)
                {
                    var tier = AbyssData.TierNumber(filament.Groups[1].Value);
                    if (tier.HasValue)
                    {
                        bool? fleet = text.Contains("fleet", StringComparison.OrdinalIgnoreCase) ? true
                            : text.Contains("solo", StringComparison.OrdinalIgnoreCase) ? false : null;
                        _filaments[pilot] = (line.Time, tier.Value, filament.Groups[2].Value.ToLowerInvariant(), fleet);
                    }
                }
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

                if (run is null && _filaments.TryGetValue(pilot, out var activation) &&
                    line.Time >= activation.At && line.Time - activation.At <= TimeSpan.FromMinutes(2) &&
                    (line.Category == "combat" && IsPocket(sde, system ?? 0) || Entry().IsMatch(text)))
                    Open(activation.At, IsPocket(sde, system ?? 0) ? system : null, marked: true);

                if (run is null && line.Category != "combat" && Entry().IsMatch(text))
                    Open(line.Time, IsPocket(sde, system ?? 0) ? system : null, marked: true);
                if (run is null) continue;
                if (EnterRoom().IsMatch(text))
                {
                    var last = run.Rooms[^1];
                    if (run.Rooms.Count < 3 && line.Time > last.Start)
                    {
                        run.Rooms[^1] = last with { End = line.Time };
                        run.Rooms.Add(new(last.Index == 0 ? 0 : last.Index + 1, line.Time, null, []));
                        run = run with { LastEvidence = line.Time };
                    }
                }
                else if (Completed().IsMatch(text))
                    End("completed", line.Time);
                else if (Lost().IsMatch(text))
                    End("lost", line.Time);
                else if (line.Category == "combat" && GamelogAnalyzer.TryReadHit(text) is { } hit)
                {
                    var current = run.Rooms[^1];
                    Remember(hit.Actor);
                    run.Rooms[^1] = current with { DamageTaken = current.DamageTaken + (hit.Incoming ? hit.Amount : 0) };
                    run = run with { LastEvidence = line.Time };
                }
                else if (line.Category == "combat" && CombatLogEffect.Parse(text) is { } effect)
                {
                    Remember(effect.Source);
                    Remember(effect.Target);
                    run = run with { LastEvidence = line.Time };
                }
            }

            if (run is null && opened is null && IsPocket(sde, system ?? 0))
            {
                if (_filaments.TryGetValue(pilot, out var activation) && now >= activation.At &&
                    now - activation.At <= TimeSpan.FromMinutes(2))
                    Open(activation.At, system, marked: true);
                else if (rows.LastOrDefault()?.End is not { } lastEnd || now - lastEnd > TimeSpan.FromMinutes(22))
                    Open(now, system, marked: false);
            }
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

            void Remember(string name)
            {
                if (names.Contains(name) || name is "Karybdis Tyrannos" or "Scylla Tyrannos")
                    run!.Rooms[^1].MinimumCounts.TryAdd(name, 1);
            }

            void Open(DateTime at, long? location, bool marked)
            {
                if (run?.Start == at || rows.Any(r => r.Start == at)) return;
                if (run is not null) End("unfinished", run.LastEvidence);
                var hasLabel = marked && _filaments.TryGetValue(pilot, out var hint)
                    && hint.At <= at && at - hint.At <= TimeSpan.FromMinutes(2);
                var label = hasLabel ? _filaments[pilot] : default;
                _filaments.Remove(pilot);
                var mode = _modes.Remove(pilot, out var observed) && observed.At <= at &&
                    at - observed.At <= TimeSpan.FromMinutes(2) ? observed.Mode : null;
                run = new(at, hasLabel ? label.Tier : null, hasLabel ? label.Weather : null, location, marked,
                    null, mode, "unfinished", at, null,
                    [new(marked ? 1 : 0, at, null, [])], FleetActivation: hasLabel ? label.Fleet : null,
                    FilamentSource: hasLabel ? "activation_log" : null);
                opened = at;
                changed = true;
            }

            void End(string outcome, DateTime at)
            {
                if (run is null) return;
                run.Rooms[^1] = run.Rooms[^1] with { End = at, MinHullPct = outcome == "lost" ? 0 : run.Rooms[^1].MinHullPct,
                    HpSource = outcome == "lost" ? "ship_loss" : run.Rooms[^1].HpSource };
                var stopped = run with { End = at, LastEvidence = at, Outcome = outcome };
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
            if (rows.LastOrDefault() is not { End: null } run || at > run.Start.AddMinutes(20) ||
                run.Rooms.LastOrDefault() is not { } room || at < room.Start)
                return;
            double? Floor(double? previous, double? sample) => sample is >= 0 and <= 1
                ? Math.Min(previous ?? 100, sample.Value * 100) : previous;
            run.Rooms[^1] = room with
            {
                MinShieldPct = Floor(room.MinShieldPct, shield), MinArmorPct = Floor(room.MinArmorPct, armor),
                MinHullPct = Floor(room.MinHullPct, hull), HpSource = "pilot_anchor"
            };
            Save(RunPath(pilot), rows);
        }
    }

    internal void MarkIdle(long pilot, DateTime now)
    {
        lock (_gate)
        {
            var rows = RunsForWrite(pilot);
            if (rows.LastOrDefault() is not { End: null } run || now <= run.Start.AddMinutes(23)) return;
            rows[^1] = run with { End = run.LastEvidence };
            Save(RunPath(pilot), rows);
        }
    }

    internal void ObserveKill(LiveKill kill, SdeLite? sde, long? followed)
    {
        if (kill.Esi is not { Victim: { } victim } mail) return;
        ObserveKill(kill.KillmailId, mail.KillmailTime, mail.SolarSystemId, victim.ShipTypeId, victim.CharacterId,
            mail.Attackers.Select(a => (a.CharacterId, a.ShipTypeId)), victim.Items, sde, followed,
            kill.FromEveKill ? "CCP / Eve-Kill" : "CCP / zKillboard");
    }

    internal void ObserveKill(Killmail mail, SdeLite? sde, long pilot)
    {
        if (mail.Victim is not { } victim || victim.CharacterId != pilot) return;
        ObserveKill(mail.KillmailId, mail.KillmailTime, mail.SolarSystemId, victim.ShipTypeId, victim.CharacterId,
            (mail.Attackers ?? []).Select(a => (a.CharacterId, a.ShipTypeId)), victim.Items, sde, pilot, "CCP / ESI");
    }

    private void ObserveKill(long id, DateTime at, long system, long hull, long? victim,
        IEnumerable<(long? CharacterId, long? ShipTypeId)> attackers, List<KillmailItem>? items,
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
                    _losses.Add(new(id, at, hull, trace, npcs, source));
                    Save(LossPath, _losses);
                }
            }

            if (followed is not { } pilot || victim != pilot) return;
            var rows = RunsForWrite(pilot);
            var i = rows.FindLastIndex(r => r.SystemId == system &&
                (r.Outcome == "unfinished" || r.Outcome == "escaped" && r.End >= at
                    || r.Outcome == "lost" && (r.LossKillmailId == id || r.LossKillmailId is null && r.End == at)) &&
                at >= r.Start && at <= r.Start.AddMinutes(23) && (r.Fit is null || r.Fit.Hull == hull));
            if (i < 0) return;

            var run = rows[i];
            var label = run.Tier is null && run.Weather is null && items is not null
                ? ConsumedFilament(run.Fit, items, sde, trace) : null;
            var evidenceEnd = run.LastEvidence > at && run.LastEvidence <= at.AddSeconds(15) ? run.LastEvidence : at;
            var rooms = run.Rooms.ToList();
            var roomIndex = rooms.FindLastIndex(r => r.Start <= at);
            if (roomIndex >= 0)
                rooms[roomIndex] = rooms[roomIndex] with { End = evidenceEnd, MinHullPct = 0, HpSource = "ship_loss" };
            rows[i] = run with
            {
                Outcome = "lost", End = at, LastEvidence = evidenceEnd, Rooms = rooms, LossKillmailId = id,
                Tier = run.Tier ?? label?.Tier, Weather = run.Weather ?? label?.Weather,
                FilamentSource = label is null ? run.FilamentSource : "cargo_delta",
                Fit = run.Fit is null ? null : run.Fit with { Mode = run.Mode }
            };
            Save(RunPath(pilot), rows);
        }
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
        try { return JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path)) ?? []; }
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
}
