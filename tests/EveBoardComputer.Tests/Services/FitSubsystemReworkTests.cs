using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Services;

public sealed class FitSubsystemReworkTests
{
    private static readonly Lazy<SdeLite> StaticData = new(() =>
    {
        var sde = SdeService.BuildFromZip(TestData.SdeZip, CancellationToken.None);
        sde.Index();
        return sde;
    });

    [SdeTheory]
    [InlineData("Legion", "Energy Parasitic Complex", "Adaptive Augmenter", "Power Core Multiplier",
        "Drone Synthesis Projector", "Chassis Optimization", "Energy Parasitic Complex", "Augmented Antimatter Reactor")]
    [InlineData("Loki", "Immobility Drivers", "Adaptive Shielding", "Power Core Multiplier",
        "Turret Concurrence Registry", "Chassis Optimization", "Immobility Drivers", "Augmented Nuclear Reactor")]
    [InlineData("Proteus", "Friction Extension Processor", "Adaptive Augmenter", "Power Core Multiplier",
        "Dissonic Encoding Platform", "Gravitational Capacitor", "Friction Extension Processor", "Augmented Fusion Reactor")]
    [InlineData("Tengu", "Dissolution Sequencer", "Amplification Node", "Augmented Capacitor Reservoir",
        "Accelerated Ejection Bay", "Fuel Catalyst", "Augmented Graviton Reactor", "Electronic Efficiency Gate")]
    public void CompleteLegacyLayoutUsesCCPsCoreAndCargoRefund(string hull, string electronics, string defensive,
        string engineering, string offensive, string propulsion, string core, string refund)
    {
        var sde = StaticData.Value;
        var eft = string.Join('\n', $"[{hull}, 2017 fit]", $"{hull} Propulsion - {propulsion}", $"{hull} Engineering - {engineering}",
            $"{hull} Offensive - {offensive}", $"{hull} Electronics - {electronics}", $"{hull} Defensive - {defensive}");
        var fit = FitParser.Parse(eft, sde);
        Assert.Empty(fit.Unknown);
        Assert.Equal(4, fit.Modules.Count);
        var fittedCore = Assert.Single(fit.Modules, m => sde.Types[m.TypeId].GroupId == 958);
        Assert.Equal($"{hull} Core - {core}", sde.Types[fittedCore.TypeId].Name);
        Assert.Contains(fit.Resolutions, r => r.Note == $"2017 subsystem rework: Core = {hull} Core - {core}");

        var appraisal = MarketAdvisorTools.ParseItems(eft, sde);
        Assert.Empty(appraisal.Unknown);
        Assert.Equal(6, appraisal.Lines.Count); // hull, four fitted subsystems and the refund
        Assert.Contains(appraisal.Lines, l => l.Name == $"{hull} Core - {refund}");
    }

    [SdeFact]
    public void LooseItemsAndPartialLayoutsUseDocumentedConversions()
    {
        var sde = StaticData.Value;
        const string header = "[Tengu, 2017 partial]\n";
        const string electronics = "Tengu Electronics - Dissolution Sequencer\n";
        const string engineering = "Tengu Engineering - Augmented Capacitor Reservoir\n";
        var loose = FitParser.Parse(header + "30050", sde);
        Assert.Empty(loose.Unknown);
        Assert.Equal("Tengu Core - Electronic Efficiency Gate", sde.Types[Assert.Single(loose.Modules).TypeId].Name);
        Assert.Equal("converted to Tengu Core - Electronic Efficiency Gate", Assert.Single(loose.Resolutions).Note);

        var pair = FitParser.Parse(header + electronics + engineering, sde);
        var reversed = FitParser.Parse(header + engineering + electronics, sde);
        Assert.Equal("Tengu Core - Augmented Graviton Reactor", sde.Types[Assert.Single(pair.Modules).TypeId].Name);
        Assert.Equal(pair.Modules, reversed.Modules);

        var implied = FitParser.Parse(header + electronics + engineering + "Tengu Offensive - Rifling Launcher Pattern", sde);
        var impliedCore = Assert.Single(implied.Modules, m => sde.Types[m.TypeId].GroupId == 958);
        Assert.Equal("Tengu Core - Obfuscation Manifold", sde.Types[impliedCore.TypeId].Name);

        var explicitCore = FitParser.Parse(header + electronics + engineering + "Tengu Core - Electronic Efficiency Gate", sde);
        Assert.Equal("Tengu Core - Electronic Efficiency Gate", sde.Types[Assert.Single(explicitCore.Modules).TypeId].Name);
    }

    [SdeFact]
    public void FittingExportKeepsOnlyOneCoreAndUsesTheLooseDefenseForAnInvalidProteusRow()
    {
        var sde = StaticData.Value;
        var dogma = DogmaData.Build(TestData.SdeZip, sde, CancellationToken.None);
        const string eft = """
            [Proteus, 2017 fit]
            Proteus Electronics - Emergent Locus Analyzer
            Proteus Defensive - Warfare Processor
            Proteus Engineering - Supplemental Coolant Injector
            Proteus Offensive - Dissonic Encoding Platform
            Proteus Propulsion - Localized Injectors
            """;
        var fit = ActionTools.EftToFitting(eft, sde, dogma);
        Assert.Empty(fit.Unknown);
        Assert.Equal(4, fit.Items.Count(i => i.Flag.StartsWith("SubSystemSlot", StringComparison.Ordinal)));
        Assert.Equal("Proteus Core - Augmented Fusion Reactor", sde.Types[Assert.Single(fit.Items, i => i.Flag == "Cargo").TypeId].Name);
        Assert.Contains(fit.Resolutions, r => r.Note == "2017 subsystem rework: Defensive = Proteus Defensive - Augmented Plating (loose conversion)");
        Assert.All(fit.Items, item => Assert.StartsWith("Proteus ", sde.Types[item.TypeId].Name));
    }
}
