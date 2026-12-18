using EventPass.Core.Entities;
using Microsoft.AspNetCore.Identity;

namespace EventPass.Web.Infrastructure;

/// <summary>
/// A real password hash of a random value nobody knows. Login verifies against it when the e-mail is unknown (or the
/// account is locked), so every failed login costs one hash verification and timing does not reveal which e-mails exist.
/// </summary>
public sealed class DummyPasswordHash
{
    private readonly IPasswordHasher<AppUser> _hasher;
    private readonly Lazy<string> _hash;

    public DummyPasswordHash(IPasswordHasher<AppUser> hasher)
    {
        _hasher = hasher;
        _hash = new Lazy<string>(() => hasher.HashPassword(new AppUser(), Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24))));
    }

    public void Burn(string? password) => _hasher.VerifyHashedPassword(new AppUser(), _hash.Value, password ?? "");
}
