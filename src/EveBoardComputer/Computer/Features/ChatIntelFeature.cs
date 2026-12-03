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
    private readonly Dictionary<(long? Pilot, long System, long Other), GateIntel> _gates = [];
    internal sealed record GateIntel(long System, long Other, long? Pilot, bool Hostile, string Channel,
        DateTime At, DateTime Observed, string Message);
    internal event Action<GateIntel, Alert>? GateWarning;

    internal List<GateIntel> Gates(long? character, DateTime now)
    {
        var config = _settings.Current;
        if (!config.Enabled || !config.ChatIntel || config.Events.GetValueOrDefault("intel")?.Enabled == false) return [];
        lock (_gates)
            return _gates.Values.Where(g => g.Pilot == character && g.At <= now
                && g.At.AddMinutes(config.IntelExpiryMinutes) > now && MatchesChannel(g.Channel, config.IntelChannels)).ToList();
    }

    private readonly TimeProvider _time;
    private readonly object _linesLock = new();
    private readonly Dictionary<string, ChannelLine> _lastLines = new(StringComparer.OrdinalIgnoreCase);
    private long? _linesPilot;

    internal sealed record ChannelLine(string Channel, DateTime Observed, string Speaker, string Message);
    internal const string HostileReport = "intel.report";
    internal enum IntelStatus { Raw, Clear, Hostile }
    internal sealed record IntelTrigger(long SystemId, int Jumps, IntelStatus Status)
    {
        internal long? GateDestination { get; init; }
        internal bool OnCooldown { get; init; }
        internal int Priority => Status == IntelStatus.Clear ? 0 : Jumps == 0 ? 2 : Jumps <= 2 ? 1 : 0;
        internal string Rule => Status switch { IntelStatus.Clear => "intel.clear", IntelStatus.Hostile => HostileReport, _ => "intel.raw" };
    }
    internal sealed record Preview(string? Problem, DateTime? Expires, IReadOnlyList<IntelTrigger> Triggers);

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private readonly ReporterReliability? _reporters;
    private readonly KillfeedFeature? _killfeed;

    /// <param name="reporters">Optional intel report counts.</param>
    public ChatIntelFeature(ILogSources sources, SettingsStore settings, AlertBus alerts, IPilotContext pilot, EveClientProbe client, TimeProvider? time = null,
        ReporterReliability? reporters = null, KillfeedFeature? killfeed = null)
    {
        _reporters = reporters;
        _killfeed = killfeed;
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
        if (!config.Enabled || !config.ChatIntel)
            return;
        _reporters?.Expire(Now, config.Killfeed, HasCoverage);
        var channels = config.IntelChannels;
        _source ??= _sources.Open(LogKind.Chat);
        var read = _source.Read(Now, f => f.Channel is { } ch && MatchesChannel(ch, channels));
        foreach (var file in read.Lines)
        {
            var fix = _pilot.Now;
            var who = fix.Who;
            if (who is null && config.Character is not null) continue;
            if (who is not null && (file.File.CharacterId is { } id ? id != who.CharacterId
                : !string.Equals(file.File.Listener, who.Name, StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var line in file.Lines)
            {
                var current = _pilot.Now;
                if (current.Who?.CharacterId != who?.CharacterId) break;
                HandleIntel(file.File.Channel!, line, current);
            }
        }
    }

    private bool HasCoverage(long system, DateTime from, DateTime through)
        => _killfeed?.CoveredThrough(system, from) >= through;

    internal static bool MatchesChannel(string channel, IEnumerable<string> matches)
        => matches.Any(match => channel.Contains(match, StringComparison.OrdinalIgnoreCase));

    internal ChannelLine[] LastLines()
    {
        var who = _pilot.Now.Who?.CharacterId;
        var config = _settings.Current;
        lock (_linesLock)
        {
            if (_linesPilot != who) return [];
            return _lastLines.Values.Where(line => MatchesChannel(line.Channel, config.IntelChannels))
                .OrderBy(line => line.Channel, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    internal void HandleIntel(string channel, string line) => HandleIntel(channel, line, _pilot.Now);

    private void HandleIntel(string channel, string line, PilotFix fix)
    {
        var config = _settings.Current;
        var now = Now;
        if (!MatchesChannel(channel, config.IntelChannels) || Parse(channel, line) is not { } parsed
            || parsed.Observed > now.AddMinutes(1)) return;
        lock (_linesLock)
        {
            if (_linesPilot != fix.Who?.CharacterId)
            {
                _linesPilot = fix.Who?.CharacterId;
                _lastLines.Clear();
            }
            if (!_lastLines.TryGetValue(channel, out var last) || parsed.Observed >= last.Observed)
                _lastLines[channel] = parsed;
        }

        var preview = Evaluate(parsed, config, fix.Sde?.SystemByName, fix.Near, now);
        if (fix.Sde is not { } sde) return;
        foreach (var trigger in preview.Triggers)
        {
            var alert = RaiseIntel(parsed, trigger, sde.Systems[trigger.SystemId].Name, config, now, fix);
            if (trigger.GateDestination is not { } other || parsed.Observed > now
                || sde.Gates.GetValueOrDefault(trigger.SystemId)?.Contains(other) != true)
                continue;

            var evidence = new GateIntel(trigger.SystemId, other, fix.Who?.CharacterId,
                trigger.Status == IntelStatus.Hostile, channel, parsed.Observed, now, Snippet(parsed.Message));
            var key = (evidence.Pilot, evidence.System, evidence.Other);
            lock (_gates)
            {
                foreach (var expired in _gates.Where(kv => kv.Value.At.AddMinutes(config.IntelExpiryMinutes) <= now)
                             .Select(kv => kv.Key).ToList())
                    _gates.Remove(expired);
                if (_gates.TryGetValue(key, out var old) && old.At > evidence.At)
                    continue;
                _gates[key] = evidence;
            }
            if (evidence.Hostile && alert is not null) GateWarning?.Invoke(evidence, alert);
        }
    }

    private static string Snippet(string message) => message.Length > 140 ? message[..140] + "…" : message;

    private static ChannelLine? Parse(string channel, string line)
    {
        var m = ChatLine().Match(line.Trim());
        if (!m.Success || EveLogService.ParseTime(m.Groups[1].Value) is not { } observed)
            return null;
        var speaker = m.Groups[2].Value.Trim();
        return new(channel, observed, speaker, EveLogService.StripTags(m.Groups[3].Value));
    }

    internal static Preview Test(string channel, string paste, ComputerConfig config, IReadOnlyDictionary<string, long>? names,
        IReadOnlyDictionary<long, int> near, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(channel) || !MatchesChannel(channel, config.IntelChannels))
            return new("Channel excluded", null, []);
        var text = paste.Trim();
        if (text.Length == 0 || text.Contains('\r') || text.Contains('\n'))
            return new("Paste one line", null, []);
        var line = text.StartsWith('[') ? Parse(channel, text) : new(channel, now, "", EveLogService.StripTags(text));
        return line is null ? new("Invalid chat line", null, []) : Evaluate(line, config, names, near, now);
    }

    private static Preview Evaluate(ChannelLine line, ComputerConfig config, IReadOnlyDictionary<string, long>? names,
        IReadOnlyDictionary<long, int> near, DateTime now)
    {
        if (!config.Enabled || !config.ChatIntel || config.Events.GetValueOrDefault("intel")?.Enabled == false)
            return new("Intel alerts off", null, []);
        if (line.Observed > now.AddMinutes(1)) return new("Future timestamp", null, []);
        var expires = line.Observed.AddMinutes(config.IntelExpiryMinutes);
        if (expires <= now) return new("Expired line", expires, []);
        if (line.Speaker.Equals("EVE System", StringComparison.OrdinalIgnoreCase)) return new("System message", expires, []);
        if (names is null || near.Count == 0) return new("Pilot location unavailable", expires, []);
        var triggers = Analyze(line.Message, names, near, config.IntelAliases);
        return new(triggers.Count == 0 ? "No nearby report" : null, expires, triggers);
    }

    private static List<IntelTrigger> Analyze(string message, IReadOnlyDictionary<string, long> names, IReadOnlyDictionary<long, int> near,
        IReadOnlyDictionary<string, string> aliases)
    {
        long? Resolve(string name)
        {
            if (names.TryGetValue(name, out var id)) return id;
            return aliases.TryGetValue(name, out var system) && names.TryGetValue(system, out id) ? id : null;
        }

        var mentions = FindSystems(message, Resolve).Distinct().ToList();
        if (!mentions.Any(near.ContainsKey)) return [];

        // A gate destination in "Nourvukaiken gate in Tama" is not the sighting's system.
        var reports = new Dictionary<long, IntelStatus>();
        var reportSystems = new HashSet<long>();
        var namedGates = new Dictionary<long, (long Other, IntelStatus Status)>();
        var ambiguous = false;
        foreach (var part in message.Split([',', ';', '|', '.']))
        {
            var clause = part.Trim();
            var gate = GateIn().Match(clause);
            var other = gate.Success ? Resolve(gate.Groups[1].Value) : null;
            if (other is not null) clause = clause[gate.Length..];
            var systems = FindSystems(clause, Resolve).Distinct().ToList();
            reportSystems.UnionWith(systems);
            if (systems.Count != 1)
            {
                ambiguous |= systems.Count > 1;
                continue;
            }
            var hasClear = ClearWords().IsMatch(clause);
            var affirmative = NegatedHostileWords().Replace(clause, " ");
            var hasHostiles = HostileWords().IsMatch(affirmative);
            var status = hasHostiles ? IntelStatus.Hostile
                : hasClear && !UncertainClear().IsMatch(clause) ? IntelStatus.Clear
                : !hasClear && affirmative == clause && mentions.Count == 1 ? IntelStatus.Hostile
                : IntelStatus.Raw;
            var id = systems[0];
            if (other is { } destination && status != IntelStatus.Raw)
            {
                var named = (destination, status);
                namedGates[id] = namedGates.TryGetValue(id, out var previous) && previous != named ? default : named;
            }
            if ((int)status > (int)reports.GetValueOrDefault(id)) reports[id] = status;
        }
        var nearby = reportSystems.Where(near.ContainsKey).OrderBy(id => near[id]).ToList();
        if (nearby.Count == 0) return [];

        // A list such as "Kedama, Tama clear" does not establish which systems are clear.
        if (ambiguous || reportSystems.Any(id => !reports.ContainsKey(id)))
            foreach (var id in reports.Where(kv => kv.Value == IntelStatus.Clear).Select(kv => kv.Key).ToList())
                reports.Remove(id);

        var triggers = nearby.Where(reports.ContainsKey).Select(id =>
        {
            var status = reports[id];
            var gate = namedGates.GetValueOrDefault(id);
            return new IntelTrigger(id, near[id], status)
            {
                GateDestination = nearby.Count == 1 && !ambiguous && gate.Other > 0 && gate.Status == status ? gate.Other : null
            };
        }).ToList();
        if (!reports.ContainsKey(nearby[0]))
            triggers.Add(new(nearby[0], near[nearby[0]], IntelStatus.Raw));
        return triggers;
    }

    private static string IntelKey(IntelTrigger trigger) => $"intel:{trigger.SystemId}:{trigger.Status}";

    internal Preview TestDelivery(string channel, string paste, ComputerConfig config,
        IReadOnlyDictionary<string, long>? names, IReadOnlyDictionary<long, int> near, DateTime now, long? pilotId)
    {
        var preview = Test(channel, paste, config, names, near, now);
        return preview with
        {
            Triggers = preview.Triggers.Select(trigger => trigger with
            {
                OnCooldown = _alerts.OnCooldown(pilotId, IntelKey(trigger), now)
            }).ToArray()
        };
    }

    private Alert? RaiseIntel(ChannelLine line, IntelTrigger trigger, string name, ComputerConfig config, DateTime now, PilotFix fix)
    {
        var (systemId, jumps, status) = trigger;
        var where = jumps == 0 ? "in your system" : $"{jumps} {(jumps == 1 ? "jump" : "jumps")} out";
        var message = Snippet(line.Message);
        var text = $"{line.Channel}: {name} ({where}) — {line.Speaker}: {message}";
        var speech = status == IntelStatus.Clear ? $"{name} reported clear." : $"Intel. {name}, {where}.";
        if (status == IntelStatus.Hostile)
            _reporters?.Report(line.Speaker, systemId, now, config.Killfeed);
        var key = IntelKey(trigger);
        var cooldown = TimeSpan.FromSeconds(45);
        var observed = line.Observed < now ? line.Observed : now;
        var expires = observed.AddMinutes(config.IntelExpiryMinutes);
        var liveUntil = observed.AddSeconds(30);
        AlertDelivery? delivery = status == IntelStatus.Hostile && jumps <= 1 && fix.Who is { } pilot
            ? new($"{key}:{pilot.CharacterId}", 0, "Hostiles reported", pilot.CharacterId, pilot.Name, name,
                observed, expires < liveUntil ? expires : liveUntil, now + cooldown, AwayAlerts.Gate,
                FromSystem: fix.SystemId, Source: line.Channel)
            : null;
        return _alerts.Raise(trigger.Priority, "intel", text, speech, key: key, cooldown: cooldown,
            facts: new AlertFacts(trigger.Rule, null, systemId, name, new
            {
                channel = line.Channel, speaker = line.Speaker, jumps, observed = line.Observed, expires
            }, fix.Who?.CharacterId), delivery: delivery, useFollowedPilot: false);
    }

    /// <summary>System names or aliases mentioned in a message (1–3 tokens, any case).</summary>
    private static IEnumerable<long> FindSystems(string message, Func<string, long?> resolve)
    {
        var words = Word().Matches(message).Select(w => w.Value).ToList();
        for (var i = 0; i < words.Count; i++)
            for (var n = Math.Min(words.Count - i, 3); n >= 1; n--)
            {
                var candidate = string.Join(' ', words.Skip(i).Take(n));
                if (resolve(candidate) is not { } id) continue;
                yield return id;
                i += n - 1;
                break;
            }
    }

    internal static IEnumerable<long> FindSystems(SdeLite sde, string message)
        => FindSystems(message, name => sde.SystemByName.TryGetValue(name, out var id) ? id : null);

    internal static bool ValidAlias(string alias) => string.Join(' ', Word().Matches(alias).Select(m => m.Value)) == alias
        && alias.Length is > 0 and <= 48 && alias.Count(c => c == ' ') <= 2;

    [GeneratedRegex(@"^\[\s*([\d\. :]+)\]\s*(.+?)\s>\s(.*)$")]
    private static partial Regex ChatLine();

    [GeneratedRegex(@"\b(clr|clear|cleared|nv|no visual)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ClearWords();

    [GeneratedRegex(@"^(.+?)\s+gate\s+in\s+", RegexOptions.IgnoreCase)]
    private static partial Regex GateIn();

    private const string HostileTerm = @"(?:reds?|hostiles?|camp(?:ed|s)?|neuts?)";

    [GeneratedRegex(@"\+\s*\d|\b" + HostileTerm + @"\b", RegexOptions.IgnoreCase)]
    private static partial Regex HostileWords();

    [GeneratedRegex(@"\b(?:no|not)\s+" + HostileTerm + @"(?:\s+(?:or|and)\s+" + HostileTerm + @")*\b", RegexOptions.IgnoreCase)]
    private static partial Regex NegatedHostileWords();

    [GeneratedRegex(@"[?]|\b(?:not|maybe)\b", RegexOptions.IgnoreCase)]
    private static partial Regex UncertainClear();

    [GeneratedRegex(@"[A-Za-z0-9][A-Za-z0-9\-]*")]
    private static partial Regex Word();
}
