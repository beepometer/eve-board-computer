using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Services.Abyss;
using EveBoardComputer.Services.Abyss.Hud;

namespace EveBoardComputer.Tray;

/// <summary>Calibrate against saved client-area frames. Never opens or operates an EVE window.</summary>
internal static class AbyssHudCalibration
{
    internal const string Command = "--calibrate-abyss-hud";

    internal static async Task<int> RunAsync(string folder, string[] args)
    {
        AttachConsole(uint.MaxValue); // Parent console for standalone WinExe invocations.
        try
        {
            if (args.Length < 6 || !long.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pilot) ||
                pilot <= 0 || Path.GetFileName(args[2]) != args[2] ||
                !Pixel(args[3], out var x) || !Pixel(args[4], out var y) || !Pixel(args[5], out var radius))
                throw new ArgumentException($"Usage: {Command} <pilotId> <framesFolder> <seedFile> <x> <y> <radius> [--capacitor <spokes> <fitRunStartUtcTicks>] [--speed-ocr] [--samples]");

            int? spokes = null;
            string? fitKey = null;
            bool speedOcr = false, printSamples = false;
            for (int i = 6; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--speed-ocr" when !speedOcr:
                        speedOcr = true;
                        break;
                    case "--samples" when !printSamples:
                        printSamples = true;
                        break;
                    case "--capacitor" when spokes is null && i + 2 < args.Length &&
                        Pixel(args[i + 1], out var count) && count is >= 1 and <= 18 &&
                        long.TryParse(args[i + 2], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks):
                        fitKey = new AbyssHistory(new ComputerOptions { DataPath = folder }).Runs(pilot)
                            .FirstOrDefault(run => run.Start.Ticks == ticks)?.Fit?.Key;
                        if (fitKey is null) throw new ArgumentException("The capacitor run needs a recorded fit for this pilot.");
                        spokes = count;
                        i += 2;
                        break;
                    default:
                        throw new ArgumentException("Invalid calibration option.");
                }
            }

            var seed = Path.GetFullPath(Path.Combine(args[1], args[2]));
            using var frozen = Image.FromFile(seed);
            var profile = new AbyssHudProfile(AbyssHudProfile.CurrentVersion, Guid.NewGuid(), frozen.Width, frozen.Height,
                (double)x / frozen.Width, (double)y / frozen.Height, radius, spokes, fitKey, speedOcr);
            if (profile.Region(frozen.Width, frozen.Height) is not { } region)
                throw new ArgumentException("The classic medallion and speed readout must fit inside the client frame.");

            var reader = new HudReader(speedOcr ? WindowsHudOcr.TryCreate() : null);
            var layout = profile.ForRegion(region, fitKey);
            var calibration = await reader.ReadAsync(Crop(frozen, region), DateTimeOffset.UtcNow, layout);
            if (calibration.ShieldPct is null || calibration.ArmorPct is null || calibration.HullPct is null ||
                spokes.HasValue && calibration.CapacitorPct?.Value != 100)
                throw new ArgumentException("The seed must show three readable classic HP arcs and full capacitor when spokes are specified.");

            int frames = 0, shield = 0, armor = 0, hull = 0, cap = 0, speed = 0;
            foreach (var file in Directory.EnumerateFiles(args[1]).Where(IsFrame).Order(StringComparer.OrdinalIgnoreCase))
            {
                frames++;
                using var image = Image.FromFile(file);
                var sample = image.Width == profile.Width && image.Height == profile.Height
                    ? await reader.ReadAsync(Crop(image, region), DateTimeOffset.UtcNow, layout) : new HudSample(DateTimeOffset.UtcNow);
                if (printSamples)
                    Console.WriteLine(JsonSerializer.Serialize(new
                    {
                        frame = Path.GetFileName(file), sample.ShieldPct, sample.ArmorPct, sample.HullPct,
                        sample.CapacitorPct, sample.SpeedMps
                    }, CompactJson.Options));
                if (sample.ShieldPct is not null) shield++;
                if (sample.ArmorPct is not null) armor++;
                if (sample.HullPct is not null) hull++;
                if (sample.CapacitorPct is not null) cap++;
                if (sample.SpeedMps is not null) speed++;
            }

            var path = AbyssHudProfile.PathIn(folder, pilot);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(profile, CompactJson.Options));
                File.Move(temporary, path, overwrite: true);
            }
            finally { File.Delete(temporary); }

            Console.Error.WriteLine($"Profile saved. Readable out of {frames} frames");
            Console.Error.WriteLine($"Shield {shield}, armor {armor}, hull {hull}, capacitor {cap}, speed {speed}.");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ExternalException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    private static bool Pixel(string value, out int number)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    private static bool IsFrame(string file)
        => Path.GetExtension(file).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp";

    private static HudBitmap Crop(Image image, HudRect roi)
    {
        var bounds = new Rectangle(0, 0, roi.Width, roi.Height);
        using var bitmap = new Bitmap(roi.Width, roi.Height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.DrawImage(image, bounds, roi.X, roi.Y, roi.Width, roi.Height, GraphicsUnit.Pixel);
        }
        var data = bitmap.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = roi.Width * 4;
            var pixels = new byte[stride * roi.Height];
            for (int row = 0; row < roi.Height; row++)
                Marshal.Copy(data.Scan0 + row * data.Stride, pixels, row * stride, stride);
            return new(pixels, roi.Width, roi.Height, stride);
        }
        finally { bitmap.UnlockBits(data); }
    }

    [DllImport("kernel32.dll")] private static extern bool AttachConsole(uint processId);
}
