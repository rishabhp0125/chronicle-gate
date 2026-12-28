using ChronicleGate.Demo.Commerce;
using Npgsql;
using NpgsqlTypes;

namespace ChronicleGate.Replay;

/// <summary>Internal scoped persistence of synthetic replay metadata only. The caller supplies a trusted
/// authorized workspace and must enforce session/action permissions. No real actions are invoked.</summary>
public sealed class OrderBranchRepository(Guid authorizedWorkspaceId, NpgsqlDataSource source)
{
    public const int MaxBranchesPerWorkspace = 128;
    private readonly Guid workspace = authorizedWorkspaceId != Guid.Empty
        ? authorizedWorkspaceId : throw new ArgumentException("Authorized workspace required.");
    private readonly NpgsqlDataSource database = source ?? throw new ArgumentNullException(nameof(source));
    private const string Select = """
        SELECT branch_id,parent_branch_id,order_id,anchor_attempt,anchor_event_id,attempt,reducer_version,
            simulated_payment,assumed_stock,remaining_stock,simulated_state,consumed_units,
            observed_state,observed_consumed FROM chronicle_gate.replay_order_branches
        WHERE workspace_id=@w AND branch_id=@id
        """;

    public async Task<CounterfactualOrderBranch?> ForkObservedAsync(Guid branchId, Guid orderId, int observedAttempt,
        FakePaymentMode fakePayment, int assumedAvailableStock, CancellationToken ct = default)
    {
        var history = await new OrderHistoryRepository(workspace,database).ReadAsync(orderId,ct);
        if (history is null) return null;
        return await PersistAsync(CounterfactualOrderSimulator.ForkObserved(history,branchId,
            observedAttempt,fakePayment,assumedAvailableStock),ct);
    }

    public async Task<CounterfactualOrderBranch?> ForkChildAsync(Guid branchId, Guid parentBranchId,
        FakePaymentMode fakePayment, CancellationToken ct = default)
    {
        var parent = await ReadAsync(parentBranchId,ct);
        if (parent is null) return null;
        var history = await new OrderHistoryRepository(workspace,database).ReadAsync(parent.OrderId,ct)
            ?? throw new InvalidOperationException("Registered parent has no observed history.");
        return await PersistAsync(CounterfactualOrderSimulator.ForkChild(history,branchId,parent,fakePayment),ct);
    }

    public async Task<CounterfactualOrderBranch?> ReadAsync(Guid branchId, CancellationToken ct = default)
    {
        if (branchId == Guid.Empty) throw new ArgumentException("Branch required.",nameof(branchId));
        await using var connection = await database.OpenConnectionAsync(ct);
        return await ReadOnAsync(connection,null,branchId,ct);
    }

    private async Task<CounterfactualOrderBranch?> ReadOnAsync(NpgsqlConnection connection,NpgsqlTransaction? tx,
        Guid id,CancellationToken ct)
    {
        await using var q = new NpgsqlCommand(Select,connection,tx);
        q.Parameters.AddWithValue("w",workspace);
        q.Parameters.AddWithValue("id",id);
        await using var row = await q.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct)
            ? new(workspace,row.GetGuid(0),row.IsDBNull(1)?null:row.GetGuid(1),row.GetGuid(2),row.GetInt32(3),
                row.GetGuid(4),row.GetInt32(5),row.GetInt32(6),Enum.Parse<FakePaymentMode>(row.GetString(7)),
                row.GetInt32(8),row.GetInt32(9),Enum.Parse<SyntheticOrderState>(row.GetString(10)),
                row.GetInt32(11),row.IsDBNull(12)?null:Enum.Parse<SyntheticOrderState>(row.GetString(12)),
                row.IsDBNull(13)?null:row.GetInt32(13))
            : null;
    }

    private async Task<CounterfactualOrderBranch> PersistAsync(CounterfactualOrderBranch branch,CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        NpgsqlCommand Query(string sql)
        {
            var q = new NpgsqlCommand(sql,connection,tx);
            q.Parameters.AddWithValue("w",workspace);
            return q;
        }
        // Serialize branch-cap checks for the same tenant; no global application lock.
        await using (var locked = Query("SELECT workspace_id FROM chronicle_gate.workspaces WHERE workspace_id=@w FOR UPDATE"))
            if (await locked.ExecuteScalarAsync(ct) is not Guid)
                throw new InvalidOperationException("Workspace unavailable.");
        var existing = await ReadOnAsync(connection,tx,branch.BranchId,ct);
        if (existing is not null)
        {
            if (existing != branch) throw new InvalidOperationException("Branch ID conflicts with immutable metadata.");
            await tx.CommitAsync(ct);
            return existing;
        }
        await using (var count = Query("SELECT count(*) FROM chronicle_gate.replay_order_branches WHERE workspace_id=@w"))
            if ((long)(await count.ExecuteScalarAsync(ct))! >= MaxBranchesPerWorkspace)
                throw new InvalidOperationException("Workspace replay branch cap reached.");

        await using var insert = Query("""
            INSERT INTO chronicle_gate.replay_order_branches
            (workspace_id,branch_id,parent_branch_id,order_id,anchor_attempt,anchor_event_id,attempt,reducer_version,
             simulated_payment,assumed_stock,remaining_stock,simulated_state,consumed_units,observed_state,observed_consumed)
            VALUES (@w,@id,@parent,@order,@anchor,@event,@attempt,@version,@payment,@before,@after,@state,@units,@obs,@obs_units)
            """);
        insert.Parameters.AddWithValue("id",branch.BranchId);
        insert.Parameters.AddWithValue("parent",NpgsqlDbType.Uuid,(object?)branch.ParentBranchId??DBNull.Value);
        insert.Parameters.AddWithValue("order",branch.OrderId);
        insert.Parameters.AddWithValue("anchor",branch.AnchorAttempt);
        insert.Parameters.AddWithValue("event",branch.ObservedAnchorEventId);
        insert.Parameters.AddWithValue("attempt",branch.Attempt);
        insert.Parameters.AddWithValue("version",branch.ReducerVersion);
        insert.Parameters.AddWithValue("payment",branch.SimulatedPayment.ToString());
        insert.Parameters.AddWithValue("before",branch.AssumedStockBefore);
        insert.Parameters.AddWithValue("after",branch.SimulatedStockAfter);
        insert.Parameters.AddWithValue("state",branch.SimulatedState.ToString());
        insert.Parameters.AddWithValue("units",branch.SimulatedConsumedUnits);
        insert.Parameters.AddWithValue("obs",NpgsqlDbType.Varchar,(object?)branch.ObservedStateAtSameAttempt?.ToString()??DBNull.Value);
        insert.Parameters.AddWithValue("obs_units",NpgsqlDbType.Integer,(object?)branch.ObservedConsumedUnitsAtSameAttempt??DBNull.Value);
        await insert.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return branch;
    }
}
