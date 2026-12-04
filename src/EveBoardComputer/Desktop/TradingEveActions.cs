using Avalonia.Controls;
using EveBoardComputer.Auth;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Desktop;

internal sealed class TradingEveActions(BoardData data, Window window)
{
    private bool _signingIn;

    internal Task<bool> Connect(CancellationToken ct, Action<string?> feedback)
        => SignIn(() => BoardSignIn.ConnectAsync(data, window, feedback, ct), ct);

    internal Task<bool> Grant(StoredCharacter owner, CancellationToken ct, Action<string?> feedback)
        => SignIn(() => BoardSignIn.GrantAsync(data, window, owner, [ActionTools.OpenWindowScope], feedback, ct), ct);

    private async Task<bool> SignIn(Func<Task<StoredCharacter?>> signIn, CancellationToken ct)
    {
        if (data.Demo || _signingIn || ct.IsCancellationRequested) return false;
        _signingIn = true;
        try { return await signIn() is not null; }
        finally { _signingIn = false; }
    }
}
