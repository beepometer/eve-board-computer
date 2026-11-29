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
    private readonly Dictionary<uint, DuckedSession> _ducked = [];
    private readonly object _lock = new();
    private readonly string _duckFile;

    /// <param name="stateFolder">Where the volumes of a ducked EVE are kept until restored (null = the data folder).</param>
    public Ambient(ILogger logger, HttpClient http, string? stateFolder = null)
    {
        _logger = logger;
        _http = http;
        _duckFile = Path.Combine(stateFolder ?? DataPaths.Root, "ducked-volumes.json");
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
                RestoreSaved(); // a client started after a crash: back to its real level before ducking from it
                foreach (var (session, pid) in EveSessions())
                {
                    using (session)
                    {
                        if (_ducked.ContainsKey(pid)) continue;
                        var volume = session.SimpleAudioVolume.Volume;
                        var ducked = (float)(volume * Math.Clamp(level, 0.05, 1.0));
                        _ducked[pid] = new DuckedSession(pid, volume, ducked);
                        // On disk before the change: a crash from here on can still be undone at the next start
                        SaveDucked();
                        session.SimpleAudioVolume.Volume = ducked;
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
                        if (_ducked.TryGetValue(pid, out var d))
                            session.SimpleAudioVolume.Volume = d.Original;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                _logger.LogDebug(ex, "Could not restore EVE's volume");
            }
            _ducked.Clear();
            SaveDucked();
        }
    }

    /// <summary>
    /// At start-up: put back volumes a previous run left turned down (it crashed or was killed while
    /// speaking). Only sessions still at the ducked level are touched, so a volume the pilot set
    /// by hand since then stays.
    /// </summary>
    public void RestoreAfterCrash()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (_lock)
            RestoreSaved();
    }

    /// <summary>Apply and forget the saved volumes (caller holds the lock). Kept while no EVE client runs.</summary>
    private void RestoreSaved()
    {
        if (_ducked.Count > 0 || !File.Exists(_duckFile)) return; // ducked by this run: RestoreEve handles it
        List<DuckedSession> saved;
        try { saved = ParseDucked(File.ReadAllText(_duckFile)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        var clients = 0;
        try
        {
            foreach (var (session, pid) in EveSessions())
                using (session)
                {
                    clients++;
                    if (RestoreTarget(saved, pid, session.SimpleAudioVolume.Volume) is { } original)
                    {
                        session.SimpleAudioVolume.Volume = original;
                        _logger.LogInformation("Restored EVE's volume (process {Pid}) left turned down by the last run", pid);
                    }
                }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Could not restore EVE's volume");
            return; // keep the file: try again later
        }
        // No client running: keep it for when EVE starts (Windows gives it the remembered, turned-down volume)
        if (clients > 0 || saved.Count == 0)
            SaveDucked();
    }

    /// <summary>One EVE audio session turned down: its volume before and after.</summary>
    internal sealed record DuckedSession(uint Pid, float Original, float Ducked);

    /// <summary>
    /// The volume to put back on a session after a crash, or null to leave it: the same process
    /// still at the ducked level, or a restarted client (Windows keeps per-app volume) at it.
    /// </summary>
    internal static float? RestoreTarget(IReadOnlyList<DuckedSession> saved, uint pid, float current)
    {
        static bool AtDucked(DuckedSession d, float v) => Math.Abs(d.Ducked - v) < 0.01f;
        if (saved.FirstOrDefault(d => d.Pid == pid) is { } same)
            return AtDucked(same, current) ? same.Original : null;
        return saved.FirstOrDefault(d => AtDucked(d, current))?.Original;
    }

    internal static string SerializeDucked(IEnumerable<DuckedSession> sessions) => JsonSerializer.Serialize(sessions.ToList());

    /// <summary>Saved sessions; an unreadable file counts as none (volumes must stay within 0..1).</summary>
    internal static List<DuckedSession> ParseDucked(string json)
    {
        try
        {
            return (JsonSerializer.Deserialize<List<DuckedSession>>(json) ?? [])
                .Where(d => d is { Original: >= 0 and <= 1, Ducked: >= 0 and <= 1 }).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Write the ducked sessions (or delete the file when none); write-then-rename.</summary>
    private void SaveDucked()
    {
        try
        {
            if (_ducked.Count == 0)
            {
                File.Delete(_duckFile);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_duckFile)!);
            var tmp = $"{_duckFile}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, SerializeDucked(_ducked.Values));
            File.Move(tmp, _duckFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not save EVE's volumes");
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

    internal static bool IsPushUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0;

    /// <summary>Send a notification to the pilot's ntfy topic or Discord webhook.</summary>
    public async Task<bool> PushAsync(string url, string title, string text, bool urgent, CancellationToken ct)
    {
        if (!IsPushUrl(url))
            return false;
        var uri = new Uri(url);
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
            {
                if (!response.IsSuccessStatusCode)
                    _logger.LogInformation("Push to {Host} failed: {Status}", uri.Host, (int)response.StatusCode);
                return response.IsSuccessStatusCode;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogInformation("Push failed: {Message}", ex.Message);
            return false;
        }
    }

    // ---- Philips Hue ----

    /// <summary>A bridge is a bare host name or IP address (no path, query or credentials to smuggle in).</summary>
    internal static bool BridgeAddress(string bridge)
        => System.Text.RegularExpressions.Regex.IsMatch(bridge ?? "", @"^[A-Za-z0-9.\-]{1,253}(:\d{1,5})?$");

    /// <summary>Flash a Hue group (local bridge API v1): a few seconds for urgent alerts.</summary>
    public async Task<bool> HueFlashAsync(string bridge, string appKey, string group, CancellationToken ct)
    {
        if (!BridgeAddress(bridge)) return false;
        try
        {
            var url = $"http://{bridge}/api/{Uri.EscapeDataString(appKey)}/groups/{Uri.EscapeDataString(group)}/action";
            using var response = await _http.PutAsJsonAsync(url, new { alert = "lselect" }, ct);
            if (!await HueSucceeded(response, ct)) return false;
            await Task.Delay(TimeSpan.FromSeconds(4), ct);
            using var stop = await _http.PutAsJsonAsync(url, new { alert = "none" }, ct);
            return await HueSucceeded(stop, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogInformation("Hue flash failed: {Error}", ex.GetType().Name);
            return false;
        }
    }

    private static async Task<bool> HueSucceeded(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode) return false;
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return body.RootElement.ValueKind == JsonValueKind.Array && body.RootElement.GetArrayLength() > 0
            && body.RootElement.EnumerateArray().All(item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("success", out _));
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
