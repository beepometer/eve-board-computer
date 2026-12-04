using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private bool _demoFirstRun;
    private bool _demoQuietShip;
    private bool _demoDockedShip;
    private bool _demoUndockCharge;
    private bool _demoSingleOrder;

    internal void ShowFirstRunDemo(bool failed, bool ready = false)
    {
        _demoFirstRun = true;
        _demoFullInbox = false;
        _demoDataFailed = failed;
        _demoDataReady = ready;
        ShowPage("Ship");
    }

    internal void ShowConnectedDemo(bool quiet = false, bool docked = false, bool undockCharge = false, bool singleOrder = false)
    {
        _demoFirstRun = false;
        _demoFullInbox = false;
        _demoQuietShip = quiet;
        _demoDockedShip = docked;
        _demoUndockCharge = undockCharge;
        _demoSingleOrder = singleOrder;
        _demoReroute = null;
        _demoRoute = docked ? null : DemoShipRoute(camp: !quiet && !undockCharge);
        ShowPage("Ship");
    }

    private Control ShipPage()
    {
        var page = Page();
        page.Controls.Add(Heading("Ship"));
        var characters = Characters();
        if (Followed(characters) is not { } pilot)
        {
            page.Controls.Add(SetupCard());
            return page;
        }

        var warning = Column(card: true);
        var cue = Theme.Label("", Theme.Title, Theme.Warn).Also(l => l.MaximumSize = new Size(PageWidth - 40, 0));
        var evidence = Caption("", color: Theme.Text);
        var openEvent = Action("Details", () => { if (TopWarning() is { } alert) OpenEvent(alert); });
        warning.Controls.AddRange([cue, evidence, openEvent]);
        page.Controls.Add(warning);
        foreach (var character in characters)
            page.Controls.Add(RerouteCards(character.CharacterId));

        var profile = Column(card: true);
        var pilotName = Section(pilot.Name);
        var status = Theme.Label("", Theme.Small, Theme.Dim).Also(l => l.Margin = new Padding(12, 8, 0, 0));
        Control pilotControl = pilotName;
        if (characters.Count > 1)
        {
            var picker = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, Width = 245,
                AccessibleName = "Followed pilot", Margin = new Padding(0, 4, 0, 5),
                DisplayMember = nameof(Auth.StoredCharacter.Name), DataSource = characters.ToArray(),
                SelectedItem = pilot
            };
            picker.SelectionChangeCommitted += (_, _) =>
            {
                if (picker.SelectedItem is Auth.StoredCharacter selected && Set(c => c.Character = selected.Name))
                {
                    _routeResult = _routeConfirmation = null;
                    _routeOrigin = null;
                    _routeDestination = "";
                    _computer.Feature<PositionFeature>()?.CheckOnlineSoon();
                    ShowPage("Ship");
                }
                else picker.SelectedItem = pilot;
            };
            pilotControl = picker;
        }
        var ship = ShipValue("Ship");
        var location = ShipValue("Location");
        var shipRow = Row(Field("Ship", 94), ship);
        var locationRow = Row(Field("Location", 94), location);
        var lastAction = Caption("");
        profile.Controls.AddRange([Row(pilotControl, status), shipRow, locationRow, lastAction]);
        page.Controls.Add(profile);
        page.Controls.Add(FlightMissionCard(pilot.CharacterId));
        page.Controls.Add(ShipBoard(pilot.CharacterId));

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var stop = cancellation.Token;
        page.Disposed += (_, _) =>
        {
            cancellation.Cancel();
            cancellation.Dispose();
        };
        const string shipScope = "esi-location.read_ship_type.v1";
        var canReadShip = pilot.Scopes.Contains(shipScope);
        if (!canReadShip && !_computer.IsDemo)
        {
            shipRow.Controls.Add(Action("Grant access", async () =>
            {
                if (await GrantAsync(pilot, shipScope) && !page.IsDisposed) ShowPage("Ship");
            }));
        }
        string? observedShip = null;
        var shipConfirmed = false;
        var nextCheck = DateTime.MinValue;
        var pending = false;
        _refreshPage += () =>
        {
            var muted = _computer.AlertsMutedUntil;
            var alert = muted is null ? TopWarning() : null;
            var delivery = alert?.Delivery;
            warning.Visible = delivery is not null || muted is not null;
            cue.Text = muted is { } until ? $"Muted until {EveTime.Clock(until)} UTC" : delivery?.Title ?? "";
            evidence.Text = delivery is null ? "" : string.Join(" · ", new[]
            {
                delivery.Pilot, delivery.Source, delivery.Place, EveTime.Age(delivery.Observed, _computer.UtcNow)
            }.OfType<string>());
            evidence.Visible = openEvent.Visible = delivery is not null;

            var fix = _computer.FollowedPilot;
            var demo = _computer.IsDemo;
            var matches = demo || fix.Who?.CharacterId == pilot.CharacterId;
            var active = _computer.Summary.Active;
            var online = active && matches && (demo || fix.Online);
            status.Text = ShipPosition(fix, _computer.UtcNow, active, matches, demo ? _demoDockedShip : null);
            status.ForeColor = online ? Theme.Good : Theme.Dim;
            var system = demo ? (_demoDockedShip ? "Amarr" : _demoReroute is null ? "Amamake" : "Vard") : matches ? fix.SystemName : null;
            var security = demo ? (_demoDockedShip ? 0.9 : 0.4) : fix.Sde?.Systems.GetValueOrDefault(fix.SystemId)?.Security;
            location.Text = system is null ? "—" : string.Join(" · ", new[]
            {
                system, security is { } sec ? Galaxy.DisplaySecurity(sec) : null, online ? null : "Last known"
            }.OfType<string>());

            var shipName = demo ? (_demoDockedShip || _demoUndockCharge ? "Confessor" : "Vexor") : matches ? observedShip : null;
            ship.Text = shipName is null ? (matches && pending ? "Checking…" : "—")
                : online && (demo || shipConfirmed) ? shipName : $"{shipName} · Last known";

            var receipt = matches && HasAssistant() ? LatestAssistantReceipt(pilot.CharacterId) : null;
            lastAction.Text = receipt?.Text ?? "";
            lastAction.Visible = receipt is not null;

            if (!active || !matches) nextCheck = DateTime.MinValue;
            if (demo || !canReadShip || !active || !matches || pending || _computer.UtcNow < nextCheck) return;
            _ = ReadShipAsync();
        };
        return page;

        Alert? TopWarning()
            => _computer.IsDemo ? _demoMultibox ? DemoTackle()
                : _demoUndockCharge ? DemoUndockCharge()
                : _demoReroute is null && !_demoQuietShip ? DemoCamp() : null : _computer.LiveAlert;

        async Task ReadShipAsync()
        {
            pending = true;
            nextCheck = _computer.UtcNow.AddSeconds(30);
            try
            {
                var me = _services.GetRequiredService<CharacterDataService>();
                var name = await me.CurrentShipAsync(pilot, _computer.FollowedPilot.Sde, stop);
                if (!stop.IsCancellationRequested && _computer.FollowedPilot.Who?.CharacterId == pilot.CharacterId)
                {
                    shipConfirmed = name is not null;
                    observedShip = name ?? observedShip;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { pending = false; }
            if (!page.IsDisposed) _refreshPage?.Invoke();
        }

        static Label ShipValue(string name) => Theme.Label("", Theme.Heading).Also(l =>
        {
            l.AccessibleName = name;
            l.MaximumSize = new Size(PageWidth - 170, 0);
            l.Margin = new Padding(0, 9, 8, 4);
        });
    }

    internal static string ShipPosition(PilotFix fix, DateTime now, bool active, bool matches, bool? demoDocked = null)
        => !active ? "Inactive" : !matches ? "Locating…" : demoDocked is { } demo
            ? demo ? "Docked" : "In space"
            : !fix.Online ? "Offline" : fix.ConfirmedDocked(now) ? "Docked"
            : fix.HasCurrentPosition(now) && fix.Docked == false ? "In space" : "Position unknown";

    private RouteFeature.WatchedRoute DemoShipRoute(bool camp)
    {
        var at = _computer.UtcNow.AddMinutes(-2);
        return camp
            ? new("Huola", "watching", 3, ["Auga", "Kourmonen", "Huola"],
                [new("Auga", "the Amamake gate", 1, "arrival", "likely_camp",
                    at.AddMinutes(-5), at, "Killmails", "3 observed losses") { Kills = 3 }],
                null, WatchOnly: false) { Checked = [true, true, false] }
            : new("Rens", "watching", 3, ["Osoggur", "Abudban", "Rens"], [], null, WatchOnly: false)
                { Checked = [true, true, false] };
    }

    private static Alert DemoTackle()
    {
        var at = DateTime.UtcNow.AddSeconds(-4);
        return new(at, 2, "combat", "Scrambled", RuleId: "fight.tackle",
            Delivery: new("demo-alt-tackle", 4, "Scrambled", 3, "Demo Hauler", "Dal",
                at, at.AddSeconds(20), at.AddMinutes(5), Source: "Hostile Pilot · Demo Ship"));
    }

    private static Alert DemoUndockCharge()
    {
        var at = DateTime.UtcNow.AddSeconds(-5);
        var delivery = GameLogFeature.UndockChargeDelivery(1, "Demo Pilot", at, ["Small Capacitor Booster II"]);
        return new(at, 2, "briefing", delivery.Title, RuleId: GameLogFeature.UndockChargeWarning, Delivery: delivery);
    }

    private static Alert DemoCamp()
    {
        var at = DateTime.UtcNow.AddMinutes(-2);
        return new(at, 2, "intel", "Three ship losses at the Amamake gate in Auga.", RuleId: "route.camp_ahead",
            SystemId: 30002537, Subject: "Amamake gate",
            Delivery: new("demo-camp", 1, "Likely gate camp", 1, "Demo Pilot", "Amamake gate · Auga",
                at, at.AddMinutes(3), at.AddMinutes(5), Source: "zKill · 3 observed losses"));
    }
}
