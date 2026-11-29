using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EveBoardComputer.WebUi;

/// <summary>
/// The tray issues a 15-minute PIN for one device. Pairing gives the device a random session
/// secret kept in an HTTP-only cookie. Only session hashes are stored, so devices can be signed
/// out one by one.
/// </summary>
public static class WebUiAccess
{
    private static readonly TimeSpan PinLifetime = TimeSpan.FromMinutes(15);
    private const int MaxWrongAttempts = 5;

    public sealed record Session(string Hash, string Device, DateTime Created, DateTime LastSeen);
    private sealed record PairingPin(string Value, TimeProvider Clock, long IssuedAt, int WrongAttempts);

    private static readonly object Gate = new();
    private static PairingPin? _pin;
    private static List<Session>? _sessions;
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
            _pin = new PairingPin(value, clock, clock.GetTimestamp(), 0);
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

    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>A PIN is consumed by a successful pairing, five wrong guesses, or expiry.</summary>
    public static string? Pair(string pin, string device)
    {
        lock (Gate)
        {
            if (_pin is not { } current) return null;
            if (current.Clock.GetElapsedTime(current.IssuedAt) >= PinLifetime)
            {
                _pin = null;
                return null;
            }
            if (pin.Length != 4 || !SameSecret(pin, current.Value))
            {
                var attempts = current.WrongAttempts + 1;
                _pin = attempts >= MaxWrongAttempts ? null : current with { WrongAttempts = attempts };
                return null;
            }
            var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            var session = new Session(Hash(secret), device.Length > 80 ? device[..80] : device, DateTime.UtcNow, DateTime.UtcNow);
            Save([.. Load(), session]);
            _pin = null;
            return secret;
        }
    }

    /// <summary>Is this a live session? (Constant-time over hashes.)</summary>
    public static bool Valid(string? secret)
    {
        lock (Gate) return FindSession(secret, touch: true) is not null;
    }

    // Validation and registration share a lock with revocation so a request racing sign-out
    // either receives a cancellable token or is rejected.
    internal static CancellationToken? StreamLifetime(string? secret)
    {
        lock (Gate)
        {
            if (FindSession(secret, touch: false) is not { } session) return null;
            if (!StreamRevocations.TryGetValue(session.Hash, out var revocation))
                StreamRevocations[session.Hash] = revocation = new CancellationTokenSource();
            return revocation.Token;
        }
    }

    private static Session? FindSession(string? secret, bool touch)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length > 100) return null;
        var hash = Hash(secret);
        var list = Load();
        var i = list.FindIndex(s => SameSecret(s.Hash, hash));
        if (i < 0) return null;
        var session = list[i];
        if (touch && DateTime.UtcNow - session.LastSeen > TimeSpan.FromHours(1))
        {
            var updated = list.ToList();
            updated[i] = session = session with { LastSeen = DateTime.UtcNow };
            Save(updated);
        }
        return session;
    }

    public static List<Session> Sessions()
    {
        lock (Gate) return Load().ToList();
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
            Save([]);
            revocations = StreamRevocations.Values.ToList();
            StreamRevocations.Clear();
        }
        foreach (var revocation in revocations) revocation.Cancel();
    }

    private static List<Session> Load()
    {
        if (_sessions is not null) return _sessions;
        try
        {
            _sessions = File.Exists(SessionsPath) ? JsonSerializer.Deserialize<List<Session>>(File.ReadAllText(SessionsPath)) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _sessions = [];
        }
        return _sessions;
    }

    private static void Save(List<Session> list)
    {
        Directory.CreateDirectory(DataPaths.Root);
        // Write-then-rename: a crash mid-write must not sign every device out
        var tmp = $"{SessionsPath}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(list));
        File.Move(tmp, SessionsPath, overwrite: true);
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
