using System.IdentityModel.Tokens.Jwt;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;

namespace ChronicleGate.Identity;

// A validated lookup key, not an authorization decision. Never deserialize from requests.
public sealed record HumanJwtSubject(Guid WorkspaceId, Guid IdentityId, Guid? SessionId = null);

/// <summary>
/// Validates the narrow first-party human access-token profile. Trust the configured issuer,
/// audience and server-provided signing key only. The caller supplies the trusted server clock.
/// </summary>
public sealed class HumanJwtValidator
{
    private const int MaxTokenLength = 8192;
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(15);
    private readonly string issuer;
    private readonly string audience;
    private readonly SymmetricSecurityKey signingKey;

    // Use a dedicated CSPRNG-generated key, obtained from server-side secret configuration.
    // This is deliberately not a password-derived key or a client-supplied credential.
    public HumanJwtValidator(string issuer, string audience, byte[] signingKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(audience);
        ArgumentNullException.ThrowIfNull(signingKey);
        if (signingKey.Length < 32)
            throw new ArgumentException("A signing key of at least 256 bits is required.", nameof(signingKey));

        this.issuer = issuer;
        this.audience = audience;
        this.signingKey = new SymmetricSecurityKey((byte[])signingKey.Clone());
    }

    public HumanJwtSubject? Validate(string? token, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenLength)
            return null;

        var parts = token.Split('.');
        if (parts.Length != 3 || parts.Any(string.IsNullOrEmpty))
            return null;

        try
        {
            // Reject ambiguous or duplicated JSON members before parsing claims.
            // This syntax check is not authentication; the library verifies the actual JWT.
            using var header = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(parts[0]));
            using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(parts[1]));
            if (!UniqueObject(header.RootElement) || !UniqueObject(payload.RootElement) ||
                !TryString(header.RootElement, "alg", out var alg) ||
                !string.Equals(alg, SecurityAlgorithms.HmacSha256, StringComparison.Ordinal) ||
                !TryString(header.RootElement, "typ", out var typ) ||
                !string.Equals(typ, "at+jwt", StringComparison.Ordinal) ||
                header.RootElement.TryGetProperty("crit", out _))
                return null;

            var handler = new JwtSecurityTokenHandler
            {
                MapInboundClaims = false,
                MaximumTokenSizeInBytes = MaxTokenLength
            };
            var parameters = new TokenValidationParameters
            {
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = signingKey,
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                ValidTypes = ["at+jwt"],
                ValidateIssuer = true,
                ValidIssuer = issuer,
                ValidateAudience = true,
                RequireAudience = true,
                ValidAudience = audience,
                IgnoreTrailingSlashWhenValidatingAudience = false,
                AudienceValidator = (audiences, _, _) =>
                    audiences is not null && audiences.SequenceEqual(new[] { audience }, StringComparer.Ordinal),
                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero,
                LifetimeValidator = (validFrom, validUntil, _, _) =>
                    validFrom.HasValue && validUntil.HasValue &&
                    validFrom.Value <= now.UtcDateTime && now.UtcDateTime < validUntil.Value
            };

            handler.ValidateToken(token, parameters, out _);

            var claims = payload.RootElement;
            if (!TryString(claims, "iss", out var assertedIssuer) ||
                !string.Equals(assertedIssuer, issuer, StringComparison.Ordinal) ||
                !TryString(claims, "aud", out var assertedAudience) ||
                !string.Equals(assertedAudience, audience, StringComparison.Ordinal) ||
                !TryString(claims, "sub", out var subject) ||
                !Guid.TryParseExact(subject, "D", out var identityId) || identityId == Guid.Empty ||
                !TryString(claims, "workspace_id", out var workspace) ||
                !Guid.TryParseExact(workspace, "D", out var workspaceId) || workspaceId == Guid.Empty ||
                !TryInstant(claims, "iat", out var issuedAt) ||
                !TryInstant(claims, "nbf", out var notBefore) ||
                !TryInstant(claims, "exp", out var expires) ||
                issuedAt > notBefore || notBefore > now || now >= expires ||
                expires <= issuedAt || expires - issuedAt > MaxLifetime)
                return null;

            // Ignore asserted scopes and roles: only a trusted tenant-scoped lookup can grant them.
            Guid? sessionId = null;
            if (claims.TryGetProperty("jti", out var session))
            {
                if (session.ValueKind != JsonValueKind.String ||
                    !Guid.TryParseExact(session.GetString(), "D", out var parsed) || parsed == Guid.Empty)
                    return null;
                sessionId = parsed;
            }
            return new HumanJwtSubject(workspaceId, identityId, sessionId);
        }
        catch (SecurityTokenException) { return null; }
        catch (ArgumentException) { return null; }
        catch (FormatException) { return null; }
        catch (JsonException) { return null; }
        catch (OverflowException) { return null; }
    }

    /// <summary>
    /// Authentication plus explicit server-side role gate. Contextual policy remains a separate
    /// mandatory gate. The identity and grants must originate from current trusted persistence.
    /// </summary>
    public bool Allows(string? token, Guid requestedWorkspaceId, IdentitySnapshot? identity,
        string? requestedPermission, IEnumerable<RoleGrant>? assignedGrants, DateTimeOffset now)
    {
        var subject = Validate(token, now);
        // Session-bound tokens require a persisted live-session check beyond this standalone helper.
        if (subject is null || subject.SessionId is not null || identity is null || identity.Kind != IdentityKind.Human ||
            subject.WorkspaceId != requestedWorkspaceId || subject.WorkspaceId != identity.WorkspaceId ||
            subject.IdentityId != identity.IdentityId)
            return false;

        return RoleAuthorization.Allows(identity, requestedWorkspaceId, requestedPermission, assignedGrants);
    }

    private static bool UniqueObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(property => names.Add(property.Name));
    }

    private static bool TryString(JsonElement obj, string name, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.String)
            return false;
        value = field.GetString();
        return value is not null;
    }

    private static bool TryInstant(JsonElement obj, string name, out DateTimeOffset instant)
    {
        instant = default;
        if (!obj.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.Number ||
            !field.TryGetInt64(out var seconds))
            return false;
        try { instant = DateTimeOffset.FromUnixTimeSeconds(seconds); return true; }
        catch (ArgumentOutOfRangeException) { return false; }
    }
}

