namespace EveBoardComputer.Tests;

/// <summary>
/// Where integration tests find CCP's SDE and the wormhole table. Set EVEBC_SDE_ZIP
/// (and EVEBC_WORMHOLES_CSV) or install the data with the app; tests marked
/// <see cref="SdeFactAttribute"/> / <see cref="SdeTheoryAttribute"/> show as skipped otherwise.
/// </summary>
public static class TestData
{
    private static string SourceSdeZip => Environment.GetEnvironmentVariable("EVEBC_SDE_ZIP") is { Length: > 0 } z
        ? Path.GetFullPath(z) : Path.Combine(DataPaths.Sde, "sde.zip");

    private static readonly Lazy<string> SdeFixture = new(() =>
    {
        var zip = SourceSdeZip;
        if (!File.Exists(zip) || Path.GetFileName(zip).Equals("sde.zip", StringComparison.OrdinalIgnoreCase))
            return zip;

        var folder = Directory.CreateTempSubdirectory("evebc-sde-fixture-");
        try { StageSde(zip, folder.FullName); }
        catch
        {
            folder.Delete(recursive: true);
            throw;
        }
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { folder.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
        return Path.Combine(folder.FullName, "sde.zip");
    });

    public static string SdeZip => SdeFixture.Value;

    internal static void StageSde(string archive, string folder)
        => File.Copy(archive, Path.Combine(folder, "sde.zip"));

    public static string WormholesCsv => Environment.GetEnvironmentVariable("EVEBC_WORMHOLES_CSV") is { Length: > 0 } w
        ? w : Path.Combine(DataPaths.Wormholes, "system_static.csv");

    /// <summary>WormholeSystems' tables (systems, holes, effects, signatures).</summary>
    public static string WormholesDir => Environment.GetEnvironmentVariable("EVEBC_WORMHOLES_DIR") is { Length: > 0 } d
        ? d : DataPaths.Wormholes;

    public static bool HasSde => File.Exists(SourceSdeZip);
    public static bool HasWormholes => File.Exists(WormholesCsv);
    public static bool HasWormholeTables => global::EveBoardComputer.Sde.WormholeData.Files.All(f => File.Exists(Path.Combine(WormholesDir, f)));

    /// <summary>Why a static-data test cannot run here, or null when it can.</summary>
    internal static string? MissingData(bool sde, bool wormholes)
    {
        if (sde && !HasSde)
            return $"CCP's static data not found at {SourceSdeZip} (set EVEBC_SDE_ZIP).";
        if (wormholes && !HasWormholes)
            return $"Wormhole statics not found at {WormholesCsv} (set EVEBC_WORMHOLES_CSV).";
        return null;
    }

    /// <summary>For a data-gated test whose data vanished after discovery: fail loudly, never pass empty.</summary>
    internal static InvalidOperationException NoData() => new("Static data expected by this test is missing.");
}

/// <summary>A fact that needs CCP's static data: skipped (and reported as skipped) when it is not installed.</summary>
public sealed class SdeFactAttribute : FactAttribute
{
    private bool _wormholes;

    public SdeFactAttribute() => Skip = TestData.MissingData(sde: true, wormholes: false);

    /// <summary>Also needs the wormhole statics table.</summary>
    public bool Wormholes
    {
        get => _wormholes;
        set { _wormholes = value; Skip = TestData.MissingData(sde: true, wormholes: value); }
    }
}

/// <summary>A fact that needs WormholeSystems' tables: skipped when they are not downloaded.</summary>
public sealed class WormholeFactAttribute : FactAttribute
{
    private bool _sde;

    public WormholeFactAttribute() => Sde = false;

    public bool Sde
    {
        get => _sde;
        set
        {
            _sde = value;
            Skip = !TestData.HasWormholeTables
                ? $"Wormhole tables not found in {TestData.WormholesDir} (set EVEBC_WORMHOLES_DIR)."
                : TestData.MissingData(sde: value, wormholes: false);
        }
    }
}

/// <summary>A theory that needs CCP's static data: skipped when it is not installed.</summary>
public sealed class SdeTheoryAttribute : TheoryAttribute
{
    public SdeTheoryAttribute() => Skip = TestData.MissingData(sde: true, wormholes: false);
}
