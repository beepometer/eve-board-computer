namespace EveBoardComputer.Desktop;

/// <summary>An optional platform listener that verifies copies came from the followed pilot's EVE window.</summary>
internal interface IClipboardWatch
{
    bool Enabled { get; set; }
}
