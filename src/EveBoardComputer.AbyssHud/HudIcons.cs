namespace EveBoardComputer.Services.Abyss.Hud;

// Positions and sizes are expressed in medallion radii, relative to its center.
// Calibrate tight crops of the distinguishing marks (e.g. the overload tab).
public readonly record struct HudRelativeRect(double X, double Y, double Width, double Height)
{
    internal HudRect Resolve(HudCircle c) => new(c.X + (int)Math.Round(c.Radius * X),
        c.Y + (int)Math.Round(c.Radius * Y), (int)Math.Round(c.Radius * Width), (int)Math.Round(c.Radius * Height));
}

public sealed record HudIconChoice<T>(T State, HudIcon Icon);
public sealed record HudIconSlot<T>(HudRelativeRect Box, IReadOnlyList<HudIconChoice<T>> States);
public sealed record HudModuleSlot(string Slot, HudIconSlot<bool>? Cycling, HudIconSlot<bool>? Overheated);
public sealed record HudRackProfile(IReadOnlyList<HudModuleSlot> Modules, HudIconSlot<string>? Mode,
    IReadOnlyList<HudIconSlot<string>> Ewar);

// A small color signature from a pilot-labeled exemplar. Match competing states
// within the same slot. Animated transitions may match neither.
public sealed class HudIcon
{
    private readonly byte[] _rgb;
    private HudIcon(byte[] rgb) => _rgb = rgb;

    public static HudIcon? FromBitmap(HudBitmap image, HudRect crop)
    {
        if (!image.Contains(crop) || crop.Width < 8 || crop.Height < 8) return null;
        var rgb = new byte[8 * 8 * 3];
        int min = 255, max = 0;
        for (int y = 0, i = 0; y < 8; y++)
        for (int x = 0; x < 8; x++)
        {
            var (r, g, b) = image.Color(crop.X + (int)((x + .5) * crop.Width / 8),
                crop.Y + (int)((y + .5) * crop.Height / 8));
            rgb[i++] = r; rgb[i++] = g; rgb[i++] = b;
            var brightness = Math.Max(r, Math.Max(g, b));
            min = Math.Min(min, brightness);
            max = Math.Max(max, brightness);
        }
        return max - min >= 60 ? new(rgb) : null;
    }

    internal static HudReading<T>? Read<T>(HudBitmap image, HudCircle c, HudIconSlot<T>? slot)
    {
        if (slot is null || FromBitmap(image, slot.Box.Resolve(c)) is not { } probe) return null;
        var scores = slot.States.Select(s => (s.State, Score: Similarity(probe, s.Icon)))
            .OrderByDescending(s => s.Score).ToArray();
        if (scores.Length == 0 || scores[0].Score < .93 ||
            scores.Length > 1 && scores[0].Score - scores[1].Score < .04) return null;
        return new(scores[0].State, Math.Round(scores[0].Score * .85, 3));
    }

    internal bool Matches(HudBitmap image, HudRect crop) =>
        FromBitmap(image, crop) is { } probe && Similarity(probe, this) >= .965;

    private static double Similarity(HudIcon a, HudIcon b)
    {
        int diff = 0;
        for (int i = 0; i < a._rgb.Length; i++) diff += Math.Abs(a._rgb[i] - b._rgb[i]);
        return 1 - diff / (255.0 * a._rgb.Length);
    }
}
