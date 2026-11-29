using System.ComponentModel;
using EveBoardComputer.Auth;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>EVE SSO login management. Tokens stay on this PC, encrypted per Windows user.</summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class AuthTools
{
    [McpServerTool(Name = "eve_auth_login"), ToolSafety(ToolSafety.Blocked, Destructive = false), Description("Log an EVE character in through EVE SSO (read-only scopes). Opens the browser on this PC; the user picks the character and approves. Waits up to ~2 minutes; if the login is not finished by then, call eve_auth_status afterwards. Run once per character; the login is remembered.")]
    public static Task<string> Login(EveSsoService sso, CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            if (!sso.Configured)
                throw new ArgumentException("SSO is not configured: set EveSso__ClientId for the MCP server.");
            var (url, completion, opened) = sso.BeginLogin();
            var finished = await Task.WhenAny(completion, Task.Delay(TimeSpan.FromSeconds(110), ct));
            if (finished == completion)
            {
                var result = await completion;
                return new
                {
                    status = result.Success ? "logged_in" : "failed",
                    message = result.Message,
                    character = result.Character?.Name,
                    character_id = result.Character?.CharacterId
                };
            }
            return new
            {
                status = "waiting",
                message = (opened ? "The browser was opened on this PC. " : "Open this URL in a browser on this PC. ")
                          + "Finish the EVE login there, then call eve_auth_status. The login link stays valid for 5 minutes.",
                url
            };
        });

    [McpServerTool(Name = "eve_auth_status"), Description("Which EVE characters are logged in, which scopes each granted, and whether SSO is configured.")]
    public static Task<string> Status(EveSsoService sso)
        => ToolRunner.RunAsync<object>(() =>
        {
            var requested = sso.Options.RequestedScopes;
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
                    scopes_granted = c.Scopes.Count,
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
