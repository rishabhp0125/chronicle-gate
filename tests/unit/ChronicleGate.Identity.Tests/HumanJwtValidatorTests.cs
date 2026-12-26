using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChronicleGate.Identity;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class HumanJwtValidatorTests
{
    private const string Issuer = "https://example.invalid/chronicle-issuer";
    private const string Audience = "chronicle-api";
    private readonly DateTimeOffset now = new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly IdentitySnapshot actor = new(Guid.NewGuid(), Guid.NewGuid(), IdentityKind.Human, true);

    private HumanJwtValidator Validator => new(Issuer, Audience, key);
    private RoleGrant Grant => new(actor.WorkspaceId, actor.IdentityId, "orders:read");

    private string Token(Action<Dictionary<string, object>>? change = null, byte[]? signingKey = null,
        string alg = SecurityAlgorithms.HmacSha256, string typ = "at+jwt")
    {
        // Only fresh synthetic signing keys and synthetic identity metadata are used.
        // Emit compact JWTs ourselves in the test fixture to exercise invalid structures as well.
        var claims = new Dictionary<string, object>
        {
            ["iss"] = Issuer,
            ["aud"] = Audience,
            ["sub"] = actor.IdentityId.ToString("D"),
            ["workspace_id"] = actor.WorkspaceId.ToString("D"),
            ["iat"] = now.ToUnixTimeSeconds(),
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(10).ToUnixTimeSeconds(),
            ["role"] = "admin",
            ["scope"] = "*"
        };
        change?.Invoke(claims);
        return Sign(JsonSerializer.Serialize(claims), signingKey ?? key, alg, typ);
    }

    private static string Sign(string payload, byte[] signingKey, string alg = "HS256", string typ = "at+jwt")
    {
        var header = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { alg, typ })));
        var body = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(payload));
        var input = header + "." + body;
        byte[] signature = alg switch
        {
            "HS384" => HMACSHA384.HashData(signingKey, Encoding.ASCII.GetBytes(input)),
            "none" => [],
            _ => HMACSHA256.HashData(signingKey, Encoding.ASCII.GetBytes(input))
        };
        return input + "." + (signature.Length == 0 ? "" : Base64UrlEncoder.Encode(signature));
    }

    [Fact]
    public void ValidTokenAuthenticatesOnlyItsExactTrustedHumanIdentityAndGrant()
    {
        var validator = Validator;
        var token = Token();
        Assert.Equal(new HumanJwtSubject(actor.WorkspaceId, actor.IdentityId), validator.Validate(token, now));
        Assert.True(validator.Allows(token, actor.WorkspaceId, actor, "orders:read", [Grant], now));
        Assert.False(validator.Allows(token, actor.WorkspaceId, actor, "orders:read", [], now));
        Assert.False(validator.Allows(token, actor.WorkspaceId, actor, "orders:write", [Grant], now));
        Assert.False(validator.Allows(token, actor.WorkspaceId, actor with { IsActive = false }, "orders:read", [Grant], now));
        Assert.False(validator.Allows(token, actor.WorkspaceId, actor with { Kind = IdentityKind.Agent }, "orders:read", [Grant], now));
        Assert.False(validator.Allows(token, actor.WorkspaceId, actor with { IdentityId = Guid.NewGuid() }, "orders:read", [Grant], now));
        Assert.False(validator.Allows(token, actor.WorkspaceId, actor with { WorkspaceId = Guid.NewGuid() }, "orders:read", [Grant], now));
        Assert.False(validator.Allows(token, Guid.NewGuid(), actor, "orders:read", [Grant], now));
        Assert.False(validator.Allows(token, actor.WorkspaceId, actor, "orders:read",
            [Grant with { WorkspaceId = Guid.NewGuid() }], now));
        Assert.False(validator.Allows(token, actor.WorkspaceId, null, "orders:read", [Grant], now));
    }

    [Fact]
    public void SignatureAlgorithmTypeAndIssuerAreStrict()
    {
        var validator = Validator;
        var valid = Token();
        var parts = valid.Split('.');
        var damaged = parts[0] + "." + parts[1] + "." +
            Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        Assert.Null(validator.Validate(damaged, now));
        Assert.Null(validator.Validate(Token(signingKey: RandomNumberGenerator.GetBytes(32)), now));
        Assert.Null(validator.Validate(Token(alg: "none"), now));
        Assert.Null(validator.Validate(Token(alg: "HS384"), now));
        Assert.Null(validator.Validate(Token(typ: "JWT"), now));
        Assert.Null(validator.Validate(Token(c => c["iss"] = Issuer + "/"), now));
        Assert.Null(validator.Validate(Token(c => c.Remove("iss")), now));
        Assert.Throws<ArgumentException>(() => new HumanJwtValidator(Issuer, Audience, new byte[31]));
    }

    [Fact]
    public void AudienceMustBePresentAndExactlyMatch()
    {
        var validator = Validator;
        Assert.Null(validator.Validate(Token(c => c["aud"] = Audience + "/"), now));
        Assert.Null(validator.Validate(Token(c => c["aud"] = "some-other-api"), now));
        Assert.Null(validator.Validate(Token(c => c.Remove("aud")), now));
        Assert.Null(validator.Validate(Token(c => c["aud"] = new[] { Audience, "other-api" }), now));
    }

    [Fact]
    public void LifetimeRequiresIssuanceNotBeforeExpirationAndBoundedDuration()
    {
        var validator = Validator;
        var token = Token();
        Assert.NotNull(validator.Validate(token, now.AddMinutes(10).AddTicks(-1)));
        Assert.Null(validator.Validate(token, now.AddMinutes(10)));
        Assert.Null(validator.Validate(token, now.AddTicks(-1)));
        Assert.Null(validator.Validate(Token(c => c.Remove("iat")), now));
        Assert.Null(validator.Validate(Token(c => c.Remove("nbf")), now));
        Assert.Null(validator.Validate(Token(c => c.Remove("exp")), now));
        Assert.Null(validator.Validate(Token(c => c["iat"] = now.AddMinutes(1).ToUnixTimeSeconds()), now));
        Assert.Null(validator.Validate(Token(c => c["nbf"] = now.AddMinutes(1).ToUnixTimeSeconds()), now));
        Assert.Null(validator.Validate(Token(c => c["exp"] = now.AddMinutes(16).ToUnixTimeSeconds()), now));
        Assert.Null(validator.Validate(Token(c => c["iat"] = "not-an-integer"), now));
    }

    [Fact]
    public void InvalidMissingAndDuplicateIdentityClaimsFailClosed()
    {
        var validator = Validator;
        Assert.Null(validator.Validate(Token(c => c.Remove("sub")), now));
        Assert.Null(validator.Validate(Token(c => c["sub"] = Guid.Empty.ToString("D")), now));
        Assert.Null(validator.Validate(Token(c => c["sub"] = "not-a-guid"), now));
        Assert.Null(validator.Validate(Token(c => c["workspace_id"] = Guid.Empty.ToString("D")), now));
        Assert.Null(validator.Validate(Token(c => c.Remove("workspace_id")), now));
        Assert.Null(validator.Validate(Token(c => c["workspace_id"] = new[] { actor.WorkspaceId.ToString("D") }), now));

        var payload = Base64UrlEncoder.Decode(Token().Split('.')[1]);
        var duplicated = payload[..^1] + ",\"sub\":\"" + actor.IdentityId.ToString("D") + "\"}";
        Assert.Null(validator.Validate(Sign(duplicated, key), now));
        var other = Token(c => c["workspace_id"] = Guid.NewGuid().ToString("D"));
        Assert.False(validator.Allows(other, actor.WorkspaceId, actor, "orders:read", [Grant], now));
    }

    [Fact]
    public void MalformedAndOversizeInputReturnsNoSubject()
    {
        var validator = Validator;
        Assert.Null(validator.Validate(null, now));
        Assert.Null(validator.Validate("", now));
        Assert.Null(validator.Validate("not.a.jwt", now));
        Assert.Null(validator.Validate("!@#.!@#.!@#", now));
        Assert.Null(validator.Validate(new string('a', 8193), now));
    }
}
