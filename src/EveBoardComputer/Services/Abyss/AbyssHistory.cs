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
    FitParser.ParsedModule[] Modules, FitParser.ParsedDrone[] Drones, Dictionary<long, long> Cargo)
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
            fit.Fit.ShipTypeId, fit.Sde.Build, trace, fit.Mode, modules, drones, cargo);
    }
}

internal sealed record AbyssLogRun(DateTime Start, int? Tier, string? Weather, long? SystemId, bool EntryMarked, bool? Solo,
    string? Mode, string Outcome, DateTime LastEvidence, DateTime? End, List<AbyssLogRoom> Rooms, AbyssLoadout? Fit = null);

internal sealed record AbyssLoss(long KillId, DateTime At, long Hull, string Trace, long[] Npcs, string Source);
internal sealed record AbyssPersonal(int Runs, int Comparable, int Losses, int Unfinished, double? Upper95,
    int IdentifiedRooms, int ReachedRooms, IReadOnlyDictionary<string, int> FirstRoomTypes,
    int FirstRooms = 0, int UncertainSetup = 0);

/// <summary>Local-only evidence shared by the engine writer and the read-only MCP process.</summary>
public sealed partial class AbyssHistory(ComputerOptions options)
{
    private readonly object _gate = new();
    private readonly Dictionary<long, List<AbyssLogRun>> _runs = [];
    private readonly Dictionary<long, string> _lastFile = [];
    private readonly Dictionary<long, long> _lastSystem = [];
    private static readonly ConditionalWeakTable<SdeLite, HashSet<string>> NpcNames = new();
    private readonly Dictionary<long, (DateTime At, int Tier, string Weather, bool? Solo)> _filaments = [];
    private readonly Dictionary<long, string> _modes = [];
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
                        bool? solo = text.Contains("fleet", StringComparison.OrdinalIgnoreCase) ? false
                            : text.Contains("solo", StringComparison.OrdinalIgnoreCase) ? true : null;
                        _filaments[pilot] = (line.Time, tier.Value, filament.Groups[2].Value.ToLowerInvariant(), solo);
                    }
                }
                if (line.Category != "combat" && TacticalMode().Match(text) is { Success: true } tactical)
                    _modes[pilot] = tactical.Groups[1].Value.ToLowerInvariant();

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
                run = new(at, hasLabel ? label.Tier : null, hasLabel ? label.Weather : null, location, marked,
                    hasLabel ? label.Solo : null, _modes.GetValueOrDefault(pilot), "unfinished", at, null,
                    [new(marked ? 1 : 0, at, null, [])]);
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
            rows[i] = rows[i] with { Fit = fit, Solo = fit.Trace == "cruiser" ? true : rows[i].Solo };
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
        if (kill.Esi is not { Victim: { } victim } mail || sde is null || !IsPocket(sde, mail.SolarSystemId) ||
            Trace(sde, victim.ShipTypeId) is not { } trace) return;
        var npcs = mail.Attackers.Where(a => a.CharacterId is null && a.ShipTypeId is { } id && IsNpc(sde, id))
            .Select(a => a.ShipTypeId!.Value).Distinct().Order().ToArray();
        lock (_gate)
        {
            if (npcs.Length > 0 && mail.Attackers.All(a => a.CharacterId is null))
            {
                _losses ??= Read<AbyssLoss>(LossPath);
                if (!_losses.Any(k => k.KillId == kill.KillmailId))
                {
                    _losses.Add(new(kill.KillmailId, mail.KillmailTime, victim.ShipTypeId, trace, npcs,
                        kill.FromEveKill ? "CCP / Eve-Kill" : "CCP / zKillboard"));
                    Save(LossPath, _losses);
                }
            }

            if (followed is not { } pilot || victim.CharacterId != pilot) return;
            var rows = RunsForWrite(pilot);
            var i = rows.FindLastIndex(r => r.SystemId == mail.SolarSystemId &&
                (r.Outcome == "unfinished" || r.Outcome == "escaped" && r.End >= mail.KillmailTime) &&
                mail.KillmailTime >= r.Start && mail.KillmailTime <= r.Start.AddMinutes(23)
                && (r.Fit is null || r.Fit.Hull == victim.ShipTypeId));
            if (i < 0) return;
            var run = rows[i];
            if (run.Rooms[^1].Start <= mail.KillmailTime)
                run.Rooms[^1] = run.Rooms[^1] with { End = mail.KillmailTime, MinHullPct = 0, HpSource = "ship_loss" };
            rows[i] = run with { Outcome = "lost", End = mail.KillmailTime, LastEvidence = mail.KillmailTime };
            Save(RunPath(pilot), rows);
        }
    }

    internal IReadOnlyList<AbyssLoss> Losses(string trace, long hull) => Read<AbyssLoss>(LossPath)
        .Where(r => r.Trace == trace).OrderByDescending(r => r.Hull == hull).ThenByDescending(r => r.At).Take(8).ToArray();

    internal IReadOnlyList<AbyssLogRun> Runs(long pilot) => Read<AbyssLogRun>(RunPath(pilot));

    internal static AbyssPersonal Summarize(IReadOnlyList<AbyssLogRun> runs, int tier, string weather,
        AbyssLoadout fit, Func<string, string?> family)
    {
        var cell = runs.Where(r => r.Tier == tier && r.Weather == weather).ToArray();
        var comparable = cell.Where(r => r.EntryMarked && r.Solo == true && r.Fit?.Key == fit.Key &&
            (fit.Mode is null || r.Mode == fit.Mode)).ToArray();
        var failures = comparable.Count(r => r.Outcome == "lost" ||
            (r.Outcome is "escaped" or "completed") && r.End >= r.Start.AddSeconds(AbyssSimulation.Budget));
        // Missing configuration can be outcome-dependent. Once the same fit has appeared, count a
        // plausible but unverified contemporary attempt pessimistically in that cohort.
        var uncertain = comparable.Length == 0 ? 0 : runs.Count(r =>
            r.Start >= comparable[0].Start && !comparable.Contains(r) && r.Solo != false &&
            (r.Tier is null || r.Tier == tier) && (r.Weather is null || r.Weather == weather) &&
            (r.Mode is null || r.Mode == fit.Mode) && (r.Fit is null || r.Fit.Key == fit.Key));
        var unresolved = comparable.Count(r => r.Outcome == "unfinished" || r.End is null);
        var n = comparable.Length + uncertain;
        var rooms = cell.SelectMany(r => r.Rooms).Where(r => r.Index > 0).ToArray();
        var first = rooms.Where(r => r.Index == 1).Select(RoomType).OfType<string>()
            .GroupBy(r => r).ToDictionary(g => g.Key, g => g.Count());
        return new(cell.Length, n, failures, unresolved,
            n == 0 ? null : AbyssDecision.UpperLoss95(n, failures + unresolved + uncertain),
            rooms.Count(r => RoomType(r) is not null), rooms.Length, first, rooms.Count(r => r.Index == 1), uncertain);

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
