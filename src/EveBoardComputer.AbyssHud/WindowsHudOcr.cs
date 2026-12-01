#if WINDOWS10_0_19041_0_OR_GREATER
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace EveBoardComputer.Services.Abyss.Hud;

/// <summary>Optional Windows SDK projection. Use one instance on a single sampler worker.</summary>
public sealed class WindowsHudOcr : IHudOcr
{
    private readonly OcrEngine _engine;
    private WindowsHudOcr(OcrEngine engine) => _engine = engine;

    public static WindowsHudOcr? TryCreate(string language = "en-US")
    {
        try { return OcrEngine.TryCreateFromLanguage(new Language(language)) is { } engine ? new(engine) : null; }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or PlatformNotSupportedException or TypeLoadException)
        { return null; }
    }

    public async Task<IReadOnlyList<HudWord>> ReadAsync(HudBitmap bitmap, HudRect crop, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!bitmap.Contains(crop)) return [];
        int limit = (int)OcrEngine.MaxImageDimension;
        // Upsample tiny client glyphs, only inside explicitly selected panels.
        int scale = Math.Min(3, limit / Math.Max(crop.Width, crop.Height));
        if (scale == 0) return [];
        int width = crop.Width * scale, height = crop.Height * scale;
        var gray = GC.AllocateUninitializedArray<byte>(checked(width * height));
        for (int y = 0; y < crop.Height; y++)
        {
            for (int x = 0; x < crop.Width; x++)
            {
                var (r, g, b) = bitmap.Color(crop.X + x, crop.Y + y);
                var value = (byte)((77 * r + 150 * g + 29 * b) >> 8);
                gray.AsSpan(y * scale * width + x * scale, scale).Fill(value);
            }
            for (int dy = 1; dy < scale; dy++)
                gray.AsSpan(y * scale * width, width).CopyTo(gray.AsSpan((y * scale + dy) * width));
        }
        OcrResult result;
        try
        {
            using var input = new SoftwareBitmap(BitmapPixelFormat.Gray8, width, height);
            input.CopyFromBuffer(gray.AsBuffer());
            result = await _engine.RecognizeAsync(input).AsTask(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or PlatformNotSupportedException or TypeLoadException)
        { return []; }
        return result.Lines.SelectMany(line => line.Words).Select(w =>
        {
            var box = w.BoundingRect;
            return new HudWord(w.Text, new((int)(box.X / scale), (int)(box.Y / scale),
                (int)Math.Ceiling(box.Width / scale), (int)Math.Ceiling(box.Height / scale)));
        }).ToArray();
    }
}
#endif
