using System.Text.Json;

namespace EveBoardComputer.Computer;

/// <summary>How long the pilot took to act on an exit call.</summary>
/// <param name="Seconds">Reaction alone: for a warp-out the align time is taken out (inferred from the hits stopping).</param>
/// <param name="How">jumped out, docked, warped out.</param>
public sealed record ReactionSample(DateTime At, string Rule, double Seconds, string How);

/// <summary>A proposal the pilot said "not now" to, and how many reaction samples there were then.</summary>
public sealed record Dismissed(string Id, int Samples);

/// <summary>
/// What the trust feature learns about the pilot, kept in trust-state.json in the data folder:
/// reaction times, dismissed proposals, and the Instructor's count of calls followed per rule.
/// </summary>
public sealed class TrustState
{
    public const string FileName = "trust-state.json";
    public const int KeepReactions = 30;

    public List<ReactionSample> Reactions { get; set; } = [];
    public List<Dismissed> Dismissed { get; set; } = [];
    /// <summary>Instructor: rule → times the pilot followed it (the rule's explanation retires at <see cref="TrustFeature.InstructorRetireAfter"/>).</summary>
    public Dictionary<string, int> Followed { get; set; } = [];

    private static readonly JsonSerializerOptions Json = new(AlertJournal.LineJson) { WriteIndented = true };

    public static TrustState Load(string? folder)
    {
        if (folder is null) return new TrustState();
        try
        {
            var path = Path.Combine(folder, FileName);
            return File.Exists(path) ? JsonSerializer.Deserialize<TrustState>(File.ReadAllText(path), Json) ?? new TrustState() : new TrustState();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new TrustState();
        }
    }

    public void Save(string? folder)
    {
        if (folder is null) return;
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, FileName);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, Json));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
    }

    public void AddReaction(ReactionSample r)
    {
        Reactions.Add(r);
        if (Reactions.Count > KeepReactions) Reactions.RemoveRange(0, Reactions.Count - KeepReactions);
    }
}

/// <summary>Reaction times and the leave call's lead time. Pure.</summary>
public static class ReactionLearning
{
    /// <summary>Reactions needed before a change is proposed.</summary>
    public const int MinSamples = 5;

    /// <summary>The leave call's default reaction allowance (as in <see cref="FightState.ReactionSeconds"/>).</summary>
    public const double DefaultSeconds = 3;

    /// <summary>
    /// The reaction in one debrief: from the first exit call ("Losing", "Warp out now") the pilot was not
    /// tackled at, to leaving. A warp-out's time includes the align, which is taken out; jumps and docking
    /// are counted whole. Null when the pilot stayed, or the numbers make no sense (over a minute).
    /// </summary>
    /// <param name="currentReaction">The allowance in the exit time the samples were taken with (to find the align inside it).</param>
    public static ReactionSample? FromDebrief(Debrief d, IReadOnlyList<FightSample> samples, double currentReaction)
    {
        if (!d.Left || d.LeftAt is not { } left) return null;
        foreach (var call in d.Calls.Where(c => c.Rule is "fight.losing" or "fight.leave"))
        {
            var at = samples.LastOrDefault(s => s.At <= call.At) ?? samples.FirstOrDefault();
            if (at is { Tackled: true }) continue;
            var waited = (left - call.At).TotalSeconds;
            if (waited is < 0 or > 60) return null;
            var warp = d.Ending.StartsWith("warped out", StringComparison.Ordinal);
            var align = warp && at is not null ? Math.Max(0, at.Exit - currentReaction - 2) : 0;
            var seconds = Math.Round(Math.Clamp(waited - align, 0.5, 30), 1);
            return new ReactionSample(call.At, call.Rule, seconds, warp ? "warped out" : d.Ending);
        }
        return null;
    }

    /// <summary>The median of the last reactions, rounded to half seconds (null with too few).</summary>
    public static double? Learned(IReadOnlyList<ReactionSample> samples)
    {
        if (samples.Count < MinSamples) return null;
        var last = samples.TakeLast(15).Select(s => s.Seconds).Order().ToList();
        var median = last.Count % 2 == 1 ? last[last.Count / 2] : (last[last.Count / 2 - 1] + last[last.Count / 2]) / 2;
        return Math.Round(median * 2, MidpointRounding.AwayFromZero) / 2;
    }

    /// <summary>A proposal when the learned reaction differs from the setting by a second or more (and was not just dismissed).</summary>
    public static TrustFeature.Proposal? Propose(IReadOnlyList<ReactionSample> samples, double? setting, IReadOnlyList<Dismissed> dismissed)
    {
        if (Learned(samples) is not { } learned) return null;
        var current = setting ?? DefaultSeconds;
        if (Math.Abs(learned - current) < 1) return null;
        var id = $"reaction:{learned:0.#}";
        // "Not now" holds until five more reactions came in
        if (dismissed.Any(d => d.Id == id && samples.Count - d.Samples < MinSamples)) return null;
        var recent = samples.TakeLast(15).ToList();
        var shift = 1.5 * (learned - current);
        return new TrustFeature.Proposal(id,
            $"Leave call: your reaction time is about {learned:0.#} s, not {current:0.#} s",
            $"Median of your last {recent.Count} reactions to “Losing” and “Warp out now”: {recent.Min(s => s.Seconds):0.#}–{recent.Max(s => s.Seconds):0.#} s " +
            $"(align taken out for warp-outs, which are inferred from the hits stopping). The leave call would come about {Math.Abs(shift):0.#} s {(shift > 0 ? "earlier" : "later")}.",
            "ReactionSeconds", current, learned);
    }
}
