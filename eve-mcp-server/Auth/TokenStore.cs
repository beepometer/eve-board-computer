using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace eve_mcp_server.Auth;

/// <summary>A logged-in character. RefreshToken never leaves this process except to the SSO token endpoint.</summary>
public sealed record StoredCharacter(long CharacterId, string Name, string RefreshToken, List<string> Scopes, DateTimeOffset LoggedInAt);

/// <summary>
/// Refresh tokens on disk, encrypted with Windows DPAPI for the current user
/// (only this Windows account on this machine can decrypt them).
/// </summary>
public sealed class TokenStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("eve-mcp-server/tokens/v1");
    private readonly string _path;
    private readonly object _lock = new();

    public TokenStore(SsoOptions options)
        => _path = options.TokenFile ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "eve-mcp-server", "tokens.bin");

    public string FilePath => _path;

    public List<StoredCharacter> Load()
    {
        lock (_lock)
        {
            if (!File.Exists(_path))
                return [];
            var json = Unprotect(File.ReadAllBytes(_path));
            return JsonSerializer.Deserialize<List<StoredCharacter>>(json) ?? [];
        }
    }

    public void Upsert(StoredCharacter character)
    {
        lock (_lock)
        {
            var all = Load().Where(c => c.CharacterId != character.CharacterId).Append(character).ToList();
            Write(all);
        }
    }

    public bool Remove(long characterId)
    {
        lock (_lock)
        {
            var all = Load();
            var removed = all.RemoveAll(c => c.CharacterId == characterId) > 0;
            if (removed)
                Write(all);
            return removed;
        }
    }

    private void Write(List<StoredCharacter> characters)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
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
