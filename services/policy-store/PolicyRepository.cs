using System.Text.Json;
using ChronicleGate.Policy;
using Npgsql;
using NpgsqlTypes;

namespace ChronicleGate.PolicyStore;

public sealed record PolicySimulationCase(TrustedPolicyContext Context, TrustedPolicyRow Row);
public sealed record PolicyReview(Guid ReviewId, Guid VersionId, long Generation,
    int Cases, int BaselineAllowed, int CandidateAllowed, int Changed);

/// <summary>Trusted server-only adapter. Scope must come from authentication; inputs for simulation
/// must be approved synthetic/authorized cases. Never bind this class directly to public requests.
/// A current active human with the exact policy-admin role is required for every mutation.</summary>
public sealed class PolicyRepository
{
    private readonly string connectionString;
    private readonly Guid workspaceId;
    private readonly Guid actorId;
    private readonly string? requiredManagerPermission;
    private readonly Guid? requiredHumanSessionId;
    private readonly DateTimeOffset? sessionCheckTime;
    public PolicyRepository(string connectionString, Guid trustedWorkspaceId, Guid trustedActorId,
        string? requiredManagerPermission = null, Guid? requiredHumanSessionId = null, DateTimeOffset? sessionCheckTime = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        if (trustedWorkspaceId == Guid.Empty || trustedActorId == Guid.Empty) throw new ArgumentException("Invalid trusted scope.");
        this.connectionString = connectionString;
        workspaceId = trustedWorkspaceId;
        actorId = trustedActorId;
        if (requiredManagerPermission is not null && (string.IsNullOrWhiteSpace(requiredManagerPermission) || requiredManagerPermission.Length > 64))
            throw new ArgumentException("Invalid required permission.");
        this.requiredManagerPermission = requiredManagerPermission;
        if ((requiredHumanSessionId is null) != (sessionCheckTime is null) || requiredHumanSessionId == Guid.Empty)
            throw new ArgumentException("Invalid required session.");
        this.requiredHumanSessionId = requiredHumanSessionId;
        this.sessionCheckTime = sessionCheckTime;
    }

    public async Task SaveDraftAsync(PolicyVersion version, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (version.WorkspaceId != workspaceId) throw new UnauthorizedAccessException();
        var rules = version.Rules.Select(x => new StoredRule(x.RuleId, x.Effect, x.Resource,
            x.Action, x.RequiredRole, x.RequiredPurpose, x.Scope, x.Fields.Order().ToArray(), x.MaskedFields.Order().ToArray())).ToArray();
        var json = JsonSerializer.Serialize(rules);
        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await RequireManagerAsync(conn, tx, ct);
        await using (var create = Command(conn, tx, """
            INSERT INTO chronicle_gate.policies(workspace_id,policy_id) VALUES (@w,@p) ON CONFLICT DO NOTHING
            """, version.PolicyId))
            await create.ExecuteNonQueryAsync(ct);
        await using var insert = Command(conn, tx, """
            INSERT INTO chronicle_gate.policy_versions(workspace_id,policy_id,version_id,rules,created_by)
            VALUES (@w,@p,@v,@rules,@a)
            """, version.PolicyId);
        insert.Parameters.AddWithValue("v",version.VersionId);
        insert.Parameters.AddWithValue("a",actorId);
        insert.Parameters.AddWithValue("rules",NpgsqlDbType.Jsonb,json);
        await insert.ExecuteNonQueryAsync(ct); // No upsert: version content is immutable through this adapter.
        await tx.CommitAsync(ct);
    }

    // Read path is intended for a trusted policy service, with caller-enforced resource authorization.
    public async Task<PolicyVersion?> GetActiveAsync(Guid policyId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var pointer = await LockPolicyAsync(conn,tx,policyId,ct);
        var result = pointer?.VersionId is Guid versionId ? await ReadVersionAsync(conn,tx,policyId,versionId,ct) : null;
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<PolicyReview> ReviewAsync(Guid policyId, Guid candidateVersionId,
        IEnumerable<PolicySimulationCase> trustedCases, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(trustedCases);
        var cases = trustedCases.Take(65).ToArray();
        if (cases.Length is < 1 or >64 || cases.Any(x => x is null || x.Context is null || x.Row is null ||
            x.Context.WorkspaceId != workspaceId || x.Row.WorkspaceId != workspaceId))
            throw new ArgumentException("Only bounded workspace-local simulation cases are allowed.");
        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await RequireManagerAsync(conn,tx,ct);
        var pointer = await LockPolicyAsync(conn,tx,policyId,ct) ?? throw new InvalidOperationException("Policy unavailable.");
        var candidate = await ReadVersionAsync(conn,tx,policyId,candidateVersionId,ct) ?? throw new InvalidOperationException("Version unavailable.");
        var baseline = pointer.VersionId is Guid old ? await ReadVersionAsync(conn,tx,policyId,old,ct) : null;
        int before = 0, after = 0, changed = 0;
        foreach (var item in cases)
        {
            var b = PolicyEvaluator.Evaluate(baseline,item.Context,item.Row);
            var c = PolicyEvaluator.Evaluate(candidate,item.Context,item.Row);
            before += b.Allowed ? 1 : 0;
            after += c.Allowed ? 1 : 0;
            if (b.Allowed != c.Allowed || b.Reason != c.Reason || b.Fields.Count != c.Fields.Count ||
                b.Fields.Any(x => !c.Fields.TryGetValue(x.Key,out var value) || !string.Equals(x.Value,value,StringComparison.Ordinal))) changed++;
        }
        var review = new PolicyReview(Guid.NewGuid(),candidateVersionId,pointer.Generation,cases.Length,before,after,changed);
        await using var insert = Command(conn,tx, """
            INSERT INTO chronicle_gate.policy_reviews(workspace_id,policy_id,review_id,version_id,reviewed_generation,reviewed_by,cases,baseline_allowed,candidate_allowed,changed)
            VALUES (@w,@p,@r,@v,@g,@a,@n,@b,@c,@d)
            """,policyId);
        insert.Parameters.AddWithValue("r",review.ReviewId);
        insert.Parameters.AddWithValue("v",candidateVersionId);
        insert.Parameters.AddWithValue("g",review.Generation);
        insert.Parameters.AddWithValue("a",actorId);
        insert.Parameters.AddWithValue("n",review.Cases);
        insert.Parameters.AddWithValue("b",before);
        insert.Parameters.AddWithValue("c",after);
        insert.Parameters.AddWithValue("d",changed);
        await insert.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return review;
    }

    // An explicit reviewed activation is required for every change, including rollback to a prior version.
    // Generation fencing invalidates reviews even when the active version eventually returns to a prior ID.
    public async Task<bool> ActivateAsync(Guid policyId, Guid reviewId, CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await RequireManagerAsync(conn,tx,ct);
        var pointer = await LockPolicyAsync(conn,tx,policyId,ct);
        if (pointer is null) return false;
        Guid version;
        await using (var select = Command(conn,tx, """
            SELECT version_id FROM chronicle_gate.policy_reviews
            WHERE workspace_id=@w AND policy_id=@p AND review_id=@r AND reviewed_generation=@g
            """,policyId))
        {
            select.Parameters.AddWithValue("r",reviewId);
            select.Parameters.AddWithValue("g",pointer.Generation);
            if (await select.ExecuteScalarAsync(ct) is not Guid candidate || candidate == pointer.VersionId) return false;
            version = candidate;
        }
        await using (var update = Command(conn,tx, """
            UPDATE chronicle_gate.policies SET active_version_id=@v,generation=generation+1 WHERE workspace_id=@w AND policy_id=@p
            """,policyId))
        {
            update.Parameters.AddWithValue("v",version);
            await update.ExecuteNonQueryAsync(ct);
        }
        await using var log = Command(conn,tx, """
            INSERT INTO chronicle_gate.policy_activations(workspace_id,policy_id,generation,review_id,activated_by)
            VALUES (@w,@p,@g,@r,@a)
            """,policyId);
        log.Parameters.AddWithValue("g",checked(pointer.Generation+1));
        log.Parameters.AddWithValue("r",reviewId);
        log.Parameters.AddWithValue("a",actorId);
        await log.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task RequireManagerAsync(NpgsqlConnection connection,NpgsqlTransaction tx,CancellationToken ct)
    {
        // Lock the membership rows through commit so revocation cannot race an activation.
        await using var command = new NpgsqlCommand("""
            SELECT 1 FROM chronicle_gate.identities i
            JOIN chronicle_gate.identity_roles ir USING (workspace_id,identity_id)
            JOIN chronicle_gate.roles r USING (workspace_id,role_id)
            WHERE i.workspace_id=@w AND i.identity_id=@a AND i.is_active AND i.identity_kind='human' AND r.role_key='policy-admin'
            FOR SHARE OF i,ir,r
            """,connection,tx);
        command.Parameters.AddWithValue("w",workspaceId);
        command.Parameters.AddWithValue("a",actorId);
        if (await command.ExecuteScalarAsync(ct) is null) throw new UnauthorizedAccessException();
        if (requiredManagerPermission is not null)
        {
            await using var grant = new NpgsqlCommand("""
                SELECT 1 FROM chronicle_gate.identity_roles ir
                JOIN chronicle_gate.role_permissions rp USING (workspace_id,role_id)
                WHERE ir.workspace_id=@w AND ir.identity_id=@a AND rp.permission=@permission
                LIMIT 1 FOR SHARE OF ir,rp
                """,connection,tx);
            grant.Parameters.AddWithValue("w",workspaceId);
            grant.Parameters.AddWithValue("a",actorId);
            grant.Parameters.AddWithValue("permission",requiredManagerPermission);
            if (await grant.ExecuteScalarAsync(ct) is null) throw new UnauthorizedAccessException();
        }
        if (requiredHumanSessionId is Guid sessionId)
        {
            await using var session = new NpgsqlCommand("""
                SELECT 1 FROM chronicle_gate.human_sessions
                WHERE workspace_id=@w AND identity_id=@a AND session_id=@s
                  AND NOT is_revoked AND issued_at<=@now AND expires_at>@now FOR SHARE
                """, connection, tx);
            session.Parameters.AddWithValue("w", workspaceId);
            session.Parameters.AddWithValue("a", actorId);
            session.Parameters.AddWithValue("s", sessionId);
            session.Parameters.AddWithValue("now", sessionCheckTime!.Value.ToUniversalTime());
            if (await session.ExecuteScalarAsync(ct) is null) throw new UnauthorizedAccessException();
        }
    }

    private async Task<Pointer?> LockPolicyAsync(NpgsqlConnection conn,NpgsqlTransaction tx,Guid policyId,CancellationToken ct)
    {
        await using var cmd = Command(conn,tx, """
            SELECT active_version_id,generation FROM chronicle_gate.policies WHERE workspace_id=@w AND policy_id=@p FOR UPDATE
            """,policyId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new Pointer(reader.IsDBNull(0) ? null : reader.GetGuid(0),reader.GetInt64(1));
    }

    private async Task<PolicyVersion?> ReadVersionAsync(NpgsqlConnection conn,NpgsqlTransaction tx,Guid policyId,Guid versionId,CancellationToken ct)
    {
        await using var cmd = Command(conn,tx, """
            SELECT rules::text FROM chronicle_gate.policy_versions WHERE workspace_id=@w AND policy_id=@p AND version_id=@v
            """,policyId);
        cmd.Parameters.AddWithValue("v",versionId);
        if (await cmd.ExecuteScalarAsync(ct) is not string json) return null;
        var rules = JsonSerializer.Deserialize<StoredRule[]>(json) ?? throw new InvalidOperationException("Invalid policy storage.");
        return new PolicyVersion(workspaceId,policyId,versionId,rules.Select(x =>
            new PolicyRule(x.RuleId,x.Effect,x.Resource,x.Action,x.RequiredRole,x.RequiredPurpose,x.Scope,x.Fields,x.MaskedFields)));
    }

    private NpgsqlCommand Command(NpgsqlConnection conn,NpgsqlTransaction tx,string sql,Guid policyId)
    {
        if (policyId==Guid.Empty) throw new ArgumentException("Policy ID required.");
        var command = new NpgsqlCommand(sql,conn,tx);
        command.Parameters.AddWithValue("w",workspaceId);
        command.Parameters.AddWithValue("p",policyId);
        return command;
    }
    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new NpgsqlConnection(connectionString);
        try { await conn.OpenAsync(ct); return conn; }
        catch { await conn.DisposeAsync(); throw; }
    }
    private sealed record Pointer(Guid? VersionId,long Generation);
    private sealed record StoredRule(Guid RuleId,RuleEffect Effect,string Resource,string Action,
        string? RequiredRole,string? RequiredPurpose,RowScope Scope,string[] Fields,string[] MaskedFields);
}

