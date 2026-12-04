using System.Security.Cryptography;
using EveBoardComputer.Auth;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Auth;

public sealed class LoginSecretStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("evebc-keychain-");
    private static readonly StoredCharacter Pilot = new(42, "Test pilot", "throwaway-refresh-token", ["publicData"], DateTimeOffset.UtcNow);
    private SsoOptions Options => new() { ClientId = "test-client", TokenFile = Path.Combine(_root.FullName, "tokens.json") };

    [Fact]
    public void ImportedLoginsKeepTheFileUntilTheSecretReadsBack()
    {
        var file = new TokenStore(Options, null);
        file.Upsert(Pilot);
        var original = File.ReadAllBytes(file.FilePath);
        var secrets = new FakeLoginSecrets { CorruptReadBack = true };
        var secure = new TokenStore(Options, secrets);

        Assert.True(secure.Read().SecretUnavailable);
        Assert.Equal(original, File.ReadAllBytes(file.FilePath));
        Assert.Throws<LoginSecretUnavailableException>(() => secure.Remove(Pilot.CharacterId));
        Assert.Equal(original, File.ReadAllBytes(file.FilePath));

        secrets.CorruptReadBack = false;
        Assert.Equal(Pilot.GrantId, Assert.Single(secure.Load()).GrantId);
        Assert.False(File.Exists(file.FilePath));
        Assert.Equal(Pilot.RefreshToken, Assert.Single(new TokenStore(Options, secrets).Load()).RefreshToken);
    }

    [Fact]
    public void SigningInRecoversValidGrantsFromAMixedLoginFile()
    {
        var file = new TokenStore(Options, null);
        var second = Pilot with { CharacterId = 44, Name = "Second pilot", GrantId = Guid.NewGuid() };
        file.Upsert(Pilot);
        file.Upsert(second with { GrantId = Guid.Empty });
        var original = File.ReadAllBytes(file.FilePath);

        var secrets = new FakeLoginSecrets();
        var secure = new TokenStore(Options, secrets);
        secure.Upsert(second);

        Assert.Equal(new[] { Pilot.GrantId, second.GrantId }, secure.Load().Select(c => c.GrantId));
        Assert.False(File.Exists(file.FilePath));
        Assert.Equal(original, Assert.Single(secrets.Recoveries).Value.Read(allowInteraction: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelledSignInKeepsTheNewGrantOutOfKeychainRecovery(bool cancelDuringRecovery)
    {
        var file = new TokenStore(Options, null);
        var signingIn = Pilot with { CharacterId = 44, GrantId = Guid.NewGuid() };
        file.Upsert(Pilot);
        file.Upsert(signingIn with { GrantId = Guid.Empty });
        var original = File.ReadAllBytes(file.FilePath);

        using var stop = new CancellationTokenSource();
        var secrets = new FakeLoginSecrets();
        var secure = new TokenStore(Options, secrets);
        if (cancelDuringRecovery)
        {
            var archive = (FakeLoginSecrets)secrets.Recovery(Convert.ToHexString(SHA256.HashData(original)));
            archive.BeforeRead = stop.Cancel;
        }
        else stop.Cancel();

        var cached = false;
        Assert.Throws<OperationCanceledException>(() => secure.SaveLogin(signingIn, () => cached = true, stop: stop.Token));
        Assert.False(cached);

        if (cancelDuringRecovery)
        {
            Assert.Equal(Pilot.GrantId, Assert.Single(secure.Load()).GrantId);
            Assert.False(File.Exists(file.FilePath));
            Assert.Equal(original, Assert.Single(secrets.Recoveries).Value.Read(allowInteraction: false));
        }
        else
        {
            Assert.Equal(original, File.ReadAllBytes(file.FilePath));
            Assert.Empty(secrets.Recoveries);
            Assert.Null(secrets.Read(allowInteraction: false));
        }
    }

    [Fact]
    public void ReadingValidKeychainLoginsArchivesTheMalformedFileAndReportsRecovery()
    {
        var secrets = new FakeLoginSecrets();
        var secure = new TokenStore(Options, secrets);
        secure.Upsert(Pilot);
        var malformed = """[{"RefreshToken":"recoverable-test-token"},"""u8.ToArray();
        File.WriteAllBytes(secure.FilePath, malformed);
        var archive = Assert.IsType<FakeLoginSecrets>(secrets.Recovery(Convert.ToHexString(SHA256.HashData(malformed))));
        archive.CorruptReadBack = true;

        Assert.True(secure.Read().SecretUnavailable);
        Assert.Equal(malformed, File.ReadAllBytes(secure.FilePath));

        archive.CorruptReadBack = false;
        var snapshot = secure.Read();
        var updated = Pilot with { RefreshToken = "rotated-test-token" };
        Assert.True(secure.TrySaveRefresh(Pilot, updated, () => { }));
        Assert.Equal(Pilot.RefreshToken, Assert.Single(snapshot.Characters).RefreshToken);
        Assert.Contains("saved in Keychain", snapshot.Recovery);
        Assert.Equal(updated.RefreshToken, Assert.Single(secure.Load()).RefreshToken);
        Assert.Empty(_root.GetFiles());
        Assert.Equal(malformed, Assert.Single(secrets.Recoveries).Value.Read(allowInteraction: false));
    }

    [Fact]
    public async Task DeniedKeychainReportsRecoveryAndPreservesGrantsAndLogout()
    {
        var secrets = new FakeLoginSecrets();
        var store = new TokenStore(Options, secrets);
        store.Upsert(Pilot);
        var roster = new CharacterRoster(store);
        await roster.RefreshAsync();

        using var handler = new MockHttpMessageHandler();
        using var http = new HttpClient(handler);
        var sso = new EveSsoService(Options, store, http, NullLogger<EveSsoService>.Instance);
        sso.SeedAccessToken(Pilot.CharacterId, "cached", TimeSpan.FromMinutes(5));
        secrets.Denied = true;
        await roster.RefreshAsync();

        Assert.True(roster.Current!.SecretUnavailable);
        Assert.Empty(roster.Current.Characters);
        Assert.Contains("Keychain", await AuthTools.Status(sso));
        Assert.Contains("Keychain", await AuthTools.Logout(sso, Pilot.Name));
        var error = await Assert.ThrowsAsync<SsoException>(() => sso.GetAuthAsync(Pilot.CharacterId, CancellationToken.None));
        Assert.Contains("Keychain", error.Message);
        Assert.Throws<LoginSecretUnavailableException>(() => store.Upsert(Pilot with { RefreshToken = "replacement" }));
        Assert.Empty(handler.Requests);

        secrets.Denied = false;
        await roster.RefreshAsync();
        Assert.False(roster.Current!.SecretUnavailable);
        Assert.Equal(Pilot.CharacterId, Assert.Single(roster.Current.Characters).CharacterId);
        Assert.Equal(Pilot.RefreshToken, Assert.Single(store.Load()).RefreshToken);
        Assert.Contains("logged_out", await AuthTools.Logout(sso, Pilot.Name));
        Assert.Empty(store.Load());
        Assert.False(File.Exists(store.FilePath));
    }

    [Fact]
    public void ASecondStoreSeesRotationAndCannotResurrectALoggedOutGrant()
    {
        var secrets = new FakeLoginSecrets();
        var first = new TokenStore(Options, secrets);
        var other = new TokenStore(Options, secrets);
        first.Upsert(Pilot);
        var rotated = Pilot with { RefreshToken = "second-token" };
        Assert.True(other.TrySaveRefresh(Pilot, rotated, () => { }));
        Assert.Equal(rotated.RefreshToken, Assert.Single(first.Load()).RefreshToken);
        Assert.False(first.TrySaveRefresh(Pilot, Pilot, () => throw new InvalidOperationException()));
        Assert.True(first.Remove(Pilot.CharacterId));
        Assert.False(other.TrySaveRefresh(rotated, Pilot, () => throw new InvalidOperationException()));
        Assert.Empty(other.Load());
        Assert.False(File.Exists(other.FilePath));
    }

    [Fact]
    public void ProfileAccountsRespectPathCase()
    {
        var accounts = new Dictionary<string, FakeLoginSecrets>();
        ILoginSecretStore Open(string account)
        {
            if (!accounts.TryGetValue(account, out var store)) accounts.Add(account, store = new());
            return store;
        }
        SsoOptions Profile(string name) => new() { TokenFile = Path.Combine(_root.FullName, name, "tokens.json") };
        var first = new TokenStore(Profile("Pilot"), null, Open);
        var second = new TokenStore(Profile("pilot"), null, Open);
        new TokenStore(Profile("Pilot"), null).Upsert(Pilot);
        var imported = first.Read();
        Assert.Null(imported.Recovery);
        Assert.Single(imported.Characters);
        Assert.False(File.Exists(first.FilePath));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(Pilot.RefreshToken, Assert.Single(second.Load()).RefreshToken);
            return;
        }
        Assert.Empty(second.Load());
        second.Upsert(Pilot with { RefreshToken = "other-throwaway-token" });
        Assert.True(second.Remove(Pilot.CharacterId));
        Assert.Equal(Pilot.RefreshToken, Assert.Single(first.Load()).RefreshToken);
    }

    [MacKeychainFact]
    public void RealMacKeychainRoundTripUsesAThrowawayService()
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        var keychain = new MacKeychain("test-login", $"{MacKeychain.AppService}.test.{Guid.NewGuid():N}");
        try
        {
            try
            {
                keychain.Write("[]"u8.ToArray(), allowInteraction: false);
                Assert.Equal("[]"u8.ToArray(), keychain.Read(allowInteraction: false));
                keychain.Delete();
            }
            catch (LoginSecretUnavailableException ex)
            {
                throw new InvalidOperationException($"Throwaway Keychain item could not be tested (OSStatus {ex.Status}).", ex);
            }

            var file = new TokenStore(Options, null);
            file.Upsert(Pilot);
            var store = new TokenStore(Options, keychain);
            var imported = store.Read();
            Assert.Null(imported.Recovery);
            Assert.Equal(Pilot.RefreshToken, Assert.Single(imported.Characters).RefreshToken);
            Assert.False(File.Exists(file.FilePath));
            var updated = Pilot with { RefreshToken = "second-throwaway-token" };
            Assert.True(store.TrySaveRefresh(Pilot, updated, () => { }));
            Assert.Equal(updated.RefreshToken, Assert.Single(new TokenStore(Options, keychain).Load()).RefreshToken);
            Assert.True(store.Remove(Pilot.CharacterId));
            Assert.Empty(store.Load());
        }
        finally
        {
            keychain.Delete();
            Assert.Null(keychain.Read(allowInteraction: false));
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}

internal sealed class MacKeychainFactAttribute : FactAttribute
{
    public MacKeychainFactAttribute()
    {
        if (!OperatingSystem.IsMacOS()) Skip = "Requires macOS Keychain.";
        else if (Environment.GetEnvironmentVariable("EVEBC_TEST_KEYCHAIN") != "1") Skip = "Set EVEBC_TEST_KEYCHAIN=1 with an unlocked Keychain.";
    }
}

internal sealed class FakeLoginSecrets : ILoginSecretStore
{
    private byte[]? _data;
    internal bool Denied { get; set; }
    internal bool CorruptReadBack { get; set; }
    internal Action? BeforeRead { get; set; }
    internal Dictionary<string, FakeLoginSecrets> Recoveries { get; } = new();

    public ILoginSecretStore Recovery(string fingerprint)
    {
        if (!Recoveries.TryGetValue(fingerprint, out var store)) Recoveries.Add(fingerprint, store = new());
        return store;
    }

    public byte[]? Read(bool allowInteraction)
    {
        if (Denied) throw new LoginSecretUnavailableException();
        BeforeRead?.Invoke();
        return CorruptReadBack && _data is not null ? "[]"u8.ToArray() : _data?.ToArray();
    }

    public void Write(byte[] data, bool allowInteraction)
    {
        if (Denied) throw new LoginSecretUnavailableException();
        _data = data.ToArray();
    }
}
