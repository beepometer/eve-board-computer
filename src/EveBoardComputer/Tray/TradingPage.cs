using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private bool _allTraders, _allOrders;
    private long? _tradingPilotId;
    private sealed record TradingChoice(long? Id, string Name)
    {
        public override string ToString() => Name;
    }
    private (long Pilot, long Order)? _tradingSelection;
    private bool _locatingTradingOrder;
    private readonly Dictionary<(long Pilot, long Order), decimal> _exitPrices = [];
    private enum TradingView { Orders, Opportunities, Trades, Closed }
    private TradingView _tradingView;
    private int _tradingDays = 7;
    private TradingReview? _tradingDemo;
    private ClosedTradingOrders? _closedTradingDemo;

    internal void OpenTradingOrder(long pilotId, long orderId)
    {
        _basisDraft = null;
        _allTraders = false;
        _tradingPilotId = pilotId;
        _allOrders = true;
        _tradingView = TradingView.Orders;
        _tradingSelection = (pilotId, orderId);
        _locatingTradingOrder = true;
        ShowPage("Trading");
    }

    private void OpenOrderException(WatchersFeature.TradingInboxOrder order)
    {
        if (_computer.IsDemo) ShowTradingDemo(order.PilotId == 2 ? "alt" : "review");
        else OpenTradingOrder(order.PilotId, order.OrderId);
    }

    private void OpenTradingExceptions()
    {
        if (_computer.IsDemo) LoadTradingDemo("exceptions");
        _basisDraft = null;
        _allTraders = true;
        _allOrders = false;
        _tradingPilotId = null;
        _tradingSelection = null;
        _locatingTradingOrder = false;
        _tradingView = TradingView.Orders;
        ShowPage("Trading");
    }

    private StoredCharacter? TradingPilot() => _computer.IsDemo ? Followed(Characters())
        : Computer.PositionFeature.PickCharacter(Characters(), _computer.Config);

    private IReadOnlyList<StoredCharacter> TradingDemoRoster() => Characters().FirstOrDefault() is { } primary
        ? [primary with { Scopes = [TradingOrderService.OrdersScope] },
            new StoredCharacter(2, "Demo Trader", "", [TradingOrderService.OrdersScope], DateTimeOffset.UtcNow)] : [];

    private Control TradingPage()
    {
        if (_basisDraft is { } draft) return BasisEditor(draft);
        var service = _services.GetRequiredService<TradingOrderService>();
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = cancel.Token;
        var tooltips = new ToolTip();
        var page = new TableLayoutPanel { ColumnCount = 1, RowCount = 5, Margin = Padding.Empty };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.Absolute, 49));
        page.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
        page.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        page.Disposed += (_, _) =>
        {
            cancel.Cancel();
            cancel.Dispose();
            tooltips.Dispose();
        };

        var picker = TradingPicker("Trading character", 182);
        var refresh = ActionButton("Refresh");
        refresh.Margin = Padding.Empty;
        var header = TradingBar(Heading("Trading", utc: true).Also(l => l.Margin = Padding.Empty), picker, refresh);
        page.Controls.Add(header, 0, 0);

        var strip = new TableLayoutPanel { ColumnCount = 4, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
        strip.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        for (var i = 0; i < 4; i++) strip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        var (wallet, escrow) = SummaryCell("Wallet");
        var (net, period) = SummaryCell("Net realized P&L");
        var (profit, days) = SummaryCell("Profit / day");
        var (worth, worthBasis) = SummaryCell("Est. net worth");
        var worthCell = (TableLayoutPanel)worthBasis.Parent!;
        var trend = new WorthSparkline { Dock = DockStyle.Fill, Margin = new Padding(4, 0, 0, 0) };
        var worthFooter = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
        worthFooter.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        worthFooter.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        worthFooter.Controls.Add(worthBasis, 0, 0);
        worthFooter.Controls.Add(trend, 1, 0);
        worthCell.Controls.Add(worthFooter, 0, 2);
        page.Controls.Add(strip, 0, 1);

        var ordersTab = TabButton("Orders", _tradingView == TradingView.Orders);
        var opportunitiesTab = TabButton("Opportunities", _tradingView == TradingView.Opportunities);
        var performanceTab = TabButton("Performance", _tradingView is TradingView.Trades or TradingView.Closed);
        var listState = Theme.Label("", Theme.Small, Theme.Warn);
        listState.Margin = new Padding(8, 6, 0, 0);
        var checkedAt = Theme.Label("", Theme.Small, Theme.Dim);
        checkedAt.Margin = listState.Margin;
        var tabs = Row(ordersTab, opportunitiesTab, performanceTab, listState, checkedAt);
        var reviewFilter = TabButton("Needs review", !_allOrders);
        var allFilter = TabButton("All orders", _allOrders);
        var orderFilters = Row(reviewFilter, allFilter);
        var tradesFilter = TabButton("Trades", _tradingView == TradingView.Trades);
        var closedFilter = TabButton("Closed orders", _tradingView == TradingView.Closed);
        var sevenDays = TabButton("7 d", _tradingDays == 7);
        var thirtyDays = TabButton("30 d", _tradingDays == 30);
        sevenDays.Margin = new Padding(14, 0, 4, 0);
        var ninetyDays = Theme.Label("90 d", Theme.Small, Theme.Dim);
        ninetyDays.Margin = new Padding(14, 6, 0, 0);
        var performanceFilters = Row(tradesFilter, closedFilter, sevenDays, thirtyDays, ninetyDays);
        page.Controls.Add(TradingBar(tabs, orderFilters, performanceFilters).Also(p => p.Padding = new Padding(0, 8, 0, 4)), 0, 2);

        var grid = OrdersGrid();
        var shown = Array.Empty<TradingOrderReview>();
        var tradesGrid = PerformanceGrid(("Item", 220), ("Bought / sold", 137), ("Basis %", 80),
            ("Gross", 91), ("Fees", 89), ("Net", 91));
        var closedGrid = PerformanceGrid(("Item", 176), ("Side", 66), ("Closed", 71), ("Volume filled %", 126),
            ("Expired", 85), ("Cancelled", 93));
        tradesGrid.SortCompare += (_, e) =>
        {
            if (e.Column.Index != 1) return;
            if (tradesGrid.Rows[e.RowIndex1].Tag is not TradingItemPerformance first
                || tradesGrid.Rows[e.RowIndex2].Tag is not TradingItemPerformance second) return;
            e.SortResult = Nullable.Compare(first.Bought, second.Bought);
            if (e.SortResult == 0) e.SortResult = Nullable.Compare(first.Sold, second.Sold);
            e.Handled = true;
        };
        var emptyLabel = Theme.Label("", Theme.Heading);
        var connect = Action("Connect EVE", LoginAsync);
        var empty = Column();
        empty.Controls.AddRange([emptyLabel, connect]);
        var list = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = Theme.Panel };
        list.Controls.AddRange([grid, tradesGrid, closedGrid, empty]);
        list.Resize += (_, _) => CenterEmpty();
        empty.SizeChanged += (_, _) => CenterEmpty();
        page.Controls.Add(list, 0, 3);

        var copy = ActionButton("Copy price");
        var open = ActionButton("Open market in EVE");
        var orderBasis = ActionButton("Add lot basis");
        orderBasis.Name = "order-lot-basis";
        copy.Height = open.Height = orderBasis.Height = 32;
        copy.Margin = open.Margin = orderBasis.Margin = new Padding(0, 4, 8, 0);
        var exit = Input("Exit price · ISK", width: 110);
        exit.PlaceholderText = "—";
        var exitLabel = Theme.Label("Exit price · ISK", Theme.Small, Theme.Dim);
        exitLabel.Margin = new Padding(8, 12, 0, 0);
        var askRelist = AskActions(() => Selected() is { } row
            ? AssistantQuestions.Order(row.PilotId, row.OrderId).Instruction : null, "Copy question about relisting");
        askRelist.Margin = Padding.Empty;
        var receipt = Caption("");
        var buttons = Row(open, copy, orderBasis, exitLabel, exit, askRelist);
        var metrics = new TableLayoutPanel { ColumnCount = 4, Dock = DockStyle.Fill, BackColor = Theme.Panel, Margin = new Padding(0, 4, 0, 0) };
        var ahead = Metric("Units ahead", "Better-priced rival orders");
        var pace = Metric("Your fills · 7 d", "Personal fills for this item, station and side");
        var fee = Metric("Est. relist fee", "");
        var after = Metric("Est. profit after relist", "");
        var actions = new TableLayoutPanel { ColumnCount = 1, RowCount = 2, Dock = DockStyle.Fill, Margin = Padding.Empty };
        actions.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        actions.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        actions.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        actions.Controls.Add(metrics, 0, 0);
        actions.Controls.Add(buttons, 0, 1);
        receipt.Visible = false;
        actions.Controls.Add(receipt, 0, 2);
        tooltips.SetToolTip(exit, "Gross immediate resale price per unit");
        tooltips.SetToolTip(copy, "Copy suggested ISK per unit");

        var ledgerState = Theme.Label("", Theme.Small, Theme.Warn);
        var unallocated = Theme.Label("", Theme.Small, Theme.Dim);
        var missingBasis = Theme.Label("", Theme.Small, Theme.Dim);
        foreach (var label in new[] { ledgerState, unallocated, missingBasis })
            label.Margin = new Padding(0, 12, 18, 0);
        var performanceBasis = ActionButton("Add lot basis");
        performanceBasis.Name = "performance-lot-basis";
        performanceBasis.Height = 32;
        performanceBasis.Margin = new Padding(0, 4, 12, 0);
        var performanceFooter = Row(performanceBasis, ledgerState, unallocated, missingBasis);
        performanceFooter.Dock = DockStyle.Fill;
        performanceFooter.Margin = Padding.Empty;
        var footer = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        footer.Controls.AddRange([actions, performanceFooter]);
        page.Controls.Add(footer, 0, 4);

        TradingReview? review = _tradingDemo;
        ClosedTradingOrders? closed = _closedTradingDemo;
        var loading = false;
        var updatingRows = false;
        var resizingRows = false;
        var rowSizingQueued = false;
        long? followedId = null;
        var initialRoster = TradingRoster();
        IReadOnlyList<StoredCharacter> target = _allTraders ? initialRoster
            : SelectedPilot(TradingPilot(), initialRoster) is { } initial ? [initial] : [];
        StoredCharacter? OpportunityPilot() => _allTraders ? null : target.FirstOrDefault();
        var opportunityPilotId = OpportunityPilot()?.CharacterId;
        var hasTarget = target.Count > 0;
        (long, long)? exitOrder = null;
        long lastMinute = -1;
        var firstLoad = true;

        var opportunities = CreateOpportunities(OpportunityPilot, ct,
            out var openOpportunityMatch, out var tickOpportunities, out var invalidateOpportunityPilot);
        opportunities.Visible = false;
        list.Controls.Add(opportunities);
        BindAction(refresh, Load);
        BindAction(open, OpenMarket);
        BindAction(orderBasis, () =>
        {
            if (Selected() is { BasisGap: { } gap } row) EditBasis(row.Item, [gap]);
            return Task.CompletedTask;
        });
        BindAction(performanceBasis, () =>
        {
            if (review?.Summary is { } summary && ActiveReport() is { } report)
            {
                var selected = (tradesGrid.CurrentRow?.Tag as TradingItemPerformance)?.TypeId;
                var gaps = report.BasisGaps.OrderByDescending(g => g.TypeId == selected).ToArray();
                if (gaps.Length > 0) EditBasis(null, gaps, summary.ItemNames);
            }
            return Task.CompletedTask;
        });
        BindAction(copy, () =>
        {
            var now = DateTimeOffset.UtcNow;
            if (Selected() is { } row && row.Suggest(now, ExitPrice()).Price is { } price)
            {
                Clipboard.SetText(price.ToString("0.00", CultureInfo.InvariantCulture));
                Feedback("Copied", Theme.Good);
            }
            return Task.CompletedTask;
        });
        picker.SelectedIndexChanged += (_, _) =>
        {
            if (loading || picker.SelectedIndex < 0) return;
            if (picker.SelectedItem is not TradingChoice choice) return;
            _allTraders = choice.Id == 0;
            _tradingPilotId = _allTraders ? null : choice.Id;
            _tradingSelection = null;
            _locatingTradingOrder = false;
            review = _tradingDemo;
            closed = _closedTradingDemo;
            _ = Load();
        };
        BindAction(ordersTab, () => SetView(TradingView.Orders));
        BindAction(performanceTab, () => SetView(TradingView.Trades));
        BindAction(opportunitiesTab, () => SetView(TradingView.Opportunities));
        BindAction(tradesFilter, () => SetView(TradingView.Trades));
        BindAction(closedFilter, () => SetView(TradingView.Closed));
        BindAction(sevenDays, () => SetDays(7));
        BindAction(thirtyDays, () => SetDays(30));
        BindAction(reviewFilter, () => SetOrderFilter(false));
        BindAction(allFilter, () => SetOrderFilter(true));
        grid.SelectionChanged += (_, _) => { if (!updatingRows) UpdateActions(); };
        grid.CellPainting += PaintOrderCell;
        grid.HandleCreated += (_, _) => QueueOrderRowSizing();
        grid.ColumnWidthChanged += (_, _) => QueueOrderRowSizing();
        Task SetOrderFilter(bool all)
        {
            _allOrders = all;
            Theme.Emphasize(reviewFilter, !all);
            Theme.Emphasize(allFilter, all);
            RenderOrders();
            return Task.CompletedTask;
        }
        Task SetView(TradingView view)
        {
            if (_tradingView == view) return Task.CompletedTask;
            _tradingView = view;
            RenderView();
            return view == TradingView.Closed && closed is null ? Load() : Task.CompletedTask;
        }

        Task SetDays(int count)
        {
            if (_tradingDays == count) return Task.CompletedTask;
            _tradingDays = count;
            RenderSummary();
            return Load();
        }

        exit.TextChanged += (_, _) =>
        {
            if (updatingRows || Selected() is not { } row) return;
            var key = (row.PilotId, row.OrderId);
            if (decimal.TryParse(exit.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out var price) && price > 0)
                _exitPrices[key] = price;
            else
                _exitPrices.Remove(key);
            if (grid.CurrentCell is { } cell)
                WriteOrderCell(grid.Rows[cell.RowIndex], row, DateTimeOffset.UtcNow);
            UpdateOrderMetrics(row);
        };

        _refreshPage = () =>
        {
            if (_tradingView == TradingView.Opportunities) tickOpportunities();
            if (_tradingView == TradingView.Orders) UpdateOrderAssistant(Selected());
            if (firstLoad || !loading && !_computer.IsDemo && (followedId != TradingPilot()?.CharacterId
                || review?.Summary?.Performance.Until < DateTime.UtcNow.Date))
            {
                if (!firstLoad && !_allTraders && _tradingPilotId is null && followedId != TradingPilot()?.CharacterId)
                {
                    review = null;
                    closed = null;
                    _tradingSelection = null;
                    _locatingTradingOrder = false;
                }
                firstLoad = false;
                _ = Load();
            }
            else if (!loading && review is not null)
            {
                RenderLastCheck();
                var now = DateTimeOffset.UtcNow;
                var minute = now.ToUnixTimeSeconds() / 60;
                if (minute != lastMinute || shown.Any(o => o.ExpiresAt <= now
                    || o.BookUntil <= now && o.Coverage is TradingBookCoverage.Complete or TradingBookCoverage.Partial))
                {
                    lastMinute = minute;
                    if (_tradingView == TradingView.Orders) RenderOrders();
                    RenderSummary();
                }
            }
        };
        RenderSummary();
        RenderView();
        return page;

        Button TabButton(string label, bool selected)
        {
            var button = ActionButton(label, primary: selected);
            button.Margin = new Padding(0, 0, 4, 0);
            button.Height = 29;
            return button;
        }

        (Label Value, Label Note) SummaryCell(string label)
        {
            var cell = new TableLayoutPanel
            {
                ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill,
                Padding = new Padding(10, 6, 6, 4), Margin = new Padding(0, 0, strip.Controls.Count == 3 ? 0 : 6, 0),
                BackColor = Theme.Panel
            };
            cell.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            cell.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            cell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var title = Theme.Label(label, Theme.Small, Theme.Dim);
            var value = Theme.Label("—", Theme.Heading);
            var note = Theme.Label("", Theme.Small, Theme.Dim);
            var labels = new[] { title, value, note };
            for (var i = 0; i < labels.Length; i++)
            {
                var l = labels[i];
                l.Margin = Padding.Empty;
                l.Anchor = AnchorStyles.Left;
                l.UseMnemonic = false;
                cell.Controls.Add(l, 0, i);
            }
            strip.Controls.Add(cell);
            return (value, note);
        }

        Label Metric(string title, string tip)
        {
            metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
            var cell = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false,
                Dock = DockStyle.Fill, Padding = new Padding(8, 4, 0, 0), Margin = Padding.Empty };
            var label = Theme.Label(title, Theme.Small, Theme.Dim);
            var value = Theme.Label("—", Theme.Body);
            label.Margin = value.Margin = Padding.Empty;
            cell.Controls.AddRange([label, value]);
            tooltips.SetToolTip(label, tip);
            tooltips.SetToolTip(value, tip);
            metrics.Controls.Add(cell);
            return value;
        }

        void CenterEmpty() => empty.Location = new Point(Math.Max(12, (list.Width - empty.Width) / 2),
            Math.Max(12, (list.Height - empty.Height) / 2));

        IReadOnlyList<StoredCharacter> TradingRoster() => _computer.IsDemo ? TradingDemoRoster()
            : Computer.PositionFeature.TradingPilots(Characters(), _computer.Config);

        StoredCharacter? SelectedPilot(StoredCharacter? followed, IReadOnlyList<StoredCharacter> roster) => _tradingPilotId is { } id
            ? roster.FirstOrDefault(c => c.CharacterId == id) ?? Characters().FirstOrDefault(c => c.CharacterId == id && c.Scopes.Contains(TradingOrderService.OrdersScope))
            : followed;

        async Task Load()
        {
            if (loading || page.IsDisposed) return;
            var followed = TradingPilot();
            followedId = followed?.CharacterId;
            var roster = TradingRoster();
            var selectedPilot = SelectedPilot(followed, roster);
            target = _allTraders ? roster : selectedPilot is null ? [] : [selectedPilot];
            hasTarget = target.Count > 0;
            var focusOrder = _tradingSelection?.Order;
            loading = true;
            picker.Enabled = refresh.Enabled = false;
            tabs.Enabled = orderFilters.Enabled = performanceFilters.Enabled = false;
            var newPilotId = OpportunityPilot()?.CharacterId;
            if (newPilotId != opportunityPilotId)
            {
                opportunityPilotId = newPilotId;
                RenderSummary();
                invalidateOpportunityPilot();
            }
            var choices = new List<TradingChoice> { new(null, followed?.Name ?? "No pilot"), new(0, "All trading characters") };
            choices.AddRange(roster.Where(c => c.CharacterId != followed?.CharacterId).Select(c => new TradingChoice(c.CharacterId, c.Name)));
            if (_tradingPilotId is { } selectedId && selectedId == followed?.CharacterId)
                choices[0] = new(selectedId, followed.Name);
            else if (_tradingPilotId is { } missingId && !choices.Any(c => c.Id == missingId))
                choices.Add(new(missingId, selectedPilot?.Name ?? "Unavailable"));
            picker.Items.Clear();
            picker.Items.AddRange(choices.Cast<object>().ToArray());
            picker.SelectedIndex = choices.FindIndex(c => c.Id == (_allTraders ? 0L : _tradingPilotId));
            RenderView();
            try
            {
                if (_tradingView == TradingView.Opportunities) await openOpportunityMatch();
                if (!_computer.IsDemo)
                {
                    var report = await Task.Run(() => service.ReviewAsync(target, ct, includeSummary: true, focusOrderId: focusOrder, days: _tradingDays), ct);
                    if (review is not null)
                    {
                        var before = review.Orders.ToDictionary(o => (o.PilotId, o.OrderId));
                        report = report with
                        {
                            Orders = report.Orders.Select(o => o.Coverage == TradingBookCoverage.Unavailable
                                && before.GetValueOrDefault((o.PilotId, o.OrderId))?.BookAt is { } at
                                ? o with { Coverage = TradingBookCoverage.Stale, BookAt = at } : o).ToArray()
                        };
                    }
                    review = report;
                    if (_tradingView == TradingView.Closed)
                        closed = await Task.Run(() => service.GetClosedAsync(target, ct), ct);
                    else
                        closed = null;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            finally
            {
                loading = false;
                if (!page.IsDisposed)
                {
                    picker.Enabled = roster.Count > 0 || followed is not null;
                    refresh.Enabled = hasTarget;
                    tabs.Enabled = orderFilters.Enabled = performanceFilters.Enabled = true;
                    RenderSummary();
                    RenderView();
                }
            }
        }

        void RenderLastCheck()
        {
            var wanted = target.Select(c => c.CharacterId).ToHashSet();
            if (wanted.Count == 0 || _tradingView != TradingView.Orders || listState.Text.Length != 0)
            {
                checkedAt.Text = "";
                return;
            }
            var checks = InboxTradingChecks().Where(c => wanted.Contains(c.PilotId)).ToArray();
            var state = checks.Any(c => c.State == "stale") ? "stale"
                : checks.Any(c => c.State == "unavailable") ? "unavailable"
                : checks.Length != wanted.Count || checks.Any(c => c.State == "pending") ? "pending"
                : checks.Any(c => c.State == "partial") ? "partial" : "ready";
            var last = checks.Length == wanted.Count && checks.All(c => c.LastSuccess.HasValue)
                ? checks.Min(c => c.LastSuccess) : null;
            checkedAt.Text = checks.Length == 0 ? "" : InboxCheckLabel(state, last, "Partial check");
        }

        void RenderSummary()
        {
            var summary = review?.Summary;
            wallet.Text = Isk(summary?.Wallet);
            escrow.Text = "Buy escrow  " + Isk(summary?.BuyEscrow);
            var report = ActiveReport();
            net.Text = Isk(report?.Net);
            net.ForeColor = ProfitTone(report?.Net);
            days.Text = report?.PerDay is not null ? $"{_tradingDays} days" : "";
            period.Text = report is null ? "" : $"{report.From:MMM d}–{report.Until.AddDays(-1):MMM d}";
            profit.Text = Isk(report?.PerDay);
            profit.ForeColor = ProfitTone(report?.PerDay);
            var now = _computer.UtcNow;
            var stale = summary?.WorthAt is { } updated && now - updated > TimeSpan.FromHours(2);
            worth.Text = stale ? "—" : Isk((decimal?)summary?.NetWorth);
            worthBasis.Text = stale && summary?.WorthAt is { } last ? $"Stale · {EveTime.Age(last, now)}" : "";
            trend.SetValues(summary?.WorthByDay ?? []);
            tooltips.SetToolTip(worth, summary?.WorthAt is { } at ? $"{EveTime.Stamp(at)} UTC" : "");
        }

        TradingPerformance? ActiveReport() => review?.Summary?.Performance is { } report
            && report.Until == DateTime.UtcNow.Date && (report.Until - report.From).Days == _tradingDays ? report : null;

        void RenderView()
        {
            var orders = _tradingView == TradingView.Orders;
            var trading = _tradingView == TradingView.Opportunities;
            var trades = _tradingView == TradingView.Trades;
            var performance = _tradingView is TradingView.Trades or TradingView.Closed;
            Theme.Emphasize(ordersTab, orders);
            Theme.Emphasize(opportunitiesTab, trading);
            Theme.Emphasize(performanceTab, performance);
            Theme.Emphasize(tradesFilter, trades);
            Theme.Emphasize(closedFilter, performance && !trades);
            Theme.Emphasize(sevenDays, _tradingDays == 7);
            Theme.Emphasize(thirtyDays, _tradingDays == 30);
            orderFilters.Visible = orders;
            performanceFilters.Visible = performance;
            sevenDays.Visible = thirtyDays.Visible = trades;
            ninetyDays.Visible = performance && !trades;
            tradesGrid.Visible = closedGrid.Visible = false;
            performanceFooter.Visible = trades;
            opportunities.Visible = trading;
            picker.Margin = new Padding(0, 0, trading ? 0 : _updating ? 8 : Px(8), 0);
            refresh.Visible = !trading;
            footer.Visible = !trading;
            var footerHeight = trading ? 0 : orders ? 96 : trades ? 44 : 0;
            page.RowStyles[4].Height = _updating ? footerHeight : Px(footerHeight);
            if (orders)
            {
                RenderOrders();
                return;
            }
            grid.Visible = actions.Visible = false;
            listState.Text = checkedAt.Text = "";
            if (trading)
            {
                empty.Visible = false;
                opportunities.BringToFront();
                tickOpportunities();
                return;
            }
            RenderPerformance(trades);
        }

        void RenderPerformance(bool trades)
        {
            var report = ActiveReport();
            var table = trades ? tradesGrid : closedGrid;
            var column = table.SortedColumn;
            var descending = table.SortOrder == SortOrder.Descending;
            table.Rows.Clear();
            performanceBasis.Visible = report?.BasisGaps.Count > 0;
            performanceBasis.Enabled = !loading;
            ledgerState.Text = report is { FillsCovered: false } ? "Missing fills" : report is { FeesCovered: false } ? "Missing journal" : "";
            unallocated.Text = report?.UnallocatedFees is { } fees ? $"Unallocated fees  {Isk(fees)}" : "";
            missingBasis.Text = report?.MissingBasis is > 0 ? $"Missing basis  {report.MissingBasis:N0} units" : "";
            foreach (var label in new[] { ledgerState, unallocated, missingBasis }) label.Visible = label.Text.Length > 0;
            if (trades && report is not null)
            {
                foreach (var item in report.Items.OrderBy(i => i.Net is null).ThenByDescending(i => i.Net)
                             .ThenBy(i => ItemName(review!.Summary!.ItemNames, i.TypeId), StringComparer.CurrentCultureIgnoreCase))
                {
                    var volume = item.Bought is { } bought && item.Sold is { } sold ? $"{bought:N0} / {sold:N0}" : null;
                    var row = AddGridRow(table, ItemName(review!.Summary!.ItemNames, item.TypeId),
                        volume, item.SalesWithBasisPercent, item.Gross, item.Fees, item.Net);
                    row.Tag = item;
                    row.Cells[3].ToolTipText = item.Gross is null && report.BasisGaps.Any(g => g.TypeId == item.TypeId)
                        ? "Unmatched lot" : ledgerState.Text;
                    row.Cells[4].ToolTipText = item.Fees is null ? "Missing journal" : "Attributed fees · ISK";
                    row.Cells[5].ToolTipText = item.Net is not null ? "" : item.Gross is null ? row.Cells[3].ToolTipText
                        : !report.FeesCovered ? "Missing journal" : "Unallocated fees";
                }
            }
            else if (!trades && closed is not null)
            {
                foreach (var item in closed.Items)
                    AddGridRow(table, ItemName(closed.ItemNames, item.TypeId), item.Buy ? "Buy" : "Sell",
                        item.Closed, item.FillPercent, item.Expired, item.Cancelled);
            }
            if (column is not null && table.Rows.Count > 0)
                table.Sort(column, descending ? System.ComponentModel.ListSortDirection.Descending : System.ComponentModel.ListSortDirection.Ascending);
            table.ClearSelection();
            table.Visible = table.Rows.Count > 0;
            empty.Visible = !table.Visible;
            connect.Visible = !hasTarget && !loading;
            emptyLabel.Visible = !connect.Visible;
            emptyLabel.Text = loading ? "Loading…" : trades
                ? report is null || !report.FillsCovered ? "Trades unavailable" : "No trades"
                : closed is null ? "Closed orders unavailable" : "No closed orders";
        }

        static string ItemName(IReadOnlyDictionary<long, string> names, long id) => names.GetValueOrDefault(id) ?? $"Type {id}";

        static Color ProfitTone(decimal? amount) => amount switch { > 0 => Theme.Good, < 0 => Theme.Bad, _ => Theme.Text };

        void RenderOrders()
        {
            var now = DateTimeOffset.UtcNow;
            var previous = grid.FirstDisplayedScrollingRowIndex;
            grid.Columns[1].HeaderText = _allTraders ? "Station / pilot" : "Station";
            shown = TradingOrderService.Sort(review?.Orders ?? [], now)
                .Where(o => _allOrders || TradingOrderService.NeedsReview(o, now)).ToArray();
            var index = Array.FindIndex(shown, r => (r.PilotId, r.OrderId) == _tradingSelection);
            listState.Text = loading && review is not null ? "Refreshing…"
                : !loading && _locatingTradingOrder && index < 0 && shown.Length > 0 ? "Order unavailable"
                : review?.UnavailablePilots.Count > 0 && shown.Length > 0 ? "Partial pilot data" : "";
            RenderLastCheck();
            updatingRows = true;
            grid.SuspendLayout();
            try
            {
                grid.Rows.Clear();
                foreach (var row in shown)
                    WriteOrderCell(grid.Rows[grid.Rows.Add()], row, now);
                grid.Visible = shown.Length != 0;
                empty.Visible = !grid.Visible;
                connect.Visible = !hasTarget && !loading;
                emptyLabel.Visible = !connect.Visible;
                emptyLabel.Text = loading ? "Loading orders…" : _locatingTradingOrder ? "Order unavailable" : review?.UnavailablePilots.Count > 0
                    ? "Orders unavailable" : review?.Orders.Count > 0 ? "No orders need review" : "No open orders";
                if (shown.Length > 0)
                {
                    grid.CurrentCell = _locatingTradingOrder && index < 0 ? null : grid.Rows[Math.Max(0, index)].Cells[0];
                    if (grid.CurrentCell is null) grid.ClearSelection();
                    if (previous >= 0 && previous < shown.Length && index >= previous)
                        grid.FirstDisplayedScrollingRowIndex = previous;
                }
            }
            finally
            {
                grid.ResumeLayout();
                updatingRows = false;
            }
            QueueOrderRowSizing();
            UpdateActions();
        }

        void QueueOrderRowSizing()
        {
            // Fill columns can change during layout. Resize rows once their widths have settled.
            if (!grid.IsHandleCreated || rowSizingQueued || resizingRows || updatingRows || grid.Rows.Count == 0) return;
            rowSizingQueued = true;
            grid.BeginInvoke(() =>
            {
                rowSizingQueued = false;
                if (!grid.IsDisposed && grid.IsHandleCreated && grid.Rows.Count > 0) SizeOrderRows();
            });
        }

        void SizeOrderRows()
        {
            resizingRows = true;
            try
            {
                using var graphics = grid.CreateGraphics();
                foreach (DataGridViewRow row in grid.Rows)
                {
                    var height = Px(42);
                    for (var i = 0; i < 3; i++)
                    {
                        var cell = row.Cells[i];
                        if (cell.Tag is not OrderCell detail) continue;
                        var width = grid.Columns[i].Width - Px(16);
                        if (width < Px(24)) continue;
                        var top = TextHeight(graphics, (string?)cell.Value, Theme.Body, width);
                        var bottom = TextHeight(graphics, detail.Bottom, Theme.Small, width);
                        height = Math.Max(height, top + bottom + Px(8));
                    }
                    if (row.Height != height) row.Height = height;
                }
            }
            finally { resizingRows = false; }
        }

        TradingOrderReview? Selected() => grid.CurrentCell is { } cell ? shown.ElementAtOrDefault(cell.RowIndex) : null;
        decimal? ExitPrice() => Selected() is { } row && _exitPrices.TryGetValue((row.PilotId, row.OrderId), out var price)
            ? price : null;

        void UpdateActions()
        {
            var row = Selected();
            if (row is not null)
            {
                _tradingSelection = (row.PilotId, row.OrderId);
                _locatingTradingOrder = false;
                if (listState.Text == "Order unavailable") listState.Text = "";
            }
            actions.Visible = row is not null;
            open.Enabled = !loading;
            orderBasis.Visible = row?.BasisGap is not null;
            orderBasis.Enabled = !loading;
            var needsExit = row is { Buy: true, Status: TradingOrderStatus.Outbid, Coverage: TradingBookCoverage.Complete, Fees: not null };
            exitLabel.Visible = exit.Visible = needsExit;
            (long, long)? key = needsExit && row is not null ? (row.PilotId, row.OrderId) : null;
            if (key != exitOrder)
            {
                exitOrder = key;
                updatingRows = true;
                exit.Text = key is null ? "" : ExitPrice()?.ToString("#,0.############################", CultureInfo.CurrentCulture) ?? "";
                updatingRows = false;
            }
            UpdateOrderMetrics(row);
            UpdateOrderAssistant(row);
        }

        void UpdateOrderAssistant(TradingOrderReview? row)
        {
            var connected = row is not null && HasAssistant();
            askRelist.Visible = connected;
            var last = connected && row is not null
                ? LatestAssistantReceipt(row.PilotId, "order", row.OrderId.ToString(CultureInfo.InvariantCulture)) : null;
            receipt.Text = last?.Text ?? "";
            receipt.Visible = last is not null;
            var height = last is null ? 96 : 118;
            page.RowStyles[4].Height = _updating ? height : Px(height);
        }

        void UpdateOrderMetrics(TradingOrderReview? row)
        {
            var now = DateTimeOffset.UtcNow;
            var current = row?.At(now);
            var quote = current?.Suggest(now, ExitPrice());
            var fills = current?.RecentFills;
            copy.Enabled = !loading && quote?.Price is not null;
            ahead.Text = current?.UnitsAhead?.ToString("N0") ?? "—";
            pace.Text = fills is null ? "—" : $"{fills.Units:N0} · {fills.UnitsPerDay.ToString(fills.UnitsPerDay >= 10 ? "N0" : "#,0.##")}/day";
            fee.Text = quote?.RelistFee is { } amount ? $"{OrderMoney(amount)} ISK" : "—";
            after.Text = quote?.ProfitAfterRelist is { } profit ? $"{OrderMoney(profit)} ISK"
                : current?.BasisGap is not null ? "Missing lot basis"
                : current is { Corporation: true, Beaten: true } ? "Corp order"
                : current is { Buy: false, Beaten: true, Coverage: TradingBookCoverage.Complete, SellBasis: null } ? "Missing fills"
                : current is { Beaten: true, Coverage: TradingBookCoverage.Complete, Fees: null } ? "Fees unavailable" : "—";
            after.ForeColor = ProfitTone(quote?.ProfitAfterRelist);
            tooltips.SetToolTip(pace, fills?.Through is { } at ? $"Through {EveTime.Stamp(at.UtcDateTime)} UTC" : "");
            tooltips.SetToolTip(fee, quote?.RelistFee is { } relist ? $"{Price(relist)} ISK" : "");
            tooltips.SetToolTip(after, quote?.ProfitAfterRelist is { } estimate
                ? $"After relist · {Price(estimate)} ISK\nCurrent price · {Price(quote.ProfitAtCurrentPrice)} ISK" : "");
        }

        static string OrderMoney(decimal value) => Math.Abs(value) >= 1_000_000 ? Isk(value) : Price(value);

        void WriteOrderCell(DataGridViewRow cells, TradingOrderReview row, DateTimeOffset now)
        {
            var suggestion = row.Suggest(now, _exitPrices.TryGetValue((row.PilotId, row.OrderId), out var exitPrice) ? exitPrice : null);
            var stationParts = row.Station.Split(" - ", 3);
            var station = stationParts.Length == 3 ? string.Join(" - ", stationParts.Take(2)) : row.Station;
            var (status, tone) = DisplayStatus(row.Status);
            var bookAge = row.BookAt is { } at ? EveTime.Age(at.UtcDateTime, now.UtcDateTime) : "—";
            var coverage = !row.OwnershipComplete ? "Ownership unknown" : row.Coverage switch
            {
                TradingBookCoverage.Partial => "Partial book",
                TradingBookCoverage.Unchecked => "Unchecked",
                TradingBookCoverage.Stale => $"Stale · {bookAge}",
                TradingBookCoverage.Unavailable => "Book unavailable",
                _ => ""
            };
            var left = row.ExpiresAt - now;
            Set(0, row.Item, row.Buy ? "Buy" : "Sell", secondaryColor: row.Buy ? Theme.Cyan : Theme.Gold);
            Set(1, _allTraders ? station : row.Station, _allTraders ? row.Pilot : "",
                tooltip: _allTraders ? $"{row.Station}\n{row.Pilot}" : row.Station);
            if (row.Status == TradingOrderStatus.Unknown && coverage.Length > 0)
                Set(2, coverage, "", Theme.Warn, tooltip: row.BookAt is null ? coverage : $"Book · {bookAge}");
            else
                Set(2, status, coverage, tone, Theme.Warn, row.BookAt is null ? coverage : $"Book · {bookAge}");
            var otherPrice = row.OwnershipComplete ? row.RivalPrice : row.PublicPrice;
            var otherLabel = row.OwnershipComplete ? "Rival" : "Public";
            var secondaryPrice = otherPrice is not null && !row.OwnershipComplete ? $"Public {GridPrice(otherPrice)}" : GridPrice(otherPrice);
            Set(3, GridPrice(row.Price), secondaryPrice, tooltip: $"Yours · {Price(row.Price)} ISK\n{otherLabel} · {Price(otherPrice)} ISK");
            Set(4, row.Remaining.ToString("N0"), TimeLeft(left), secondaryColor: left <= TimeSpan.FromDays(1) ? Theme.Warn : Theme.Dim,
                tooltip: $"{row.Remaining:N0} remaining\n{EveTime.Stamp(row.ExpiresAt.UtcDateTime)} UTC");
            var verdict = suggestion.Verdict == TradingVerdict.Unchecked ? "" : suggestion.Verdict.ToString();
            Set(5, verdict, suggestion.Price is { } price ? GridPrice(price) : "",
                suggestion.Verdict switch { TradingVerdict.Reprice => Theme.Good, TradingVerdict.Hold => Theme.Warn, _ => Theme.Text },
                tooltip: suggestion.Price is { } suggested ? $"{Price(suggested)} ISK" : verdict);

            void Set(int column, string top, string bottom, Color? color = null, Color? secondaryColor = null, string? tooltip = null)
            {
                cells.Cells[column].Value = top;
                cells.Cells[column].Tag = new OrderCell(bottom, color ?? Theme.Text, secondaryColor ?? Theme.Dim);
                cells.Cells[column].ToolTipText = tooltip ?? $"{top}\n{bottom}";
            }
        }

        async Task OpenMarket()
        {
            if (Selected() is not { } row) return;
            if (_computer.IsDemo) return;
            var pilot = Characters().FirstOrDefault(c => c.CharacterId == row.PilotId);
            if (pilot is null) { Feedback($"Reconnect {row.Pilot}", Theme.Warn); return; }
            open.Enabled = false;
            try
            {
                if (!await GrantAsync(pilot, ActionTools.OpenWindowScope) || page.IsDisposed || ct.IsCancellationRequested) return;
                var me = _services.GetRequiredService<CharacterDataService>();
                await ActionTools.OpenMarketAsync(me, _sso, me.RequireCharacter(pilot.CharacterId), row.TypeId, ct);
                if (!page.IsDisposed) Feedback("Request sent", Theme.Good);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ex is NotLoggedInException or SsoException or EsiApiException or HttpRequestException
                or System.Text.Json.JsonException or OperationCanceledException)
            {
                if (!page.IsDisposed)
                    Feedback(ex is NotLoggedInException or SsoException ? $"Reconnect {row.Pilot}" : "Market window unavailable", Theme.Warn);
            }
            finally { if (!page.IsDisposed) open.Enabled = !loading; }
        }
    }

    private static TableLayoutPanel TradingBar(Control left, params Control[] right)
    {
        var bar = new TableLayoutPanel { ColumnCount = right.Length + 1, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        left.Anchor = AnchorStyles.Left;
        bar.Controls.Add(left);
        foreach (var control in right)
        {
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            control.Anchor = AnchorStyles.Right;
            bar.Controls.Add(control);
        }
        return bar;
    }

    private static ComboBox TradingPicker(string label, int width) => new()
    {
        AccessibleName = label, Width = width, DropDownStyle = ComboBoxStyle.DropDownList,
        Margin = new Padding(0, 0, 8, 0)
    };

    private DataGridView OrdersGrid()
    {
        var grid = ReadOnlyGrid(42);
        AddGridColumn(grid, "Item / side", 128);
        AddGridColumn(grid, "Station / pilot", 135);
        AddGridColumn(grid, "Status", 108);
        AddGridColumn(grid, "Price / rival", 110, right: true);
        AddGridColumn(grid, "Qty / expiry", 91, right: true);
        AddGridColumn(grid, "Decision / price", 111, right: true);
        return grid;
    }

    private static DataGridViewRow AddGridRow(DataGridView grid, params object?[] values)
    {
        var row = grid.Rows[grid.Rows.Add()];
        for (var i = 0; i < values.Length; i++) row.Cells[i].Value = values[i];
        return row;
    }

    private DataGridView PerformanceGrid(params (string Header, int Weight)[] headings)
    {
        var grid = ReadOnlyGrid(38);
        var trades = headings[1].Header == "Bought / sold";
        grid.AccessibleName = trades ? "Trade performance" : "Closed orders";
        for (var i = 0; i < headings.Length; i++)
        {
            var (header, weight) = headings[i];
            var column = AddGridColumn(grid, header, weight, right: i > 1 || i == 1 && trades);
            column.SortMode = DataGridViewColumnSortMode.Automatic;
            column.ValueType = i < 2 ? typeof(string) : trades || i == 3 ? typeof(decimal) : typeof(long);
            if (trades && i == 2) column.ToolTipText = "Sales with a known cost basis";
            if (trades && i > 2) column.ToolTipText = i == 4 ? "Attributed fees · ISK" : "ISK";
        }
        grid.DefaultCellStyle.ForeColor = grid.DefaultCellStyle.SelectionForeColor = Theme.Text;
        grid.DefaultCellStyle.Font = Theme.Body;
        grid.DefaultCellStyle.Padding = new Padding(Px(8), Px(6), Px(8), Px(6));
        grid.Columns[0].DefaultCellStyle.WrapMode = DataGridViewTriState.True;
        grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.DisplayedCellsExceptHeaders;
        grid.CellFormatting += (_, e) =>
        {
            if (e.Value is null)
            {
                e.Value = "—";
                e.CellStyle!.ForeColor = e.CellStyle.SelectionForeColor = Theme.Dim;
            }
            else if (trades && e.Value is decimal value)
            {
                e.Value = e.ColumnIndex == 2 ? $"{value:0.#}%" : Isk(value);
                var tone = e.ColumnIndex switch
                {
                    2 when value < 100 => Theme.Warn,
                    3 or 5 when value < 0 => Theme.Bad,
                    5 when value > 0 => Theme.Good,
                    _ => Theme.Text
                };
                e.CellStyle!.ForeColor = e.CellStyle.SelectionForeColor = tone;
            }
            else if (!trades && e.ColumnIndex == 3 && e.Value is decimal filled)
                e.Value = $"{filled:0.#}%";
            else if (e.Value is long count)
                e.Value = count.ToString("N0");
            e.FormattingApplied = true;
        };
        return grid;
    }

    private DataGridView ReadOnlyGrid(int rowHeight)
    {
        var grid = new WholeRowGrid
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            AllowUserToResizeColumns = false, AllowUserToResizeRows = false, RowHeadersVisible = false,
            BackgroundColor = Theme.Panel, BorderStyle = BorderStyle.None, GridColor = Theme.Border,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
            ColumnHeadersHeight = Px(32), RowTemplate = { Height = Px(rowHeight) },
            EnableHeadersVisualStyles = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };
        grid.ColumnHeadersDefaultCellStyle = new()
        {
            BackColor = Theme.Panel, ForeColor = Theme.Dim, SelectionBackColor = Theme.Panel,
            Font = Theme.Small, Padding = new Padding(Px(6), 0, Px(6), 0)
        };
        grid.DefaultCellStyle.BackColor = Theme.Back;
        grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(43, 39, 30);
        return grid;
    }

    private static DataGridViewTextBoxColumn AddGridColumn(DataGridView grid, string header, int weight, bool right = false)
    {
        var column = new DataGridViewTextBoxColumn
        {
            HeaderText = header, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable
        };
        var alignment = right ? DataGridViewContentAlignment.MiddleRight : DataGridViewContentAlignment.MiddleLeft;
        column.HeaderCell.Style.Alignment = column.DefaultCellStyle.Alignment = alignment;
        grid.Columns.Add(column);
        return column;
    }

    private sealed record OrderCell(string Bottom, Color TopColor, Color BottomColor);
    private const TextFormatFlags OrderWrap = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix;

    private int TextHeight(Graphics graphics, string? text, Font font, int width)
        => Math.Max(Px(16), TextRenderer.MeasureText(graphics, text, font, new Size(width, int.MaxValue), OrderWrap).Height);

    private void PaintOrderCell(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex < 0 || sender is not DataGridView grid || e.Graphics is not { } graphics
            || grid.Rows[e.RowIndex].Cells[e.ColumnIndex].Tag is not OrderCell cell) return;
        e.Paint(e.CellBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.SelectionBackground | DataGridViewPaintParts.Border);
        var bounds = Rectangle.Inflate(e.CellBounds, -Px(8), 0);
        if (bounds.Width < Px(24))
        {
            e.Handled = true;
            return;
        }
        var value = (string?)e.Value;
        var bottom = cell.Bottom;
        var primaryHeight = e.ColumnIndex < 3 ? TextHeight(graphics, value, Theme.Body, bounds.Width) : Px(16);
        var secondaryHeight = e.ColumnIndex < 3 ? TextHeight(graphics, bottom, Theme.Small, bounds.Width) : Px(16);
        var y = bounds.Y + (bounds.Height - primaryHeight - secondaryHeight) / 2;
        var flags = OrderWrap;
        if (e.ColumnIndex >= 3)
        {
            value = FitValue(value, Theme.Body);
            bottom = FitValue(bottom, Theme.Small);
            flags = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        }
        TextRenderer.DrawText(graphics, value, Theme.Body, new Rectangle(bounds.X, y, bounds.Width, primaryHeight), cell.TopColor, flags);
        TextRenderer.DrawText(graphics, bottom, Theme.Small, new Rectangle(bounds.X, y + primaryHeight, bounds.Width, secondaryHeight), cell.BottomColor, flags);
        if (e.ColumnIndex == 0 && (e.State & DataGridViewElementStates.Selected) != 0)
        {
            using var accent = new SolidBrush(Theme.Gold);
            graphics.FillRectangle(accent, e.CellBounds.X, e.CellBounds.Y + 1, Px(2), e.CellBounds.Height - 1);
        }
        e.Handled = true;

        string? FitValue(string? text, Font font) =>
            TextRenderer.MeasureText(graphics, text, font).Width > bounds.Width
                && decimal.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out var amount) ? Isk(amount) : text;
    }

    private static (string, Color) DisplayStatus(TradingOrderStatus status) => status switch
    {
        TradingOrderStatus.Undercut => ("Undercut", Theme.Bad),
        TradingOrderStatus.Outbid => ("Outbid", Theme.Bad),
        TradingOrderStatus.Tied => ("Tied", Theme.Text),
        TradingOrderStatus.Best => ("Best", Theme.Good),
        TradingOrderStatus.OnlyOrder => ("Only order", Theme.Good),
        _ => ("Unknown", Theme.Dim)
    };

    private static string TimeLeft(TimeSpan age) => age.TotalDays >= 1 ? $"{(int)age.TotalDays}d"
        : age.TotalHours >= 1 ? $"{(int)age.TotalHours}h {age.Minutes}m" : $"{Math.Max(0, (int)age.TotalMinutes)}m";

    private static string Price(decimal? value) => value?.ToString("N2") ?? "—";
    private static string GridPrice(decimal? value) => value >= 100_000_000 ? Isk(value) : Price(value);

    internal void ShowTradingDemo(string state)
    {
        _demoFirstRun = state == "signed-out";
        LoadTradingDemo(state);
        if (_demoFirstRun) _tradingDemo = null;
        if (state == "alt") OpenTradingOrder(2, 6);
        else ShowPage("Trading");
    }

    private void LoadTradingDemo(string state)
    {
        _basisDraft = null;
        var now = DateTimeOffset.UtcNow;
        var day = now.UtcDateTime.Date;
        var fees = new TradingFees(0.016m, 0.74m, 0.042m);
        TradingOrderReview Row(long id, string item, bool buy, decimal price, decimal? rival, long left,
            double hours, TradingOrderStatus status, TradingBookCoverage coverage = TradingBookCoverage.Complete,
            decimal? basis = null, bool alt = false, long ahead = 0, long recent = 28) => new(id, id, alt ? 2 : 1, alt ? "Demo Trader" : "Demo Pilot",
                60003760, "Jita IV - Moon 4 - Caldari Navy Assembly Plant",
                item, buy, price, left, now.AddHours(hours), status, coverage, rival,
                BookAt: coverage == TradingBookCoverage.Stale ? now.AddMinutes(-24) : now.AddMinutes(-1),
                BookUntil: now.AddMinutes(4), Fees: fees, SellBasis: basis,
                UnitsAhead: coverage == TradingBookCoverage.Complete ? ahead : null, RecentFills: new(recent));

        _allTraders = state == "all";
        _allOrders = state is "all" or "alt";
        _tradingPilotId = state == "alt" ? 2 : null;
        _tradingView = state switch
        {
            "performance" or "partial" or "journal" or "scroll" => TradingView.Trades,
            "closed" => TradingView.Closed,
            _ => TradingView.Orders
        };
        _tradingDays = 7;
        _locatingTradingOrder = false;
        _tradingSelection = state switch
        {
            "review" => (1L, 1L), "buy" => (1L, 2L), "unchecked" => (1L, 5L),
            "basis" => (1L, 10L), "all" or "alt" => (2L, 6L), _ => null
        };
        _exitPrices[(1, 2)] = 104m;
        _exitPrices[(2, 6)] = 43_000m;
        IReadOnlyList<TradingOrderReview> rows = state switch
        {
            "exceptions" =>
            [
                Row(1, "Large Skill Injector", false, 921_500_000m, 919_900_000m, 8, 29, TradingOrderStatus.Undercut,
                    basis: 6_100_000_000m, ahead: 34),
                Row(6, "Nanite Repair Paste", true, 38_500m, 38_510m, 1_000, 51, TradingOrderStatus.Outbid, alt: true, ahead: 2800)
            ],
            "review" or "buy" or "basis" =>
            [
                Row(1, "Large Skill Injector", false, 921_500_000m, 919_900_000m, 8, 29, TradingOrderStatus.Undercut,
                    basis: 6_100_000_000m, ahead: 34),
                Row(2, "Mexallon", true, 97.15m, 97.17m, 240_000, 70, TradingOrderStatus.Outbid, ahead: 12_000, recent: 950_000),
                Row(10, "Vexor", false, 12_930_000m, 12_910_000m, 6, 102, TradingOrderStatus.Undercut, ahead: 6)
                    with { BasisGap = new(1, 10, 60003760, now, 4, null, 10, 0, "Demo Pilot", "Jita IV - Moon 4 - Caldari Navy Assembly Plant") },
                Row(3, "Warp Disruptor II", false, 1_380_000m, 1_380_000m, 19, 8.5, TradingOrderStatus.Tied),
                Row(4, "Oxygen Isotopes", false, 991.50m, null, 84_000, 96, TradingOrderStatus.Undercut, TradingBookCoverage.Partial),
                Row(5, "Scourge Heavy Missile", true, 58.33m, null, 124_000, 120, TradingOrderStatus.Unknown, TradingBookCoverage.Unchecked)
            ],
            "unchecked" =>
            [
                Row(5, "Scourge Heavy Missile", true, 58.33m, null, 124_000, 120, TradingOrderStatus.Unknown, TradingBookCoverage.Unchecked)
            ],
            "ownership" =>
            [
                Row(5, "Scourge Heavy Missile", true, 58.33m, null, 124_000, 120, TradingOrderStatus.Unknown)
                    with { OwnershipComplete = false, PublicPrice = 58.35m, UnitsAhead = null, RecentFills = null }
            ],
            "alt" =>
            [
                Row(6, "Nanite Repair Paste", true, 38_500m, 38_510m, 1_000, 51, TradingOrderStatus.Outbid, alt: true, ahead: 2800),
                Row(9, "Vexor", false, 12_930_000m, null, 6, 102, TradingOrderStatus.OnlyOrder, alt: true)
            ],
            "all" =>
            [
                Row(6, "Nanite Repair Paste", true, 38_500m, 38_510m, 1_000, 51, TradingOrderStatus.Outbid, alt: true, ahead: 2800),
                Row(7, "Hobgoblin II", false, 337_600m, 338_700m, 27, 14, TradingOrderStatus.Best),
                Row(8, "Core Scanner Probe I", false, 13_880m, null, 72, 70, TradingOrderStatus.Unknown, TradingBookCoverage.Stale),
                Row(9, "Vexor", false, 12_930_000m, null, 6, 102, TradingOrderStatus.OnlyOrder, alt: true),
                Row(10, "Federation Navy Web", false, 94_100_000m, 94_100_000m, 5, 130, TradingOrderStatus.Tied)
            ],
            _ => []
        };
        var names = new Dictionary<long, string>
        {
            [1] = "Large Skill Injector", [2] = "Mexallon", [3] = "Warp Disruptor II",
            [4] = "Oxygen Isotopes", [5] = "Nanite Repair Paste", [6] = "Vexor"
        };
        var isPartial = state is "partial" or "scroll";
        TradingItemPerformance[] items =
        [
            new(1, 17, 14, 100, 520_600_000, 82_500_000, isPartial ? null : 438_100_000, 520_600_000),
            new(2, 80_000, 70_000, isPartial ? 72.4m : 100, isPartial ? null : 13_000_000, 4_000_000, isPartial ? null : 9_000_000, 13_000_000),
            new(3, 26, 44, 100, 2_100_000, 1_300_000, isPartial ? null : 800_000, 2_100_000),
            new(4, 188_000, 200_000, 100, 1_000_000, 1_600_000, isPartial ? null : -600_000, 1_000_000),
            new(5, 5_210, 4_864, 100, -11_200_000, 2_000_000, isPartial ? null : -13_200_000, -11_200_000),
            new(6, 8, 0, null, 0, 250_000, isPartial ? null : -250_000, null)
        ];
        if (state == "scroll")
        {
            string[] longNames = ["1MN Y-S8 Compact Afterburner", "200mm Crystalline Carbonide Restrained Plates",
                "5MN Quad LiF Restrained Microwarpdrive", "Agency 'Overclocker' SB5 Dose II", "Capsuleer Starburst Firework"];
            var extra = new List<TradingItemPerformance>();
            for (var i = 0; i < 4; i++)
                foreach (var name in longNames)
                {
                    var id = 100 + extra.Count;
                    names[id] = i == 0 ? name : $"Scoped {name} {i}";
                    extra.Add(new(id, 0, 2_000, 0, null, null, null, 2_000_000));
                }
            items = [.. items, .. extra];
        }
        var journalMissing = state == "journal";
        var performance = new TradingPerformance(day.AddDays(-7), day, true, !journalMissing, isPartial ? 19_320 : 0,
            isPartial || journalMissing ? null : items.Sum(i => i.Net), isPartial ? 1_820_000 : null,
            journalMissing ? items.Select(i => i with { Fees = null, Net = null }).ToArray() : items,
            isPartial ? [new(1, 2, 60003760, now.AddDays(-2), 19_320, 801, null, 0, "Demo Pilot", "Jita IV - Moon 4 - Caldari Navy Assembly Plant")] : []);
        var summary = state == "empty" ? null : new TradingSummary(4_283_000_000m, 1_180_000_000m,
            performance, names, 17_860_000_000, now.UtcDateTime.AddMinutes(-12),
            [12, 12.6, 13.1, 12.9, null, 15.2, 16.8, 17.86]);
        _tradingDemo = new(rows, summary?.BuyEscrow, [], summary);
        _closedTradingDemo = new(
        [
            new(4, false, 9, 240_000, 52_000, 2, 1),
            new(2, true, 15, 100_000, 20_500, 3, 1),
            new(5, false, 7, 8_000, 512, 0, 1),
            new(3, false, 11, 106, 35, 2, 2),
            new(6, true, 4, 24, 4, 1, 0),
            new(1, false, 6, 18, 0, 0, 0)
        ], names);
    }

    private static string Isk(decimal? value) => value switch
    {
        null => "—",
        { } n when Math.Abs(n) >= 1_000_000_000_000m => $"{n / 1_000_000_000_000m:0.##} T",
        { } n when Math.Abs(n) >= 1_000_000_000m => $"{n / 1_000_000_000m:0.##} B",
        { } n when Math.Abs(n) >= 1_000_000m => $"{n / 1_000_000m:0.##} M",
        { } n => $"{n:N0}"
    };

    private sealed class WorthSparkline : Control
    {
        private IReadOnlyList<double?> _values = [];

        public void SetValues(IReadOnlyList<double?> values)
        {
            _values = values;
            Visible = values.OfType<double>().Any();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var marks = _values.OfType<double>().ToArray();
            if (marks.Length == 0) return;
            var low = marks.Min();
            var spread = marks.Max() - low;
            var inner = Rectangle.Inflate(ClientRectangle, -3, -4);
            using var pen = new Pen(Theme.Cyan, 1.4f);
            using var brush = new SolidBrush(Theme.Cyan);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            PointF? previous = null;
            for (var i = 0; i < _values.Count; i++)
            {
                if (_values[i] is not { } value) { previous = null; continue; }
                var x = inner.Left + inner.Width * i / Math.Max(1f, _values.Count - 1);
                var y = inner.Top + inner.Height * (spread > 0 ? 1 - (float)((value - low) / spread) : 0.5f);
                var point = new PointF(x, y);
                if (previous is { } start) e.Graphics.DrawLine(pen, start, point);
                else e.Graphics.FillEllipse(brush, x - 1, y - 1, 2, 2);
                previous = point;
            }
        }
    }
}
