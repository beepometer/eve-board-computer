using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

public sealed class MainWindowTests
{
    [Fact]
    public void ReturningFromHaulKeepsTheQuoteBoundToTheTaxPilot()
    {
        var now = DateTimeOffset.UtcNow;
        var quote = new TradingOpportunities.Haul("Tritanium", 34, 500, 5, 1_000, 1_500, 500,
            new(now.AddMinutes(-1), now.AddMinutes(5)), 5, 5);
        var trip = new MainWindow.HaulTrip(TradeHubs.All[0], TradeHubs.All[1], quote, 2, "Trading Alt");

        Assert.True(trip.Fresh(now));
        Assert.Equal("Trading Alt", trip.PilotName);
        Assert.True(trip.MatchesPilot(2));
        Assert.False(trip.MatchesPilot(1));
        Assert.False(trip.MatchesPilot(null));
    }

    [Theory]
    [InlineData(true, 1, "1 job ready")]
    [InlineData(true, 3, "3 jobs ready")]
    [InlineData(false, 3, "Jobs ready")]
    public void DeadlineCountRequiresCompleteCoverage(bool complete, int count, string label)
    {
        Assert.Equal(label, MainWindow.DeadlineLabel(new("jobs_ready", Count: count), complete));
    }

    [Theory]
    [InlineData("contract.first")]
    [InlineData("contract.find")]
    public void ContractWatchHasNoBrowserAction(string rule)
    {
        var contract = new Alert(DateTime.UtcNow, 1, "market", "Contract watch", RuleId: rule);
        Assert.Null(MainWindow.AlertActionFor(contract));
        Assert.Null(MainWindow.AlertActionFor(contract with { RuleId = "market.undercut" }));
    }

    [Fact]
    public void UnreleasedNotesUseCurrentNavigation()
    {
        var changelog = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CHANGELOG.md"));
        var unreleased = changelog.Split("## Unreleased", 2)[1].Split("\n## ", 2)[0];
        Assert.Contains("Inbox contains alert history, contract matches, and fight reviews", unreleased);
        Assert.Contains("Track and Clear", unreleased);
        Assert.Contains("Open Review from Inbox", unreleased);
        Assert.DoesNotContain("Alerts holds", unreleased);
        Assert.DoesNotContain("Contracts holds", unreleased);
        Assert.DoesNotContain("tank estimate", unreleased);
    }

    [Fact]
    public void KillAlertHasAnExplicitOpenKillAction()
    {
        const string url = "https://zkillboard.com/kill/123/";
        var kill = new Alert(DateTime.UtcNow, 2, "kill", "Nearby kill", url);

        Assert.Equal(("Open kill", url), MainWindow.AlertActionFor(kill)!.Value);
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
