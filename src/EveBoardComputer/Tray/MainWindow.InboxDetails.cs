using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.DependencyInjection;
using ContractMatch = EveBoardComputer.Computer.ContractWatchFeature.ContractMatch;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private ContractMatch? _contract;

    private static string Price(double value) => $"{Format.Isk(value)} ISK";

    private void ShowContract(ContractMatch match)
    {
        _timerEvent = null;
        _contract = match;
        ShowPage("Timers");
    }

    private Control ContractPage()
    {
        var page = Page();
        page.Controls.Add(Row(Action("‹ Timers", () => ShowTimers(_history))));
        page.Controls.Add(Heading("Contract", utc: true));
        var match = _contract!;
        var pilot = Characters().FirstOrDefault(c => c.CharacterId == match.PilotId);
        if (pilot is null && _computer.IsDemo && match.PilotId == 2)
            pilot = new StoredCharacter(2, "Demo Trader", "", [], DateTimeOffset.UtcNow);
        var expired = match.Expires <= _computer.UtcNow;
        var card = Column(card: true);
        page.Controls.Add(card);
        card.Controls.Add(Section(match.Name));
        card.Controls.Add(Caption($"#{match.ContractId} · {pilot?.Name ?? "Pilot unavailable"}"));
        card.Controls.Add(Caption(match.Location, color: Theme.Text));
        card.Controls.Add(Caption($"{match.PickupRisk} · {Galaxy.DisplaySecurity(match.Security)} sec"
            + (match.Jumps is { } jumps ? $" · {jumps} {(jumps == 1 ? "jump" : "jumps")}" : ""),
            color: match.Security < 0.5 ? Theme.Warn : Theme.Dim));
        card.Controls.Add(Row(DataField(match.Buyout ? "Buyout" : "Price"), DataField($"{match.Price:N2} ISK", 170)
            .Also(l => l.ForeColor = Theme.Text)));
        if (match.PartsValue is { } value)
        {
            var comparison = match.DiscountPct switch
            {
                > 0 => $"{match.DiscountPct:0.#}% below",
                < 0 => $"{-match.DiscountPct:0.#}% above",
                _ => "At estimate"
            };
            card.Controls.Add(Row(DataField("Jita parts est."), DataField(Price(value), 170), DataField(comparison, 160)));
        }
        else card.Controls.Add(Caption("Valuation incomplete", color: Theme.Warn));
        card.Controls.Add(match.SnapshotAt is { } at
            ? Row(DataField("Snapshot"), DataField(EveTime.Age(at, _computer.UtcNow), 170))
            : Row(DataField("Scanned"), DataField(EveTime.Stamp(match.Checked), 170)));
        card.Controls.Add(Row(DataField(expired ? "Expired" : "Expires").Also(l => l.ForeColor = expired ? Theme.Warn : Theme.Dim),
            DataField(EveTime.Stamp(match.Expires), 170)));
        if (!expired && pilot is not null)
        {
            var open = ActionButton("Open contract in EVE", primary: true);
            BindAction(open, () => OpenContractAsync(match, pilot, open));
            card.Controls.Add(open);
        }

        var contents = Column(card: true);
        contents.Controls.Add(Section("Included"));
        foreach (var line in match.Included)
            contents.Controls.Add(Caption($"{line.Quantity:N0} × {line.Name}" + (line.UnitValue is null ? " · Unpriced" : ""), color: Theme.Text));
        page.Controls.Add(contents);
        if (!expired) _refreshPage = () =>
        {
            if (match.Expires > _computer.UtcNow) return;
            ShowPage("Timers");
        };
        return page;

        static Label DataField(string text, int width = 114) => Field(text, width).Also(label =>
        {
            label.Height = 25;
            label.Margin = new Padding(0, 1, 8, 1);
        });
    }

    private async Task OpenContractAsync(ContractMatch match, StoredCharacter pilot, Button button)
    {
        if (match.Expires <= _computer.UtcNow) { ShowPage("Timers"); return; }
        if (_computer.IsDemo) return;
        button.Enabled = false;
        try
        {
            if (!await GrantAsync(pilot, ActionTools.OpenWindowScope) || button.IsDisposed || match.Expires <= _computer.UtcNow) return;
            var me = _services.GetRequiredService<CharacterDataService>();
            await ActionTools.OpenContractAsync(me, _sso, me.RequireCharacter(pilot.CharacterId), match.ContractId, _lifetime.Token);
            if (!button.IsDisposed)
            {
                ShowPage("Timers");
                Feedback("Request sent", Theme.Good);
            }
        }
        catch (Exception ex) when (ex is NotLoggedInException or SsoException or EsiApiException or HttpRequestException
            or System.Text.Json.JsonException)
        {
            if (!button.IsDisposed) Feedback(ex is NotLoggedInException or SsoException ? $"Reconnect {pilot.Name}" : "Contract unavailable", Theme.Warn);
        }
        finally { if (!button.IsDisposed) button.Enabled = true; }
    }

    private T Demo<T>(string key) => WebUiDemo.Detail<T>(key, _computer.UtcNow);

    private Alert DemoContractEvent()
    {
        var match = Demo<ContractMatch>("contract");
        return new Alert(match.Checked, 1, "market", $"{match.Name} · {Price(match.Price)} · Amarr", RuleId: "contract.find",
            Payload: JsonSerializer.SerializeToElement(new { contract_id = match.ContractId, match }, AlertJournal.LineJson))
            { CharacterId = match.PilotId };
    }

    internal void ShowContractDemo(bool expired)
    {
        _contract = Demo<ContractMatch>("contract");
        if (expired) _contract = _contract with { Expires = _computer.UtcNow.AddMinutes(-3) };
        ShowPage("Timers");
    }

    internal void ShowLossDemo() => OpenEvent(Demo<Alert>("loss-event"));
}
