using System.ComponentModel;
using EveBoardComputer.Auth;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>EVE SSO login management. Tokens stay on this PC, protected by the platform login store.</summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class AuthTools
{
    [McpServerTool(Name = "eve_auth_login"), ToolSafety(ToolSafety.Blocked, Destructive = false), Description("Browser SSO: link a pilot (read scopes by default) or add scopes.")]
    public static Task<string> Login(EveSsoService sso, CancellationToken ct = default,
        [Description("An already signed-in character name or ID for additional access")] string? character = null,
        [Description("One additional ESI scope, or 'read' for character data access")] string? scope = null)
    {
        if (scope is null) return Login(sso, sso.BeginLogin, ct);
        var who = sso.Characters.FirstOrDefault(c => c.Name.Equals(character?.Trim(), StringComparison.OrdinalIgnoreCase)
            || c.CharacterId.ToString() == character?.Trim());
        if (who is null || scope != "read" && !SsoOptions.DefaultReadScopes.Contains(scope) && !SsoOptions.ActionScopes.Contains(scope))
            return ToolRunner.RunAsync<object>(() => throw new ArgumentException("Specify a signed-in pilot and a supported scope."));
        var requested = SsoOptions.WithScopeDependencies(who.Scopes.Concat(scope == "read" ? SsoOptions.DefaultReadScopes : [scope]));
        return Login(sso, () => sso.BeginLogin(who.CharacterId, requested), ct, requested);
    }

    internal static Task<string> Login(EveSsoService sso, Func<(string Url, Task<EveSsoService.LoginResult> Completion, bool BrowserOpened)> begin,
        CancellationToken ct, IReadOnlyList<string>? scopes = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (!sso.Configured)
                throw new ArgumentException("Set EveSso__ClientId for the MCP server, then sign in again.");
            var requested = scopes ?? sso.Options.RequestedScopes;
            var writeScopes = requested.Intersect(SsoOptions.ActionScopes, StringComparer.Ordinal).ToArray();
            var (url, completion, opened) = begin();
            var finished = await Task.WhenAny(completion, Task.Delay(TimeSpan.FromSeconds(110), ct));
            if (finished == completion)
            {
                var result = await completion;
                return new
                {
                    status = result.Success ? "logged_in" : "failed",
                    message = result.Message,
                    character = result.Character?.Name,
                    character_id = result.Character?.CharacterId,
                    requested_scopes = requested,
                    write_scopes = writeScopes
                };
            }
            ct.ThrowIfCancellationRequested();
            return new
            {
                status = "waiting",
                message = (opened ? "Finish sign-in in your browser." : "Open this link on this PC to sign in.")
                          + " The link expires after 5 minutes. Check eve_auth_status.",
                url,
                requested_scopes = requested,
                write_scopes = writeScopes
            };
        });

    [McpServerTool(Name = "eve_auth_status"), ToolSafety(ToolSafety.ReadOnly, OpenWorld = false),
        Description("Check SSO configuration, linked pilots, scopes and token-store recovery.")]
    public static Task<string> Status(
        EveSsoService sso,
        [Description("Pilot name or ID.")] string? character = null,
        int? limit = null,
        string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(() =>
        {
            var requested = sso.Options.RequestedScopes;
            var logins = sso.ReadLogins();
            var pilots = logins.Characters.AsEnumerable();
            if (character is not null)
            {
                var selector = character.Trim();
                var selected = pilots.FirstOrDefault(c => c.Name.Equals(selector, StringComparison.OrdinalIgnoreCase)
                    || c.CharacterId.ToString() == selector)
                    ?? throw new NotLoggedInException($"'{selector}' is not logged in.");
                pilots = [selected];
            }

            var page = new ReferencePage(new { tool = "eve_auth_status", character }, limit, cursor, ct);
            var rows = pilots.OrderBy(c => c.CharacterId).Select(c => new
            {
                name = c.Name,
                character_id = c.CharacterId,
                logged_in_at = c.LoggedInAt,
                scopes_granted = c.Scopes,
                scopes_missing = requested.Except(c.Scopes).ToArray()
            }).ToArray();
            return Task.FromResult<object?>(page.Rows(rows, new
            {
                configured = sso.Configured,
                callback_url = sso.Options.CallbackUrl,
                token_store_recovery = logins.Recovery
            }, defaultLimit: 5, field: "characters"));
        }, cancellationToken: ct);

    [McpServerTool(Name = "eve_auth_logout"), ToolSafety(ToolSafety.Blocked, OpenWorld = false),
        Description("Remove a pilot's stored EVE login from this PC.")]
    public static Task<string> Logout(
        EveSsoService sso,
        [Description("Character name or ID")] string character)
        => ToolRunner.RunAsync<object>(() =>
        {
            var logins = sso.ReadLogins();
            if (logins.SecretUnavailable) throw new SsoException(logins.Recovery!);
            var c = logins.Characters.FirstOrDefault(x => x.Name.Equals(character.Trim(), StringComparison.OrdinalIgnoreCase)
                                                       || x.CharacterId.ToString() == character.Trim())
                    ?? throw new NotLoggedInException($"'{character}' is not logged in.");
            sso.Logout(c.CharacterId, c.GrantId);
            return Task.FromResult<object?>(new { logged_out = c.Name, character_id = c.CharacterId });
        });
}
