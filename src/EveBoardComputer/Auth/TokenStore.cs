using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EveBoardComputer.Auth;

/// <summary>A logged-in character. RefreshToken never leaves this process except to the SSO token endpoint.</summary>
public sealed record StoredCharacter(long CharacterId, string Name, string RefreshToken, List<string> Scopes, DateTimeOffset LoggedInAt)
{
    [JsonRequired]
    public Guid GrantId { get; init; } = Guid.NewGuid();
}

/// <summary>
/// Refresh tokens on disk, encrypted with Windows DPAPI for the current user
/// (only this Windows account on this machine can decrypt them).
/// The tray app and Claude's instance share the file, so every
/// read-modify-write holds a cross-process mutex.
/// </summary>
public sealed class TokenStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("eve-mcp-server/tokens/v1");
    private readonly string _path;
    private readonly object _lock = new();

    private readonly string _mutexName;

    public TokenStore(SsoOptions options)
    {
        _path = Path.GetFullPath(options.TokenFile ?? DataPaths.Tokens);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToLowerInvariant())))[..16];
        _mutexName = $@"Local\EveBoardComputerTokens-{hash}";
    }

    /// <summary>Run under both the in-process lock and the cross-process mutex.</summary>
    private T Locked<T>(Func<T> action)
    {
        lock (_lock)
        {
            using var mutex = new Mutex(false, _mutexName);
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(10)))
                    throw new IOException("Token file is busy (another EVE Board Computer instance).");
            }
            catch (AbandonedMutexException) { /* previous owner died: state on disk is still whole (atomic rename) */ }
            try { return action(); }
            finally { mutex.ReleaseMutex(); }
        }
    }

    public string FilePath => _path;

    public List<StoredCharacter> Load() => Locked(LoadUnlocked);

    private List<StoredCharacter> LoadUnlocked()
    {
        if (!File.Exists(_path))
            return [];
        var json = Unprotect(File.ReadAllBytes(_path));
        return JsonSerializer.Deserialize<List<StoredCharacter>>(json) ?? [];
    }

    public void Upsert(StoredCharacter character) => SaveLogin(character, () => { });

    internal void SaveLogin(StoredCharacter character, Action cacheAccess) => Locked(() =>
    {
        Write(LoadUnlocked().Where(c => c.CharacterId != character.CharacterId).Append(character).ToList());
        cacheAccess();
        return true;
    });

    internal bool TrySaveRefresh(StoredCharacter original, StoredCharacter refreshed, Action cacheAccess) => Locked(() =>
    {
        var all = LoadUnlocked();
        var index = all.FindIndex(c => IsSameGrant(c, original));
        if (index < 0) return false;
        all[index] = refreshed;
        Write(all);
        cacheAccess();
        return true;
    });

    public bool Remove(long characterId) => Remove(characterId, () => { });

    internal bool Remove(long characterId, Action clearAccess, StoredCharacter? original = null) => Locked(() =>
    {
        var all = LoadUnlocked();
        var removed = all.RemoveAll(c => c.CharacterId == characterId && (original is null || IsSameGrant(c, original))) > 0;
        if (removed) Write(all);
        if (removed || original is null) clearAccess();
        return removed;
    });

    private static bool IsSameGrant(StoredCharacter current, StoredCharacter original)
        => current.CharacterId == original.CharacterId && current.GrantId == original.GrantId
            && current.RefreshToken == original.RefreshToken;

    private void Write(List<StoredCharacter> characters)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = $"{_path}.{Environment.ProcessId}.tmp";
        File.WriteAllBytes(tmp, Protect(JsonSerializer.SerializeToUtf8Bytes(characters)));
        File.Move(tmp, _path, overwrite: true);
    }

    private static byte[] Protect(byte[] data)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Token storage uses Windows DPAPI.");
        return ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);
    }

    private static byte[] Unprotect(byte[] data)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Token storage uses Windows DPAPI.");
        return ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
    }
}
