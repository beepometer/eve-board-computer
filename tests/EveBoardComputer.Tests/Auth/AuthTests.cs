using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Desktop;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Auth;

public sealed class AuthTests : IDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromMinutes(1);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eve-auth-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static string Jwt(object payload)
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\"}"))}.{B64(JsonSerializer.SerializeToUtf8Bytes(payload))}.sig";
    }

    [Fact]
    public void JwtClaims_ReadsCharacterAndScopes()
    {
        var token = Jwt(new
        {
            iss = "https://login.eveonline.com",
            aud = new[] { "client-123", "EVE Online" },
            sub = "CHARACTER:EVE:90000001",
            name = "Test Pilot",
            scp = new[] { "esi-skills.read_skills.v1", "esi-wallet.read_character_wallet.v1" }
        });

        var claims = JwtClaims.Parse(token, "client-123");

        Assert.Equal(90000001, claims.CharacterId);
        Assert.Equal("Test Pilot", claims.Name);
        Assert.Equal(2, claims.Scopes.Count);
    }

    [Fact]
    public void JwtClaims_SingleScopeAsString()
    {
        var token = Jwt(new { iss = "login.eveonline.com", aud = "client-123", sub = "CHARACTER:EVE:1", name = "X", scp = "publicData" });

        Assert.Equal(["publicData"], JwtClaims.Parse(token, "client-123").Scopes);
    }

    [Theory]
    [InlineData("https://evil.example", "client-123", "CHARACTER:EVE:1")]
    [InlineData("https://login.eveonline.com", "other-app", "CHARACTER:EVE:1")]
    [InlineData("https://login.eveonline.com", "client-123", "CORPORATION:EVE:1")]
    public void JwtClaims_RejectsWrongIssuerAudienceOrSubject(string iss, string aud, string sub)
    {
        var token = Jwt(new { iss, aud = new[] { aud }, sub, name = "X" });

        Assert.Throws<SsoException>(() => JwtClaims.Parse(token, "client-123"));
    }

    [Fact]
    public void TokenStore_RoundTrips()
    {
        var store = new TokenStore(new SsoOptions { TokenFile = new DataPathOptions(_dir).Tokens });
        store.Upsert(new StoredCharacter(1, "Alpha", "refresh-secret-1", ["a"], DateTimeOffset.UtcNow));
        store.Upsert(new StoredCharacter(2, "Beta", "refresh-secret-2", ["b"], DateTimeOffset.UtcNow));
        store.Upsert(new StoredCharacter(1, "Alpha", "refresh-secret-1b", ["a"], DateTimeOffset.UtcNow));

        var all = store.Load();
        Assert.Equal([1L, 2L], all.Select(c => c.CharacterId));
        Assert.Equal("refresh-secret-1b", all.Single(c => c.CharacterId == 1).RefreshToken);

#if WINDOWS
        // Not readable as plain text on disk
        var raw = File.ReadAllBytes(store.FilePath);
        Assert.DoesNotContain("refresh-secret", Encoding.UTF8.GetString(raw));
        Assert.DoesNotContain("refresh-secret", Encoding.Unicode.GetString(raw));

#else
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal("tokens.json", Path.GetFileName(store.FilePath));
            Assert.Equal(DataPathOptions.PrivateFileMode, File.GetUnixFileMode(store.FilePath));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_dir));
        }
        Assert.Contains("refresh-secret-1b", File.ReadAllText(store.FilePath));
#endif

        Assert.True(store.Remove(2));
        Assert.Single(store.Load());
    }

    [Fact]
    public void UnixTokenStoreTightensExistingTokenFileBeforeLoading()
    {
        if (OperatingSystem.IsWindows()) return;

        var path = new DataPathOptions(_dir).Tokens;
        DataPathOptions.CreatePrivateDirectory(_dir);
        var pilot = new StoredCharacter(1, "Alpha", "test-refresh-token", [], DateTimeOffset.UtcNow);
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new[] { pilot }));
        File.SetUnixFileMode(path, DataPathOptions.PrivateFileMode | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var store = new TokenStore(new SsoOptions { TokenFile = path });
        Assert.Equal(pilot.GrantId, Assert.Single(store.Load()).GrantId);
        Assert.Equal(DataPathOptions.PrivateFileMode, File.GetUnixFileMode(path));
    }

    [Fact]
    public void UnixTokenStoreRefusesNonPrivateTokenDirectory()
    {
        if (OperatingSystem.IsWindows()) return;

        var store = new TokenStore(new SsoOptions { TokenFile = new DataPathOptions(_dir).Tokens });
        var pilot = new StoredCharacter(1, "Alpha", "test-refresh-token", [], DateTimeOffset.UtcNow);
        DataPathOptions.CreatePrivateDirectory(_dir);
        File.SetUnixFileMode(_dir, File.GetUnixFileMode(_dir) | UnixFileMode.OtherExecute);

        Assert.Throws<UnauthorizedAccessException>(() => store.Upsert(pilot));
        Assert.False(File.Exists(store.FilePath));

        var privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(_dir, privateMode);
        store.Upsert(pilot);
        File.SetUnixFileMode(_dir, privateMode | UnixFileMode.OtherExecute);

        Assert.Throws<UnauthorizedAccessException>(() => store.Load());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingCodeExchangeCannotBeSuperseded(bool rejoin)
    {
        using var available = new TcpListener(IPAddress.Loopback, 0);
        available.Start();
        var port = ((IPEndPoint)available.LocalEndpoint).Port;
        available.Stop();
        var options = new SsoOptions
        {
            ClientId = "client-123", CallbackPort = port, TokenFile = Path.Combine(_dir, "tokens.bin")
        };
        var store = new TokenStore(options);
        var original = new StoredCharacter(1, "Pilot", "original", ["publicData"], DateTimeOffset.UtcNow);
        store.Upsert(original);
        var exchanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ssoHttp = new HttpClient(new TokenHandler((_, ct) =>
        {
            exchanging.SetResult();
            return response.Task.WaitAsync(ct);
        }));
        using var callbackHttp = new HttpClient(new HttpClientHandler { UseProxy = false });
        var sso = new EveSsoService(options, store, ssoHttp, NullLogger<EveSsoService>.Instance);
        var first = sso.BeginLogin(1, ["publicData"], openBrowser: false);
        var state = System.Web.HttpUtility.ParseQueryString(new Uri(first.Url).Query)["state"];
        var callback = callbackHttp.GetAsync($"{options.CallbackUrl}?code=code&state={state}");
        try
        {
            await exchanging.Task.WaitAsync(TestTimeout);
            if (rejoin)
                Assert.Same(first.Completion, sso.BeginLogin(1, ["publicData"], openBrowser: false).Completion);
            else
                Assert.Equal("EVE sign-in pending.", Assert.Throws<InvalidOperationException>(
                    () => sso.BeginLogin(1, ["esi-ui.write_waypoint.v1"], openBrowser: false)).Message);
        }
        finally { response.SetResult(TokenResponse("fresh")); }

        using var received = await callback.WaitAsync(TestTimeout);
        Assert.Equal(HttpStatusCode.OK, received.StatusCode);
        Assert.True((await first.Completion.WaitAsync(TestTimeout)).Success);
        Assert.Equal("fresh", Assert.Single(store.Load()).RefreshToken);
    }

    [Fact]
    public async Task CancelledDesktopGrantLetsAnotherPilotSignInAndDiscardsTheOldCallback()
    {
        using var available = new TcpListener(IPAddress.Loopback, 0);
        available.Start();
        var port = ((IPEndPoint)available.LocalEndpoint).Port;
        available.Stop();
        var options = new SsoOptions
        {
            ClientId = "client-123", CallbackPort = port, TokenFile = Path.Combine(_dir, "tokens.bin")
        };
        var store = new TokenStore(options);
        var alpha = new StoredCharacter(1, "Alpha", "alpha", ["publicData"], DateTimeOffset.UtcNow);
        var bravo = new StoredCharacter(2, "Bravo", "bravo", ["publicData"], DateTimeOffset.UtcNow);
        store.Upsert(alpha);
        store.Upsert(bravo);
        var exchangeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exchangeReply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstUrl = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        const string scope = ActionTools.OpenWindowScope;
        using var http = new HttpClient(new TokenHandler((_, _) =>
        {
            exchangeEntered.SetResult();
            return exchangeReply.Task;
        }));
        var sso = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance, null,
            url => { firstUrl.TrySetResult(url); return true; });
        using var engine = new ReplayEngine(DateTime.UtcNow, new(), configure: b =>
        {
            b.Services.AddSingleton(store);
            b.Services.AddSingleton(sso);
        });
        var data = new BoardData(engine.Services, null);
        await data.Roster.RefreshAsync(true);
        using var stop = new CancellationTokenSource(TestTimeout);
        using var browser = new HttpClient(new HttpClientHandler { UseProxy = false });
        var signIn = BoardSignIn.GrantAsync(data, null, alpha, [scope], _ => { }, stop.Token);
        var url = await firstUrl.Task.WaitAsync(TestTimeout);
        var first = sso.BeginLogin(1, ["publicData", scope], openBrowser: false);
        var state = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)["state"];
        var callback = browser.GetAsync($"{options.CallbackUrl}?code=code&state={state}");
        (string Url, Task<EveSsoService.LoginResult> Completion, bool BrowserOpened)? second = null;
        try
        {
            await exchangeEntered.Task.WaitAsync(TestTimeout);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signIn);
            second = sso.BeginLogin(2, ["publicData", scope], openBrowser: false);
        }
        finally
        {
            exchangeReply.SetResult(TokenResponse("cancelled-grant", scopes: ["publicData", scope]));
            try { using var reply = await callback.WaitAsync(TestTimeout); }
            catch (HttpRequestException) { }
            if (second is { } next)
            {
                var nextState = System.Web.HttpUtility.ParseQueryString(new Uri(next.Url).Query)["state"];
                using var decline = await browser.GetAsync($"{options.CallbackUrl}?error=access_denied&state={nextState}").WaitAsync(TestTimeout);
                await next.Completion.WaitAsync(TestTimeout);
            }
        }
        Assert.False((await first.Completion.WaitAsync(TestTimeout)).Success);
        Assert.Equal(alpha.GrantId, store.Load().Single(p => p.CharacterId == 1).GrantId);
    }

    [Theory]
    [InlineData(2L, "publicData", false, "Different pilot selected.")]
    [InlineData(1L, "esi-ui.write_waypoint.v1", false, "EVE permission missing.")]
    [InlineData(1L, "publicData", true, "Pilot login changed.")]
    public async Task AdditionalConsentStaysBoundToTheOriginalPilotGrant(long selected, string scope, bool logout, string error)
    {
        var options = new SsoOptions { ClientId = "client-123", TokenFile = Path.Combine(_dir, "tokens.bin") };
        var store = new TokenStore(options);
        var original = new StoredCharacter(1, "Alpha", "old", ["publicData"], DateTimeOffset.UtcNow);
        store.Upsert(original);
        using var http = new HttpClient(new TokenHandler((_, _) => Task.FromResult(TokenResponse("new", selected))));
        var sso = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance);
        if (logout) sso.Logout(original.CharacterId);

        var ex = await Assert.ThrowsAsync<SsoException>(() => sso.ExchangeCodeAsync("code", "verifier",
            CancellationToken.None, original.CharacterId, [scope], original.GrantId));

        Assert.Equal(error, ex.Message);
        if (logout) Assert.Empty(store.Load());
        else Assert.Equal("old", Assert.Single(store.Load()).RefreshToken);
    }

    [Fact]
    public async Task ConcurrentBackgroundRefreshKeepsEachPilotsGrantAndAccessToken()
    {
        var options = new SsoOptions { ClientId = "client-123", TokenFile = Path.Combine(_dir, "tokens.bin") };
        var store = new TokenStore(options);
        foreach (var id in new[] { 1, 2 })
            store.Upsert(new StoredCharacter(id, $"Pilot {id}", $"refresh-{id}", [], DateTimeOffset.UtcNow));
        var calls = new List<int>();
        using var http = new HttpClient(new TokenHandler(async (request, ct) =>
        {
            var form = await request.Content!.ReadAsStringAsync(ct);
            var id = form.Contains("refresh_token=refresh-1") ? 1 : 2;
            calls.Add(id);
            return TokenResponse($"rotated-{id}", id);
        }));
        var sso = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance);

        var result = await WaitForRefresh(1, 2, 1, 2).WaitAsync(TestTimeout);
        Assert.Equal(new long[] { 1, 2, 1, 2 },
            result.Select(auth => JwtClaims.Parse(auth.AccessToken, "client-123").CharacterId));
        Assert.Equal(new[] { 1, 2 }, calls.Order());
        Assert.Equal(new[] { "rotated-1", "rotated-2" }, store.Load().OrderBy(c => c.CharacterId).Select(c => c.RefreshToken));

        Task<EsiAuth[]> WaitForRefresh(params long[] ids)
            => Task.WhenAll(ids.Select(id => Task.Run(() => sso.GetAuthAsync(id, CancellationToken.None))));
    }

    [Fact]
    public async Task LoginPersistsGrantIdAcrossRestart()
    {
        var options = new SsoOptions { ClientId = "client-123", TokenFile = Path.Combine(_dir, "tokens.bin") };
        using var http = new HttpClient(new TokenHandler(async (request, ct) =>
        {
            var form = await request.Content!.ReadAsStringAsync(ct);
            Assert.Contains("grant_type=authorization_code", form);
            return TokenResponse("login-token");
        }));
        var sso = new EveSsoService(options, new TokenStore(options), http, NullLogger<EveSsoService>.Instance);

        var login = await sso.ExchangeCodeAsync("code", "verifier", CancellationToken.None);

        Assert.NotEqual(Guid.Empty, login.GrantId);
        AssertPersistedGrant(options, login.GrantId, "login-token");
    }

    [Fact]
    public async Task SuccessfulRefreshPersistsTheSameGrantIdAndRotatedTokenAcrossRestart()
    {
        var options = new SsoOptions { ClientId = "client-123", TokenFile = Path.Combine(_dir, "tokens.bin") };
        using var loginHttp = new HttpClient(new TokenHandler((_, _) => Task.FromResult(TokenResponse("login-token"))));
        var login = new EveSsoService(options, new TokenStore(options), loginHttp, NullLogger<EveSsoService>.Instance);
        var grant = await login.ExchangeCodeAsync("code", "verifier", CancellationToken.None);
        using var refreshHttp = new HttpClient(new TokenHandler(async (request, ct) =>
        {
            var form = await request.Content!.ReadAsStringAsync(ct);
            Assert.Contains("grant_type=refresh_token", form);
            Assert.Contains("refresh_token=login-token", form);
            return TokenResponse("rotated-token");
        }));
        var restarted = new EveSsoService(options, new TokenStore(options), refreshHttp, NullLogger<EveSsoService>.Instance);

        await restarted.GetAuthAsync(grant.CharacterId, CancellationToken.None);

        AssertPersistedGrant(options, grant.GrantId, "rotated-token");
    }

    [Fact]
    public async Task CachedAccessFollowsAConsentUpgradeFromAnotherProcess()
    {
        var options = new SsoOptions { ClientId = "client-123", TokenFile = Path.Combine(_dir, "tokens.bin") };
        var store = new TokenStore(options);
        var original = new StoredCharacter(1, "Pilot", "original", ["publicData"], DateTimeOffset.UtcNow);
        store.Upsert(original);
        var scopes = new[] { "publicData", "esi-wallet.read_character_wallet.v1" };
        using var mcpHttp = new HttpClient(new TokenHandler(async (request, ct) =>
        {
            Assert.Contains("refresh_token=upgraded", await request.Content!.ReadAsStringAsync(ct));
            return TokenResponse("upgraded-rotated", scopes: scopes);
        }));
        var mcp = new EveSsoService(options, store, mcpHttp, NullLogger<EveSsoService>.Instance);
        mcp.SeedAccessToken(1, "old-access", TimeSpan.FromMinutes(20));
        Assert.Equal("old-access", (await mcp.GetAuthAsync(1, default)).AccessToken);

        using var trayHttp = new HttpClient(new TokenHandler((_, _) => Task.FromResult(TokenResponse("upgraded", scopes: scopes))));
        var desktop = new EveSsoService(options, new TokenStore(options), trayHttp, NullLogger<EveSsoService>.Instance);
        var upgraded = await desktop.ExchangeCodeAsync("code", "verifier", default, 1, scopes, original.GrantId);

        var access = await mcp.GetAuthAsync(1, default);
        Assert.Equal(scopes, JwtClaims.Parse(access.AccessToken, "client-123").Scopes);
        Assert.Equal(upgraded.GrantId, Assert.Single(store.Load()).GrantId);
        Assert.Equal(access.AccessToken, (await mcp.GetAuthAsync(1, default)).AccessToken);
    }

    [Fact]
    public void FleetWriteConsentIncludesTheFleetLookupScope()
    {
        var options = new SsoOptions { Scopes = $"publicData {SsoOptions.FleetWriteScope}" };
        Assert.Equal(["publicData", SsoOptions.FleetWriteScope, SsoOptions.FleetReadScope], options.RequestedScopes);
    }

    [Fact]
    public async Task RunningMcpRefreshesAccessAfterDesktopReplacesTheGrant()
    {
        const string scope = "esi-ui.write_waypoint.v1";
        var options = new SsoOptions { ClientId = "client-123", TokenFile = Path.Combine(_dir, "tokens.bin") };
        var store = new TokenStore(options);
        var original = new StoredCharacter(1, "Pilot", "original", ["publicData"], DateTimeOffset.UtcNow);
        store.Upsert(original);
        using var desktopHttp = new HttpClient(new TokenHandler((_, _) => Task.FromResult(TokenResponse("desktop", scopes: [scope]))));
        var desktop = new EveSsoService(options, new TokenStore(options), desktopHttp, NullLogger<EveSsoService>.Instance);
        var refreshes = new List<string>();
        using var mcpHttp = new HttpClient(new TokenHandler(async (request, ct) =>
        {
            var form = await request.Content!.ReadAsStringAsync(ct);
            refreshes.Add(form);
            return form.Contains("refresh_token=desktop", StringComparison.Ordinal) ? TokenResponse("mcp-new", scopes: [scope])
                : TokenResponse("mcp-old");
        }));
        var mcp = new EveSsoService(options, store, mcpHttp, NullLogger<EveSsoService>.Instance);

        var before = await mcp.GetAuthAsync(1, default);
        var granted = await desktop.ExchangeCodeAsync("code", "verifier", default, 1, [scope], original.GrantId);
        Assert.NotEqual(original.GrantId, granted.GrantId);
        Assert.Contains(scope, Assert.Single(mcp.Characters).Scopes);

        var after = await mcp.GetAuthAsync(1, default);
        Assert.NotEqual(before.AccessToken, after.AccessToken);
        Assert.Contains(scope, JwtClaims.Parse(after.AccessToken, options.ClientId!).Scopes);
        Assert.Equal(after, await mcp.GetAuthAsync(1, default));
        Assert.Collection(refreshes, first => Assert.Contains("refresh_token=original", first),
            second => Assert.Contains("refresh_token=desktop", second));
    }

    private static void AssertPersistedGrant(SsoOptions options, Guid grantId, string refreshToken)
    {
        var store = new TokenStore(options);
        var persisted = File.ReadAllBytes(store.FilePath);
#if WINDOWS
        var entropy = Encoding.UTF8.GetBytes("eve-mcp-server/tokens/v1");
        persisted = ProtectedData.Unprotect(persisted, entropy, DataProtectionScope.CurrentUser);
#endif
        using var document = JsonDocument.Parse(persisted);
        var row = Assert.Single(document.RootElement.EnumerateArray());
        Assert.Equal(grantId, row.GetProperty("GrantId").GetGuid());

        var snapshot = store.Read();
        Assert.Null(snapshot.Recovery);
        var character = Assert.Single(snapshot.Characters);
        Assert.Equal(1, character.CharacterId);
        Assert.Equal(grantId, character.GrantId);
        Assert.Equal(refreshToken, character.RefreshToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshCannotRestoreARevokedOrReplacedGrant(bool signInAgain)
    {
        var options = new SsoOptions { ClientId = "client-123", TokenFile = Path.Combine(_dir, "tokens.bin") };
        var first = new TokenStore(options);
        var second = new TokenStore(options);
        var original = new StoredCharacter(1, "Pilot", "original", ["publicData"], DateTimeOffset.UtcNow);
        first.Upsert(original);

        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCount = 0;
        var next = new TokenHandler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref requestCount) != 1)
                throw new HttpRequestException("Next refresh reached the endpoint.");
            waiting.SetResult();
            return await response.Task.WaitAsync(ct);
        });
        using var http = new HttpClient(next) { Timeout = Timeout.InfiniteTimeSpan };
        var sso = new EveSsoService(options, first, http, NullLogger<EveSsoService>.Instance);
        using var stop = new CancellationTokenSource();
        var pending = sso.GetAuthAsync(1, stop.Token);
        try
        {
            await waiting.Task.WaitAsync(TestTimeout);
            var replacement = original with { GrantId = Guid.NewGuid() };
            if (signInAgain) second.Upsert(replacement);
            else Assert.True(second.Remove(1));
            response.SetResult(TokenResponse("late-rotation"));

            var error = await Assert.ThrowsAsync<SsoException>(() => pending.WaitAsync(TestTimeout));
            Assert.Contains("changed during refresh", error.Message);
            if (signInAgain)
            {
                var current = Assert.Single(first.Load());
                Assert.Equal(replacement.GrantId, current.GrantId);
                Assert.Equal(replacement.RefreshToken, current.RefreshToken);
                await Assert.ThrowsAsync<HttpRequestException>(() => sso.GetAuthAsync(1, stop.Token).WaitAsync(TestTimeout));
            }
            else
            {
                Assert.Empty(first.Load());
                await Assert.ThrowsAsync<SsoException>(() => sso.GetAuthAsync(1, stop.Token).WaitAsync(TestTimeout));
                Assert.Equal(1, requestCount);
            }
        }
        finally { await stop.CancelAsync(); }
    }

#if WINDOWS
    [Theory]
    [Trait("Platform", "Windows")]
    [InlineData(false, "Windows could not decrypt")]
    [InlineData(true, "login file is invalid")]
    public async Task FreshSignInPreservesUnreadableTokenFile(bool decryptable, string recovery)
    {
        var malformed = Encoding.UTF8.GetBytes("{not a token store}");
        var raw = decryptable
            ? ProtectedData.Protect(malformed, Encoding.UTF8.GetBytes("eve-mcp-server/tokens/v1"), DataProtectionScope.CurrentUser)
            : malformed;
        await AssertSignInPreservesUnreadableTokenFile(raw, recovery);
    }
#else
    [Fact]
    public Task FreshSignInPreservesMalformedTokenFile()
        => AssertSignInPreservesUnreadableTokenFile("{not a token store}"u8.ToArray(), "login file is invalid");
#endif

    private async Task AssertSignInPreservesUnreadableTokenFile(byte[] raw, string recovery)
    {
        DataPathOptions.CreatePrivateDirectory(_dir);
        var tokenFile = Path.Combine(_dir, "custom-tokens");
        var options = new SsoOptions { ClientId = "client-123", TokenFile = tokenFile };
        var store = new TokenStore(options);
        File.WriteAllBytes(store.FilePath, raw);

        using var http = new HttpClient(new TokenHandler((_, _) => Task.FromResult(TokenResponse("fresh"))));
        var sso = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance);
        Assert.Empty(sso.Characters);
        using var status = JsonDocument.Parse(await AuthTools.Status(sso));
        Assert.Contains(recovery, status.RootElement.GetProperty("token_store_recovery").GetString());
        Assert.Equal(raw, File.ReadAllBytes(store.FilePath));

        var fresh = await sso.ExchangeCodeAsync("code", "verifier", CancellationToken.None);

        var backup = Assert.Single(Directory.GetFiles(_dir, "custom-tokens.unreadable-*"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(DataPathOptions.PrivateFileMode, File.GetUnixFileMode(backup));
            Assert.Equal(DataPathOptions.PrivateFileMode, File.GetUnixFileMode(tokenFile));
        }
        Assert.Equal(raw, File.ReadAllBytes(backup));
        var restarted = new TokenStore(options);
        Assert.Null(restarted.Read().Recovery);
        Assert.Equal(fresh.GrantId, Assert.Single(restarted.Load()).GrantId);
        Assert.Equal("fresh", Assert.Single(sso.Characters).RefreshToken);
    }

    [Fact]
    public async Task TokenCooldownBlocksQueuedRefreshAndLoginUntilDeadline()
    {
        var options = new SsoOptions { ClientId = "client-123", TokenFile = Path.Combine(_dir, "tokens.bin") };
        var store = new TokenStore(options);
        store.Upsert(new StoredCharacter(1, "Pilot", "original", ["publicData"], DateTimeOffset.UtcNow));
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var http = new HttpClient(new TokenHandler((_, ct) =>
        {
            if (Interlocked.Increment(ref calls) != 1)
                return Task.FromResult(TokenResponse("fresh"));
            sent.SetResult();
            return firstResponse.Task.WaitAsync(ct);
        })) { Timeout = Timeout.InfiniteTimeSpan };
        var time = new TestClock(new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero));
        var sso = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance, time);
        using var stop = new CancellationTokenSource();

        var first = sso.GetAuthAsync(1, stop.Token);
        try
        {
            await sent.Task.WaitAsync(TestTimeout);
            var refresh = sso.GetAuthAsync(1, stop.Token);
            var login = sso.ExchangeCodeAsync("code", "verifier", stop.Token);
            firstResponse.SetResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120)) }
            });

            var result = await Assert.ThrowsAsync<SsoException>(() => first.WaitAsync(TestTimeout));
            Assert.Contains("10:02:00Z", result.Message);
            await Assert.ThrowsAsync<SsoException>(() => refresh.WaitAsync(TestTimeout));
            await Assert.ThrowsAsync<SsoException>(() => login.WaitAsync(TestTimeout));
            time.Now = time.Now.AddSeconds(119);
            await Assert.ThrowsAsync<SsoException>(() => sso.GetAuthAsync(1, stop.Token).WaitAsync(TestTimeout));
            Assert.Equal(1, calls);
            time.Now = time.Now.AddSeconds(1);
            var fresh = await sso.ExchangeCodeAsync("new-code", "verifier", stop.Token).WaitAsync(TestTimeout);
            Assert.Equal("fresh", fresh.RefreshToken);
            Assert.Equal(2, calls);
        }
        finally { await stop.CancelAsync(); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("publicData esi-skills.read_skills.v1")]
    [InlineData("publicData esi-ui.write_waypoint.v1")]
    public async Task LoginGuidanceListsConfiguredPermissions(string? scopes)
    {
        var options = new SsoOptions { ClientId = "client-123", Scopes = scopes, TokenFile = Path.Combine(_dir, "tokens.bin") };
        using var http = new HttpClient();
        var sso = new EveSsoService(options, new TokenStore(options), http, NullLogger<EveSsoService>.Instance);
        var completion = Task.FromResult(new EveSsoService.LoginResult(true, "Signed in.", null));
        using var result = JsonDocument.Parse(await AuthTools.Login(sso, () => ("url", completion, true), CancellationToken.None));
        var expected = scopes is null ? SsoOptions.DefaultReadScopes.ToArray() : scopes.Split(' ');
        Assert.Equal(expected, result.RootElement.GetProperty("requested_scopes").Deserialize<string[]>());
        var writes = expected.Intersect(SsoOptions.ActionScopes).ToArray();
        Assert.Equal(writes, result.RootElement.GetProperty("write_scopes").Deserialize<string[]>());
    }

    [Theory]
    [InlineData("board")]
    [InlineData("assistant")]
    [InlineData("waypoint")]
    public async Task SignInRequestsOnlyTheScopesNeededForItsEntryPoint(string entryPoint)
    {
        const string waypoint = "esi-ui.write_waypoint.v1";
        const string openWindow = "esi-ui.open_window.v1";
        string[] expected = entryPoint switch
        {
            "board" => [.. SsoOptions.DefaultReadScopes, waypoint, openWindow],
            "waypoint" => [.. SsoOptions.DefaultReadScopes, waypoint],
            _ => [.. SsoOptions.DefaultReadScopes]
        };
        using var available = new TcpListener(IPAddress.Loopback, 0);
        available.Start();
        var port = ((IPEndPoint)available.LocalEndpoint).Port;
        available.Stop();
        var options = new SsoOptions
        {
            ClientId = "client-123", CallbackPort = port, TokenFile = Path.Combine(_dir, "tokens.bin"),
            Scopes = entryPoint == "board" ? "publicData" : null
        };
        var store = new TokenStore(options);
        var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ssoHttp = new HttpClient(new TokenHandler((_, _) => Task.FromResult(TokenResponse("fresh", scopes: expected))));
        var sso = new EveSsoService(options, store, ssoHttp, NullLogger<EveSsoService>.Instance, null, url => opened.TrySetResult(url));
        var now = DateTime.UtcNow;
        using var replay = new ReplayEngine(now, new() { Enabled = false }, configure: b =>
        {
            b.Services.AddSingleton(store);
            b.Services.AddSingleton(sso);
        });
        var data = new BoardData(replay.Services, null);
        using var stop = new CancellationTokenSource(TestTimeout);
        var assistant = entryPoint == "assistant" ? AuthTools.Login(sso, stop.Token) : null;
        Task? board = null;
        if (entryPoint == "board")
            board = BoardSignIn.ConnectAsync(data, null, _ => { }, stop.Token);
        else if (entryPoint == "waypoint")
        {
            store.Upsert(new StoredCharacter(1, "Pilot", "previous", SsoOptions.DefaultReadScopes.ToList(), now));
            await data.Roster.RefreshAsync().WaitAsync(stop.Token);
            board = new RouteActions(data, () => null).Grant(Assert.Single(data.Pilots), _ => { }, stop.Token);
        }

        var signIn = board ?? assistant!;
        Assert.Same(opened.Task, await Task.WhenAny(opened.Task, signIn).WaitAsync(stop.Token));
        var url = new Uri(await opened.Task);
        var query = System.Web.HttpUtility.ParseQueryString(url.Query);
        using var callbackHttp = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var response = await callbackHttp.GetAsync($"{options.CallbackUrl}?code=code&state={query["state"]}", stop.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await signIn.WaitAsync(stop.Token);

        Assert.Equal(expected, query["scope"]!.Split(' '));
        Assert.Equal(expected, Assert.Single(store.Load()).Scopes);
        if (board is Task<bool> granted) Assert.True(await granted);
        if (assistant is not null)
        {
            using var result = JsonDocument.Parse(await assistant);
            Assert.Equal("logged_in", result.RootElement.GetProperty("status").GetString());
            Assert.Equal(expected, result.RootElement.GetProperty("requested_scopes").Deserialize<string[]>());
            Assert.Empty(result.RootElement.GetProperty("write_scopes").EnumerateArray());
        }
    }

    [Fact]
    public async Task AuthStatusListsExactGrantedScopes()
    {
        var options = new SsoOptions { ClientId = "client-123", Scopes = "publicData missing", TokenFile = Path.Combine(_dir, "tokens.bin") };
        var store = new TokenStore(options);
        string[] scopes = ["publicData", "esi-skills.read_skills.v1"];
        store.Upsert(new StoredCharacter(1, "Pilot", "token", scopes.ToList(), DateTimeOffset.UtcNow));
        using var http = new HttpClient();
        var sso = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance);
        using var result = JsonDocument.Parse(await AuthTools.Status(sso));
        var character = result.RootElement.GetProperty("characters")[0];
        Assert.Equal(scopes, character.GetProperty("scopes_granted").Deserialize<string[]>());
        Assert.Equal(new[] { "missing" }, character.GetProperty("scopes_missing").Deserialize<string[]>());
    }

    [Fact]
    public async Task LogoutAcknowledgesAndRemovesTheSelectedPilot()
    {
        var options = new SsoOptions { ClientId = "client-123", TokenFile = Path.Combine(_dir, "tokens.bin") };
        var store = new TokenStore(options);
        store.Upsert(new StoredCharacter(1, "Pilot One", "token", [], DateTimeOffset.UtcNow));
        store.Upsert(new StoredCharacter(2, "Pilot Two", "token", [], DateTimeOffset.UtcNow));
        using var http = new HttpClient();
        var sso = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance);

        using var logout = JsonDocument.Parse(await AuthTools.Logout(sso, "Pilot One"));
        Assert.Equal(1, logout.RootElement.GetProperty("character_id").GetInt64());
        Assert.Equal(2, Assert.Single(store.Load()).CharacterId);
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static HttpResponseMessage TokenResponse(string refreshToken, long characterId = 1, string[]? scopes = null) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            access_token = Jwt(new { iss = "login.eveonline.com", aud = "client-123", sub = $"CHARACTER:EVE:{characterId}", name = "Pilot", scp = scopes ?? ["publicData"] }),
            refresh_token = refreshToken,
            expires_in = 1200
        }))
    };

    private sealed class TokenHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    [Fact]
    public async Task EsiClient_SendsBearerAndCachesPerCharacter()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new { name = "A" }, expiresIn: TimeSpan.FromMinutes(5));
        handler.QueueJsonResponse(new { name = "B" }, expiresIn: TimeSpan.FromMinutes(5));

        var a = await client.GetAsync<JsonElement>("/corporations/1/wallets/", new EsiAuth(1, "token-a"));
        var b = await client.GetAsync<JsonElement>("/corporations/1/wallets/", new EsiAuth(2, "token-b"));
        var aAgain = await client.GetAsync<JsonElement>("/corporations/1/wallets/", new EsiAuth(1, "token-a"));

        Assert.Equal("Bearer", handler.Requests[0].Headers.Authorization!.Scheme);
        Assert.Equal("token-a", handler.Requests[0].Headers.Authorization!.Parameter);
        Assert.Equal(2, handler.Requests.Count); // second call for char 1 came from cache
        Assert.Equal("A", a.GetProperty("name").GetString());
        Assert.Equal("B", b.GetProperty("name").GetString());
        Assert.Equal("A", aAgain.GetProperty("name").GetString());
    }

    [Fact]
    public void Eft_FormatsSlotsChargesAndBays()
    {
        var types = new Dictionary<long, CharacterDataService.TypeMeta>
        {
            [587] = new(587, "Rifter", 25, "Frigate", 6, null),
            [484] = new(484, "125mm Gatling AutoCannon I", 55, "Projectile Weapon", 7, null),
            [178] = new(178, "EMP S", 83, "Projectile Ammo", 8, null),
            [5973] = new(5973, "5MN Microwarpdrive I", 46, "Propulsion Module", 7, null),
            [2046] = new(2046, "Damage Control I", 60, "Damage Control", 7, null),
            [2454] = new(2454, "Hobgoblin I", 100, "Combat Drone", 18, null),
        };
        var items = new[]
        {
            new Eft.FitItem(484, "HiSlot1", 1),
            new Eft.FitItem(178, "HiSlot1", 100),
            new Eft.FitItem(484, "HiSlot0", 1),
            new Eft.FitItem(5973, "MedSlot0", 1),
            new Eft.FitItem(2046, "LoSlot0", 1),
            new Eft.FitItem(2454, "DroneBay", 2),
            new Eft.FitItem(178, "Cargo", 500),
        };

        var eft = Eft.Format("Rifter", "PvE", items, types);

        Assert.StartsWith("[Rifter, PvE]\nDamage Control I\n\n5MN Microwarpdrive I\n\n125mm Gatling AutoCannon I\n125mm Gatling AutoCannon I, EMP S\n", eft);
        Assert.Contains("Hobgoblin I x2", eft);
        Assert.Contains("EMP S x500", eft);
    }

    [Fact]
    public void DefaultLoginRequestsReadScopes()
        => Assert.Equal(SsoOptions.DefaultReadScopes, new SsoOptions().RequestedScopes);

    [Fact]
    public async Task IncrementalEveConsentStoresActionScopes()
    {
        var options = new SsoOptions { ClientId = "client-123", TokenFile = Path.Combine(_dir, "tokens.bin") };
        var store = new TokenStore(options);
        var original = new StoredCharacter(1, "Demo Pilot", "token", ["publicData"], DateTimeOffset.UtcNow);
        store.Upsert(original);
        var scopes = SsoOptions.WithScopeDependencies(original.Scopes.Concat(SsoOptions.ActionScopes));
        using var http = new HttpClient(new TokenHandler((_, _) => Task.FromResult(TokenResponse("upgraded", scopes: scopes))));
        var sso = new EveSsoService(options, store, http, NullLogger<EveSsoService>.Instance);

        await sso.ExchangeCodeAsync("code", "verifier", default, original.CharacterId, scopes, original.GrantId);

        Assert.Equal(scopes, Assert.Single(sso.Characters).Scopes);
    }

    [Fact]
    public void ReadScopes_ContainNoWriteScopes()
    {
        string[] forbidden = ["send_mail", "organize_mail", "respond_calendar", "write_fleet", "write_contacts", "write_fittings", "open_window", "write_waypoint"];

        Assert.DoesNotContain(SsoOptions.DefaultReadScopes, s => forbidden.Any(f => s.Contains(f)));
    }
}
