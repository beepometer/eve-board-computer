using System.Globalization;
using EveBoardComputer.Services;

namespace EveBoardComputer.Tests.Tools;

public sealed class FormatTests
{
    [Theory]
    [InlineData(1_250_000_000, "1.25B")]
    [InlineData(3_400_000, "3.4M")]
    [InlineData(120_400, "120k")]
    [InlineData(950, "950")]
    [InlineData(-2_500_000, "-2.5M")]
    public void Isk_IsShort(double v, string text) => Assert.Equal(text, Format.Isk(v));

    [Fact]
    public void Isk_IgnoresTheWindowsCulture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal("1.25B", Format.Isk(1_250_000_000));
            Assert.Equal("1,234,567", Format.Number(1_234_567));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData(2_000_000_000, "2 billion ISK")]
    [InlineData(3_450_000, "3.5 million ISK")]
    [InlineData(120_000, "120 thousand ISK")]
    public void IskWords_ReadAloud(double v, string text) => Assert.Equal(text, Format.IskWords(v));

    [Theory]
    [InlineData(0, "0m")]
    [InlineData(0.2, "1m")]
    [InlineData(59, "59m")]
    [InlineData(135, "2h 15m")]
    [InlineData(60 * 24 * 3 + 60 * 4, "3d 4h")]
    public void Duration_ReadsLikeTheGame(double minutes, string text) => Assert.Equal(text, Format.Duration(minutes));

    [Theory]
    [InlineData(0, "0")]
    [InlineData(1, "I")]
    [InlineData(4, "IV")]
    [InlineData(5, "V")]
    [InlineData(7, "VII")]
    [InlineData(14, "XIV")]
    public void Roman_SkillLevelsAndPlanets(long n, string text) => Assert.Equal(text, Format.Roman(n));
}
