using Avalonia.Controls;
using Avalonia.Input.Platform;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Desktop;

internal sealed class TradingEveActions(BoardData data, Window window)
{
    private bool _signingIn;

    internal async Task<bool> Grant(StoredCharacter owner, CancellationToken ct, Action<string?> feedback)
    {
        var current = data.Pilots.FirstOrDefault(c => c.CharacterId == owner.CharacterId);
        if (current is null)
        {
            feedback("Pilot signed out");
            return false;
        }
        var scopes = SsoOptions.WithScopeDependencies([ActionTools.OpenWindowScope]);
        return scopes.All(current.Scopes.Contains) || await SignIn(ct, feedback, current, current.Scopes.Concat(scopes));
    }

    internal async Task<bool> SignIn(CancellationToken ct, Action<string?> feedback,
        StoredCharacter? pilot = null, IEnumerable<string>? scopes = null)
    {
        if (data.Demo || _signingIn || ct.IsCancellationRequested) return false;
        _signingIn = true;
        try
        {
            var sso = data.Get<EveSsoService>();
            var login = await Task.Run(() => pilot is null ? sso.BeginLogin() : sso.BeginLogin(pilot.CharacterId, scopes!), ct);
            ct.ThrowIfCancellationRequested();
            feedback(login.BrowserOpened ? "CCP sign-in pending" : "Sign-in link copied");
            if (!login.BrowserOpened && window.Clipboard is { } clipboard) await clipboard.SetTextAsync(login.Url);
            var result = await login.Completion.WaitAsync(ct);
            if (!result.Success)
            {
                feedback(result.Message);
                return false;
            }
            await data.Roster.RefreshAsync(true);
            ct.ThrowIfCancellationRequested();
            data.Computer.Feature<PositionFeature>()?.CheckOnlineSoon();
            feedback(null);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Net.HttpListenerException)
        {
            if (!ct.IsCancellationRequested) feedback(ex.Message);
            return false;
        }
        finally { _signingIn = false; }
    }
}
