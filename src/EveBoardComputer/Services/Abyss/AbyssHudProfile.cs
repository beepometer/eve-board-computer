using System.Globalization;
using System.Text.Json;
using EveBoardComputer.Services.Abyss.Hud;

namespace EveBoardComputer.Services.Abyss;

internal sealed record AbyssHudPilot(long Id, string Name, Guid? Grant);

internal readonly record struct AbyssHudRunKey(long Pilot, DateTime Start)
{
    internal static string Root(string folder) => Path.Combine(folder, "abyss-hud");
    internal string DirectoryIn(string folder) => Path.Combine(Root(folder), Pilot.ToString(CultureInfo.InvariantCulture));
    internal string PathIn(string folder) => Path.Combine(DirectoryIn(folder), Start.Ticks.ToString(CultureInfo.InvariantCulture) + ".jsonl");
}

// A profile describes the classic layout in physical client pixels. A changed client size needs
// a fresh calibration because the HUD can be docked or moved independently of the client size.
internal sealed record AbyssHudProfile(int Version, Guid Revision, int Width, int Height, double CenterX, double CenterY,
    int Radius, int? CapacitorSpokes, string? CapacitorFitKey, bool SpeedOcr)
{
    internal const int CurrentVersion = 1;

    internal static string PathIn(string folder, long pilot)
        => Path.Combine(AbyssHudRunKey.Root(folder), pilot.ToString(CultureInfo.InvariantCulture), "profile.json");

    internal static AbyssHudProfile? Load(string folder, long pilot)
    {
        try
        {
            using var stream = new FileStream(PathIn(folder, pilot), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var profile = stream.Length <= 4096 ? JsonSerializer.Deserialize<AbyssHudProfile>(stream) : null;
            return profile?.Region(profile.Width, profile.Height) is not null ? profile : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal HudRect? Region(int width, int height)
    {
        if (Version != CurrentVersion || Revision == Guid.Empty || width != Width || height != Height ||
            width is < 1 or > 16384 || height is < 1 or > 16384 ||
            CenterX is not (>= 0 and <= 1) || CenterY is not (>= 0 and <= 1) ||
            Radius is < 25 or > 240 || CapacitorSpokes is < 1 or > 18 ||
            CapacitorSpokes.HasValue && string.IsNullOrWhiteSpace(CapacitorFitKey))
            return null;
        int x = (int)Math.Round(CenterX * width), y = (int)Math.Round(CenterY * height);
        // Include the full center/radius search and the speed readout below the medallion.
        int margin = 4 * Math.Max(2, Radius / 20) + 5;
        if (x - Radius < 0 || x + Radius >= width || y - Radius < 0 || y + .88 * Radius >= height) return null;
        int left = Math.Max(0, x - Radius - margin), top = Math.Max(0, y - Radius - margin);
        int right = Math.Min(width, x + Radius + margin + 1), bottom = Math.Min(height, y + Radius + margin + 1);
        return new(left, top, right - left, bottom - top);
    }

    internal HudProfile ForRegion(HudRect region, string? fitKey) => new(new(new(
        (int)Math.Round(CenterX * Width) - region.X, (int)Math.Round(CenterY * Height) - region.Y, Radius), fitKey == CapacitorFitKey ? CapacitorSpokes : null));
}
