using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// Alerts beyond the speakers, all outside the game client:
/// <list type="bullet">
/// <item>Ducking: EVE's own audio is turned down (through Windows' per-app volume) while the computer speaks, then restored.</item>
/// <item>Away push: urgent alerts go to the pilot's phone (ntfy topic or Discord webhook URL they chose) when the PC has been idle.</item>
/// <item>Philips Hue: lights flash on urgent alerts (local bridge API, paired by the pilot).</item>
/// </list>
/// </summary>
public sealed class Ambient
{
    private readonly ILogger _logger;
    private readonly HttpClient _http;
    private readonly Dictionary<uint, float> _ducked = [];
    private readonly object _lock = new();

    public Ambient(ILogger logger, HttpClient http)
    {
        _logger = logger;
        _http = http;
    }

    // ---- ducking ----

    /// <summary>Turn the EVE client(s) down to <paramref name="level"/> of their volume.</summary>
    public void DuckEve(double level)
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (_lock)
        {
            try
            {
                foreach (var (session, pid) in EveSessions())
                {
                    using (session)
                    {
                        if (_ducked.ContainsKey(pid)) continue;
                        var volume = session.SimpleAudioVolume.Volume;
                        _ducked[pid] = volume;
                        session.SimpleAudioVolume.Volume = (float)(volume * Math.Clamp(level, 0.05, 1.0));
                    }
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                _logger.LogDebug(ex, "Could not duck EVE");
            }
        }
    }

    /// <summary>Put EVE's volume back exactly where it was.</summary>
    public void RestoreEve()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (_lock)
        {
            if (_ducked.Count == 0) return;
            try
            {
                foreach (var (session, pid) in EveSessions())
                    using (session)
                        if (_ducked.TryGetValue(pid, out var volume))
                            session.SimpleAudioVolume.Volume = volume;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                _logger.LogDebug(ex, "Could not restore EVE's volume");
            }
            _ducked.Clear();
        }
    }

    private static IEnumerable<(NAudio.CoreAudioApi.AudioSessionControl Session, uint Pid)> EveSessions()
    {
        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
        var sessions = device.AudioSessionManager.Sessions;
        for (var i = 0; i < sessions.Count; i++)
        {
            var s = sessions[i];
            var pid = s.GetProcessID;
            string? name = null;
            try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); name = p.ProcessName; }
            catch (ArgumentException) { }
            if (name?.Equals("exefile", StringComparison.OrdinalIgnoreCase) == true)
                yield return (s, pid);
            else
                s.Dispose();
        }
    }

    // ---- away detection ----

    /// <summary>Time since the last keyboard or mouse input on this PC.</summary>
    public static TimeSpan Idle()
    {
        if (!OperatingSystem.IsWindows()) return TimeSpan.Zero;
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time)) : TimeSpan.Zero;
    }

    // ---- phone push ----

    /// <summary>
    /// Send to the pilot's own push URL: an ntfy topic (https://ntfy.sh/your-topic or a self-hosted
    /// server) gets the text as a notification; a Discord webhook URL gets a message.
    /// </summary>
    public async Task PushAsync(string url, string title, string text, bool urgent, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return;
        try
        {
            HttpResponseMessage response;
            if (uri.Host.EndsWith("discord.com", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath.Contains("/webhooks/"))
                response = await _http.PostAsJsonAsync(uri, new { content = $"**{title}** {text}", allowed_mentions = new { parse = Array.Empty<string>() } }, ct);
            else
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(text, Encoding.UTF8) };
                request.Headers.Add("Title", title);
                request.Headers.Add("Priority", urgent ? "high" : "default");
                request.Headers.Add("Tags", urgent ? "warning" : "rocket");
                response = await _http.SendAsync(request, ct);
            }
            using (response)
                if (!response.IsSuccessStatusCode)
                    _logger.LogInformation("Push to {Host} failed: {Status}", uri.Host, (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogInformation("Push failed: {Message}", ex.Message);
        }
    }

    // ---- Philips Hue ----

    /// <summary>A bridge is a bare host name or IP address (no path, query or credentials to smuggle in).</summary>
    internal static bool BridgeAddress(string bridge)
        => System.Text.RegularExpressions.Regex.IsMatch(bridge ?? "", @"^[A-Za-z0-9.\-]{1,253}(:\d{1,5})?$");

    /// <summary>Flash a Hue group (local bridge API v1): a few seconds for urgent alerts.</summary>
    public async Task HueFlashAsync(string bridge, string appKey, string group, CancellationToken ct)
    {
        if (!BridgeAddress(bridge)) return;
        try
        {
            var url = $"http://{bridge}/api/{Uri.EscapeDataString(appKey)}/groups/{Uri.EscapeDataString(group)}/action";
            using var response = await _http.PutAsJsonAsync(url, new { alert = "lselect" }, ct);
            await Task.Delay(TimeSpan.FromSeconds(4), ct);
            using var stop = await _http.PutAsJsonAsync(url, new { alert = "none" }, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogInformation("Hue flash failed: {Message}", ex.Message);
        }
    }

    /// <summary>Pair with a Hue bridge: the pilot presses the bridge's link button first. Returns the app key.</summary>
    public async Task<string> HuePairAsync(string bridge, CancellationToken ct)
    {
        if (!BridgeAddress(bridge)) throw new InvalidOperationException("Type the bridge's IP address (like 192.168.1.20).");
        using var response = await _http.PostAsJsonAsync($"http://{bridge}/api", new { devicetype = "eve_board_computer#pc" }, ct);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var first = doc.RootElement.EnumerateArray().FirstOrDefault();
        if (first.TryGetProperty("success", out var ok))
            return ok.GetProperty("username").GetString()!;
        var error = first.TryGetProperty("error", out var e) ? e.GetProperty("description").GetString() : "unknown answer";
        throw new InvalidOperationException($"The bridge said: {error}. Press its round link button, then try again within 30 seconds.");
    }

    /// <summary>Find Hue bridges on this network through Philips' discovery service.</summary>
    public async Task<List<string>> HueDiscoverAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await _http.GetStringAsync("https://discovery.meethue.com/", ct));
        return doc.RootElement.EnumerateArray().Select(b => b.GetProperty("internalipaddress").GetString()!).ToList();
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
