using System.Text.RegularExpressions;
using EveBoardComputer.Logs;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Computer;

/// <summary>Intel channels (local chat logs): a system near the pilot named in a message becomes an alert.</summary>
public sealed partial class ChatIntelFeature : IBoardFeature
{
    private readonly ILogSources _sources;
    private ILogSource? _source;
    private readonly SettingsStore _settings;
    private readonly AlertBus _alerts;
    private readonly IPilotContext _pilot;
    private readonly EveClientProbe _client;
    private readonly Dictionary<(long System, long Other), GateIntel> _gates = [];
    internal sealed record GateIntel(long System, long Other, long? Pilot, bool Hostile, string Channel,
        DateTime At, DateTime Observed, string Message);
    internal event Action<GateIntel, Alert>? GateWarning;

    internal List<GateIntel> Gates(long? character, DateTime now)
    {
        lock (_gates)
            return _gates.Values.Where(g => g.Pilot == character && g.At <= now
                && now - g.At < TimeSpan.FromMinutes(20)).ToList();
    }

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private readonly ReporterReliability? _reporters;

    /// <param name="reporters">Optional intel report counts.</param>
    public ChatIntelFeature(ILogSources sources, SettingsStore settings, AlertBus alerts, IPilotContext pilot, EveClientProbe client, TimeProvider? time = null,
        ReporterReliability? reporters = null)
    {
        _reporters = reporters;
        _time = time ?? TimeProvider.System;
        _sources = sources;
        _settings = settings;
        _alerts = alerts;
        _pilot = pilot;
        _client = client;
    }

    public string Name => "chat";

    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var client = _client.Running(Now);
            await Task.Delay(client ? TimeSpan.FromSeconds(1.5) : Cadence.PausedLogPoll, _time, stop);
            // No client: nobody writes chat logs, so nothing to read (resumes within seconds of a start)
            if (client)
                ReadOnce();
        }
    }

    /// <summary>One look at the chat logs: new lines in the intel channels become alerts.</summary>
    internal void ReadOnce()
    {
        var config = _settings.Current;
        if (!config.Enabled || !config.ChatIntel || _pilot.Now.Sde is null)
            return;
        _reporters?.Expire(Now, config.Killfeed);
        var channels = config.IntelChannels;
        _source ??= _sources.Open(LogKind.Chat);
        var read = _source.Read(Now, f => f.Channel is { } ch && channels.Any(c => ch.Contains(c, StringComparison.OrdinalIgnoreCase)));
        foreach (var file in read.Lines)
        {
            var who = _pilot.Now.Who;
            if (who is null && config.Character is not null) continue;
            var logPilot = EveLogService.GameLogCharacterId(file.File.Name);
            if (who is not null && (logPilot is { } id ? id != who.CharacterId
                : !string.Equals(file.File.Listener, who.Name, StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var line in file.Lines)
            {
                if (_pilot.Now.Who?.CharacterId != who?.CharacterId) break;
                HandleIntel(file.File.Channel!, line);
            }
        }
    }

    /// <summary>One chat line ("[ 2026.11.29 12:00:00 ] Pilot > Tama +5 on gate") from an intel channel.</summary>
    internal void HandleIntel(string channel, string line)
    {
        var fix = _pilot.Now;
        var m = ChatLine().Match(line);
        if (!m.Success || fix.Sde is not { } sde)
            return;
        var speaker = m.Groups[1].Value.Trim();
        var message = EveLogService.StripTags(m.Groups[2].Value);
        if (speaker == "EVE System")
            return;
        var near = fix.Near;
        var mentions = FindSystems(sde, message).Distinct().ToList();
        if (!mentions.Any(near.ContainsKey)) return;

        // A gate destination in "Nourvukaiken gate in Tama" is not the sighting's system.
        var reports = new Dictionary<long, IntelStatus>();
        var reportSystems = new HashSet<long>();
        var namedGates = new Dictionary<long, long>();
        var ambiguous = false;
        foreach (var part in message.Split([',', ';', '|', '.']))
        {
            var clause = part.Trim();
            var gate = GateIn().Match(clause);
            if (gate.Success && sde.SystemByName.ContainsKey(gate.Groups[1].Value))
                clause = clause[gate.Length..];
            var systems = FindSystems(sde, clause).Distinct().ToList();
            reportSystems.UnionWith(systems);
            if (systems.Count != 1)
            {
                ambiguous |= systems.Count > 1;
                continue;
            }
            var hasClear = ClearWords().IsMatch(clause);
            var hasHostiles = HostileWords().IsMatch(clause);
            var status = hasHostiles ? IntelStatus.Hostile
                : hasClear && !UncertainClear().IsMatch(clause) ? IntelStatus.Clear
                : !hasClear && mentions.Count == 1 ? IntelStatus.Hostile
                : IntelStatus.Raw;
            var id = systems[0];
            if (gate.Success && sde.SystemByName.TryGetValue(gate.Groups[1].Value, out var other)
                && sde.Gates.GetValueOrDefault(id)?.Contains(other) == true)
                namedGates[id] = namedGates.TryGetValue(id, out var previous) && previous != other ? 0 : other;
            if ((int)status > (int)reports.GetValueOrDefault(id)) reports[id] = status;
        }
        var nearby = reportSystems.Where(near.ContainsKey).OrderBy(id => near[id]).ToList();
        if (nearby.Count == 0) return;

        // A list such as "Kedama, Tama clear" does not establish which systems are clear.
        if (ambiguous || reportSystems.Any(id => !reports.ContainsKey(id)))
            foreach (var id in reports.Where(kv => kv.Value == IntelStatus.Clear).Select(kv => kv.Key).ToList())
                reports.Remove(id);

        foreach (var id in nearby)
            if (reports.TryGetValue(id, out var status))
            {
                var alert = RaiseIntel(channel, speaker, message, id, sde.Systems[id].Name, near[id], status);
                var now = Now;
                if (nearby.Count == 1 && !ambiguous && status != IntelStatus.Raw
                    && namedGates.GetValueOrDefault(id) is > 0 and var other
                    && EveLogService.ParseTime(m.Groups["at"].Value) is { } at && at <= now
                    && now - at < TimeSpan.FromMinutes(20))
                {
                    var evidence = new GateIntel(id, other, fix.Who?.CharacterId, status == IntelStatus.Hostile,
                        channel, at, now, message.Length > 140 ? message[..140] + "…" : message);
                    lock (_gates)
                    {
                        foreach (var old in _gates.Where(kv => now - kv.Value.At >= TimeSpan.FromMinutes(20)).Select(kv => kv.Key).ToList())
                            _gates.Remove(old);
                        if (!_gates.TryGetValue((id, other), out var last) || last.Pilot != evidence.Pilot || last.At <= at)
                            _gates[(id, other)] = evidence;
                    }
                    if (evidence.Hostile && alert is not null) GateWarning?.Invoke(evidence, alert);
                }
            }
        if (!reports.ContainsKey(nearby[0]))
        {
            var nearest = nearby[0];
            RaiseIntel(channel, speaker, message, nearest, sde.Systems[nearest].Name, near[nearest], IntelStatus.Raw);
        }
    }

    private enum IntelStatus { Raw, Clear, Hostile }

    private Alert? RaiseIntel(string channel, string speaker, string message, long nearest, string name, int jumps, IntelStatus status)
    {
        var clear = status == IntelStatus.Clear;
        var where = jumps == 0 ? "in your system" : $"{jumps} {(jumps == 1 ? "jump" : "jumps")} out";
        var text = $"{channel}: {name} ({where}) — {speaker}: {(message.Length > 140 ? message[..140] + "…" : message)}";
        var priority = clear ? 0 : jumps == 0 ? 2 : jumps <= 2 ? 1 : 0;
        var speech = clear ? $"{name} reported clear." : $"Intel. {name}, {where}.";
        if (status == IntelStatus.Hostile)
            _reporters?.Report(speaker, nearest, Now, _settings.Current.Killfeed);
        return _alerts.Raise(priority, "intel", text, speech, key: $"intel:{nearest}:{status}", cooldown: TimeSpan.FromSeconds(45),
            facts: new AlertFacts(status switch { IntelStatus.Clear => "intel.clear", IntelStatus.Hostile => "intel.report", _ => "intel.raw" }, null, nearest, name,
                new { channel, speaker, jumps }));
    }

    /// <summary>System names mentioned in a message (1–3 word names, any case).</summary>
    internal static IEnumerable<long> FindSystems(SdeLite sde, string message)
    {
        var words = Word().Matches(message).Select(w => w.Value).ToList();
        for (var i = 0; i < words.Count; i++)
            for (var n = 3; n >= 1; n--)
            {
                if (i + n > words.Count) continue;
                var candidate = string.Join(' ', words.Skip(i).Take(n));
                if (candidate.Length >= 3 && sde.SystemByName.TryGetValue(candidate, out var id))
                {
                    yield return id;
                    break;
                }
            }
    }

    [GeneratedRegex(@"^\[\s*(?<at>[\d\. :]+)\]\s*(.+?)\s>\s(.*)$")]
    private static partial Regex ChatLine();

    [GeneratedRegex(@"\b(clr|clear|cleared|nv|no visual)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ClearWords();

    [GeneratedRegex(@"^(.+?)\s+gate\s+in\s+", RegexOptions.IgnoreCase)]
    private static partial Regex GateIn();

    [GeneratedRegex(@"\+\s*\d|\b(red[s]?|hostile[s]?|camp(?:ed)?|neut[s]?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HostileWords();

    [GeneratedRegex(@"[?]|\b(?:not|maybe)\b", RegexOptions.IgnoreCase)]
    private static partial Regex UncertainClear();

    [GeneratedRegex(@"[A-Za-z0-9][A-Za-z0-9\-]*")]
    private static partial Regex Word();
}
