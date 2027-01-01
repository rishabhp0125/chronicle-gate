namespace ChronicleGate.Outbox;

// Trusted server-side contract for the registered worker, never bound to HTTP input.
public interface IOutboxPassWorker
{
    Guid WorkspaceId { get; }
    OutboxWorkerMode Mode { get; }
    Task<OutboxPassResult> RunPassAsync(int limit, CancellationToken cancellationToken = default);
}

public enum OutboxScheduleStop { Completed, FailureLimit, Busy }

public sealed record OutboxScheduleResult(int Rounds, int Passes, int FailedPasses, OutboxScheduleStop Stop);

/// <summary>
/// Finite local operator run, using a fixed, explicitly authorized registry.
/// No autonomous startup loop, dynamic discovery, transport switching or public endpoint.
/// </summary>
public sealed class OutboxSchedule
{
    public const int MaxWorkspaces = 4;
    public const int MaxRounds = 20;
    public const int ConsecutiveFailureLimit = 3;

    private readonly IOutboxPassWorker[] _workers;
    private readonly TimeProvider _clock;
    private int _running;

    public OutboxSchedule(IReadOnlyList<IOutboxPassWorker> workers, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(workers);
        if (workers.Count is < 1 or > MaxWorkspaces)
            throw new ArgumentException("A bounded workspace registry is required.", nameof(workers));
        _workers = workers.ToArray();
        if (_workers.Length is < 1 or > MaxWorkspaces ||
            _workers.Any(w => w is null || w.WorkspaceId == Guid.Empty || !Enum.IsDefined(w.Mode)) ||
            _workers.Select(w => w.WorkspaceId).Distinct().Count() != _workers.Length)
            throw new ArgumentException("Registry must contain distinct authorized workspaces and valid modes.", nameof(workers));
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<OutboxScheduleResult> RunAsync(int rounds, int limit, CancellationToken ct = default)
    {
        if (rounds is < 1 or > MaxRounds) throw new ArgumentOutOfRangeException(nameof(rounds));
        if (limit is < 1 or > OutboxWorker.MaxIterations) throw new ArgumentOutOfRangeException(nameof(limit));
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _running, 1) != 0)
            return new(0, 0, 0, OutboxScheduleStop.Busy);

        int completed = 0, passes = 0, failures = 0;
        var streak = new int[_workers.Length];
        try
        {
            for (int round = 0; round < rounds; round++)
            {
                for (int i = 0; i < _workers.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var result = await _workers[i].RunPassAsync(limit, ct);
                    ct.ThrowIfCancellationRequested();
                    passes++;
                    if (result.Stop is OutboxPassStop.Empty or OutboxPassStop.Limit)
                        streak[i] = 0;
                    else
                    {
                        failures++;
                        if (++streak[i] >= ConsecutiveFailureLimit)
                            return new(completed, passes, failures, OutboxScheduleStop.FailureLimit);
                    }
                }
                completed++;
                if (completed < rounds)
                    await Task.Delay(TimeSpan.FromSeconds(1 << streak.Max()), _clock, ct);
            }
            return new(completed, passes, failures, OutboxScheduleStop.Completed);
        }
        finally { Volatile.Write(ref _running, 0); }
    }
}
