namespace EveBoardComputer.Services.Abyss.Hud;

// A missing reading is null. An observed zero (including a stopped ship) is a value.
// Confidence measures agreement with the visual checks, not a calibrated probability.
public sealed record HudReading<T>(T Value, double Confidence, bool? UnitRepaired = null);

public sealed record HudModule(string Slot, HudReading<bool>? Cycling, HudReading<bool>? Overheated);
public sealed record HudTarget(int Slot, long TypeId, HudReading<string> Name, HudReading<double>? ShieldPct,
    HudReading<double>? ArmorPct, HudReading<double>? HullPct);
public sealed record HudOverviewRow(long TypeId, HudReading<string> Name, HudReading<double> DistanceM,
    HudReading<double>? VelocityMps, HudReading<double>? AngularRadPerSec);

public sealed record HudSample(DateTimeOffset Time)
{
    public HudReading<bool>? Docked { get; init; }
    public HudReading<double>? ShieldPct { get; init; }
    public HudReading<double>? ArmorPct { get; init; }
    public HudReading<double>? HullPct { get; init; }
    public HudReading<double>? CapacitorPct { get; init; }
    public HudReading<double>? SpeedMps { get; init; }
    public HudReading<int>? TimerSeconds { get; init; }
    public HudReading<IReadOnlyList<HudModule>>? Modules { get; init; }
    public HudReading<string>? TacticalMode { get; init; }
    public HudReading<IReadOnlyList<HudTarget>>? Targets { get; init; }
    public HudReading<IReadOnlyList<HudOverviewRow>>? OverviewRows { get; init; }
    public HudReading<IReadOnlyList<HudReading<string>>>? Ewar { get; init; }
}

// Coordinates are physical pixels in the supplied client bitmap (or cropped region).
public readonly record struct HudRect(int X, int Y, int Width, int Height);
public readonly record struct HudCircle(int X, int Y, int Radius);
public sealed record ClassicHudProfile(HudCircle ApproximateMedallion, int? CapacitorSpokes = null,
    HudRackProfile? Rack = null);
public sealed record HudProfile(ClassicHudProfile? Classic = null, HudRect? UndockButton = null,
    HudRect? TimerPanel = null, string? TimerLabel = null, HudOverviewProfile? Overview = null,
    IReadOnlyList<HudTargetSlot>? TargetSlots = null, HudRect? CapacitorTooltip = null,
    HudIcon? UndockSignature = null);

public enum OverviewField { Name, Distance, Velocity, Angular }
public sealed record HudHeaderMark(HudRect Glyphs, HudIcon Signature);
public sealed record HudColumn(OverviewField Field, string Header, int Left, int Width, HudHeaderMark? Mark = null);
public sealed record HudOverviewProfile(HudRect Panel, IReadOnlyList<HudColumn> Columns);

// Callers own the backing memory and keep it stable until ReadAsync completes.
// Top-down BGRA8, with optional padding at the end of each row.
public sealed class HudBitmap
{
    public ReadOnlyMemory<byte> Pixels { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }

    public HudBitmap(ReadOnlyMemory<byte> pixels, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0 || stride < 4L * width ||
            (height - 1L) * stride + 4L * width > pixels.Length)
            throw new ArgumentException("Invalid top-down BGRA bitmap dimensions or stride.");
        (Pixels, Width, Height, Stride) = (pixels, width, height, stride);
    }

    public bool Contains(HudRect rect) => rect.Width > 0 && rect.Height > 0 && rect.X >= 0 && rect.Y >= 0
        && (long)rect.X + rect.Width <= Width && (long)rect.Y + rect.Height <= Height;

    internal (byte R, byte G, byte B) Color(int x, int y)
    {
        var i = y * Stride + x * 4;
        var p = Pixels.Span;
        return (p[i + 2], p[i + 1], p[i]);
    }
}

// Word bounds are relative to the requested crop, in original bitmap pixels.
public sealed record HudWord(string Text, HudRect Bounds);
public interface IHudOcr
{
    Task<IReadOnlyList<HudWord>> ReadAsync(HudBitmap bitmap, HudRect crop, CancellationToken token);
}
