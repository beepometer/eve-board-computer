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
        Assert.Equal("unknown host", WebUiEndpoints.Reject(Request("GET", "unconfigured.ts.net:8790"), hosts));
        Assert.Null(WebUiEndpoints.Reject(Request("GET", "configured.ts.net:8790"), ["configured.ts.net"]));
        Assert.Equal("unknown host", WebUiEndpoints.Reject(Request("GET", "attacker.example:8790"), hosts));     // DNS rebinding
        Assert.Null(WebUiEndpoints.Reject(Request("POST", "localhost:8790", "http://localhost:8790", "application/json", "same-origin"), hosts));
        Assert.Equal("foreign origin", WebUiEndpoints.Reject(Request("POST", "localhost:8790", "http://localhost:3000", "application/json"), hosts));
        Assert.Equal("cross-site request", WebUiEndpoints.Reject(Request("POST", "localhost:8790", contentType: "application/json", site: "same-site"), hosts));
        Assert.Equal("JSON required", WebUiEndpoints.Reject(Request("POST", "localhost:8790", contentType: "text/plain"), hosts)); // no-cors fetch
    }

    [Theory]
    [InlineData("100.64.0.0:8790", true)]
    [InlineData("100.90.247.76:8790", true)]
    [InlineData("100.127.255.255:8790", true)]
    [InlineData("mac.example.TS.NET:8790", true)]
    [InlineData("100.63.255.255:8790", false)]
    [InlineData("100.128.0.0:8790", false)]
    [InlineData("100.90.63452:8790", false)]
    [InlineData("[::ffff:100.90.247.76]:8790", false)]
    [InlineData("192.168.1.10:8790", false)]
    [InlineData("ts.net:8790", false)]
    [InlineData(".ts.net:8790", false)]
    [InlineData("mac.example.ts.net.attacker.example:8790", false)]
    [InlineData("attacker.example:8790", false)]
    public void TailnetHostsRequireOptIn(string host, bool accepted)
    {
        string[] hosts = ["localhost", "127.0.0.1"];
        var http = Request("GET", host);
        Assert.Equal("unknown host", WebUiEndpoints.Reject(http, hosts));
        Assert.Equal(accepted ? null : "unknown host", WebUiEndpoints.Reject(http, hosts, allowTailnetHosts: true));
    }

    [Theory]
    [InlineData("http://100.90.247.76:8790", "application/json", "same-origin", null)]
    [InlineData("http://100.90.247.76:3000", "application/json", "same-origin", "foreign origin")]
    [InlineData("http://100.90.247.76:8790", "application/json", "same-site", "cross-site request")]
    [InlineData("http://100.90.247.76:8790", "text/plain", "same-origin", "JSON required")]
    public void TailnetPostsMustStillPassTheRequestGuard(string origin, string contentType, string site, string? rejection)
    {
        var http = Request("POST", "100.90.247.76:8790", origin, contentType, site);
        Assert.Equal(rejection, WebUiEndpoints.Reject(http, ["localhost", "127.0.0.1"], allowTailnetHosts: true));
    }

    [Theory]
    [InlineData("100.90.247.76\n", "100.90.247.76")]
    [InlineData(" 100.64.0.0\r\n", "100.64.0.0")]
    [InlineData("100.127.255.255", "100.127.255.255")]
    [InlineData("", null)]
    [InlineData("Tailscale is stopped", null)]
    [InlineData("100.90.247.76\n100.90.247.77", null)]
    [InlineData("100.90.247.76:8790", null)]
    [InlineData("100.90.63452", null)]
    [InlineData("100.128.0.1", null)]
    [InlineData("192.168.0.1", null)]
    [InlineData("fd7a:115c:a1e0::1", null)]
    public void ParsesOnlyOneTailscaleIpv4Address(string output, string? address)
        => Assert.Equal(address, TailscaleIp.ParseOutput(output)?.ToString());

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
    public void QrPairsOnceEvenWhenThatPeersManualPinLimitIsReached()
    {
        var pin = WebUiAccess.NewPin();
        var qr = WebUiAccess.QrSecret(pin)!;
        Assert.Matches("^[A-Za-z0-9_-]{43}$", qr);
        var wrong = pin == "0000" ? "0001" : "0000";
        for (var i = 0; i < 5; i++) Assert.Null(WebUiAccess.Pair(wrong, "Demo phone"));
        Assert.Null(WebUiAccess.Pair(pin, "Demo phone"));
        Assert.NotNull(WebUiAccess.Pair(qr, "Demo phone"));
        Assert.Null(WebUiAccess.Pair(qr, "Demo phone"));
        Assert.Null(WebUiAccess.QrSecret(pin));
    }

    [Fact]
    public void ManualPairingLocksAcrossPeersWithoutDisablingQr()
    {
        var pin = WebUiAccess.NewPin();
        var qr = WebUiAccess.QrSecret(pin)!;
        var wrong = pin == "0000" ? "0001" : "0000";
        for (var i = 1; i <= 15; i++)
            Assert.Null(WebUiAccess.Pair(wrong, "Phone", System.Net.IPAddress.Parse($"192.0.2.{i}")));

        Assert.Null(WebUiAccess.Pair(pin, "Phone", System.Net.IPAddress.Parse("192.0.2.16")));
        Assert.NotNull(WebUiAccess.Pair(qr, "Phone"));
        Assert.NotNull(WebUiAccess.Pair(WebUiAccess.NewPin(), "Another phone"));
    }

    [Fact]
    public void SessionExpiresWhenIdleAndPrunesItsStoredHash()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var session = WebUiAccess.Pair(WebUiAccess.NewPin(), "Demo phone", time: clock)!;
        var stream = WebUiAccess.StreamLifetime(session, clock)!.Value;
        clock.Advance(WebUiAccess.IdleLifetime);

        Assert.False(WebUiAccess.Valid(session, clock));
        Assert.True(stream.Revoked.IsCancellationRequested);
        Assert.Null(WebUiAccess.StreamLifetime(session, clock));
        Assert.Equal("[]", File.ReadAllText(WebUiAccess.SessionsPath));
    }

    [Fact]
    public void FrequentUseCannotExtendTheAbsoluteDeadline()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var session = WebUiAccess.Pair(WebUiAccess.NewPin(), "Demo phone", time: clock)!;
        for (var day = 1; day < (int)WebUiAccess.SessionLifetime.TotalDays; day++)
        {
            clock.Advance(TimeSpan.FromDays(1));
            Assert.True(WebUiAccess.Valid(session, clock));
        }
        Assert.Equal(TimeSpan.FromDays(1), WebUiAccess.StreamLifetime(session, clock)!.Value.ExpiresAt - clock.GetUtcNow().UtcDateTime);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.False(WebUiAccess.Valid(session, clock));
    }

    [Fact]
    public void StopSharingRevokesBothOutstandingCredentialsAndOpenSessions()
    {
        var session = WebUiAccess.Pair(WebUiAccess.NewPin(), "Demo phone")!;
        var pending = WebUiAccess.NewPin();
        var qr = WebUiAccess.QrSecret(pending)!;
        WebUiAccess.SignOutAll();

        Assert.False(WebUiAccess.Valid(session));
        Assert.Null(WebUiAccess.Pair(pending, "Demo phone"));
        Assert.Null(WebUiAccess.Pair(qr, "Demo phone"));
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
    public async Task PairingPin_ThrottlesOnlyThePeerMakingWrongGuesses(int attempts, bool usable)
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
        if (usable) Assert.NotNull(WebUiAccess.Pair(pin, "Demo phone"));
        else
        {
            Assert.Null(WebUiAccess.Pair(pin, "Demo phone"));
            Assert.NotNull(WebUiAccess.Pair(pin, "Demo phone", System.Net.IPAddress.Parse("192.168.1.10")));
        }
    }
}
