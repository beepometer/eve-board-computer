using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tests.Computer.Replay;

namespace EveBoardComputer.Tests.Computer;

public sealed class ContractWatchTests
{
    [Fact]
    public void WatchAnnouncesOverflowOnTheNextRound()
    {
        var options = new ComputerOptions();
        var bus = new AlertBus(new SettingsStore(null), options, new RecordingSpeech(), new AlertJournal(null), []);
        var seen = new HashSet<long>();
        var sde = new SdeLite();
        var prime = Deal(1);
        var later = Enumerable.Range(2, 4).Select(id => Deal(id)).Prepend(prime).ToList();

        ContractWatchFeature.PublishMatches(bus, sde, "Rifter", [prime], seen, firstCheck: true);
        var summary = Assert.Single(bus.Recent(10));
        Assert.Equal(1, summary.Payload!.Value.GetProperty("count").GetInt32());
        ContractWatchFeature.PublishMatches(bus, sde, "Rifter", later, seen, firstCheck: false);
        Assert.Equal(4, bus.Recent(10).Count);
        Assert.DoesNotContain(5, seen);
        ContractWatchFeature.PublishMatches(bus, sde, "Rifter", later, seen, firstCheck: false);
        Assert.Equal(new long[] { 2, 3, 4, 5 }, bus.Recent(10).Where(a => a.RuleId == "contract.find")
            .Select(a => a.Payload!.Value.GetProperty("contract_id").GetInt64()).Order());
    }

    [Fact]
    public void PartialValuationCanMatchAPriceCapButHasNoDiscount()
    {
        var source = Deal(42);
        source.Appraisal.Included.Add(new("Abyssal Heat Sink", 1, null, null));
        var config = new ComputerConfig { ContractMinDiscount = 20 };
        Assert.False(ContractWatchFeature.Qualifies(source, config));
        config.ContractMaxPrice = 60;
        Assert.True(ContractWatchFeature.Qualifies(source, config));
        var detail = ContractWatchFeature.Describe(source, 77, DateTime.UtcNow);
        Assert.Equal(50, detail.Price);
        Assert.Null(detail.PartsValue);
        Assert.Null(detail.DiscountPct);
    }

    [Fact]
    public void AContractAlertKeepsTheExactListingAndPilot()
    {
        var bus = new AlertBus(new SettingsStore(null), new ComputerOptions(), new RecordingSpeech(), new AlertJournal(null), []);
        var at = DateTime.UtcNow;
        ContractWatchFeature.PublishMatches(bus, new SdeLite(), "Rifter", [Deal(41), Deal(42)], [], firstCheck: false,
            characterId: 77, checkedAt: at);
        var events = bus.Recent(10);
        var detail = ContractWatchFeature.FromAlert(events[0]);
        Assert.NotNull(detail);
        Assert.Equal(41, detail.ContractId);
        Assert.Equal(77, detail.PilotId);
        Assert.Equal(at, detail.Checked);
        Assert.Equal(42, ContractWatchFeature.FromAlert(events[1])?.ContractId);
        Assert.Null(ContractWatchFeature.FromAlert(events[0] with { CharacterId = 88 }));
    }

    private static ContractFinder.Deal Deal(long id)
        => new(id, 30000142, "Jita", 0, 0.9, new ContractAppraiser.Appraisal(50, 100, 90, 40, 50,
            [new("Rifter", 1, 100, null)], [], [], false), new PublicContract { ContractId = id });
}
