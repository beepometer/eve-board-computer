using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

internal sealed record PushPayload(string Title, string Body, string Priority, string? Click = null)
{
    internal static readonly PushPayload Test = new("EVE Board Computer", "Test notification", "default");
}

public sealed partial class Ambient
{
    private readonly ILogger _logger;
    private readonly HttpClient _http;
    public Ambient(ILogger logger, HttpClient http)
    {
        _logger = logger;
        _http = http;
    }

    /// <summary>Time since the last keyboard or mouse input on this PC.</summary>
    public static TimeSpan Idle()
    {
        if (OperatingSystem.IsMacOS()) return MacInputIdle.Read() ?? TimeSpan.Zero;
        if (!OperatingSystem.IsWindows()) return TimeSpan.Zero;
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time)) : TimeSpan.Zero;
    }

    // ---- phone push ----

    internal static bool IsPushUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
            && System.Text.RegularExpressions.Regex.IsMatch(uri.AbsolutePath, @"^/[a-zA-Z0-9_-]{1,64}$");

    internal static bool IsAway() => Idle() >= TimeSpan.FromMinutes(5);

    /// <summary>Publish to an ntfy topic.</summary>
    internal async Task<bool> PushAsync(string url, PushPayload payload, CancellationToken ct)
    {
        if (!IsPushUrl(url)) return false;
        var uri = new Uri(url);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(payload.Body, Encoding.UTF8) };
            request.Headers.Add("Title", payload.Title);
            request.Headers.Add("Priority", payload.Priority);
            if (payload.Click is { } link) request.Headers.Add("Click", link);
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                _logger.LogInformation("Push to {Host} failed: {Status}", uri.Host, (int)response.StatusCode);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogInformation("Push to {Host} failed: {Error}", uri.Host, ex.GetType().Name);
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);
}
