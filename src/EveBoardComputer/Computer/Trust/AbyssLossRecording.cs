using EveBoardComputer.Logs;

namespace EveBoardComputer.Computer;

/// <summary>Recover a pocket fight when a stale location or hull split its live recording.</summary>
internal sealed record AbyssLossRecording(FightEvidence Evidence, IReadOnlyList<AutopsyEvent> Timeline)
{
    internal static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(15);

    internal static AbyssLossRecording? Replay(Evidence.Kill loss, IEnumerable<LogLine> lines, string? listener)
    {
        if (loss.AbyssNpcs is not { Count: > 0 } names || loss.Pod || !loss.PilotVictim) return null;
        var actors = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var from = loss.Time.AddMinutes(-23);
        var through = loss.Time + ClockTolerance;
        var fight = new FightState();
        var lastAttacker = DateTime.MinValue;
        var warnings = new List<AutopsyEvent>();

        foreach (var line in lines.Where(l => l.Time >= from && l.Time <= through).OrderBy(l => l.Time))
        {
            if (line.Category == "combat")
            {
                var old = fight.Recording;
                fight.FeedCombat(line.Time, line.Text, line.Time, listener: listener);
                if (fight.Recording != old)
                {
                    lastAttacker = DateTime.MinValue;
                    warnings.Clear();
                }
                if (GamelogAnalyzer.TryReadHit(line.Text) is { Incoming: true } hit && actors.Contains(hit.Actor))
                    lastAttacker = line.Time;
            }
            else if (line.Time <= loss.Time && (PilotSession.JumpFromText(line.Text) is not null ||
                PilotSession.UndockSystem(line.Text) is not null || line.Text.StartsWith("Docking ", StringComparison.OrdinalIgnoreCase)
                || line.Text.Contains("jumped through the Transfer Conduit", StringComparison.OrdinalIgnoreCase)))
            {
                fight.ResetCombat();
                lastAttacker = DateTime.MinValue;
                warnings.Clear();
            }
            else if (line.Category == "notify" && fight.Started is not null &&
                line.Text.Contains("The capacitor has only ", StringComparison.Ordinal) && warnings.Count == 0)
                warnings.Add(new(line.Time, line.Text));
        }

        if (lastAttacker < loss.Time - ClockTolerance || fight.Started is not { } start || start > loss.Time) return null;
        var end = fight.LastEvent > loss.Time ? fight.LastEvent : loss.Time;
        var evidence = fight.Recording.At(start, end);
        var markers = evidence.Markers.Append(new FightMarker(loss.Time, FightMarker.Loss)).OrderBy(m => m.At).ToArray();
        var timeline = evidence.Markers.Where(m => m.Kind == FightMarker.Tackle).Select(m => new AutopsyEvent(m.At, m.Label))
            .Concat(warnings).Append(new(start, "Combat logged")).OrderBy(e => e.At).ToArray();
        return new(evidence with { Markers = markers }, timeline);
    }
}
