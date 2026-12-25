using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace ChronicleGate.Identity;

public enum IdentityKind { Human, Service, Application, Agent }

// This snapshot must come from trusted tenant-scoped persistence, not client claims.
public sealed record IdentitySnapshot(Guid WorkspaceId, Guid IdentityId, IdentityKind Kind, bool IsActive);

// Immutable credential metadata; the bearer token itself is never stored here.
// Only 256-bit randomly generated machine tokens are supported; not user passwords.
public sealed class ScopedCredential
{
    public Guid CredentialId { get; }
    public Guid WorkspaceId { get; }
    public Guid IdentityId { get; }
    public DateTimeOffset IssuedAt { get; }
    public DateTimeOffset ExpiresAt { get; }
    public bool IsRevoked { get; }
    public FrozenSet<string> Scopes { get; }
    [JsonIgnore] public string DigestHex { get; }

    private ScopedCredential(Guid credentialId, Guid workspaceId, Guid identityId,
        DateTimeOffset issuedAt, DateTimeOffset expiresAt, bool isRevoked,
        FrozenSet<string> scopes, string digestHex)
    {
        CredentialId = credentialId;
        WorkspaceId = workspaceId;
        IdentityId = identityId;
        IssuedAt = issuedAt;
        ExpiresAt = expiresAt;
        IsRevoked = isRevoked;
        Scopes = scopes;
        DigestHex = digestHex;
    }

    // Exact, ordinal permission names; no wildcard or prefix interpretation.
    internal static bool ValidScope(string? scope)
        => scope is { Length: > 0 and <= 64 } &&
           scope.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or ':' or '-' or '_');

    private static bool IsMachine(IdentitySnapshot identity)
        => identity.Kind is IdentityKind.Service or IdentityKind.Application or IdentityKind.Agent;

    private static byte[]? DecodeToken(string? token)
    {
        if (token is not { Length: 64 }) return null;
        try { return Convert.FromHexString(token); }
        catch (FormatException) { return null; }
    }

    // Creation generates a fresh random secret, disclosed once to an authorized caller.
    public static IssuedCredential Issue(IdentitySnapshot identity, IEnumerable<string> scopes,
        DateTimeOffset now, TimeSpan lifetime)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(scopes);
        if (identity.WorkspaceId == Guid.Empty || identity.IdentityId == Guid.Empty ||
            !identity.IsActive || !IsMachine(identity))
            throw new ArgumentException("An active machine identity with valid identifiers is required.");
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromDays(30))
            throw new ArgumentOutOfRangeException(nameof(lifetime), "Lifetime must be positive and at most 30 days.");

        var approved = scopes.Take(65).ToArray();
        if (approved.Length is 0 or > 64 || approved.Any(scope => !ValidScope(scope)))
            throw new ArgumentException("One to 64 explicit valid scopes are required.", nameof(scopes));

        byte[] raw = RandomNumberGenerator.GetBytes(32);
        try
        {
            var digest = Convert.ToHexString(SHA256.HashData(raw));
            var credential = new ScopedCredential(Guid.NewGuid(), identity.WorkspaceId,
                identity.IdentityId, now, now.Add(lifetime), false,
                approved.ToFrozenSet(StringComparer.Ordinal), digest);
            return new IssuedCredential(credential, Convert.ToHexString(raw));
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    // Rehydration is reserved for a trusted persistence adapter; the record is not a client DTO.
    public static ScopedCredential Restore(Guid credentialId, Guid workspaceId, Guid identityId,
        DateTimeOffset issuedAt, DateTimeOffset expiresAt, bool isRevoked,
        IEnumerable<string> scopes, string digestHex)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var approved = scopes.Take(65).ToArray();
        var digest = DecodeToken(digestHex);
        if (credentialId == Guid.Empty || workspaceId == Guid.Empty || identityId == Guid.Empty ||
            expiresAt <= issuedAt || expiresAt - issuedAt > TimeSpan.FromDays(30) ||
            approved.Length is 0 or > 64 || approved.Any(scope => !ValidScope(scope)) ||
            digest is null)
            throw new ArgumentException("Invalid stored credential metadata.");
        return new ScopedCredential(credentialId, workspaceId, identityId, issuedAt, expiresAt,
            isRevoked, approved.ToFrozenSet(StringComparer.Ordinal), Convert.ToHexString(digest));
    }

    public ScopedCredential Revoke() => IsRevoked ? this : new ScopedCredential(CredentialId,
        WorkspaceId, IdentityId, IssuedAt, ExpiresAt, true, Scopes, DigestHex);

    // Credential scope is one gate, not authorization by itself. Endpoint callers must
    // separately require current tenant-scoped role and policy permissions.
    public bool Allows(string? presentedToken, IdentitySnapshot? identity,
        Guid requestedWorkspaceId, string? requestedScope, DateTimeOffset now)
    {
        if (identity is null || !identity.IsActive || !IsMachine(identity) ||
            requestedWorkspaceId != WorkspaceId || identity.WorkspaceId != WorkspaceId ||
            identity.IdentityId != IdentityId || IsRevoked || now < IssuedAt || now >= ExpiresAt ||
            requestedScope is null || !Scopes.Contains(requestedScope))
            return false;

        var raw = DecodeToken(presentedToken);
        if (raw is null) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(SHA256.HashData(raw),
                Convert.FromHexString(DigestHex));
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }
}

// Use a class, not a record or tuple, to prevent accidental textual expansion of the secret.
// The issuing endpoint must explicitly transfer Secret over its authenticated secure channel.
public sealed class IssuedCredential
{
    public ScopedCredential Credential { get; }
    [JsonIgnore] public string Secret { get; }
    internal IssuedCredential(ScopedCredential credential, string secret)
        => (Credential, Secret) = (credential, secret);
}
