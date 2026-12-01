using System.Text.Json;
using System.Text.Json.Nodes;

namespace EveBoardComputer.Computer;

/// <summary>
/// Learning: the time from tank warning to observed departure, measured in each debrief, feeds the hull warning's
/// lead time only as a proposal on the Trust page; nothing changes until the pilot accepts it (a settings
/// change through the settings store, like any other).
/// </summary>
public sealed partial class TrustFeature
{
    private readonly object _stateLock = new();
    private TrustState? _state;

    /// <summary>What was learned (trust-state.json). Read and changed under <see cref="_stateLock"/>.</summary>
    private TrustState State => _state ??= TrustState.Load(_folder);

    /// <summary>The hull warning's reaction allowance: the pilot's setting, else the default.</summary>
    private double ReactionSetting => _settings.Current.ReactionSeconds ?? ReactionLearning.DefaultSeconds;

    partial void ApplySettings()
    {
        var want = ReactionSetting;
        foreach (var pilot in _gamelog.FightPilots())
            if (Math.Abs(pilot.Fight.ReactionSeconds - want) > 0.01)
                lock (pilot.Fight) pilot.Fight.ReactionSeconds = want;
    }

    /// <summary>One more measured reaction (kept in trust-state.json).</summary>
    internal void Learn(ReactionSample r)
    {
        lock (_stateLock)
        {
            State.AddReaction(r);
            State.Save(_folder);
        }
    }

    public partial List<Proposal> Proposals()
    {
        lock (_stateLock)
            return ReactionLearning.Propose(State, _settings.Current.ReactionSeconds) is { } p ? [p] : [];
    }

    /// <summary>Apply a proposal through the settings store (<paramref name="scope"/>: who accepted it); strict, all or nothing.</summary>
    public void Accept(string id, SettingsStore settings, SettingsScope scope)
    {
        var p = Proposals().FirstOrDefault(x => x.Id == id) ?? throw new ArgumentException($"No proposal '{id}' (it may have changed: reload the Trust page).");
        settings.Apply(new JsonObject { [p.Setting] = JsonSerializer.SerializeToNode(p.To) }, scope, strict: true);
    }

    /// <summary>Not now: the proposal is not offered again until five more reactions came in.</summary>
    public void Dismiss(string id)
    {
        lock (_stateLock)
        {
            State.Dismissed.RemoveAll(d => d.Id == id);
            State.Dismissed.Add(new Dismissed(id, State.ReactionObservations));
            if (State.Dismissed.Count > 20) State.Dismissed.RemoveAt(0);
            State.Save(_folder);
        }
    }

    private object ReactionSnapshot()
    {
        lock (_stateLock)
        {
            var r = State.Reactions;
            return new
            {
                setting_s = ReactionSetting,
                learned_s = ReactionLearning.Learned(r),
                samples = r.Count,
                needed = ReactionLearning.MinSamples,
                recent = r.TakeLast(8).Reverse().Select(x => new { at = x.At, after = x.Rule, seconds = x.Seconds, how = x.How }).ToList()
            };
        }
    }
}
