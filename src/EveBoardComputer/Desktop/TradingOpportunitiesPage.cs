using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Media;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using static EveBoardComputer.Desktop.BoardControls;
using static EveBoardComputer.Desktop.TradingOpportunityProjection;
using ContractMatch = EveBoardComputer.Computer.ContractWatchFeature.ContractMatch;

namespace EveBoardComputer.Desktop;

internal sealed record TradingHaulReturn(long? PickerPilotId, long TaxPilotId, OpportunityInput? Input,
    OpportunityResult? Result, long? SelectedKey, Guid? PlanId);

internal sealed class TradingOpportunitiesPage
{
    private sealed record QuoteRow(OpportunityRow Quote, TradingCell[] Cells);
    private sealed class ModeState(TradingTable<QuoteRow, long> table)
    {
        internal TradingTable<QuoteRow, long> Table { get; } = table;
        internal OpportunityInput? Input;
        internal OpportunityResult? Result;
        internal void ClearQuotes() { Result = null; Table.ResetSelection(); }
    }

    private static readonly string[] Hubs = TradeHubs.All.Select(HubName).ToArray();
    private static readonly string[] Regions = ["The Forge", "Domain", "Sinq Laison", "Heimatar", "Metropolis"];
    private static readonly OpportunityMode[] Modes = Enum.GetValues<OpportunityMode>();
    private static readonly TradingColumn[][] Columns =
    [
        [new("Item", 154), new("Buy at / ask", 128, true), new("Sell at / bid", 128, true),
            new("Gap / unit", 102, true), new("Dest. units/day", 112, true)],
        [new("Item", 150), new("Units / m³", 97, true), new("Buy cost", 93, true), new("After tax", 96, true),
            new("Trip profit", 96, true), new("ISK/m³", 86, true)],
        [new("Contents", 144), new("Pickup", 124), new("Price", 68, true), new("Parts / disc.", 86, true),
            new("Resale est.", 80, true), new("Expires", 138, true)]
    ];

    private readonly TradingEveActions _eve;
    private readonly BoardData _data;
    private readonly Window _window;
    private readonly Action<Func<Task>> _run;
    private readonly Func<StoredCharacter?> _pilot;
    private readonly Action<HaulTrip> _route;
    private readonly CancellationToken _stop;
    private readonly ModeState[] _modes;
    private readonly ContentControl _menu = Host(), _form = Host(), _plan = Host(), _body = Host(), _footer = Host();
    private readonly Dictionary<long, string> _planNames = [];
    private readonly HashSet<long> _requestedNames = [];
    private CancellationTokenSource? _scope;
    private CancellationToken _pilotToken;
    private long? _pilotId;
    private OpportunityMode _mode;
    private ContractMatch? _match;
    private BoardResultView[] _plans = [];
    private (long Revision, long Minute)? _planVersion;
    private Guid? _planId;
    private HaulTrip? _previousTrip;
    private bool _busy, _active;
    private (long Id, CancellationTokenSource Scope)? _opening;
    private string? _error, _receipt;
    private DateTimeOffset? _paintedAt;
    private Control? _controls;
    private Func<OpportunityInput>? _readForm;
    private Button? _action;
    private Control? _ask;
    private TextBlock? _status;
    private BoardResultView? _lastPlan;
    private bool _planBusy;

    private ModeState State => _modes[(int)_mode];
    private OpportunityRow? Selected => State.Table.Selected?.Quote;
    private BoardResultView? SelectedPlan => _plans.FirstOrDefault(p => p.Result.Id == _planId);
    internal Grid View { get; } = new() { RowDefinitions = new("34,53,Auto,*,37") };

    internal TradingOpportunitiesPage(BoardData data, Window window, Action<Func<Task>> run, TradingEveActions eve,
        Func<StoredCharacter?> pilot, Action<HaulTrip> route, CancellationToken stop, OpportunityMode mode, ContractMatch? match,
        TradingHaulReturn? haul)
    {
        _data = data; _window = window; _run = run; _eve = eve; _pilot = pilot; _route = route; _stop = stop;
        _mode = mode;
        _pilotId = pilot()?.CharacterId;
        ResetScope();
        _match = match;
        _modes = Modes.Select(kind =>
        {
            var table = new TradingTable<QuoteRow, long>("Trading opportunities", r => r.Quote.Key, r => r.Cells, UpdateActions);
            table.Initialize();
            table.Columns(Columns[(int)kind], kind == OpportunityMode.Contracts ? 54 : 44,
                verticalPadding: kind == OpportunityMode.Contracts ? 1 : 4, firstCellInset: kind == OpportunityMode.Contracts ? 20 : 8,
                lineHeight: kind == OpportunityMode.Contracts ? 17 : null);
            return new ModeState(table);
        }).ToArray();
        Control[] parts = [_menu, _form, _plan, _body, _footer];
        for (var i = 0; i < parts.Length; i++)
        {
            Grid.SetRow(parts[i], i);
            View.Children.Add(parts[i]);
        }
        View.DetachedFromVisualTree += (_, _) => { if (_stop.IsCancellationRequested) Dispose(); };
        if (haul is null)
        {
            if (data.Demo) SetupSample();
        }
        else if (haul.TaxPilotId == _pilotId)
        {
            State.Input = haul.Input;
            State.Result = haul.Result;
            if (haul.SelectedKey is { } key) State.Table.RestoreSelection(key);
            _planId = haul.PlanId;
            _previousTrip = haul.Result?.Rows.FirstOrDefault(row => row.Key == haul.SelectedKey)?.Trip;
        }
        if (match is not null) State.Result = Match(match, data.Now);
        SelectMode(mode);
        if (data.Sample == "trading-contract-error")
        {
            _error = "Contract unavailable";
            UpdateActions();
        }
    }

    internal TradingHaulReturn CaptureHaul(long? pickerPilotId, long taxPilotId) =>
        new(pickerPilotId, taxPilotId, _readForm?.Invoke() ?? State.Input, State.Result, Selected?.Key, _planId);

    internal void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (!active)
        {
            ResetScope();
            _busy = false;
            _requestedNames.Clear();
            _planVersion = null;
            SetBusy();
            return;
        }
        _planVersion = null;
        Refresh();
        if (_match is not null && !_data.Demo && !_busy) _run(() => Search());
        else ReadDefaultHub();
    }

    internal void Dispose()
    {
        CancelOpen();
        _scope?.Cancel();
        _scope?.Dispose();
        _scope = null;
    }

    internal void Refresh()
    {
        var id = _pilot()?.CharacterId;
        if (_pilotId != id)
        {
            _pilotId = id;
            ResetScope();
            _busy = false;
            var haul = _modes[(int)OpportunityMode.Haul];
            haul.Input = null;
            haul.ClearQuotes();
            _modes[(int)OpportunityMode.Contracts].ClearQuotes();
            _match = null;
            _plans = [];
            _planVersion = null;
            _planId = null;
            _previousTrip = null;
            _requestedNames.Clear();
            SelectMode(_mode);
            return;
        }
        if (!_active) return;
        var now = new DateTimeOffset(_data.Now);
        if (_paintedAt is not { } painted || now.Ticks / TimeSpan.TicksPerMinute != painted.Ticks / TimeSpan.TicksPerMinute
            || State.Result?.Rows.Any(r => r.Books.FreshUntil > painted && r.Books.FreshUntil <= now
                || r.Expires > painted && r.Expires <= now) == true)
            ShowRows();
        else
            UpdateActions();
    }

    private void ResetScope()
    {
        Dispose();
        _scope = CancellationTokenSource.CreateLinkedTokenSource(_stop);
        _pilotToken = _scope.Token;
    }

    private bool Current(CancellationToken token, long? pilotId) =>
        !token.IsCancellationRequested && _pilot()?.CharacterId == pilotId;

    private void SetupSample()
    {
        var savedOnly = _data.Sample == "trading-haul-saved-only";
        var now = _data.Now;
        State.Input = TradingOpportunitySample.Input(_mode, savedOnly);
        if (savedOnly) return;
        var (from, to) = (TradeHubs.All[0], TradeHubs.All[1]);
        State.Result = _mode switch
        {
            OpportunityMode.Hubs => new(TradingOpportunitySample.Hubs(now).Select(Gap).ToArray()),
            OpportunityMode.Haul => new(TradingOpportunitySample.Hauls(_data.Sample == "trading-haul-stale" ? now.AddMinutes(-5) : now).Select(row => Haul(row, from, to, _pilot())).ToArray(),
                "Shortlist · 4 books"),
            _ => new(TradingOpportunitySample.Contracts(now).Select(Contract).ToArray(), "Partial scan · 68/112")
        };
    }

    private void SelectMode(OpportunityMode mode)
    {
        if (_mode != mode) _match = null;
        _mode = mode;
        _error = _receipt = null;
        var buttons = Row(Modes.Select(kind =>
        {
            var button = BoardControls.Action(kind.ToString(), () => SelectMode(kind), kind == mode, 28);
            button.IsEnabled = !_busy;
            return (Control)button;
        }).ToArray());
        buttons.Spacing = 5;
        buttons.VerticalAlignment = VerticalAlignment.Top;
        _menu.Content = buttons;
        State.Input ??= OpportunityInput.For(mode, _data.Computer.FollowedPilot, _pilotId);
        BuildForm();
        _body.Content = State.Table.View;
        _action = BoardControls.Action(mode switch
        {
            OpportunityMode.Hubs => "Plan haul", OpportunityMode.Haul => "Check route", _ => "Open contract in EVE"
        }, () => _run(Activate), height: 30);
        _action.Name = "opportunity-action";
        _action.Width = 165;
        _ask = QuestionActions.Create(_window, _run, Question, accessibleName: "Copy question about this haul",
            stop: _stop, height: 30, previewMenu: false, validate: instruction => Question() == instruction);
        _status = Label("", Small, Dim);
        var actions = Row(_action, _ask, _status);
        actions.Margin = new Thickness(0, 4, 0, 0);
        actions.VerticalAlignment = VerticalAlignment.Top;
        _footer.Content = actions;
        ShowRows();
        if (_active) ReadDefaultHub();
    }

    private void BuildForm()
    {
        var mode = _mode;
        var state = State;
        var input = state.Input!;
        var fields = new List<Control>();
        var widths = new List<string>();
        var readers = new List<Func<OpportunityInput, OpportunityInput>>();
        Grid? form = null;
        var search = BoardControls.Action(mode == OpportunityMode.Contracts ? "Search" : "Quote", () => _run(() => Search()), true, 29);
        search.Padding = new Thickness(0);
        search.Margin = new Thickness(0, 0, 0, 5);
        search.VerticalAlignment = VerticalAlignment.Bottom;
        search.HorizontalAlignment = HorizontalAlignment.Stretch;
        var itemLabel = mode switch { OpportunityMode.Hubs => "Items", OpportunityMode.Haul => "Item (optional)", _ => "Wanted items" };
        var item = Text(itemLabel, input.Items, null, (value, text) => value with { Items = text }, maxLength: 2000);
        item.PlaceholderText = mode == OpportunityMode.Hubs ? "Item, item…" : null;
        if (mode != OpportunityMode.Haul) ToolTip.SetTip(item, "Item names or inventory paste");
        item.AcceptsReturn = true;
        item.TextWrapping = TextWrapping.NoWrap;
        if (mode == OpportunityMode.Contracts)
        {
            Choice("Pickup region", Regions, input.Origin, 109, (value, index) => value with { Origin = index });
            Choice("Resale hub", Hubs, input.Destination, 90, (value, index) => value with { Destination = index });
            ToolTip.SetTip(Text("Max price", input.Maximum, 95, (value, text) => value with { Maximum = text }), "Maximum contract price in ISK");
        }
        else
        {
            Choice("Origin", Hubs, input.Origin, 90, (value, index) => value with { Origin = index });
            Choice("Destination", Hubs, input.Destination, 90, (value, index) => value with { Destination = index });
        }
        if (mode == OpportunityMode.Haul)
        {
            var budget = Text("Budget ISK", input.Budget, 100, (value, text) => value with { Budget = text });
            budget.LostFocus += (_, _) => GroupBudget();
            budget.AddHandler(InputElement.KeyDownEvent, (_, args) =>
            {
                if (args.Key == Key.Enter) GroupBudget();
            }, RoutingStrategies.Tunnel, handledEventsToo: true);
            void GroupBudget()
            {
                if (decimal.TryParse(budget.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out var amount))
                    budget.Text = amount.ToString("#,0.############################", CultureInfo.CurrentCulture);
            }
            Text("Cargo m³", input.Cargo, 74, (value, text) => value with { Cargo = text });
        }
        if (mode != OpportunityMode.Hubs)
            ToolTip.SetTip(Text("Freight ISK", input.Freight, 90, (value, text) => value with { Freight = text }),
                mode == OpportunityMode.Haul ? "Per trip" : "Per contract, including hand-in transport");
        fields.Add(search);
        widths.Add("73");
        form = Cells(string.Join(",", widths), fields.ToArray());
        _readForm = () => readers.Aggregate(state.Input!, (before, read) => read(before));
        form.IsEnabled = !_busy;
        _form.Content = _controls = form;

        void FieldControl(string label, Control control, int? width)
        {
            var heading = Label(label, Small, Dim);
            heading.Height = 19;
            var field = Column(heading, control);
            field.VerticalAlignment = VerticalAlignment.Top;
            field.Margin = new Thickness(0, 0, 8, 0);
            fields.Add(field);
            widths.Add(width?.ToString(CultureInfo.InvariantCulture) ?? "*");
        }

        TextBox Text(string label, string value, int? width, Func<OpportunityInput, string, OpportunityInput> change, int maxLength = 24)
        {
            var box = TradingInput.Box(label, value);
            box.MaxLength = maxLength;
            readers.Add(before => change(before, box.Text ?? ""));
            box.PropertyChanged += (_, args) =>
            {
                if (args.Property == TextBox.TextProperty && form is not null && ReferenceEquals(_controls, form) && state.Input is { } before)
                    Edited(change(before, box.Text ?? ""));
            };
            box.AddHandler(InputElement.KeyDownEvent, (_, args) =>
            {
                if (args.Key != Key.Enter || _busy) return;
                args.Handled = true;
                _run(() => Search());
            }, RoutingStrategies.Tunnel);
            FieldControl(label, box, width);
            return box;
        }

        void Choice(string label, string[] choices, int index, int width, Func<OpportunityInput, int, OpportunityInput> change)
        {
            var combo = Picker(label, choices, choices[index], width - 8, name =>
                Edited(change(state.Input!, Array.IndexOf(choices, name)) with { HubsEdited = true }));
            combo.Padding = new Thickness(4, 0, 0, 0);
            combo.HorizontalAlignment = HorizontalAlignment.Stretch;
            FieldControl(label, combo, width);
        }
    }

    private void Edited(OpportunityInput input)
    {
        var previous = State.Input;
        if (previous == input) return;
        State.Input = input;
        // Grouping an unchanged budget must not invalidate a quote.
        if (previous is not null && input with { Budget = previous.Budget } == previous
            && decimal.TryParse(input.Budget, out var budget) && decimal.TryParse(previous.Budget, out var old) && budget == old) return;
        State.Result = null;
        State.Table.ResetSelection();
        _match = null;
        _error = _receipt = null;
        ShowRows();
    }

    private void ReadDefaultHub()
    {
        if (_mode != OpportunityMode.Haul || _data.Demo || _busy || _pilot() is not { } owner || State.Input is not { HubsEdited: false })
            return;
        var fix = _data.Computer.FollowedPilot;
        if (fix.Who?.CharacterId == owner.CharacterId && fix.SystemId != 0)
        {
            var hubs = HaulTrip.DefaultHubs(fix, owner.CharacterId);
            SetDefaultHub(hubs);
            return;
        }
        var token = _pilotToken;
        _run(async () =>
        {
            var me = _data.Get<CharacterDataService>();
            try
            {
                var location = await CharacterDataService.TryReadAsync(() => me.GetAsync<CharLocation>(owner, "location", token), token);
                if (location is not null && Current(token, owner.CharacterId) && _mode == OpportunityMode.Haul && !_busy)
                    SetDefaultHub(HaulTrip.DefaultHubs(fix, owner.CharacterId, location));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });

        void SetDefaultHub((int Origin, int Destination) hubs)
        {
            var input = _readForm?.Invoke();
            if (input is not { HubsEdited: false } || State.Result is not null
                || input.Origin == hubs.Origin && input.Destination == hubs.Destination) return;
            State.Input = input with { Origin = hubs.Origin, Destination = hubs.Destination };
            BuildForm();
        }
    }

    private async Task Search(HaulBoardRoute? saved = null)
    {
        if (_busy || _data.Demo || !_active || _readForm is null) return;
        var input = _readForm();
        Edited(input);
        var mode = _mode;
        var who = _pilot();
        var token = _pilotToken;
        if (!Current(token, _pilotId)) return;
        var focus = _match;
        _busy = true;
        _error = _receipt = null;
        SetBusy();
        try
        {
            var result = await Task.Run(() => Load(mode, input, who, focus, saved, token), token);
            if (Current(token, who?.CharacterId) && _mode == mode) State.Result = result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ToolRunner.Describe(ex) is not null || ex is OverflowException)
        {
            if (Current(token, who?.CharacterId) && _mode == mode)
                _error = ex switch
                {
                    UpstreamUnavailableException upstream => $"{upstream.Service} unavailable",
                    ArgumentException => ex.Message,
                    OverflowException => "Quantity too large",
                    _ => "Quote unavailable"
                };
        }
        finally
        {
            if (Current(token, who?.CharacterId))
            {
                _busy = false;
                SetBusy();
            }
        }
    }

    private async Task<OpportunityResult> Load(OpportunityMode mode, OpportunityInput input, StoredCharacter? who, ContractMatch? focus,
        HaulBoardRoute? saved, CancellationToken ct)
    {
        var from = TradeHubs.All[input.Origin];
        var to = TradeHubs.All[input.Destination];
        var lookup = _data.Get<TradingOpportunities>();
        switch (mode)
        {
            case OpportunityMode.Hubs:
                return new((await lookup.HubsAsync(input.Items, from, to, ct)).Select(Gap).ToArray());
            case OpportunityMode.Haul:
                var (budget, cargo, freight) = input.HaulNumbers(saved);
                var haul = await lookup.HaulAsync(input.Items, from, to, budget, cargo, freight, who, ct, saved);
                return new(haul.Rows.Select(row => Haul(row, from, to, who)).ToArray(), haul.Coverage);
            default:
                var sde = await _data.Get<SdeService>().GetAsync(ct);
                var region = focus is { SystemId: > 0 } ? sde.Systems.GetValueOrDefault(focus.SystemId)?.RegionId : from.RegionId;
                if (region is null) return Match(focus!, _data.Now);
                var contracts = await ContractFinder.OpportunitiesAsync(_data.Get<ContractService>(), sde,
                    _data.Get<CharacterDataService>(), _data.Get<MarketService>(), to, region.Value, focus is null ? input.Items : "",
                    focus is null ? OpportunityInput.Optional(input.Maximum, "max price") : null,
                    OpportunityInput.Optional(input.Freight, "freight"), await lookup.TaxAsync(who, ct), who, focus?.ContractId, ct);
                return focus is not null && contracts.Rows.Count == 0 ? Match(focus, _data.Now, contracts.Note)
                    : new(contracts.Rows.Select(Contract).ToArray(), contracts.Coverage);
        }
    }

    private void SetBusy()
    {
        if (_controls is not null) _controls.IsEnabled = !_busy;
        if (_menu.Content is StackPanel menu)
            foreach (var button in menu.Children) button.IsEnabled = !_busy;
        ShowRows();
    }

    private void ShowRows()
    {
        var now = new DateTimeOffset(_data.Now);
        var rows = State.Result?.Rows.Select(row => new QuoteRow(row, row.Cells(now))).ToArray() ?? [];
        State.Table.Show(rows, _error ?? (_busy ? "Loading…" : State.Result is not null ? "No matches"
            : _mode == OpportunityMode.Contracts ? "Search contracts" : "No quotes"), true, showEmptyHeader: true);
        _paintedAt = now;
        UpdateActions();
    }

    private void UpdateActions()
    {
        if (_action is null || _status is null || _ask is null) return;
        var row = Selected;
        if (_opening is { } opening && (_mode != OpportunityMode.Contracts || row?.ContractId != opening.Id))
        {
            CancelOpen();
            _error = _receipt = null;
        }
        var now = new DateTimeOffset(_data.Now);
        var who = _pilot();
        var current = Current(_pilotToken, _pilotId);
        var route = row?.Trip?.CanCheckRoute(who?.CharacterId, now) == true;
        _action.IsEnabled = current && !_busy && _opening is null && (_mode switch
        {
            OpportunityMode.Hubs => row is not null, OpportunityMode.Haul => route, _ => row?.CanOpenContract(who?.CharacterId, now) == true
        });
        ToolTip.SetTip(_action, _mode == OpportunityMode.Contracts ? who?.Name : null);
        _ask.IsVisible = _mode == OpportunityMode.Haul && current && !_busy && route && row?.Trip?.Quote.QuoteId is not null && _data.AssistantConnected;
        _status.Text = _error ?? _receipt ?? (_busy && State.Table.HasRows ? "Loading…" : State.Result?.Coverage ?? "");
        _status.Foreground = _error is not null ? Warn : _receipt is not null ? Good : Dim;
        ShowPlan(row?.Trip);
    }

    private void ShowPlan(HaulTrip? trip)
    {
        if (_mode != OpportunityMode.Haul || _pilot() is not { } owner || !Current(_pilotToken, _pilotId))
        {
            _plan.Content = null;
            _lastPlan = null;
            return;
        }
        var now = _data.Now;
        var board = _data.Computer.Feature<AssistantBoard>();
        var version = (board?.Revision ?? 0, now.Ticks / TimeSpan.TicksPerMinute);
        var reload = _planVersion != version;
        if (reload)
        {
            _planVersion = version;
            _plans = _data.Demo
                ? BoardSample.HaulPlan(_data.Sample, now) is { } demo ? SavedHaulProjection.ForPilot([demo], owner.CharacterId) : []
                : SavedHaulProjection.ForPilot(board?.Results(owner.CharacterId, AssistantBoard.HaulPlan) ?? [], owner.CharacterId);
        }
        if (_previousTrip != trip)
        {
            _previousTrip = trip;
            if (trip is { Quote.Units: { } units }
                && SavedHaulProjection.Match(_plans, owner.CharacterId, new(trip.Origin.Key, trip.Destination.Key, trip.Quote.TypeId, units),
                    trip.Quote.QuoteId) is { } match)
                _planId = match.Result.Id;
        }
        var plan = SelectedPlan ?? _plans.FirstOrDefault();
        if (plan is null)
        {
            _plan.Content = null;
            _lastPlan = null;
            return;
        }
        _planId = plan.Result.Id;
        if (!reload && _lastPlan == plan && _planBusy == _busy) return;
        _lastPlan = plan;
        _planBusy = _busy;

        var choices = _plans.Select(p =>
        {
            var load = p.Result.Draft.HaulRoute!;
            return $"{HubName(TradeHubs.Resolve(load.From))} → {HubName(TradeHubs.Resolve(load.To))} · {load.Units:N0} × {PlanItem(load.TypeId)}";
        }).ToArray();
        var selected = Array.IndexOf(_plans, plan);
        var picker = Picker("Saved haul plans", choices, null, 350, _ => { });
        picker.SelectedIndex = selected;
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex is < 0 || picker.SelectedIndex >= _plans.Length) return;
            _planId = _plans[picker.SelectedIndex].Result.Id;
            ShowPlan(Selected?.Trip);
        };
        var review = BoardControls.Action("Review route", ReviewPlan, height: 28);
        review.Name = "haul-plan-route";
        review.IsEnabled = !_busy;
        var refresh = BoardControls.Action("Refresh quote", () => _run(RefreshPlan), height: 28);
        refresh.Name = "haul-plan-refresh";
        refresh.IsVisible = SavedHaulProjection.CanRefresh(plan);
        refresh.IsEnabled = !_busy;
        var info = Row(Label($"Quote {EveTime.Age(plan.Result.Draft.EvidenceAt.UtcDateTime, now)} · {plan.Result.Actor}", Small, Dim),
            Label(plan.Label ?? "Current", Small, plan.Label is null ? Good : Warn));
        info.Spacing = 16;
        var title = Label("Plans");
        title.Margin = new Thickness(0, 0, 6, 0);
        var card = Card(Row(title, picker, review, refresh), info);
        card.MinHeight = 62;
        info.Margin = new Thickness(0, 4, 0, 0);
        card.Padding = new Thickness(18, 4, 16, 5);
        card.Margin = new Thickness(0, 0, 0, 6);
        _plan.Content = card;
        if (_active && !_data.Demo && reload) ReadPlanNames(owner);
    }

    private string PlanItem(long id) => Selected?.Trip is { } trip && trip.Quote.TypeId == id ? trip.Quote.Item
        : _data.Computer.FollowedPilot.Sde?.Types.GetValueOrDefault(id)?.Name ?? _planNames.GetValueOrDefault(id)
        ?? (_data.Demo ? id == 1 ? "Nanite Repair Paste" : "Shield Failover Report" : $"Type {id}");

    private void ReadPlanNames(StoredCharacter owner)
    {
        var ids = _plans.Select(p => p.Result.Draft.HaulRoute!.TypeId)
            .Where(id => !_planNames.ContainsKey(id) && _data.Computer.FollowedPilot.Sde?.Types.ContainsKey(id) != true && _requestedNames.Add(id)).ToArray();
        if (ids.Length == 0) return;
        var token = _pilotToken;
        _run(async () =>
        {
            try
            {
                var me = _data.Get<CharacterDataService>();
                var names = await CharacterDataService.TryReadAsync(() => me.LookupNamesAsync(owner, ids, token), token);
                if (names is null || !Current(token, owner.CharacterId)) return;
                foreach (var (id, entry) in names.Entries) _planNames[id] = entry.Name;
                _lastPlan = null;
                ShowPlan(Selected?.Trip);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });
    }

    private void ReviewPlan()
    {
        if (!_active || _busy || !Current(_pilotToken, _pilotId)
            || SelectedPlan is not { Result.Draft.HaulRoute: { } load } plan) return;
        if (SavedHaulProjection.Review(plan, _pilot(), Selected?.Trip, PlanItem(load.TypeId), _data.Now) is { } trip)
            _route(trip);
    }

    private async Task RefreshPlan()
    {
        if (_busy || !Current(_pilotToken, _pilotId) || _data.Demo
            || SelectedPlan is not { Result.Draft: { HaulRoute: { } load } draft } plan
            || !SavedHaulProjection.CanRefresh(plan) || draft.PilotId != _pilotId) return;
        var input = State.Input!;
        State.Input = input with { HubsEdited = true, Items = PlanItem(load.TypeId), Origin = HubIndex(TradeHubs.Resolve(load.From)),
            Destination = HubIndex(TradeHubs.Resolve(load.To)), Budget = draft.MaxSpend?.ToString(CultureInfo.CurrentCulture) ?? input.Budget };
        State.Result = null;
        SelectMode(OpportunityMode.Haul);
        await Search(load);
    }

    private string? Question() => _active && !_busy && Current(_pilotToken, _pilotId)
        && Selected?.Trip is { Quote: { QuoteId: { } id, HaulRoute: { } load } } trip && trip.CanCheckRoute(_pilotId, _data.Now)
        ? AssistantQuestions.Haul(trip.PilotId, id, load).Instruction : null;

    private async Task Activate()
    {
        if (!_active || _busy || _opening is not null || !Current(_pilotToken, _pilotId) || Selected is not { } row) return;
        if (_mode == OpportunityMode.Hubs && row is { Origin: { } from, Destination: { } to, Item: { } item })
        {
            var haul = _modes[(int)OpportunityMode.Haul];
            haul.Input = (haul.Input ?? OpportunityInput.For(OpportunityMode.Haul, _data.Computer.FollowedPilot, _pilotId)) with
            {
                HubsEdited = true, Items = item, Origin = HubIndex(from), Destination = HubIndex(to)
            };
            haul.Result = null;
            SelectMode(OpportunityMode.Haul);
            await Search();
        }
        else if (_mode == OpportunityMode.Haul && row.Trip is { } trip && trip.CanCheckRoute(_pilotId, _data.Now))
            _route(trip);
        else if (_mode == OpportunityMode.Contracts && !_data.Demo && _pilot() is { } who && row.CanOpenContract(who.CharacterId, _data.Now))
            await OpenContract(row, who);
    }

    private async Task OpenContract(OpportunityRow row, StoredCharacter who)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_pilotToken);
        var token = request.Token;
        _opening = (row.ContractId!.Value, request);
        _error = _receipt = null;
        UpdateActions();
        try
        {
            if (await _eve.Grant(who, token, Feedback) is not { } grant || !StillSelected() || !row.CanOpenContract(who.CharacterId, _data.Now)) return;
            await ActionTools.OpenContractAsync(_data.Get<CharacterDataService>(), _data.Get<EveSsoService>(), grant, row.ContractId.Value, token);
            if (StillSelected()) _receipt = "Request sent";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ToolRunner.Describe(ex) is not null)
        {
            if (StillSelected()) _error = ex is SsoException or NotLoggedInException ? $"Reconnect {who.Name}" : "Contract unavailable";
        }
        finally
        {
            if (_opening?.Scope == request)
            {
                _opening = null;
                UpdateActions();
            }
        }

        bool StillSelected() => _active && _mode == OpportunityMode.Contracts && Current(token, who.CharacterId)
            && Selected?.ContractId == row.ContractId;

        void Feedback(string? text)
        {
            if (!StillSelected()) return;
            _error = text;
            UpdateActions();
        }
    }

    private void CancelOpen()
    {
        var opening = _opening;
        _opening = null;
        opening?.Scope.Cancel();
    }

    private static int HubIndex(TradeHub hub) => Array.IndexOf(TradeHubs.All, hub);
    private static ContentControl Host() => new() { HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch };
}
