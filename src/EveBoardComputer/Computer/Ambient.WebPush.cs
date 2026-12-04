using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class Ambient
{
    internal async Task<bool[]> DeliverAsync(SettingsStore settings, string? ntfy, PushPayload payload,
        AwayAlerts kind, Guid? eventId, TimeSpan lifetime, CancellationToken stop)
    {
        var sends = new List<Task<bool>>();
        if (ntfy is not null && IsPushUrl(ntfy)) sends.Add(PushAsync(ntfy, payload, stop));
        if (settings.Current is { WebUi: true, WebUiTailscale: true })
        {
            foreach (var phone in WebUiAccess.Sessions().Where(s => s.Push is not null))
                sends.Add(SendToPhoneAsync(phone));
        }
        return await Task.WhenAll(sends);

        async Task<bool> SendToPhoneAsync(WebUiAccess.Session phone)
        {
            var subscription = phone.Push!;
            if (!subscription.Valid()) return false;
            var endpoint = new Uri(subscription.Endpoint);
            var high = payload.Priority == "high";
            var expires = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(Math.Min(lifetime.TotalSeconds, high ? 60 : 86400));
            var topic = kind switch
            {
                AwayAlerts.Deadlines => eventId?.ToString("N") ?? "deadline",
                AwayAlerts.Gate => "gate", AwayAlerts.Autopilot => "autopilot",
                (AwayAlerts.Autopilot | AwayAlerts.Gate) => "autopilot", AwayAlerts.Tackle => "tackle", _ => "test"
            };
            try
            {
                using var signingKey = WebPush.SigningKey(settings);
                var auth = WebPush.Authorization(signingKey, endpoint, DateTimeOffset.UtcNow);
                using var sender = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                // Fit even fully JSON-escaped Unicode in a single 4096-byte push message.
                var plaintext = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    title = payload.Title[..Math.Min(120, payload.Title.Length)],
                    body = payload.Body[..Math.Min(480, payload.Body.Length)],
                    tag = topic, link = eventId.HasValue ? $"/#event={eventId:N}" : "/"
                });
                var bytes = WebPush.Encrypt(plaintext, subscription.Keys, sender, RandomNumberGenerator.GetBytes(16));
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var ttl = (int)Math.Ceiling((expires - DateTimeOffset.UtcNow).TotalSeconds);
                    if (ttl <= 0 || settings.Current is not { WebUi: true, WebUiTailscale: true }
                        || !WebUiAccess.Sessions().Any(s => s.Hash == phone.Hash && s.Push == subscription)) return false;
                    using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(bytes) };
                    request.Content.Headers.ContentType = new("application/octet-stream");
                    request.Content.Headers.ContentEncoding.Add("aes128gcm");
                    request.Headers.Add("Authorization", auth);
                    request.Headers.Add("TTL", ttl.ToString(CultureInfo.InvariantCulture));
                    request.Headers.Add("Urgency", high ? "high" : "normal");
                    request.Headers.Add("Topic", topic);
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop);
                    if (response.IsSuccessStatusCode) return true;
                    if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                    {
                        WebUiAccess.RemoveExpiredPush(phone);
                        return false;
                    }
                    if (attempt == 2 || response.StatusCode != HttpStatusCode.TooManyRequests && (int)response.StatusCode < 500)
                        return false;
                    var retry = response.Headers.RetryAfter;
                    var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromSeconds(attempt + 1);
                    if (delay > TimeSpan.FromSeconds(10)) return false;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, stop);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or CryptographicException or FormatException)
            {
                _logger.LogInformation("Web Push to {Host} failed: {Error}", endpoint.Host, ex.GetType().Name);
            }
            return false;
        }
    }
}
