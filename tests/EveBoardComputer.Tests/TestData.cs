namespace EveBoardComputer.Tests;

/// <summary>
/// Where integration tests find CCP's SDE and the wormhole table. Set EVEBC_SDE_ZIP
/// (and EVEBC_WORMHOLES_CSV) or install the data with the app; tests that need it skip otherwise.
/// </summary>
public static class TestData
{
    public static string SdeZip => Environment.GetEnvironmentVariable("EVEBC_SDE_ZIP") is { Length: > 0 } z
        ? z : Path.Combine(DataPaths.Sde, "sde.zip");

    public static string WormholesCsv => Environment.GetEnvironmentVariable("EVEBC_WORMHOLES_CSV") is { Length: > 0 } w
        ? w : Path.Combine(DataPaths.Wormholes, "system_static.csv");
}
