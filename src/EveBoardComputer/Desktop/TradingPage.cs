using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using static EveBoardComputer.Desktop.BoardControls;
using ContractMatch = EveBoardComputer.Computer.ContractWatchFeature.ContractMatch;

namespace EveBoardComputer.Desktop;

internal sealed class TradingPage
{
    private enum Tab { Orders, Opportunities, Performance, Closed }
    private const string AllCharacters = "All trading characters";
    private readonly BoardData _data;
    private readonly CancellationToken _stop;
    private readonly Action<Func<Task>> _run;
    private readonly Action<string?> _feedback;
    private readonly TradingEveActions _eve;
    private readonly OrdersPage _orders;
    private readonly TradingPerformancePage _performance;
    private readonly TradingOpportunitiesPage _opportunities;
    private readonly Grid _main = new() { RowDefinitions = new("49,82,48,*") };
    private readonly ContentControl _header = Host(), _cards = Host(), _tabs = Host(), _body = Host();
    private TradingReview? _review;
    private ClosedTradingOrders? _closed;
    private Tab _tab;
    private int _days = 7;
    private long? _selectedPilot;
    private (long Id, Guid Grant)[] _target = [];
    private long _minute = -1;
    private CancellationTokenSource? _load, _basis, _market;
    private bool _loading, _seenRoster, _editingBasis, _disposed;
    private (long Id, string Name)[]? _shownChoices;
    private long? _shownPickerId;
    private Button? _refresh;
    private ComboBox? _picker;
    internal ContentControl View { get; } = Host();

    internal TradingPage(BoardData data, Action<Func<Task>> run, Window window, Action<string?> feedback, Action<HaulTrip> route,
        CancellationToken stop, bool openExceptions = false, (long Pilot, long Order)? order = null, ContractMatch? contract = null,
        TradingHaulReturn? haul = null)
    {
        _data = data; _stop = stop; _run = run; _feedback = feedback;
        _eve = new(data, window);
        _orders = new(data, run, window, stop, OpenOrderBasis, OpenMarket);
        _orders.SelectionChanged += () => _market?.Cancel();
        _performance = new((gaps, names) => OpenBasis(gaps.Select(g => new LotBasisChoice(g, TradingPerformanceProjection.Name(names, g.TypeId))).ToArray()));
        if (data.Demo) SetSample();
        if (openExceptions)
        {
            _selectedPilot = 0;
            if (data.Demo) _review = TradingSample.Create("exceptions", data.Now).Review;
        }
        if (order is { } lookup)
        {
            _tab = Tab.Orders;
            _selectedPilot = lookup.Pilot;
            if (data.Demo) _review = TradingSample.Create(lookup.Pilot == 2 ? "alt" : "review", data.Now.AddSeconds(-1)).Review;
            _orders.Select((lookup.Pilot, lookup.Order), locate: true, showAll: !data.Demo || lookup.Pilot != 1);
        }
        if (data.Sample == "trading-contract-match") contract = TradingOpportunitySample.Match(data.Now);
        if (contract is not null)
        {
            _selectedPilot = contract.PilotId;
            _tab = Tab.Opportunities;
        }

        if (haul is not null)
        {
            _selectedPilot = haul.PickerPilotId;
            _tab = Tab.Opportunities;
        }
        var mode = haul is not null ? OpportunityMode.Haul : contract is not null ? OpportunityMode.Contracts : data.Sample switch
        {
            "trading-contracts" or "trading-contract-error" or "trading-contract-region-open" => OpportunityMode.Contracts,
            { } sample when sample.StartsWith("trading-haul", StringComparison.Ordinal) => OpportunityMode.Haul,
            _ => OpportunityMode.Hubs
        };
        _opportunities = new(data, window, run, _eve, SinglePilot, route, stop, mode, contract, haul);
        Control[] parts = [_header, _cards, _tabs, _body];
        for (var i = 0; i < parts.Length; i++)
        {
            Grid.SetRow(parts[i], i);
            _main.Children.Add(parts[i]);
        }
        View.Content = _main;
        Draw();
        if (data.Sample == "trading-add-basis" && _review?.Orders.SingleOrDefault(o => o.BasisGap is not null) is { } row)
            OpenOrderBasis(row);
        if (data.Sample == "trading-sale-basis" && _review?.Summary is { } summary)
            OpenBasis(summary.Performance.BasisGaps.Select(g => new LotBasisChoice(g, TradingPerformanceProjection.Name(summary.ItemNames, g.TypeId))).ToArray());
    }

    internal TradingHaulReturn CaptureHaul(HaulTrip trip) => _opportunities.CaptureHaul(_selectedPilot, trip.PilotId);

    internal void Dispose()
    {
        _disposed = true;
        _load?.Cancel();
        _market?.Cancel();
        EndBasis();
        _opportunities.Dispose();
    }

    internal void Refresh()
    {
        if (_disposed || _stop.IsCancellationRequested) return;
        var target = TargetKey(Target()).ToArray();
        var changed = !_seenRoster || !_target.SequenceEqual(target);
        if (changed)
        {
            if (_seenRoster)
            {
                _review = null;
                _closed = null;
                if (!_target.Select(p => p.Id).SequenceEqual(target.Select(p => p.Id)))
                {
                    _market?.Cancel();
                    if (!_orders.IsLocating) _orders.Select(null);
                }
                _performance.ResetSelection();
                if (_editingBasis) CloseBasis();
            }
            _target = target;
            _seenRoster = true;
        }

        _opportunities.Refresh();
        if (!_data.Demo && !_editingBasis && (changed || !_loading && _review?.Summary?.Performance.Until < _data.Now.Date))
        {
            _run(Load);
            return;
        }

        var now = _data.Now;
        var minute = now.Ticks / TimeSpan.TicksPerMinute;
        if (changed || minute != _minute || _tab == Tab.Orders && _orders.BookExpired(now))
        {
            _minute = minute;
            Draw();
        }
    }

    private IReadOnlyList<StoredCharacter> Roster() => _data.Demo ? _data.Pilots :
        PositionFeature.TradingPilots(_data.Pilots, _data.Computer.Config);

    private StoredCharacter? SinglePilot() => _selectedPilot switch
    {
        null => _data.Demo ? _data.Pilot : PositionFeature.PickCharacter(_data.Pilots, _data.Computer.Config),
        0 => null,
        long id => Roster().FirstOrDefault(c => c.CharacterId == id)
            ?? _data.Pilots.FirstOrDefault(c => c.CharacterId == id)
    };

    private IReadOnlyList<StoredCharacter> Target() => _selectedPilot == 0 ? Roster() : SinglePilot() is { } pilot ? [pilot] : [];

    private static IEnumerable<(long Id, Guid Grant)> TargetKey(IEnumerable<StoredCharacter> pilots) =>
        pilots.Select(p => (p.CharacterId, p.GrantId));

    private void SetSample()
    {
        var state = _data.Sample switch
        {
            "trading-all" or "trading-orders-wide" or "trading-orders-minimum" or "trading-pilot-picker-open" => "all",
            "trading-ship-orders" => "exceptions",
            "trading-buy" or "trading-buy-ask" => "buy",
            "trading-missing-basis" or "trading-add-basis" => "basis",
            "trading-ownership" => "ownership",
            "trading-unchecked" => "unchecked",
            "trading-empty" or "trading-signed-out" => "empty",
            "trading-alt" or "timers-order-alt" => "alt",
            "trading-performance" => "performance",
            "trading-partial" or "trading-sale-basis" => "partial",
            "trading-performance-scroll" => "scroll",
            "trading-missing-journal" => "journal",
            "trading-closed" => "closed",
            _ => "review"
        };
        _tab = state switch
        {
            "performance" or "partial" or "scroll" or "journal" => Tab.Performance,
            "closed" => Tab.Closed,
            _ => _data.Sample is "trading-hubs" or "trading-contracts" or "trading-contract-error" or "trading-contract-region-open" or "trading-contract-match"
                || _data.Sample!.StartsWith("trading-haul", StringComparison.Ordinal) ? Tab.Opportunities : Tab.Orders
        };
        (_review, _closed) = TradingSample.Create(state, _data.Now);
        _selectedPilot = state is "all" or "exceptions" ? 0 : state == "alt" ? 2 : null;
        _orders.Select(state switch { "buy" => (1, 2), "basis" => (1, 10), "all" or "alt" => (2, 6), _ => (1, 1) });
        _orders.SetFilter(state is "all" or "alt");
    }

    private async Task Load()
    {
        if (_stop.IsCancellationRequested || _editingBasis) return;
        if (_data.Demo) { Draw(); return; }
        _load?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_stop);
        _load = request;
        var ct = request.Token;
        var target = Target();
        var grants = TargetKey(target).ToArray();
        var days = _days;
        var closed = _tab == Tab.Closed;
        var selectedOrder = _orders.SelectedOrderId;
        _loading = target.Count > 0;
        Draw();
        try
        {
            if (target.Count == 0) return;
            var service = _data.Get<TradingOrderService>();
            var review = await Task.Run(() => service.ReviewAsync(target, ct, includeSummary: true, focusOrderId: selectedOrder, days: days), ct);
            if (!Current()) return;
            if (_review is not null)
            {
                var previous = _review.Orders.ToDictionary(o => (o.PilotId, o.OrderId));
                review = review with { Orders = review.Orders.Select(o => o.Coverage == TradingBookCoverage.Unavailable
                    && previous.GetValueOrDefault((o.PilotId, o.OrderId))?.BookAt is { } at
                    ? o with { Coverage = TradingBookCoverage.Stale, BookAt = at } : o).ToArray() };
            }
            _review = review;
            if (closed)
            {
                var result = await Task.Run(() => service.GetClosedAsync(target, ct), ct);
                if (Current()) _closed = result;
            }
            else _closed = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ToolRunner.Describe(ex) is not null)
        {
            if (Current()) _feedback(closed ? "Closed orders unavailable" : "Trading data unavailable");
        }
        finally
        {
            if (_load == request)
            {
                _load = null;
                _loading = false;
                if (Current()) Draw();
            }
        }

        bool Current() => !ct.IsCancellationRequested && grants.SequenceEqual(TargetKey(Target()));
    }

    private void Draw()
    {
        if (_editingBasis || _disposed) return;
        DrawHeader();
        var header = TradingHeaderProjection.Build(_review?.Summary, _data.Now, _days);
        _cards.Content = TradingHeader.Cards(header, _days);
        var target = Target();
        var connect = target.Count == 0 && (!_orders.IsLocating || _data.Pilots.Count == 0) ? BoardControls.Action(BoardSignIn.ConnectLabel, () => _run(async () =>
        {
            if (await _eve.Connect(_stop, _feedback)) Refresh();
        })) : null;
        switch (_tab)
        {
            case Tab.Orders:
                _orders.Show(_review, _selectedPilot == 0, _loading || _market is not null, connect);
                _body.Content = _orders.View;
                break;
            case Tab.Opportunities:
                _body.Content = _opportunities.View;
                break;
            default:
                _performance.Show(_tab == Tab.Closed, header.Performance, _review?.Summary?.ItemNames, _closed, _loading, connect);
                _body.Content = _performance.View;
                break;
        }
        DrawTabs();
        _opportunities.SetActive(_tab == Tab.Opportunities);
    }

    private void DrawHeader()
    {
        var followed = _data.Demo ? _data.Pilot : PositionFeature.PickCharacter(_data.Pilots, _data.Computer.Config);
        var options = new List<(long Id, string Name)> { (followed?.CharacterId ?? -1, followed?.Name ?? "No pilot") };
        if (followed is not null || Roster().Count > 0)
            options.AddRange(new[] { (0L, AllCharacters) }.Concat(Roster().Where(c => c.CharacterId != followed?.CharacterId)
                .Select(c => (c.CharacterId, c.Name))));
        if (_selectedPilot is > 0 and var id && options.All(choice => choice.Id != id))
            options.Add((id, SinglePilot()?.Name ?? "Unavailable"));
        var selected = _selectedPilot ?? options[0].Id;
        if (_picker is null || _shownPickerId != selected || _shownChoices?.SequenceEqual(options) != true)
        {
            _shownChoices = options.ToArray();
            _shownPickerId = selected;
            _picker = Picker("Trading character", options.Select(c => c.Name).ToArray(),
                options.First(c => c.Id == selected).Name, 182, _ => { });
            var picker = _picker;
            picker.VerticalAlignment = VerticalAlignment.Center;
            picker.Resources["ComboBoxBackgroundDisabled"] = Surface;
            picker.Resources["ComboBoxBorderBrushDisabled"] = Edge;
            picker.Resources["ComboBoxForegroundDisabled"] = Dim;
            picker.SelectionChanged += (_, _) =>
            {
                if (ReferenceEquals(picker, _picker) && picker.SelectedIndex >= 0)
                    ChoosePilot(options[picker.SelectedIndex].Id, followed?.CharacterId);
            };
            _refresh = BoardControls.Action("Refresh", () => _run(Load));
            _header.VerticalContentAlignment = VerticalAlignment.Center;
            var heading = Heading("Trading", true);
            heading.Margin = new Thickness(6, 0, 0, 0);
            _header.Content = Cells("*,Auto", heading, Row(_picker, _refresh));
        }
        _picker.IsEnabled = followed is not null || options.Count > 1;
        _refresh!.IsVisible = _tab != Tab.Opportunities;
        _refresh.IsEnabled = !_loading && Target().Count != 0;
    }

    private void ChoosePilot(long id, long? followedId)
    {
        var selected = id == followedId ? (long?)null : id;
        if (id < 0 || selected == _selectedPilot) return;
        _selectedPilot = selected;
        _market?.Cancel();
        _feedback(null);
        _opportunities.Refresh();
        if (_data.Demo)
        {
            var sample = id == 0 ? "all" : id == 2 ? "alt" : "review";
            (_review, _closed) = TradingSample.Create(sample, _data.Now);
            _orders.Select(null);
            _performance.ResetSelection();
            _target = TargetKey(Target()).ToArray();
            Draw();
        }
        else Refresh();
    }

    private void DrawTabs()
    {
        var tabs = Row(TabButton("Orders", _tab == Tab.Orders, () => SelectTab(Tab.Orders)),
            TabButton("Opportunities", _tab == Tab.Opportunities, () => SelectTab(Tab.Opportunities)),
            TabButton("Performance", _tab is Tab.Performance or Tab.Closed, () => SelectTab(Tab.Performance)));
        tabs.Spacing = 4;
        var checkedAt = OrderCheck();
        if (_tab == Tab.Orders && !_loading && _orders.IsLocating && _review?.Orders.Count > 0)
            tabs.Children.Add(Label("Order unavailable", Small, Warn));
        else if (_tab == Tab.Orders && checkedAt.Length > 0) tabs.Children.Add(Label(checkedAt, Small, Dim));
        var filters = _tab switch
        {
            Tab.Orders => Row(TabButton("Needs review", !_orders.AllOrders, () => FilterOrders(false)),
                TabButton("All orders", _orders.AllOrders, () => FilterOrders(true))),
            Tab.Performance => Row(TabButton("Trades", true, () => SelectTab(Tab.Performance)),
                TabButton("Closed orders", false, () => SelectTab(Tab.Closed)), Period("7 d", 7), Period("30 d", 30)),
            Tab.Closed => Row(TabButton("Trades", false, () => SelectTab(Tab.Performance)),
                TabButton("Closed orders", true, () => SelectTab(Tab.Closed)), Label("90 d", Small, Dim)),
            _ => Row()
        };
        filters.Spacing = 4;
        var row = Cells("*,Auto", tabs, filters);
        row.Margin = new Thickness(0, 11, 0, 4);
        _tabs.VerticalContentAlignment = VerticalAlignment.Top;
        _tabs.Content = row;

        Button Period(string title, int days)
        {
            var button = TabButton(title, _days == days, () => { if (_days != days) { _days = days; _run(Load); } });
            if (days == 7) button.Margin = new Thickness(10, 0, 0, 0);
            return button;
        }
    }

    private string OrderCheck()
    {
        if (_tab != Tab.Orders || _data.Pilots.Count == 0) return "";
        if (_loading && _review is not null) return "Refreshing…";
        if (_review?.UnavailablePilots.Count > 0 && _review.Orders.Count > 0) return "Partial pilot data";
        var ids = Target().Select(p => p.CharacterId).ToHashSet();
        var checks = _data.Orders.Where(p => ids.Contains(p.PilotId)).ToArray();
        if (checks.Length == 0) return "";
        var last = checks.All(c => c.LastSuccess.HasValue) ? checks.Min(c => c.LastSuccess) : null;
        if (checks.Any(c => c.State == "stale")) return last is { } at ? $"Stale · {EveTime.Age(at, _data.Now)}" : "Stale";
        if (checks.Any(c => c.State == "unavailable")) return "Unavailable";
        if (checks.Length != ids.Count || checks.Any(c => c.State == "pending")) return "Pending";
        return checks.All(c => c.State == "ready") && last is { } time ? EveTime.Clock(time) : "Partial check";
    }

    private void SelectTab(Tab tab)
    {
        if (_tab == tab) return;
        _tab = tab;
        _market?.Cancel();
        _feedback(null);
        Draw();
        if (tab == Tab.Closed && _closed is null) _run(Load);
    }

    private void FilterOrders(bool all)
    {
        _orders.SetFilter(all);
        DrawTabs();
    }

    private void OpenOrderBasis(TradingOrderReview row)
    {
        if (row.BasisGap is { } gap) OpenBasis([new(gap, row.Item)]);
    }

    private void OpenBasis(LotBasisChoice[] lots)
    {
        if (_loading || _stop.IsCancellationRequested || lots.Length == 0) return;
        _editingBasis = true;
        _market?.Cancel();
        _basis = CancellationTokenSource.CreateLinkedTokenSource(_stop);
        _opportunities.SetActive(false);
        _feedback(null);
        View.Content = LotBasisPage.Create(lots, _data, _run, _basis.Token, CloseBasis, error =>
        {
            CloseBasis();
            _feedback(error);
            _run(Load);
        });
    }

    private void EndBasis()
    {
        _basis?.Cancel();
        _basis?.Dispose();
        _basis = null;
    }

    private void CloseBasis()
    {
        EndBasis();
        _editingBasis = false;
        View.Content = _main;
        Draw();
    }

    private async Task OpenMarket(TradingOrderReview row)
    {
        if (_loading || _market is not null || _data.Demo) return;
        var owner = Target().FirstOrDefault(c => c.CharacterId == row.PilotId);
        if (owner is null || _orders.SelectedKey != (row.PilotId, row.OrderId)) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_stop);
        _market = request;
        var stop = request.Token;
        Draw();
        try
        {
            if (await _eve.Grant(owner, stop, Feedback) is not { } grant || !Current()) return;
            await ActionTools.OpenMarketAsync(_data.Get<CharacterDataService>(), _data.Get<EveSsoService>(), grant, row.TypeId, stop);
            Feedback("Request sent");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ToolRunner.Describe(ex) is not null)
        {
            Feedback(ex is SsoException or NotLoggedInException ? $"Reconnect {row.Pilot}" : "Market window unavailable");
        }
        finally
        {
            _market = null;
            if (!_stop.IsCancellationRequested) Draw();
        }

        bool Current() => !stop.IsCancellationRequested && _tab == Tab.Orders
            && Target().Any(c => c.CharacterId == row.PilotId) && _orders.SelectedKey == (row.PilotId, row.OrderId);
        void Feedback(string? text) { if (Current()) _feedback(text); }
    }

    private static Button TabButton(string title, bool selected, Action action)
        => BoardControls.Action(title, action, selected, 29);

    private static ContentControl Host() => new() { HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Stretch };
}
