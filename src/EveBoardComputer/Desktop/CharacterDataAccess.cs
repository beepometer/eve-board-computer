using Avalonia.Controls;
using EveBoardComputer.Auth;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal static class CharacterDataAccess
{
    internal static Control Create(BoardData data, Window window, Action<Func<Task>> run, Action<string?> feedback,
        Action refresh, CancellationToken stop)
    {
        var card = Card();
        var rows = (StackPanel)card.Child!;
        var pilots = data.Demo && data.Pilots.Count > 0 ? BoardSample.Pilots(data.Now, multibox: true).Take(3) : data.Pilots;
        foreach (var pilot in pilots)
        {
            var grant = BoardControls.Action("Data access", null);
            grant.IsEnabled = !SsoOptions.DefaultReadScopes.All(pilot.Scopes.Contains);
            grant.Click += (_, _) => run(async () =>
            {
                grant.IsEnabled = false;
                try
                {
                    if (await BoardSignIn.GrantAsync(data, window, pilot, SsoOptions.DefaultReadScopes, feedback, stop) is not null)
                        refresh();
                }
                finally
                {
                    if (!stop.IsCancellationRequested) grant.IsEnabled = true;
                }
            });
            rows.Children.Add(Row(Field(pilot.Name, 170), grant));
        }
        rows.Children.Add(BoardControls.Action("Connect EVE", () => run(async () =>
        {
            if (await BoardSignIn.SignInAsync(data, window, null, null, feedback, stop) is not null) refresh();
        })));
        return card;
    }
}
