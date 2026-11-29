using System.Text.Json;

namespace EveBoardComputer.Computer;

/// <summary>
/// Instructor mode (opt-in): after a fight call, a short spoken "why" for a returning pilot. Each rule's
/// explanation retires itself once the pilot has followed that call <see cref="InstructorRetireAfter"/>
/// times (left in time after "Losing"/"Warp out now", switched target after a kill order).
/// </summary>
public sealed partial class TrustFeature
{
    public const int InstructorRetireAfter = 5;

    /// <summary>Calls the Instructor explains.</summary>
    public static readonly string[] Explained =
        ["fight.losing", "fight.leave", "fight.tackled_fading", "fight.kill_order", "fight.tackle", "fight.neut", "fight.range", "fight.tracking", "fight.capacitor"];

    partial void Explain(Alert a)
    {
        if (!_settings.Current.Instructor || a.RuleId is not { } rule || !Explained.Contains(rule)) return;
        int followed;
        lock (_stateLock) followed = State.Followed.GetValueOrDefault(rule);
        if (followed >= InstructorRetireAfter) return;
        if (a.Payload is not { ValueKind: JsonValueKind.Object } p || !p.TryGetProperty("why", out var w) || w.GetString() is not { Length: > 0 } why) return;
        var first = FirstSentence(why);
        _bus.Raise(1, "instructor", $"Why ({a.Speech ?? a.Text}): {why}", "Why: " + first, key: $"why:{rule}", cooldown: TimeSpan.FromMinutes(2),
            facts: new AlertFacts("instructor.why", Subject: rule, Payload: new { followed, retires_after = InstructorRetireAfter }));
    }

    internal static string FirstSentence(string text)
    {
        var i = text.IndexOf(". ", StringComparison.Ordinal);
        var s = i > 0 ? text[..(i + 1)] : text;
        return s.Length > 160 ? s[..160].TrimEnd() + "…" : s;
    }

    /// <summary>After a debrief: which calls the pilot followed (counts toward retiring their explanations).</summary>
    partial void CountFollowed(Debrief d, IReadOnlyList<FightSample> samples)
    {
        var followed = new List<string>();
        foreach (var c in d.Calls)
        {
            if (c.Outcome == "followed") followed.Add(c.Rule);
            else if (c.Rule is "fight.losing" or "fight.leave" && d.Left && d.LeftAt is { } left)
            {
                var exit = samples.LastOrDefault(s => s.At <= c.At)?.Exit ?? 10;
                if ((left - c.At).TotalSeconds <= exit) followed.Add(c.Rule);
            }
        }
        if (followed.Count == 0) return;
        lock (_stateLock)
        {
            foreach (var r in followed.Distinct()) State.Followed[r] = State.Followed.GetValueOrDefault(r) + 1;
            State.Save(_folder);
        }
    }

    internal void CountFollowedForTest(Debrief d, IReadOnlyList<FightSample> samples) => CountFollowed(d, samples);

    private partial object? InstructorSnapshot()
    {
        var on = _settings.Current.Instructor;
        Dictionary<string, int> counts;
        lock (_stateLock) counts = new(State.Followed);
        if (!on && counts.Count == 0) return null;
        var retired = Explained.Count(r => counts.GetValueOrDefault(r) >= InstructorRetireAfter);
        return new
        {
            on,
            status = !on ? "Instructor off (Settings): no explanations."
                : retired == Explained.Length ? "Instructor on, and fully retired: you follow every call it explained."
                : $"Instructor on: explains each fight call until you have followed it {InstructorRetireAfter} times ({retired} of {Explained.Length} retired).",
            rules = counts.Select(kv => new { rule = kv.Key, followed = kv.Value, needed = InstructorRetireAfter, retired = kv.Value >= InstructorRetireAfter }).ToList()
        };
    }
}
