using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed class OrdersPage
{
    private const string Widths = "128*,135*,108*,110*,91*,111*";
    private readonly BoardData _data;
    private readonly Action<Func<Task>> _run;
    private readonly Window _window;
    private readonly CancellationToken _stop;
    private readonly WholeRowListBox _list = new() { Background = Surface, Padding = new(0), BorderThickness = new(0),
        VerticalAlignment = VerticalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Grid _area = new() { Background = Surface, RowDefinitions = new("32,*") };
    private readonly Border _slot = new();
    private readonly ContentControl _footer = new(), _header = new(), _summary = new(), _tabs = new();
    private readonly TextBlock _empty = Label("", Subtitle);
    private readonly Button _connect;
    private readonly Dictionary<(long, long), decimal> _exits = [];
    private TradingReview? _review;
    private (long, long)? _selected;
    private string? _pilot, _target;
    private bool _allOrders, _loading, _updating;
    private bool _locatingOrder;
    private long? _linkedPilot;
    private long _minute = -1;
    internal Grid View { get; } = new() { RowDefinitions = new("49,82,48,*,96") };

    internal OrdersPage(BoardData data, Action<Func<Task>> run, Window window, CancellationToken stop, bool openExceptions = false, (long Pilot, long Order)? linked = null)
    {
        _data = data; _run = run; _window = window; _stop = stop;
        var sample = data.Sample switch
        {
            "trading-all" or "trading-orders-wide" or "trading-orders-minimum" or "trading-pilot-picker-open" => "all",
            "trading-ship-orders" => "exceptions", "trading-buy" or "trading-buy-ask" => "buy",
            "trading-missing-basis" => "basis", "trading-ownership" => "ownership", "trading-unchecked" => "unchecked",
            "trading-empty" or "trading-signed-out" => "empty", "trading-alt" or "timers-order-alt" => "alt", _ => "review"
        };
        var exceptions = openExceptions ? data.Orders.SelectMany(o => o.Items).ToArray() : [];
        if (openExceptions) sample = exceptions.Length == 1 ? exceptions[0].PilotId == 2 ? "alt" : "review" : "exceptions";
        if (data.Demo && linked is { } demoLink) sample = demoLink.Pilot == 2 ? "alt" : "review";
        if (data.Demo)
        {
            // The observed order predates the drill-down render by one second.
            var observed = linked is null ? data.Now : data.Now.AddSeconds(-1);
            _review = TradingSample.Create(sample, observed).Review;
            _pilot = sample is "all" or "exceptions" ? "All trading characters" : sample == "alt" ? "Demo Trader" : "Demo Pilot";
            _allOrders = sample is "all" or "alt";
            _selected = sample switch { "buy" => (1, 2), "basis" => (1, 10), "all" or "alt" => (2, 6), _ => (1, 1) };
            _exits[(1, 2)] = 104; _exits[(2, 6)] = 43000;
        }
        if (openExceptions)
        {
            _pilot = exceptions.Length == 1 ? exceptions[0].Pilot : "All trading characters";
            _allOrders = exceptions.Length == 1;
            _selected = exceptions.Length == 1 ? (exceptions[0].PilotId, exceptions[0].OrderId) : null;
        }
        if (linked is { } order)
        {
            _linkedPilot = order.Pilot;
            _selected = order;
            _allOrders = !data.Demo || order.Pilot != 1;
            _locatingOrder = true;
        }
        _connect = BoardControls.Action("Connect EVE", () => run(async () =>
        {
            if (data.Demo) return;
            var login = await Task.Run(data.Get<EveSsoService>().BeginLogin, stop);
            if (!login.BrowserOpened && window.Clipboard is { } clipboard) await clipboard.SetTextAsync(login.Url);
            await login.Completion.WaitAsync(stop);
            await data.Roster.RefreshAsync(true);
            if (!stop.IsCancellationRequested) Refresh();
        }));
        _connect.HorizontalAlignment = HorizontalAlignment.Center;
        ConfigureList();
        _slot.Child = _list;
        _list.VerticalAlignment = VerticalAlignment.Top;
        _slot.SizeChanged += (_, _) => SizeViewport();
        Grid.SetRow(_slot, 1); _area.Children.Add(_slot);
        _empty.HorizontalAlignment = HorizontalAlignment.Center; _empty.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRow(_empty, 1); _area.Children.Add(_empty);
        Grid.SetRow(_connect, 1); _area.Children.Add(_connect);
        Control[] rows = [_header, _summary, _tabs, _area, _footer];
        for (int i = 0; i < rows.Length; i++)
        {
            Grid.SetRow(rows[i], i); View.Children.Add(rows[i]);
            if (rows[i] is ContentControl host) host.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        }
        Draw();
    }

    private void ConfigureList()
    {

        var style = new Style(s => s.OfType<ListBoxItem>());
        style.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Back));
        style.Setters.Add(new Setter(TemplatedControl.MarginProperty, new Thickness(0)));
        style.Setters.Add(new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        _list.Styles.Add(style);
        _list.ItemTemplate = new FuncDataTemplate<OrderProjection>((item, _) => item is null ? null : BuildRow(item));
        _list.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            _selected = (_list.SelectedItem as OrderProjection)?.Key;
            _locatingOrder = false;
            Footer();
        };
    }

    private Border BuildRow(OrderProjection order)
    {
        var cells = order.Cells.Select((cell, i) =>
        {
            var top = Label(cell.Top, Body, Tone(cell.Tone));
            var bottom = Label(cell.Bottom ?? "", Small, Tone(cell.SecondaryTone, Dim));
            if (i >= 3) top.TextAlignment = bottom.TextAlignment = TextAlignment.Right;
            var contents = Column(top);
            if (!string.IsNullOrEmpty(cell.Bottom)) contents.Children.Add(bottom);
            contents.VerticalAlignment = VerticalAlignment.Center;
            return (Control)new Border { Child = contents, Padding = new Thickness(8, 0, i == 0 ? 16 : 8, 0) };
        }).ToArray();
        return new Border { MinHeight = PilotName == "All trading characters" ? 42 : 74,
            Padding = new Thickness(0, 4), BorderBrush = Edge, BorderThickness = new Thickness(0, 0, 0, 1),
            Child = Cells(Widths, cells) };
    }

    private static IBrush Tone(string? name, IBrush? fallback = null) => name switch
    { "gold" => Gold, "good" => Good, "bad" => Bad, "warn" => Warn, "cyan" => Cyan, _ => fallback ?? Ink };

    internal void Refresh()
    {
        var target = LoadContext();
        if (!_data.Demo && !_loading && _target != target)
        {
            _target = target;
            if (_pilot is not null && _pilot != "All trading characters" && !TradingRoster().Any(p => p.Name == _pilot)) _pilot = null;
            _review = null;
            _run(Load);
        }
        var minute = _data.Now.Ticks / TimeSpan.TicksPerMinute;
        if (_minute != minute) { _minute = minute; Draw(); }
    }

    private IReadOnlyList<StoredCharacter> TradingRoster() => _data.Demo ? _data.Pilots
        : PositionFeature.TradingPilots(_data.Pilots, _data.Computer.Config);
    private string? PilotName => _linkedPilot is { } id
        ? _data.Pilots.FirstOrDefault(p => p.CharacterId == id)?.Name ?? "No pilot"
        : _pilot ?? _data.Pilot?.Name;
    private string LoadContext() => string.Join('|', TradingRoster().Select(p => p.GrantId))
        + $":{_data.Pilot?.GrantId}:{_linkedPilot}:{PilotName}";

    private async Task Load()
    {
        if (_loading) return;
        _loading = true;
        var context = LoadContext();
        try
        {
            Draw();
            var pilots = _linkedPilot is { } linked
                ? _data.Pilots.Where(p => p.CharacterId == linked).ToArray()
                : PilotName == "All trading characters" ? TradingRoster() : _data.Pilots.Where(p => p.Name == PilotName).ToArray();
            var focusOrderId = _selected?.Item2;
            var review = pilots.Count == 0 ? null : await Task.Run(() => _data.Get<TradingOrderService>().ReviewAsync(pilots, _stop, includeSummary: true, focusOrderId: focusOrderId, days: 7), _stop);
            if (_stop.IsCancellationRequested || LoadContext() != context) return;
            if (review is not null && _review is not null)
            {
                var previous = _review.Orders.ToDictionary(o => (o.PilotId, o.OrderId));
                review = review with { Orders = review.Orders.Select(o => o.Coverage == TradingBookCoverage.Unavailable
                    && previous.GetValueOrDefault((o.PilotId, o.OrderId))?.BookAt is { } at
                    ? o with { Coverage = TradingBookCoverage.Stale, BookAt = at } : o).ToArray() };
            }
            _review = review;
        }
        finally { _loading = false; if (!_stop.IsCancellationRequested) Draw(); }
    }

    private void Draw()
    {
        var roster = TradingRoster();
        var choices = new[] { _data.Pilot?.Name ?? "No pilot", "All trading characters" }.Concat(roster.Select(p => p.Name)).Distinct().ToArray();
        var picker = Picker("Trading character", choices, PilotName, 182, name =>
        {
            if (name == "No pilot" || _loading || PilotName == name) return;
            _linkedPilot = null; _locatingOrder = false;
            _pilot = name; _selected = null;
            if (_data.Demo) Draw(); else { _review = null; _run(Load); }
        });
        if (roster.Count == 0) { picker.ItemsSource = new[] { "No pilot" }; picker.SelectedIndex = 0; }
        picker.IsEnabled = !_loading && roster.Count > 0;
        var refresh = BoardControls.Action("Refresh", () => { if (!_data.Demo) _run(Load); });
        refresh.IsEnabled = !_loading && roster.Count > 0;
        picker.VerticalAlignment = VerticalAlignment.Center;
        _header.VerticalContentAlignment = VerticalAlignment.Center;
        _header.Content = Cells("*,Auto", Heading("Trading", true), Row(picker, refresh));
        var summary = _review?.Summary;
        var perf = summary?.Performance.Until == _data.Now.Date ? summary.Performance : null;
        var stale = _data.Now - summary?.WorthAt > TimeSpan.FromHours(2);
        _summary.Content = Cells("*,6,*,6,*,6,*", Summary("Wallet", OrderProjection.Isk(summary?.Wallet), "Buy escrow  " + OrderProjection.Isk(summary?.BuyEscrow)),
            new Border(), Summary("Net realized P&L", OrderProjection.Isk(perf?.Net), perf is null ? "" : $"{perf.From:MMM d}–{perf.Until.AddDays(-1):MMM d}", Profit(perf?.Net)),
            new Border(), Summary("Profit / day", OrderProjection.Isk(perf?.PerDay), perf?.PerDay is null ? "" : "7 days", Profit(perf?.PerDay)),
            new Border(), Summary("Est. net worth", OrderProjection.Isk(stale ? null : (decimal?)summary?.NetWorth),
                stale ? $"Stale · {EveTime.Age(summary!.WorthAt!.Value, _data.Now)}" : "", points: summary?.WorthByDay));
        var tabs = Row(Tab("Orders", true, () => Filter(_allOrders)), Tab("Opportunities", false), Tab("Performance", false));
        tabs.Spacing = 4;
        var checks = _data.Orders.Where(p => PilotName == "All trading characters" || p.Pilot == PilotName).ToArray();
        if (checks.Length > 0 && roster.Count > 0) tabs.Children.Add(Label(_loading ? "Refreshing…" : checks.All(c => c.State == "ready" && c.LastSuccess.HasValue)
            ? EveTime.Clock(checks.Min(c => c.LastSuccess!.Value)) : "Partial check", Small, Dim));
        var filters = Row(Tab("Needs review", !_allOrders, () => Filter(false)), Tab("All orders", _allOrders, () => Filter(true)));
        filters.Spacing = 4;
        if (_locatingOrder && !_loading && _review is { } reviewed && !reviewed.Orders.Any(o => (o.PilotId, o.OrderId) == _selected))
            tabs.Children.Add(Label("Order unavailable", Small, Warn));
        _tabs.Content = Cells("*,Auto", tabs, filters);
        var headers = new[] { "Item / side", PilotName == "All trading characters" ? "Station / pilot" : "Station", "Status", "Price / rival", "Qty / expiry", "Decision / price" };
        if (_area.Children.Count > 3) _area.Children.RemoveAt(3);
        _area.Children.Add(Cells(Widths, headers.Select((s, i) => { var label = Label(s, Small, Dim);
            label.Margin = new Thickness(8, 0); if (i >= 3) label.TextAlignment = TextAlignment.Right; return (Control)label; }).ToArray()));
        ShowRows();
    }

    private void Filter(bool all) { _allOrders = all; Draw(); }
    private static Button Tab(string title, bool selected, Action? action = null)
        => BoardControls.Action(title, action, selected, 29);

    private void ShowRows()
    {
        var now = _data.Now;
        var rows = TradingOrderService.Sort(_review?.Orders ?? [], now)
            .Where(o => (_allOrders || TradingOrderService.NeedsReview(o, now)) && (PilotName == "All trading characters" || o.Pilot == PilotName))
            .Select(o => OrderProjection.Build(o, now, PilotName == "All trading characters", _exits.TryGetValue((o.PilotId, o.OrderId), out var price) ? price : null)).ToArray();
        var scroll = _list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var offset = scroll?.Offset;
        _updating = true;
        _list.ItemsSource = rows;
        _list.SelectedItem = rows.FirstOrDefault(r => r.Key == _selected) ?? (_locatingOrder ? null : rows.FirstOrDefault());
        if (_review is not null && !_locatingOrder) _selected = (_list.SelectedItem as OrderProjection)?.Key;
        _updating = false;
        if (_locatingOrder && _list.SelectedItem is { } order) _list.ScrollIntoView(order);
        else if (scroll is not null && offset.HasValue) scroll.Offset = offset.Value;
        _empty.Text = _loading ? "Loading orders…" : _locatingOrder ? "Order unavailable" : _data.Pilots.Count == 0 ? "Connect EVE" : _review?.UnavailablePilots.Count > 0
            ? "Orders unavailable" : _review?.Orders.Count > 0 ? "No orders need review" : "No open orders";
        _connect.IsVisible = !_loading && _data.Pilots.Count == 0;
        _empty.IsVisible = rows.Length == 0 && !_connect.IsVisible;
        _area.Children[3].IsVisible = rows.Length > 0;
        _area.RowDefinitions[0].Height = new GridLength(rows.Length == 0 ? 0 : 32);
        View.RowDefinitions[4].Height = new GridLength(96);
        SizeViewport();
        Footer();
    }


    private void SizeViewport()
    {
        // Single-pilot station names normally take three lines. Align the last slot before bringing selection into view.
        var space = _slot.Bounds.Height;
        _list.Height = PilotName == "All trading characters" ? space : Math.Floor(space / 74) * 74;
    }

    private void Footer()
    {
        if (_list.SelectedItem is not OrderProjection item) { _footer.Content = null; return; }
        var row = item.Order;
        string[] titles = ["Units ahead", "Your fills · 7 d", "Est. relist fee", "Est. profit after relist"];
        var facts = Cells("*,*,*,*", titles.Select((t, i) => (Control)new Border { Padding = new Thickness(8, 4),
            Background = Surface, Child = Column(Label(t, Small, Dim), Label(item.Facts[i], Body, i == 3 ? Profit(item.Quote.ProfitAfterRelist) : Ink)) }).ToArray());
        facts.Height = 50;
        var buttons = Row(BoardControls.Action("Open market in EVE", () => _run(() => OpenMarket(row)), height: 32),
            BoardControls.Action("Copy price", item.Quote.Price is { } price ? () => _run(() =>
                _window.Clipboard!.SetTextAsync(price.ToString("0.00", CultureInfo.InvariantCulture))) : null, height: 32));
        if (row.BasisGap is not null) buttons.Children.Add(BoardControls.Action("Add lot basis", null, height: 32));
        if (row is { Buy: true, Beaten: true, Fees: not null, Coverage: TradingBookCoverage.Complete })
        {
            buttons.Children.Add(Label("Exit price · ISK", Small, Dim));
            var exit = Input("—", _exits.TryGetValue(item.Key, out var value) ? value.ToString("#,0.##") : "");
            exit.Width = 110;
            // Commit on leaving the editor so recalculation preserves the caret while typing.
            exit.LostFocus += (_, _) =>
            {
                if (_stop.IsCancellationRequested) return;
                if (decimal.TryParse(exit.Text, out var n) && n > 0)
                {
                    if (_exits.TryGetValue(item.Key, out var previous) && previous == n) return;
                    _exits[item.Key] = n;
                }
                else if (!_exits.Remove(item.Key)) return;
                if (!_stop.IsCancellationRequested && _selected == item.Key) ShowRows();
            };
            buttons.Children.Add(exit);
        }
        if (_data.AssistantConnected)
            buttons.Children.Add(QuestionActions.Create(_window, _run, () => AssistantQuestions.Order(row.PilotId, row.OrderId).Instruction));
        buttons.Margin = new Thickness(0, 5, 0, 0);
        var footer = Column(facts, buttons);
        footer.Margin = new Thickness(0, 4, 0, 0);
        _footer.Content = footer;
    }

    private async Task OpenMarket(TradingOrderReview row)
    {
        if (_data.Demo) return;
        var me = _data.Get<CharacterDataService>();
        var sso = _data.Get<EveSsoService>();
        var pilot = me.RequireCharacter(row.PilotId);
        if (!pilot.Scopes.Contains(ActionTools.OpenWindowScope))
        {
            var grant = await Task.Run(() => sso.BeginLogin(pilot.CharacterId, pilot.Scopes.Append(ActionTools.OpenWindowScope)), _stop);
            if (!(await grant.Completion.WaitAsync(_stop)).Success) return;
        }
        await ActionTools.OpenMarketAsync(me, sso, me.RequireCharacter(row.PilotId), row.TypeId, _stop);
    }

    private static IBrush Profit(decimal? value) => value switch { > 0 => Good, < 0 => Bad, _ => Ink };

    private static Control Summary(string label, string value, string note, IBrush? tone = null, IReadOnlyList<double?>? points = null)
    {
        var column = Column(Label(label, Small, Dim), Label(value, Subtitle, tone), Label(note, Small, Dim));
        column.Spacing = 5;
        if (points?.OfType<double>().Any() == true && note.Length == 0)
            column.Children[2] = new WorthTrend(points) { Height = 16 };
        return new Border { Background = Surface, Padding = new Thickness(10, 8), Child = column };
    }

    private sealed class WorthTrend(IReadOnlyList<double?> points) : Control
    {
        public override void Render(DrawingContext context)
        {
            var values = points.OfType<double>().ToArray();
            var pen = new Pen(Cyan, 1);
            Point? last = null;
            for (var i = 0; i < points.Count; i++)
            {
                if (points[i] is not { } n) { last = null; continue; }
                var current = new Point(2 + (Bounds.Width - 4) * i / Math.Max(1, points.Count - 1),
                    Bounds.Height - 2 - (Bounds.Height - 4) * (n - values.Min()) / Math.Max(1, values.Max() - values.Min()));
                if (last is { } start) context.DrawLine(pen, start, current);
                last = current;
            }
        }
    }
}
