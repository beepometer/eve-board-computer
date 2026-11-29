using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.WebUi;

public sealed class WebUiTests
{
    private static DefaultHttpContext Request(string method, string host, string? origin = null, string? contentType = null, string? site = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Scheme = "http";
        http.Request.Host = new HostString(host);
        if (origin is not null) http.Request.Headers.Origin = origin;
        if (contentType is not null) http.Request.ContentType = contentType;
        if (site is not null) http.Request.Headers["Sec-Fetch-Site"] = site;
        return http;
    }

    [Fact]
    public void Requests_FromElsewhere_AreRejected()
    {
        string[] hosts = ["localhost", "127.0.0.1", "192.168.31.48"];
        Assert.Null(WebUiEndpoints.Reject(Request("GET", "192.168.31.48:8790"), hosts));
        Assert.Equal("unknown host", WebUiEndpoints.Reject(Request("GET", "attacker.example:8790"), hosts));     // DNS rebinding
        Assert.Null(WebUiEndpoints.Reject(Request("POST", "localhost:8790", "http://localhost:8790", "application/json", "same-origin"), hosts));
        Assert.Equal("foreign origin", WebUiEndpoints.Reject(Request("POST", "localhost:8790", "http://localhost:3000", "application/json"), hosts));
        Assert.Equal("cross-site request", WebUiEndpoints.Reject(Request("POST", "localhost:8790", contentType: "application/json", site: "same-site"), hosts));
        Assert.Equal("JSON required", WebUiEndpoints.Reject(Request("POST", "localhost:8790", contentType: "text/plain"), hosts)); // no-cors fetch
    }

    [Fact]
    public void Api_NeedsALiveSession()
    {
        var http = new DefaultHttpContext();
        Assert.False(WebUiEndpoints.Authorized(http, s => s == "good"));
        http.Request.Headers.Authorization = "Bearer wrong";
        Assert.False(WebUiEndpoints.Authorized(http, s => s == "good"));
        http.Request.Headers.Authorization = "Bearer good";
        Assert.True(WebUiEndpoints.Authorized(http, s => s == "good"));
    }

    [Fact]
    public void PiperPath_MustBeALocalFixedDrive_AndHueBridgeABareHost()
    {
        Assert.False(VoiceOutput.LocalFixedFolder(@"\\attacker\share"));
        Assert.False(VoiceOutput.LocalFixedFolder("//attacker/share"));
        Assert.False(VoiceOutput.LocalFixedFolder(@"relative\piper"));
        Assert.True(VoiceOutput.LocalFixedFolder(Path.GetTempPath()));
        Assert.True(Ambient.BridgeAddress("192.168.1.20"));
        Assert.True(Ambient.BridgeAddress("hue-bridge.local:80"));
        Assert.False(Ambient.BridgeAddress("evil.example/api?x="));
        Assert.False(Ambient.BridgeAddress("user@evil.example"));
    }
}

/// <summary>Pairing and sessions use the data folder: run alone, in a temporary one.</summary>
[CollectionDefinition("DataPaths", DisableParallelization = true)]
public sealed class DataPathsCollection;

[Collection("DataPaths")]
public sealed class WebUiAccessTests : IDisposable
{
    private readonly DataPathOptions _previous = DataPaths.Current;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "evebc-test-" + Guid.NewGuid().ToString("N"));

    public WebUiAccessTests()
    {
        DataPaths.Root = _folder;
        WebUiAccess.SignOutAll();
    }

    public void Dispose()
    {
        WebUiAccess.SignOutAll();
        DataPaths.Current = _previous;
        Directory.Delete(_folder, true);
    }

    [Fact]
    public async Task PairingPin_HasFourDigits_AndGivesOnlyOneDeviceASession()
    {
        var pin = WebUiAccess.NewPin();
        Assert.Matches("^[0-9]{4}$", pin);

        var sessions = await Task.WhenAll(Task.Run(() => WebUiAccess.Pair(pin, "Android · Chrome")),
            Task.Run(() => WebUiAccess.Pair(pin, "iPhone · Safari")));
        var session = Assert.Single(sessions.OfType<string>());
        Assert.NotEqual(pin, session);
        Assert.Null(WebUiAccess.Pair(pin, "another device"));
        Assert.True(WebUiAccess.Valid(session));
        Assert.False(WebUiAccess.Valid("guess"));
        var stored = Assert.Single(WebUiAccess.Sessions());
        Assert.DoesNotContain(session, File.ReadAllText(WebUiAccess.SessionsPath)); // only hashes on disk
        WebUiAccess.SignOut(stored.Hash);
        Assert.False(WebUiAccess.Valid(session));
    }

    [Fact]
    public void PairingPin_ExpiresAfterFifteenMinutes()
    {
        var clock = new FakeTimeProvider();
        var pin = WebUiAccess.NewPin(clock);
        clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        Assert.NotNull(WebUiAccess.Pair(pin, "on time"));

        pin = WebUiAccess.NewPin(clock);
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Null(WebUiAccess.Pair(pin, "late"));
    }

    [Theory]
    [InlineData(4, true)]
    [InlineData(5, false)]
    public async Task PairingPin_BurnsOnTheFifthWrongGuessEvenWhenAttemptsOverlap(int attempts, bool usable)
    {
        var pin = WebUiAccess.NewPin();
        var wrong = pin == "0000" ? "0001" : "0000";
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guesses = Enumerable.Range(0, attempts).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            return WebUiAccess.Pair(wrong, "guess");
        })).ToArray();

        start.SetResult();
        Assert.All(await Task.WhenAll(guesses), guess => Assert.Null(guess));
        Assert.Equal(usable, WebUiAccess.Pair(pin, "phone") is not null);
    }
}
