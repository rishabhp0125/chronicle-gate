using Microsoft.EntityFrameworkCore;

namespace ChronicleGate.Persistence;

// Read model only. Schema changes remain explicit SQL migrations in TenantMigrationContext.
internal sealed class TenantReadContext(
    DbContextOptions<TenantReadContext> options, Guid workspaceId) : DbContext(options)
{
    public Guid WorkspaceId { get; } = workspaceId;

    internal DbSet<WorkspaceRow> Workspaces => Set<WorkspaceRow>();
    internal DbSet<IdentityRow> Identities => Set<IdentityRow>();
    internal DbSet<RoleRow> Roles => Set<RoleRow>();
    internal DbSet<IdentityRoleRow> IdentityRoles => Set<IdentityRoleRow>();
    internal DbSet<RolePermissionRow> RolePermissions => Set<RolePermissionRow>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        var workspace = model.Entity<WorkspaceRow>();
        workspace.ToTable("workspaces", "chronicle_gate");
        workspace.HasKey(x => x.WorkspaceId);
        workspace.Property(x => x.WorkspaceId).HasColumnName("workspace_id").ValueGeneratedNever();
        workspace.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(120).IsRequired();
        workspace.HasQueryFilter(x => x.WorkspaceId == WorkspaceId);

        var identity = model.Entity<IdentityRow>();
        identity.ToTable("identities", "chronicle_gate");
        identity.HasKey(x => new { x.WorkspaceId, x.IdentityId });
        identity.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
        identity.Property(x => x.IdentityId).HasColumnName("identity_id");
        identity.Property(x => x.IdentityKind).HasColumnName("identity_kind").HasMaxLength(16).IsRequired();
        identity.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(120).IsRequired();
        identity.Property(x => x.IsActive).HasColumnName("is_active");
        identity.HasOne<WorkspaceRow>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.NoAction);
        identity.HasQueryFilter(x => x.WorkspaceId == WorkspaceId);

        var role = model.Entity<RoleRow>();
        role.ToTable("roles", "chronicle_gate");
        role.HasKey(x => new { x.WorkspaceId, x.RoleId });
        role.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
        role.Property(x => x.RoleId).HasColumnName("role_id");
        role.Property(x => x.RoleKey).HasColumnName("role_key").HasMaxLength(64).IsRequired();
        role.HasIndex(x => new { x.WorkspaceId, x.RoleKey }).IsUnique();
        role.HasOne<WorkspaceRow>().WithMany().HasForeignKey(x => x.WorkspaceId).OnDelete(DeleteBehavior.NoAction);
        role.HasQueryFilter(x => x.WorkspaceId == WorkspaceId);

        var link = model.Entity<IdentityRoleRow>();
        link.ToTable("identity_roles", "chronicle_gate");
        link.HasKey(x => new { x.WorkspaceId, x.IdentityId, x.RoleId });
        link.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
        link.Property(x => x.IdentityId).HasColumnName("identity_id");
        link.Property(x => x.RoleId).HasColumnName("role_id");
        link.HasOne<IdentityRow>().WithMany().HasForeignKey(x => new { x.WorkspaceId, x.IdentityId }).OnDelete(DeleteBehavior.NoAction);
        link.HasOne<RoleRow>().WithMany().HasForeignKey(x => new { x.WorkspaceId, x.RoleId }).OnDelete(DeleteBehavior.NoAction);
        link.HasQueryFilter(x => x.WorkspaceId == WorkspaceId);

        var grant = model.Entity<RolePermissionRow>();
        grant.ToTable("role_permissions", "chronicle_gate");
        grant.HasKey(x => new { x.WorkspaceId, x.RoleId, x.Permission });
        grant.Property(x => x.WorkspaceId).HasColumnName("workspace_id");
        grant.Property(x => x.RoleId).HasColumnName("role_id");
        grant.Property(x => x.Permission).HasColumnName("permission").HasMaxLength(64).IsRequired();
        grant.HasOne<RoleRow>().WithMany().HasForeignKey(x => new { x.WorkspaceId, x.RoleId }).OnDelete(DeleteBehavior.NoAction);
        grant.HasQueryFilter(x => x.WorkspaceId == WorkspaceId);
    }

    internal sealed class WorkspaceRow
    {
        public Guid WorkspaceId { get; set; }
        public string DisplayName { get; set; } = "";
    }

    internal sealed class IdentityRow
    {
        public Guid WorkspaceId { get; set; }
        public Guid IdentityId { get; set; }
        public string IdentityKind { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public bool IsActive { get; set; }
    }

    internal sealed class RoleRow
    {
        public Guid WorkspaceId { get; set; }
        public Guid RoleId { get; set; }
        public string RoleKey { get; set; } = "";
    }

    internal sealed class RolePermissionRow
    {
        public Guid WorkspaceId { get; set; }
        public Guid RoleId { get; set; }
        public string Permission { get; set; } = "";
    }

    internal sealed class IdentityRoleRow
    {
        public Guid WorkspaceId { get; set; }
        public Guid IdentityId { get; set; }
        public Guid RoleId { get; set; }
    }
}
