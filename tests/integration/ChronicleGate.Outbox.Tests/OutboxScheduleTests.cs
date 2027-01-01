using System.Threading.Channels;
using ChronicleGate.Outbox;
using Xunit;

namespace ChronicleGate.Outbox.Tests;

public sealed class OutboxScheduleTests
{
    [Fact]
    public async Task RegistryAndRunBoundsRejectInvalidInputsBeforeAnyPass()
    {
        var worker = new ScriptedWorker(Guid.NewGuid(), OutboxWorkerMode.Consolidated);
        Assert.ThrowsAny<ArgumentException>(() => new OutboxSchedule(null!));
        Assert.ThrowsAny<ArgumentException>(() => new OutboxSchedule(Array.Empty<IOutboxPassWorker>()));
        Assert.ThrowsAny<ArgumentException>(() => new OutboxSchedule(new IOutboxPassWorker[] { null! }));
        Assert.ThrowsAny<ArgumentException>(() => new OutboxSchedule(new IOutboxPassWorker[]
        {
            new ScriptedWorker(Guid.Empty, OutboxWorkerMode.Consolidated)
        }));
        Assert.ThrowsAny<ArgumentException>(() => new OutboxSchedule(new IOutboxPassWorker[]
        {
            worker, new ScriptedWorker(worker.WorkspaceId, OutboxWorkerMode.RabbitMq)
        }));
        Assert.ThrowsAny<ArgumentException>(() => new OutboxSchedule(new IOutboxPassWorker[]
        {
            new ScriptedWorker(Guid.NewGuid(), (OutboxWorkerMode)123)
        }));
        Assert.ThrowsAny<ArgumentException>(() => new OutboxSchedule(
            Enumerable.Range(0, 5).Select(_ => (IOutboxPassWorker)new ScriptedWorker(
                Guid.NewGuid(), OutboxWorkerMode.Consolidated)).ToArray()));

        var schedule = new OutboxSchedule(new[] { worker });
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => schedule.RunAsync(0, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => schedule.RunAsync(21, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => schedule.RunAsync(1, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => schedule.RunAsync(1, 11));
        Assert.Empty(worker.Limits);
    }

    [Fact]
    public async Task RegistryIsCopiedAndFixedOrderRunsSequentiallyWithIdlePacing()
    {
        var clock = new ManualClock();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var calls = new List<Guid>();
        var first = new ScriptedWorker(Guid.NewGuid(), OutboxWorkerMode.RabbitMq,
            OutboxPassStop.Empty, OutboxPassStop.Limit) { OnCall = calls.Add };
        var second = new ScriptedWorker(Guid.NewGuid(), OutboxWorkerMode.Consolidated,
            OutboxPassStop.Limit, OutboxPassStop.Empty) { OnCall = calls.Add };
        var replacement = new ScriptedWorker(Guid.NewGuid(), OutboxWorkerMode.Consolidated);
        var workers = new List<IOutboxPassWorker> { first, second };
        var schedule = new OutboxSchedule(workers, clock);
        workers[0] = replacement;
        workers.Clear();

        var run = schedule.RunAsync(2, 10, deadline.Token);
        await clock.AdvanceAsync(1, deadline.Token);
        Assert.Equal(new OutboxScheduleResult(2, 4, 0, OutboxScheduleStop.Completed),
            await run.WaitAsync(deadline.Token));
        Assert.Equal(new[] { first.WorkspaceId, second.WorkspaceId, first.WorkspaceId, second.WorkspaceId }, calls);
        Assert.Equal(new[] { 10, 10 }, first.Limits);
        Assert.Equal(new[] { 10, 10 }, second.Limits);
        Assert.Empty(replacement.Limits);
        clock.AssertNoPending();
    }

    [Fact]
    public async Task MaximumRegistryAndRoundsRemainBoundedAndPaced()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new ManualClock();
        var workers = Enumerable.Range(0, 4).Select(_ => new ScriptedWorker(
            Guid.NewGuid(), OutboxWorkerMode.Consolidated,
            Enumerable.Repeat(OutboxPassStop.Limit, 20).ToArray())).ToArray();
        var schedule = new OutboxSchedule(workers, clock);

        var run = schedule.RunAsync(20, 10, deadline.Token);
        for (var index = 0; index < 19; index++)
            await clock.AdvanceAsync(1, deadline.Token);
        Assert.Equal(new OutboxScheduleResult(20, 80, 0, OutboxScheduleStop.Completed),
            await run.WaitAsync(deadline.Token));
        Assert.All(workers, worker => Assert.Equal(Enumerable.Repeat(10, 20), worker.Limits));
        clock.AssertNoPending();
    }

    [Fact]
    public async Task FailureBackoffIsPerWorkspaceAndThirdFailureStopsBeforeAnyFurtherPass()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new ManualClock();
        var first = new ScriptedWorker(Guid.NewGuid(), OutboxWorkerMode.RabbitMq,
            OutboxPassStop.Failed, OutboxPassStop.TimedOut, OutboxPassStop.Busy);
        var second = new ScriptedWorker(Guid.NewGuid(), OutboxWorkerMode.Consolidated,
            OutboxPassStop.Empty, OutboxPassStop.Empty);
        var schedule = new OutboxSchedule(new[] { first, second }, clock);

        var run = schedule.RunAsync(20, 3, deadline.Token);
        await clock.AdvanceAsync(2, deadline.Token);
        await clock.AdvanceAsync(4, deadline.Token);
        Assert.Equal(new OutboxScheduleResult(2, 5, 3, OutboxScheduleStop.FailureLimit),
            await run.WaitAsync(deadline.Token));
        Assert.Equal(new[] { 3, 3, 3 }, first.Limits);
        Assert.Equal(new[] { 3, 3 }, second.Limits);
        clock.AssertNoPending();
    }

    [Fact]
    public async Task SuccessResetsOnlyThatWorkersFailureStreak()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new ManualClock();
        var first = new ScriptedWorker(Guid.NewGuid(), OutboxWorkerMode.Consolidated,
            OutboxPassStop.Failed, OutboxPassStop.TimedOut, OutboxPassStop.Limit, OutboxPassStop.Busy,
            OutboxPassStop.Failed, OutboxPassStop.Empty);
        var second = new ScriptedWorker(Guid.NewGuid(), OutboxWorkerMode.RabbitMq,
            OutboxPassStop.Empty, OutboxPassStop.Empty, OutboxPassStop.Empty, OutboxPassStop.Empty,
            OutboxPassStop.Empty, OutboxPassStop.Empty);
        var schedule = new OutboxSchedule(new[] { first, second }, clock);

        var run = schedule.RunAsync(6, 1, deadline.Token);
        foreach (var seconds in new[] { 2, 4, 1, 2, 4 })
            await clock.AdvanceAsync(seconds, deadline.Token);
        Assert.Equal(new OutboxScheduleResult(6, 12, 4, OutboxScheduleStop.Completed),
            await run.WaitAsync(deadline.Token));
        Assert.Equal(6, first.Limits.Count);
        Assert.Equal(6, second.Limits.Count);
        clock.AssertNoPending();
    }

    [Fact]
    public async Task FailureOnLastWorkerDoesNotCompletePartialRound()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var clock = new ManualClock();
        var first = new ScriptedWorker(Guid.NewGuid(), OutboxWorkerMode.Consolidated,
            OutboxPassStop.Empty, OutboxPassStop.Empty, OutboxPassStop.Empty);
        var last = new ScriptedWorker(Guid.NewGuid(), OutboxWorkerMode.RabbitMq,
            OutboxPassStop.Failed, OutboxPassStop.Failed, OutboxPassStop.Failed);
        var schedule = new OutboxSchedule(new[] { first, last }, clock);

        var run = schedule.RunAsync(3, 1, deadline.Token);
        await clock.AdvanceAsync(2, deadline.Token);
        await clock.AdvanceAsync(4, deadline.Token);
        Assert.Equal(new OutboxScheduleResult(2, 6, 3, OutboxScheduleStop.FailureLimit),
            await run.WaitAsync(deadline.Token));
        clock.AssertNoPending();
    }

    [Fact]
    public async Task ConcurrentRunIsBusyAndCancellationReleasesTheRunGuard()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var clock = new ManualClock();
        var worker = new ScriptedWorker(Guid.NewGuid(), OutboxWorkerMode.Consolidated,
            OutboxPassStop.Empty, OutboxPassStop.Empty);
        var schedule = new OutboxSchedule(new[] { worker }, clock);
        var run = schedule.RunAsync(2, 1, cancelled.Token);
        // Observe the timer without advancing it: the first invocation remains active.
        await clock.TakeAsync(1, deadline.Token);
        Assert.Equal(new OutboxScheduleResult(0, 0, 0, OutboxScheduleStop.Busy),
            await schedule.RunAsync(1, 1, deadline.Token));
        using var alreadyCancelled = new CancellationTokenSource();
        alreadyCancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => schedule.RunAsync(1, 1, alreadyCancelled.Token));

        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(deadline.Token));
        Assert.Single(worker.Limits);
        Assert.Equal(new OutboxScheduleResult(1, 1, 0, OutboxScheduleStop.Completed),
            await schedule.RunAsync(1, 1, deadline.Token));
        Assert.Equal(2, worker.Limits.Count);
        clock.AssertNoPending();
    }

    [Fact]
    public async Task CancellationWhilePassIsRunningDoesNotEnterNextWorkspace()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = new ScriptedWorker(Guid.NewGuid(), OutboxWorkerMode.Consolidated)
        {
            Override = async token =>
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("The cancellation should terminate the pass.");
            }
        };
        var other = new ScriptedWorker(Guid.NewGuid(), OutboxWorkerMode.RabbitMq);
        var schedule = new OutboxSchedule(new[] { blocking, other });
        var run = schedule.RunAsync(2, 1, cancelled.Token);
        await entered.Task.WaitAsync(deadline.Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(deadline.Token));
        Assert.Single(blocking.Limits);
        Assert.Empty(other.Limits);
    }

    private sealed class ScriptedWorker : IOutboxPassWorker
    {
        private readonly Queue<OutboxPassStop> _stops;

        public ScriptedWorker(Guid workspaceId, OutboxWorkerMode mode, params OutboxPassStop[] stops)
        {
            WorkspaceId = workspaceId;
            Mode = mode;
            _stops = new(stops);
        }

        public Guid WorkspaceId { get; }
        public OutboxWorkerMode Mode { get; }
        public List<int> Limits { get; } = new();
        public Action<Guid>? OnCall { get; init; }
        public Func<CancellationToken, Task<OutboxPassResult>>? Override { get; init; }

        public Task<OutboxPassResult> RunPassAsync(int limit, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Limits.Add(limit);
            OnCall?.Invoke(WorkspaceId);
            if (Override is not null)
                return Override(cancellationToken);
            return Task.FromResult(new OutboxPassResult(1, 0, 0, 0, 0, 0, 0, _stops.Dequeue()));
        }
    }

    // Task.Delay(TimeSpan, TimeProvider, CancellationToken) uses a one-shot timer.
    // Explicitly fire each observed timer rather than waiting or testing wall-clock jitter.
    private sealed class ManualClock : TimeProvider
    {
        private readonly Channel<ManualTimer> _pending = Channel.CreateUnbounded<ManualTimer>();

        public override ITimer CreateTimer(TimerCallback callback, object? state,
            TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var timer = new ManualTimer(callback, state, dueTime);
            Assert.True(_pending.Writer.TryWrite(timer));
            return timer;
        }

        public async Task<ManualTimer> TakeAsync(int seconds, CancellationToken token)
        {
            var timer = await _pending.Reader.ReadAsync(token);
            Assert.Equal(TimeSpan.FromSeconds(seconds), timer.DueTime);
            return timer;
        }

        public async Task AdvanceAsync(int seconds, CancellationToken token)
        {
            var timer = await TakeAsync(seconds, token);
            timer.Fire();
        }

        public void AssertNoPending() => Assert.False(_pending.Reader.TryRead(out _));
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        private int _disposed;

        public TimeSpan DueTime { get; } = dueTime;

        public void Fire()
        {
            Assert.Equal(0, Volatile.Read(ref _disposed));
            callback(state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
