namespace EveBoardComputer.Computer;

// Parts of the Trust page still to come (debriefs, loss autopsies, learning); each replaces its stub.
public sealed partial class TrustFeature
{
    private partial object DebriefsSnapshot(int count) => Array.Empty<object>();
    private partial object AutopsiesSnapshot(int count) => Array.Empty<object>();
    private partial object? InstructorSnapshot() => null;
    public partial List<Proposal> Proposals() => [];

    /// <summary>Apply a proposal through the settings store (<paramref name="scope"/>: who accepted it).</summary>
    public void Accept(string id, SettingsStore settings, SettingsScope scope) => throw new ArgumentException($"No proposal '{id}'.");

    /// <summary>Not now: the proposal is not offered again until the evidence moves on.</summary>
    public void Dismiss(string id) { }
}
