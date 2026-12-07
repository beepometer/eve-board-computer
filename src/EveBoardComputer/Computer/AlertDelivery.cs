namespace EveBoardComputer.Computer;

[Flags]
public enum AwayAlerts { None = 0, Gate = 1, Tackle = 2, Deadlines = 4, Autopilot = 8 }

/// <summary>Evidence and identity for an actionable event, supplied by the feature that observed it.</summary>
public sealed record AlertDelivery(string Incident, int Stage, string Title, long PilotId, string Pilot,
    string? Place, DateTime Observed, DateTime Expires, DateTime IncidentUntil, AwayAlerts Away = AwayAlerts.None,
    DateTime? Deadline = null, long? FromSystem = null, long? NextSystem = null, string? Source = null)
{
    internal bool VoiceOnly { get; init; }
    internal CancellationToken Resolved { get; init; }
    internal bool Live => Deadline is null;
    internal bool Fresh(DateTime now) => Observed <= now && now < Expires && !Resolved.IsCancellationRequested;
}
