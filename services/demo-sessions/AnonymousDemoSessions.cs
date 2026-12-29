using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Npgsql;

namespace ChronicleGate.DemoSessions;

public enum DemoAdmission { Issued, ActiveCapacity, StorageCapacity, RateLimited }
public sealed record DemoSessionScope(Guid SessionId, Guid WorkspaceId, DateTimeOffset ExpiresAt);

// Deliberately not a record: prevent accidental secret expansion by ToString or JSON.
// A future secure HTTPS boundary must explicitly deliver Secret once, with no-store.
public sealed class IssuedDemoSession
{
    public DemoSessionScope Scope { get; }
    [JsonIgnore] public string Secret { get; }
    internal IssuedDemoSession(DemoSessionScope scope, string secret) => (Scope,Secret) = (scope,secret);
}

public sealed record DemoAdmissionResult(DemoAdmission Status, IssuedDemoSession? Session);
public sealed record DemoRetentionResult(int Removed, int RetainedWithDependencies);

/// <summary>Trusted server-only isolated synthetic sessions. No role grants, authenticated operator
/// identity, arbitrary workspace selection, external effects, or public route. Future demo endpoints
/// must consume an action in the same transaction as workspace-scoped work.</summary>
public sealed class AnonymousDemoSessions(NpgsqlDataSource source)
{
    private readonly NpgsqlDataSource database = source ?? throw new ArgumentNullException(nameof(source));
    public const int MaxAllocatedWorkspaces = 64;
    public const int MaxActiveSessions = 8;
    public const int MaxCreationsPerMinute = 4;
    public const int MaxActions = 32;
    public const int MaxCleanupPerRun = 8;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private const long AdmissionLock = 0x434744454D4F0001L;

    public async Task<DemoAdmissionResult> TryCreateAsync(CancellationToken ct = default)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        // Serialize all admission across processes. No retries on unavailable database.
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@gate)",conn,tx))
        {
            gate.Parameters.AddWithValue("gate",AdmissionLock);
            await gate.ExecuteNonQueryAsync(ct);
        }
        var now = await DatabaseNowAsync(tx,ct);
        await using (var count = new NpgsqlCommand("""
            SELECT count(*),
                count(*) FILTER (WHERE NOT revoked AND expires_at>@now),
                count(*) FILTER (WHERE issued_at>@cutoff)
            FROM chronicle_gate.anonymous_demo_sessions
            """,conn,tx))
        {
            count.Parameters.AddWithValue("now",now);
            count.Parameters.AddWithValue("cutoff",now.AddMinutes(-1));
            await using var row = await count.ExecuteReaderAsync(ct);
            await row.ReadAsync(ct);
            if (row.GetInt64(0)>=MaxAllocatedWorkspaces) return new(DemoAdmission.StorageCapacity,null);
            if (row.GetInt64(1)>=MaxActiveSessions) return new(DemoAdmission.ActiveCapacity,null);
            if (row.GetInt64(2)>=MaxCreationsPerMinute) return new(DemoAdmission.RateLimited,null);
        }
        // No caller-supplied scope or credentials. Dedicated workspace with zero identities or grants.
        var workspace = Guid.NewGuid();
        var session = Guid.NewGuid();
        var expires = now+Lifetime;
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        try
        {
            await using (var workspaceInsert = new NpgsqlCommand("""
                INSERT INTO chronicle_gate.workspaces(workspace_id,display_name)
                VALUES (@w,'Anonymous synthetic demo')
                """,conn,tx))
            {
                workspaceInsert.Parameters.AddWithValue("w",workspace);
                await workspaceInsert.ExecuteNonQueryAsync(ct);
            }
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO chronicle_gate.anonymous_demo_sessions
                    (slot,session_id,workspace_id,proof_digest,issued_at,expires_at,retention_managed)
                SELECT candidate::smallint,@s,@w,@digest,@issued,@expires,true
                FROM generate_series(1,64) AS slots(candidate)
                WHERE NOT EXISTS (SELECT 1 FROM chronicle_gate.anonymous_demo_sessions d WHERE d.slot=candidate)
                ORDER BY candidate LIMIT 1
                """,conn,tx))
            {
                insert.Parameters.AddWithValue("s",session);
                insert.Parameters.AddWithValue("w",workspace);
                insert.Parameters.AddWithValue("digest",SHA256.HashData(secret));
                insert.Parameters.AddWithValue("issued",now);
                insert.Parameters.AddWithValue("expires",expires);
                if (await insert.ExecuteNonQueryAsync(ct)!=1)
                    throw new InvalidOperationException("Unable to allocate a bounded demo slot.");
            }
            await tx.CommitAsync(ct);
            return new(DemoAdmission.Issued,new IssuedDemoSession(new(session,workspace,expires),Convert.ToHexString(secret)));
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    // Internal maintenance only. Never accept a caller-selected workspace. Reuse capacity only
    // after expiration and complete removal of a known service-issued, empty workspace. Existing
    // unmarked sessions, renamed workspaces and all dependent data are retained and fail closed.
    // An admission lock keeps slot reuse and the rolling creation limit serialized.
    public Task<DemoRetentionResult> CleanupExpiredEmptyWorkspacesAsync(CancellationToken ct = default) =>
        CleanupExpiredWorkspacesAsync(false,ct);

    // Explicitly retire only the known service-owned bounded fixture run table. Other dependencies
    // remain restrictive and roll back the complete candidate, including run rows.
    public Task<DemoRetentionResult> CleanupExpiredManagedWorkspacesAsync(CancellationToken ct = default) =>
        CleanupExpiredWorkspacesAsync(true,ct);

    private async Task<DemoRetentionResult> CleanupExpiredWorkspacesAsync(bool retireRuns,CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var settings = Command(tx,"SET LOCAL lock_timeout = '2s'"))
            await settings.ExecuteNonQueryAsync(ct);
        // Take the same admission lock as creation; do not wait indefinitely for competing work.
        await using (var gate = Command(tx,"SELECT pg_advisory_xact_lock(@gate)"))
        {
            gate.Parameters.AddWithValue("gate",AdmissionLock);
            await gate.ExecuteNonQueryAsync(ct);
        }

        // Protect the schema check from concurrent DDL. PostgreSQL's current non-cascading,
        // immediate foreign keys make an empty-workspace delete safe even for new child tables.
        // Reject any schema with cascading actions, deferred/unvalidated constraints, or custom
        // triggers/rules on these two tables; never attempt generic deletion of child records.
        await using (var tables = Command(tx,"""
            LOCK TABLE chronicle_gate.anonymous_scenario_runs, chronicle_gate.anonymous_demo_sessions, chronicle_gate.workspaces IN ROW EXCLUSIVE MODE
            """))
            await tables.ExecuteNonQueryAsync(ct);
        await using (var unsafeSchema = Command(tx,"""
            SELECT EXISTS (
              SELECT 1 FROM pg_catalog.pg_constraint
              WHERE contype='f'
                AND confrelid IN ('chronicle_gate.workspaces'::regclass,'chronicle_gate.anonymous_demo_sessions'::regclass,'chronicle_gate.anonymous_scenario_runs'::regclass)
                AND (confdeltype NOT IN ('a','r') OR condeferrable OR NOT convalidated)
              UNION ALL
              SELECT 1 FROM pg_catalog.pg_trigger
              WHERE tgrelid IN ('chronicle_gate.workspaces'::regclass,'chronicle_gate.anonymous_demo_sessions'::regclass,'chronicle_gate.anonymous_scenario_runs'::regclass)
                AND NOT tgisinternal
              UNION ALL
              SELECT 1 FROM pg_catalog.pg_rewrite
              WHERE ev_class IN ('chronicle_gate.workspaces'::regclass,'chronicle_gate.anonymous_demo_sessions'::regclass,'chronicle_gate.anonymous_scenario_runs'::regclass)
            )
            """))
            if (await unsafeSchema.ExecuteScalarAsync(ct) is not false)
                throw new InvalidOperationException("Anonymous retention requires an immediate, non-cascading schema.");

        var now = await DatabaseNowAsync(tx,ct);
        var candidates = new List<(Guid Session,Guid Workspace)>();
        await using (var eligible = Command(tx,"""
            SELECT d.session_id,d.workspace_id FROM chronicle_gate.anonymous_demo_sessions d
            JOIN chronicle_gate.workspaces w ON w.workspace_id=d.workspace_id
            WHERE d.retention_managed AND d.expires_at<=@now AND d.issued_at<=@cutoff
              AND w.display_name='Anonymous synthetic demo'
            ORDER BY d.expires_at,d.slot LIMIT 64 FOR UPDATE OF d SKIP LOCKED
            """))
        {
            eligible.Parameters.AddWithValue("now",now);
            // Keep admission history for the entire rolling creation window, even if revoked.
            eligible.Parameters.AddWithValue("cutoff",now.AddMinutes(-1));
            await using var rows = await eligible.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct)) candidates.Add((rows.GetGuid(0),rows.GetGuid(1)));
        }

        int removed=0, retained=0;
        foreach (var candidate in candidates)
        {
            if (removed>=MaxCleanupPerRun) break;
            // A candidate with dependencies must not prevent maintenance of other empty ones.
            // Roll the pair back together. Neither workspace IDs nor session proofs are reused.
            await tx.SaveAsync("retention_candidate",ct);
            try
            {
                if (retireRuns)
                {
                    await using var runs = Command(tx,"""
                        DELETE FROM chronicle_gate.anonymous_scenario_runs WHERE session_id=@s
                        """);
                    runs.Parameters.AddWithValue("s",candidate.Session);
                    await runs.ExecuteNonQueryAsync(ct);
                }
                await using (var session = Command(tx,"""
                    DELETE FROM chronicle_gate.anonymous_demo_sessions
                    WHERE session_id=@s AND workspace_id=@w AND retention_managed
                      AND expires_at<=@now AND issued_at<=@cutoff
                    """))
                {
                    session.Parameters.AddWithValue("s",candidate.Session);
                    session.Parameters.AddWithValue("w",candidate.Workspace);
                    session.Parameters.AddWithValue("now",now);
                    session.Parameters.AddWithValue("cutoff",now.AddMinutes(-1));
                    if (await session.ExecuteNonQueryAsync(ct)!=1)
                        throw new InvalidOperationException("Retention candidate changed unexpectedly.");
                }
                await using (var workspace = Command(tx,"""
                    DELETE FROM chronicle_gate.workspaces
                    WHERE workspace_id=@w AND display_name='Anonymous synthetic demo'
                    """))
                {
                    workspace.Parameters.AddWithValue("w",candidate.Workspace);
                    if (await workspace.ExecuteNonQueryAsync(ct)!=1)
                    {
                        await tx.RollbackAsync("retention_candidate",ct);
                        retained++;
                    }
                    else removed++;
                }
            }
            catch (PostgresException ex) when (ex.SqlState==PostgresErrorCodes.ForeignKeyViolation)
            {
                await tx.RollbackAsync("retention_candidate",ct);
                retained++;
            }
            await tx.ReleaseAsync("retention_candidate",ct);
        }

        await tx.CommitAsync(ct);
        return new(removed,retained);
    }

    // Snapshot only (e.g. expiration display); never use a prior scope to authorize later work.
    public async Task<DemoSessionScope?> AuthenticateAsync(Guid sessionId, string? secret, CancellationToken ct = default)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await VerifyAsync(tx,sessionId,secret,false,ct);
        await tx.CommitAsync(ct);
        return row?.Scope;
    }

    // Current proof, expiry, revocation and action budget checked under row lock.
    // Future callers must perform bounded synthetic work within this same transaction;
    // the workspace is derived only from the verified row, never caller input.
    // Rollback cancels the reserved action along with the synthetic state changes.
    public async Task<DemoSessionScope?> ConsumeActionAsync(NpgsqlTransaction tx, Guid sessionId, string? secret,
        CancellationToken ct = default)
    {
        var row = await VerifyAsync(tx,sessionId,secret,true,ct);
        if (row is null || row.UsedActions>=MaxActions) return null;
        await using var update = Command(tx,"""
            UPDATE chronicle_gate.anonymous_demo_sessions SET used_actions=used_actions+1
            WHERE session_id=@s AND NOT revoked AND expires_at>clock_timestamp() AND used_actions<32
            """);
        update.Parameters.AddWithValue("s",sessionId);
        return await update.ExecuteNonQueryAsync(ct)==1 ? row.Scope : null;
    }

    // Only trusted server code calls this immediately after consuming an action in this transaction.
    // The payload is the registered fixture's public outcome, never a request body.
    public async Task RecordRunAsync(NpgsqlTransaction tx,DemoSessionScope scope,Guid runId,string payload,CancellationToken ct = default)
    {
        await using var insert = Command(tx,"""
            INSERT INTO chronicle_gate.anonymous_scenario_runs(session_id,action_number,run_id,payload)
            SELECT session_id,used_actions,@run,@payload FROM chronicle_gate.anonymous_demo_sessions
            WHERE session_id=@s AND workspace_id=@w AND retention_managed
                AND NOT revoked AND expires_at>clock_timestamp() AND used_actions BETWEEN 1 AND 32
            """);
        insert.Parameters.AddWithValue("s",scope.SessionId);
        insert.Parameters.AddWithValue("w",scope.WorkspaceId);
        insert.Parameters.AddWithValue("run",runId);
        insert.Parameters.AddWithValue("payload",payload);
        if (await insert.ExecuteNonQueryAsync(ct)!=1)
            throw new InvalidOperationException("No active reserved scenario action.");
    }

    // Keep proof authorization and read in one transaction; revocation/cleanup cannot race a read.
    // Missing and foreign run IDs are indistinguishable. No action allocation for a read.
    public async Task<(bool Authorized,string? Payload)> ReadRunAsync(Guid sessionId,string? secret,Guid runId,
        CancellationToken ct = default)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await VerifyAsync(tx,sessionId,secret,false,ct);
        if (row is null) return (false,null);
        await using var read = Command(tx,"""
            SELECT r.payload FROM chronicle_gate.anonymous_scenario_runs r
            JOIN chronicle_gate.anonymous_demo_sessions d USING(session_id)
            WHERE r.session_id=@s AND r.run_id=@run AND d.retention_managed
                AND NOT d.revoked AND d.expires_at>clock_timestamp()
            """);
        read.Parameters.AddWithValue("s",sessionId);
        read.Parameters.AddWithValue("run",runId);
        var payload = await read.ExecuteScalarAsync(ct) as string;
        if (row.Scope.ExpiresAt<=await DatabaseNowAsync(tx,ct)) return (false,null);
        await tx.CommitAsync(ct);
        return (true,payload);
    }

    // Proof is required to revoke a current session; quota exhaustion cannot prevent revocation.
    // Expired or already revoked sessions return false without disclosing stored metadata.
    public async Task<bool> RevokeAsync(Guid sessionId,string? secret,CancellationToken ct = default)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await VerifyAsync(tx,sessionId,secret,true,ct);
        if (row is null) return false;
        await using var update = Command(tx,"""
            UPDATE chronicle_gate.anonymous_demo_sessions SET revoked=true
            WHERE session_id=@s AND NOT revoked AND expires_at>clock_timestamp()
            """);
        update.Parameters.AddWithValue("s",sessionId);
        var changed = await update.ExecuteNonQueryAsync(ct)==1;
        await tx.CommitAsync(ct);
        return changed;
    }

    private sealed record VerifiedRow(DemoSessionScope Scope,int UsedActions);
    private static async Task<VerifiedRow?> VerifyAsync(NpgsqlTransaction tx,Guid sessionId,string? secret,
        bool forUpdate,CancellationToken ct)
    {
        if (sessionId==Guid.Empty || secret is not { Length:64 }) return null;
        byte[] bytes;
        try { bytes=Convert.FromHexString(secret); }
        catch (FormatException) { return null; }
        try
        {
            // SQL lock mode chosen by trusted code only. Check clock after acquiring the lock.
            var sql = """
                SELECT workspace_id,expires_at,proof_digest,revoked,used_actions
                FROM chronicle_gate.anonymous_demo_sessions WHERE session_id=@s
                """ + (forUpdate ? " FOR UPDATE" : " FOR SHARE");
            DemoSessionScope scope;
            int used;
            await using (var query=Command(tx,sql))
            {
                query.Parameters.AddWithValue("s",sessionId);
                await using var row=await query.ExecuteReaderAsync(ct);
                if (!await row.ReadAsync(ct) || row.GetBoolean(3) ||
                    !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes),row.GetFieldValue<byte[]>(2))) return null;
                scope = new(sessionId,row.GetGuid(0),row.GetFieldValue<DateTimeOffset>(1));
                used = row.GetInt32(4);
            }
            if (scope.ExpiresAt<=await DatabaseNowAsync(tx,ct)) return null;
            return new(scope,used);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task<DateTimeOffset> DatabaseNowAsync(NpgsqlTransaction tx,CancellationToken ct)
    {
        await using var cmd=Command(tx,"SELECT clock_timestamp()");
        await using var row=await cmd.ExecuteReaderAsync(ct);
        await row.ReadAsync(ct);
        return row.GetFieldValue<DateTimeOffset>(0);
    }

    private static NpgsqlCommand Command(NpgsqlTransaction tx,string sql)
    {
        ArgumentNullException.ThrowIfNull(tx);
        var conn=tx.Connection ?? throw new InvalidOperationException("Active transaction required.");
        return new(sql,conn,tx);
    }
}
