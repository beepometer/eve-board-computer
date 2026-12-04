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
/// Refresh tokens use DPAPI on Windows, the Keychain on macOS and a 0600 file on Linux.
/// The engine and MCP process share the store, so every
/// read-modify-write holds a cross-process mutex.
/// </summary>
public sealed class TokenStore
{
    private const string ArchivedLoginFile = "Damaged EVE login file saved in Keychain.";
#if WINDOWS
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("eve-mcp-server/tokens/v1");
#endif
    private readonly string _path;
    private readonly object _lock = new();

    private readonly string _mutexName;

    private readonly ILoginSecretStore? _secrets;

    public TokenStore(SsoOptions options) : this(options, null, OpenPlatformStore) { }

    internal TokenStore(SsoOptions options, ILoginSecretStore? secrets, Func<string, ILoginSecretStore?>? openStore = null)
    {
        _path = Path.GetFullPath(options.TokenFile ?? DataPaths.Tokens);
        var identity = OperatingSystem.IsWindows() ? _path.ToLowerInvariant() : _path;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        _mutexName = ProcessMutex.LocalName($"EveBoardComputerTokens-{hash[..16]}");
        _secrets = openStore?.Invoke(hash) ?? secrets;
    }

    private static ILoginSecretStore? OpenPlatformStore(string account) =>
        OperatingSystem.IsMacOS() ? new MacKeychain(account) : null;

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

    internal sealed record Snapshot(List<StoredCharacter> Characters, string? Recovery = null, bool SecretUnavailable = false);

    internal bool UsesSecretStore => _secrets is not null;

    public List<StoredCharacter> Load() => Read().Characters;

    internal Snapshot Read(bool allowInteraction = false) => Locked(() => ReadUnlocked(allowInteraction));

    internal T WithSnapshot<T>(Func<Snapshot, T> action) => Locked(() => action(ReadUnlocked()));

    private Snapshot ReadUnlocked(bool allowInteraction = false)
    {
        if (_secrets is null) return ReadFile(out _);
        try
        {
            var data = _secrets.Read(allowInteraction);
            var file = ReadFile(out var raw, recoverGrants: data is null);
            if (data is not null)
            {
                var stored = Parse(data, "The EVE logins in the Keychain are invalid. Sign in again.");
                if (raw is not null && stored.Recovery is null)
                {
                    if (file.Recovery is not null)
                    {
                        Archive(raw, allowInteraction);
                        stored = stored with { Recovery = ArchivedLoginFile };
                    }
                    else if (!data.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(file.Characters)))
                        throw new LoginSecretUnavailableException();
                    File.Delete(_path);
                }
                return stored;
            }

            if (raw is not null)
            {
                if (file.Recovery is not null)
                {
                    Archive(raw, allowInteraction);
                    file = file with { Recovery = ArchivedLoginFile };
                }
                var loginData = JsonSerializer.SerializeToUtf8Bytes(file.Characters);
                _secrets.Write(loginData, allowInteraction);
                VerifySecret(_secrets, loginData, allowInteraction);
                File.Delete(_path);
            }
            return file;
        }
        catch (LoginSecretUnavailableException ex)
        {
            return new([], ex.Message, SecretUnavailable: true);
        }
    }

    private void Archive(byte[] raw, bool allowInteraction)
    {
        var recovery = _secrets!.Recovery(Convert.ToHexString(SHA256.HashData(raw)));
        recovery.Write(raw, allowInteraction);
        VerifySecret(recovery, raw, allowInteraction);
    }

    private static void VerifySecret(ILoginSecretStore store, byte[] expected, bool allowInteraction)
    {
        if (store.Read(allowInteraction) is not { } verified || !expected.AsSpan().SequenceEqual(verified))
            throw new LoginSecretUnavailableException();
    }

    private Snapshot ReadFile(out byte[]? raw, bool recoverGrants = false)
    {
        raw = null;
        try { raw = File.ReadAllBytes(_path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new Snapshot([]); }
#if WINDOWS
        try
        {
#endif
            var cleartext = Unprotect(raw);
            var file = Parse(cleartext, "The EVE login file is invalid. Sign in again.");
            return recoverGrants && file.Recovery is not null ? file with { Characters = RecoverGrants(cleartext) } : file;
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

    private static List<StoredCharacter> RecoverGrants(byte[] data)
    {
        var grants = new List<StoredCharacter>();
        var reader = new Utf8JsonReader(data);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) return [];
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                using var record = JsonDocument.ParseValue(ref reader);
                try
                {
                    if (record.RootElement.Deserialize<StoredCharacter>() is { } grant && IsValid(grant))
                        grants.Add(grant);
                }
                catch (JsonException) { }
            }
        }
        catch (JsonException) { } // Keep complete grants before a damaged record.
        return [.. grants.GroupBy(grant => grant.CharacterId).Where(group => group.Count() == 1).Select(group => group.Single())];
    }

    public void Upsert(StoredCharacter character) => SaveLogin(character, () => { });

    internal bool SaveLogin(StoredCharacter character, Action cacheAccess, Guid? expectedGrant = null,
        CancellationToken stop = default) => Locked(() =>
    {
        stop.ThrowIfCancellationRequested();
        var snapshot = ReadForWrite();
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
        var all = ReadForWrite().Characters;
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
        var all = ReadForWrite().Characters;
        if (expectedGrant is { } expected && all.Any(c => c.CharacterId == characterId && c.GrantId != expected))
            throw new SsoException("Pilot login changed.");
        var removed = all.RemoveAll(c => c.CharacterId == characterId && (original is null || IsSameGrant(c, original))) > 0;
        if (removed) Write(all);
        if (removed || original is null) clearAccess();
        return removed;
    });

    private Snapshot ReadForWrite()
    {
        var snapshot = ReadUnlocked();
        if (snapshot.SecretUnavailable) throw new LoginSecretUnavailableException();
        return snapshot;
    }

    private static bool IsSameGrant(StoredCharacter current, StoredCharacter original)
        => current.CharacterId == original.CharacterId && current.GrantId == original.GrantId
            && current.RefreshToken == original.RefreshToken;

    private void Write(List<StoredCharacter> characters, bool preserveUnreadable = false)
    {
        if (_secrets is not null)
        {
            var secret = JsonSerializer.SerializeToUtf8Bytes(characters);
            _secrets.Write(secret, allowInteraction: false);
            if (preserveUnreadable) VerifySecret(_secrets, secret, allowInteraction: false);
            return;
        }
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
