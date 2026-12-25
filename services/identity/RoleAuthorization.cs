namespace ChronicleGate.Identity;

// Trusted server-side projection of assigned roles and their explicit permissions.
// Never deserialize grants from a request or treat them as a policy decision.
public sealed record RoleGrant(Guid WorkspaceId, Guid IdentityId, string Permission);

public static class RoleAuthorization
{
    public static bool Allows(IdentitySnapshot? identity, Guid requestedWorkspaceId,
        string? requestedPermission, IEnumerable<RoleGrant>? assignedGrants)
    {
        if (identity is null || !identity.IsActive || !Enum.IsDefined(identity.Kind) ||
            identity.IdentityId == Guid.Empty || requestedWorkspaceId == Guid.Empty ||
            identity.WorkspaceId != requestedWorkspaceId ||
            !ScopedCredential.ValidScope(requestedPermission) || assignedGrants is null)
            return false;

        return assignedGrants.Any(grant => grant is not null &&
            grant.WorkspaceId == requestedWorkspaceId && grant.IdentityId == identity.IdentityId &&
            string.Equals(grant.Permission, requestedPermission, StringComparison.Ordinal));
    }
}
