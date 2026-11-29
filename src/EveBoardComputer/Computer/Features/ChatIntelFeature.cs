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

    private readonly TimeProvider _time;

    /// <summary>The engine's clock (a fake one in replay tests).</summary>
    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private readonly ReporterReliability? _reporters;

    /// <param name="reporters">Learned reliability of the reporters (none: reports carry no confidence).</param>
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
        _reporters?.Expire(Now);
        var channels = config.IntelChannels;
        _source ??= _sources.Open(LogKind.Chat);
        var read = _source.Read(Now, f => f.Channel is { } ch && channels.Any(c => ch.Contains(c, StringComparison.OrdinalIgnoreCase)));
        foreach (var file in read.Lines)
            foreach (var line in file.Lines)
                HandleIntel(file.File.Channel!, line);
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
        // How far this reporter's reports usually hold (clears are not scored)
        double? confidence = null, evidence = null;
        if (!clear && _reporters is { } reporters)
        {
            var now = Now;
            evidence = Math.Round(reporters.Evidence(speaker, now), 1);
            confidence = reporters.Report(speaker, nearest, now);
            if (evidence >= 3)
                text += $" [reporter confirmed {confidence:P0} of the time]";
            // A reporter whose reports seldom hold is not worth an interruption
            if (evidence >= 6 && confidence < 0.3)
                priority = Math.Max(0, priority - 1);
        }
        _alerts.Raise(priority, "intel", text, speech, key: $"intel:{nearest}:{clear}", cooldown: TimeSpan.FromSeconds(45),
            facts: new AlertFacts(clear ? "intel.clear" : "intel.report", confidence, nearest, name,
                new { channel, speaker, jumps, reporter_evidence = evidence }));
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
