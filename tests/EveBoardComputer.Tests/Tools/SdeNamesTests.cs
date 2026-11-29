using EveBoardComputer.Sde;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public sealed class SdeNamesTests
{
    private static readonly SdeLite Sde = Build();

    private static SdeLite Build()
    {
        var sde = new SdeLite
        {
            Types =
            {
                [34] = new("Tritanium", 18, true, 0.01),
                [587] = new("Rifter", 25, true, 27289),
                [2454] = new("Hobgoblin I", 100, true, 5),
                [9999] = new("Rifter Blueprint (unpublished)", 105, false, 0.01),
            },
            Systems =
            {
                [30000142] = new("Jita", 0.95, 10000002, 20000020),
                [30002813] = new("Tama", 0.3, 10000002, 20000020),
            }
        };
        sde.Index();
        return sde;
    }

    [Fact]
    public void TypeName_FallsBackToTheId()
    {
        Assert.Equal("Tritanium", Sde.TypeName(34));
        Assert.Equal("999999", Sde.TypeName(999999));
        Assert.Equal("Jita", Sde.SystemName(30000142));
    }

    [Theory]
    [InlineData("Tritanium")]
    [InlineData("  tritanium ")]
    [InlineData("34")]
    public void TryResolveType_ByExactNameOrId(string text)
        => Assert.Equal((34L, "Tritanium"), Sde.TryResolveType(text));

    [Fact]
    public void TryResolveType_FuzzyOnlyWhenAsked()
    {
        Assert.Null(Sde.TryResolveType("Trit"));
        Assert.Equal((34L, "Tritanium"), Sde.TryResolveType("trit", fuzzy: true));
        Assert.Null(Sde.TryResolveType("", fuzzy: true));
    }

    [Fact]
    public void ResolveType_SuggestsNamesContainingTheText()
    {
        var ex = Assert.Throws<NotFoundException>(() => Sde.ResolveType("Trit"));
        Assert.Equal("Unknown item 'Trit'. Did you mean: Tritanium?", ex.Message);
    }

    [Fact]
    public void ResolveType_SuggestsCloseTypos_AndNamesTheKind()
    {
        var ex = Assert.Throws<NotFoundException>(() => Sde.ResolveType("Rifer", fuzzy: true, kind: "ship"));
        Assert.Equal("Unknown ship 'Rifer'. Did you mean: Rifter?", ex.Message);
        Assert.Equal(["Rifter"], ex.Suggestions);
    }

    [Fact]
    public void Fuzzy_NeverMatchesInsideAWord()
    {
        var sde = new SdeLite
        {
            Types =
            {
                [587] = new("Rifter", 25, true, 27289),
                [41503] = new("'Thurifer' Large Cap Battery", 38, true, 5),
                [17841] = new("Federation Navy Comet", 25, true, 2500),
            }
        };
        sde.Index();
        Assert.Null(sde.TryResolveType("Rifer", fuzzy: true));                       // a typo: suggest, don't guess
        Assert.Equal((17841L, "Federation Navy Comet"), sde.TryResolveType("comet", fuzzy: true)); // a word start
        Assert.Equal((17841L, "Federation Navy Comet"), sde.TryResolveType("navy comet", fuzzy: true));
        Assert.Equal((41503L, "'Thurifer' Large Cap Battery"), sde.TryResolveType("thurifer", fuzzy: true));
    }

    [Fact]
    public void ResolveType_NoSuggestionWhenNothingIsClose()
    {
        var ex = Assert.Throws<NotFoundException>(() => Sde.ResolveType("Megathron"));
        Assert.Equal("Unknown item 'Megathron'.", ex.Message);
    }

    [Theory]
    [InlineData("Jita")]
    [InlineData("jita")]
    [InlineData("30000142")]
    public void ResolveSystem_ByNameOrId(string text) => Assert.Equal(30000142, Sde.ResolveSystem(text));

    [Fact]
    public void ResolveSystem_DidYouMean()
    {
        Assert.Null(Sde.TryResolveSystem("Jitta"));
        var ex = Assert.Throws<NotFoundException>(() => Sde.ResolveSystem("Jitta"));
        Assert.Equal("Unknown system 'Jitta'. Did you mean: Jita?", ex.Message);
    }

    [Fact]
    public void Suggest_PrefersPrefixes_ThenShortNames()
        => Assert.Equal(["Hobgoblin I", "Hobgoblin II", "Imperial Navy Hobgoblin"],
            SdeNames.Suggest(["Imperial Navy Hobgoblin", "Hobgoblin II", "Hobgoblin I", "Hammerhead I"], "hobgoblin"));
}
