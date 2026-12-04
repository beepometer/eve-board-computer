using System.Runtime.CompilerServices;
using System.Text.Json;

namespace EveBoardComputer.Tests;

public sealed class DistributionTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);

    [Fact]
    public void PhoneScriptSuiteRunsInCi()
    {
        var workflow = File.ReadAllLines(Fixture("ci.yml"));
        Assert.Contains("        run: node --test tests/WebUi/app.test.cjs", Job(workflow, "web-ui-script"));
    }

    [Fact]
    public void MacFixtureTestsReuseThePinnedFixtureCache()
    {
        var mac = Job(File.ReadAllLines(Fixture("ci.yml")), "macos-tests");
        var testStep = Array.FindIndex(mac, line => line.Contains("Get-TestData.sh dotnet test", StringComparison.Ordinal));
        Assert.True(testStep >= 0);
        var cache = mac.Take(testStep).SkipWhile(line => !line.TrimStart().StartsWith("uses: actions/cache@", StringComparison.Ordinal))
            .TakeWhile(line => !line.TrimStart().StartsWith("- name:", StringComparison.Ordinal));
        const string folder = "${{ runner.temp }}/evebc-fixtures";
        Assert.Contains($"          path: {folder}", cache);
        Assert.Contains(cache, line => line.TrimStart().StartsWith("key: evebc-fixtures-3754864-", StringComparison.Ordinal));
        Assert.Contains($"          EVEBC_FIXTURES_DIR: {folder}", mac);
    }

    [Fact]
    public void MacBuildAndFixtureTestsAreRequiredByCi()
    {
        var workflow = File.ReadAllLines(Fixture("ci.yml"));
        var mac = Job(workflow, "macos-tests");
        var gate = Job(workflow, "build-and-test");

        Assert.Contains("    runs-on: macos-latest", mac);
        Assert.Contains(mac, line => line.TrimStart().StartsWith("run: dotnet build EveBoardComputer.sln", StringComparison.Ordinal));
        Assert.Contains(mac, line => line.Contains("Get-TestData.sh dotnet test EveBoardComputer.sln", StringComparison.Ordinal)
            && line.Contains("--filter 'Platform!=Windows'", StringComparison.Ordinal));
        Assert.Contains(gate, line => line.TrimStart().StartsWith("needs:", StringComparison.Ordinal)
            && line.Contains("macos-tests", StringComparison.Ordinal));
        Assert.Contains(gate, line => line.Contains("${{ needs.macos-tests.result }}", StringComparison.Ordinal));
    }

    [Fact]
    public void MacCiEnablesTheNativeKeychainTest()
    {
        var mac = Job(File.ReadAllLines(Fixture("ci.yml")), "macos-tests");
        var testStep = Array.FindIndex(mac, line => line.Contains("Get-TestData.sh dotnet test", StringComparison.Ordinal));
        Assert.True(testStep >= 0);
        var start = Array.FindLastIndex(mac, testStep, line => line.StartsWith("      - ", StringComparison.Ordinal));
        Assert.Contains("          EVEBC_TEST_KEYCHAIN: '1'", mac[start..testStep]);
    }

    [Fact]
    public void BundleDeclaresTheDistributedBinaryLicense()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Fixture("mcpb-manifest.json")));
        Assert.Equal("GPL-3.0-or-later", manifest.RootElement.GetProperty("license").GetString());
    }

    [Fact]
    public void BinaryLicenseLivesUnderPackaging()
    {
        var root = RepositoryRoot();
        Assert.False(File.Exists(Path.Combine(root, "COPYING")), "GitHub detects a root COPYING as a source license.");
        Assert.True(File.Exists(Path.Combine(root, "packaging", "COPYING")), "The release packages need the GPL text.");
    }

    [Theory]
    [InlineData("flight-assistant-design.md")]
    [InlineData("strategist-prompt.md")]
    public void TackleDocsDistinguishLoggedEffectsFromInferredAttempts(string name)
    {
        var doc = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", name));
        Assert.Contains("A scram or point log line confirms that the effect landed.", doc);
        Assert.Contains("An inferred attempt cannot confirm that tackle landed or remains active.", doc);
    }

    private static string RepositoryRoot([CallerFilePath] string source = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", ".."));

    private static string[] Job(string[] workflow, string name)
        => workflow.SkipWhile(line => line != $"  {name}:").Skip(1)
            .TakeWhile(line => string.IsNullOrWhiteSpace(line) || line.StartsWith("    ", StringComparison.Ordinal)).ToArray();
}
