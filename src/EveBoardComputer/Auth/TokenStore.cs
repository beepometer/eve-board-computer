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
/// Refresh tokens use current-user DPAPI on Windows and a 0600 JSON file on macOS.
/// The engine and MCP process share the file, so every
/// read-modify-write holds a cross-process mutex.
/// </summary>
public sealed class TokenStore
{
#if WINDOWS
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("eve-mcp-server/tokens/v1");
#endif
    private readonly string _path;
    private readonly object _lock = new();

    private readonly string _mutexName;

    public TokenStore(SsoOptions options)
    {
        _path = Path.GetFullPath(options.TokenFile ?? DataPaths.Tokens);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToLowerInvariant())))[..16];
        _mutexName = ProcessMutex.LocalName($"EveBoardComputerTokens-{hash}");
    }

    /// <summary>Run under both the in-process lock and the cross-process mutex.</summary>
    private T Locked<T>(Func<T> action)
    {
        lock (_lock)
        {
            using var mutex = ProcessMutex.Open(_mutexName);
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

    internal string MutexName => _mutexName;

    internal sealed record Snapshot(List<StoredCharacter> Characters, string? Recovery = null);

    public List<StoredCharacter> Load() => Read().Characters;

    internal Snapshot Read() => Locked(ReadUnlocked);

    internal T WithSnapshot<T>(Func<Snapshot, T> action) => Locked(() => action(ReadUnlocked()));

    private Snapshot ReadUnlocked()
    {
        byte[] stored;
        try { stored = File.ReadAllBytes(_path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new Snapshot([]); }

        try
        {
            var characters = JsonSerializer.Deserialize<List<StoredCharacter>>(Unprotect(stored));
            if (characters is null || characters.Any(c => c is null || c.CharacterId <= 0 || c.GrantId == Guid.Empty
                    || string.IsNullOrWhiteSpace(c.RefreshToken) || c.Name is null || c.Scopes is null)
                || characters.Select(c => c.CharacterId).Distinct().Count() != characters.Count)
                throw new JsonException("Invalid EVE grants.");
            return new Snapshot(characters);
        }
#if WINDOWS
        catch (CryptographicException)
        {
            return new Snapshot([], "Windows could not decrypt the EVE logins. Sign in again.");
        }
#endif
        catch (JsonException)
        {
            return new Snapshot([], "The EVE login file is invalid. Sign in again.");
        }
    }

    public void Upsert(StoredCharacter character) => SaveLogin(character, () => { });

    internal bool SaveLogin(StoredCharacter character, Action cacheAccess, Guid? expectedGrant = null) => Locked(() =>
    {
        var snapshot = ReadUnlocked();
        var index = snapshot.Characters.FindIndex(c => c.CharacterId == character.CharacterId);
        if (expectedGrant is { } grant && (index < 0 || snapshot.Characters[index].GrantId != grant))
            return false;
        if (index < 0) snapshot.Characters.Add(character);
        else snapshot.Characters[index] = character;
        Write(snapshot.Characters, preserveUnreadable: snapshot.Recovery is not null);
        cacheAccess();
        return true;
    });

    internal bool TrySaveRefresh(StoredCharacter original, StoredCharacter refreshed, Action cacheAccess) => Locked(() =>
    {
        var all = ReadUnlocked().Characters;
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
        var all = ReadUnlocked().Characters;
        var removed = all.RemoveAll(c => c.CharacterId == characterId && (original is null || IsSameGrant(c, original))) > 0;
        if (removed) Write(all);
        if (removed || original is null) clearAccess();
        return removed;
    });

    private static bool IsSameGrant(StoredCharacter current, StoredCharacter original)
        => current.CharacterId == original.CharacterId && current.GrantId == original.GrantId
            && current.RefreshToken == original.RefreshToken;

    private void Write(List<StoredCharacter> characters, bool preserveUnreadable = false)
    {
        DataPathOptions.CreatePrivateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = $"{_path}.{Guid.NewGuid():N}.tmp";
        var data = Protect(JsonSerializer.SerializeToUtf8Bytes(characters));
        var output = CreateTokenFile(tmp);
        try
        {
            using (output) output.Write(data);
            if (preserveUnreadable)
            {
                using var input = File.OpenRead(_path);
                using var backup = CreateTokenFile($"{_path}.unreadable-{Guid.NewGuid():N}");
                input.CopyTo(backup);
            }
            File.Move(tmp, _path, overwrite: true);
        }
        finally
        {
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static FileStream CreateTokenFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = DataPathOptions.PrivateFileMode;
        return new FileStream(path, options);
    }

#if WINDOWS
    private static byte[] Protect(byte[] data)
        => ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser);

    private static byte[] Unprotect(byte[] data)
        => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
#else
    private static byte[] Protect(byte[] data) => data;

    private static byte[] Unprotect(byte[] data) => data;
#endif
}
