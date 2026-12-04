using Avalonia.Controls;
using Avalonia.Input.Platform;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Desktop;

internal static class BoardSignIn
{
    internal static async Task<StoredCharacter?> GrantAsync(BoardData data, Window owner, StoredCharacter pilot, IEnumerable<string> scopes,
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

    internal static async Task<StoredCharacter?> SignInAsync(BoardData data, Window owner, StoredCharacter? pilot, IEnumerable<string>? scopes,
        Action<string?> feedback, CancellationToken stop)
    {
        if (data.Demo) return null;
        var sso = data.Get<EveSsoService>();
        var login = await Task.Run(() => pilot is null ? sso.BeginLogin() : sso.BeginLogin(pilot.CharacterId, scopes!, expectedGrant: pilot.GrantId), stop);
        stop.ThrowIfCancellationRequested();
        var opened = login.BrowserOpened || await owner.Launcher.LaunchUriAsync(new Uri(login.Url));
        stop.ThrowIfCancellationRequested();
        if (opened) feedback("CCP sign-in pending");
        else if (owner.Clipboard is { } clipboard)
        {
            stop.ThrowIfCancellationRequested();
            await clipboard.SetTextAsync(login.Url);
            if (!stop.IsCancellationRequested) feedback("Sign-in link copied");
        }

        var result = await login.Completion.WaitAsync(stop);
        stop.ThrowIfCancellationRequested();
        if (!result.Success)
        {
            feedback(result.Message);
            return null;
        }

        await data.Roster.RefreshAsync(force: true);
        stop.ThrowIfCancellationRequested();
        data.Computer.Feature<PositionFeature>()?.CheckOnlineSoon();
        feedback(null);
        return result.Character;
    }
}
