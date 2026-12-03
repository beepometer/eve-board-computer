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
