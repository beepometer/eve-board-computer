namespace EveBoardComputer.Services.Abyss.Hud;

// One independently calibrated lock portrait. Angles are in degrees clockwise
// from the right; order samples from the intact end toward the damage end.
public readonly record struct HudRgb(byte R, byte G, byte B);
public sealed record HudTargetArc(double Radius, double StartDegrees, double SweepDegrees);
public sealed record HudTargetSlot(int Slot, HudRect NameBox, HudCircle Portrait, HudRgb Intact, HudRgb Lost,
    HudTargetArc Shield, HudTargetArc Armor, HudTargetArc Hull, HudRect MarkerBox, HudIcon Marker);

internal static class HudTargetBars
{
    internal static HudReading<double>? Read(HudBitmap image, HudTargetSlot slot, HudTargetArc arc)
    {
        var c = slot.Portrait;
        if (c.Radius < 8 || arc.Radius is <= 0 or > 2 || !double.IsFinite(arc.Radius) ||
            !double.IsFinite(arc.StartDegrees) || !double.IsFinite(arc.SweepDegrees) ||
            Math.Abs(arc.SweepDegrees) is < 10 or > 360 || Difference(slot.Intact, slot.Lost) < 75)
            return null;
        const int bins = 40;
        int full = 0, lost = 0;
        for (var i = 0; i < bins; i++)
        {
            int intactVotes = 0, lostVotes = 0;
            // A center pixel can fall on the separator between two HUD ticks.
            for (int j = 0; j < 5; j++)
            {
                var theta = (arc.StartDegrees + arc.SweepDegrees * (i + (j + .5) / 5) / bins) * Math.PI / 180;
                int x = c.X + (int)Math.Round(c.Radius * arc.Radius * Math.Cos(theta));
                int y = c.Y + (int)Math.Round(c.Radius * arc.Radius * Math.Sin(theta));
                if (!image.Contains(new(x, y, 1, 1))) return null;
                var (r, g, b) = image.Color(x, y);
                var color = new HudRgb(r, g, b);
                if (Difference(color, slot.Intact) <= 35) intactVotes++;
                else if (Difference(color, slot.Lost) <= 35) lostVotes++;
            }
            if (intactVotes == lostVotes) continue;
            if (intactVotes > lostVotes)
            {
                if (lost != 0) return null;
                full++;
            }
            else lost++;
        }
        var known = full + lost;
        return known >= bins - 1 ? new(Math.Round(100.0 * full / known, 1), .8 * known / bins) : null;
    }

    private static int Difference(HudRgb a, HudRgb b) => Math.Max(Math.Abs(a.R - b.R),
        Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
}
