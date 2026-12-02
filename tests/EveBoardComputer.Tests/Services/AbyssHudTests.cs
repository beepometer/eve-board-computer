using EveBoardComputer.Services.Abyss.Hud;

namespace EveBoardComputer.Tests.Services;

public class AbyssHudTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 1, 22, 6, 30, TimeSpan.FromHours(4));
    private static HudProfile Classic => new(new(new(190, 127, 85), 6));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task DockedCapturesHaveNoFlightReadings(int frame)
    {
        var rect = new HudRect(116, 23, 43, 15);
        var signature = HudIcon.FromBitmap(Fixture("hangar-1"), rect);
        Assert.NotNull(signature);
        var bitmap = Fixture($"hangar-{frame}");
        var profile = new HudProfile(new(new(135, 195, 78), 18), rect, UndockSignature: signature);
        var reader = new HudReader();
        var sample = await reader.ReadAsync(bitmap, At, profile);
        Assert.Equal(new HudSample(At.ToUniversalTime()) { Docked = new(true, .95) }, sample);
        // Also exercise the ring search in the hangar, without the docked shortcut.
        Assert.Equal(new HudSample(At.ToUniversalTime()),
            await reader.ReadAsync(bitmap, At, profile with { UndockButton = null }));
    }

    [Theory]
    [InlineData(190, 127, 85)]
    [InlineData(194, 123, 89)]
    public async Task ThreeSyntheticClassicLayersAreFull(int x, int y, int radius)
    {
        var sample = await new HudReader().ReadAsync(Gauge(), At, new(new(new(x, y, radius), 6)));
        Assert.Equal(100, sample.ShieldPct!.Value);
        Assert.Equal(100, sample.ArmorPct!.Value);
        Assert.Equal(100, sample.HullPct!.Value);
        Assert.Equal(100, sample.CapacitorPct!.Value);
        Assert.Null(sample.SpeedMps);
    }

    [Theory]
    [InlineData(0, 100, 100)]
    [InlineData(50, 75, 25)]
    public async Task PartialAndZeroLayersRemainDistinct(int shield, int armor, int hull)
    {
        var sample = await new HudReader().ReadAsync(Gauge(shield, armor, hull), At, Classic);
        Assert.InRange(sample.ShieldPct!.Value, shield - 3, shield + 3);
        Assert.InRange(sample.ArmorPct!.Value, armor - 3, armor + 3);
        Assert.InRange(sample.HullPct!.Value, hull - 3, hull + 3);
    }

    [Theory]
    [InlineData(24, 100d)]
    [InlineData(12, 50d)]
    [InlineData(1, 4.2)]
    [InlineData(0, null)]
    public async Task CapacitorUsesVisibleCellsAndAbstainsWhenAllDark(int cells, double? expected)
    {
        var sample = await new HudReader().ReadAsync(Gauge(litCells: cells), At, Classic);
        Assert.Equal(expected, sample.CapacitorPct?.Value);
    }

    [Theory]
    [InlineData("1,625.5 m/s", 1625.5, false)]
    [InlineData("0 m/s", 0d, false)]
    [InlineData("625 mis", 625d, true)]
    [InlineData("16,25 m/s", null, null)]
    [InlineData("Warp", null, null)]
    public async Task SpeedRequiresAWellFormedNumericReadout(string text, double? expected, bool? repaired)
    {
        var sample = await new HudReader(new Words(null, [Word(text, 0, 0)])).ReadAsync(Gauge(), At, Classic);
        Assert.Equal(expected, sample.SpeedMps?.Value);
        Assert.Equal(repaired, sample.SpeedMps?.UnitRepaired);
    }

    [Fact]
    public async Task NoGaugeFromBlackBlankOrClippedFrame()
    {
        var reader = new HudReader();
        var black = new HudBitmap(new byte[300 * 1024], 250, 300, 1024);
        Assert.Equal(new HudSample(At.ToUniversalTime()), await reader.ReadAsync(black, At, Classic));
        Assert.Null((await reader.ReadAsync(Gauge(), At, new(new(new(1, 1, 80))))).ShieldPct);
        Assert.Throws<ArgumentException>(() => new HudBitmap(new byte[64], 4, 5, 16));
    }

    [Theory]
    [InlineData("19:59", 1199)]
    [InlineData("20:00", 1200)]
    [InlineData("00:00", 0)]
    [InlineData("20:01", null)]
    [InlineData("1:64", null)]
    public async Task RequiresLabeledBoundedCountdown(string text, int? expected)
    {
        var roi = new HudRect(0, 0, 160, 40);
        var ocr = new Words(roi, [Word("Abyss", 0, 0), Word(text, 65, 0)]);
        var profile = new HudProfile(TimerPanel: roi, TimerLabel: "Abyss");
        var reader = new HudReader(ocr);
        Assert.Equal(expected, (await reader.ReadAsync(Fixture("hangar-1"), At, profile)).TimerSeconds?.Value);
        Assert.Null((await reader.ReadAsync(Fixture("hangar-1"), At, profile with { TimerLabel = "Time left" })).TimerSeconds);
    }

    [Theory]
    [InlineData("98%", 98.0)]
    [InlineData("missing", 98.3)]
    [InlineData("50%", null)]
    public async Task ChargeTooltipChecksCapacityAndConflictingPercent(string percent, double? expected)
    {
        var image = Gauge();
        var roi = new HudRect(0, 0, image.Width, image.Height);
        var ocr = new Words(roi, [Word("Capacitor", 5, 5), Word(percent, 90, 5), Word("1,696 / 1,725", 5, 25)]);
        var sample = await new HudReader(ocr).ReadAsync(image, At, new(CapacitorTooltip: roi));
        Assert.Equal(expected, sample.CapacitorPct?.Value);
    }

    [Theory]
    [InlineData("538 m", "", 538, null)]
    [InlineData("2,450 m", "1,210 m/s", 2450, 1210.0)]
    [InlineData("2,450 m", "12,10 m/s", 2450, null)]
    public async Task VisibleOverviewRowsRequireHeadersUnitsAndExactNpcNames(string distance, string velocity,
        double distanceM, double? velocityMps)
    {
        var roi = new HudRect(0, 0, 350, 95);
        var profile = new HudProfile(Overview: new(roi, [new(OverviewField.Distance, "Distance", 0, 70),
            new(OverviewField.Name, "Type", 70, 100), new(OverviewField.Angular, "Angular", 170, 95),
            new(OverviewField.Velocity, "Velocity", 265, 85)]));
        HudWord[] words = [Word("Distance", 0, 0), Word("Type", 75, 0), Word("Angular", 175, 0), Word("Velocity", 265, 0),
            Word("12 km", 4, 20), Word("Test NPC", 75, 20), Word("0.02 rad/s", 170, 20),
            Word(distance, 4, 40), Word("Test NPC", 75, 40), Word(velocity, 265, 40),
            Word("1 km", 4, 60), Word("Unknown", 75, 60), Word("2,45 m", 4, 80), Word("Test NPC", 75, 80)];
        var names = new Dictionary<string, long> { ["Test NPC"] = 42 };
        var image = Gauge();
        var result = await new HudReader(new Words(roi, words), names).ReadAsync(image, At, profile);
        var rows = result.OverviewRows!.Value;
        Assert.Equal(2, rows.Count);
        Assert.Equal(12000, rows[0].DistanceM.Value);
        Assert.Equal(.02, rows[0].AngularRadPerSec!.Value);
        Assert.Equal(distanceM, rows[1].DistanceM.Value);
        Assert.Equal(velocityMps, rows[1].VelocityMps?.Value);
        Assert.Null(rows[1].AngularRadPerSec);
        Assert.Null((await new HudReader(new Words(roi, words[1..]), names).ReadAsync(image, At, profile)).OverviewRows);
    }

    [Fact]
    public async Task IconReadsRequireDistinctStateSignaturesAndFlightAnchor()
    {
        var image = Gauge();
        // Use an amber-cell pattern to exercise the signature matcher.
        var box = new HudRect(177, 95, 26, 28);
        var icon = HudIcon.FromBitmap(image, box)!;
        var relative = new HudRelativeRect(-13.0 / 85, -32.0 / 85, 26.0 / 85, 28.0 / 85);
        var rack = new HudRackProfile([new("F1", new(relative, [new(true, icon)]),
            new(relative, [new(true, icon), new(false, icon)]))],
            new(relative, [new("example mode", icon)]), [new(relative, [new("example effect", icon)])]);
        var profile = Classic with { Classic = Classic.Classic! with { Rack = rack } };
        var sample = await new HudReader().ReadAsync(image, At, profile);
        var mod = Assert.Single(sample.Modules!.Value);
        Assert.True(mod.Cycling!.Value);
        Assert.Null(mod.Overheated);
        Assert.Equal("example mode", sample.TacticalMode!.Value);
        Assert.Equal("example effect", Assert.Single(sample.Ewar!.Value).Value);
    }

    [Fact]
    public async Task TargetRequiresKnownNameAndCoherentArcColors()
    {
        var p = new byte[128 * 128 * 4];
        var arc = new HudTargetArc(1, 0, 90);
        for (int i = 0; i < 40; i++)
        {
            double angle = (i + .5) / 40 * Math.PI / 2;
            int x = 64 + (int)Math.Round(50 * Math.Cos(angle)), y = 64 + (int)Math.Round(50 * Math.Sin(angle));
            var offset = 4 * (128 * y + x);
            p[offset + 2] = 200;
            if (i < 20) p[offset] = p[offset + 1] = 200;
        }
        var name = new HudRect(0, 0, 128, 14);
        for (int x = 16; x < 24; x++) p[4 * (128 * 20 + x) + 1] = 200;
        var markerBox = new HudRect(16, 16, 8, 8);
        var image = new HudBitmap(p, 128, 128, 512);
        var marker = HudIcon.FromBitmap(image, markerBox)!;
        var slot = new HudTargetSlot(1, name, new(64, 64, 50), new(200, 200, 200), new(200, 0, 0),
            arc, arc with { StartDegrees = 90 }, arc with { StartDegrees = 180 }, markerBox, marker);
        var ocr = new Words(name, [Word("NPC", 1, 1)]);
        var profile = new HudProfile(TargetSlots: [slot]);
        var sample = await new HudReader(ocr, new Dictionary<string, long> { ["NPC"] = 42 }).ReadAsync(image, At, profile);
        var target = Assert.Single(sample.Targets!.Value);
        Assert.Equal(42, target.TypeId);
        Assert.Equal(50, target.ShieldPct!.Value);
        Assert.Null(target.ArmorPct);
        Assert.Null((await new HudReader(ocr).ReadAsync(image, At, profile)).Targets);
    }

#if TEST_ABYSS_HUD_OCR
    [Fact]
    public async Task WindowsRecognizerReadsStationAndClassicInstruments()
    {
        var reader = new HudReader(Assert.IsType<WindowsHudOcr>(WindowsHudOcr.TryCreate()));
        for (var i = 1; i <= 4; i++)
        {
            var sample = await reader.ReadAsync(Fixture($"hangar-{i}"), At, new(UndockButton: new(12, 0, 246, 58)));
            Assert.True(sample.Docked!.Value);
            Assert.Null(sample.ShieldPct);
        }
        var gauge = Gauge();
        using var speed = new System.Drawing.Bitmap(gauge.Width, gauge.Height);
        using (var graphics = System.Drawing.Graphics.FromImage(speed))
        using (var font = new System.Drawing.Font("Segoe UI", 13, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Pixel))
        {
            graphics.Clear(System.Drawing.Color.Black);
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            graphics.DrawString("625 m/s", font, System.Drawing.Brushes.White, 165, 181);
        }
        var pixels = gauge.Pixels.ToArray();
        for (int y = 181; y < 201; y++)
        for (int x = 150; x < 230; x++)
        {
            byte shade = speed.GetPixel(x, y).R;
            int i = y * gauge.Stride + 4 * x;
            pixels[i] = pixels[i + 1] = pixels[i + 2] = shade;
        }
        var classic = await reader.ReadAsync(new(pixels, gauge.Width, gauge.Height, gauge.Stride), At, Classic);
        Assert.Equal(625, classic.SpeedMps?.Value);
    }
#endif

    internal static HudBitmap Gauge(int shield = 100, int armor = 100, int hull = 100, int litCells = 24)
    {
        const int width = 380, height = 250, cx = 190, cy = 127, radius = 85;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y <= cy; y++)
        for (int x = cx - radius; x <= cx + radius; x++)
        {
            int dx = x - cx, dy = cy - y;
            double r = Math.Sqrt(dx * dx + dy * dy) / radius;
            var pct = r switch { > .927 and < .963 => shield, > .805 and < .841 => armor,
                > .680 and < .716 => hull, _ => -1 };
            if (pct < 0) continue;
            int i = 4 * (width * y + x);
            pixels[i + 2] = 220;
            if (Math.Atan2(dy, dx) >= Math.PI * (1 - pct / 100.0))
                pixels[i] = pixels[i + 1] = 220;
        }
        double[] radii = [.137, .205, .272, .337];
        for (int i = 0; i < litCells; i++)
        {
            double angle = Math.PI * (i / 4) / 3;
            int x = cx + (int)Math.Round(radius * radii[i % 4] * Math.Sin(angle));
            int y = cy - (int)Math.Round(radius * radii[i % 4] * Math.Cos(angle));
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                int pos = 4 * (width * (y + dy) + x + dx);
                pixels[pos + 1] = 145;
                pixels[pos + 2] = 230;
            }
        }
        return new(pixels, width, height, width * 4);
    }

    private sealed class Words(HudRect? region, HudWord[] words) : IHudOcr
    {
        public Task<IReadOnlyList<HudWord>> ReadAsync(HudBitmap bitmap, HudRect crop, CancellationToken token)
            => Task.FromResult<IReadOnlyList<HudWord>>(region is null || crop == region ? words : []);
    }

    private static HudWord Word(string text, int x, int y) => new(text, new(x, y, text.Length * 6, 10));

    // The fixtures are lossless uncompressed 24-bit BMPs with bottom-up BGR rows.
    private static HudBitmap Fixture(string name)
    {
        var file = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", "Hud", name + ".bmp"));
        int start = BitConverter.ToInt32(file, 10), width = BitConverter.ToInt32(file, 18), height = BitConverter.ToInt32(file, 22);
        Assert.Equal(24, BitConverter.ToInt16(file, 28));
        var pixels = new byte[width * height * 4];
        var stride = (width * 3 + 3) & ~3;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            Array.Copy(file, start + (height - 1 - y) * stride + x * 3, pixels, (y * width + x) * 4, 3);
        return new(pixels, width, height, width * 4);
    }
}
