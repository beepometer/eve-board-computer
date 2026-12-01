namespace EveBoardComputer.Services.Abyss.Hud;

internal static class ClassicGauges
{
    // Sample anticlockwise from the right edge, across the upper semicircle.
    private static readonly (double X, double Y)[] Arc = Enumerable.Range(0, 240)
        .Select(i => (Math.Cos((i + .5) * Math.PI / 240), -Math.Sin((i + .5) * Math.PI / 240))).ToArray();

    internal static HudCircle? Locate(HudBitmap image, HudCircle hint)
    {
        if (hint.Radius < 25 || hint.Radius > Math.Min(image.Width, image.Height)) return null;
        HudCircle best = hint;
        double bestScore = 0;
        // The center and radius are a search seed. Both may drift with layout/scale.
        Search(hint, Math.Max(2, hint.Radius / 20), 2);
        Search(best, 1, 2);
        return bestScore >= .42 ? best : null;

        void Search(HudCircle seed, int step, int extent)
        {
            for (var dr = -extent; dr <= extent; dr++)
            for (var dy = -extent; dy <= extent; dy++)
            for (var dx = -extent; dx <= extent; dx++)
            {
                var c = new HudCircle(seed.X + dx * step, seed.Y + dy * step, seed.Radius + dr * step);
                if (c.Radius < 25 || (long)c.X - c.Radius < 0 || (long)c.X + c.Radius >= image.Width ||
                    (long)c.Y - c.Radius < 0 || (long)c.Y + c.Radius * .4 >= image.Height) continue;

                // Each layer must have paint. The two inter-layer gaps and the dark
                // area just inside hull distinguish the ring from textures and sky.
                int shield = 0, armor = 0, hull = 0, gutter = 0;
                for (var i = 1; i < Arc.Length; i += 4)
                {
                    shield += Painted(.945);
                    armor += Painted(.823);
                    hull += Painted(.698);
                    gutter += Painted(.884) + Painted(.758) + Painted(.606);

                    int Painted(double r) => Ink(Pixel(image, c, Arc[i], r)) == 0 ? 0 : 1;
                }
                var score = (Math.Min(shield, Math.Min(armor, hull)) - gutter / 3.0) / 60;
                if (score > bestScore) (best, bestScore) = (c, score);
            }
        }
    }

    internal static HudReading<double>? Health(HudBitmap image, HudCircle c, double radius)
    {
        // Blank separator pixels are common. Require a readable majority in almost
        // every angular bin, and a single transition from lost (right) to intact.
        const int bins = 40;
        int known = 0, red = 0, firstIntact = bins, lastLost = -1;
        for (var bin = 0; bin < bins; bin++)
        {
            int intact = 0, lost = 0;
            for (var i = bin * 6; i < (bin + 1) * 6; i++)
            {
                var ink = Ink(Pixel(image, c, Arc[i], radius));
                if (ink == 1) intact++;
                if (ink == 2) lost++;
            }
            if (Math.Max(intact, lost) < 2 || intact == lost) continue;
            known++;
            if (lost > intact) { red++; lastLost = bin; }
            else firstIntact = Math.Min(firstIntact, bin);
        }
        if (known < bins - 2 || lastLost > firstIntact) return null;
        return new(Math.Round(100.0 * (known - red) / known, 1), .9 * known / bins);
    }

    internal static HudReading<double>? Capacitor(HudBitmap image, HudCircle c, int? spokes)
    {
        // Calibrate the fragment count from a full gauge on this ship/fit.
        if (spokes is not (>= 1 and <= 18)) return null;
        int lit = 0, dark = 0;
        for (int i = 0; i < spokes; i++)
        {
            var angle = 2 * Math.PI * i / spokes.Value;
            var vector = (Math.Sin(angle), -Math.Cos(angle));
            foreach (var radius in CellRadii)
            {
                int x = c.X + (int)Math.Round(c.Radius * radius * vector.Item1);
                int y = c.Y + (int)Math.Round(c.Radius * radius * vector.Item2);
                // Bright cells can have a white-hot core. Verify the amber rim in
                // the same cell so a white tooltip cannot count as stored energy.
                int reach = Math.Max(1, (int)Math.Round(c.Radius * .018));
                bool amber = false;
                int dim = 0, count = 0;
                for (int dy = -reach; dy <= reach; dy++)
                for (int dx = -reach; dx <= reach; dx++)
                {
                    var (r, g, b) = image.Color(x + dx, y + dy);
                    amber |= r >= 150 && g >= 60 && r - b >= 65;
                    if (Math.Max(r, Math.Max(g, b)) < 90) dim++;
                    count++;
                }
                if (amber) lit++;
                else if (dim >= .8 * count) dark++;
            }
        }
        var total = 4 * spokes.Value;
        // A black obstruction over just the capacitor looks like an empty gauge.
        if (lit == 0 || lit + dark != total) return null;
        return new(Math.Round(100.0 * lit / total, 1), .8);
    }

    private static readonly double[] CellRadii = [.137, .205, .272, .337];

    private static (byte, byte, byte) Pixel(HudBitmap image, HudCircle c, (double X, double Y) v, double r)
        => image.Color(c.X + (int)Math.Round(c.Radius * r * v.X), c.Y + (int)Math.Round(c.Radius * r * v.Y));

    // Classic white remaining HP and red damage. Other palettes need a profile.
    private static int Ink((byte R, byte G, byte B) p)
    {
        if (p.R > 120 && p.R - p.G > 65 && p.R - p.B > 60) return 2;
        var min = Math.Min(p.R, Math.Min(p.G, p.B));
        return min > 110 && Math.Max(p.R, Math.Max(p.G, p.B)) - min < 45 ? 1 : 0;
    }
}
