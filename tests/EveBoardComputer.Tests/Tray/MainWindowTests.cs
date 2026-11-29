using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

public sealed class MainWindowTests
{
    [Fact]
    public void DesktopInterruptionsUseContactTackleAndTheNextGate()
    {
        var alert = new Alert(DateTime.UtcNow, 2, "combat", "Example");
        Assert.True(TrayApp.IsDesktopAlert(alert with { RuleId = "fight.player" }));
        Assert.True(TrayApp.IsDesktopAlert(alert with { RuleId = "fight.tackle" }));
        Assert.False(TrayApp.IsDesktopAlert(alert with { RuleId = "fight.leave" }));
        Assert.False(TrayApp.IsDesktopAlert(alert with { RuleId = "contract.find" }));

        var gate = alert with { RuleId = "route.camp_ahead", Payload = JsonSerializer.SerializeToElement(new { jumps = 1 }) };
        Assert.True(TrayApp.IsDesktopAlert(gate));
        Assert.False(TrayApp.IsDesktopAlert(gate with { Priority = 1 }));
        Assert.False(TrayApp.IsDesktopAlert(gate with { Payload = JsonSerializer.SerializeToElement(new { jumps = 2 }) }));
    }

    [Fact]
    public void ContractLinksUseTheRuleAndTypedSubjectAndRange()
    {
        var payload = JsonSerializer.SerializeToElement(new { contract_id = 123, jumps = 15 });
        var contract = new Alert(DateTime.UtcNow, 1, "market", "Unrelated text", RuleId: "contract.find", Subject: "Republic Fleet & Co", Payload: payload);

        Assert.Equal(("Open Contracts", "contracts?want=Republic%20Fleet%20%26%20Co&jumps=15", true), MainWindow.AlertActionFor(contract)!.Value);
        Assert.Equal(("Open Contracts", "contracts?want=Confessor%2C%20Hecate", true),
            MainWindow.AlertActionFor(contract with { RuleId = "contract.first", Subject = "Confessor, Hecate", Payload = null })!.Value);
        Assert.Null(MainWindow.AlertActionFor(contract with { RuleId = "market.undercut", Text = "Contract: Confessor" }));
    }

    [Fact]
    public void KillAlertHasAnExplicitOpenKillAction()
    {
        const string url = "https://zkillboard.com/kill/123/";
        var kill = new Alert(DateTime.UtcNow, 2, "kill", "Nearby kill", url);

        Assert.Equal(("Open kill", url, false), MainWindow.AlertActionFor(kill)!.Value);
        Assert.Null(MainWindow.AlertActionFor(kill with { Url = "https://example.com/kill/123/" }));
    }

    [Fact]
    public void PhonePairing_HasALocalLinkWithoutLanAddresses()
    {
        var (here, phone) = MainWindow.PairingLinks(8790, "0427", []);

        Assert.Equal("http://localhost:8790/#pair=0427", here.AbsoluteUri);
        Assert.Empty(phone);
        Assert.False(MainWindow.CanOpen(here.AbsoluteUri));
        Assert.True(MainWindow.CanOpen("https://zkillboard.com/kill/1/"));
        Assert.True(MainWindow.CanOpen(Path.GetTempPath()));
    }

    [Theory]
    [InlineData("http://192.168.1.4:8790", "local network", "LAN")]
    [InlineData("http://100.64.0.10:8790", "Tailscale", "Tailscale")]
    public void PhonePairing_UsesTheAvailableNetwork(string url, string kind, string label)
    {
        var (_, phone) = MainWindow.PairingLinks(8790, "0427", [(url, kind)]);

        Assert.Equal(($"{url}/#pair=0427", label), Assert.Single(phone));
    }

    [Fact]
    public void PhonePairing_ListsTailscaleBeforeLanRegardlessOfDiscoveryOrder()
    {
        var (_, phone) = MainWindow.PairingLinks(8790, "0427",
        [
            ("http://192.168.1.4:8790", "local network"),
            ("http://192.168.1.5:8790", "local network"),
            ("http://100.64.0.10:8790", "Tailscale"),
        ]);

        Assert.Equal([("http://100.64.0.10:8790/#pair=0427", "Tailscale"), ("http://192.168.1.4:8790/#pair=0427", "LAN")], phone);
    }
}
