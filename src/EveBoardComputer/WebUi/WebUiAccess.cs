using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EveBoardComputer.WebUi;

/// <summary>
/// The engine issues a 15-minute PIN for one device. Pairing gives the device a random session
/// secret kept in an HTTP-only cookie. Only session hashes are stored, so devices can be signed
/// out one by one.
/// </summary>
public static class WebUiAccess
{
    private static readonly TimeSpan PinLifetime = TimeSpan.FromMinutes(15);
    private const int MaxWrongAttempts = 5;
    private const int MaxTotalWrongAttempts = 15;
    internal static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(180);
    internal static readonly TimeSpan IdleLifetime = TimeSpan.FromDays(30);

    public sealed record Session(string Hash, string Device, DateTime Created, DateTime LastSeen, PushSubscription? Push = null);
    private sealed record PairingPin(string Value, string QrSecret, TimeProvider Clock, long IssuedAt)
    {
        internal Dictionary<IPAddress, int> Attempts { get; } = [];
        internal int TotalWrongAttempts { get; set; }
    }

    private static readonly object Gate = new();
    private static PairingPin? _pin;
    private static List<Session>? _sessions;
    private static string? _loadedPath;
    private static readonly Dictionary<string, CancellationTokenSource> StreamRevocations = new();

    public static string SessionsPath => Path.Combine(DataPaths.Root, "webui-sessions.json");

    /// <summary>Issue a fresh four-digit PIN, replacing the outstanding PIN.</summary>
    internal static string NewPin(TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        lock (Gate)
        {
            string value;
            do { value = RandomNumberGenerator.GetInt32(10_000).ToString("D4", CultureInfo.InvariantCulture); }
            while (value == _pin?.Value);
            _pin = new PairingPin(value, NewSecret(), clock, clock.GetTimestamp());
            return value;
        }
    }

    internal static bool SameSecret(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    internal static bool IsCurrentPin(string pin)
    {
        lock (Gate)
            return _pin is { } current && SameSecret(pin, current.Value)
                && current.Clock.GetElapsedTime(current.IssuedAt) < PinLifetime;
    }

    internal static void CancelPin(string? pin)
    {
        if (pin is null) return;
        lock (Gate)
            if (_pin is { } current && SameSecret(pin, current.Value)) _pin = null;
    }

    internal static string? QrSecret(string pin)
    {
        lock (Gate) return IsCurrentPin(pin) ? _pin?.QrSecret : null;
    }

    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static string NewSecret() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /// <summary>Manual attempts are limited globally and per peer. Either credential can pair one device.</summary>
    internal static string? Pair(string credential, string device, IPAddress? peer = null, TimeProvider? time = null)
    {
        lock (Gate)
        {
            if (_pin is not { } current) return null;
            if (current.Clock.GetElapsedTime(current.IssuedAt) >= PinLifetime)
            {
                _pin = null;
                return null;
            }
            if (credential.Length != 43 || !SameSecret(credential, current.QrSecret))
            {
                if (credential.Length != 4 || !credential.All(char.IsAsciiDigit)) return null;
                if (current.TotalWrongAttempts >= MaxTotalWrongAttempts) return null;
                peer ??= IPAddress.Loopback;
                if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
                var attempts = current.Attempts.GetValueOrDefault(peer);
                if (attempts >= MaxWrongAttempts) return null;
                if (!SameSecret(credential, current.Value))
                {
                    current.Attempts[peer] = attempts + 1;
                    current.TotalWrongAttempts++;
                    return null;
                }
            }

            var secret = NewSecret();
            var now = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            var session = new Session(Hash(secret), device.Length > 80 ? device[..80] : device, now, now);
            Save([.. LiveSessions(now), session]);
            _pin = null;
            return secret;
        }
    }

    public static bool Valid(string? secret) => Valid(secret, TimeProvider.System);

    internal static bool Valid(string? secret, TimeProvider time)
    {
        lock (Gate) return FindSession(secret, time.GetUtcNow().UtcDateTime, touch: true) is not null;
    }

    // Validation and registration share a lock with revocation.
    internal static (CancellationToken Revoked, DateTime ExpiresAt, TimeSpan IdleRemaining)? StreamLifetime(string? secret, TimeProvider time)
    {
        lock (Gate)
        {
            var now = time.GetUtcNow().UtcDateTime;
            if (FindSession(secret, now, touch: false) is not { } session) return null;
            if (!StreamRevocations.TryGetValue(session.Hash, out var revocation))
                StreamRevocations[session.Hash] = revocation = new CancellationTokenSource();
            return (revocation.Token, session.Created + SessionLifetime, session.LastSeen + IdleLifetime - now);
        }
    }

    private static Session? FindSession(string? secret, DateTime now, bool touch)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length > 100) return null;
        var hash = Hash(secret);
        var list = LiveSessions(now);
        var i = list.FindIndex(s => SameSecret(s.Hash, hash));
        if (i < 0) return null;
        var session = list[i];
        if (touch && now - session.LastSeen >= TimeSpan.FromMinutes(1))
        {
            var updated = list.ToList();
            updated[i] = session = session with { LastSeen = now };
            Save(updated);
        }
        return session;
    }

    private static List<Session> LiveSessions(DateTime now)
    {
        var all = Load();
        bool Expired(Session s) => now - s.Created >= SessionLifetime || now - s.LastSeen >= IdleLifetime;
        if (!all.Exists(Expired)) return all;
        var live = all.Where(s => !Expired(s)).ToList();
        Save(live);
        foreach (var expired in all.Except(live))
            if (StreamRevocations.Remove(expired.Hash, out var stream)) _ = stream.CancelAsync();
        return live;
    }

    public static List<Session> Sessions()
    {
        lock (Gate)
        {
            var now = DateTime.UtcNow;
            return Load().Where(s => now - s.Created < SessionLifetime && now - s.LastSeen < IdleLifetime).ToList();
        }
    }

    internal static string? PushEndpoint(string? secret)
    {
        lock (Gate) return FindSession(secret, DateTime.UtcNow, touch: false)?.Push?.Endpoint;
    }

    internal static bool SetPush(string? secret, PushSubscription? push)
    {
        lock (Gate)
        {
            if (FindSession(secret, DateTime.UtcNow, touch: false) is not { } owner) return false;
            // A browser can pair again using the same push endpoint. Move ownership to its new session.
            Save(Load().Select(s => s.Hash == owner.Hash ? s with { Push = push }
                : push is not null && s.Push?.Endpoint == push.Endpoint ? s with { Push = null } : s).ToList());
            return true;
        }
    }

    internal static void RemoveExpiredPush(Session attempted)
    {
        lock (Gate)
        {
            var sessions = Load();
            if (sessions.Any(s => s.Hash == attempted.Hash && s.Push == attempted.Push))
                Save(sessions.Select(s => s.Hash == attempted.Hash ? s with { Push = null } : s).ToList());
        }
    }

    internal static void RefreshSessions()
    {
        lock (Gate)
        {
            // The desktop may have shown the roster before taking over from another engine.
            _sessions = null;
            LiveSessions(DateTime.UtcNow);
        }
    }

    public static void SignOut(string hash)
    {
        CancellationTokenSource? revocation;
        lock (Gate)
        {
            Save(Load().Where(s => s.Hash != hash).ToList());
            StreamRevocations.Remove(hash, out revocation);
        }
        revocation?.Cancel();
    }

    public static void SignOutAll()
    {
        List<CancellationTokenSource> revocations;
        lock (Gate)
        {
            _pin = null;
            Save([]);
            revocations = StreamRevocations.Values.ToList();
            StreamRevocations.Clear();
        }
        foreach (var revocation in revocations) revocation.Cancel();
    }

    private static List<Session> Load()
    {
        if (_sessions is not null && _loadedPath == SessionsPath) return _sessions;
        _loadedPath = SessionsPath;
        try
        {
            _sessions = File.Exists(_loadedPath) ? JsonSerializer.Deserialize<List<Session>>(File.ReadAllText(_loadedPath)) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _sessions = [];
        }
        return _sessions;
    }

    private static void Save(List<Session> list)
    {
        DataPathOptions.CreatePrivateDirectory(DataPaths.Root);
        var path = SessionsPath;
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        DataPathOptions.WritePrivateText(tmp, JsonSerializer.Serialize(list));
        File.Move(tmp, path, overwrite: true);
        _loadedPath = path;
        _sessions = list;
    }

    /// <summary>A short device label from the browser's user agent ("Android phone", "iPhone", "Windows PC").</summary>
    public static string DeviceLabel(string? userAgent)
    {
        var ua = userAgent ?? "";
        var os = ua.Contains("iPhone") ? "iPhone" : ua.Contains("iPad") ? "iPad" : ua.Contains("Android") ? "Android" : ua.Contains("Windows") ? "Windows" : ua.Contains("Mac OS") ? "Mac" : "device";
        var browser = ua.Contains("Edg/") ? "Edge" : ua.Contains("Firefox/") ? "Firefox" : ua.Contains("Chrome/") ? "Chrome" : ua.Contains("Safari/") ? "Safari" : "browser";
        return $"{os} · {browser}";
    }
}
