using QRCoder;

namespace EventPass.Core.Services;

public static class QrService
{
    /// <summary>PNG bytes of a QR code for the payload. PngByteQRCode is pure managed code (no System.Drawing).</summary>
    public static byte[] Png(string payload, int pixelsPerModule = 10)
    {
        if (string.IsNullOrEmpty(payload)) throw new ArgumentException("Payload required", nameof(payload));
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
        return new PngByteQRCode(data).GetGraphic(pixelsPerModule);
    }
}
