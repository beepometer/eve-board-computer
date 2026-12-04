namespace EveBoardComputer.Desktop;

/// <summary>An optional platform listener that verifies copies came from the followed pilot's EVE window.</summary>
internal interface IClipboardWatch
{
    Task<string?> AnalyzeAsync(Action refresh, CancellationToken stop);
    bool Enabled { get; set; }
}
