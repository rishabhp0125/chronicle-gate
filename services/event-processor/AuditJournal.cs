using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;

namespace ChronicleGate.EventProcessor;

public enum AuditKind { AccessDecision = 1, StateChange = 2, ScenarioOutcome = 3 }
public enum AuditOutcome { Allowed = 1, Denied = 2, Recorded = 3 }
public enum AuditIntegrity { Verified, Invalid, LimitExceeded }
public sealed record AuditVerification(AuditIntegrity Integrity, long CheckedRecords);

// Only opaque IDs, fixed enums, W3C trace/span IDs and timestamp; no arbitrary payloads,
// free-form errors/reasons, request bodies, values, user names, tokens or headers.
public sealed record AuditEvent(Guid EventId, AuditKind Kind, AuditOutcome Outcome, Guid? ActorId,
    Guid ResourceId, Guid? PolicyVersionId, Guid CorrelationId, Guid? CausationId,
    string? TraceId, string? SpanId, DateTimeOffset OccurredAt);

/// <summary>Trusted server-only scoped audit journal. Caller must obtain authorized workspace
/// and metadata from server context, not directly from requests. Caller owns transaction/connection.
/// Append can share the caller's state change and transactional outbox transaction.</summary>
public sealed class AuditJournal(Guid authorizedWorkspaceId)
{
    private readonly Guid workspaceId = authorizedWorkspaceId != Guid.Empty ? authorizedWorkspaceId :
        throw new ArgumentException("Authorized workspace required.", nameof(authorizedWorkspaceId));
    public const int MaxVerificationRecords = 1000;

    private const string Columns = "event_id,kind,outcome,actor_id,resource_id,policy_version_id,correlation_id,causation_id,trace_id,span_id,occurred_at";
    private static readonly byte[] GenesisHash = new byte[32];

    // True: appended. False: exact canonical retry. Conflicting retry: rejected.
    // A per-workspace head lock serializes sequence assignment and hash links through commit.
    public async Task<bool> AppendAsync(NpgsqlTransaction tx, AuditEvent value, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!IsValid(value)) throw new ArgumentException("Invalid typed audit metadata.", nameof(value));
        var ticks = value.OccurredAt.UtcTicks;
        var normalized = value with { OccurredAt = new DateTimeOffset(ticks - ticks % 10, TimeSpan.Zero) };
        await using (var create = Command(tx,"""
            INSERT INTO chronicle_gate.audit_heads(workspace_id) VALUES (@w) ON CONFLICT DO NOTHING
            """)) await create.ExecuteNonQueryAsync(ct);
        var (headSequence, previous) = await ReadHeadAsync(tx, true, ct) ?? throw new InvalidOperationException("Audit head unavailable.");
        await using (var existing = Command(tx,$"""
            SELECT sequence,{Columns} FROM chronicle_gate.audit_records WHERE workspace_id=@w AND event_id=@event
            """))
        {
            existing.Parameters.AddWithValue("event", normalized.EventId);
            await using var row = await existing.ExecuteReaderAsync(ct);
            if (await row.ReadAsync(ct))
            {
                if (ReadEvent(row) != normalized) throw new InvalidOperationException("Conflicting audit event ID.");
                return false;
            }
        }
        long sequence = checked(headSequence+1);
        byte[] hash = Hash(sequence, previous, normalized);
        await using (var insert = Command(tx,$"""
            INSERT INTO chronicle_gate.audit_records(workspace_id,sequence,{Columns},previous_hash,record_hash)
            VALUES (@w,@seq,@event,@kind,@outcome,@actor,@resource,@policy,@correlation,@causation,@trace,@span,@occurred,@previous,@hash)
            """))
        {
            var p = insert.Parameters;
            p.AddWithValue("seq",sequence); p.AddWithValue("event",normalized.EventId);
            p.AddWithValue("kind",(int)normalized.Kind); p.AddWithValue("outcome",(int)normalized.Outcome);
            p.AddWithValue("actor",NpgsqlDbType.Uuid,(object?)normalized.ActorId ?? DBNull.Value);
            p.AddWithValue("resource",normalized.ResourceId);
            p.AddWithValue("policy",NpgsqlDbType.Uuid,(object?)normalized.PolicyVersionId ?? DBNull.Value);
            p.AddWithValue("correlation",normalized.CorrelationId);
            p.AddWithValue("causation",NpgsqlDbType.Uuid,(object?)normalized.CausationId ?? DBNull.Value);
            p.AddWithValue("trace",NpgsqlDbType.Varchar,(object?)normalized.TraceId ?? DBNull.Value);
            p.AddWithValue("span",NpgsqlDbType.Varchar,(object?)normalized.SpanId ?? DBNull.Value);
            p.AddWithValue("occurred",normalized.OccurredAt);
            p.AddWithValue("previous",previous); p.AddWithValue("hash",hash);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await using var update = Command(tx,"UPDATE chronicle_gate.audit_heads SET last_sequence=@seq,last_hash=@hash WHERE workspace_id=@w");
        update.Parameters.AddWithValue("seq",sequence); update.Parameters.AddWithValue("hash",hash);
        if (await update.ExecuteNonQueryAsync(ct)!=1) throw new InvalidOperationException("Audit head unavailable.");
        return true;
    }

    // Chain verification is bounded; LimitExceeded is deliberately NOT an integrity pass.
    // A shared head lock prevents concurrent append while inspecting that workspace's records.
    public async Task<AuditVerification> VerifyAsync(NpgsqlTransaction tx,int maxRecords=MaxVerificationRecords,CancellationToken ct=default)
    {
        if (maxRecords is < 1 or > MaxVerificationRecords) throw new ArgumentOutOfRangeException(nameof(maxRecords));
        var head = await ReadHeadAsync(tx,false,ct);
        if (head is null)
        {
            // No head means no committed journal (FK prohibits records without a head).
            // Unknown workspace is not accepted as a verified chain.
            await using var workspace = Command(tx,"SELECT 1 FROM chronicle_gate.workspaces WHERE workspace_id=@w");
            return new(await workspace.ExecuteScalarAsync(ct) is null ? AuditIntegrity.Invalid : AuditIntegrity.Verified,0);
        }
        if (head.Value.Sequence>maxRecords) return new(AuditIntegrity.LimitExceeded,0);
        await using var command = Command(tx,$"""
            SELECT sequence,{Columns},previous_hash,record_hash FROM chronicle_gate.audit_records
            WHERE workspace_id=@w ORDER BY sequence LIMIT @limit
            """);
        command.Parameters.AddWithValue("limit",maxRecords+1);
        await using var reader = await command.ExecuteReaderAsync(ct);
        long count=0;
        var expected=GenesisHash;
        while (await reader.ReadAsync(ct))
        {
            if (count>=maxRecords) return new(AuditIntegrity.LimitExceeded,count);
            count++;
            var value=ReadEvent(reader);
            var previous=reader.GetFieldValue<byte[]>(12);
            var stored=reader.GetFieldValue<byte[]>(13);
            if (reader.GetInt64(0)!=count || !IsValid(value) || !previous.AsSpan().SequenceEqual(expected) ||
                !stored.AsSpan().SequenceEqual(Hash(count,previous,value))) return new(AuditIntegrity.Invalid,count);
            expected=stored;
        }
        return new(count==head.Value.Sequence && expected.AsSpan().SequenceEqual(head.Value.Hash)
            ? AuditIntegrity.Verified : AuditIntegrity.Invalid,count);
    }

    private async Task<(long Sequence,byte[] Hash)?> ReadHeadAsync(NpgsqlTransaction tx,bool exclusive,CancellationToken ct)
    {
        await using var command = Command(tx,"SELECT last_sequence,last_hash FROM chronicle_gate.audit_heads WHERE workspace_id=@w " +
            (exclusive ? "FOR UPDATE" : "FOR SHARE"));
        await using var row = await command.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) ? (row.GetInt64(0),row.GetFieldValue<byte[]>(1)) : null;
    }

    private NpgsqlCommand Command(NpgsqlTransaction tx,string sql)
    {
        ArgumentNullException.ThrowIfNull(tx);
        var connection=tx.Connection ?? throw new InvalidOperationException("Active transaction required.");
        var command=new NpgsqlCommand(sql,connection,tx);
        command.Parameters.AddWithValue("w",workspaceId);
        return command;
    }

    private static AuditEvent ReadEvent(NpgsqlDataReader row) => new(row.GetGuid(1),(AuditKind)row.GetInt32(2),
        (AuditOutcome)row.GetInt32(3),NullableGuid(row,4),row.GetGuid(5),NullableGuid(row,6),row.GetGuid(7),
        NullableGuid(row,8),row.IsDBNull(9)?null:row.GetString(9),row.IsDBNull(10)?null:row.GetString(10),row.GetFieldValue<DateTimeOffset>(11));
    private static Guid? NullableGuid(NpgsqlDataReader row,int i) => row.IsDBNull(i)?null:row.GetGuid(i);
    private static bool IsValid(AuditEvent value) => value.EventId!=Guid.Empty && value.ResourceId!=Guid.Empty &&
        value.CorrelationId!=Guid.Empty && value.ActorId!=Guid.Empty && value.PolicyVersionId!=Guid.Empty &&
        value.CausationId!=Guid.Empty && Enum.IsDefined(value.Kind) && Enum.IsDefined(value.Outcome) && value.OccurredAt!=default &&
        ((value.TraceId is null && value.SpanId is null) || (Hex(value.TraceId,32) && Hex(value.SpanId,16)));
    private static bool Hex(string? value,int length) => value is not null && value.Length==length &&
        value.Any(c=>c!='0') && value.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');

    // V1 canonical binary framing: fixed UTF-8 prefix, UUID bytes in .NET Guid order,
    // signed little-endian integers, UTC ticks (microseconds), bool presence + fixed-width nullable fields.
    // Workspace, sequence and previous hash are included to prevent chain splicing.
    private byte[] Hash(long sequence,byte[] previous,AuditEvent value)
    {
        using var buffer=new MemoryStream();
        using (var writer=new BinaryWriter(buffer,Encoding.UTF8,leaveOpen:true))
        {
            writer.Write(Encoding.UTF8.GetBytes("ChronicleGate.audit.v1"));
            writer.Write(workspaceId.ToByteArray()); writer.Write(sequence); writer.Write(previous);
            writer.Write(value.EventId.ToByteArray()); writer.Write((int)value.Kind); writer.Write((int)value.Outcome);
            WriteNullable(writer,value.ActorId); writer.Write(value.ResourceId.ToByteArray());
            WriteNullable(writer,value.PolicyVersionId); writer.Write(value.CorrelationId.ToByteArray()); WriteNullable(writer,value.CausationId);
            writer.Write(value.TraceId is not null);
            if(value.TraceId is not null) { writer.Write(Convert.FromHexString(value.TraceId)); writer.Write(Convert.FromHexString(value.SpanId!)); }
            writer.Write(value.OccurredAt.UtcTicks);
        }
        return SHA256.HashData(buffer.ToArray());
    }
    private static void WriteNullable(BinaryWriter writer,Guid? id)
    {
        writer.Write(id.HasValue); if(id.HasValue) writer.Write(id.Value.ToByteArray());
    }
}
