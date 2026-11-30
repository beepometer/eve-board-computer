using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.DependencyInjection;
using ContractMatch = EveBoardComputer.Computer.ContractWatchFeature.ContractMatch;
using Books = EveBoardComputer.Services.TradingOpportunities.Books;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private enum OpportunityMode { Hubs, Haul, Contracts }
    private OpportunityMode _opportunityMode;
    private ContractMatch? _opportunityContract;
    private bool _quoteOpportunityOnOpen;
    private readonly Dictionary<OpportunityMode, OpportunityInput> _opportunityInputs = [];
    private OpportunityResult? _opportunityDemo;
    private (OpportunityResult Result, HaulTrip Trip)? _haulReturn;

    private sealed class OpportunityInput
    {
        public string Items = "", Budget = 100_000_000m.ToString("N0"), Cargo = 5_000m.ToString("N0"), Freight = "0", MaxPrice = "";
        public int Origin, Destination = 1;
    }

    private sealed record OpportunityCell(string Value, string Sub = "", bool Quoted = true,
        Color? Tone = null, string? Detail = null, Color? SubTone = null, bool SubQuoted = false);
    private sealed record OpportunityRow(OpportunityCell[] Cells, Books Books, int EvidenceColumn = 0,
        TradeHub? Origin = null, TradeHub? Destination = null, string? Item = null,
        long? ContractId = null, DateTimeOffset? Expires = null, HaulTrip? Trip = null);
    private sealed record OpportunityResult(IReadOnlyList<OpportunityRow> Rows, string? Coverage = null);

    private static readonly (string Name, int Weight)[][] OpportunityColumns =
    [
        [("Item", 154), ("Buy at / ask", 128), ("Sell at / bid", 128), ("Gap / unit", 102), ("Dest. units/day", 112)],
        [("Item", 150), ("Units / m³", 97), ("Buy cost", 93), ("After tax", 96), ("Trip profit", 96), ("ISK/m³", 86)],
        [("Contents", 144), ("Pickup", 124), ("Price", 68), ("Parts / disc.", 86), ("Resale est.", 80), ("Expires", 138)]
    ];

    private OpportunityInput OpportunityInputs(OpportunityMode mode)
    {
        if (!_opportunityInputs.TryGetValue(mode, out var input))
            _opportunityInputs[mode] = input = mode == OpportunityMode.Contracts
                ? new OpportunityInput { Freight = "", Destination = 0 }
                : new OpportunityInput();
        return input;
    }

    internal void OpenTradingContract(ContractMatch match)
    {
        _allTraders = false;
        _tradingPilotId = match.PilotId;
        _tradingView = TradingView.Opportunities;
        _opportunityMode = OpportunityMode.Contracts;
        _opportunityContract = match;
        _opportunityDemo = null;
        _quoteOpportunityOnOpen = true;
        ShowPage("Trading");
    }

    private Control CreateOpportunities(Func<StoredCharacter?> pilot, CancellationToken ct, out Func<Task> start,
        out Action tick, out Action pilotChanged)
    {
        var pane = new TableLayoutPanel { ColumnCount = 1, RowCount = 4, Dock = DockStyle.Fill,
            BackColor = Theme.Back, Margin = Padding.Empty };
        pane.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pane.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        pane.RowStyles.Add(new RowStyle(SizeType.Absolute, 53));
        pane.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        pane.RowStyles.Add(new RowStyle(SizeType.Absolute, 37));
        var modes = Enum.GetValues<OpportunityMode>();
        var modeButtons = modes.Select(mode => ActionButton(mode.ToString())).ToArray();
        foreach (var button in modeButtons) { button.Height = 28; button.Margin = new Padding(0, 0, 5, 0); }
        pane.Controls.Add(Row(modeButtons.Cast<Control>().ToArray()), 0, 0);
        var inputs = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        pane.Controls.Add(inputs, 0, 1);
        var grid = TradingGrid(44);
        grid.AccessibleName = "Trading opportunities";
        grid.Margin = Padding.Empty;
        grid.CellPainting += PaintOpportunityCell;
        var emptyState = Theme.Label("", Theme.Body, Theme.Dim);
        var body = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = Theme.Panel };
        body.Controls.AddRange([grid, emptyState]);
        body.Resize += (_, _) => CenterEmpty();
        emptyState.SizeChanged += (_, _) => CenterEmpty();
        pane.Controls.Add(body, 0, 2);
        var action = ActionButton("", width: 165);
        action.Name = "opportunity-action";
        action.Height = 30;
        action.Margin = new Padding(0, 4, 8, 0);
        var status = Theme.Label("", Theme.Small, Theme.Dim);
        status.Margin = new Padding(0, 11, 0, 0);
        var footer = Row(action, status);
        pane.Controls.Add(footer, 0, 3);
        var tip = new ToolTip();
        pane.Disposed += (_, _) => tip.Dispose();
        var cache = new Dictionary<OpportunityMode, OpportunityResult>();
        var returnTo = _haulReturn;
        _haulReturn = null;
        if (returnTo is { } previous && !previous.Trip.MatchesPilot(pilot()?.CharacterId)) returnTo = null;
        if (returnTo is { } saved) cache[OpportunityMode.Haul] = saved.Result;
        var lookup = _services.GetRequiredService<TradingOpportunities>();
        var busy = false;
        var opening = false;
        var pilotRevision = 0;
        var rendering = false;
        Control? strip = null;
        Button search = null!;
        OpportunityResult? result = null;
        for (var i = 0; i < modes.Length; i++)
        {
            var mode = modes[i];
            BindAction(modeButtons[i], () => { SelectMode(mode); return Task.CompletedTask; });
        }
        BindAction(action, Activate);
        grid.SelectionChanged += (_, _) => { if (!rendering) UpdateAction(); };
        SelectMode(_opportunityMode);
        if (returnTo is { } resumed && _opportunityMode == OpportunityMode.Haul)
        {
            var row = grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => (r.Tag as OpportunityRow)?.Trip == resumed.Trip);
            if (row is not null) grid.CurrentCell = row.Cells[0];
        }

        start = () =>
        {
            if (!_quoteOpportunityOnOpen || _computer.IsDemo) return Task.CompletedTask;
            _quoteOpportunityOnOpen = false;
            return Search();
        };
        tick = () =>
        {
            if (result is null || !pane.Visible) return;
            foreach (DataGridViewRow visual in grid.Rows) WriteQuoteValues(visual);
            grid.Invalidate();
            UpdateAction();
        };
        pilotChanged = () =>
        {
            pilotRevision++;
            foreach (var mode in modes.Where(m => m != OpportunityMode.Hubs)) cache.Remove(mode);
            _opportunityContract = null;
            if (_opportunityMode != OpportunityMode.Hubs) Render(null);
        };
        return pane;

        void SelectMode(OpportunityMode mode)
        {
            if (mode != _opportunityMode) _opportunityContract = null;
            _opportunityMode = mode;
            foreach (var option in modes) Theme.Emphasize(modeButtons[(int)option], option == mode);
            strip?.Dispose();
            var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            strip = layout;
            var input = OpportunityInputs(mode);
            var names = mode switch
            {
                OpportunityMode.Hubs => "Items",
                OpportunityMode.Haul => "Item (optional)",
                OpportunityMode.Contracts => "Wanted items",
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
            var item = Input(names, input.Items).Also(t =>
            {
                t.Multiline = true;
                t.WordWrap = false;
                t.Dock = DockStyle.Top;
                t.Height = 25;
            });
            if (mode == OpportunityMode.Hubs) item.PlaceholderText = "Item, item…";
            item.MaxLength = 2000;
            item.TextChanged += (_, _) => { input.Items = item.Text; Edited(); };
            tip.SetToolTip(item, mode == OpportunityMode.Haul ? "Item name. Leave blank for a shortlist." : "Item names or inventory paste");
            FieldControl(names, item, null);
            if (mode is OpportunityMode.Hubs or OpportunityMode.Haul)
            {
                Hub("Origin", input.Origin, i => input.Origin = i);
                Hub("Destination", input.Destination, i => input.Destination = i);
            }
            else
            {
                Hub("Pickup region", input.Origin, i => input.Origin = i);
                Hub("Resale hub", input.Destination, i => input.Destination = i);
            }
            if (mode == OpportunityMode.Haul)
            {
                Number("Budget ISK", input.Budget, t => input.Budget = t, 100, grouped: true);
                Number("Cargo m³", input.Cargo, t => input.Cargo = t, 74);
            }
            if (mode == OpportunityMode.Contracts)
                Number("Max price", input.MaxPrice, t => input.MaxPrice = t, 95, "Maximum contract price in ISK");
            if (mode is OpportunityMode.Haul or OpportunityMode.Contracts)
                Number("Freight ISK", input.Freight, t => input.Freight = t, 90,
                    mode == OpportunityMode.Contracts ? "Per contract, including hand-in transport" : "Per trip");
            search = ActionButton(mode == OpportunityMode.Contracts ? "Search" : "Quote", primary: true);
            search.Height = 29;
            search.Margin = new Padding(0, 0, 0, 5);
            search.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 73));
            layout.Controls.Add(search);
            layout.ColumnCount = layout.Controls.Count;
            BindAction(search, Search);
            foreach (var text in layout.Controls.Cast<Control>().SelectMany(c => c.Controls.OfType<TextBox>()))
                text.KeyDown += (_, e) =>
                {
                    if (e.KeyCode != Keys.Enter || !search.Enabled) return;
                    e.SuppressKeyPress = true;
                    search.PerformClick();
                };
            inputs.Controls.Add(layout);
            if (!_updating) { layout.Scale(new SizeF(S, S)); Theme.Apply(layout); }
            grid.Columns.Clear();
            grid.RowTemplate.Height = Px(mode == OpportunityMode.Contracts ? 54 : 44);
            var columns = OpportunityColumns[(int)mode];
            for (var i = 0; i < columns.Length; i++)
                AddTradingColumn(grid, columns[i].Name, columns[i].Weight, right: i > (mode == OpportunityMode.Contracts ? 1 : 0));
            OpportunityResult? initial = _computer.IsDemo ? _opportunityDemo : cache.GetValueOrDefault(mode);
            if (mode == OpportunityMode.Contracts && _opportunityContract is { } match)
                initial ??= ContractMatchRow(match);
            Render(initial);

            void Edited()
            {
                _opportunityContract = null;
                cache.Remove(mode);
                Render(null);
            }

            void FieldControl(string label, Control field, int? width)
            {
                var cell = new TableLayoutPanel { ColumnCount = 1, RowCount = 2, Dock = DockStyle.Fill,
                    Margin = new Padding(0, 0, 8, 0) };
                cell.RowStyles.Add(new RowStyle(SizeType.Absolute, 19));
                cell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                cell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                cell.Controls.Add(Theme.Label(label, Theme.Small, Theme.Dim).Also(l => l.Margin = Padding.Empty), 0, 0);
                field.Dock = DockStyle.Top;
                field.Margin = Padding.Empty;
                cell.Controls.Add(field, 0, 1);
                layout.ColumnStyles.Add(width is { } px ? new ColumnStyle(SizeType.Absolute, px) : new ColumnStyle(SizeType.Percent, 100));
                layout.Controls.Add(cell);
            }

            void Hub(string label, int index, Action<int> save)
            {
                var picker = TradingPicker(label, 85);
                var regions = label == "Pickup region";
                var choices = regions ? new[] { "The Forge", "Domain", "Sinq Laison", "Heimatar", "Metropolis" }
                    : TradeHubs.All.Select(HubName).ToArray();
                picker.Items.AddRange(choices.Cast<object>().ToArray());
                picker.SelectedIndex = index;
                picker.SelectedIndexChanged += (_, _) =>
                {
                    if (picker.SelectedIndex < 0) return;
                    save(picker.SelectedIndex);
                    Edited();
                };
                FieldControl(label, picker, regions ? 109 : 84);
            }

            void Number(string label, string value, Action<string> save, int width, string? hint = null, bool grouped = false)
            {
                var field = Input(label, value).Also(t => t.MaxLength = 24);
                if (hint is not null) tip.SetToolTip(field, hint);
                field.TextChanged += (_, _) =>
                {
                    var text = grouped ? GroupBudget(field.Text) : field.Text;
                    if (text == value) return;
                    value = text;
                    save(text);
                    Edited();
                };
                if (grouped)
                {
                    field.Validated += (_, _) => field.Text = GroupBudget(field.Text);
                    field.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) field.Text = GroupBudget(field.Text); };
                }
                FieldControl(label, field, width);
            }
        }

        async Task Search()
        {
            if (busy || _computer.IsDemo || pane.IsDisposed) return;
            var mode = _opportunityMode;
            var source = OpportunityInputs(mode);
            var who = pilot();
            var focus = _opportunityContract;
            var from = TradeHubs.All[source.Origin];
            var to = TradeHubs.All[source.Destination];
            var item = source.Items;
            var budget = source.Budget;
            var cargo = source.Cargo;
            var freight = source.Freight;
            var maximum = source.MaxPrice;
            var revision = pilotRevision;
            busy = true;
            ToggleControls();
            emptyState.Visible = grid.Rows.Count == 0;
            emptyState.Text = "Loading…";
            status.Text = "Loading…";
            try
            {
                var loaded = await Task.Run(async () =>
                {
                    switch (mode)
                    {
                        case OpportunityMode.Hubs:
                            return new OpportunityResult((await lookup.HubsAsync(item, from, to, ct)).Select(GapRow).ToArray());
                        case OpportunityMode.Haul:
                            var haul = await lookup.HaulAsync(item, from, to, Read(budget, "Budget", positive: true),
                                Read(cargo, "Cargo", positive: true), Read(freight, "Freight"), who, ct);
                            return new OpportunityResult(haul.Rows.Select(row => HaulRow(row, from, to, who)).ToArray(), haul.Coverage);
                        case OpportunityMode.Contracts:
                            var sde = await _services.GetRequiredService<SdeService>().GetAsync(ct);
                            var region = focus is { SystemId: > 0 } ? sde.Systems.GetValueOrDefault(focus.SystemId)?.RegionId : from.RegionId;
                            if (region is null) return ContractMatchRow(focus!);
                            var contracts = await ContractFinder.OpportunitiesAsync(_services.GetRequiredService<ContractService>(),
                                sde, _services.GetRequiredService<CharacterDataService>(), _services.GetRequiredService<MarketService>(),
                                to, region.Value, focus is null ? item : "", focus is null ? Optional(maximum, "Max price") : null,
                                Optional(freight, "Freight"), await lookup.TaxAsync(who, ct), who, focus?.ContractId, ct);
                            return focus is not null && contracts.Rows.Count == 0 ? ContractMatchRow(focus)
                                : new OpportunityResult(contracts.Rows.Select(ContractRow).ToArray(), contracts.Coverage);
                        default:
                            throw new ArgumentOutOfRangeException(nameof(mode));
                    }
                }, ct);
                if (pane.IsDisposed || revision != pilotRevision) return;
                cache[mode] = loaded;
                Render(loaded);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) when (ToolRunner.Describe(ex) is not null || ex is OverflowException)
            {
                if (pane.IsDisposed || revision != pilotRevision) return;
                var message = ex switch
                {
                    UpstreamUnavailableException upstream => $"{upstream.Service} unavailable",
                    ArgumentException => ex.Message,
                    OverflowException => "Quantity too large",
                    _ => "Quote unavailable"
                };
                if (result is null && focus is not null) Render(ContractMatchRow(focus));
                emptyState.Text = message;
                status.Text = message;
            }
            finally
            {
                busy = false;
                if (!pane.IsDisposed) ToggleControls();
            }
        }

        void ToggleControls()
        {
            foreach (var option in modeButtons) option.Enabled = !busy;
            foreach (Control control in strip!.Controls) control.Enabled = !busy;
            UpdateAction();
        }

        void Render(OpportunityResult? data)
        {
            result = data;
            var previous = Selected();
            rendering = true;
            grid.Rows.Clear();
            if (data is not null)
            {
                foreach (var row in data.Rows)
                {
                    var index = grid.Rows.Add();
                    var visual = grid.Rows[index];
                    visual.Tag = row;
                    WriteQuoteValues(visual);
                    if (previous is not null && (row == previous || row.ContractId is not null && row.ContractId == previous.ContractId
                        || row.Item is not null && row.Item == previous.Item))
                        grid.CurrentCell = visual.Cells[0];
                }
            }
            if (grid.Rows.Count > 0 && grid.CurrentCell is null)
                grid.CurrentCell = grid.Rows[0].Cells[0];
            rendering = false;
            emptyState.Text = data is null ? (_opportunityMode == OpportunityMode.Contracts ? "Search contracts" : "No quotes")
                : "No matches";
            emptyState.Visible = grid.Rows.Count == 0;
            if (emptyState.Visible) emptyState.BringToFront();
            status.Text = data?.Coverage ?? "";
            UpdateAction();
        }

        void WriteQuoteValues(DataGridViewRow visual)
        {
            if (visual.Tag is not OpportunityRow row) return;
            var now = DateTimeOffset.UtcNow;
            var expired = row.Expires <= now || row.Books.FreshUntil <= now;
            for (var i = 0; i < row.Cells.Length; i++)
            {
                var cell = row.Cells[i];
                var value = expired && cell.Quoted ? "—" : cell.Value;
                if (!Equals(visual.Cells[i].Value, value)) visual.Cells[i].Value = value;
            }
        }

        void CenterEmpty() => emptyState.Location = new Point(Math.Max(8, (body.Width - emptyState.Width) / 2),
            Math.Max(Px(40), (body.Height - emptyState.Height) / 2));

        OpportunityRow? Selected() => grid.CurrentRow?.Tag as OpportunityRow;

        void UpdateAction()
        {
            var row = Selected();
            action.Text = _opportunityMode switch
            {
                OpportunityMode.Hubs => "Plan haul",
                OpportunityMode.Haul => "Check route",
                OpportunityMode.Contracts => "Open contract in EVE",
                _ => throw new ArgumentOutOfRangeException()
            };
            action.Enabled = !busy && !opening && (_opportunityMode switch
            {
                OpportunityMode.Hubs => row is not null,
                OpportunityMode.Haul => CanCheckRoute(row?.Trip),
                OpportunityMode.Contracts => row?.ContractId is not null && row.Expires > DateTimeOffset.UtcNow && pilot() is not null,
                _ => false
            });
            tip.SetToolTip(action, _opportunityMode == OpportunityMode.Contracts && pilot() is { } who ? who.Name : "");
        }

        async Task Activate()
        {
            if (_opportunityMode == OpportunityMode.Hubs && Selected() is { Origin: { } from, Destination: { } to, Item: { } item })
            {
                var haul = OpportunityInputs(OpportunityMode.Haul);
                haul.Items = item;
                haul.Origin = Array.IndexOf(TradeHubs.All, from);
                haul.Destination = Array.IndexOf(TradeHubs.All, to);
                cache.Remove(OpportunityMode.Haul);
                SelectMode(OpportunityMode.Haul);
                await Search();
            }
            else if (_opportunityMode == OpportunityMode.Haul && Selected()?.Trip is { } trip && CanCheckRoute(trip))
            {
                if (result is not null) _haulReturn = (result, trip);
                OpenHaulRoute(trip);
            }
            else if (_opportunityMode == OpportunityMode.Contracts && !_computer.IsDemo && pilot() is { } who
                && Selected() is { ContractId: { } id, Expires: { } expires } && expires > DateTimeOffset.UtcNow)
            {
                opening = true;
                UpdateAction();
                try
                {
                    if (!await GrantAsync(who, ActionTools.OpenWindowScope) || pane.IsDisposed || ct.IsCancellationRequested || expires <= DateTimeOffset.UtcNow) return;
                    var me = _services.GetRequiredService<CharacterDataService>();
                    await ActionTools.OpenContractAsync(me, _sso, me.RequireCharacter(who.CharacterId), id, ct);
                    if (!pane.IsDisposed) Feedback("Request sent", Theme.Good);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) when (ToolRunner.Describe(ex) is not null)
                {
                    if (!pane.IsDisposed) Feedback(ex is SsoException or NotLoggedInException ? $"Reconnect {who.Name}" : "Contract unavailable", Theme.Warn);
                }
                finally { opening = false; if (!pane.IsDisposed) UpdateAction(); }
            }
        }

        bool CanCheckRoute(HaulTrip? trip) => trip is not null && trip.MatchesPilot(pilot()?.CharacterId)
            && trip.Fresh(DateTimeOffset.UtcNow);
    }

    private void PaintOpportunityCell(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex < 0 || sender is not DataGridView grid || e.Graphics is not { } graphics
            || grid.Rows[e.RowIndex].Tag is not OpportunityRow row) return;
        var cell = row.Cells[e.ColumnIndex];
        var now = DateTimeOffset.UtcNow;
        var stale = row.Books.FreshUntil <= now;
        var expired = row.Expires <= now;
        var hidden = cell.Quoted && (stale || expired);
        var bottom = hidden ? "" : cell.SubQuoted && stale ? "—" : cell.Sub;
        var bottomTone = cell.SubTone ?? Theme.Dim;
        if (e.ColumnIndex == row.EvidenceColumn)
        {
            var age = row.Books.ObservedAt is { } at ? EveTime.Age(at.UtcDateTime, now.UtcDateTime) : null;
            var state = expired ? "Expired" : row.Books.State(now);
            bottom = string.Join(" · ", new[] { cell.Sub.Length > 0 ? cell.Sub : null, state ?? (age is not null ? "Book" : null), age }.OfType<string>());
            bottomTone = state is null ? Theme.Dim : Theme.Warn;
        }
        e.Paint(e.CellBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.SelectionBackground | DataGridViewPaintParts.Border);
        var bounds = Rectangle.Inflate(e.CellBounds, -Px(8), 0);
        var flags = TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter;
        if (grid.Columns[e.ColumnIndex].DefaultCellStyle.Alignment == DataGridViewContentAlignment.MiddleRight)
            flags |= TextFormatFlags.Right;
        var value = hidden ? "—" : cell.Value;
        var size = Px(17);
        var wrap = e.ColumnIndex == 0 || _opportunityMode == OpportunityMode.Contracts && e.ColumnIndex == 1;
        var secondaryHeight = bottom.Length == 0 ? 0 : size;
        var height = wrap ? Math.Min(bounds.Height - secondaryHeight - Px(2),
            TextHeight(graphics, value, Theme.Body, Math.Max(1, bounds.Width))) : size;
        var y = bounds.Y + (bounds.Height - height - secondaryHeight) / 2;
        TextRenderer.DrawText(graphics, value, Theme.Body, new Rectangle(bounds.X, y, bounds.Width, height),
            value == "—" ? Theme.Dim : cell.Tone ?? Theme.Text, wrap ? OrderWrap | TextFormatFlags.EndEllipsis : flags);
        if (bottom.Length > 0)
            TextRenderer.DrawText(graphics, bottom, Theme.Small, new Rectangle(bounds.X, y + height, bounds.Width, size), bottomTone, flags);
        if (e.ColumnIndex == 0 && (e.State & DataGridViewElementStates.Selected) != 0)
        {
            using var accent = new SolidBrush(Theme.Gold);
            graphics.FillRectangle(accent, e.CellBounds.X, e.CellBounds.Y + 1, Px(2), e.CellBounds.Height - 1);
        }
        // Tooltips follow the same freshness gate as the rendered numbers.
        var tooltip = hidden ? "—" : cell.Detail ?? cell.Value;
        if (bottom.Length > 0) tooltip += "\n" + bottom;
        var visual = grid.Rows[e.RowIndex].Cells[e.ColumnIndex];
        if (visual.ToolTipText != tooltip) visual.ToolTipText = tooltip;
        e.Handled = true;
    }

    private static string HubName(TradeHub hub) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(hub.Key);
    private static string GroupBudget(string text) =>
        decimal.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out var amount)
            ? amount.ToString("#,0.############################", CultureInfo.CurrentCulture)
            : text;

    private static double Read(string text, string label, bool positive = false)
    {
        if (!double.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out var value)
            || !double.IsFinite(value) || value < 0 || value > 1e15 || positive && value == 0)
            throw new ArgumentException($"Enter {label.ToLowerInvariant()}");
        return value;
    }

    private static double? Optional(string text, string label) => string.IsNullOrWhiteSpace(text) ? null : Read(text, label);
    private static string Units(long? value) => value?.ToString("N0") ?? "—";
    private static string Amount(double? value, int decimals = 0) => value switch
    {
        null => "—",
        { } n when Math.Abs(n) >= 1e12 => $"{n / 1e12:0.##} T",
        { } n when Math.Abs(n) >= 1e9 => $"{n / 1e9:0.##} B",
        { } n when Math.Abs(n) >= 1e6 => $"{n / 1e6:0.##} M",
        { } n => n.ToString(decimals == 0 ? "N0" : "N2")
    };
    private static OpportunityCell Money(double? value, bool profit = false, bool quoted = true, int decimals = 0, string sub = "") =>
        new(Amount(value, decimals), sub, quoted, profit ? Sign(value) : null, value?.ToString("N2"));
    private static Color? Sign(double? value) => value switch { > 0 => Theme.Good, < 0 => Theme.Bad, _ => null };

    private static OpportunityRow GapRow(TradingOpportunities.Gap row) => new(
        [new(row.Item.Name, row.Item.Quantity > 1 ? $"{row.Item.Quantity:N0} units" : "", false),
            new(HubName(row.Origin), Amount(row.Ask, 2), false, Detail: row.Origin.Name, SubQuoted: true),
            new(HubName(row.Destination), Amount(row.Bid, 2), false, Detail: row.Destination.Name, SubQuoted: true),
            Money(row.Difference, profit: true, decimals: 2), new(row.UnitsPerDay?.ToString("#,0.#") ?? "—", Quoted: false,
                Detail: "Regional volume · 30 days")], row.Books, Origin: row.Origin, Destination: row.Destination, Item: row.Item.Name);

    private static OpportunityRow HaulRow(TradingOpportunities.Haul row, TradeHub from, TradeHub to, StoredCharacter? pilot) => new(
        [new(row.Item, Quoted: false), new(Units(row.Units), row.CubicMetres is { } size ? $"{size:N1} m³" : ""),
            Money(row.Cost), Money(row.Net), Money(row.Profit, profit: true), Money(row.PerCubicMetre, profit: true)],
        row.Books, Item: row.Item, Trip: pilot is null ? null : new(from, to, row, pilot.CharacterId, pilot.Name));

    private static OpportunityRow ContractRow(ContractFinder.Opportunity row) => new(
        [new(row.Contents, row.Flags, false, Detail: row.Detail, SubTone: Theme.Warn), new(row.Pickup, row.PickupFlag, false, SubTone: Theme.Warn),
            Money(row.Price, quoted: false, sub: row.Buyout ? "Buyout" : ""), Money(row.Parts, sub: row.Discount is { } discount ? discount < 0 ? $"{-discount:0.#}% above" : $"{discount:0.#}% off" : ""),
            Money(row.Resale, profit: true), new(EveTime.Stamp(row.Expires.UtcDateTime), Quoted: false)],
        row.Books, EvidenceColumn: 5, ContractId: row.Id, Expires: row.Expires);

    private static OpportunityResult ContractMatchRow(ContractMatch match) => new(
        [ContractRow(new(match.ContractId, match.Name, match.Location, match.Price, null, null, null,
            match.Expires, "", string.Join("\n", match.Included.Select(i => $"{i.Quantity:N0}× {i.Name}")),
            new Books(match.Checked, null, "Unverified"), match.Buyout,
            match.Security < 0.5 ? match.PickupRisk : ""))]);

    internal void ShowOpportunityMatchDemo() => OpenTradingContract(Demo<ContractMatch>("contract-partial"));

    internal void ShowOpportunityDemo(string state)
    {
        ShowTradingDemo("review");
        _tradingView = TradingView.Opportunities;
        _opportunityMode = Enum.Parse<OpportunityMode>(state, ignoreCase: true);
        var now = _computer.UtcNow;
        var fresh = new Books(now.AddMinutes(-2), now.AddMinutes(3));
        var partial = fresh with { Problem = "Partial book" };
        var stale = new Books(now.AddMinutes(-24), now.AddMinutes(-19));
        var from = TradeHubs.All[0];
        var to = TradeHubs.All[1];
        var pilot = _opportunityMode == OpportunityMode.Haul ? TradingDemoRoster().LastOrDefault() : TradingPilot();
        if (_opportunityMode == OpportunityMode.Haul) _tradingPilotId = pilot?.CharacterId;
        var input = OpportunityInputs(_opportunityMode);
        input.Items = _opportunityMode == OpportunityMode.Hubs ? "Nanite Repair Paste, Hobgoblin II" : "";
        input.Origin = 0;
        input.Destination = _opportunityMode == OpportunityMode.Contracts ? 0 : 1;
        input.MaxPrice = "150,000,000";
        input.Freight = _opportunityMode switch { OpportunityMode.Haul => "900,000", OpportunityMode.Contracts => "", _ => "0" };
        OpportunityResult Sample(OpportunityRow[] rows, string? coverage = null) => new(rows, coverage);
        _opportunityDemo = _opportunityMode switch
        {
            OpportunityMode.Hubs => Sample([
                GapRow(new(new(2, "Hobgoblin II", 1, false), from, to, 337_600, 352_800, 3716, fresh)),
                GapRow(new(new(1, "Nanite Repair Paste", 1, false), from, to, 34_900, 41_650, 18_140.5, fresh)),
                GapRow(new(new(3, "Warp Disruptor II", 1, false), from, to, 1_380_000, null, 178, partial)),
                GapRow(new(new(4, "Oxygen Isotopes", 1, false), from, to, 991.5, 1085, 740172, stale))]),
            OpportunityMode.Haul => Sample([
                HaulRow(new("Nanite Repair Paste", 1, 28.6, 2860, 99_814_000, 114_120_000, 13_406_000, fresh, 2865, 2860), from, to, pilot),
                HaulRow(new("Hobgoblin II", 2, 625, 125, 42_200_000, 42_248_500, -851_500, fresh, 280, 125), from, to, pilot),
                HaulRow(new("Oxygen Isotopes", 3, null, null, null, null, null, partial), from, to, pilot),
                HaulRow(new("Warp Disruptor II", 4, null, null, null, null, null, fresh.With("No load")), from, to, pilot)],
                "Shortlist · 4 books"),
            OpportunityMode.Contracts => Sample([
                ContractRow(new(1, "1× Cerberus + 4 types", "Jita IV - Moon 4", 114_000_000, 142_300_000, 19.9,
                    -3_420_000, now.AddHours(7), "", "1× Cerberus\n2× Large Shield Extender II", fresh)),
                ContractRow(new(2, "3× Vexor", "Jita IV - Moon 4", 35_000_000, 41_800_000, 16.3,
                    1_280_000, now.AddDays(1), "", "3× Vexor", fresh)),
                ContractRow(new(3, "1× Stabber Blueprint", "Perimeter", 9_500_000, null, null, null, now.AddHours(20),
                    "BPC · Hand-ins", "1× Stabber Blueprint (copy)\nHand-ins · 2× Republic Fleet Captain Insignia I",
                    fresh.With("Unpriced"), true)),
                ContractRow(new(4, "1× Abyssal Shield Booster", "Unknown pickup", 41_500_000, null, null, null, now.AddDays(2),
                    "Mutated", "1× Abyssal Shield Booster", fresh.With("Unpriced"), PickupFlag: "Access unverified"))],
                "Partial scan · 68/112"),
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };
        ShowPage("Trading");
    }
}
