using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using EveBoardComputer.Auth;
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
    private TradingReview? _tradingDemo;

    internal void OpenTradingOrder(long pilotId, long orderId)
    {
        _allTraders = false;
        _tradingPilotId = pilotId;
        _allOrders = true;
        _tradingSelection = (pilotId, orderId);
        _locatingTradingOrder = true;
        ShowPage("Trading");
    }

    private StoredCharacter? TradingPilot() => _computer.IsDemo ? Followed(Characters())
        : _computer.Feature<Computer.PositionFeature>()?.PickCharacter();

    private IReadOnlyList<StoredCharacter> TradingDemoRoster() => Characters().FirstOrDefault() is { } primary
        ? [primary with { Scopes = [TradingOrderService.OrdersScope] },
            new StoredCharacter(2, "Demo Trader", "", [TradingOrderService.OrdersScope], DateTimeOffset.UtcNow)] : [];

    private Control TradingPage()
    {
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
        var header = TradingBar(Heading("Trading").Also(l => l.Margin = Padding.Empty), picker, refresh);
        page.Controls.Add(header, 0, 0);

        var strip = new TableLayoutPanel { ColumnCount = 4, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
        strip.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        for (var i = 0; i < 4; i++) strip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        var (wallet, escrow) = SummaryCell("Wallet");
        var (gross, period) = SummaryCell("Realized P&L · Gross");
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

        var reviewFilter = ActionButton("Needs review", primary: !_allOrders);
        var allFilter = ActionButton("All orders", primary: _allOrders);
        reviewFilter.Margin = new Padding(0, 0, 4, 0);
        allFilter.Margin = Padding.Empty;
        reviewFilter.Height = allFilter.Height = 29;
        var tab = Theme.Label("Orders", Theme.Heading, Theme.Gold);
        tab.Margin = new Padding(0, 0, 0, 2);
        var listState = Theme.Label("", Theme.Small, Theme.Warn);
        var checkedAt = Theme.Label("", Theme.Small, Theme.Dim);
        var tabLabel = Row(tab, listState, checkedAt);
        checkedAt.Margin = new Padding(7, 4, 0, 0);
        listState.Margin = new Padding(12, 4, 0, 0);
        page.Controls.Add(TradingBar(tabLabel, reviewFilter, allFilter).Also(p => p.Padding = new Padding(0, 8, 0, 4)), 0, 2);

        var grid = OrdersGrid();
        var emptyLabel = Theme.Label("", Theme.Heading);
        var connect = Action("Connect pilot", () => ShowSetting("Characters"));
        var empty = Column();
        empty.Controls.AddRange([emptyLabel, connect]);
        var list = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = Theme.Panel };
        list.Controls.AddRange([grid, empty]);
        list.Resize += (_, _) => CenterEmpty();
        empty.SizeChanged += (_, _) => CenterEmpty();
        page.Controls.Add(list, 0, 3);

        var copy = ActionButton("Copy price");
        var open = ActionButton("Open market in EVE");
        copy.Height = open.Height = 32;
        copy.Margin = open.Margin = new Padding(0, 4, 8, 0);
        var exit = Input("Exit price · ISK", width: 110);
        exit.PlaceholderText = "—";
        var exitLabel = Theme.Label("Exit price · ISK", Theme.Small, Theme.Dim);
        exitLabel.Margin = new Padding(8, 12, 0, 0);
        var actions = Row(open, copy, exitLabel, exit);
        actions.Dock = DockStyle.Fill;
        actions.Margin = Padding.Empty;
        actions.Padding = new Padding(0, 5, 0, 0);
        page.Controls.Add(actions, 0, 4);
        tooltips.SetToolTip(exit, "Gross immediate resale price per unit");
        tooltips.SetToolTip(copy, "Copy suggested ISK per unit");

        TradingReview? review = _tradingDemo;
        var shown = Array.Empty<TradingOrderReview>();
        var loading = false;
        var updatingRows = false;
        var resizingRows = false;
        long? followedId = null;
        IReadOnlyList<StoredCharacter> target = [];
        var hasTarget = false;
        (long, long)? exitOrder = null;
        long lastMinute = -1;
        var firstLoad = true;

        BindAction(refresh, Load);
        BindAction(open, OpenMarket);
        BindAction(copy, () =>
        {
            var now = DateTimeOffset.UtcNow;
            if (Selected() is { } row && row.ExpiresAt > now && row.At(now).Suggest(ExitPrice()).Price is { } price)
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
            RenderSummary();
            _ = Load();
        };
        BindAction(reviewFilter, () => SetOrderFilter(false));
        BindAction(allFilter, () => SetOrderFilter(true));
        grid.SelectionChanged += (_, _) => { if (!updatingRows) UpdateActions(); };
        grid.CellPainting += PaintOrderCell;
        grid.ColumnWidthChanged += (_, _) => { if (!updatingRows) SizeOrderRows(); };
        Task SetOrderFilter(bool all)
        {
            _allOrders = all;
            Theme.Emphasize(reviewFilter, !all);
            Theme.Emphasize(allFilter, all);
            RenderOrders();
            return Task.CompletedTask;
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
            copy.Enabled = row.At(DateTimeOffset.UtcNow).Suggest(ExitPrice()).Price is not null;
        };

        _refreshPage = () =>
        {
            if (firstLoad || !loading && !_computer.IsDemo && followedId != TradingPilot()?.CharacterId)
            {
                if (!firstLoad && !_allTraders && _tradingPilotId is null)
                {
                    review = null;
                    _tradingSelection = null;
                    _locatingTradingOrder = false;
                    RenderSummary();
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
                    RenderOrders();
                    RenderSummary();
                }
            }
        };
        RenderSummary();
        return page;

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

        void CenterEmpty() => empty.Location = new Point(Math.Max(12, (list.Width - empty.Width) / 2),
            Math.Max(12, (list.Height - empty.Height) / 2));

        async Task Load()
        {
            if (loading || page.IsDisposed) return;
            var followed = TradingPilot();
            followedId = followed?.CharacterId;
            var roster = _computer.IsDemo ? TradingDemoRoster() : _computer.Feature<Computer.PositionFeature>()?.TradingPilots() ?? [];
            var selectedPilot = _tradingPilotId is { } id
                ? roster.FirstOrDefault(c => c.CharacterId == id)
                    ?? service.TradingCharacters.FirstOrDefault(c => c.CharacterId == id)
                : followed;
            target = _allTraders ? roster : selectedPilot is null ? [] : [selectedPilot];
            hasTarget = target.Count > 0;
            var focusOrder = _tradingSelection?.Order;
            loading = true;
            picker.Enabled = refresh.Enabled = false;
            var choices = new List<TradingChoice> { new(null, followed?.Name ?? "No pilot"), new(0, "All trading characters") };
            choices.AddRange(roster.Where(c => c.CharacterId != followed?.CharacterId).Select(c => new TradingChoice(c.CharacterId, c.Name)));
            if (_tradingPilotId is { } selectedId && selectedId == followed?.CharacterId)
                choices[0] = new(selectedId, followed.Name);
            else if (_tradingPilotId is { } missingId && !choices.Any(c => c.Id == missingId))
                choices.Add(new(missingId, selectedPilot?.Name ?? "Unavailable"));
            picker.Items.Clear();
            picker.Items.AddRange(choices.Cast<object>().ToArray());
            picker.SelectedIndex = choices.FindIndex(c => c.Id == (_allTraders ? 0L : _tradingPilotId));
            RenderLastCheck();
            RenderOrders();
            try
            {
                if (!_computer.IsDemo)
                {
                    var report = await Task.Run(() => service.ReviewAsync(target, ct, includeSummary: true, focusOrderId: focusOrder), ct);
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
                    RenderSummary();
                    RenderOrders();
                    RenderLastCheck();
                }
            }
        }

        void RenderLastCheck()
        {
            var wanted = target.Select(c => c.CharacterId).ToHashSet();
            if (wanted.Count == 0) { checkedAt.Text = ""; return; }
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
            gross.Text = Isk((decimal?)summary?.Gross);
            gross.ForeColor = summary?.Gross switch { > 0 => Theme.Good, < 0 => Theme.Bad, _ => Theme.Text };
            var covered = summary?.ProfitUntil - summary?.ProfitFrom;
            days.Text = covered?.Days is > 0 ? $"{covered.Value.Days} days" : "";
            period.Text = days.Text.Length == 0 ? "" : $"{summary!.ProfitFrom:MMM d}–{summary.ProfitUntil!.Value.AddDays(-1):MMM d}";
            profit.Text = Isk((decimal?)summary?.ProfitPerDay);
            var worthAge = DateTime.UtcNow - summary?.WorthAt;
            worth.Text = worthAge > TimeSpan.FromHours(2) ? "—" : Isk((decimal?)summary?.NetWorth);
            worthBasis.Text = worthAge > TimeSpan.FromHours(2) ? $"Stale · {Age(worthAge!.Value)}" : "Wallet + assets";
            trend.SetValues(summary?.WorthByDay ?? []);
            tooltips.SetToolTip(worth, summary?.WorthAt is { } at ? $"{at:MMM d, HH:mm} UTC · Wallet + assets" : "Wallet + assets");
        }

        void RenderOrders()
        {
            var now = DateTimeOffset.UtcNow;
            var previous = grid.FirstDisplayedScrollingRowIndex;
            shown = TradingOrderService.Sort(review?.Orders ?? [], now)
                .Where(o => _allOrders || TradingOrderService.NeedsReview(o, now)).ToArray();
            var index = Array.FindIndex(shown, r => (r.PilotId, r.OrderId) == _tradingSelection);
            listState.Text = loading && review is not null ? "Refreshing…"
                : !loading && _locatingTradingOrder && index < 0 && shown.Length > 0 ? "Order unavailable"
                : review?.UnavailablePilots.Count > 0 && shown.Length > 0 ? "Partial pilot data" : "";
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
                    SizeOrderRows();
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
            UpdateActions();
        }

        void SizeOrderRows()
        {
            if (resizingRows || grid.Rows.Count == 0) return;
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
                        var width = Math.Max(1, grid.Columns[i].Width - Px(16));
                        var top = TextHeight(graphics, (string?)cell.Value, Theme.Body, width);
                        var bottom = TextHeight(graphics, detail.Bottom, Theme.Small, width);
                        height = Math.Max(height, top + bottom + Px(8));
                    }
                    row.Height = height;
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
            copy.Enabled = !loading && row?.At(DateTimeOffset.UtcNow).Suggest(ExitPrice()).Price is not null;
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
        }

        void WriteOrderCell(DataGridViewRow cells, TradingOrderReview row, DateTimeOffset now)
        {
            var suggestion = row.Suggest(_exitPrices.TryGetValue((row.PilotId, row.OrderId), out var exitPrice) ? exitPrice : null);
            var stationParts = row.Station.Split(" - ", 3);
            var station = stationParts.Length == 3 ? string.Join(" - ", stationParts.Take(2)) : row.Station;
            var (status, tone) = DisplayStatus(row.Status);
            var bookAge = row.BookAt is { } at ? Age(now - at) : "—";
            var coverage = row.Coverage switch
            {
                TradingBookCoverage.Partial => "Partial book",
                TradingBookCoverage.Unchecked => "Unchecked",
                TradingBookCoverage.Stale => $"Stale · {bookAge}",
                TradingBookCoverage.Unavailable => "Book unavailable",
                _ => ""
            };
            var left = row.ExpiresAt - now;
            Set(0, row.Item, row.Buy ? "Buy" : "Sell", secondaryColor: row.Buy ? Theme.Cyan : Theme.Gold);
            Set(1, station, row.Pilot, tooltip: $"{row.Station}\n{row.Pilot}");
            Set(2, status, coverage, tone, Theme.Warn, row.BookAt is null ? coverage : $"Book · {bookAge}");
            Set(3, Price(row.Price), Price(row.RivalPrice));
            Set(4, row.Remaining.ToString("N0"), Age(left), secondaryColor: left <= TimeSpan.FromDays(1) ? Theme.Warn : Theme.Dim,
                tooltip: $"{row.Remaining:N0} remaining\n{row.ExpiresAt:MMM d, HH:mm} UTC");
            var priceInfo = suggestion.Hold ? "Hold · Break-even" : Price(suggestion.Price);
            var feeInfo = suggestion.RelistFee is { } fee ? $"Est. relist fee · {Price(fee)} ISK" : "Est. relist fee · —";
            var basisInfo = row.SellBasis is { } basis ? $"\nFIFO basis · {Price(basis)} ISK" : "";
            Set(5, suggestion.Hold ? "Hold" : Price(suggestion.Price), Price(suggestion.RelistFee),
                suggestion.Hold ? Theme.Warn : suggestion.Price.HasValue ? Theme.Good : Theme.Dim,
                tooltip: $"{priceInfo}\n{feeInfo}{basisInfo}");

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
            var pilot = _sso.Characters.FirstOrDefault(c => c.CharacterId == row.PilotId);
            if (pilot is null) { Feedback($"Reconnect {row.Pilot}", Theme.Warn); return; }
            open.Enabled = false;
            try
            {
                await ActionTools.OpenMarketAsync(_services.GetRequiredService<CharacterDataService>(), _sso, pilot, row.TypeId, ct);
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
        FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 0, 8, 0)
    };

    private DataGridView OrdersGrid()
    {
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            AllowUserToResizeColumns = false, AllowUserToResizeRows = false, RowHeadersVisible = false,
            BackgroundColor = Theme.Panel, BorderStyle = BorderStyle.None, GridColor = Theme.Border,
            CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
            ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
            ColumnHeadersHeight = Px(32), RowTemplate = { Height = Px(42) },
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
        Add("Item / side", 128);
        Add("Station / pilot", 135);
        Add("Status", 108);
        Add("Price / rival", 110, right: true);
        Add("Qty / expiry", 91, right: true);
        Add("Suggested / fee", 111, right: true);
        return grid;

        void Add(string header, int weight, bool right = false)
        {
            var column = new DataGridViewTextBoxColumn
            {
                HeaderText = header, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable
            };
            column.HeaderCell.Style.Alignment = right ? DataGridViewContentAlignment.MiddleRight : DataGridViewContentAlignment.MiddleLeft;
            grid.Columns.Add(column);
        }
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

    private static string Age(TimeSpan age) => age.TotalDays >= 1 ? $"{(int)age.TotalDays}d"
        : age.TotalHours >= 1 ? $"{(int)age.TotalHours}h {age.Minutes}m" : $"{Math.Max(0, (int)age.TotalMinutes)}m";

    private static string Price(decimal? value) => value?.ToString("N2") ?? "—";

    internal void ShowTradingDemo(string state)
    {
        var now = DateTimeOffset.UtcNow;
        var day = now.UtcDateTime.Date;
        var fees = new TradingFees(0.016m, 0.74m, 0.042m);
        TradingOrderReview Row(long id, string item, bool buy, decimal price, decimal? rival, long left,
            double hours, TradingOrderStatus status, TradingBookCoverage coverage = TradingBookCoverage.Complete,
            decimal? basis = null, bool alt = false) => new(id, id, alt ? 2 : 1, alt ? "Demo Trader" : "Demo Pilot",
                60003760, coverage == TradingBookCoverage.Unchecked ? "Demo Trade Center" : "Jita IV - Moon 4 - Caldari Navy Assembly Plant",
                item, buy, price, left, now.AddHours(hours), status, coverage, rival,
                BookAt: coverage == TradingBookCoverage.Stale ? now.AddMinutes(-24) : now.AddMinutes(-1),
                BookUntil: now.AddMinutes(4), Fees: fees, SellBasis: basis);

        _allTraders = state == "all";
        _allOrders = state is "all" or "alt";
        _tradingPilotId = state == "alt" ? 2 : null;
        _locatingTradingOrder = false;
        _tradingSelection = state switch { "review" => (1L, 1L), "buy" => (1L, 2L), "all" or "alt" => (2L, 6L), _ => null };
        _exitPrices[(1, 2)] = 41_000_000m;
        _exitPrices[(2, 6)] = 43_000m;
        IReadOnlyList<TradingOrderReview> rows = state switch
        {
            "review" or "buy" =>
            [
                Row(1, "Large Skill Injector", false, 921_500_000m, 919_900_000m, 8, 29, TradingOrderStatus.Undercut, basis: 6_100_000_000m),
                Row(2, "Mexallon", true, 40_100_000m, 40_200_000m, 24, 70, TradingOrderStatus.Outbid),
                Row(3, "Warp Disruptor II", false, 1_380_000m, 1_380_000m, 19, 8.5, TradingOrderStatus.Tied),
                Row(4, "Oxygen Isotopes", false, 991.50m, null, 84_000, 96, TradingOrderStatus.Undercut, TradingBookCoverage.Partial),
                Row(5, "Scourge Heavy Missile", true, 58.33m, null, 124_000, 120, TradingOrderStatus.Unknown, TradingBookCoverage.Unchecked)
            ],
            "alt" =>
            [
                Row(6, "Nanite Repair Paste", true, 38_500m, 38_510m, 1_000, 51, TradingOrderStatus.Outbid, alt: true),
                Row(9, "Vexor", false, 12_930_000m, null, 6, 102, TradingOrderStatus.OnlyOrder, alt: true)
            ],
            "all" =>
            [
                Row(6, "Nanite Repair Paste", true, 38_500m, 38_510m, 1_000, 51, TradingOrderStatus.Outbid, alt: true),
                Row(7, "Hobgoblin II", false, 337_600m, 338_700m, 27, 14, TradingOrderStatus.Best),
                Row(8, "Core Scanner Probe I", false, 13_880m, null, 72, 70, TradingOrderStatus.Unknown, TradingBookCoverage.Stale),
                Row(9, "Vexor", false, 12_930_000m, null, 6, 102, TradingOrderStatus.OnlyOrder, alt: true),
                Row(10, "Federation Navy Web", false, 94_100_000m, 94_100_000m, 5, 130, TradingOrderStatus.Tied)
            ],
            _ => []
        };
        var summary = state == "empty" ? null : new TradingSummary(4_283_000_000m, 1_180_000_000m,
            412_600_000, 17_191_667, day.AddDays(-24), day, 17_860_000_000, now.UtcDateTime.AddMinutes(-12),
            [12, 12.5, 11, 12, 13, 12.5, 14, 13, 14.5, null, 15, 16, 15.5, 17, 17.86]);
        _tradingDemo = new(rows, summary?.BuyEscrow, [], summary);
        if (state == "alt") OpenTradingOrder(2, 6);
        else ShowPage("Trading");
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
