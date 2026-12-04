using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using ContractMatch = EveBoardComputer.Computer.ContractWatchFeature.ContractMatch;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed class TimersPage
{
    private readonly BoardData _data;
    private readonly Window _window;
    private readonly Action<string> _navigate;
    private readonly Action<long, long> _openOrder;
    private readonly Action<string> _openFight;
    private readonly Action<Func<Task>> _run;
    private readonly Action<string?> _feedback;
    private readonly CancellationToken _stop;
    private readonly StackPanel _body = Column();
    private bool _history;
    private CancellationTokenSource? _contractAction;
    private string? _previous;
    private Alert? _event;
    private ContractMatch? _contract;
    private Vector _listOffset;
    private string? _rowToFocus;
    internal StackPanel View { get; }

    internal TimersPage(BoardData data, Window window, Action<string> navigate, Action<long, long> openOrder,
        Action<string> openFight, Action<Func<Task>> run, Action<string?> feedback, CancellationToken stop)
    {
        _data = data;
        _window = window;
        _navigate = navigate;
        _openOrder = openOrder;
        _openFight = openFight;
        _run = run;
        _feedback = feedback;
        _stop = stop;
        View = Page(_body);
        _history = data.Sample is "timers-history" or "timers-event";
    }

    internal void Refresh()
    {
        if (_contract is { } contract)
        {
            var pilot = _data.Pilots.FirstOrDefault(p => p.CharacterId == contract.PilotId);
            var detail = ContractProjection.Build(contract, pilot?.Name, _data.Now);
            DrawWhenChanged(detail, () => Contract(detail, contract, pilot));
        }
        else if (_event is { } alert)
        {
            var detail = TimerEventProjection.Build(alert);
            DrawWhenChanged(detail, () => Event(detail));
        }
        else if (_history)
        {
            var history = TimersProjection.History(Events());
            DrawWhenChanged(history, () =>
            {
                var card = Card();
                var lines = (StackPanel)card.Child!;
                if (history.Length == 0) lines.Children.Add(Caption("No events"));
                foreach (var row in history) lines.Children.Add(InboxRow(row, () => OpenEvent(row.Alert!)));
                _body.Children.Add(card);
            }, list: true);
        }
        else
        {
            var due = TimersProjection.Build(_data.Now, _data.Computer.Summary.Active, _data.Pilots.Count > 0,
                _data.BoardEnabled, _data.ChecksEnabled, _data.Deadlines, _data.Orders, _data.WatchMatches);
            DrawWhenChanged(due, () => Coverage(due), list: true);
        }
    }

    private IEnumerable<Alert> Events()
    {
        var recent = _data.Computer.Recent(AlertJournal.Keep);
        return _data.Demo ? BoardSample.TimerHistory(_data.Now).Concat(recent) : recent;
    }

    internal void OpenEvent(Alert alert)
    {
        if (TimersProjection.TradingTarget(alert) is { } order) _openOrder(order.Pilot, order.Order);
        else if (ContractWatchFeature.FromAlert(alert) is { } match) OpenContract(match);
        else if (alert.RuleId == "contract.first")
        {
            _history = false;
            Back();
        }
        else if (TrustFeature.ReviewId(alert) is { } review) _openFight(review);
        else
        {
            RememberList();
            _event = alert;
            _contract = null;
            Refresh();
        }
    }

    internal void OpenContract(ContractMatch match)
    {
        RememberList();
        _event = null;
        _contract = match;
        Refresh();
    }

    private ScrollViewer? Scroll => View.FindAncestorOfType<ScrollViewer>();
    private void RememberList()
    {
        _contractAction?.Cancel();
        _listOffset = Scroll?.Offset ?? default;
        _rowToFocus = (_window.FocusManager?.GetFocusedElement() as Control)?.Name;
        if (Scroll is { } scroll) scroll.Offset = default;
    }

    private void Back()
    {
        _contractAction?.Cancel();
        _event = null;
        _contract = null;
        Refresh();
        View.UpdateLayout();
        if (Scroll is { } scroll) scroll.Offset = _listOffset;
        FocusRow(_rowToFocus);
    }

    private void DrawWhenChanged<T>(T state, Action draw, bool list = false)
    {
        var key = JsonSerializer.Serialize(state);
        if (key == _previous) return;
        _previous = key;
        var focused = _window.FocusManager?.GetFocusedElement() as Control;
        var name = focused?.Name;
        _body.Children.Clear();
        if (list)
        {
            var toggle = FlightControls.CompactToggle("History", _history, value => { _history = value; Refresh(); });
            toggle.Name = "timer-history";
            toggle.Margin = new Thickness(18, 0, 0, 12);
            _body.Children.Add(Row(FlightControls.UtcHeading("Timers"), toggle));
        }
        draw();
        FocusRow(name);
    }

    private void FocusRow(string? name)
    {
        if (name is not null)
            _body.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == name)?.Focus();
    }

    private void Coverage(TimersProjection state)
    {
        var due = SectionCard("Deadlines", state.Deadlines);
        _body.Children.Add(due);
        var contents = (StackPanel)due.Child!;
        if (state.State is { } status) contents.Children.Add(Caption(status));
        if (state.Recovery is { } recovery)
        {
            var enableBoard = recovery == "Resume board";
            contents.Children.Add(SmallAction(recovery, () => _run(() =>
            {
                try
                {
                    _data.Computer.Configure(config =>
                    {
                        if (enableBoard) config.Enabled = true;
                        else config.Watchers = true;
                    });
                    _feedback(null);
                }
                catch (EngineInactiveException) { _feedback("Open the active instance"); }
                catch (SettingsLoadException ex) { _feedback(ex.Message); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _feedback("Settings could not be saved");
                }
                Refresh();
                return Task.CompletedTask;
            }), primary: true));
        }
        if (state.DataAccess) contents.Children.Add(SmallAction("Data access", () => _navigate("Characters")));
        if (state.Orders.Length > 0) _body.Children.Add(SectionCard("Order exceptions", state.Orders));
        if (state.Matches.Length > 0) _body.Children.Add(SectionCard("Watch matches", state.Matches));
    }

    private Border SectionCard(string title, IEnumerable<TimerRow> rows) =>
        Card([InboxHeading(title), .. rows.Select(row => InboxRow(row,
            row.Order is { } order ? () => _openOrder(order.Pilot, order.Order)
            : row.Match is { } match ? () => OpenContract(match) : null))]);

    private static Control InboxRow(TimerRow row, Action? open)
    {
        var title = Label(row.Title, Body, row.Pilot ? Gold : Ink);
        var text = Column(title);
        if (row.Meta is { } meta) text.Children.Add(Label(meta, Small, Dim));
        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Top };
        if (row.Status is { } status)
        {
            var (tone, fill) = status.Tone switch
            {
                TimerStatusTone.Bad => (Bad, Brush.Parse("#422627")),
                TimerStatusTone.Warn => (Warn, Brush.Parse("#3d311c")),
                _ => (Dim, Brush.Parse("#232f3d"))
            };
            badges.Children.Add(new Border { Child = Label(status.Text, Small, tone), Background = fill, Padding = new Thickness(6, 1),
                VerticalAlignment = VerticalAlignment.Top });
        }
        if (row.Time is { } time)
        {
            var timestamp = Label(time, Small, Dim);
            timestamp.MinWidth = 113;
            timestamp.TextAlignment = TextAlignment.Right;
            badges.Children.Add(timestamp);
        }
        var next = Label(open is null ? "" : "›", Body, Cyan);
        next.VerticalAlignment = VerticalAlignment.Top;
        next.TextAlignment = TextAlignment.Center;
        var line = Cells("*,Auto,24", text, badges, next);
        text.Margin = new Thickness(0, 0, row.Alert is null ? 10 : 4, 0);
        if (row.Alert is not null) title.FontSize = Body - 0.25;
        var border = new Border { Child = line, BorderBrush = Edge, BorderThickness = row.Pilot ? new(0) : new(0, 1, 0, 0),
            Padding = row.Meta is null ? new Thickness(6, 6, 0, 6) : new Thickness(6, 6, 0, 5), Margin = row.Pilot ? new Thickness(0, 4, 0, 0) : default };
        Control control = border;
        if (open is not null)
        {
            var button = BoardControls.Action(row.Title, open);
            button.Height = double.NaN;
            button.Padding = new Thickness(0);
            button.BorderThickness = new Thickness(0);
            button.Background = Surface;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Content = border;
            control = button;
            control.Name = row.Order is { } order ? $"inbox-order-{order.Pilot}-{order.Order}"
                : row.Match is { } match ? $"inbox-contract-{match.PilotId}-{match.ContractId}" : row.Alert?.Id?.ToString("N");
        }
        AutomationProperties.SetName(control, string.Join(", ", new[] { row.Title, row.Meta, row.Status?.Text, row.Time }.OfType<string>()));
        return control;
    }

    private void Event(TimerEventProjection state)
    {
        _body.Children.Add(SmallAction("‹ Timers", Back));
        _body.Children.Add(FlightControls.UtcHeading("Event"));
        var details = Column(Section(state.Title), Caption(state.Meta));
        details.Spacing = 4;
        if (state.Text is { } text) details.Children.Add(Caption(text, Ink));
        if (state.KillLink is { } kill) details.Children.Add(SmallAction("Open kill",
            () => _run(() => _window.Launcher.LaunchUriAsync(kill))));
        if (state.Route) details.Children.Add(SmallAction("Route", () => _navigate("Route")));
        _body.Children.Add(Card(details));
    }

    private void Contract(ContractProjection state, ContractMatch match, StoredCharacter? pilot)
    {
        _body.Children.Add(SmallAction("‹ Timers", Back));
        _body.Children.Add(FlightControls.UtcHeading("Contract"));
        var contents = Column(Section(state.Title), Caption(state.Meta), Caption(state.Location, Ink),
            Caption(state.Pickup, state.RiskyPickup ? Warn : Dim));
        for (var i = 1; i < contents.Children.Count; i++) contents.Children[i].Margin = new Thickness(3, 0, 0, 5);
        contents.Children.Add(Row(DataField(state.PriceLabel), DataField(state.Price, 170, Ink)));
        contents.Children.Add(state.Value is { } value
            ? Row(DataField("Jita parts est."), DataField(value, 170), DataField(state.Comparison, 160))
            : DataField("Valuation incomplete", 220, Warn));
        contents.Children.Add(Row(DataField(state.CheckedLabel), DataField(state.Checked, 170)));
        contents.Children.Add(Row(DataField(state.Expired ? "Expired" : "Expires", tone: state.Expired ? Warn : Dim),
            DataField(state.Expires, 170)));
        if (state.CanOpen)
            contents.Children.Add(SmallAction("Open contract in EVE", () => _run(() => OpenInEve(match, pilot!)), primary: true, enabled: _contractAction is null));
        _body.Children.Add(Card(contents));

        var included = state.Included.Select(line =>
        {
            var text = Caption(line, Ink);
            text.Margin = new Thickness(3, 0, 0, 5);
            return text;
        });
        _body.Children.Add(Card([Section("Included"), .. included]));

        static TextBlock DataField(string text, int width = 114, IBrush? tone = null)
        {
            var field = Field(text, width);
            field.Foreground = tone ?? Dim;
            field.Height = 29;
            field.HorizontalAlignment = HorizontalAlignment.Left;
            field.Margin = new Thickness(3, 0, 0, 0);
            return field;
        }
    }

    private async Task OpenInEve(ContractMatch match, StoredCharacter pilot)
    {
        if (_data.Demo || _contractAction is not null) return;
        if (match.Expires <= _data.Now) { Refresh(); return; }
        using var action = CancellationTokenSource.CreateLinkedTokenSource(_stop);
        _contractAction = action;
        var stop = action.Token;
        _previous = null;
        Refresh();
        try
        {
            if (await BoardSignIn.GrantAsync(_data, _window, pilot, [ActionTools.OpenWindowScope], _feedback, stop) is not { } grant
                || _contract != match || match.Expires <= _data.Now) return;
            stop.ThrowIfCancellationRequested();
            var me = _data.Get<CharacterDataService>();
            var current = me.RequireCharacter(pilot.CharacterId);
            if (current.GrantId != grant.GrantId) { _feedback("Pilot signed out"); return; }
            await ActionTools.OpenContractAsync(me, _data.Get<EveSsoService>(), current, match.ContractId, stop);
            if (stop.IsCancellationRequested || _contract != match) return;
            Back();
            _feedback("Request sent");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is NotLoggedInException or SsoException or EsiApiException or HttpRequestException or JsonException)
        {
            if (!stop.IsCancellationRequested && _contract == match)
                _feedback(ex is NotLoggedInException or SsoException ? $"Reconnect {pilot.Name}" : "Contract unavailable");
        }
        finally
        {
            _contractAction = null;
            _previous = null;
            if (!_stop.IsCancellationRequested) Refresh();
        }
    }

    private static TextBlock InboxHeading(string name)
    {
        var heading = Section(name);
        heading.Margin = new Thickness(3, 0, 0, 4);
        return heading;
    }

    private static Button SmallAction(string text, Action click, bool primary = false, bool enabled = true)
    {
        var button = BoardControls.Action(text, click, primary);
        button.IsEnabled = enabled;
        button.Margin = new Thickness(0, 4, 0, 4);
        button.HorizontalAlignment = HorizontalAlignment.Left;
        return button;
    }
}
