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
/// Refresh tokens use DPAPI on Windows, a 0600 file on macOS and Linux.
/// The engine and MCP process share the store, so every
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
        var identity = OperatingSystem.IsWindows() ? _path.ToLowerInvariant() : _path;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        _mutexName = ProcessMutex.LocalName($"EveBoardComputerTokens-{hash[..16]}");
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
        byte[] raw;
        try
        {
            using var input = File.OpenRead(_path);
            if (!OperatingSystem.IsWindows())
                DataPathOptions.EnsurePrivateRoot(Path.GetDirectoryName(_path)!);
            EnsurePrivateFile(input);
            raw = new byte[input.Length];
            input.ReadExactly(raw);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new Snapshot([]); }
#if WINDOWS
        try
        {
#endif
            return Parse(Unprotect(raw), "The EVE login file is invalid. Sign in again.");
#if WINDOWS
        }
        catch (CryptographicException)
        {
            return new Snapshot([], "Windows could not decrypt the EVE logins. Sign in again.");
        }
#endif
    }

    private static Snapshot Parse(byte[] data, string recovery)
    {
        try
        {
            var characters = JsonSerializer.Deserialize<List<StoredCharacter>>(data);
            if (characters is null || characters.Any(c => !IsValid(c))
                || characters.Select(c => c.CharacterId).Distinct().Count() != characters.Count)
                throw new JsonException("Invalid EVE grants.");
            return new Snapshot(characters);
        }
        catch (JsonException)
        {
            return new Snapshot([], recovery);
        }
    }

    private static bool IsValid(StoredCharacter? c) => c is not null && c.CharacterId > 0 && c.GrantId != Guid.Empty
        && !string.IsNullOrWhiteSpace(c.RefreshToken) && c.Name is not null && c.Scopes is not null;

    public void Upsert(StoredCharacter character) => SaveLogin(character, () => { });

    internal bool SaveLogin(StoredCharacter character, Action cacheAccess, Guid? expectedGrant = null,
        CancellationToken stop = default) => Locked(() =>
    {
        stop.ThrowIfCancellationRequested();
        var snapshot = ReadUnlocked();
        var index = snapshot.Characters.FindIndex(c => c.CharacterId == character.CharacterId);
        if (expectedGrant is { } grant && (index < 0 || snapshot.Characters[index].GrantId != grant))
            return false;
        if (index < 0) snapshot.Characters.Add(character);
        else snapshot.Characters[index] = character;
        stop.ThrowIfCancellationRequested();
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

    internal bool Remove(long characterId, Action clearAccess, StoredCharacter? original = null, Guid? expectedGrant = null) => Locked(() =>
    {
        var all = ReadUnlocked().Characters;
        if (expectedGrant is { } expected && all.Any(c => c.CharacterId == characterId && c.GrantId != expected))
            throw new SsoException("Pilot login changed.");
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
        DataPathOptions.EnsurePrivateRoot(Path.GetDirectoryName(_path)!);
        var tmp = $"{_path}.{Guid.NewGuid():N}.tmp";
        var data = Protect(JsonSerializer.SerializeToUtf8Bytes(characters));
        try
        {
            using (var output = CreateTokenFile(tmp))
            {
                EnsurePrivateFile(output);
                output.Write(data);
            }
            if (preserveUnreadable)
            {
                using var input = File.OpenRead(_path);
                using var backup = CreateTokenFile($"{_path}.unreadable-{Guid.NewGuid():N}");
                EnsurePrivateFile(backup);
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

    private static void EnsurePrivateFile(FileStream file)
    {
        if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(file.SafeFileHandle) != DataPathOptions.PrivateFileMode)
            File.SetUnixFileMode(file.SafeFileHandle, DataPathOptions.PrivateFileMode);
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
