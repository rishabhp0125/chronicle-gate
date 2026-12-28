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
                    (slot,session_id,workspace_id,proof_digest,issued_at,expires_at)
                SELECT candidate::smallint,@s,@w,@digest,@issued,@expires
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
