using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using EveBoardComputer.Logs;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Computer;

/// <summary>Intel channels (local chat logs): a system near the pilot named in a message becomes an alert.</summary>
public sealed partial class ChatIntelFeature : IBoardFeature
{
    private readonly EveLogService _logs;
    private readonly SettingsStore _settings;
    private readonly AlertBus _alerts;
    private readonly IPilotContext _pilot;
    private readonly EveClientProbe _client;
    private readonly ConcurrentDictionary<string, LogTail> _tails = new(StringComparer.OrdinalIgnoreCase);

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public ChatIntelFeature(EveLogService logs, SettingsStore settings, AlertBus alerts, IPilotContext pilot, EveClientProbe client, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _logs = logs;
        _settings = settings;
        _alerts = alerts;
        _pilot = pilot;
        _client = client;
    }

    public string Name => "chat";

    public async Task RunAsync(CancellationToken stop)
    {
        using var follower = new LogFollower(Path.Combine(_logs.Root, "Chatlogs"));
        var added = new List<LogFollower.Tracked>();
        var dropped = new List<string>();
        while (!stop.IsCancellationRequested)
        {
            var client = _client.Running(Now);
            await Task.Delay(client ? TimeSpan.FromSeconds(1.5) : Cadence.PausedLogPoll, _time, stop);
            var config = _settings.Current;
            // No client: nobody writes chat logs, so nothing to read (resumes within seconds of a start)
            if (!client || !config.Enabled || !config.ChatIntel || _pilot.Now.Sde is null)
                continue;
            var now = Now;
            added.Clear(); dropped.Clear();
            var files = follower.Poll(now, added, dropped);
            foreach (var path in dropped) _tails.TryRemove(path, out _);
            foreach (var t in added)
            {
                if (_tails.ContainsKey(t.File.FullName)) continue;
                var info = _logs.Describe(t.File, LogKind.Chat);
                // Start at the end: only new messages matter (a channel joined just now: from its start)
                _tails[t.File.FullName] = new LogTail { Offset = t.FromStart ? 0 : t.File.Length, Channel = info.Channel, Listener = info.Listener };
            }
            var channels = config.IntelChannels;
            foreach (var t in files)
            {
                if (!_tails.TryGetValue(t.File.FullName, out var tail))
                    continue;
                if (tail.Channel is null)
                {
                    // Seen the moment it was created, before EVE wrote the header: read it once it has grown
                    t.File.Refresh();
                    if (!LogFollower.Grew(t, now)) continue;
                    var info = _logs.Describe(t.File, LogKind.Chat);
                    (tail.Channel, tail.Listener) = (info.Channel, info.Listener);
                }
                if (tail.Channel is null || !channels.Any(c => tail.Channel.Contains(c, StringComparison.OrdinalIgnoreCase)))
                    continue;
                foreach (var line in LogTail.ReadNew(t.File, tail, Encoding.Unicode))
                    HandleIntel(tail.Channel, line);
                LogFollower.Grew(t, now);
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
        var systems = FindSystems(sde, message).Where(near.ContainsKey).Distinct().ToList();
        if (systems.Count == 0)
            return;
        var nearest = systems.OrderBy(s => near[s]).First();
        var jumps = near[nearest];
        var name = sde.Systems[nearest].Name;
        var clear = ClearWords().IsMatch(message);
        var where = jumps == 0 ? "in your system" : $"{jumps} {(jumps == 1 ? "jump" : "jumps")} out";
        var text = $"{channel}: {name} ({where}) — {speaker}: {(message.Length > 140 ? message[..140] + "…" : message)}";
        var priority = clear ? 0 : jumps == 0 ? 2 : jumps <= 2 ? 1 : 0;
        var speech = clear ? $"{name} reported clear." : $"Intel. {name}, {where}.";
        _alerts.Raise(priority, "intel", text, speech, key: $"intel:{nearest}:{clear}", cooldown: TimeSpan.FromSeconds(45),
            facts: new AlertFacts(clear ? "intel.clear" : "intel.report", null, nearest, name, new { channel, speaker, jumps }));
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

    [GeneratedRegex(@"^\[\s*[\d\. :]+\]\s*(.+?)\s>\s(.*)$")]
    private static partial Regex ChatLine();

    [GeneratedRegex(@"\b(clr|clear|cleared|nv|no visual)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ClearWords();

    [GeneratedRegex(@"[A-Za-z0-9][A-Za-z0-9\-]*")]
    private static partial Regex Word();
}
