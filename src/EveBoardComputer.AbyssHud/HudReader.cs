using System.Globalization;
using System.Text.RegularExpressions;

namespace EveBoardComputer.Services.Abyss.Hud;

public sealed partial class HudReader(IHudOcr? ocr = null, IReadOnlyDictionary<string, long>? npcTypes = null)
{
    public async Task<HudSample> ReadAsync(HudBitmap image, DateTimeOffset time, HudProfile profile,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var sample = new HudSample(time.ToUniversalTime());
        if (profile.UndockButton is { } button && (profile.UndockSignature?.Matches(image, button) == true ||
            Equal(Text(await Words(button)), "Undock")))
            return sample with { Docked = new(true, .95) };

        if (profile.Classic is { } classic && ClassicGauges.Locate(image, classic.ApproximateMedallion) is { } c)
        {
            var r = c.Radius;
            var speedBox = new HudRect(c.X - r / 2, c.Y + (int)(r * .62), r, (int)(r * .26));
            var speed = Speed().Match(Text(await Words(speedBox)));
            sample = sample with
            {
                Docked = new(false, .85),
                ShieldPct = ClassicGauges.Health(image, c, .945),
                ArmorPct = ClassicGauges.Health(image, c, .823),
                HullPct = ClassicGauges.Health(image, c, .698),
                CapacitorPct = ClassicGauges.Capacitor(image, c, classic.CapacitorSpokes),
                SpeedMps = speed.Success ? new(double.Parse(speed.Groups[1].Value,
                    NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands, CultureInfo.InvariantCulture),
                    speed.Groups[2].Success ? .70 : .85, UnitRepaired: speed.Groups[2].Success) : null
            };
            if (classic.Rack is { } rack)
            {
                var modules = rack.Modules.Select(m => new HudModule(m.Slot,
                    HudIcon.Read(image, c, m.Cycling), HudIcon.Read(image, c, m.Overheated)))
                    .Where(m => m.Cycling is not null || m.Overheated is not null).ToArray();
                var effects = rack.Ewar.Select(slot => HudIcon.Read(image, c, slot))
                    .OfType<HudReading<string>>().ToArray();
                sample = sample with
                {
                    Modules = modules.Length > 0 ? new(modules, .8) : null,
                    TacticalMode = HudIcon.Read(image, c, rack.Mode),
                    Ewar = effects.Length > 0 ? new(effects, .8) : null
                };
            }
        }
        if (profile.CapacitorTooltip is { } tooltip)
        {
            var words = await Words(tooltip);
            if (words.Any(w => Equal(w.Text, "Capacitor")))
            {
                var text = string.Join(" ", Lines(words).Select(Text));
                var charge = Charge().Match(text);
                var pct = Percent().Match(text);
                if (charge.Success &&
                    double.TryParse(charge.Groups[1].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var current) &&
                    double.TryParse(charge.Groups[2].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var capacity) &&
                    capacity > 0 && current <= capacity)
                {
                    double fraction = 100 * current / capacity;
                    if (!pct.Success)
                        sample = sample with { CapacitorPct = new(Math.Round(fraction, 1), .80) };
                    else
                    {
                        int shown = int.Parse(pct.Groups[1].Value, CultureInfo.InvariantCulture);
                        if (shown <= 100 && Math.Abs(shown - fraction) <= 1)
                            sample = sample with { CapacitorPct = new(shown, .95) };
                    }
                }
            }
        }
        if (profile.TargetSlots is { } slots && npcTypes is not null)
        {
            var targets = new List<HudTarget>();
            foreach (var slot in slots)
            {
                if (!slot.Marker.Matches(image, slot.MarkerBox)) continue;
                var name = string.Join(" ", Lines(await Words(slot.NameBox)).Select(Text));
                if (!npcTypes.TryGetValue(name, out var id)) continue;
                var shield = HudTargetBars.Read(image, slot, slot.Shield);
                var armor = HudTargetBars.Read(image, slot, slot.Armor);
                var hull = HudTargetBars.Read(image, slot, slot.Hull);
                if (shield is not null || armor is not null || hull is not null)
                    targets.Add(new(slot.Slot, id, new(name, .85), shield, armor, hull));
            }
            if (targets.Count > 0) sample = sample with { Targets = new(targets, .8) };
        }
        if (profile.TimerPanel is { } timer && !string.IsNullOrWhiteSpace(profile.TimerLabel))
        {
            var words = string.Join(" ", Lines(await Words(timer)).Select(Text));
            var label = profile.TimerLabel.Trim();
            if (words.StartsWith(label, StringComparison.OrdinalIgnoreCase))
            {
                var match = Countdown().Match(words[label.Length..].Trim());
                if (match.Success)
                {
                    int seconds = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * 60
                        + int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    if (seconds <= 1200) sample = sample with { TimerSeconds = new(seconds, .85) };
                }
            }
        }
        if (profile.Overview is { } overview && npcTypes is not null)
            sample = sample with { OverviewRows = ReadRows(image, await Words(overview.Panel), overview, npcTypes) };
        return sample;

        async Task<IReadOnlyList<HudWord>> Words(HudRect box) =>
            ocr is not null && image.Contains(box) ? await ocr.ReadAsync(image, box, token).ConfigureAwait(false) : [];
    }

    private static HudReading<IReadOnlyList<HudOverviewRow>>? ReadRows(HudBitmap image, IReadOnlyList<HudWord> words,
        HudOverviewProfile profile, IReadOnlyDictionary<string, long> types)
    {
        // Validate the visible headers in their calibrated columns before accepting
        // any data. A tab/column change invalidates the profile for this frame.
        var columns = profile.Columns.OrderBy(c => c.Left).ToArray();
        if (columns.Length == 0 || columns[0].Left < 0 ||
            columns.Any(c => c.Width <= 0 || (long)c.Left + c.Width > profile.Panel.Width) ||
            columns.Zip(columns.Skip(1)).Any(p => p.First.Left + p.First.Width > p.Second.Left) ||
            columns.DistinctBy(c => c.Field).Count() != columns.Length ||
            !columns.Any(c => c.Field == OverviewField.Name) || !columns.Any(c => c.Field == OverviewField.Distance))
            return null;

        var rows = new List<HudOverviewRow>();
        // Tiny headers often OCR poorly. A pilot can instead label and store
        // a glyph signature for each header during calibration.
        bool header = columns.All(c => c.Mark is { Glyphs: var g } mark && g.X >= c.Left && g.Y >= 0 &&
            (long)g.X + g.Width <= c.Left + c.Width && (long)g.Y + g.Height <= profile.Panel.Height &&
            mark.Signature.Matches(image, g with { X = profile.Panel.X + g.X, Y = profile.Panel.Y + g.Y }));
        int bodyStart = header ? columns.Max(c => c.Mark!.Glyphs.Y + c.Mark.Glyphs.Height) : 0;
        foreach (var line in Lines(words.Where(w => w.Bounds.Y >= bodyStart).ToArray()))
        {
            var cells = columns.ToDictionary(c => c.Field, c => Text(line.Where(w =>
                w.Bounds.X >= c.Left && (long)w.Bounds.X + w.Bounds.Width <= c.Left + c.Width)));
            if (!header) { header = columns.All(c => Equal(c.Header, cells[c.Field])); continue; }
            var name = cells[OverviewField.Name];
            if (!types.TryGetValue(name, out var id) || Number(cells[OverviewField.Distance], Distance()) is not { } range)
                continue;
            rows.Add(new(id, new(name, .85), range, Number(cells.GetValueOrDefault(OverviewField.Velocity), Velocity()),
                Number(cells.GetValueOrDefault(OverviewField.Angular), Angular())));
        }
        // Filters, scrolling or OCR failures can hide NPCs. Never assert an empty room.
        return rows.Count > 0 ? new(rows, .8) : null;
    }

    private static IEnumerable<List<HudWord>> Lines(IReadOnlyList<HudWord> words)
    {
        List<HudWord> row = [];
        foreach (var w in words.OrderBy(w => w.Bounds.Y + w.Bounds.Height / 2))
        {
            if (row.Count > 0 && w.Bounds.Y + w.Bounds.Height / 2 >= row[0].Bounds.Y + row[0].Bounds.Height)
            {
                yield return row;
                row = [];
            }
            row.Add(w);
        }
        if (row.Count > 0) yield return row;
    }

    private static HudReading<double>? Number(string? text, Regex pattern)
    {
        var match = pattern.Match(text ?? "");
        if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands,
            CultureInfo.InvariantCulture, out var n)) return null;
        return new(n * (match.Groups[2].Value == "km" ? 1000 : 1), .85);
    }

    private static bool Equal(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string Text(IEnumerable<HudWord> words) => string.Join(" ", words.OrderBy(w => w.Bounds.X).Select(w => w.Text));

    [GeneratedRegex(@"(?<![0-9,.])([0-9]{1,9}|[0-9]{1,3}(?:,[0-9]{3})+)\s*/\s*([0-9]{1,9}|[0-9]{1,3}(?:,[0-9]{3})+)(?![0-9,.])")]
    private static partial Regex Charge();
    [GeneratedRegex(@"(?<![0-9.])([0-9]{1,3})\s*%")]
    private static partial Regex Percent();
    [GeneratedRegex(@"^((?:[0-9]{1,6}|[0-9]{1,3}(?:,[0-9]{3}){1,2})(?:\.[0-9]{1,2})?)\s*(?:m\s*/\s*s|(mis))$", RegexOptions.CultureInvariant)]
    private static partial Regex Speed();
    [GeneratedRegex(@"^([0-9]{1,2})\s*:\s*([0-5][0-9])$")]
    private static partial Regex Countdown();
    [GeneratedRegex(@"^((?:[0-9]{1,7}|[0-9]{1,3}(?:,[0-9]{3}){1,2})(?:\.[0-9]+)?)\s*(km|m)$")]
    private static partial Regex Distance();
    [GeneratedRegex(@"^((?:[0-9]{1,6}|[0-9]{1,3},[0-9]{3})(?:\.[0-9]+)?)\s*(m/s)$")]
    private static partial Regex Velocity();
    [GeneratedRegex(@"^([0-9]{1,2}(?:\.[0-9]+)?)\s*(rad/s)$")]
    private static partial Regex Angular();
}
