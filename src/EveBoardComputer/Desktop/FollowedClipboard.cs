using EveBoardComputer.Computer;

namespace EveBoardComputer.Desktop;

/// <summary>Consumes ownership reports from the Windows clipboard listener. Only native EVE owners reach Copied.</summary>
internal sealed class FollowedClipboard(BoardData data, Func<uint> sequenceNumber, Func<string> read) : IClipboardWatch
{
    private (uint Sequence, ScanMemory.Scope? Scope, Guid? Grant)? _identified;
    private (uint Sequence, ScanMemory.Scope Scope, Guid? Grant)? _last;

    public bool Enabled
    {
        get => data.Computer.Config.ClipboardIntel;
        set => data.Computer.Configure(c => c.ClipboardIntel = value);
    }

    internal Task<string?> Copied(uint sequence, string caption, uint owner, uint foreground, CancellationToken stop)
    {
        var fix = data.Computer.FollowedPilot;
        if (!caption.StartsWith("EVE - ", StringComparison.OrdinalIgnoreCase)) return Task.FromResult<string?>(null);
        var scope = ClipboardProof.PilotWindow(fix.Who?.Name, caption) && fix.Online ? ScanMemory.Scope.For(fix) : null;
        _identified = (sequence, scope, fix.Who?.GrantId);
        if (Enabled && scope is not null && ClipboardProof.Matches(fix.Who?.Name, caption, owner, foreground))
            return AnalyzeAsync(sequence, () => { }, stop);
        return Task.FromResult<string?>(null);
    }

    public Task<string?> AnalyzeAsync(Action refresh, CancellationToken stop) =>
        AnalyzeAsync(sequenceNumber(), refresh, stop);

    private async Task<string?> AnalyzeAsync(uint sequence, Action refresh, CancellationToken stop)
    {
        var fix = data.Computer.FollowedPilot;
        var scope = ScanMemory.Scope.For(fix);
        if (scope is null) return "Pilot or system unavailable";
        var key = (sequence, scope.Value, fix.Who?.GrantId);
        if (_identified is { } source && source.Sequence == sequence && source != key)
            return "Copy from the followed pilot in this system";
        if (_last == key) return null;
        var (text, error) = ClipboardProof.Read(sequence, sequenceNumber, read);
        if (error is not null) return error;
        try
        {
            return await new ScanAnalyzer(data).AnalyzeAsync(() =>
            {
                var current = data.Computer.FollowedPilot;
                return Task.FromResult(current.Who?.GrantId == fix.Who?.GrantId && ScanMemory.Scope.For(current) == scope ? text : null);
            }, () => { _last = key; refresh(); }, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return null; }
    }
}
