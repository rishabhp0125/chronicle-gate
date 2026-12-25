using System.Text.Json;
using ChronicleGate.Identity;
using Xunit;

namespace ChronicleGate.Tests;

public sealed class ScopedCredentialTests
{
    private readonly DateTimeOffset now = new(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
    private readonly IdentitySnapshot actor = new(Guid.NewGuid(), Guid.NewGuid(), IdentityKind.Agent, true);
    private IssuedCredential Issue() => ScopedCredential.Issue(actor, ["orders:read"], now, TimeSpan.FromHours(1));

    [Fact]
    public void FreshSecretsDifferAndDigestIsNotSecret()
    {
        var issued = Issue();
        var second = Issue();
        Assert.Equal(64, issued.Secret.Length);
        Assert.NotEqual(issued.Secret, second.Secret);
        Assert.NotEqual(issued.Secret, issued.Credential.DigestHex);
        Assert.NotEqual(issued.Credential.DigestHex, second.Credential.DigestHex);
        Assert.True(issued.Credential.Allows(issued.Secret, actor, actor.WorkspaceId, "orders:read", now));
        Assert.False(issued.Credential.Allows(second.Secret, actor, actor.WorkspaceId, "orders:read", now));
        Assert.False(issued.Credential.Allows(issued.Credential.DigestHex, actor, actor.WorkspaceId, "orders:read", now));
    }

    [Fact]
    public void SerializationAndToStringDoNotExposeCredentialMaterial()
    {
        var issued = Issue();
        foreach (var output in new[] { JsonSerializer.Serialize(issued), issued.ToString(), issued.Credential.ToString() })
        {
            Assert.False(output!.Contains(issued.Secret, StringComparison.Ordinal));
            Assert.False(output.Contains(issued.Credential.DigestHex, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void WorkspaceActorScopeAndCurrentStateAreAllRequired()
    {
        var issued = Issue();
        bool Allows(IdentitySnapshot? identity, Guid workspace, string? scope)
            => issued.Credential.Allows(issued.Secret, identity, workspace, scope, now);
        Assert.False(Allows(null, actor.WorkspaceId, "orders:read"));
        Assert.False(Allows(actor, Guid.NewGuid(), "orders:read"));
        Assert.False(Allows(actor with { WorkspaceId = Guid.NewGuid() }, actor.WorkspaceId, "orders:read"));
        Assert.False(Allows(actor with { IdentityId = Guid.NewGuid() }, actor.WorkspaceId, "orders:read"));
        Assert.False(Allows(actor with { IsActive = false }, actor.WorkspaceId, "orders:read"));
        Assert.False(Allows(actor with { Kind = IdentityKind.Human }, actor.WorkspaceId, "orders:read"));
        Assert.False(Allows(actor, actor.WorkspaceId, "orders:write"));
        Assert.False(Allows(actor, actor.WorkspaceId, "ORDERS:READ"));
        Assert.False(Allows(actor, actor.WorkspaceId, null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid")]
    public void MalformedTokensFailClosed(string? token)
    {
        var issued = Issue();
        Assert.False(issued.Credential.Allows(token, actor, actor.WorkspaceId, "orders:read", now));
        Assert.False(issued.Credential.Allows(new string('!', 64), actor, actor.WorkspaceId, "orders:read", now));
    }

    [Fact]
    public void CredentialNotYetValidExpiredOrRevokedFailsClosed()
    {
        var issued = Issue();
        bool Allows(ScopedCredential credential, DateTimeOffset time)
            => credential.Allows(issued.Secret, actor, actor.WorkspaceId, "orders:read", time);
        Assert.False(Allows(issued.Credential, now.AddTicks(-1)));
        Assert.True(Allows(issued.Credential, now.AddHours(1).AddTicks(-1)));
        Assert.False(Allows(issued.Credential, now.AddHours(1)));
        Assert.False(Allows(issued.Credential.Revoke(), now));
    }

    [Fact]
    public void RestoredCredentialRetainsScopeAndRevocation()
    {
        var issued = Issue();
        var original = issued.Credential;
        ScopedCredential Restore(bool revoked) => ScopedCredential.Restore(original.CredentialId,
            original.WorkspaceId, original.IdentityId, original.IssuedAt, original.ExpiresAt,
            revoked, original.Scopes, original.DigestHex);
        Assert.True(Restore(false).Allows(issued.Secret, actor, actor.WorkspaceId, "orders:read", now));
        Assert.False(Restore(true).Allows(issued.Secret, actor, actor.WorkspaceId, "orders:read", now));
        var revoked = original.Revoke();
        Assert.Same(revoked, revoked.Revoke());
    }

    [Fact]
    public void IssuanceRejectsInactiveHumanAndUnboundedOrInvalidScope()
    {
        Assert.Throws<ArgumentException>(() => ScopedCredential.Issue(actor with { IsActive = false },
            ["orders:read"], now, TimeSpan.FromHours(1)));
        Assert.Throws<ArgumentException>(() => ScopedCredential.Issue(actor with { Kind = IdentityKind.Human },
            ["orders:read"], now, TimeSpan.FromHours(1)));
        Assert.Throws<ArgumentException>(() => ScopedCredential.Issue(actor, ["*"], now, TimeSpan.FromHours(1)));
        Assert.Throws<ArgumentException>(() => ScopedCredential.Issue(actor, [], now, TimeSpan.FromHours(1)));
        Assert.Throws<ArgumentException>(() => ScopedCredential.Issue(actor, Enumerable.Repeat("read", 65), now, TimeSpan.FromHours(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScopedCredential.Issue(actor, ["read"], now, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => ScopedCredential.Issue(actor, ["read"], now, TimeSpan.FromDays(31)));
    }

    [Fact]
    public void RolePermissionMustBelongToActiveIdentityAndWorkspaceAndMatchExactly()
    {
        var grant = new RoleGrant(actor.WorkspaceId, actor.IdentityId, "orders:read");
        bool Allows(IdentitySnapshot? identity, Guid workspace, string? permission, RoleGrant[]? grants)
            => RoleAuthorization.Allows(identity, workspace, permission, grants);
        Assert.True(Allows(actor, actor.WorkspaceId, "orders:read", [grant]));
        Assert.False(Allows(actor, actor.WorkspaceId, "orders:read", []));
        Assert.False(Allows(actor, actor.WorkspaceId, "orders:read", null));
        Assert.False(Allows(actor with { IsActive = false }, actor.WorkspaceId, "orders:read", [grant]));
        Assert.False(Allows(actor, actor.WorkspaceId, "orders:read", [grant with { WorkspaceId = Guid.NewGuid() }]));
        Assert.False(Allows(actor, actor.WorkspaceId, "orders:read", [grant with { IdentityId = Guid.NewGuid() }]));
        Assert.False(Allows(actor, Guid.NewGuid(), "orders:read", [grant]));
        Assert.False(Allows(actor, actor.WorkspaceId, "orders:write", [grant]));
        Assert.False(Allows(actor, actor.WorkspaceId, "orders:read", [grant with { Permission = "*" }]));
    }
}
