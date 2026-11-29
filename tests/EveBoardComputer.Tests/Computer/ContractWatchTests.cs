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
        Assert.Equal("contracts", summary.Payload!.Value.GetProperty("page").GetString());
        ContractWatchFeature.PublishMatches(bus, sde, "Rifter", later, seen, firstCheck: false);
        Assert.Equal(4, bus.Recent(10).Count);
        Assert.DoesNotContain(5, seen);
        ContractWatchFeature.PublishMatches(bus, sde, "Rifter", later, seen, firstCheck: false);
        Assert.Equal(new long[] { 2, 3, 4, 5 }, bus.Recent(10).Where(a => a.RuleId == "contract.find")
            .Select(a => a.Payload!.Value.GetProperty("contract_id").GetInt64()).Order());
    }

    private static ContractFinder.Deal Deal(long id)
        => new(id, 30000142, "Jita", 0, 0.9, new ContractAppraiser.Appraisal(50, 100, 90, 40, 50,
            [new("Rifter", 1, 100, null)], [], [], false), new PublicContract { ContractId = id });
}
