using System.Text.Json;

namespace EveBoardComputer.Computer;

/// <summary>How long the pilot took to act on an exit call.</summary>
/// <param name="Seconds">Seconds from the exit call to the observed departure.</param>
/// <param name="How">Jumped out or docked.</param>
public sealed record ReactionSample(DateTime At, string Rule, double Seconds, string How);

/// <summary>A dismissed proposal and the number of reactions observed when it was dismissed.</summary>
public sealed record Dismissed(string Id, long Observations);

/// <summary>
/// What the trust feature learns about the pilot, kept in trust-state.json in the data folder:
/// reaction times and dismissed proposals.
/// </summary>
public sealed class TrustState
{
    public const string FileName = "trust-state.json";
    public const int KeepReactions = 30;

    public List<ReactionSample> Reactions { get; set; } = [];
    public long ReactionObservations { get; set; }
    public List<Dismissed> Dismissed { get; set; } = [];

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
        ReactionObservations++;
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
    /// Time from the first actionable exit call to an observed jump or dock.
    /// </summary>
    public static ReactionSample? FromDebrief(Debrief d, IReadOnlyList<FightSample> samples)
    {
        if (d.Lost || !d.Left || d.LeftAt is not { } left || d.Ending is not ("jumped out" or "docked")) return null;
        foreach (var call in d.Calls.Where(c => c.Rule is "fight.losing" or "fight.leave"))
        {
            if (samples.LastOrDefault(s => s.At <= call.At) is not { Tackled: false }) continue;
            var waited = (left - call.At).TotalSeconds;
            if (waited is <= 0 or > 60) continue;
            return new ReactionSample(call.At, call.Rule, Math.Round(waited, 1), d.Ending);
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
    public static TrustFeature.Proposal? Propose(TrustState state, double? setting)
    {
        var samples = state.Reactions;
        if (Learned(samples) is not { } observed) return null;
        var learned = Math.Clamp(observed, 0.5, 20);
        var current = setting ?? DefaultSeconds;
        if (Math.Abs(learned - current) < 1) return null;
        var id = $"reaction:{learned:0.#}";
        // "Not now" holds until five more reactions came in
        if (state.Dismissed.Any(d => d.Id == id && state.ReactionObservations - d.Observations < MinSamples)) return null;
        var recent = samples.TakeLast(15).ToList();
        var shift = 1.5 * (learned - current);
        return new TrustFeature.Proposal(id,
            $"Exit reaction: {current:0.#} s → {learned:0.#} s",
            $"{recent.Count} observed exits. Leave call about {Math.Abs(shift):0.#} s {(shift > 0 ? "earlier" : "later")}.",
            "ReactionSeconds", current, learned);
    }
}
