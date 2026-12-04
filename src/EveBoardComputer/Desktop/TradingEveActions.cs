using Avalonia.Controls;
using EveBoardComputer.Auth;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Desktop;

internal sealed class TradingEveActions(BoardData data, Window window)
{
    private bool _signingIn;

    internal async Task<bool> Connect(CancellationToken ct, Action<string?> feedback)
        => await SignIn(() => BoardSignIn.ConnectAsync(data, window, feedback, ct), ct) is not null;

    internal Task<StoredCharacter?> Grant(StoredCharacter owner, CancellationToken ct, Action<string?> feedback)
        => SignIn(() => BoardSignIn.GrantAsync(data, window, owner, [ActionTools.OpenWindowScope], feedback, ct), ct);

    private async Task<StoredCharacter?> SignIn(Func<Task<StoredCharacter?>> signIn, CancellationToken ct)
    {
        if (data.Demo || _signingIn || ct.IsCancellationRequested) return null;
        _signingIn = true;
        try { return await signIn(); }
        finally { _signingIn = false; }
    }
}
