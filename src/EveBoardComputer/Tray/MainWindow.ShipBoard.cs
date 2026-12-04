using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private Control SetupCard()
    {
        const int fieldWidth = 126, actionWidth = 110;
        var card = Column(card: true);
        var character = Field("EVE character", fieldWidth);
        var stateWidth = PageWidth - card.Padding.Horizontal - character.Width - actionWidth - 2 * character.Margin.Horizontal;
        card.Controls.Add(Section("Setup"));

        var data = Caption("", stateWidth).Also(label => label.Margin = new Padding(0, 10, 0, 0));
        var meter = new ProgressBar { Width = 186, Height = 6, Margin = new Padding(0, 3, 0, 0), MarqueeAnimationSpeed = 30 };
        var dataState = Column().Also(column =>
        {
            column.MinimumSize = new Size(stateWidth + character.Margin.Horizontal, 0);
            column.Controls.AddRange([data, meter]);
        });
        var retry = AlignAction(Action("Retry", RetryDataAsync, actionWidth));
        var phone = State("");
        var assistant = State("");
        card.Controls.AddRange([
            Row(character, State("Disconnected"), AlignAction(Action("Connect EVE", LoginAsync, actionWidth, primary: true))),
            Row(Field("Game data", fieldWidth), dataState, retry),
            Row(Field("Phone", fieldWidth), phone, AlignAction(Action("Pair", () => ShowSetting("Phone"), actionWidth))),
            Row(Field("Assistant", fieldWidth), assistant, AlignAction(Action("Set up", () => ShowSetting(AssistantSection), actionWidth)))
        ]);
        _refreshPage += () =>
        {
            RefreshDataDownload(data, retry, meter);
            var paired = _computer.IsDemo ? _demoPaired : WebUiAccess.Sessions().Count > 0;
            phone.Text = paired ? "Paired" : "Unpaired";
            phone.ForeColor = paired ? Theme.Good : Theme.Dim;
            var configured = _computer.IsDemo ? HasAssistant() : _services.GetRequiredService<AssistantActivity>().Clients().Count > 0;
            assistant.Text = configured ? "Configured" : "Unconfigured";
            assistant.ForeColor = configured ? Theme.Good : Theme.Dim;
        };
        return card;

        Label State(string text) => Field(text, stateWidth);
        static Button AlignAction(Button button) => button.Also(b => b.Margin = new Padding(0, b.Margin.Top, 0, b.Margin.Bottom));
    }

    private sealed record ShipLine(string Text, string? Detail = null, string? Meta = null, Color? Tone = null);

    private sealed class ShipCardButton : Button
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var inset = Math.Max(1, DeviceDpi / 24);
            TextRenderer.DrawText(e.Graphics, "›", Theme.Heading,
                new Rectangle(0, 0, Width - inset, Height), Theme.Cyan,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
        }
    }

    private Control ShipBoard(long pilotId)
    {
        const int gap = 8;
        const int cardWidth = (PageWidth - gap) / 2;
        const int padding = 12;
        const int lineWidth = cardWidth - 2 * padding;
        var board = Row();
        board.WrapContents = true;
        board.MinimumSize = board.MaximumSize = new Size(PageWidth, 0);
        board.Margin = Padding.Empty;
        var route = AddCard("Route");
        var deadlines = AddCard("Deadlines");
        var orders = AddCard("Orders");
        var fight = AddCard("Fight");
        var demoFights = _computer.IsDemo ? DemoFightReviews() : [];

        _refreshPage += () =>
        {
            var now = _computer.UtcNow;
            var config = _computer.Config;
            board.SuspendLayout();
            try
            {
                var watch = WatchedRoute(pilotId);
                var warning = PilotReroute(pilotId)?.Warning;
                route(RouteLines(watch, warning, config), ShowRoute);
                deadlines(_computer.Summary.Active ? DeadlineRows(InboxDeadlines(now), now)
                    .Where(row => row.Item.At >= now).Take(3).Select(row => new ShipLine(
                        DeadlineLabel(row.Item, row.State == "ready"), EveTime.RelativeDeadline(row.Item.At!.Value, now),
                        row.State == "ready" ? row.Pilot : $"{row.Pilot} · {InboxCheck(row.State, null, now).Status?.Text}"))
                    .ToArray() : [], () => ShowTimers());

                var exceptions = InboxTradingChecks().Where(group => group.Items.Length > 0).ToArray();
                var single = exceptions is [{ Items: [var order] }] ? order : null;
                orders(exceptions.Select(OrderLine).ToArray(), single is null ? OpenTradingExceptions : () => OpenOrderException(single));

                var last = FightEncounters(demoFights).FirstOrDefault();
                fight(last is null ? [] : [new($"{last.Ship ?? "—"} · {last.System ?? "—"}", last.Outcome,
                    $"{EveTime.Stamp(last.At)} UTC", last.Outcome == "Ship lost" ? Theme.Bad : null)],
                    () => ShowFight(last?.Id));

                var column = 0;
                foreach (Control card in board.Controls)
                    if (card.Visible) card.Margin = new Padding(0, 0, column++ % 2 == 0 ? Px(gap) : 0, Px(6));
            }
            finally { board.ResumeLayout(); }
        };
        return board;

        Action<ShipLine[], Action> AddCard(string title)
        {
            var card = Column(card: true);
            card.MinimumSize = new Size(cardWidth, 0);
            card.Padding = new Padding(padding, 6, padding, 6);
            card.Margin = new Padding(0, 0, 0, 6);
            card.Anchor = AnchorStyles.Top | AnchorStyles.Bottom;
            card.Visible = false;
            var open = new ShipCardButton
            {
                Name = $"ship-board-{title.ToLowerInvariant()}", Text = title, AccessibleName = title,
                Size = new Size(lineWidth, 27), Margin = new Padding(0, 0, 0, 2), Font = Theme.Heading,
                TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false
            };
            open.FlatAppearance.BorderSize = 0;
            var lines = Column();
            card.Controls.AddRange([open, lines]);
            board.Controls.Add(card);
            ShipLine[] previous = [];
            Action? activate = null;
            open.Click += (_, _) => activate?.Invoke();
            ClickSurface(card);

            return (items, action) =>
            {
                activate = action;
                if (previous.SequenceEqual(items)) return;
                previous = items;
                card.Visible = items.Length > 0;
                lines.SuspendLayout();
                foreach (Control child in lines.Controls.Cast<Control>().ToArray()) child.Dispose();
                foreach (var line in items)
                {
                    var detail = line.Detail is null ? null : Theme.Label(line.Detail, Theme.Small, line.Tone ?? Theme.Dim)
                        .Also(label => label.Margin = new Padding(8, 2, 0, 0));
                    var detailWidth = detail is null ? 0 : (int)Math.Ceiling(detail.PreferredWidth / S) + detail.Margin.Horizontal;
                    var textWidth = lineWidth - detailWidth;
                    var main = Column();
                    main.MinimumSize = new Size(textWidth, 0);
                    main.Controls.Add(LineLabel(line.Text, textWidth, Theme.Body, Theme.Text));
                    if (line.Meta is not null)
                        main.Controls.Add(LineLabel(line.Meta, textWidth, Theme.Small, Theme.Dim));
                    var row = detail is null ? Row(main) : Row(main, detail);
                    ClickSurface(row);
                    row.Scale(new SizeF(S, S));
                    Theme.Apply(row);
                    lines.Controls.Add(row);
                }
                open.AccessibleName = string.Join(", ", items.SelectMany(line => new[] { line.Text, line.Meta, line.Detail })
                    .OfType<string>().Prepend(title));
                lines.ResumeLayout();
            };

            void ClickSurface(Control surface)
            {
                if (surface == open) return;
                surface.Cursor = Cursors.Hand;
                surface.Click += (_, _) => open.PerformClick();
                foreach (Control child in surface.Controls) ClickSurface(child);
            }
        }

        static Label LineLabel(string value, int width, Font font, Color color) => Theme.Label(value, font, color).Also(label =>
        {
            label.MaximumSize = new Size(width, 0);
            label.Margin = Padding.Empty;
            label.UseMnemonic = false;
        });
    }

    private static ShipLine[] RouteLines(RouteFeature.WatchedRoute? watch, RouteFeature.RouteNotice? warning, ComputerConfig config)
    {
        if (watch is null or { State: "arrived" }) return [];
        var rerouting = config is { AutoReroute: true, Enabled: true, Killfeed: true }
            && watch is { State: "watching", WatchOnly: false, AutoRerouteStopped: false };
        var travel = watch.JumpsLeft is { } left ? $"{JumpLabel(left)} left" : WatchLabel(watch.State, watch.WatchOnly);
        return
        [
            new(watch.Destination, travel, rerouting ? "Auto reroute on" : "Auto reroute off"),
            .. RouteFeature.NextCrossings(watch, warning is { Crossing: not null, Reason: not null } ? warning : null)
                .Select(gate => gate.State switch
                {
                    "camp" when gate.Report?.Kills is not > 0
                        => new ShipLine(gate.System, "Camp reported", Tone: Theme.Warn),
                    "camp" or "kill" => new ShipLine(gate.System, "Kills reported", Tone: Theme.Warn),
                    "no_kills" => new ShipLine(gate.System, "No kills"),
                    _ => new ShipLine(gate.System, "No coverage")
                })
        ];
    }

    private ShipLine OrderLine(WatchersFeature.TradingInboxPilot group)
    {
        var undercut = group.Items.Count(order => order.Status == "Undercut");
        var outbid = group.Items.Count(order => order.Status == "Outbid");
        var counts = string.Join(" · ", new[]
        {
            undercut > 0 ? $"{undercut:N0} undercut" : null,
            outbid > 0 ? $"{outbid:N0} outbid" : null
        }.OfType<string>());
        var coverage = group.Items.All(order => order.Coverage == "stale") ? "stale"
            : group.State == "ready" && group.Items.Any(order => order.Coverage != "ready") ? "partial" : group.State;
        var status = InboxCheck(coverage, null, _computer.UtcNow).Status;
        return new(group.Pilot, counts, status?.Text, status?.Color ?? Theme.Bad);
    }
}
