using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using EveBoardComputer.Services;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed class TradingPerformancePage
{
    private readonly TradingTable<TradePerformanceRow, long> _trades = new("Trade performance", row => row.Value.TypeId, row => row.Cells, () => { });
    private readonly TradingTable<ClosedPerformanceRow, (long, bool)> _closed = new("Closed orders",
        row => (row.Value.TypeId, row.Value.Buy), row => row.Cells, () => { });
    private readonly StackPanel _footer = Row();
    private readonly Action<TradingBasisGap[], IReadOnlyDictionary<long, string>?> _editBasis;
    private TradingPerformanceProjection _state = new([], [], "", "", "");
    private int? _tradeSort, _closedSort;
    private bool _tradeDescending, _closedDescending;
    private string _empty = "";
    private Control? _connect;

    internal Grid View { get; } = new() { RowDefinitions = new("*,44") };

    internal TradingPerformancePage(Action<TradingBasisGap[], IReadOnlyDictionary<long, string>?> editBasis)
    {
        _editBasis = editBasis;
        _trades.Initialize();
        _closed.Initialize();
        _trades.Columns([new("Item", 220), new("Bought / sold", 137, true), new("Basis %", 80, true, "Sales with a known cost basis"),
            new("Gross", 91, true, "ISK"), new("Fees", 89, true, "Attributed fees · ISK"), new("Net", 91, true, "ISK")], 33,
            column => { ChangeSort(ref _tradeSort, ref _tradeDescending, column); ShowTrades(); },
            verticalPadding: 6, firstCellInset: 22);
        _closed.Columns([new("Item", 176), new("Side", 66), new("Closed", 71, true), new("Volume filled %", 126, true),
            new("Expired", 85, true), new("Cancelled", 93, true)], 33,
            column => { ChangeSort(ref _closedSort, ref _closedDescending, column); ShowClosed(); });
        Grid.SetRow(_footer, 1);
        _footer.Margin = new Thickness(0, 4, 0, 0);
        _footer.VerticalAlignment = VerticalAlignment.Top;
        View.Children.AddRange([_trades.View, _closed.View, _footer]);
    }

    internal void ResetSelection()
    {
        _trades.ResetSelection();
        _closed.ResetSelection();
    }

    internal void Show(bool closed, TradingPerformance? report, IReadOnlyDictionary<long, string>? names,
        ClosedTradingOrders? history, bool loading, Control? connect)
    {
        _state = TradingPerformanceProjection.Build(report, names, history);
        _trades.View.IsVisible = !closed;
        _closed.View.IsVisible = closed;
        _footer.IsVisible = !closed;
        View.RowDefinitions[1].Height = new GridLength(closed ? 0 : 44);
        _connect = loading ? null : connect;
        if (closed)
        {
            _empty = loading ? "Loading…" : history is null ? "Closed orders unavailable" : "No closed orders";
            ShowClosed();
            return;
        }
        _empty = loading ? "Loading…" : report is not { FillsCovered: true } ? "Trades unavailable" : "No trades";
        ShowTrades();
        _footer.Children.Clear();
        if (report?.BasisGaps.Count > 0)
        {
            var basis = BoardControls.Action("Add lot basis", () =>
            {
                var typeId = _trades.Selected?.Value.TypeId;
                _editBasis(report.BasisGaps.OrderByDescending(g => g.TypeId == typeId).ToArray(), names);
            }, height: 32);
            basis.Name = "performance-lot-basis";
            basis.IsEnabled = !loading;
            _footer.Children.Add(basis);
        }
        foreach (var (text, tone) in new[] { (_state.LedgerState, Warn), (_state.Unallocated, Dim), (_state.MissingBasis, Dim) })
            if (text.Length > 0) _footer.Children.Add(Label(text, Small, tone));
        _footer.Spacing = 16;
        _footer.Height = 32;
    }

    private void ShowTrades() => _trades.Show(_state.SortTrades(_tradeSort, _tradeDescending), _empty, false, _connect);
    private void ShowClosed() => _closed.Show(_state.SortClosed(_closedSort, _closedDescending), _empty, false, _connect);

    private static void ChangeSort(ref int? current, ref bool descending, int column)
    {
        descending = current == column && !descending;
        current = column;
    }
}
