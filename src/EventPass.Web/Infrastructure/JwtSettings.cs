using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace EventPass.Web.Infrastructure;

/// <summary>
/// Signing key + issuer/audience for the short-lived scanner JWT. The key comes from configuration key
/// EventPass:JwtKey (env var EventPass__JwtKey, or user-secrets) and must be at least 32 bytes (UTF-8).
/// Outside Development a missing key stops the app at startup; in Development a random per-process key is generated.
/// The key is never logged and never appears in an exception message.
/// </summary>
public sealed class JwtSettings
{
    public const string Issuer = "EventPass";
    public const string Audience = "EventPass.Scan";
    public const string Scheme = "Bearer";
    public const int MinKeyBytes = 32;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

    public SymmetricSecurityKey Key { get; }
    public bool Generated { get; }

    private JwtSettings(byte[] key, bool generated) { Key = new SymmetricSecurityKey(key); Generated = generated; }

    public static JwtSettings Resolve(IConfiguration cfg, bool isDevelopment)
    {
        var raw = cfg["EventPass:JwtKey"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (!isDevelopment)
                throw new InvalidOperationException("EventPass:JwtKey is not set. Set the environment variable EventPass__JwtKey (at least 32 bytes) before starting outside Development.");
            return new JwtSettings(RandomNumberGenerator.GetBytes(48), generated: true);
        }
        var bytes = Encoding.UTF8.GetBytes(raw);
        if (bytes.Length < MinKeyBytes)
            throw new InvalidOperationException($"EventPass:JwtKey must be at least {MinKeyBytes} bytes.");
        return new JwtSettings(bytes, generated: false);
    }

    /// <summary>Claims: sub (user id), role, org (organiser whose events may be scanned), jti.</summary>
    public string CreateToken(string userId, string role, string organiserScopeId, DateTime nowUtc)
    {
        var d = new SecurityTokenDescriptor
        {
            Issuer = Issuer, Audience = Audience,
            IssuedAt = nowUtc, NotBefore = nowUtc, Expires = nowUtc + Lifetime,
            Claims = new Dictionary<string, object>
            {
                ["sub"] = userId, ["role"] = role, ["org"] = organiserScopeId, ["jti"] = Guid.NewGuid().ToString("N")
            },
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256)
        };
        return new JsonWebTokenHandler().CreateToken(d);
    }
}
