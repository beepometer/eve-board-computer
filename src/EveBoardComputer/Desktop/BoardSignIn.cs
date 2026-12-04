using System.Net;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Desktop;

internal static class BoardSignIn
{
    internal const string ConnectLabel = "Connect EVE";
    internal static IReadOnlyList<string> Scopes { get; } = SsoOptions.WithScopeDependencies(
        [.. SsoOptions.DefaultReadScopes, CharacterDataService.WaypointScope, ActionTools.OpenWindowScope]);

    internal static Task<StoredCharacter?> ConnectAsync(BoardData data, TopLevel? owner,
        Action<string?> feedback, CancellationToken stop)
    {
        if (!data.Demo && data.Roster.Current is { SecretUnavailable: true } unavailable)
        {
            stop.ThrowIfCancellationRequested();
            feedback(unavailable.Recovery);
            return Task.FromResult<StoredCharacter?>(null);
        }
        return SignInAsync(data, owner, null, Scopes, feedback, stop);
    }

    internal static async Task<StoredCharacter?> GrantAsync(BoardData data, TopLevel? owner, StoredCharacter pilot, IEnumerable<string> scopes,
        Action<string?> feedback, CancellationToken stop)
    {
        if (data.Demo) return null;
        stop.ThrowIfCancellationRequested();
        var current = data.Pilots.FirstOrDefault(p => p.CharacterId == pilot.CharacterId && p.GrantId == pilot.GrantId);
        if (current is null)
        {
            feedback("Pilot signed out");
            return null;
        }

        var requested = SsoOptions.WithScopeDependencies(scopes);
        if (requested.All(current.Scopes.Contains)) return current;
        return await SignInAsync(data, owner, current, current.Scopes.Concat(requested), feedback, stop);
    }

    private static async Task<StoredCharacter?> SignInAsync(BoardData data, TopLevel? owner, StoredCharacter? pilot, IEnumerable<string> scopes,
        Action<string?> feedback, CancellationToken stop)
    {
        if (data.Demo) return null;
        try
        {
            var sso = data.Get<EveSsoService>();
            var login = await Task.Run(() => sso.BeginLogin(pilot?.CharacterId, scopes, expectedGrant: pilot?.GrantId, stop: stop), stop);
            stop.ThrowIfCancellationRequested();
            var opened = login.BrowserOpened || owner is not null && await owner.Launcher.LaunchUriAsync(new Uri(login.Url));
            stop.ThrowIfCancellationRequested();
            if (opened) feedback("CCP sign-in pending");
            else if (owner?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(login.Url);
                stop.ThrowIfCancellationRequested();
                feedback("Sign-in link copied");
            }
            else feedback("Sign-in link unavailable");

            var result = await login.Completion.WaitAsync(stop);
            stop.ThrowIfCancellationRequested();
            if (!result.Success)
            {
                feedback(result.Message);
                return null;
            }

            await data.Roster.RefreshAsync(force: true).WaitAsync(stop);
            stop.ThrowIfCancellationRequested();
            data.Computer.Feature<PositionFeature>()?.CheckOnlineSoon();
            feedback(null);
            return result.Character;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpListenerException)
        {
            if (!stop.IsCancellationRequested) feedback(ex.Message);
            return null;
        }
    }
}
