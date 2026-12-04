namespace EveBoardComputer.Desktop;

internal static class PairingCode
{
    internal static byte[] Png(string url)
    {
        using var generator = new QRCoder.QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCoder.QRCodeGenerator.ECCLevel.M);
        using var qr = new QRCoder.PngByteQRCode(data);
        return qr.GetGraphic(4);
    }
}
