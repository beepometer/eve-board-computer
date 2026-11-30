using System.ComponentModel;
using EveBoardComputer.Auth;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>EVE SSO login management. Tokens stay on this PC, encrypted per Windows user.</summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class AuthTools
{
    [McpServerTool(Name = "eve_auth_login"), ToolSafety(ToolSafety.Blocked, Destructive = false), Description("Sign in through EVE SSO. Default sign-in follows a pilot. Optional scope adds access for the named pilot. Mail, contact, fleet and calendar writes require opt-in from Settings → AI assistants.")]
    public static Task<string> Login(EveSsoService sso, CancellationToken ct = default,
        [Description("An already signed-in character name or ID for additional access")] string? character = null,
        [Description("One additional ESI scope, or 'read' for character data access")] string? scope = null)
    {
        if (scope is null) return Login(sso, sso.BeginLogin, ct);
        var who = sso.Characters.FirstOrDefault(c => c.Name.Equals(character?.Trim(), StringComparison.OrdinalIgnoreCase)
            || c.CharacterId.ToString() == character?.Trim());
        if (who is null || scope != "read" && !SsoOptions.DefaultReadScopes.Contains(scope) && !SsoOptions.ActionScopes.Contains(scope))
            return ToolRunner.RunAsync<object>(() => throw new ArgumentException("Specify a signed-in pilot and a supported scope."));
        if (SsoOptions.AssistantWriteScopes.Contains(scope) && !sso.AssistantWritesAllowed)
            return ToolRunner.RunAsync<object>(() => { sso.RequireAssistantWrites(); return Task.FromResult<object?>(null); });
        var requested = sso.AllowedScopes(who.Scopes.Concat(scope == "read" ? SsoOptions.DefaultReadScopes : [scope]));
        return Login(sso, () => sso.BeginLogin(who.CharacterId, requested), ct, requested);
    }

    internal static Task<string> Login(EveSsoService sso, Func<(string Url, Task<EveSsoService.LoginResult> Completion, bool BrowserOpened)> begin,
        CancellationToken ct, IReadOnlyList<string>? scopes = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (!sso.Configured)
                throw new ArgumentException("Set EveSso__ClientId for the MCP server, then sign in again.");
            var requested = scopes ?? sso.RequestedScopes;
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

    [McpServerTool(Name = "eve_auth_status"), Description("Which EVE characters are logged in, which scopes each granted, and whether SSO is configured.")]
    public static Task<string> Status(EveSsoService sso)
        => ToolRunner.RunAsync<object>(() =>
        {
            var requested = sso.RequestedScopes;
            var logins = sso.ReadLogins();
            return Task.FromResult<object?>(new
            {
                configured = sso.Configured,
                callback_url = sso.Options.CallbackUrl,
                token_store_recovery = logins.Recovery,
                characters = logins.Characters.Select(c => new
                {
                    name = c.Name,
                    character_id = c.CharacterId,
                    logged_in_at = c.LoggedInAt,
                    scopes_granted = c.Scopes,
                    scopes_missing = requested.Except(c.Scopes).ToList()
                }).ToList()
            });
        });

    [McpServerTool(Name = "eve_auth_logout"), ToolSafety(ToolSafety.Blocked), Description("Forget a character's EVE login on this PC (deletes its stored token). To revoke the app's access entirely, also remove it on the EVE third-party applications page.")]
    public static Task<string> Logout(
        EveSsoService sso,
        [Description("Character name or ID")] string character)
        => ToolRunner.RunAsync<object>(() =>
        {
            var c = sso.Characters.FirstOrDefault(x => x.Name.Equals(character.Trim(), StringComparison.OrdinalIgnoreCase)
                                                       || x.CharacterId.ToString() == character.Trim())
                    ?? throw new NotLoggedInException($"'{character}' is not logged in.");
            sso.Logout(c.CharacterId);
            return Task.FromResult<object?>(new { logged_out = c.Name });
        });
}
