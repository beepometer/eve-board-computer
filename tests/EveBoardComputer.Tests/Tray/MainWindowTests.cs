using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

public sealed class MainWindowTests
{
    [Theory]
    [InlineData("Default", null, true, true)]
    [InlineData("Urgent", 2, true, true)]
    [InlineData("Notable", 1, true, true)]
    [InlineData("No speech", 2, true, false)]
    [InlineData("Off", null, false, true)]
    public void DesktopAlertMode_RoundTripsAndPreservesUrgencyWhenSuppressingSpeech(string mode, int? priority, bool enabled, bool speak)
    {
        var rule = MainWindow.AlertRuleFor(mode, new EventRule { Priority = 2 });
        Assert.Equal(mode, MainWindow.AlertModeFor(rule));
        Assert.Equal(priority, rule?.Priority);
        Assert.Equal(enabled, rule?.Enabled ?? true);
        Assert.Equal(speak, rule?.Speak ?? true);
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
        var (here, phone) = MainWindow.PairingLinks(8790, "one device", []);

        Assert.Equal("http://localhost:8790/#pair=one%20device", here.AbsoluteUri);
        Assert.Null(phone);
        Assert.False(MainWindow.CanOpen(here.AbsoluteUri));
        Assert.True(MainWindow.CanOpen("https://zkillboard.com/kill/1/"));
        Assert.True(MainWindow.CanOpen(Path.GetTempPath()));
    }

    [Fact]
    public void PhonePairing_UsesTheLanAddressForTheQrCode()
    {
        var (here, phone) = MainWindow.PairingLinks(8790, "123456", [("http://192.168.1.4:8790", "local network")]);

        Assert.Equal("http://localhost:8790/#pair=123456", here.AbsoluteUri);
        Assert.Equal("http://192.168.1.4:8790/#pair=123456", phone);
    }
}
