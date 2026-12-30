using ChronicleGate.EventProcessor;
using ChronicleGate.Lineage;
using ChronicleGate.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ChronicleGate.Lineage.Tests;

public sealed class LineageGraphTests(LineageGraphTests.PostgresFixture database)
    : IClassFixture<LineageGraphTests.PostgresFixture>
{
    [Fact]
    public async Task MetadataGraphIsTenantScopedEvidenceBoundedAndInsertOnly()
    {
        var cs=database.ConnectionString;
        await using var migration=new LineageMigrationContext(LineageMigrationContext.CreateOptions(cs));

        var a=Guid.NewGuid(); var b=Guid.NewGuid();
        await using var conn=new NpgsqlConnection(cs); await conn.OpenAsync();
        await SeedWorkspaceAsync(conn,a);
        await SeedWorkspaceAsync(conn,b);
        var graph=new LineageGraph(a); var other=new LineageGraph(b);
        var dataset=new LineageNode(Guid.NewGuid(),LineageNodeKind.Dataset);
        var field=new LineageNode(Guid.NewGuid(),LineageNodeKind.Field);
        var transform=new LineageNode(Guid.NewGuid(),LineageNodeKind.Transformation);
        var foreign=new LineageNode(Guid.NewGuid(),LineageNodeKind.Destination);
        var evidence=new AuditEvent(Guid.NewGuid(),AuditKind.StateChange,AuditOutcome.Recorded,null,
            field.NodeId,null,Guid.NewGuid(),null,null,null,DateTimeOffset.UtcNow);
        var otherEvidence=evidence with { EventId=Guid.NewGuid() };
        var observed=new LineageEdge(Guid.NewGuid(),dataset.NodeId,field.NodeId,LineageRelation.Contains,
            LineageConfidence.Observed,evidence.EventId);
        var inferred=new LineageEdge(Guid.NewGuid(),field.NodeId,transform.NodeId,LineageRelation.Reads,
            LineageConfidence.Inferred,null);

        await using (var tx=await conn.BeginTransactionAsync())
        {
            Assert.True(await graph.RegisterAsync(tx,dataset));
            Assert.True(await graph.RegisterAsync(tx,field));
            Assert.True(await graph.RegisterAsync(tx,transform));
            Assert.True(await other.RegisterAsync(tx,dataset));
            Assert.True(await other.RegisterAsync(tx,foreign));
            Assert.True(await new AuditJournal(a).AppendAsync(tx,evidence));
            Assert.True(await new AuditJournal(b).AppendAsync(tx,otherEvidence));
            Assert.True(await graph.AppendAsync(tx,observed));
            Assert.True(await graph.AppendAsync(tx,inferred));
            Assert.True(await other.AppendAsync(tx,observed with
                { TargetId=foreign.NodeId,EvidenceEventId=otherEvidence.EventId }));
            await tx.CommitAsync();
        }
        await using (var tx=await conn.BeginTransactionAsync())
        {
            Assert.False(await graph.RegisterAsync(tx,dataset));
            Assert.False(await graph.AppendAsync(tx,observed));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>graph.RegisterAsync(tx,dataset with { Kind=LineageNodeKind.Source }));
            await Assert.ThrowsAsync<InvalidOperationException>(()=>graph.AppendAsync(tx,observed with { Relation=LineageRelation.Reads }));
            await Assert.ThrowsAsync<ArgumentException>(()=>graph.AppendAsync(tx,observed with { EvidenceEventId=null }));
            await Assert.ThrowsAsync<ArgumentException>(()=>graph.AppendAsync(tx,inferred with { EvidenceEventId=evidence.EventId }));
            await Assert.ThrowsAsync<ArgumentException>(()=>graph.AppendAsync(tx,inferred with { TargetId=field.NodeId }));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>graph.ReadNeighborhoodAsync(tx,field.NodeId,129));

            var result=Assert.IsType<LineageNeighborhood>(await graph.ReadNeighborhoodAsync(tx,field.NodeId));
            Assert.Equal(field,result.Root);
            Assert.False(result.Truncated);
            Assert.Equal(2,result.Neighbors.Count);
            Assert.Contains(result.Neighbors,n=>n.Edge==observed && n.Source==dataset && n.Target==field);
            Assert.Contains(result.Neighbors,n=>n.Edge==inferred && n.Source==field && n.Target==transform);
            var bounded=Assert.IsType<LineageNeighborhood>(await graph.ReadNeighborhoodAsync(tx,field.NodeId,1));
            Assert.True(bounded.Truncated);
            Assert.Equal(result.Neighbors[0],Assert.Single(bounded.Neighbors));
            Assert.Null(await graph.ReadNeighborhoodAsync(tx,foreign.NodeId));
            Assert.Null(await graph.ReadNeighborhoodAsync(tx,Guid.NewGuid()));
            Assert.Null(await other.ReadNeighborhoodAsync(tx,field.NodeId));
            var isolated=Assert.IsType<LineageNeighborhood>(await other.ReadNeighborhoodAsync(tx,dataset.NodeId));
            Assert.Equal(foreign,Assert.Single(isolated.Neighbors).Target);
            await tx.CommitAsync();
        }
        await FailsFk(observed with { EdgeId=Guid.NewGuid(),TargetId=foreign.NodeId });
        await FailsFk(observed with { EdgeId=Guid.NewGuid(),EvidenceEventId=otherEvidence.EventId });
        await FailsFk(observed with { EdgeId=Guid.NewGuid(),EvidenceEventId=Guid.NewGuid() });

        await using (var tx=await conn.BeginTransactionAsync())
        {
            Assert.True(await graph.RegisterAsync(tx,new(Guid.NewGuid(),LineageNodeKind.Source)));
            var temporary=inferred with { EdgeId=Guid.NewGuid() };
            Assert.True(await graph.AppendAsync(tx,temporary));
            await tx.RollbackAsync();
        }
        await using (var tx=await conn.BeginTransactionAsync())
        {
            var after=Assert.IsType<LineageNeighborhood>(await graph.ReadNeighborhoodAsync(tx,field.NodeId));
            Assert.Equal(2,after.Neighbors.Count);
            await tx.CommitAsync();
        }
        // DB-level protections also hold when bypassing the repository.
        await using (var sql=new NpgsqlCommand("UPDATE chronicle_gate.lineage_edges SET relation=5 WHERE workspace_id=@a",conn))
        {
            sql.Parameters.AddWithValue("a",a);
            await Assert.ThrowsAsync<PostgresException>(()=>sql.ExecuteNonQueryAsync());
        }
        await using (var sql=new NpgsqlCommand("UPDATE chronicle_gate.lineage_nodes SET kind=5 WHERE workspace_id=@a",conn))
        {
            sql.Parameters.AddWithValue("a",a);
            await Assert.ThrowsAsync<PostgresException>(()=>sql.ExecuteNonQueryAsync());
        }
        await migration.GetService<IMigrator>().MigrateAsync("0");
        await migration.Database.MigrateAsync();
        await using (var tx=await conn.BeginTransactionAsync())
        {
            Assert.Null(await graph.ReadNeighborhoodAsync(tx,dataset.NodeId));
            await tx.CommitAsync();
        }

        async Task FailsFk(LineageEdge invalid)
        {
            await using var tx=await conn.BeginTransactionAsync();
            var ex=await Assert.ThrowsAsync<PostgresException>(()=>graph.AppendAsync(tx,invalid));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation,ex.SqlState);
            await tx.RollbackAsync();
        }
    }

    [Fact]
    public async Task DirectionalTraversalPreservesBreadthFirstOrderEvidenceAndTenantScope()
    {
        await using var conn = new NpgsqlConnection(database.ConnectionString);
        await conn.OpenAsync();
        var workspace = Guid.NewGuid();
        var otherWorkspace = Guid.NewGuid();
        await SeedWorkspaceAsync(conn, workspace);
        await SeedWorkspaceAsync(conn, otherWorkspace);

        var graph = new LineageGraph(workspace);
        var other = new LineageGraph(otherWorkspace);
        var root = new LineageNode(Guid.NewGuid(), LineageNodeKind.Dataset);
        var left = new LineageNode(Guid.NewGuid(), LineageNodeKind.Field);
        var right = new LineageNode(Guid.NewGuid(), LineageNodeKind.LogicalRecord);
        var join = new LineageNode(Guid.NewGuid(), LineageNodeKind.Transformation);
        var terminal = new LineageNode(Guid.NewGuid(), LineageNodeKind.Destination);
        var fourth = new LineageNode(Guid.NewGuid(), LineageNodeKind.DerivedOutput);
        var fifth = new LineageNode(Guid.NewGuid(), LineageNodeKind.DerivedOutput);
        var otherRoot = root with { Kind = LineageNodeKind.Source };
        var foreign = new LineageNode(Guid.NewGuid(), LineageNodeKind.Source);
        var evidence = new AuditEvent(Guid.NewGuid(), AuditKind.StateChange, AuditOutcome.Recorded,
            null, left.NodeId, null, Guid.NewGuid(), null, null, null, DateTimeOffset.UtcNow);

        var rootToLeft = InferredEdge(20, root, left) with
        {
            Relation = LineageRelation.Contains,
            Confidence = LineageConfidence.Observed,
            EvidenceEventId = evidence.EventId
        };
        var rootToRight = InferredEdge(30, root, right);
        var leftToJoin = InferredEdge(40, left, join);
        var rightToJoin = InferredEdge(10, right, join);
        var cycle = InferredEdge(50, join, root);
        var joinToTerminal = InferredEdge(60, join, terminal);
        var terminalToFourth = InferredEdge(70, terminal, fourth);
        var fourthToFifth = InferredEdge(80, fourth, fifth);
        var foreignEdge = InferredEdge(5, otherRoot, foreign);

        await using var tx = await conn.BeginTransactionAsync();
        foreach (var node in new[] { root, left, right, join, terminal, fourth, fifth })
            Assert.True(await graph.RegisterAsync(tx, node));
        Assert.True(await other.RegisterAsync(tx, otherRoot));
        Assert.True(await other.RegisterAsync(tx, foreign));
        Assert.True(await new AuditJournal(workspace).AppendAsync(tx, evidence));
        // Insert high IDs first for each pair of outgoing branches.
        foreach (var edge in new[] { fourthToFifth, terminalToFourth, joinToTerminal, cycle,
                     leftToJoin, rightToJoin, rootToRight, rootToLeft })
            Assert.True(await graph.AppendAsync(tx, edge));
        Assert.True(await other.AppendAsync(tx, foreignEdge));

        var oneHop = Assert.IsType<LineageNeighborhood>(
            await graph.ReadDirectionalAsync(tx, root.NodeId, LineageDirection.Downstream, depth: 1, limit: 2));
        Assert.Equal(root, oneHop.Root);
        Assert.False(oneHop.Truncated);
        Assert.Equal(new[]
        {
            new LineageNeighbor(rootToLeft, root, left),
            new LineageNeighbor(rootToRight, root, right)
        }, oneHop.Neighbors.ToArray());

        var bounded = Assert.IsType<LineageNeighborhood>(
            await graph.ReadDirectionalAsync(tx, root.NodeId, LineageDirection.Downstream, depth: 2, limit: 2));
        Assert.True(bounded.Truncated);
        Assert.Equal(oneHop.Neighbors.ToArray(), bounded.Neighbors.ToArray());

        var downstream = Assert.IsType<LineageNeighborhood>(
            await graph.ReadDirectionalAsync(tx, root.NodeId, LineageDirection.Downstream, depth: 4, limit: 7));
        Assert.False(downstream.Truncated);
        Assert.Equal(new[]
        {
            new LineageNeighbor(rootToLeft, root, left),
            new LineageNeighbor(rootToRight, root, right),
            new LineageNeighbor(leftToJoin, left, join),
            new LineageNeighbor(rightToJoin, right, join),
            new LineageNeighbor(cycle, join, root),
            new LineageNeighbor(joinToTerminal, join, terminal),
            new LineageNeighbor(terminalToFourth, terminal, fourth)
        }, downstream.Neighbors.ToArray());

        var upstream = Assert.IsType<LineageNeighborhood>(
            await graph.ReadDirectionalAsync(tx, terminal.NodeId, LineageDirection.Upstream, depth: 4));
        Assert.Equal(terminal, upstream.Root);
        Assert.False(upstream.Truncated);
        Assert.Equal(new[]
        {
            joinToTerminal, rightToJoin, leftToJoin, rootToRight, rootToLeft, cycle
        }, upstream.Neighbors.Select(neighbor => neighbor.Edge).ToArray());

        var foreignView = Assert.IsType<LineageNeighborhood>(
            await other.ReadDirectionalAsync(tx, otherRoot.NodeId, LineageDirection.Downstream, depth: 4));
        Assert.Equal(otherRoot, foreignView.Root);
        Assert.False(foreignView.Truncated);
        Assert.Equal(new LineageNeighbor(foreignEdge, otherRoot, foreign), Assert.Single(foreignView.Neighbors));
        Assert.Null(await graph.ReadDirectionalAsync(tx, foreign.NodeId, LineageDirection.Upstream, depth: 4));
        Assert.Null(await graph.ReadDirectionalAsync(tx, Guid.NewGuid(), LineageDirection.Downstream, depth: 4));

        var empty = Assert.IsType<LineageNeighborhood>(
            await graph.ReadDirectionalAsync(tx, fifth.NodeId, LineageDirection.Downstream, depth: 4));
        Assert.Equal(fifth, empty.Root);
        Assert.Empty(empty.Neighbors);
        Assert.False(empty.Truncated);
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task DirectionalTraversalEnforcesDepthAndEdgeLimits()
    {
        await using var conn = new NpgsqlConnection(database.ConnectionString);
        await conn.OpenAsync();
        var workspace = Guid.NewGuid();
        await SeedWorkspaceAsync(conn, workspace);
        var graph = new LineageGraph(workspace);
        var root = new LineageNode(Guid.NewGuid(), LineageNodeKind.Dataset);
        var target = new LineageNode(Guid.NewGuid(), LineageNodeKind.Field);

        await using var tx = await conn.BeginTransactionAsync();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            graph.ReadDirectionalAsync(tx, root.NodeId, LineageDirection.Downstream, depth: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            graph.ReadDirectionalAsync(tx, root.NodeId, LineageDirection.Upstream, depth: 5));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            graph.ReadDirectionalAsync(tx, root.NodeId, LineageDirection.Downstream, depth: 1, limit: 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            graph.ReadDirectionalAsync(tx, root.NodeId, LineageDirection.Downstream, depth: 1, limit: 129));

        Assert.True(await graph.RegisterAsync(tx, root));
        Assert.True(await graph.RegisterAsync(tx, target));
        // Parallel edges between the same nodes still count individually toward the edge limit.
        var edges = Enumerable.Range(1, 129).Select(id => InferredEdge(id, root, target)).ToArray();
        foreach (var edge in edges.Skip(1).Reverse())
            Assert.True(await graph.AppendAsync(tx, edge));

        var exact = Assert.IsType<LineageNeighborhood>(
            await graph.ReadDirectionalAsync(tx, root.NodeId, LineageDirection.Downstream, depth: 1));
        Assert.False(exact.Truncated);
        Assert.Equal(edges[1..], exact.Neighbors.Select(neighbor => neighbor.Edge).ToArray());

        Assert.True(await graph.AppendAsync(tx, edges[0]));
        var capped = Assert.IsType<LineageNeighborhood>(
            await graph.ReadDirectionalAsync(tx, root.NodeId, LineageDirection.Downstream, depth: 1));
        Assert.True(capped.Truncated);
        Assert.Equal(edges[..128], capped.Neighbors.Select(neighbor => neighbor.Edge).ToArray());
        await tx.RollbackAsync();
    }

    private static LineageEdge InferredEdge(int id, LineageNode source, LineageNode target) =>
        new(new Guid(id, 0, 0, new byte[8]), source.NodeId, target.NodeId,
            LineageRelation.Derives, LineageConfidence.Inferred, null);

    private static async Task SeedWorkspaceAsync(NpgsqlConnection conn, Guid id)
    {
        await using var seed = new NpgsqlCommand("INSERT INTO chronicle_gate.workspaces VALUES (@id,@name)", conn);
        seed.Parameters.AddWithValue("id", id);
        seed.Parameters.AddWithValue("name", id.ToString());
        await seed.ExecuteNonQueryAsync();
    }

    public sealed class PostgresFixture : IAsyncLifetime
    {
        private readonly PostgreSqlContainer container = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();

        public string ConnectionString => container.GetConnectionString();

        public async Task InitializeAsync()
        {
            await container.StartAsync();
            await using var tenant = new TenantMigrationContext(
                new DbContextOptionsBuilder<TenantMigrationContext>().UseNpgsql(ConnectionString).Options);
            await tenant.Database.MigrateAsync();
            await using var audit = new AuditMigrationContext(AuditMigrationContext.CreateOptions(ConnectionString));
            await audit.Database.MigrateAsync();
            await using var lineage = new LineageMigrationContext(LineageMigrationContext.CreateOptions(ConnectionString));
            await lineage.Database.MigrateAsync();
        }

        public async Task DisposeAsync() => await container.DisposeAsync();
    }
}
