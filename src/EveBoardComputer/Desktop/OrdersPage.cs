using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
    private readonly Action<TradingOrderReview> _editBasis;
    private readonly Func<TradingOrderReview, Task> _openMarket;
    private readonly Window _window;
    private readonly CancellationToken _stop;
    private readonly WholeRowListBox _list = new() { Background = Surface, Padding = new(0), BorderThickness = new(0),
        VerticalAlignment = VerticalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Grid _area = new() { Background = Surface, RowDefinitions = new("32,*") };
    private readonly Border _slot = new(), _head = new();
    private readonly ContentControl _footer = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock _empty = Label("", Subtitle);
    private readonly ContentControl _connect = new() { HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center };
    private readonly Dictionary<(long, long), decimal> _exits = [];
    private TradingReview? _review;
    private DateTimeOffset _paintedAt;
    private (long, long)? _selected;
    private bool _allPilots, _loading, _updating, _locating;
    private bool _allOrders;
    internal Grid View { get; } = new() { RowDefinitions = new("*,96") };
    internal event Action? SelectionChanged;
    internal (long, long)? SelectedKey => (_list.SelectedItem as OrderProjection)?.Key;
    internal long? SelectedOrderId => _selected?.Item2;
    internal bool AllOrders => _allOrders;
    internal bool IsLocating => _locating;

    internal OrdersPage(BoardData data, Action<Func<Task>> run, Window window, CancellationToken stop,
        Action<TradingOrderReview> editBasis, Func<TradingOrderReview, Task> openMarket)
    {
        _data = data; _run = run; _window = window; _stop = stop;
        _editBasis = editBasis; _openMarket = openMarket;
        if (data.Demo)
        {
            _exits[(1, 2)] = 104; _exits[(2, 6)] = 43000;
        }
        ConfigureList();
        _slot.Child = _list;
        _list.VerticalAlignment = VerticalAlignment.Top;
        _slot.SizeChanged += (_, _) => SizeViewport();
        _area.Children.Add(_head);
        Grid.SetRow(_slot, 1); _area.Children.Add(_slot);
        _empty.HorizontalAlignment = HorizontalAlignment.Center; _empty.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRow(_empty, 1); _area.Children.Add(_empty);
        Grid.SetRow(_connect, 1); _area.Children.Add(_connect);
        Grid.SetRow(_footer, 1);
        View.Children.AddRange([_area, _footer]);
    }

    internal void Select((long, long)? order, bool locate = false, bool showAll = true)
    {
        SetSelection(order);
        _locating = locate;
        if (locate) _allOrders = showAll;
    }

    private void SetSelection((long, long)? order)
    {
        if (_selected == order) return;
        _selected = order;
        SelectionChanged?.Invoke();
    }

    internal void SetFilter(bool all)
    {
        _allOrders = all;
        ShowRows();
    }

    private void ConfigureList()
    {

        Avalonia.Automation.AutomationProperties.SetName(_list, "Open orders");
        TradingRowStyle.Apply(_list);
        _list.ItemTemplate = new FuncDataTemplate<OrderProjection>((item, _) => item is null ? null : BuildRow(item));
        _list.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            SetSelection((_list.SelectedItem as OrderProjection)?.Key);
            _locating = false;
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
            var border = new Border { Child = contents, Padding = new Thickness(8, 0, i == 0 ? 16 : 8, 0) };
            ToolTip.SetTip(border, cell.Tip ?? string.Join("\n", new[] { cell.Top, cell.Bottom }.OfType<string>()));
            return (Control)border;
        }).ToArray();
        return TradingRowStyle.Row(Cells(Widths, cells), _allPilots ? 42 : 74, 4);
    }

    private static IBrush Tone(string? name, IBrush? fallback = null) => name switch
    { "gold" => Gold, "good" => Good, "bad" => Bad, "warn" => Warn, "cyan" => Cyan, _ => fallback ?? Ink };

    internal void Show(TradingReview? review, bool allPilots, bool loading, Control? connect)
    {
        _review = review;
        _allPilots = allPilots;
        _loading = loading;
        _connect.Content = connect;
        var headers = new[] { "Item / side", _allPilots ? "Station / pilot" : "Station", "Status", "Price / rival", "Qty / expiry", "Decision / price" };
        _head.Child = Cells(Widths, headers.Select((s, i) => { var label = Label(s, Small, Dim);
            label.Margin = new Thickness(8, 0); if (i >= 3) label.TextAlignment = TextAlignment.Right; return (Control)label; }).ToArray());
        ShowRows();
    }

    internal bool BookExpired(DateTimeOffset now) => _review?.Orders.Any(row =>
        row.BookUntil > _paintedAt && row.BookUntil <= now
        && row.Coverage is TradingBookCoverage.Complete or TradingBookCoverage.Partial) == true;

    private void ShowRows()
    {
        var now = _data.Now;
        _paintedAt = now;
        var previousSelection = SelectedKey;
        var rows = TradingOrderService.Sort(_review?.Orders ?? [], now)
            .Where(o => (_allOrders || TradingOrderService.NeedsReview(o, now)))
            .Select(o => OrderProjection.Build(o, now, _allPilots, _exits.TryGetValue((o.PilotId, o.OrderId), out var price) ? price : null)).ToArray();
        var scroll = _list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        var offset = scroll?.Offset;
        var locating = _locating;
        _updating = true;
        _list.ItemsSource = rows;
        _list.SelectedItem = rows.FirstOrDefault(r => r.Key == _selected) ?? (_locating ? null : rows.FirstOrDefault());
        if (_list.SelectedItem is OrderProjection selected)
        {
            SetSelection(selected.Key);
            _locating = false;
        }
        else if (previousSelection is not null)
            SelectionChanged?.Invoke();
        _updating = false;
        if (locating && _list.SelectedItem is OrderProjection linked)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_stop.IsCancellationRequested && _list.SelectedItem is OrderProjection current && current.Key == linked.Key)
                    _list.ScrollIntoView(current);
            }, DispatcherPriority.Loaded);
        }
        else if (scroll is not null && offset.HasValue) scroll.Offset = offset.Value;
        _empty.Text = _loading ? "Loading orders…" : _locating ? "Order unavailable" : _review?.UnavailablePilots.Count > 0
            ? "Orders unavailable" : _review?.Orders.Count > 0 ? "No orders need review" : "No open orders";
        _connect.IsVisible = rows.Length == 0 && !_loading && _connect.Content is not null;
        _empty.IsVisible = rows.Length == 0 && !_connect.IsVisible;
        _head.IsVisible = rows.Length > 0;
        _area.RowDefinitions[0].Height = new GridLength(rows.Length == 0 ? 0 : 32);
        SizeViewport();
        Footer();
    }


    private void SizeViewport()
    {
        // Single-pilot station names normally take three lines. Align the last slot before bringing selection into view.
        var space = _slot.Bounds.Height;
        _list.Height = _allPilots ? space : Math.Floor(space / 74) * 74;
    }

    private void Footer()
    {
        if (_list.SelectedItem is not OrderProjection item) { _footer.Content = null; return; }
        var row = item.Order;
        string[] titles = ["Units ahead", "Your fills · 7 d", "Est. relist fee", "Est. profit after relist"];
        string?[] tips = ["Better-priced rival orders", row.RecentFills?.Through is { } through
            ? $"Through {EveTime.Stamp(through.UtcDateTime)} UTC" : "Personal fills for this item, station and side",
            item.Quote.RelistFee is null ? null : OrderProjection.Exact(item.Quote.RelistFee),
            item.Quote.ProfitAfterRelist is null ? null : $"After relist · {OrderProjection.Exact(item.Quote.ProfitAfterRelist)}\nCurrent price · {OrderProjection.Exact(item.Quote.ProfitAtCurrentPrice)}"];
        var facts = Cells("*,*,*,*", titles.Select((t, i) => (Control)new Border { Padding = new Thickness(8, 4),
            Background = Surface, Child = Column(Label(t, Small, Dim), Label(item.Facts[i], Body, i == 3 ? TradingHeader.Profit(item.Quote.ProfitAfterRelist) : Ink)) }).ToArray());
        for (var i = 0; i < tips.Length; i++) ToolTip.SetTip(facts.Children[i], tips[i]);
        facts.Height = 50;
        var buttons = Row(BoardControls.Action("Open market in EVE", _loading ? null : () => _run(() => _openMarket(row)), height: 32),
            BoardControls.Action("Copy price", !_loading && item.Quote.Price is not null ? () => _run(async () =>
            {
                var current = row.Suggest(_data.Now, _exits.TryGetValue(item.Key, out var exitPrice) ? exitPrice : null);
                if (current.Price is { } price && _window.Clipboard is { } clipboard)
                    await clipboard.SetTextAsync(price.ToString("0.00", CultureInfo.InvariantCulture));
            }) : null, height: 32));
        ToolTip.SetTip(buttons.Children[1], "Copy suggested ISK per unit");
        if (row.BasisGap is not null)
        {
            var basis = BoardControls.Action("Add lot basis", _loading ? null : () => _editBasis(row), height: 32);
            basis.Name = "order-lot-basis";
            buttons.Children.Add(basis);
        }
        if (row is { Buy: true, Beaten: true, Fees: not null, Coverage: TradingBookCoverage.Complete })
        {
            buttons.Children.Add(Label("Exit price · ISK", Small, Dim));
            var exit = TradingInput.Box("Exit price · ISK", _exits.TryGetValue(item.Key, out var value) ? value.ToString("#,0.##") : "", 110);
            ToolTip.SetTip(exit, "Gross immediate resale price per unit");
            exit.PlaceholderText = "—";
            exit.VerticalAlignment = VerticalAlignment.Center;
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
            buttons.Children.Add(QuestionActions.Create(_window, _run,
                () => _selected == item.Key ? AssistantQuestions.Order(row.PilotId, row.OrderId).Instruction : null,
                accessibleName: "Copy question about relisting", stop: _stop, previewMenu: false, validate: _ => _selected == item.Key));
        buttons.Margin = new Thickness(0, 5, 0, 0);
        var footer = Column(facts, buttons);
        var receipt = _data.Sample == "trading-order-receipt" && item.Key == (1L, 1L) ? "Demo order · Reviewed by Codex"
            : !_data.Demo && _data.AssistantConnected
                ? _data.Computer.Receipts?.LatestAssistant(row.PilotId, "order", row.OrderId.ToString(CultureInfo.InvariantCulture))?.Text : null;
        View.RowDefinitions[1].Height = new GridLength(receipt is null ? 96 : 118);
        if (receipt is not null) footer.Children.Add(Caption(receipt));
        footer.Margin = new Thickness(0, 4, 0, 0);
        _footer.Content = footer;
    }

}
