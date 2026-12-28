using Npgsql;

namespace ChronicleGate.Outbox;

/// <summary>
/// Trusted, database-only projection of delivered reference metadata. Stores at most
/// one aggregate per fixed event kind and workspace, never an arbitrary payload.
/// Reads require an independently authorized workspace; this is not a public API.
/// </summary>
public sealed class OutboxEventCountProjection
{
    public const string ConsumerKey = "event-count-v1";
    private readonly Guid _workspaceId;

    public OutboxEventCountProjection(Guid authorizedWorkspaceId)
    {
        if (authorizedWorkspaceId == Guid.Empty)
            throw new ArgumentException("Authorized workspace is required.", nameof(authorizedWorkspaceId));
        _workspaceId = authorizedWorkspaceId;
    }

    // Internal: worker invokes only after inserting the durable receipt in the same transaction.
    internal async Task ApplyAsync(NpgsqlTransaction transaction, Guid workspaceId, OutboxEvent evt,
        CancellationToken cancellationToken)
    {
        if (workspaceId != _workspaceId || !Enum.IsDefined(evt.Kind))
            throw new InvalidOperationException("Invalid projection scope or event kind.");
        var connection = transaction.Connection ??
            throw new InvalidOperationException("An active caller transaction is required.");
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO chronicle_gate.outbox_event_counts AS counts(workspace_id,event_kind,event_count)
            VALUES (@workspace,@kind,1)
            ON CONFLICT (workspace_id,event_kind) DO UPDATE
            SET event_count=counts.event_count+1
            """, connection, transaction);
        cmd.Parameters.AddWithValue("workspace", _workspaceId);
        cmd.Parameters.AddWithValue("kind", evt.Kind.ToString());
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<OutboxEventKind, long>> ReadAsync(NpgsqlTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        var connection = transaction.Connection ??
            throw new InvalidOperationException("An active caller transaction is required.");
        await using var cmd = new NpgsqlCommand("""
            SELECT event_kind,event_count FROM chronicle_gate.outbox_event_counts
            WHERE workspace_id=@workspace ORDER BY event_kind
            """, connection, transaction);
        cmd.Parameters.AddWithValue("workspace", _workspaceId);
        var result = new Dictionary<OutboxEventKind, long>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(Enum.Parse<OutboxEventKind>(reader.GetString(0)), reader.GetInt64(1));
        return result;
    }
}
