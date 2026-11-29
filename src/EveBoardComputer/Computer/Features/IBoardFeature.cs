namespace EveBoardComputer.Computer;

/// <summary>
/// One part of the board computer (killfeed, chat intel, game log and fight, watchers, …). Registered
/// in the container; the <see cref="BoardComputer"/> runs every feature once this instance is the
/// active one, and restarts a feature's loop after an unexpected error.
/// </summary>
public interface IBoardFeature
{
    /// <summary>Short name for the log ("killfeed", "chat").</summary>
    string Name { get; }

    /// <summary>The feature's work until <paramref name="stop"/>; returning early is fine (nothing to do).</summary>
    Task RunAsync(CancellationToken stop);
}
