using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.WebUi;

[Collection("DataPaths")]
public sealed class WebPushTests
{
    internal static readonly PushSubscription Phone = new("https://fcm.googleapis.com/fcm/send/sample",
        new("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4",
            "BTBZMqHH6r4Tts7J_aSIgg"));

    [Fact]
    public void EncryptsTheCompleteRfc8291AppendixARecord()
    {
        var point = WebPush.Point(Base64Url.DecodeFromChars(
            "BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8"));
        point.D = Base64Url.DecodeFromChars("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw");
        using var sender = ECDiffieHellman.Create(point);
        var encrypted = WebPush.Encrypt("When I grow up, I want to be a watermelon"u8.ToArray(), Phone.Keys,
            sender, Base64Url.DecodeFromChars("DGv6ra1nlYgDCS1FRnbzlw"));
        Assert.Equal("DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8",
            Base64Url.EncodeToString(encrypted[..86]));
        Assert.Equal("8pfeW0KbunFT06SuDKoJH9Ql87S1QUrdirN6GcG7sFz1y1sqLgVi1VhjVkHsUoEsbI_0LpXMuGvnzQ",
            Base64Url.EncodeToString(encrypted[86..]));
    }

    [Fact]
    public void VapidSignatureVerifiesWithPublishedKeyAndPersistsPrivately()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(folder.FullName, "computer.json");
            using var settings = new SettingsStore(path, watch: false);
            using var key = WebPush.SigningKey(settings);
            var now = DateTimeOffset.UtcNow;
            var auth = WebPush.Authorization(key, new Uri(Phone.Endpoint), now);
            var fields = auth["vapid t=".Length..].Split(", k=");
            var jwt = fields[0].Split('.');
            using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(jwt[0]));
            Assert.Equal("ES256", header.RootElement.GetProperty("alg").GetString());
            using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(jwt[1]));
            Assert.Equal("https://fcm.googleapis.com", payload.RootElement.GetProperty("aud").GetString());
            Assert.Equal(now.AddHours(12).ToUnixTimeSeconds(), payload.RootElement.GetProperty("exp").GetInt64());
            using var verify = ECDsa.Create(WebPush.Point(Base64Url.DecodeFromChars(fields[1])));
            Assert.True(verify.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]), Base64Url.DecodeFromChars(jwt[2]),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            using var reopened = new SettingsStore(path, watch: false);
            using var second = WebPush.SigningKey(reopened);
            Assert.Equal(fields[1], WebPush.PublicKey(second));
            Assert.DoesNotContain("VapidPrivateKey", File.ReadAllText(path));
            Assert.Null(SettingsStore.Redacted(reopened.Current).VapidPrivateKey);
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("{}", TailscaleServe.State.Available)]
    [InlineData("""{"TCP":{"443":{"HTTPS":true}},"Web":{"board.demo.ts.net:443":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:8790"}}}}}""", TailscaleServe.State.Serving)]
    [InlineData("""{"TCP":{"443":{"HTTPS":true}}}""", TailscaleServe.State.PortInUse)]
    [InlineData("""{"AllowFunnel":{"board.demo.ts.net:443":true}}""", TailscaleServe.State.PortInUse)]
    public void ServeRequiresTheBoardProxyAndPrivateHttps(string config, object expected)
    {
        const string status = """{"BackendState":"Running","Self":{"DNSName":"board.demo.ts.net."},"CertDomains":["board.demo.ts.net"]}""";
        Assert.Equal(expected, TailscaleServe.Parse(status, config, 8790)?.Status);
        Assert.Equal(TailscaleServe.State.CertificatesOff, TailscaleServe.Parse(status.Replace("[\"board.demo.ts.net\"]", "null"), config, 8790)?.Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task BrowserOnlyDeliveryHonorsAwayAndScopeRetriesAndDropsExpiredSubscriptions(HttpStatusCode expired)
    {
        var old = DataPaths.Current;
        var folder = Directory.CreateTempSubdirectory();
        DataPaths.Root = folder.FullName;
        try
        {
            var token = WebUiAccess.Pair(WebUiAccess.NewPin(), "Phone")!;
            Assert.True(WebUiAccess.SetPush(token, Phone));
            using var settings = new SettingsStore(null);
            var now = DateTime.UtcNow;
            var deadline = new Alert(now, 1, "skills", "Training", Id: Guid.NewGuid(),
                Delivery: new("queue", 1, "Training ends", 123, "Demo Pilot", null, now, now.AddHours(1), now.AddHours(1),
                    AwayAlerts.Deadlines, Deadline: now.AddHours(1)));
            using var handler = new MockHttpMessageHandler().Queue429(TimeSpan.Zero).Queue500().QueueResponse(expired);
            using var http = new HttpClient(handler);
            var ambient = new Ambient(NullLogger.Instance, http);
            var voice = new SpeechService(settings, new ComputerOptions { DataPath = folder.FullName },
                NullLogger<SpeechService>.Instance, ambient: ambient);
            settings.Update(c => c.WebUi = true);
            await voice.PushAlertAsync(deadline, null, default, () => true);
            settings.Update(c => c.WebUiTailscale = true);
            await voice.PushAlertAsync(deadline, null, default, () => false);
            settings.Update(c => c.PushEvents = AwayAlerts.Gate);
            await voice.PushAlertAsync(deadline, null, default, () => true);
            Assert.Empty(handler.Requests);
            settings.Update(c => c.PushEvents = AwayAlerts.Deadlines);
            await voice.PushAlertAsync(deadline, null, default, () => true);
            Assert.Equal(3, handler.Requests.Count);
            Assert.Equal("normal", handler.LastRequest.Headers.GetValues("Urgency").Single());
            Assert.Equal("deadline", handler.LastRequest.Headers.GetValues("Topic").Single());
            Assert.InRange(int.Parse(handler.LastRequest.Headers.GetValues("TTL").Single()), 1, 3600);
            Assert.DoesNotContain("Demo Pilot", handler.LastRequest.Headers.ToString());
            Assert.DoesNotContain("Demo Pilot", handler.RequestBodies.Last());
            Assert.Null(WebUiAccess.Sessions().Single().Push);
            Assert.True(WebUiAccess.Valid(token));
        }
        finally { DataPaths.Current = old; folder.Delete(true); }
    }

    [Fact]
    public void IdleTimeCanBeReadOnTheHost()
    {
        if (OperatingSystem.IsMacOS()) Assert.NotNull(new MacInputIdle().Read());
        Assert.True(Ambient.Idle() >= TimeSpan.Zero);
    }
}
