using System.Buffers.Text;
using System.Security.Cryptography;

namespace EventPass.Core.Services;

public static class PublicIdGenerator
{
    public const int Length = 22; // 16 bytes -> 22 Base64Url chars, no padding

    public static string New() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));

    /// <summary>Cheap shape check so garbage never reaches the database.</summary>
    public static bool IsWellFormed(string? id)
    {
        if (id is null || id.Length != Length) return false;
        foreach (var c in id)
            if (!(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_')) return false;
        return true;
    }
}
