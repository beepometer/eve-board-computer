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
    [InlineData("""{"AllowFunnel":{"board.demo.ts.net:443":true},"Foreground":{"board":BOARD}}""")]
    [InlineData("""{"Foreground":{"board":BOARD,"funnel":{"AllowFunnel":{"board.demo.ts.net:443":true}}}}""")]
    public void ServeRejectsFunnelAcrossConfigurations(string config)
    {
        const string status = """{"BackendState":"Running","Self":{"DNSName":"board.demo.ts.net."},"CertDomains":["board.demo.ts.net"]}""";
        const string board = """{"TCP":{"443":{"HTTPS":true}},"Web":{"board.demo.ts.net:443":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:8790"}}}}}""";
        Assert.Equal(TailscaleServe.State.PortInUse, TailscaleServe.Parse(status, config.Replace("BOARD", board), 8790)?.Status);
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
            Assert.All(handler.Requests, request => Assert.Equal(deadline.Id!.Value.ToString("N"), request.Headers.GetValues("Topic").Single()));
            Assert.InRange(int.Parse(handler.LastRequest.Headers.GetValues("TTL").Single()), 1, 3600);
            Assert.DoesNotContain("Demo Pilot", handler.LastRequest.Headers.ToString());
            Assert.DoesNotContain("Demo Pilot", handler.RequestBodies.Last());
            Assert.Null(WebUiAccess.Sessions().Single().Push);
            Assert.True(WebUiAccess.Valid(token));
        }
        finally { DataPaths.Current = old; folder.Delete(true); }
    }

    [Fact]
    public async Task IndependentDeadlinesHaveDistinctPushTopicsAndNotificationTags()
    {
        var old = DataPaths.Current;
        var folder = Directory.CreateTempSubdirectory();
        DataPaths.Root = folder.FullName;
        try
        {
            using var receiver = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var point = receiver.ExportParameters(false).Q;
            var subscription = Phone with { Keys = Phone.Keys with { P256dh = Base64Url.EncodeToString([4, .. point.X!, .. point.Y!]) } };
            var token = WebUiAccess.Pair(WebUiAccess.NewPin(), "Phone")!;
            Assert.True(WebUiAccess.SetPush(token, subscription));
            using var settings = new SettingsStore(null);
            settings.Update(c => { c.WebUi = true; c.WebUiTailscale = true; });
            using var handler = new MockHttpMessageHandler().Queue429(TimeSpan.Zero)
                .QueueResponse(HttpStatusCode.Created).QueueResponse(HttpStatusCode.Created);
            var messages = new List<(string Topic, string? Tag, string? Link)>();
            handler.BeforeResponse = async (request, stop) =>
            {
                using var payload = Decrypt(await request.Content!.ReadAsByteArrayAsync(stop), subscription.Keys, receiver);
                messages.Add((request.Headers.GetValues("Topic").Single(), payload.RootElement.GetProperty("tag").GetString(),
                    payload.RootElement.GetProperty("link").GetString()));
            };
            using var http = new HttpClient(handler);
            var ambient = new Ambient(NullLogger.Instance, http);
            var voice = new SpeechService(settings, new ComputerOptions { DataPath = folder.FullName },
                NullLogger<SpeechService>.Instance, ambient: ambient);
            var now = DateTime.UtcNow;
            var first = Deadline(123, "Pilot One");
            var second = Deadline(456, "Pilot Two");
            await voice.PushAlertAsync(first, null, default, () => true);
            await voice.PushAlertAsync(second, null, default, () => true);
            await voice.PushAlertAsync(first, null, default, () => true);
            await voice.PushAlertAsync(second, null, default, () => true);

            Assert.Equal(3, messages.Count);
            Assert.Equal(messages[0], messages[1]);
            Assert.Equal([first.Id!.Value.ToString("N"), first.Id.Value.ToString("N"), second.Id!.Value.ToString("N")],
                messages.Select(m => m.Topic));
            Assert.Equal(messages.Select(m => m.Topic), messages.Select(m => m.Tag));
            Assert.Equal($"/#event={second.Id:N}", messages[2].Link);

            Alert Deadline(long id, string pilot) => new(now, 1, "skills", "Training", Id: Guid.NewGuid(),
                Delivery: new($"queue:{id}", 1, "Training ends", id, pilot, null, now, now.AddHours(1), now.AddHours(1),
                    AwayAlerts.Deadlines, Deadline: now.AddHours(1)));
        }
        finally { DataPaths.Current = old; folder.Delete(true); }
    }

    private static JsonDocument Decrypt(byte[] record, PushKeys keys, ECDiffieHellman receiver)
    {
        var senderBytes = record[21..86];
        using var sender = ECDiffieHellman.Create(WebPush.Point(senderBytes));
        using var senderPublic = sender.PublicKey;
        var prk = receiver.DeriveKeyFromHmac(senderPublic, HashAlgorithmName.SHA256, Base64Url.DecodeFromChars(keys.Auth), null, null);
        byte[] info = [.. "WebPush: info\0"u8, .. Base64Url.DecodeFromChars(keys.P256dh), .. senderBytes];
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, info);
        var salt = record[..16];
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, "Content-Encoding: nonce\0"u8.ToArray());
        using var aes = new AesGcm(key, 16);
        var plaintext = new byte[record.Length - 86 - 16];
        aes.Decrypt(nonce, record.AsSpan(86, plaintext.Length), record.AsSpan(86 + plaintext.Length), plaintext);
        return JsonDocument.Parse(plaintext.AsMemory(0, plaintext.Length - 1));
    }

    [Fact]
    public void IdleTimeCanBeReadOnTheHost()
    {
        if (OperatingSystem.IsMacOS()) Assert.NotNull(new MacInputIdle().Read());
        Assert.True(Ambient.Idle() >= TimeSpan.Zero);
    }
}
