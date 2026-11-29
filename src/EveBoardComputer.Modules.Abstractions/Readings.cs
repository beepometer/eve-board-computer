namespace EveBoardComputer.Modules;

/// <summary>
/// Something a module measured. New kinds come as new records deriving from this one (a minor API
/// version); a host that does not know a kind ignores it.
/// </summary>
/// <param name="Time">When it was measured (UTC).</param>
public abstract record ModuleReading(DateTime Time)
{
    /// <summary>Which module measured it (set by the host; shown wherever the value is used).</summary>
    public string Source { get; init; } = "";
}

/// <summary>A measured ship state. A hit-point reading pins the fight's HP estimate.</summary>
/// <param name="Time">When it was measured (UTC).</param>
/// <param name="Shield">Shield fraction 0..1 (null when not read).</param>
/// <param name="Armor">Armor fraction 0..1 (null when not read).</param>
/// <param name="Hull">Hull fraction 0..1 (null when not read).</param>
/// <param name="Capacitor">Capacitor fraction 0..1 (null when not read).</param>
public sealed record ShipStateReading(DateTime Time, double? Shield, double? Armor, double? Hull, double? Capacitor) : ModuleReading(Time);

/// <summary>The followed pilot, from the game log (nulls before any log line).</summary>
/// <param name="Character">The followed character's name.</param>
/// <param name="System">The solar system they are in.</param>
/// <param name="Station">The station they are docked in, if any.</param>
/// <param name="Where">"Docked", "InSpace", "Warping", ... (the board computer's own words).</param>
/// <param name="Autopilot">Whether the autopilot is on.</param>
/// <param name="InCombat">Whether the combat log shows a fight right now.</param>
/// <param name="LastLogLine">When the game last wrote a log line (UTC).</param>
public sealed record PilotContext(string? Character, string? System, string? Station, string? Where, bool? Autopilot, bool? InCombat, DateTime? LastLogLine);

/// <summary>The fight as the flight assistant estimates it.</summary>
/// <param name="Active">Whether a fight is going on.</param>
/// <param name="Verdict">"Idle", "Holding", "Thinning", "Leave" or "Tackled".</param>
/// <param name="Ship">The pilot's ship, when known.</param>
/// <param name="Shield">Estimated shield fraction 0..1 (null when the ship is unknown).</param>
/// <param name="Armor">Estimated armor fraction 0..1 (null when the ship is unknown).</param>
/// <param name="Hull">Estimated hull fraction 0..1 (null when the ship is unknown).</param>
/// <param name="IncomingDps">Damage per second taken, from the combat log.</param>
/// <param name="OutgoingDps">Damage per second dealt, from the combat log.</param>
/// <param name="Mission">The armed mission plan's title, if any.</param>
public sealed record FightContext(bool Active, string Verdict, string? Ship, double? Shield, double? Armor, double? Hull,
    double IncomingDps, double OutgoingDps, string? Mission);
