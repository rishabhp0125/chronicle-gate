using ChronicleGate.DeveloperSdk;
using System.Text.Json.Serialization;
using Npgsql;
using NpgsqlTypes;

namespace ChronicleGate.Outbox;

public enum OutboxEventKind { StateChanged, AccessDecisionRecorded, ScenarioCompleted }

// Only opaque references and a fixed kind: no arbitrary payload, headers, or secrets.
public sealed record OutboxEvent(Guid EventId, OutboxEventKind Kind, Guid ResourceId,
    Guid CorrelationId, Guid? CausationId, DateTimeOffset OccurredAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TraceParent = null)
{
    internal bool HasValidTraceContext() => TraceParent is null ||
        TraceEnvelope.TryContinue(TraceParent, CorrelationId.ToString("D"), CausationId?.ToString("D"), out _);

    /// <summary>Continues an authenticated producer span with this delivered event as the cause.
    /// Call only after workspace and exact persisted metadata verification (e.g. inside a pump callback).
    /// Legacy events have no trace; never synthesize one or treat these references as authority.</summary>
    public bool TryContinueTrace(out TraceEnvelope? child)
    {
        child = null;
        return EventId != Guid.Empty && HasValidTraceContext() &&
            TraceEnvelope.TryContinue(TraceParent, CorrelationId.ToString("D"), EventId.ToString("D"), out child);
    }
}

/// <summary>
/// Scoped outbox persistence only. The caller MUST provide a trusted authorized
/// workspace and a transaction shared with its state change. Owns neither connection nor transaction.
/// This is not a publisher, authorization service, or a tamper-evident event store.
/// </summary>
public sealed class TransactionalOutbox
{
    private readonly Guid workspaceId;
    public const int MaxBatchSize = 100;

    public TransactionalOutbox(Guid authorizedWorkspaceId)
    {
        if (authorizedWorkspaceId == Guid.Empty)
            throw new ArgumentException("Authorized workspace is required.", nameof(authorizedWorkspaceId));
        workspaceId = authorizedWorkspaceId;
    }

    // Returns true on append, false for an exact retry; conflicting event content is rejected.
    public async Task<bool> AppendAsync(NpgsqlTransaction transaction, OutboxEvent value,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(value);
        if (value.EventId == Guid.Empty || value.ResourceId == Guid.Empty ||
            value.CorrelationId == Guid.Empty || value.CausationId == Guid.Empty ||
            !Enum.IsDefined(value.Kind) || !value.HasValidTraceContext())
            throw new ArgumentException("Invalid typed outbox metadata.", nameof(value));

        // PostgreSQL timestamps store microseconds: canonicalize before comparing retries.
        var ticks = value.OccurredAt.UtcDateTime.Ticks;
        var normalized = value with { OccurredAt = new DateTimeOffset(ticks - ticks % 10, TimeSpan.Zero) };

        var connection = transaction.Connection ??
            throw new InvalidOperationException("An active caller transaction is required.");
        await using var command = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.outbox
                (workspace_id,event_id,event_kind,resource_id,correlation_id,causation_id,occurred_at,trace_parent)
            VALUES (@workspace,@event,@kind,@resource,@correlation,@causation,@occurred,@trace)
            ON CONFLICT (workspace_id,event_id) DO NOTHING
            """, connection, transaction);
        command.Parameters.AddWithValue("workspace", workspaceId);
        command.Parameters.AddWithValue("event", normalized.EventId);
        command.Parameters.AddWithValue("kind", normalized.Kind.ToString());
        command.Parameters.AddWithValue("resource", normalized.ResourceId);
        command.Parameters.AddWithValue("correlation", normalized.CorrelationId);
        command.Parameters.AddWithValue("causation", NpgsqlDbType.Uuid,
            (object?)normalized.CausationId ?? DBNull.Value);
        command.Parameters.AddWithValue("occurred", normalized.OccurredAt);
        command.Parameters.AddWithValue("trace", NpgsqlDbType.Varchar, (object?)normalized.TraceParent ?? DBNull.Value);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 1)
            return true;

        await using var existing = new NpgsqlCommand("""
            SELECT event_id,event_kind,resource_id,correlation_id,causation_id,occurred_at,trace_parent
            FROM chronicle_gate.outbox WHERE workspace_id=@workspace AND event_id=@event
            """, connection, transaction);
        existing.Parameters.AddWithValue("workspace", workspaceId);
        existing.Parameters.AddWithValue("event", normalized.EventId);
        await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || Read(reader) != normalized)
            throw new InvalidOperationException("Outbox event ID conflicts with prior metadata.");
        return false;
    }

    // Bounded read of this workspace only; no claiming/acknowledgement yet.
    public async Task<IReadOnlyList<OutboxEvent>> ReadBatchAsync(NpgsqlTransaction transaction, int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (limit is < 1 or > MaxBatchSize)
            throw new ArgumentOutOfRangeException(nameof(limit));
        var connection = transaction.Connection ??
            throw new InvalidOperationException("An active caller transaction is required.");
        await using var command = new NpgsqlCommand("""
            SELECT event_id,event_kind,resource_id,correlation_id,causation_id,occurred_at,trace_parent
            FROM chronicle_gate.outbox WHERE workspace_id=@workspace
            ORDER BY occurred_at,event_id LIMIT @limit
            """, connection, transaction);
        command.Parameters.AddWithValue("workspace", workspaceId);
        command.Parameters.AddWithValue("limit", limit);
        var results = new List<OutboxEvent>(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(Read(reader));
        return results;
    }

    private static OutboxEvent Read(NpgsqlDataReader row) =>
        new(row.GetGuid(0), Enum.Parse<OutboxEventKind>(row.GetString(1)), row.GetGuid(2), row.GetGuid(3),
            row.IsDBNull(4) ? null : row.GetGuid(4), row.GetFieldValue<DateTimeOffset>(5), row.IsDBNull(6) ? null : row.GetString(6));
}
