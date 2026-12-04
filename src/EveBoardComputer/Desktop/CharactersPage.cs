using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using static EveBoardComputer.Desktop.BoardControls;
using static EveBoardComputer.Desktop.SettingsControls;

namespace EveBoardComputer.Desktop;

internal sealed record CharacterSettingsRow(StoredCharacter Pilot, bool Following, bool TradingAlt, bool HasOrderAccess, bool HasDataAccess);
internal sealed record CharactersProjection(CharacterSettingsRow[] Rows, string? Recovery, bool SecretUnavailable, ContractSource ContractSource)
{
    internal string ConnectLabel => Rows.Length == 0 ? "Connect EVE" : "Add character";

    internal static CharactersProjection Build(IReadOnlyList<StoredCharacter> pilots, ComputerConfig config, string? recovery,
        bool secretUnavailable = false)
    {
        var followed = PositionFeature.PickCharacter(pilots, config);
        var rows = pilots.Select(pilot => new CharacterSettingsRow(pilot, followed?.CharacterId == pilot.CharacterId,
            config.TradingAlts.Contains(pilot.CharacterId), pilot.Scopes.Contains(TradingOrderService.OrdersScope),
            SsoOptions.DefaultReadScopes.All(pilot.Scopes.Contains))).ToArray();
        return new(rows, recovery, secretUnavailable, config.ContractSource);
    }

    internal static void Cleanup(ComputerConfig config, StoredCharacter pilot)
    {
        if (string.Equals(config.Character, pilot.Name, StringComparison.OrdinalIgnoreCase)) config.Character = null;
        config.TradingAlts.Remove(pilot.CharacterId);
    }
}

internal sealed class CharactersPage(SettingsContext context, Action railChanged)
{
    private readonly StackPanel _rows = Column();
    private CharactersProjection? _previous;
    private long[] _previousCleanup = [];
    private bool _busy;
    private bool _previousBusy;
    private readonly StoredCharacter[] _sample = BoardSample.SettingsCharacters(context.Data.Sample, context.Data.Now);
    private readonly ComputerConfig _sampleConfig = new() { TradingAlts = [2] };

    internal Control View => Card(_rows);

    internal void Refresh()
    {
        var roster = context.Data.Roster;
        var snapshot = roster.Current;
        var state = context.Data.Demo
            ? CharactersProjection.Build(_sample, _sampleConfig, context.Data.Sample == "settings-characters-keychain"
                ? new LoginSecretUnavailableException().Message : null, context.Data.Sample == "settings-characters-keychain")
            : CharactersProjection.Build(snapshot?.Characters ?? [], context.Computer.Config, snapshot?.Recovery, snapshot?.SecretUnavailable == true);
        var cleanup = roster.PendingSettingsCleanup.Values.Where(p => state.Rows.All(r => r.Pilot.CharacterId != p.CharacterId)).ToArray();
        if (_previous is { } prior && prior.Recovery == state.Recovery && prior.SecretUnavailable == state.SecretUnavailable &&
            prior.ContractSource == state.ContractSource && prior.Rows.SequenceEqual(state.Rows)
            && _previousBusy == _busy && _previousCleanup.SequenceEqual(cleanup.Select(p => p.CharacterId))) return;
        _previous = state;
        _previousBusy = _busy;
        _previousCleanup = cleanup.Select(p => p.CharacterId).ToArray();
        _rows.Children.Clear();
        if (state.Recovery is { } recovery) _rows.Children.Add(Caption(recovery, Warn));
        foreach (var row in state.Rows) AddPilot(row);
        foreach (var pilot in cleanup)
            _rows.Children.Add(Line(44, Field(pilot.Name, 170), Button("Retry cleanup", () => { Cleanup(pilot); Refresh(); })));
        var connect = Button(state.ConnectLabel, state.SecretUnavailable ? null : () => Work(async () =>
        {
            if (await BoardSignIn.SignInAsync(context.Data, context.Owner, null, null, context.Feedback, context.Stop) is not null)
                railChanged();
        }), primary: true);
        connect.IsEnabled = !_busy && !state.SecretUnavailable;
        if (state.SecretUnavailable)
            _rows.Children.Add(Line(44, Button("Retry Keychain", () => Work(() => roster.RefreshAsync(force: true, allowInteraction: true)), primary: true), connect));
        else
            _rows.Children.Add(Line(44, connect));

        var source = SavedPicker("Contract source", ["EVE Ref", "ESI"], () => Source(Config.ContractSource),
            name => context.Data.Demo ? SetSampleSource(name) : context.Save(c => c.ContractSource = Value(name)), 108);
        _rows.Children.Add(Line(44, Field("Contract source", 170), source));
    }

    private ComputerConfig Config => context.Data.Demo ? _sampleConfig : context.Computer.Config;

    private bool SetSampleSource(string name)
    {
        _sampleConfig.ContractSource = Value(name);
        return true;
    }

    private static string Source(ContractSource source) => source == ContractSource.Esi ? "ESI" : "EVE Ref";
    private static ContractSource Value(string source) => source == "ESI" ? ContractSource.Esi : ContractSource.EveRef;

    private void AddPilot(CharacterSettingsRow row)
    {
        var pilot = row.Pilot;
        var name = Field(pilot.Name, 170);
        name.Foreground = Ink;
        name.TextWrapping = TextWrapping.NoWrap;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTip.SetTip(name, pilot.Name);
        Control follow = row.Following ? Field("Following", 118) : Button("Follow", () =>
        {
            if (context.Data.Demo) _sampleConfig.Character = pilot.Name;
            else if (!context.Save(c => c.Character = pilot.Name)) return;
            context.Computer.Feature<PositionFeature>()?.CheckOnlineSoon();
            railChanged();
            Refresh();
        }, width: 118);
        if (row.Following) ((TextBlock)follow).Foreground = Good;

        var alt = Check("Trading alt", row.TradingAlt, enabled =>
        {
            void Change(ComputerConfig config)
            {
                if (enabled) config.TradingAlts.Add(pilot.CharacterId);
                else config.TradingAlts.Remove(pilot.CharacterId);
            }
            if (!context.Data.Demo) return context.Save(Change);
            Change(_sampleConfig);
            return true;
        });
        alt.MinWidth = 105;
        AutomationProperties.SetName(alt, $"Trading alt · {pilot.Name}");
        var orders = Button("Order access", _busy ? null : () => Work(async () =>
        {
            var granted = await BoardSignIn.GrantAsync(context.Data, context.Owner, pilot, [TradingOrderService.OrdersScope], context.Feedback, context.Stop);
            if (granted is not null && !row.Following && context.Data.Pilot?.CharacterId != pilot.CharacterId)
                context.Save(c => c.TradingAlts.Add(pilot.CharacterId));
        }));
        AutomationProperties.SetName(orders, $"Order access · {pilot.Name}");
        Control trading = row.HasOrderAccess ? alt : row.TradingAlt ? Column(alt, orders) : orders;
        var access = Button("Data access", row.HasDataAccess || _busy ? null : () => Work(() =>
            BoardSignIn.GrantAsync(context.Data, context.Owner, pilot, SsoOptions.DefaultReadScopes, context.Feedback, context.Stop)));
        AutomationProperties.SetName(access, $"Data access · {pilot.Name}");
        var remove = Button("Remove", _busy ? null : () => Work(async () =>
        {
            if (context.Data.Demo || !await ConfirmAsync(context, "Remove character", $"Remove {pilot.Name} from this computer?", "Remove")) return;
            context.Stop.ThrowIfCancellationRequested();
            try
            {
                await RemoveAsync(context.Data.Get<EveSsoService>(), context.Data.Roster, pilot, Cleanup, context.Stop);
            }
            catch (SsoException ex) { if (!context.Stop.IsCancellationRequested) context.Feedback(ex.Message); }
            if (!context.Stop.IsCancellationRequested) railChanged();
        }));
        AutomationProperties.SetName(remove, $"Remove {pilot.Name}");
        _rows.Children.Add(Line(44, name, follow, trading, access, remove));
    }

    private bool Cleanup(StoredCharacter pilot)
    {
        // Finish cleanup for a successful logout even if the user has already navigated away.
        try { context.Computer.Configure(c => CharactersProjection.Cleanup(c, pilot)); }
        catch (Exception ex) when (ex is EngineInactiveException or IOException or UnauthorizedAccessException)
        {
            if (!context.Stop.IsCancellationRequested) context.Feedback("Settings could not be saved");
            return false;
        }
        context.Data.Roster.PendingSettingsCleanup.Remove(pilot.CharacterId);
        context.Computer.Feature<PositionFeature>()?.CheckOnlineSoon();
        return true;
    }

    internal static async Task RemoveAsync(EveSsoService sso, CharacterRoster roster, StoredCharacter pilot,
        Func<StoredCharacter, bool> cleanup, CancellationToken stop)
    {
        await Task.Run(() => sso.Logout(pilot.CharacterId, pilot.GrantId), stop);
        if (!cleanup(pilot)) roster.PendingSettingsCleanup[pilot.CharacterId] = pilot;
        await roster.RefreshAsync(force: true);
    }

    private void Work(Func<Task> command)
    {
        if (_busy || context.Data.Demo) return;
        context.Run(async () =>
        {
            _busy = true;
            Refresh();
            try { await command(); }
            catch (SsoException ex) { if (!context.Stop.IsCancellationRequested) context.Feedback(ex.Message); }
            finally
            {
                _busy = false;
                if (!context.Stop.IsCancellationRequested) Refresh();
            }
        });
    }
}
