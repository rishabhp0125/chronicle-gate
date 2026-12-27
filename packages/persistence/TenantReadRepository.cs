using Microsoft.EntityFrameworkCore;

namespace ChronicleGate.Persistence;

public sealed record WorkspaceSnapshot(Guid WorkspaceId, string DisplayName);
public sealed record IdentitySnapshot(Guid WorkspaceId, Guid IdentityId, string IdentityKind, string DisplayName, bool IsActive);
public sealed record RoleSnapshot(Guid WorkspaceId, Guid RoleId, string RoleKey);
public sealed record RolePermissionSnapshot(Guid WorkspaceId, Guid IdentityId, string Permission);

/// <summary>
/// Server-side, read-only repository bound to exactly one verified workspace.
/// The caller MUST obtain the workspace ID from trusted authorization context, never directly from
/// a client-supplied identifier. This is not an authentication or authorization service.
/// Use a separate instance per request; do not share it across concurrent operations.
/// </summary>
public sealed class TenantReadRepository : IAsyncDisposable
{
    private readonly TenantReadContext context;
    private readonly Guid workspaceId;

    public TenantReadRepository(string connectionString, Guid workspaceId)
    {
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("A nonempty authorized workspace ID is required.", nameof(workspaceId));
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        this.workspaceId = workspaceId;
        var options = new DbContextOptionsBuilder<TenantReadContext>()
            .UseNpgsql(connectionString)
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .Options;
        context = new TenantReadContext(options, workspaceId);
    }

    public Task<WorkspaceSnapshot?> GetWorkspaceAsync(CancellationToken cancellationToken = default) =>
        context.Workspaces
            .Where(x => x.WorkspaceId == workspaceId)
            .Select(x => new WorkspaceSnapshot(x.WorkspaceId, x.DisplayName))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<IdentitySnapshot?> GetIdentityAsync(Guid identityId, CancellationToken cancellationToken = default) =>
        context.Identities
            .Where(x => x.WorkspaceId == workspaceId && x.IdentityId == identityId)
            .Select(x => new IdentitySnapshot(x.WorkspaceId, x.IdentityId, x.IdentityKind, x.DisplayName, x.IsActive))
            .SingleOrDefaultAsync(cancellationToken);

    // These are assigned roles, not an authorization decision. Inactive status and credential
    // validity must still be checked by the authorization layer before these roles are used.
    public async Task<IReadOnlyList<RoleSnapshot>> GetAssignedRolesAsync(Guid identityId, CancellationToken cancellationToken = default)
    {
        return await (from link in context.IdentityRoles
                      join role in context.Roles
                          on new { link.WorkspaceId, link.RoleId } equals new { role.WorkspaceId, role.RoleId }
                      where link.WorkspaceId == workspaceId && role.WorkspaceId == workspaceId && link.IdentityId == identityId
                      orderby role.RoleKey
                      select new RoleSnapshot(role.WorkspaceId, role.RoleId, role.RoleKey))
                     .ToArrayAsync(cancellationToken);
    }

    // Never infer authorization from a role's name or from client claims. Only persisted,
    // workspace-scoped role assignments and explicit grants can produce permission snapshots.
    public async Task<IReadOnlyList<RolePermissionSnapshot>> GetAssignedPermissionsAsync(Guid identityId,
        CancellationToken cancellationToken = default)
    {
        return await (from link in context.IdentityRoles
                      join grant in context.RolePermissions
                          on new { link.WorkspaceId, link.RoleId } equals new { grant.WorkspaceId, grant.RoleId }
                      where link.WorkspaceId == workspaceId && grant.WorkspaceId == workspaceId && link.IdentityId == identityId
                      select new RolePermissionSnapshot(grant.WorkspaceId, link.IdentityId, grant.Permission))
                     .Distinct().ToArrayAsync(cancellationToken);
    }

    public ValueTask DisposeAsync() => context.DisposeAsync();
}
