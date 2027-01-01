using ChronicleGate.Outbox;
using Npgsql;

if (Environment.GetEnvironmentVariable("CG_OUTBOX_LOCAL_ONLY") != "YES")
{
    Console.Error.WriteLine("Local synthetic outbox runner is not enabled.");
    return 2;
}

using var shutdown = new CancellationTokenSource(TimeSpan.FromMinutes(5));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
try
{
    // Operator-supplied environment only. Literal loopback endpoints constrain this
    // utility to a disposable host-local environment (do not tunnel live services).
    var mode = Required("CG_OUTBOX_MODE");
    if (mode is not ("rabbitmq" or "consolidated"))
        throw new ArgumentException();
    var raw = Required("CG_OUTBOX_WORKSPACES").Split(',');
    if (raw.Length is < 1 or > OutboxSchedule.MaxWorkspaces)
        throw new ArgumentException();
    var ids = raw.Select(x => Guid.ParseExact(x, "D")).ToArray();
    if (ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
        throw new ArgumentException();
    int rounds = Bounded("CG_OUTBOX_ROUNDS", OutboxSchedule.MaxRounds);
    int limit = Bounded("CG_OUTBOX_PASS_LIMIT", OutboxWorker.MaxIterations);
    var db = new NpgsqlConnectionStringBuilder(Required("CG_OUTBOX_POSTGRES"));
    if (db.Host is not ("127.0.0.1" or "::1"))
        throw new ArgumentException();
    Uri? broker = null;
    if (mode == "rabbitmq")
    {
        broker = new Uri(Required("CG_OUTBOX_RABBITMQ"));
        if (broker.Host is not ("127.0.0.1" or "[::1]" or "::1") ||
            broker.Scheme is not ("amqp" or "amqps"))
            throw new ArgumentException();
    }
    else if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CG_OUTBOX_RABBITMQ")))
        throw new ArgumentException();

    await using var source = NpgsqlDataSource.Create(db.ConnectionString);
    var workers = ids.Select(id => mode == "rabbitmq"
        ? OutboxWorker.RabbitMq(id, source, broker!)
        : OutboxWorker.Consolidated(id, source)).ToArray();
    var result = await new OutboxSchedule(workers).RunAsync(rounds, limit, shutdown.Token);
    Console.WriteLine($"Outbox schedule: {result.Stop}; rounds={result.Rounds}; passes={result.Passes}; failed={result.FailedPasses}");
    return result.Stop == OutboxScheduleStop.Completed && result.FailedPasses == 0 ? 0 : 1;
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
    Console.Error.WriteLine("Local outbox schedule canceled or deadline reached.");
    return 1;
}
catch (Exception)
{
    // No connection string, broker URI, workspace ID or exception text.
    Console.Error.WriteLine("Local outbox schedule configuration or execution failed.");
    return 2;
}

static string Required(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 and <= 4096 } value
        ? value : throw new ArgumentException();

static int Bounded(string name, int max) =>
    int.TryParse(Required(name), out var value) && value >= 1 && value <= max
        ? value : throw new ArgumentException();
