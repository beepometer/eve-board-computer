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
    internal static bool CanRefreshHaulPlan(BoardResultView plan) => plan.State is "below_floor" or "stale";

    private enum OpportunityMode { Hubs, Haul, Contracts }
    private OpportunityMode _opportunityMode;
    private ContractMatch? _opportunityContract;
    private bool _quoteOpportunityOnOpen;
    private readonly Dictionary<OpportunityMode, OpportunityInput> _opportunityInputs = [];
    private OpportunityResult? _opportunityDemo;
    private bool _demoStandalonePlan;
    private long? _haulInputPilot;
    private (OpportunityResult? Result, HaulTrip Trip, Guid? PlanId)? _haulReturn;

    private sealed class OpportunityInput
    {
        public string Items = "", Budget = 100_000_000m.ToString("N0"), Cargo = 5_000m.ToString("N0"), Freight = "0", MaxPrice = "";
        public int Origin, Destination = 1;
        public bool HubsEdited;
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

    private OpportunityInput OpportunityInputs(OpportunityMode mode, long? pilotId = null)
    {
        if (mode == OpportunityMode.Haul && _haulInputPilot != pilotId)
        {
            _haulInputPilot = pilotId;
            _opportunityInputs.Remove(mode);
        }
        if (!_opportunityInputs.TryGetValue(mode, out var input))
        {
            _opportunityInputs[mode] = input = new OpportunityInput();
            if (mode == OpportunityMode.Contracts)
            {
                input.Freight = "";
                input.Destination = 0;
            }
            if (mode == OpportunityMode.Haul)
                (input.Origin, input.Destination) = DefaultHaulHubs(_computer.FollowedPilot, pilotId);
        }
        return input;
    }

    internal static (int Origin, int Destination) DefaultHaulHubs(PilotFix fix, long? pilotId, CharLocation? location = null)
    {
        var system = location?.SolarSystemId ?? (pilotId is not null && fix.Who?.CharacterId == pilotId ? fix.SystemId : 0);
        var hub = Array.FindIndex(TradeHubs.All, candidate => location?.StationId == candidate.StationId
            || system != 0 && (fix.Sde?.StationSystem.GetValueOrDefault(candidate.StationId) == system
                || fix.Sde?.Systems.GetValueOrDefault(system)?.Name.Equals(candidate.Key, StringComparison.OrdinalIgnoreCase) == true));
        return hub > 0 ? (hub, 0) : (0, 1);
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
        var pane = new TableLayoutPanel { ColumnCount = 1, RowCount = 5, Dock = DockStyle.Fill,
            BackColor = Theme.Back, Margin = Padding.Empty };
        pane.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pane.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        pane.RowStyles.Add(new RowStyle(SizeType.Absolute, 53));
        pane.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        pane.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        pane.RowStyles.Add(new RowStyle(SizeType.Absolute, 37));
        var modes = Enum.GetValues<OpportunityMode>();
        var modeButtons = modes.Select(mode => ActionButton(mode.ToString())).ToArray();
        foreach (var button in modeButtons) { button.Height = 28; button.Margin = new Padding(0, 0, 5, 0); }
        pane.Controls.Add(Row(modeButtons.Cast<Control>().ToArray()), 0, 0);
        var inputs = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        pane.Controls.Add(inputs, 0, 1);
        var grid = ReadOnlyGrid(44);
        grid.AccessibleName = "Trading opportunities";
        grid.Margin = Padding.Empty;
        grid.CellPainting += PaintOpportunityCell;
        var emptyState = Theme.Label("", Theme.Body, Theme.Dim);
        var body = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = Theme.Panel };
        body.Controls.AddRange([grid, emptyState]);
        body.Resize += (_, _) => CenterEmpty();
        emptyState.SizeChanged += (_, _) => CenterEmpty();
        pane.Controls.Add(body, 0, 3);
        var action = ActionButton("", width: 165);
        action.Name = "opportunity-action";
        action.Height = 30;
        action.Margin = new Padding(0, 4, 8, 0);
        var status = Theme.Label("", Theme.Small, Theme.Dim);
        status.Margin = new Padding(0, 11, 0, 0);
        var askHaul = AskActions(() => Selected()?.Trip is { Quote: { QuoteId: { } id, HaulRoute: { } route } } trip
            && CanCheckRoute(trip) ? AssistantQuestions.Haul(trip.PilotId, id, route).Instruction : null, "Copy question about this haul");
        askHaul.Margin = Padding.Empty;
        var footer = Row(action, askHaul, status);
        pane.Controls.Add(footer, 0, 4);

        var planCard = Column(card: true);
        planCard.Margin = new Padding(0, 0, 0, 6);
        planCard.Padding = new Padding(16, 4, 16, 5);
        planCard.Visible = false;
        var planTitle = Theme.Label("Plans", Theme.Body).Also(l => l.Margin = new Padding(0, 5, 10, 0));
        var planSelect = TradingPicker("Saved haul plans", 350);
        var planMeta = Caption("").Also(l => l.Margin = new Padding(0, 0, 12, 4));
        var planState = Caption("", color: Theme.Warn).Also(l => l.Margin = new Padding(0, 0, 0, 4));
        var planRefresh = ActionButton("Refresh quote");
        planRefresh.Name = "haul-plan-refresh";
        planRefresh.Height = 28;
        planRefresh.Margin = Padding.Empty;
        var planReview = ActionButton("Review route");
        planReview.Name = "haul-plan-route";
        planReview.Height = 28;
        planReview.Margin = Padding.Empty;
        planCard.Controls.AddRange([Row(planTitle, planSelect, planReview, planRefresh), Row(planMeta, planState)]);
        pane.Controls.Add(planCard, 0, 2);
        var board = _computer.Feature<AssistantBoard>();
        (long Pilot, long Revision, long Minute)? loadedPlans = null;
        IReadOnlyList<BoardResultView> plans = [];
        BoardResultView? selectedPlan = null;
        Guid? selectedPlanId = null;
        HaulTrip? previousTrip = null;
        var planNames = new Dictionary<long, string>();
        var requestedNames = new HashSet<long>();
        var planPickerBusy = false;
        var tip = new ToolTip();
        pane.Disposed += (_, _) => tip.Dispose();
        var cache = new Dictionary<OpportunityMode, OpportunityResult>();
        var returnTo = _haulReturn;
        _haulReturn = null;
        if (returnTo is { } previous && !previous.Trip.MatchesPilot(pilot()?.CharacterId)) returnTo = null;
        if (returnTo is { } saved)
        {
            if (saved.Result is not null) cache[OpportunityMode.Haul] = saved.Result;
            selectedPlanId = saved.PlanId;
        }
        var lookup = _services.GetRequiredService<TradingOpportunities>();
        var busy = false;
        var opening = false;
        var pilotRevision = 0;
        var rendering = false;
        Control? strip = null;
        Button search = null!;
        OpportunityInput displayedInput = null!;
        OpportunityResult? result = null;
        BindAction(planReview, ReviewPlan);
        BindAction(planRefresh, RefreshPlanQuote);
        planSelect.SelectedIndexChanged += (_, _) =>
        {
            if (planPickerBusy || planSelect.SelectedItem is not PlanChoice choice) return;
            selectedPlanId = choice.Id;
            UpdatePlan(Selected()?.Trip);
        };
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
            if (!pane.Visible) return;
            foreach (DataGridViewRow visual in grid.Rows) WriteQuoteValues(visual);
            grid.Invalidate();
            UpdateAction();
        };
        pilotChanged = () =>
        {
            pilotRevision++;
            foreach (var mode in modes.Where(m => m != OpportunityMode.Hubs)) cache.Remove(mode);
            _opportunityContract = null;
            if (_opportunityMode == OpportunityMode.Haul) SelectMode(OpportunityMode.Haul);
            else if (_opportunityMode != OpportunityMode.Hubs) Render(null);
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
            var who = pilot();
            var input = displayedInput = OpportunityInputs(mode, who?.CharacterId);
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
                var origin = Hub("Origin", input.Origin, i => input.Origin = i);
                var destination = Hub("Destination", input.Destination, i => input.Destination = i);
                if (mode == OpportunityMode.Haul && !_computer.IsDemo && !input.HubsEdited && who is not null)
                    _ = DefaultFromPilot(who);

                async Task DefaultFromPilot(StoredCharacter owner)
                {
                    var fix = _computer.FollowedPilot;
                    var revision = pilotRevision;
                    if (fix.Who?.CharacterId == owner.CharacterId && fix.SystemId != 0) return;
                    try
                    {
                        var me = _services.GetRequiredService<CharacterDataService>();
                        var location = await CharacterDataService.TryReadAsync(() => me.GetAsync<CharLocation>(owner, "location", ct), ct);
                        if (origin.IsDisposed || destination.IsDisposed || revision != pilotRevision || busy || input.HubsEdited
                            || location is null) return;
                        var defaults = DefaultHaulHubs(_computer.FollowedPilot, owner.CharacterId, location);
                        origin.SelectedIndex = defaults.Origin;
                        destination.SelectedIndex = defaults.Destination;
                        input.HubsEdited = false;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                }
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
            BindAction(search, () => Search());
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
                AddGridColumn(grid, columns[i].Name, columns[i].Weight, right: i > (mode == OpportunityMode.Contracts ? 1 : 0));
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

            ComboBox Hub(string label, int index, Action<int> save)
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
                    input.HubsEdited = true;
                    Edited();
                };
                FieldControl(label, picker, regions ? 109 : 84);
                return picker;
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

        async Task Search(HaulBoardRoute? savedLoad = null)
        {
            if (busy || _computer.IsDemo || pane.IsDisposed) return;
            var mode = _opportunityMode;
            var who = pilot();
            var source = displayedInput;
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
                                savedLoad is null ? Read(cargo, "Cargo", positive: true) : 0, Read(freight, "Freight"), who, ct, savedLoad);
                            return new OpportunityResult(haul.Rows.Select(row => HaulRow(row, from, to, who)).ToArray(), haul.Coverage);
                        case OpportunityMode.Contracts:
                            var sde = await _services.GetRequiredService<SdeService>().GetAsync(ct);
                            var region = focus is { SystemId: > 0 } ? sde.Systems.GetValueOrDefault(focus.SystemId)?.RegionId : from.RegionId;
                            if (region is null) return ContractMatchRow(focus!);
                            var contracts = await ContractFinder.OpportunitiesAsync(_services.GetRequiredService<ContractService>(),
                                sde, _services.GetRequiredService<CharacterDataService>(), _services.GetRequiredService<MarketService>(),
                                to, region.Value, focus is null ? item : "", focus is null ? Optional(maximum, "Max price") : null,
                                Optional(freight, "Freight"), await lookup.TaxAsync(who, ct), who, focus?.ContractId, ct);
                            return focus is not null && contracts.Rows.Count == 0
                                ? ContractMatchRow(focus, contracts.Note)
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
            UpdatePlan(row?.Trip);
        }

        void UpdatePlan(HaulTrip? trip)
        {
            var owner = pilot();
            var visible = _opportunityMode == OpportunityMode.Haul && owner is not null;
            askHaul.Visible = visible && HasAssistant() && trip?.Quote.QuoteId is not null && CanCheckRoute(trip);
            if (!visible || owner is null)
            {
                selectedPlan = null;
                previousTrip = null;
                planCard.Visible = false;
                return;
            }

            var now = _computer.UtcNow;
            var key = (owner.CharacterId, board?.Revision ?? 0, now.Ticks / TimeSpan.TicksPerMinute);
            if (_computer.IsDemo) plans = DemoHaulPlans();
            else if (loadedPlans != key)
            {
                loadedPlans = key;
                plans = SavedHaulPlans(board?.Results(owner.CharacterId, AssistantBoard.HaulPlan) ?? [], owner.CharacterId);
                _ = ReadPlanNames(owner);
            }

            if (trip != previousTrip)
            {
                previousTrip = trip;
                if (trip?.Quote.Units is { } units && FindHaulPlan(plans, owner.CharacterId, trip.Origin.Key,
                    trip.Destination.Key, trip.Quote.TypeId, units, trip.Quote.QuoteId) is { } match)
                    selectedPlanId = match.Result.Id;
            }
            selectedPlan = plans.FirstOrDefault(plan => plan.Result.Id == selectedPlanId) ?? plans.FirstOrDefault();
            planCard.Visible = selectedPlan is not null;
            if (selectedPlan is not { Result: var saved } plan) return;
            selectedPlanId = saved.Id;
            var choices = plans.Select(row =>
            {
                var load = row.Result.Draft.HaulRoute!;
                return new PlanChoice(row.Result.Id,
                    $"{HubName(TradeHubs.Resolve(load.From))} → {HubName(TradeHubs.Resolve(load.To))} · {load.Units:N0} × {PlanItem(load.TypeId, trip)}");
            }).ToArray();
            planPickerBusy = true;
            if (!planSelect.Items.Cast<PlanChoice>().SequenceEqual(choices))
            {
                planSelect.Items.Clear();
                planSelect.Items.AddRange(choices);
            }
            planSelect.SelectedIndex = Array.FindIndex(choices, choice => choice.Id == saved.Id);
            planPickerBusy = false;
            planMeta.Text = $"Quote {EveTime.Age(saved.Draft.EvidenceAt.UtcDateTime, now)} · {saved.Actor}";
            planState.Text = plan.Label ?? "Current";
            planState.ForeColor = plan.Label is null ? Theme.Good : Theme.Warn;
            planRefresh.Visible = CanRefreshHaulPlan(plan);
            planRefresh.Enabled = !busy;
        }

        Task ReviewPlan()
        {
            if (selectedPlan is { Result.Draft: { HaulRoute: { } load } draft } plan && pilot() is { } owner
                && owner.CharacterId == draft.PilotId)
            {
                var live = Selected()?.Trip;
                var trip = plan.State == "current" && live is not null && live.MatchesPilot(owner.CharacterId)
                    && live.Quote.QuoteId == draft.ObjectRef && live.Fresh(DateTimeOffset.UtcNow)
                    ? live : new HaulTrip(TradeHubs.Resolve(load.From), TradeHubs.Resolve(load.To),
                        new TradingOpportunities.Haul(PlanItem(load.TypeId, live), load.TypeId, null, load.Units,
                            null, null, null, new Books(load.QuotedAt(draft.ObjectRef), null, "Quote stale"),
                            QuoteId: draft.ObjectRef, HaulRoute: load), owner.CharacterId, owner.Name, PlanStatus: plan.Label);
                _haulReturn = (result, live ?? trip, plan.Result.Id);
                OpenHaulRoute(trip with { SavedPlan = draft });
            }
            return Task.CompletedTask;
        }

        async Task RefreshPlanQuote()
        {
            if (_computer.IsDemo || selectedPlan is not { Result.Draft: { HaulRoute: { } load } draft } plan
                || !CanRefreshHaulPlan(plan) || pilot()?.CharacterId != draft.PilotId) return;
            var haul = OpportunityInputs(OpportunityMode.Haul, draft.PilotId);
            haul.HubsEdited = true;
            haul.Items = PlanItem(load.TypeId, Selected()?.Trip);
            haul.Origin = Array.IndexOf(TradeHubs.All, TradeHubs.Resolve(load.From));
            haul.Destination = Array.IndexOf(TradeHubs.All, TradeHubs.Resolve(load.To));
            if (draft.MaxSpend is { } budget) haul.Budget = budget.ToString(System.Globalization.CultureInfo.CurrentCulture);
            cache.Remove(OpportunityMode.Haul);
            SelectMode(OpportunityMode.Haul);
            await Search(load);
        }

        string PlanItem(long typeId, HaulTrip? trip) => trip?.Quote.TypeId == typeId ? trip.Quote.Item
            : _computer.FollowedPilot.Sde?.Types.GetValueOrDefault(typeId)?.Name ?? planNames.GetValueOrDefault(typeId)
            ?? (_computer.IsDemo ? typeId == 1 ? "Nanite Repair Paste" : "Shield Failover Report" : $"Type {typeId}");

        async Task ReadPlanNames(StoredCharacter owner)
        {
            var ids = plans.Select(row => row.Result.Draft.HaulRoute!.TypeId)
                .Where(id => _computer.FollowedPilot.Sde?.Types.ContainsKey(id) != true && requestedNames.Add(id)).ToArray();
            if (ids.Length == 0) return;
            try
            {
                var me = _services.GetRequiredService<CharacterDataService>();
                var names = await CharacterDataService.TryReadAsync(() => me.LookupNamesAsync(owner, ids, ct), ct);
                if (pane.IsDisposed || ct.IsCancellationRequested || names is null) return;
                foreach (var (id, entry) in names.Entries) planNames[id] = entry.Name;
                UpdatePlan(Selected()?.Trip);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        IReadOnlyList<BoardResultView> DemoHaulPlans()
        {
            if (DemoAssistant is not (AssistantDemo.Saved or AssistantDemo.BelowFloor)) return [];
            var saved = Demo<BoardResult>(_demoStandalonePlan ? "assistant-haul-standalone" : "assistant-haul");
            var route = saved.Draft.HaulRoute!;
            var at = saved.Draft.EvidenceAt;
            saved = saved with { Draft = saved.Draft with { ObjectRef = route.QuoteId(at, at) } };
            return [new(saved, _demoStandalonePlan ? "stale" : DemoAssistant == AssistantDemo.BelowFloor ? "below_floor" : "current")];
        }

        async Task Activate()
        {
            if (_opportunityMode == OpportunityMode.Hubs && Selected() is { Origin: { } from, Destination: { } to, Item: { } item })
            {
                var haul = OpportunityInputs(OpportunityMode.Haul, pilot()?.CharacterId);
                haul.HubsEdited = true;
                haul.Items = item;
                haul.Origin = Array.IndexOf(TradeHubs.All, from);
                haul.Destination = Array.IndexOf(TradeHubs.All, to);
                cache.Remove(OpportunityMode.Haul);
                SelectMode(OpportunityMode.Haul);
                await Search();
            }
            else if (_opportunityMode == OpportunityMode.Haul && Selected()?.Trip is { } trip && CanCheckRoute(trip))
            {
                if (result is not null) _haulReturn = (result, trip, null);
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

    private sealed record PlanChoice(Guid Id, string Label)
    {
        public override string ToString() => Label;
    }

    internal static BoardResultView[] SavedHaulPlans(IEnumerable<BoardResultView> plans, long pilotId) =>
        plans.Where(plan => plan.Result.Draft.PilotId == pilotId && plan.Result.Draft.HaulRoute is not null)
            .OrderByDescending(plan => plan.Result.SavedAt).ToArray();

    internal static BoardResultView? FindHaulPlan(IEnumerable<BoardResultView> plans, long pilotId,
        string from, string to, long typeId, long units, string? quoteId)
    {
        var matching = SavedHaulPlans(plans, pilotId).Where(plan =>
            plan.Result.Draft.HaulRoute == new HaulBoardRoute(from, to, typeId, units)).ToArray();
        return matching.FirstOrDefault(plan => plan.Result.Draft.ObjectRef == quoteId) ?? matching.FirstOrDefault();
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

    private OpportunityResult ContractMatchRow(ContractMatch match, string? note = null) => new(
        [ContractRow(new(match.ContractId, match.Name, match.Location, match.Price, null, null, null,
            match.Expires, "", string.Join("\n", match.Included.Select(i => $"{i.Quantity:N0}× {i.Name}")),
            new Books(match.Checked, null, "Unverified"), match.Buyout,
            match.Security < 0.5 ? match.PickupRisk : ""))],
        string.Join(" · ", new[] { match.SnapshotAt is { } at ? $"Snapshot {EveTime.Age(at, _computer.UtcNow)}" : null, note }.OfType<string>()));

    internal void ShowOpportunityMatchDemo() => OpenTradingContract(Demo<ContractMatch>("contract-partial"));

    internal void ShowOpportunityDemo(string state, bool withoutQuotes = false)
    {
        LoadTradingDemo("review");
        _demoStandalonePlan = withoutQuotes;
        _tradingView = TradingView.Opportunities;
        _opportunityMode = Enum.Parse<OpportunityMode>(state, ignoreCase: true);
        var now = _computer.UtcNow;
        var fresh = new Books(now.AddMinutes(-2), now.AddMinutes(3));
        var partial = fresh with { Problem = "Partial book" };
        var stale = new Books(now.AddMinutes(-24), now.AddMinutes(-19));
        var from = TradeHubs.All[0];
        var to = TradeHubs.All[1];
        var pilot = _opportunityMode == OpportunityMode.Haul ? TradingDemoRoster().FirstOrDefault() : TradingPilot();
        if (_opportunityMode == OpportunityMode.Haul) _tradingPilotId = pilot?.CharacterId;
        var input = OpportunityInputs(_opportunityMode, pilot?.CharacterId);
        input.Items = _opportunityMode == OpportunityMode.Hubs ? "Nanite Repair Paste, Hobgoblin II" : "";
        input.Origin = withoutQuotes ? 1 : 0;
        input.Destination = withoutQuotes || _opportunityMode == OpportunityMode.Contracts ? 0 : 1;
        input.MaxPrice = "150,000,000";
        input.Freight = _opportunityMode switch { OpportunityMode.Haul => "900,000", OpportunityMode.Contracts => "", _ => "0" };
        OpportunityResult Sample(OpportunityRow[] rows, string? coverage = null) => new(rows, coverage);
        var paste = new HaulBoardRoute(from.Key, to.Key, 1, 2860);
        _opportunityDemo = withoutQuotes ? null : _opportunityMode switch
        {
            OpportunityMode.Hubs => Sample([
                GapRow(new(new(2, "Hobgoblin II", 1, false), from, to, 337_600, 352_800, 3716, fresh)),
                GapRow(new(new(1, "Nanite Repair Paste", 1, false), from, to, 34_900, 41_650, 18_140.5, fresh)),
                GapRow(new(new(3, "Warp Disruptor II", 1, false), from, to, 1_380_000, null, 178, partial)),
                GapRow(new(new(4, "Oxygen Isotopes", 1, false), from, to, 991.5, 1085, 740172, stale))]),
            OpportunityMode.Haul => Sample([
                HaulRow(new("Nanite Repair Paste", 1, 28.6, 2860, 99_814_000, 114_120_000, 13_406_000, fresh, 2865, 2860,
                    paste.QuoteId(fresh.ObservedAt!.Value, fresh.ObservedAt.Value), paste), from, to, pilot),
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
