using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EveBoardComputer.WebUi;

/// <summary>
/// Who may use the web control center. The pairing code is shown in the tray window, is valid for
/// 15 minutes after it was issued, and is only used once per device to obtain a session: a random
/// per-device secret kept in an HTTP-only cookie. Only session hashes are stored, so devices can
/// be signed out one by one, and a sniffed cookie never reveals the pairing code.
/// </summary>
public static class WebUiAccess
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(15);

    public sealed record Session(string Hash, string Device, DateTime Created, DateTime LastSeen);

    private static readonly object Gate = new();
    private static List<Session>? _sessions;

    public static string CodePath => Path.Combine(DataPaths.Root, "webui-token.txt");
    public static string SessionsPath => Path.Combine(DataPaths.Root, "webui-sessions.json");

    /// <summary>A fresh pairing code (the tray shows it; older codes stop working).</summary>
    public static string NewCode()
    {
        var code = Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        Directory.CreateDirectory(DataPaths.Root);
        File.WriteAllText(CodePath, code);
        return code;
    }

    /// <summary>The current pairing code if it is still within its lifetime.</summary>
    public static string? CurrentCode()
    {
        try
        {
            if (!File.Exists(CodePath) || DateTime.UtcNow - File.GetLastWriteTimeUtc(CodePath) > CodeLifetime) return null;
            return File.ReadAllText(CodePath).Trim() is { Length: >= 12 } c ? c : null;
        }
        catch (IOException) { return null; }
    }

    internal static bool SameSecret(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>Pairing: a valid code gives a new session secret for this device, and the code is used up.</summary>
    public static string? Pair(string code, string device)
    {
        lock (Gate)
        {
            if (CurrentCode() is not { } current || !SameSecret(code.Trim(), current)) return null;
            File.Delete(CodePath); // one device per code
            var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            var list = Load();
            list.Add(new Session(Hash(secret), device.Length > 80 ? device[..80] : device, DateTime.UtcNow, DateTime.UtcNow));
            Save(list);
            return secret;
        }
    }

    /// <summary>Is this a live session? (Constant-time over hashes.)</summary>
    public static bool Valid(string? secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length > 100) return false;
        var h = Hash(secret);
        lock (Gate)
        {
            var list = Load();
            var i = list.FindIndex(s => SameSecret(s.Hash, h));
            if (i < 0) return false;
            if (DateTime.UtcNow - list[i].LastSeen > TimeSpan.FromHours(1))
            {
                list[i] = list[i] with { LastSeen = DateTime.UtcNow };
                Save(list);
            }
            return true;
        }
    }

    public static List<Session> Sessions()
    {
        lock (Gate) return Load().ToList();
    }

    public static void SignOut(string hash)
    {
        lock (Gate) Save(Load().Where(s => s.Hash != hash).ToList());
    }

    public static void SignOutAll()
    {
        lock (Gate) Save([]);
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
        _sessions = list;
        Directory.CreateDirectory(DataPaths.Root);
        // Write-then-rename: a crash mid-write must not sign every device out
        var tmp = $"{SessionsPath}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(list));
        File.Move(tmp, SessionsPath, overwrite: true);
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
