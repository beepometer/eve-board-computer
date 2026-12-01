using System.Globalization;
using System.Text.RegularExpressions;
using EveBoardComputer.Logs;

namespace EveBoardComputer.Computer;

/// <summary>
/// What the pilot is doing right now, read from the game log the client writes
/// (no game hooks): docked or in space, current system, autopilot, combat, and a running
/// session meter (bounty ISK, damage, jumps, ore) from undock until docking or going idle.
/// Pure logic fed line by line, so it can be tested with recorded logs. One writer (the log loop);
/// other threads read <see cref="Latest"/>, an immutable copy replaced after every change.
/// </summary>
public sealed partial class PilotSession
{
    public enum Where { Unknown, Docked, InSpace }

    public sealed record Travel(string? From, string To, DateTime At);

    public sealed record Event(string Kind, string Text, Report? Session = null, Travel? Move = null)
    {
        internal DateTime? DockedAt { get; init; }
        internal DateTime? AutopilotAt { get; init; }
        internal bool WaypointReached { get; init; }
    }

    /// <summary>One finished (or running) session.</summary>
    public sealed record Report(
        DateTime Start, DateTime End, string? StartSystem, double BountyIsk, int BountyTicks,
        long DamageTaken, long DamageDealt, string? TopAttacker, int Jumps, long OreUnits, int Lines)
    {
        public double Hours => Math.Max((End - Start).TotalHours, 0);
        public double? IskPerHour => Hours >= 0.05 && BountyIsk > 0 ? BountyIsk / Hours : null;
    }

    /// <summary>The pilot's state at the last change, for readers on other threads (voice, tools, the web page, modules).</summary>
    public sealed record Snapshot(Where State, string? System, string? Station, bool Autopilot, DateTime LastLine, DateTime LastCombat, Report? Running)
    {
        internal DateTime? UndockedAt { get; init; }

        public static readonly Snapshot Empty = new(Where.Unknown, null, null, false, default, DateTime.MinValue, null);

        public bool InCombat(DateTime now) => now - LastCombat < CombatWindow;

        /// <summary>The session so far, or null when none is running.</summary>
        public Report? Current(DateTime now) => Running is { } r ? r with { End = now } : null;
    }

    private volatile Snapshot _latest = Snapshot.Empty;

    /// <summary>The latest state, safe to read from any thread.</summary>
    public Snapshot Latest => _latest;

    private void Publish() => _latest = new Snapshot(State, System, Station, Autopilot, LastLine, LastCombat,
        _start is { } s ? Build(s, LastLine) : null) { UndockedAt = _undockedAt };

    public static readonly TimeSpan IdleEnd = TimeSpan.FromMinutes(20); // warping between sites, scanning, a short break
    public static readonly TimeSpan CombatWindow = TimeSpan.FromSeconds(30);

    public Where State { get; private set; } = Where.Unknown;
    public string? System { get; private set; }
    public string? Station { get; private set; }
    public bool Autopilot { get; private set; }
    public DateTime LastLine { get; private set; }
    public DateTime LastCombat { get; private set; } = DateTime.MinValue;
    private DateTime _positionAt;

    private DateTime? _start;
    private DateTime? _undockedAt;
    private string? _startSystem;
    private double _bounty;
    private int _bountyTicks, _jumps, _lines;
    private long _taken, _dealt, _ore;
    private readonly Dictionary<string, long> _takenBy = [];

    public bool InCombat(DateTime now) => now - LastCombat < CombatWindow;

    /// <summary>The session so far, or null when none is running.</summary>
    public Report? Current(DateTime now) => _start is { } s ? Build(s, now) : null;

    internal void ObservePosition(string system, DateTime at, bool docked)
    {
        if (at <= _positionAt) return;
        _positionAt = at;
        System = system;
        State = docked ? Where.Docked : Where.InSpace;
        Station = null;
        Autopilot = false;
        _undockedAt = null;
        Publish();
    }

    internal static string? JumpOrigin(string rawLine)
    {
        var line = Line().Match(rawLine);
        return line.Success ? JumpFromText(EveLogService.StripTags(line.Groups[3].Value)) : null;
    }

    internal static string? JumpFromText(string text)
        => Jump().Match(text) is { Success: true } jump ? jump.Groups[1].Value.Trim() : null;

    internal static string? UndockSystem(string text)
        => Undock().Match(text) is { Success: true } undock ? undock.Groups[2].Value.Trim() : null;

    /// <summary>Feed one raw gamelog line ("[ 2026.11.29 12:00:00 ] (None) Jumping from A to B").</summary>
    public List<Event> Feed(string rawLine) => Feed(rawLine, null);

    internal List<Event> Feed(string rawLine, string? listener)
    {
        var m = Line().Match(rawLine);
        if (!m.Success)
            return [];
        var time = DateTime.SpecifyKind(DateTime.ParseExact(m.Groups[1].Value, "yyyy.MM.dd HH:mm:ss", CultureInfo.InvariantCulture), DateTimeKind.Utc);
        return Feed(time, m.Groups[2].Value, EveLogService.StripTags(m.Groups[3].Value), listener);
    }

    public List<Event> Feed(DateTime time, string category, string text)
        => Feed(time, category, text, null);

    internal List<Event> Feed(DateTime time, string category, string text, string? listener)
    {
        var events = FeedLine(time, category, text, listener);
        Publish();
        return events;
    }

    private List<Event> FeedLine(DateTime time, string category, string text, string? listener)
    {
        var events = new List<Event>();
        // A long silence ends the previous session before this line counts
        if (_start is not null && time - LastLine > IdleEnd)
            events.AddRange(End(LastLine));
        LastLine = time;
        if (_start is not null) _lines++;

        if (Undock().Match(text) is { Success: true } u)
        {
            if (time < _positionAt) return events;
            _positionAt = time;
            events.AddRange(End(time));
            State = Where.InSpace;
            Station = null;
            System = u.Groups[2].Value.Trim();
            _undockedAt = time;
            Begin(time);
            events.Add(new Event("undocked", $"Undocked from {u.Groups[1].Value.Trim()} into {System}.", Move: new Travel(null, System, time)));
        }
        else if (Jump().Match(text) is { Success: true } j)
        {
            if (time < _positionAt) return events;
            _positionAt = time;
            State = Where.InSpace;
            var to = j.Groups[2].Value.Trim();
            System = to;
            if (_start is null) Begin(time);
            _jumps++;
            var from = j.Groups[1].Value.Trim();
            events.Add(new Event("jumped", $"Jumped from {from} to {System}.", Move: new Travel(from, to, time)));
        }
        else if (Dock().Match(text) is { Success: true } d)
        {
            if (time < _positionAt) return events;
            _positionAt = time;
            State = Where.Docked;
            _undockedAt = null;
            Station = d.Groups[1].Value.Trim();
            Autopilot = false;
            events.AddRange(End(time));
            events.Add(new("docked", $"Docked at {Station}.") { DockedAt = time });
        }
        else if (text.StartsWith("Autopilot engaged", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Autopilot warping to ", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Autopilot jumping to ", StringComparison.OrdinalIgnoreCase))
        {
            Autopilot = true;
            events.Add(new("autopilot_on", text) { AutopilotAt = time });
        }
        else if (text.StartsWith("Autopilot disabled", StringComparison.OrdinalIgnoreCase))
        {
            var waypoint = text.Contains("Waypoint reached", StringComparison.OrdinalIgnoreCase);
            var arrived = Autopilot && waypoint;
            Autopilot = false;
            events.Add(new Event(arrived ? "arrived" : "autopilot_off",
                arrived ? $"Autopilot: destination reached{(System is null ? "" : $", {System}")}." : text)
                { AutopilotAt = time, WaypointReached = waypoint });
        }

        switch (category.ToLowerInvariant())
        {
            case "combat":
                if (CombatLogEffect.Parse(text) is { } effect && !effect.IsIncoming(listener)) break;
                LastCombat = time;
                if (State == Where.Unknown) State = Where.InSpace;
                if (_start is null) Begin(time);
                var hit = Hit().Match(text);
                if (hit.Success && long.TryParse(hit.Groups[1].Value, out var amount))
                {
                    var who = hit.Groups[3].Value.Trim();
                    if (hit.Groups[2].Value == "from")
                    {
                        _taken += amount;
                        _takenBy[who] = _takenBy.GetValueOrDefault(who) + amount;
                    }
                    else
                        _dealt += amount;
                }
                break;
            case "bounty":
                if (GamelogAnalyzer.TryParseIsk(text, out var isk))
                {
                    if (_start is null) Begin(time);
                    _bounty += isk;
                    _bountyTicks++;
                }
                break;
            case "mining":
                var mined = Mined().Match(text);
                if (mined.Success && long.TryParse(mined.Groups[1].Value.Replace(",", "").Replace(".", "").Replace(" ", ""), out var units))
                {
                    if (_start is null) Begin(time);
                    _ore += units;
                }
                break;
        }
        return events;
    }

    /// <summary>Call periodically: ends a session after <see cref="IdleEnd"/> without log lines.</summary>
    public List<Event> Tick(DateTime now)
    {
        return _start is null || now - LastLine <= IdleEnd ? [] : Close();
    }

    internal List<Event> Close()
    {
        var events = End(LastLine);
        Publish();
        return events;
    }

    private void Begin(DateTime time)
    {
        _start = time;
        _startSystem = System;
        _bounty = 0;
        _bountyTicks = _jumps = _lines = 0;
        _taken = _dealt = _ore = 0;
        _takenBy.Clear();
    }

    private List<Event> End(DateTime time)
    {
        if (_start is not { } s)
            return [];
        var report = Build(s, time);
        _start = null;
        // Only worth a report when something happened besides travelling
        var eventful = report.BountyIsk > 0 || report.DamageTaken > 0 || report.DamageDealt > 0 || report.OreUnits > 0;
        return eventful ? [new Event("session", "Session ended.", report)] : [];
    }

    private Report Build(DateTime start, DateTime end) => new(start, end, _startSystem, _bounty, _bountyTicks, _taken, _dealt,
        _takenBy.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault(), _jumps, _ore, _lines);

    /// <summary>A short spoken summary, compared with the pilot's usual ISK/hour when known.</summary>
    public static string Speak(Report r, double? usualIskPerHour)
    {
        var parts = new List<string> { $"Session report. {Duration(r)}" };
        if (r.BountyIsk > 0)
        {
            var line = $"{Millions(r.BountyIsk)} in bounties";
            if (r.IskPerHour is { } h)
            {
                line += $", {Millions(h)} an hour";
                if (usualIskPerHour is { } usual && usual > 0)
                    line += h >= usual * 1.15 ? ", above your usual" : h <= usual * 0.85 ? ", below your usual" : ", about your usual";
            }
            parts.Add(line);
        }
        if (r.OreUnits > 0) parts.Add($"{r.OreUnits:N0} units of ore mined");
        if (r.DamageTaken > 0) parts.Add($"took {r.DamageTaken:N0} damage{(r.TopAttacker is { } a ? $", mostly from {Short(a)}" : "")}");
        return string.Join(". ", parts) + ".";
    }

    private static string Duration(Report r)
    {
        var minutes = (int)Math.Round((r.End - r.Start).TotalMinutes);
        return minutes >= 90 ? $"{minutes / 60} hours {minutes % 60} minutes" : $"{minutes} minutes";
    }

    internal static string Millions(double isk) => isk >= 1e9 ? $"{isk / 1e9:0.##} billion ISK" : isk >= 1e6 ? $"{isk / 1e6:0.#} million ISK" : $"{isk / 1e3:0} thousand ISK";

    private static string Short(string attacker) => attacker.Split('[', '(', '-')[0].Trim();

    [GeneratedRegex(@"^\[\s*(\d{4}\.\d\d\.\d\d \d\d:\d\d:\d\d)\s*\]\s*\((\w+)\)\s*(.*)$")]
    private static partial Regex Line();

    // "Undocking from Amarr VIII (Oris) - Emperor Family Academy to Amarr solar system."
    [GeneratedRegex(@"^Undocking from (.+) to (.+?) solar system", RegexOptions.IgnoreCase)]
    private static partial Regex Undock();

    // "Jumping from Kehour to Ashab"
    [GeneratedRegex(@"^Jumping from (.+?) to (.+?)\.?$", RegexOptions.IgnoreCase)]
    private static partial Regex Jump();

    // Docking wording is not confirmed in 2026 logs; accept the common forms
    [GeneratedRegex(@"^(?:Docking (?:at|in)|Docked (?:at|in)|You have docked at)\s+(.+?)\.?$", RegexOptions.IgnoreCase)]
    private static partial Regex Dock();

    // "52 to Guristas Despoiler - Light Missile - Hits" / "34 from Guristas Despoiler - Smashes"
    [GeneratedRegex(@"^(\d+)\s+(to|from)\s+(.+?)(?:\s+-\s+.*)?$")]
    private static partial Regex Hit();

    [GeneratedRegex(@"mined\s+([\d,\.\s]+?)\s+units? of\s+(.+?)\.?$", RegexOptions.IgnoreCase)]
    private static partial Regex Mined();
}
