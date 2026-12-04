using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EveBoardComputer.Computer;

namespace EveBoardComputer.WebUi;

public sealed record PushKeys(string P256dh, string Auth);
public sealed record PushSubscription(string Endpoint, PushKeys Keys)
{
    internal bool Valid()
    {
        if (Endpoint is not { Length: <= 4096 } || !Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme != "https" || !uri.IsDefaultPort || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0
            || Keys?.Auth is not { Length: 22 } || Keys.P256dh is not { Length: 87 }) return false;
        var host = uri.IdnHost;
        if (!(host is "fcm.googleapis.com" or "web.push.apple.com" or "updates.push.services.mozilla.com"
            || host.EndsWith(".push.apple.com", StringComparison.Ordinal)
            || host.EndsWith(".push.services.mozilla.com", StringComparison.Ordinal)
            || host.EndsWith(".notify.windows.com", StringComparison.Ordinal))) return false;
        try
        {
            using var key = ECDiffieHellman.Create(WebPush.Point(Base64Url.DecodeFromChars(Keys.P256dh)));
            return Base64Url.DecodeFromChars(Keys.Auth).Length == 16;
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException) { return false; }
    }
}

internal static class WebPush
{
    internal static ECParameters Point(byte[] point)
    {
        if (point.Length != 65 || point[0] != 4) throw new CryptographicException("Invalid P-256 point.");
        return new() { Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = point[1..33], Y = point[33..] } };
    }

    private static byte[] PointBytes(ECParameters key) => [4, .. key.Q.X!, .. key.Q.Y!];

    internal static ECDsa SigningKey(SettingsStore settings)
    {
        var secret = settings.Current.VapidPrivateKey;
        if (secret is null)
        {
            using var generated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            secret = settings.Update(c => c.VapidPrivateKey ??= Convert.ToBase64String(generated.ExportPkcs8PrivateKey())).VapidPrivateKey!;
        }
        var key = ECDsa.Create();
        try { key.ImportPkcs8PrivateKey(Convert.FromBase64String(secret), out _); }
        catch { key.Dispose(); throw; }
        return key;
    }

    internal static string PublicKey(ECDsa key) => Base64Url.EncodeToString(PointBytes(key.ExportParameters(false)));

    internal static string Authorization(ECDsa key, Uri endpoint, DateTimeOffset now)
    {
        var header = Base64Url.EncodeToString("""{"typ":"JWT","alg":"ES256"}"""u8);
        var claims = JsonSerializer.SerializeToUtf8Bytes(new
        {
            aud = endpoint.GetLeftPart(UriPartial.Authority), exp = now.AddHours(12).ToUnixTimeSeconds(),
            sub = "https://github.com/beepometer/eve-board-computer"
        });
        var token = header + "." + Base64Url.EncodeToString(claims);
        var signature = key.SignData(Encoding.ASCII.GetBytes(token), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"vapid t={token}.{Base64Url.EncodeToString(signature)}, k={PublicKey(key)}";
    }

    internal static byte[] Encrypt(byte[] plaintext, PushKeys keys, ECDiffieHellman sender, byte[] salt)
    {
        var receiverBytes = Base64Url.DecodeFromChars(keys.P256dh);
        using var receiver = ECDiffieHellman.Create(Point(receiverBytes));
        using var receiverPublic = receiver.PublicKey;
        var senderBytes = PointBytes(sender.ExportParameters(false));
        // HKDF-Extract(auth_secret, ECDH), computed without exporting the shared secret.
        var prk = sender.DeriveKeyFromHmac(receiverPublic, HashAlgorithmName.SHA256, Base64Url.DecodeFromChars(keys.Auth), null, null);
        byte[] info = [.. "WebPush: info\0"u8, .. receiverBytes, .. senderBytes];
        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, info);
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, "Content-Encoding: nonce\0"u8.ToArray());

        byte[] record = [.. plaintext, 2];
        var body = new byte[86 + record.Length + 16];
        salt.CopyTo(body, 0);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), 4096);
        body[20] = 65;
        senderBytes.CopyTo(body, 21);
        using var aes = new AesGcm(cek, 16);
        aes.Encrypt(nonce, record, body.AsSpan(86, record.Length), body.AsSpan(86 + record.Length));
        return body;
    }
}
