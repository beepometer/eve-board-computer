using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.DependencyInjection;
using ContractMatch = EveBoardComputer.Computer.ContractWatchFeature.ContractMatch;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private ContractMatch? _contract;
    private string? _reviewId;
    private bool _confirmContract;

    private void AddContractMatches(Control page)
    {
        var card = Column(card: true);
        card.Visible = false;
        page.Controls.Add(card);
        (DateTime? Checked, bool Partial, string? Want, long? PilotId) previous = default;
        ContractMatch[] items = [];
        Refresh();
        if (!_computer.IsDemo) _refreshPage += Refresh;

        void Refresh()
        {
            var pilot = Followed(Characters());
            var matches = _computer.IsDemo
                ? new ContractWatchFeature.MatchList("Confessor, heat sinks", _computer.UtcNow.AddMinutes(-6), false,
                    [Demo<ContractMatch>("contract"), Demo<ContractMatch>("contract-partial")])
                : _computer.Feature<ContractWatchFeature>()?.Matches(pilot?.CharacterId);
            var state = (matches?.Checked, matches?.Partial == true, matches?.Want, pilot?.CharacterId);
            var current = matches?.Items ?? [];
            if (previous == state && items.SequenceEqual(current)) return;
            previous = state;
            items = current;
            card.Visible = matches is not null;
            card.SuspendLayout();
            foreach (Control child in card.Controls.Cast<Control>().ToArray()) child.Dispose();
            if (matches is not null)
            {
                card.Controls.Add(Section("Watch matches"));
                card.Controls.Add(Caption(string.Join(" · ", new[] { pilot?.Name, matches.Want,
                    matches.Checked is null ? "Awaiting scan" : matches.Partial ? "Partial scan" : null }.OfType<string>())));
                if (matches.Checked is not null && !matches.Partial && items.Length == 0) card.Controls.Add(Caption("No matches"));
                foreach (var match in items)
                {
                    card.Controls.Add(Row(Action(match.Name, () => ShowContract(match), width: 180),
                        Caption($"{Price(match.Price)} · {match.Location}", 380, Theme.Text)
                            .Also(l => l.Margin = new Padding(0, 12, 0, 0))));
                }
            }
            if (!_updating)
            {
                foreach (Control child in card.Controls) child.Scale(new SizeF(S, S));
                Theme.Apply(card);
            }
            card.ResumeLayout();
        }
    }

    private static string Price(double value) => $"{ContractAppraiser.Isk(value)} ISK";

    private void ShowContract(ContractMatch match)
    {
        _contract = match;
        _confirmContract = false;
        ShowPage("Contract");
    }

    private Control ContractPage()
    {
        var page = Page();
        page.Controls.Add(Row(Action("‹ Inbox", () => ShowInbox(_history))));
        page.Controls.Add(Heading("Contract"));
        var match = _contract!;
        var pilot = Characters().FirstOrDefault(c => c.CharacterId == match.PilotId);
        var expired = match.Expires <= _computer.UtcNow;
        var card = Column(card: true);
        page.Controls.Add(card);
        card.Controls.Add(Section(match.Name));
        card.Controls.Add(Caption($"#{match.ContractId} · {pilot?.Name ?? "Pilot unavailable"}"));
        card.Controls.Add(Caption(match.Location, color: Theme.Text));
        card.Controls.Add(Caption($"{match.PickupRisk} · {match.Security:0.0} sec"
            + (match.Jumps is { } jumps ? $" · {jumps} {(jumps == 1 ? "jump" : "jumps")}" : ""),
            color: match.Security < 0.5 ? Theme.Warn : Theme.Dim));
        card.Controls.Add(Row(Field(match.Buyout ? "Buyout" : "Price"), Field($"{match.Price:N2} ISK", 170)
            .Also(l => l.ForeColor = Theme.Text)));
        if (match.PartsValue is { } value)
        {
            var comparison = match.DiscountPct switch
            {
                > 0 => $"{match.DiscountPct:0.#}% below",
                < 0 => $"{-match.DiscountPct:0.#}% above",
                _ => "At estimate"
            };
            card.Controls.Add(Row(Field("Jita parts est."), Field(Price(value), 170), Field(comparison, 160)));
        }
        else card.Controls.Add(Caption("Valuation incomplete", color: Theme.Warn));
        card.Controls.Add(Caption($"Scanned {Stamp(match.Checked)}"));
        card.Controls.Add(Caption(expired ? $"Expired {Stamp(match.Expires)}" : $"Expires {Stamp(match.Expires)}",
            color: expired ? Theme.Warn : Theme.Dim));
        if (!expired && pilot is not null)
        {
            if (_confirmContract)
            {
                card.Controls.Add(Caption($"Open {match.Name} #{match.ContractId} for {pilot.Name}?", color: Theme.Text));
                var confirm = ActionButton("Open contract", primary: true);
                BindAction(confirm, () => OpenContractAsync(match, pilot, confirm));
                card.Controls.Add(Row(confirm, Action("Cancel", () => { _confirmContract = false; ShowPage("Contract"); })));
            }
            else card.Controls.Add(Action("Open in EVE", () => { _confirmContract = true; ShowPage("Contract"); }, primary: true));
        }

        var contents = Column(card: true);
        contents.Controls.Add(Section("Included"));
        foreach (var line in match.Included)
            contents.Controls.Add(Caption($"{line.Quantity:N0} × {line.Name}" + (line.UnitValue is null ? " · Unpriced" : ""), color: Theme.Text));
        page.Controls.Add(contents);
        if (!expired) _refreshPage = () =>
        {
            if (match.Expires > _computer.UtcNow) return;
            _confirmContract = false;
            ShowPage("Contract");
        };
        return page;
    }

    private async Task OpenContractAsync(ContractMatch match, StoredCharacter pilot, Button button)
    {
        if (match.Expires <= _computer.UtcNow) { ShowPage("Contract"); return; }
        if (_computer.IsDemo) return;
        button.Enabled = false;
        try
        {
            await ActionTools.OpenContractAsync(_services.GetRequiredService<CharacterDataService>(), _sso, pilot, match.ContractId, _lifetime.Token);
            if (!button.IsDisposed)
            {
                _confirmContract = false;
                ShowPage("Contract");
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

    internal void ReviewLastFight() => ShowReview(null);

    private void ShowReview(string? id)
    {
        _reviewId = id;
        ShowPage("Review");
    }

    private Control ReviewPage()
    {
        var page = Page();
        page.Controls.Add(Row(Action("‹ Inbox", () => ShowInbox(_history))));
        page.Controls.Add(Heading(_reviewId is null ? "Last fight" : "Fight review"));
        var trust = _computer.Feature<TrustFeature>();
        var pilot = Followed(Characters());
        FightReview? LoadReview() => _computer.IsDemo ? Demo<FightReview>(_reviewId == "loss-131000999" ? "loss" : "fight")
            : _reviewId is { } id ? trust?.Review(id) : trust?.LatestReview(pilot?.CharacterId);
        var fight = LoadReview();
        var card = Column(card: true);
        page.Controls.Add(card);
        if (fight is null)
        {
            card.Controls.Add(Caption(_reviewId is null ? "No fights" : "Fight unavailable"));
            _refreshPage = () => { if (LoadReview() is not null) ShowPage("Review"); };
            return page;
        }

        card.Controls.Add(Section(string.Join(" · ", new[] { fight.Ship ?? "Unknown ship", fight.System }.OfType<string>())));
        card.Controls.Add(Caption(string.Join(" · ", new[] { fight.Pilot ?? Characters().FirstOrDefault(c => c.CharacterId == fight.PilotId)?.Name,
            Stamp(fight.At), fight.KillmailOnly ? "Killmail only" : "Combat log" }.OfType<string>())));
        card.Controls.Add(Caption(fight.Outcome, color: fight.KillmailId is null ? Theme.Good : Theme.Bad));
        if (fight.Attackers is { } attackers) card.Controls.Add(Caption(attackers, color: Theme.Text));
        if (fight.DamageTaken is { } taken && fight.DamageDealt is { } dealt)
            card.Controls.Add(Caption($"Logged damage · {taken:N0} taken · {dealt:N0} dealt"));
        if (fight.Change is { } change) card.Controls.Add(Caption(change, color: Theme.Text));
        var actions = Row(Action("Copy Claude prompt", () =>
        {
            Clipboard.SetText(EvePrompts.ReviewPrompt(fight));
            Feedback("Copied", Theme.Good);
        }));
        if (long.TryParse(fight.KillmailId, out var mail) && mail > 0)
            actions.Controls.Add(Action("zKillboard", () => Open($"https://zkillboard.com/kill/{mail}/")));
        card.Controls.Add(actions);

        if (fight.Estimate is not null || fight.Counterfactual is not null)
        {
            var estimates = Column(card: true);
            estimates.Controls.Add(Section("Estimates"));
            if (fight.Estimate is { } e)
            {
                estimates.Controls.Add(Caption(Stamp(e.At, seconds: true)));
                var metrics = new[] { e.Tank, e.IncomingDps is { } incoming ? $"{incoming:0} incoming DPS" : null,
                    e.OutgoingDps is { } outgoing ? $"{outgoing:0} outgoing DPS" : null,
                    e.TimeToHull is { } hull ? $"{hull:0} s to hull" : null }.OfType<string>();
                estimates.Controls.Add(Caption(string.Join(" · ", metrics), color: Theme.Text));
            }
            if (fight.Counterfactual is { } estimate)
                estimates.Controls.Add(Caption(estimate.StartsWith("Estimate: ", StringComparison.Ordinal) ? estimate[10..] : estimate, color: Theme.Text));
            page.Controls.Add(estimates);
        }

        if (!fight.KillmailOnly && fight.Timeline.Count > 0)
        {
            var timeline = Column(card: true);
            timeline.Controls.Add(Section("Timeline · UTC"));
            foreach (var moment in fight.Timeline)
            {
                var evidence = Column();
                evidence.Controls.Add(Caption(moment.Text, 470, Theme.Text));
                if (moment.Outcome is not null and not "fact")
                    evidence.Controls.Add(Caption(string.Join(" · ", new[] { moment.Outcome, moment.Evidence }.OfType<string>()), 470));
                timeline.Controls.Add(Row(Caption(moment.At.ToString("HH:mm:ss"), 82)
                    .Also(l => l.MinimumSize = new Size(82, 0)), evidence));
            }
            page.Controls.Add(timeline);
        }
        return page;
    }

    private static string Stamp(DateTime at, bool seconds = false) => at.ToString(seconds ? "MMM d, HH:mm:ss 'UTC'" : "MMM d, HH:mm 'UTC'");

    private T Demo<T>(string key) => WebUiDemo.Detail<T>(key, _computer.UtcNow);

    private Alert DemoContractEvent()
    {
        var match = Demo<ContractMatch>("contract");
        return new Alert(match.Checked, 1, "market", $"{match.Name} · {Price(match.Price)} · Amarr", RuleId: "contract.find",
            Payload: JsonSerializer.SerializeToElement(new { contract_id = match.ContractId, match }, AlertJournal.LineJson))
            { CharacterId = match.PilotId };
    }

    internal void ShowContractDemo(bool partial = false, bool confirm = false, bool expired = false)
    {
        if (!partial && !confirm && !expired)
        {
            OpenEvent(DemoContractEvent());
            return;
        }
        _contract = Demo<ContractMatch>(partial ? "contract-partial" : "contract");
        if (expired) _contract = _contract with { Expires = _computer.UtcNow.AddMinutes(-3) };
        _confirmContract = confirm;
        ShowPage("Contract");
    }

    internal void ShowLossDemo() => OpenEvent(Demo<Alert>("loss-event"));
}
