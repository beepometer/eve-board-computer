using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Esi;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Auth;

/// <summary>EVE SSO settings, bound from the "EveSso" section (EveSso__ClientId, ...).</summary>
public sealed class SsoOptions
{
    /// <summary>Client ID of the application registered at developers.eveonline.com. Not a secret.</summary>
    public string? ClientId { get; set; }

    /// <summary>Must match the application's callback URL: http://localhost:{port}/callback.</summary>
    public int CallbackPort { get; set; } = 8642;

    /// <summary>Space-separated scopes for assistant sign-in. Defaults to the read scope set.</summary>
    public string? Scopes { get; set; }

    /// <summary>Refresh token file. Default: <see cref="DataPaths.Tokens"/>.</summary>
    public string? TokenFile { get; set; }

    public string CallbackUrl => $"http://localhost:{CallbackPort}/callback";

    internal const string FleetReadScope = "esi-fleets.read_fleet.v1";
    internal const string FleetWriteScope = "esi-fleets.write_fleet.v1";

    internal static string[] WithScopeDependencies(IEnumerable<string> scopes)
    {
        var requested = scopes.Distinct(StringComparer.Ordinal).ToList();
        if (requested.Contains(FleetWriteScope) && !requested.Contains(FleetReadScope))
            requested.Add(FleetReadScope);
        return requested.ToArray();
    }

    internal IReadOnlyList<string> RequestedScopes => string.IsNullOrWhiteSpace(Scopes)
        ? DefaultReadScopes
        : WithScopeDependencies(Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries));

    public static IReadOnlyList<string> DefaultScopes { get; } =
    [
        "publicData", "esi-location.read_location.v1", "esi-location.read_ship_type.v1", "esi-location.read_online.v1",
    ];

    /// <summary>In-game actions CCP exposes through ESI (no client automation involved).</summary>
    public static IReadOnlyList<string> ActionScopes { get; } =
    [
        "esi-ui.write_waypoint.v1", "esi-ui.open_window.v1",
        "esi-fittings.write_fittings.v1",
        "esi-mail.send_mail.v1", "esi-mail.organize_mail.v1",
        "esi-characters.write_contacts.v1",
        FleetWriteScope,
        "esi-calendar.respond_calendar_events.v1",
    ];

    public static readonly IReadOnlyList<string> DefaultReadScopes =
    [
        .. DefaultScopes,
        "esi-calendar.read_calendar_events.v1",
        "esi-mail.read_mail.v1",
        "esi-skills.read_skills.v1", "esi-skills.read_skillqueue.v1",
        "esi-wallet.read_character_wallet.v1", "esi-wallet.read_corporation_wallet.v1", "esi-wallet.read_corporation_wallets.v1",
        "esi-search.search_structures.v1",
        "esi-clones.read_clones.v1", "esi-clones.read_implants.v1",
        "esi-characters.read_contacts.v1", "esi-characters.read_loyalty.v1", "esi-characters.read_chat_channels.v1",
        "esi-characters.read_medals.v1", "esi-characters.read_standings.v1", "esi-characters.read_agents_research.v1",
        "esi-characters.read_blueprints.v1", "esi-characters.read_corporation_roles.v1", "esi-characters.read_fatigue.v1",
        "esi-characters.read_notifications.v1", "esi-characters.read_titles.v1", "esi-characters.read_fw_stats.v1",
        "esi-characters.read_freelance_jobs.v1",
        "esi-universe.read_structures.v1",
        "esi-killmails.read_killmails.v1", "esi-killmails.read_corporation_killmails.v1",
        "esi-corporations.read_corporation_membership.v1", "esi-corporations.read_structures.v1",
        "esi-corporations.track_members.v1", "esi-corporations.read_divisions.v1", "esi-corporations.read_contacts.v1",
        "esi-corporations.read_titles.v1", "esi-corporations.read_blueprints.v1", "esi-corporations.read_standings.v1",
        "esi-corporations.read_starbases.v1", "esi-corporations.read_container_logs.v1", "esi-corporations.read_facilities.v1",
        "esi-corporations.read_medals.v1", "esi-corporations.read_fw_stats.v1", "esi-corporations.read_projects.v1",
        "esi-corporations.read_freelance_jobs.v1",
        "esi-assets.read_assets.v1", "esi-assets.read_corporation_assets.v1",
        "esi-planets.manage_planets.v1", "esi-planets.read_customs_offices.v1",
        FleetReadScope,
        "esi-fittings.read_fittings.v1",
        "esi-markets.structure_markets.v1", "esi-markets.read_character_orders.v1", "esi-markets.read_corporation_orders.v1",
        "esi-industry.read_character_jobs.v1", "esi-industry.read_corporation_jobs.v1",
        "esi-industry.read_character_mining.v1", "esi-industry.read_corporation_mining.v1",
        "esi-contracts.read_character_contracts.v1", "esi-contracts.read_corporation_contracts.v1",
        "esi-alliances.read_contacts.v1",
        "esi-structures.read_corporation.v1", "esi-structures.read_character.v1",
        "esi-activities.read_character.v1", "esi-access.read_lists.v1",
        "esi.activity.char:read", "esi.cosmetic.char:read",
    ];
}

/// <summary>
/// EVE SSO (OAuth2 authorization code + PKCE, no client secret). Logs a
/// character in through the browser, keeps refresh tokens encrypted on disk,
/// and hands out short-lived access tokens, refreshing them as needed.
/// </summary>
public sealed class EveSsoService
{
    private const string AuthorizeUrl = "https://login.eveonline.com/v2/oauth/authorize";
    private const string TokenUrl = "https://login.eveonline.com/v2/oauth/token";

    private readonly SsoOptions _options;
    private readonly TokenStore _store;
    private readonly HttpClient _http;
    private readonly ILogger<EveSsoService> _logger;
    private readonly TimeProvider _time;
    private readonly Func<string, bool> _openBrowser;

    private sealed record Access(EsiAuth Auth, DateTimeOffset Expires, CancellationTokenSource Retirement);
    private readonly Dictionary<long, Access> _accessTokens = new();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _tokenRequests = new(1, 1);
    private DateTimeOffset _tokenRetryAt;
    private readonly object _loginLock = new();
    private PendingLogin? _pending;

    public EveSsoService(SsoOptions options, TokenStore store, HttpClient http, ILogger<EveSsoService> logger, TimeProvider? time = null)
        : this(options, store, http, logger, time, null) { }

    internal EveSsoService(SsoOptions options, TokenStore store, HttpClient http, ILogger<EveSsoService> logger,
        TimeProvider? time, Func<string, bool>? openBrowser)
    {
        _options = options;
        _store = store;
        _http = http;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _openBrowser = openBrowser ?? TryOpenBrowser;
    }

    public bool Configured => !string.IsNullOrWhiteSpace(_options.ClientId);

    public SsoOptions Options => _options;

    public IReadOnlyList<StoredCharacter> Characters => ReadLogins().Characters;

    internal TokenStore.Snapshot ReadLogins() => _store.Read();

    // ---- login ----

    public sealed record LoginResult(bool Success, string Message, StoredCharacter? Character);

    private sealed record PendingLogin(string Url, long? CharacterId, Guid? GrantId, string[] Scopes,
        HttpListener Listener, Task<LoginResult> Completion, CancellationToken Stop)
    {
        public bool Exchanging { get; set; }
    }

    /// <summary>
    /// Start (or rejoin) a login: listens on the callback port, opens the
    /// browser, and returns the URL plus a task that completes when the
    /// browser comes back (or after 5 minutes).
    /// </summary>
    public (string Url, Task<LoginResult> Completion, bool BrowserOpened) BeginLogin()
        => BeginLogin(null, _options.RequestedScopes);

    internal (string Url, Task<LoginResult> Completion, bool BrowserOpened) BeginLogin(long? characterId, IEnumerable<string> scopes,
        bool openBrowser = true, Guid? expectedGrant = null, CancellationToken stop = default)
    {
        if (!Configured)
            throw new InvalidOperationException("Set EveSso__ClientId, then sign in again.");

        var requested = SsoOptions.WithScopeDependencies(scopes);
        lock (_loginLock)
        {
            stop.ThrowIfCancellationRequested();
            if (_pending is { Stop.IsCancellationRequested: true } cancelled)
            {
                cancelled.Listener.Close();
                _pending = null;
            }
            var pending = _pending is { Completion.IsCompleted: false } ? _pending : null;
            Guid? grant = characterId is { } id
                ? Characters.FirstOrDefault(c => c.CharacterId == id)?.GrantId ?? throw new InvalidOperationException("Pilot signed out.")
                : null;
            if (expectedGrant is { } expected && grant != expected)
                throw new InvalidOperationException("Pilot login changed.");
            if (pending is { } p)
            {
                if (p.CharacterId != characterId || p.GrantId != grant)
                    throw new InvalidOperationException("EVE sign-in pending.");
                if (p.Scopes.SequenceEqual(requested)) return (p.Url, p.Completion, false);
                if (p.Exchanging) throw new InvalidOperationException("EVE sign-in pending.");
                p.Listener.Close();
                _pending = null;
            }

            var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var state = Base64Url(RandomNumberGenerator.GetBytes(16));
            var url = AuthorizeUrl
                      + "?response_type=code"
                      + "&redirect_uri=" + Uri.EscapeDataString(_options.CallbackUrl)
                      + "&client_id=" + Uri.EscapeDataString(_options.ClientId!)
                      + "&scope=" + Uri.EscapeDataString(string.Join(' ', requested))
                      + "&code_challenge=" + challenge
                      + "&code_challenge_method=S256"
                      + "&state=" + state;

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{_options.CallbackPort}/");
            try
            {
                listener.Start();
            }
            catch (HttpListenerException ex)
            {
                listener.Close();
                throw new InvalidOperationException($"Cannot use sign-in port {_options.CallbackPort}. Free the port and try again.", ex);
            }

            var completion = RunCallbackAsync(listener, state, verifier, characterId, requested, grant, stop);
            _pending = new PendingLogin(url, characterId, grant, requested, listener, completion, stop);

            stop.ThrowIfCancellationRequested();
            var opened = openBrowser && _openBrowser(url);
            return (url, completion, opened);
        }
    }

    private async Task<LoginResult> RunCallbackAsync(HttpListener listener, string state, string verifier, long? characterId, string[] requested, Guid? grant, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        using var closeListener = timeout.Token.Register(() => { try { listener.Stop(); } catch { /* already stopped */ } });
        try
        {
            while (true)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync();
                }
                catch (Exception) when (timeout.IsCancellationRequested)
                {
                    return Interrupted();
                }

                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException && !listener.IsListening)
                {
                    return new LoginResult(false, "Sign-in replaced. Use the latest link.", null);
                }

                if (ctx.Request.Url?.AbsolutePath.TrimEnd('/') != "/callback")
                {
                    await Respond(ctx, 404, "Not found.");
                    continue;
                }

                var query = System.Web.HttpUtility.ParseQueryString(ctx.Request.Url.Query);
                if (query["state"] != state)
                {
                    await Respond(ctx, 400, "Sign-in link expired. Start again.");
                    continue;
                }
                if (query["error"] is { } error)
                {
                    var message = error == "access_denied"
                        ? "Consent declined. Sign in again to grant access."
                        : "EVE rejected sign-in. Start again.";
                    await Respond(ctx, 400, message);
                    return new LoginResult(false, message, null);
                }
                var code = query["code"];
                if (string.IsNullOrEmpty(code))
                {
                    await Respond(ctx, 400, "No sign-in code. Start again.");
                    continue;
                }

                lock (_loginLock)
                {
                    if (_pending is not { } pending || pending.Listener != listener)
                        return new LoginResult(false, "Sign-in replaced. Use the latest link.", null);
                    pending.Exchanging = true;
                }

                StoredCharacter character;
                try
                {
                    character = await ExchangeCodeAsync(code, verifier, timeout.Token, characterId, requested, grant);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    return Interrupted();
                }
                catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or SsoException
                    or JsonException or IOException or UnauthorizedAccessException or CryptographicException or FormatException)
                {
                    _logger.LogWarning(ex, "EVE sign-in failed");
                    var message = ex switch
                    {
                        SsoException or LoginSecretUnavailableException => ex.Message,
                        IOException or UnauthorizedAccessException or CryptographicException => "Could not save the EVE login. Check the token file and try again.",
                        OperationCanceledException => "EVE sign-in timed out. Try again.",
                        _ => "EVE sign-in failed. Try again."
                    };
                    await Respond(ctx, 500, WebUtility.HtmlEncode(message));
                    return new LoginResult(false, message, null);
                }

                await Respond(ctx, 200, $"Signed in as {WebUtility.HtmlEncode(character.Name)}. Close this tab.");
                return new LoginResult(true, $"Signed in as {character.Name}.", character);
            }
        }
        catch (Exception ex) when (stop.IsCancellationRequested && ex is HttpListenerException or ObjectDisposedException or IOException)
        {
            return Interrupted();
        }
        finally
        {
            try { listener.Stop(); listener.Close(); } catch { /* ignore */ }
        }

        LoginResult Interrupted() => new(false, stop.IsCancellationRequested
            ? "Sign-in cancelled." : "Sign-in timed out. Start again.", null);
    }

    private static async Task Respond(HttpListenerContext ctx, int status, string message)
    {
        var html = $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>EVE login</title></head>" +
                   $"<body style=\"font-family:sans-serif;background:#111;color:#ddd;padding:3em\"><h2>{message}</h2></body></html>";
        var bytes = Encoding.UTF8.GetBytes(html);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    private bool TryOpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open the browser");
            return false;
        }
    }

    // ---- tokens ----

    /// <summary>Access token for a stored character, refreshed when it is about to expire.</summary>
    public Task<EsiAuth> GetAuthAsync(long characterId, CancellationToken ct)
        => GetAuthAsync(characterId, ct, expectedGrant: null);

    internal async Task<EsiAuth> GetAuthAsync(long characterId, CancellationToken ct, Guid? expectedGrant)
    {
        var stored = CurrentGrant(characterId, expectedGrant);
        if (CachedAuth(stored) is { } auth) return auth;

        await _refreshLock.WaitAsync(ct);
        try
        {
            stored = CurrentGrant(characterId, expectedGrant);
            if (CachedAuth(stored) is { } cached) return cached;
            for (var attempt = 0; ; attempt++)
            {
                TokenResponse tokens;
                try
                {
                    tokens = await RequestTokenAsync(new Dictionary<string, string>
                    {
                        ["grant_type"] = "refresh_token",
                        ["refresh_token"] = stored.RefreshToken,
                        ["client_id"] = _options.ClientId ?? throw new SsoException("EveSso__ClientId is not set.")
                    }, ct);
                }
                catch (SsoException ex) when (ex.InvalidGrant)
                {
                    // Another process may be rotating this grant. Retry once if it has saved a new token.
                    if (attempt == 0)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), ct);
                        var now = _store.Load().FirstOrDefault(c => c.CharacterId == characterId);
                        if (now is not null && now.GrantId == stored.GrantId && now.RefreshToken != stored.RefreshToken)
                        {
                            stored = now;
                            continue;
                        }
                    }
                    _store.Remove(characterId, () => ClearAccess(characterId), stored);
                    throw new SsoException($"The login for {stored.Name} changed or expired. Check eve_auth_status.");
                }

                var claims = JwtClaims.Parse(tokens.AccessToken, _options.ClientId!);
                if (claims.CharacterId != characterId)
                    throw new SsoException("The refreshed token belongs to a different character. Sign in again.");
                var refreshed = stored with { Name = claims.Name, RefreshToken = tokens.RefreshToken, Scopes = claims.Scopes };
                EsiAuth? refreshedAuth = null;
                if (!_store.TrySaveRefresh(stored, refreshed, () =>
                    refreshedAuth = CacheAccess(refreshed, tokens.AccessToken, TimeSpan.FromSeconds(tokens.ExpiresIn))))
                    throw new SsoException($"The login for {stored.Name} changed during refresh. Check eve_auth_status.");
                return refreshedAuth!;
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private StoredCharacter CurrentGrant(long characterId, Guid? expectedGrant = null)
    {
        // Reconcile the in-memory partition with the shared token file under its mutex,
        // so this cannot race a login or refresh completing in this process.
        return _store.WithSnapshot(snapshot =>
        {
            var grant = snapshot.Characters.FirstOrDefault(c => c.CharacterId == characterId);
            lock (_accessTokens)
                if (_accessTokens.TryGetValue(characterId, out var cached)
                    && (grant is null || !Matches(cached.Auth, grant)))
                    ClearAccess(characterId);
            if (snapshot.SecretUnavailable) throw new SsoException(snapshot.Recovery!);
            if (expectedGrant is { } expected && grant?.GrantId != expected)
                throw new NotLoggedInException("Pilot login changed.");
            return grant ?? throw new SsoException(snapshot.Recovery ?? "This character is not logged in. Run eve_auth_login.");
        });
    }

    private static bool Matches(EsiAuth auth, StoredCharacter grant)
        => auth.GrantId == grant.GrantId && auth.ScopeKey == EsiAuth.ScopePartition(grant.Scopes);

    private EsiAuth? CachedAuth(StoredCharacter grant)
    {
        lock (_accessTokens)
            return _accessTokens.TryGetValue(grant.CharacterId, out var cached) && Matches(cached.Auth, grant)
                && cached.Expires > DateTimeOffset.UtcNow.AddSeconds(60) ? cached.Auth : null;
    }

    /// <summary>Tests only: provide an access token without the SSO round trip.</summary>
    internal void SeedAccessToken(long characterId, string token, TimeSpan lifetime)
        => CacheAccess(CurrentGrant(characterId), token, lifetime);

    public bool Logout(long characterId) => _store.Remove(characterId, () => ClearAccess(characterId));

    internal bool Logout(long characterId, Guid expectedGrant)
        => _store.Remove(characterId, () => ClearAccess(characterId), expectedGrant: expectedGrant);

    private void ClearAccess(long characterId)
    {
        lock (_accessTokens)
            if (_accessTokens.Remove(characterId, out var old))
            {
                old.Retirement.Cancel();
                old.Retirement.Dispose();
            }
    }

    internal async Task<StoredCharacter> ExchangeCodeAsync(string code, string verifier, CancellationToken ct,
        long? characterId = null, IReadOnlyList<string>? requested = null, Guid? expectedGrant = null)
    {
        var tokens = await RequestTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = _options.ClientId!,
            ["code_verifier"] = verifier
        }, ct);
        var claims = JwtClaims.Parse(tokens.AccessToken, _options.ClientId!);
        if (characterId is { } expected && claims.CharacterId != expected)
            throw new SsoException("Different pilot selected.");
        if (requested is not null && requested.Except(claims.Scopes).Any())
            throw new SsoException("EVE permission missing.");
        var character = new StoredCharacter(claims.CharacterId, claims.Name, tokens.RefreshToken, claims.Scopes, DateTimeOffset.UtcNow);
        ct.ThrowIfCancellationRequested();
        if (!_store.SaveLogin(character, () => CacheAccess(character, tokens.AccessToken, TimeSpan.FromSeconds(tokens.ExpiresIn)), expectedGrant, ct))
            throw new SsoException("Pilot login changed.");
        return character;
    }

    private EsiAuth CacheAccess(StoredCharacter grant, string token, TimeSpan lifetime)
    {
        lock (_accessTokens)
        {
            if (_accessTokens.TryGetValue(grant.CharacterId, out var old) && !Matches(old.Auth, grant))
            {
                ClearAccess(grant.CharacterId);
                old = null;
            }
            var retirement = old?.Retirement ?? new CancellationTokenSource();
            var auth = new EsiAuth(grant.CharacterId, token, _options.ClientId)
            {
                GrantId = grant.GrantId, ScopeKey = EsiAuth.ScopePartition(grant.Scopes), Retired = retirement.Token
            };
            _accessTokens[grant.CharacterId] = new(auth, DateTimeOffset.UtcNow + lifetime, retirement);
            return auth;
        }
    }

    private async Task<TokenResponse> RequestTokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        await _tokenRequests.WaitAsync(ct);
        try
        {
            if (_time.GetUtcNow() < _tokenRetryAt)
                throw new SsoException($"EVE sign-in is rate limited. Retry after {_tokenRetryAt:u}.");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(_http.Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl) { Content = new FormUrlEncodedContent(form) };
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retry = response.Headers.RetryAfter;
                _tokenRetryAt = retry?.Date ?? _time.GetUtcNow().Add(retry?.Delta ?? TimeSpan.FromMinutes(1));
                throw new SsoException($"EVE sign-in is rate limited. Retry after {_tokenRetryAt:u}.");
            }

            var body = await response.Content.ReadAsStringAsync(deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                if (IsInvalidGrant(body))
                    throw new SsoException("EVE rejected this grant. Sign in again.") { InvalidGrant = true };
                throw new SsoException($"EVE sign-in returned HTTP {(int)response.StatusCode}. Try again.");
            }
            var tokens = JsonSerializer.Deserialize<TokenResponse>(body);
            if (tokens is null || string.IsNullOrWhiteSpace(tokens.AccessToken) || string.IsNullOrWhiteSpace(tokens.RefreshToken)
                || tokens.ExpiresIn <= 0)
                throw new SsoException("EVE sent an incomplete token. Sign in again.");
            return tokens;
        }
        finally { _tokenRequests.Release(); }
    }

    private static bool IsInvalidGrant(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.String && error.GetString() == "invalid_grant";
        }
        catch (JsonException) { return false; }
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
        [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = "";
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
    }
}

public sealed class SsoException(string message) : Exception(message)
{
    internal bool InvalidGrant { get; init; }
}

/// <summary>
/// Claims read from an SSO access token. The token comes straight from the
/// SSO token endpoint over TLS, so its signature is not re-verified here; we
/// only sanity-check issuer, audience and subject before trusting the IDs.
/// </summary>
internal sealed record JwtClaims(long CharacterId, string Name, List<string> Scopes)
{
    public static JwtClaims Parse(string jwt, string clientId)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3)
            throw new SsoException("Access token is not a JWT.");
        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
        var root = doc.RootElement;

        var iss = root.TryGetProperty("iss", out var i) ? i.GetString() : null;
        if (iss is not ("login.eveonline.com" or "https://login.eveonline.com"))
            throw new SsoException($"Unexpected token issuer '{iss}'.");
        if (!root.TryGetProperty("aud", out var aud))
            throw new SsoException("Token has no audience.");
        var audiences = aud.ValueKind == JsonValueKind.Array
            ? aud.EnumerateArray().Select(a => a.GetString()).ToList()
            : [aud.GetString()];
        if (!audiences.Contains(clientId))
            throw new SsoException("Token was issued for a different application.");

        // sub: "CHARACTER:EVE:<id>"
        var sub = root.GetProperty("sub").GetString() ?? "";
        if (!sub.StartsWith("CHARACTER:EVE:", StringComparison.Ordinal) || !long.TryParse(sub[14..], out var id))
            throw new SsoException($"Unexpected token subject '{sub}'.");

        var scopes = new List<string>();
        if (root.TryGetProperty("scp", out var scp))
        {
            if (scp.ValueKind == JsonValueKind.Array)
                scopes.AddRange(scp.EnumerateArray().Select(s => s.GetString()!).Where(s => s is not null));
            else if (scp.GetString() is { } single)
                scopes.Add(single);
        }
        return new JwtClaims(id, root.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "", scopes);
    }
}
