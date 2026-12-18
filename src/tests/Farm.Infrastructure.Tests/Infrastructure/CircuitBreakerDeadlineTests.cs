using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Tests.Infrastructure;

public sealed class CircuitBreakerDeadlineTests
{
    private static readonly TimeSpan ShortBreaker = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan TestWait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task BreakerDeadlineFirst_CountsOnce_EvenWhenTheOperationReportsALaterCallerCancellation()
    {
        var log = new FailureLog();
        var breaker = new CircuitBreaker(timeout: ShortBreaker, logger: log);
        using var caller = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var propagating = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        OperationCanceledException neutral = new("caller abort", caller.Token);

        Task read = breaker.ExecuteAsync(
            async token =>
            {
                var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                // Holds the breaker deadline's propagation: the deadline has fired, nothing has handled it yet.
                using (token.Register(() =>
                {
                    propagating.TrySetResult(caller.IsCancellationRequested);
                    release.Wait(TestWait);
                    fired.TrySetResult();
                }))
                {
                    await fired.Task.WaitAsync(TestWait);
                }

                throw neutral;
            },
            caller.Token);

        (await propagating.Task.WaitAsync(TestWait)).Should().BeFalse();
        await caller.CancelAsync();
        release.Set();

        Func<Task> completed = async () => await read.WaitAsync(TestWait);
        OperationCanceledException thrown = (await completed.Should().ThrowExactlyAsync<OperationCanceledException>()).Which;
        thrown.Should().BeSameAs(neutral);
        thrown.CancellationToken.Should().Be(caller.Token);
        thrown.Message.Should().Be("caller abort");
        breaker.FailureCount.Should().Be(1, "the breaker deadline fired before the caller cancelled");
        log.Failures.Should().ContainSingle().Which.Should()
            .EndWith(": Breaker deadline of 00:00:00.0500000 elapsed")
            .And.NotContain("caller abort", "the counted failure is the breaker timeout, not the caller's cancellation");
    }

    [Fact]
    public async Task BreakerDeadlineFirst_TransientFailure_CountsExactlyOnce()
    {
        var log = new FailureLog();
        var breaker = new CircuitBreaker(timeout: ShortBreaker, logger: log);

        Func<Task> read = async () => await breaker.ExecuteAsync(
            async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }).WaitAsync(TestWait);

        TaskCanceledException thrown = (await read.Should().ThrowAsync<TaskCanceledException>()).Which;
        breaker.FailureCount.Should().Be(1);
        log.Failures.Should().ContainSingle().Which.Should().EndWith(": " + thrown.Message, "transient failures keep their own message");
    }

    [Fact]
    public async Task CallerFirst_NeutralCancellation_IsNotCounted_AndUnmarkedTaskCancellationStillIs()
    {
        var log = new FailureLog();
        var breaker = new CircuitBreaker(logger: log);
        using var caller = new CancellationTokenSource();
        Func<Task> neutral = async () => await breaker.ExecuteAsync(
            async token =>
            {
                await caller.CancelAsync();
                token.IsCancellationRequested.Should().BeTrue();
                throw new OperationCanceledException("caller abort", caller.Token);
            },
            caller.Token).WaitAsync(TestWait);

        await neutral.Should().ThrowExactlyAsync<OperationCanceledException>();
        breaker.FailureCount.Should().Be(0);
        log.Failures.Should().BeEmpty();

        // Unchanged policy: any TaskCanceledException is counted; adapters neutralise caller aborts themselves.
        Func<Task> unmarked = async () => await breaker.ExecuteAsync(
            token => Task.FromException(new TaskCanceledException("unmarked", null, token)),
            caller.Token).WaitAsync(TestWait);

        await unmarked.Should().ThrowExactlyAsync<TaskCanceledException>();
        breaker.FailureCount.Should().Be(1);
        log.Failures.Should().ContainSingle().Which.Should().EndWith(": unmarked");
    }

    [Fact]
    public async Task BreakerDeadline_WithoutAnyCaller_LogsTheTimeoutForAnOrdinaryCancellation()
    {
        var log = new FailureLog();
        var breaker = new CircuitBreaker(timeout: ShortBreaker, logger: log);
        OperationCanceledException? raised = null;

        Func<Task> read = async () => await breaker.ExecuteAsync(
            async token =>
            {
                var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using (token.Register(() => fired.TrySetResult()))
                {
                    await fired.Task.WaitAsync(TestWait);
                }

                try
                {
                    token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException ex)
                {
                    raised = ex;
                    throw;
                }
            }).WaitAsync(TestWait);

        OperationCanceledException thrown = (await read.Should().ThrowExactlyAsync<OperationCanceledException>()).Which;
        thrown.Should().BeSameAs(raised);
        breaker.FailureCount.Should().Be(1);
        log.Failures.Should().ContainSingle().Which.Should().EndWith(": Breaker deadline of 00:00:00.0500000 elapsed");
    }

    [Fact]
    public async Task MarkedTimeout_KeepsItsOwnMessage_EvenWhenTheBreakerDeadlineAlsoFired()
    {
        var log = new FailureLog();
        var breaker = new CircuitBreaker(timeout: ShortBreaker, logger: log);

        Func<Task> read = async () => await breaker.ExecuteAsync(
            async token =>
            {
                var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using (token.Register(() => fired.TrySetResult()))
                {
                    await fired.Task.WaitAsync(TestWait);
                }

                throw new OperationCanceledException("client deadline", new TimeoutException("client deadline"), token);
            }).WaitAsync(TestWait);

        await read.Should().ThrowExactlyAsync<OperationCanceledException>();
        breaker.FailureCount.Should().Be(1);
        log.Failures.Should().ContainSingle().Which.Should().EndWith(": client deadline");
    }

    [Fact]
    public async Task BreakerDeadlineFirst_OtherOutcomesKeepTheirExistingClassification()
    {
        var breaker = new CircuitBreaker(timeout: ShortBreaker);

        int value = await breaker.ExecuteAsync(
            async token =>
            {
                var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using (token.Register(() => fired.TrySetResult()))
                {
                    await fired.Task.WaitAsync(TestWait);
                }

                return 7;
            }).WaitAsync(TestWait);

        value.Should().Be(7);
        breaker.FailureCount.Should().Be(0, "an operation that absorbs the deadline still succeeds");

        Func<Task> failed = async () => await breaker.ExecuteAsync(
            async token =>
            {
                var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using (token.Register(() => fired.TrySetResult()))
                {
                    await fired.Task.WaitAsync(TestWait);
                }

                throw new InvalidOperationException("not a cancellation");
            }).WaitAsync(TestWait);

        await failed.Should().ThrowExactlyAsync<InvalidOperationException>();
        breaker.FailureCount.Should().Be(0, "only cancellation outcomes of a breaker deadline are newly counted");
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task DelayedObservation_ClassifiesAPlainCancellationByWhetherTheOperationOrTheDeadlineFinishedFirst(
        bool nonGeneric,
        bool asyncContinuations,
        bool deadlineFirst)
    {
        var log = new FailureLog();
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var breaker = new CircuitBreaker(5, ShortBreaker, null, log, clock);
        var operation = new TaskCompletionSource<int>(
            asyncContinuations ? TaskCreationOptions.RunContinuationsAsynchronously : TaskCreationOptions.None);
        var deadlineToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observation = new HeldSynchronizationContext();

        Task read;
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(observation);
        try
        {
            // Every await in the breaker, including the non-generic wrapper's, captures this context, so the outcome
            // is observed only when the test pumps it.
            read = nonGeneric
                ? breaker.ExecuteAsync(token => (Task)StartAsync(token))
                : breaker.ExecuteAsync(token => StartAsync(token));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

#pragma warning disable VSTHRD003 // operation is a TaskCompletionSource this test controls to fix when the operation finishes; not a foreign task.
        Task<int> StartAsync(CancellationToken token)
        {
            deadlineToken.TrySetResult(token);
            return operation.Task;
        }
#pragma warning restore VSTHRD003

        CancellationToken token = await deadlineToken.Task.WaitAsync(TestWait);
        OperationCanceledException ownCancellation = new("operation's own cancellation");
        if (deadlineFirst)
        {
            clock.Advance(ShortBreaker);
            token.IsCancellationRequested.Should().BeTrue("the breaker deadline fired while the operation was running");
            operation.SetException(ownCancellation);
        }
        else
        {
            operation.SetException(ownCancellation);
            clock.Advance(ShortBreaker);
            operation.Task.IsCompleted.Should().BeTrue();
        }

        read.IsCompleted.Should().BeFalse("the breaker has not yet observed the operation's outcome");
        await observation.RunUntilAsync(read, TestWait);

        Func<Task> completed = async () => await read.WaitAsync(TestWait);
        OperationCanceledException thrown = (await completed.Should().ThrowExactlyAsync<OperationCanceledException>()).Which;
        thrown.Should().BeSameAs(ownCancellation);
        thrown.CancellationToken.Should().Be(CancellationToken.None);
        if (deadlineFirst)
        {
            breaker.FailureCount.Should().Be(1, "the breaker deadline fired before the operation finished");
            log.Failures.Should().ContainSingle().Which.Should().EndWith(": Breaker deadline of 00:00:00.0500000 elapsed");
        }
        else
        {
            breaker.FailureCount.Should().Be(0, "the operation finished before the deadline, however late it was observed");
            log.Failures.Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task HalfOpenProbe_CallerCancellation_KeepsItHalfOpen_ThenTheNextProbeClosesOrReopensIt(
        bool nonGeneric,
        bool nextProbeSucceeds)
    {
        var log = new FailureLog();

        // Threshold 1 opens on the first failure; a zero retry delay admits the next call as a half-open probe at once.
        var breaker = new CircuitBreaker(failureThreshold: 1, retryDelay: TimeSpan.Zero, logger: log);
        Func<Task> opening = async () => await RunAsync(_ => throw new TimeoutException("opening failure"), CancellationToken.None);
        await opening.Should().ThrowExactlyAsync<TimeoutException>();
        breaker.State.Should().Be(CircuitState.Open);
        breaker.FailureCount.Should().Be(1);
        DateTime openedAt = breaker.Metrics.LastFailureTime;

        using var caller = new CancellationTokenSource();
        OperationCanceledException neutral = new("caller abort", caller.Token);
        var admitted = new TaskCompletionSource<CircuitState>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task probe = RunAsync(
            async token =>
            {
                admitted.TrySetResult(breaker.State);
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using (token.Register(() => cancelled.TrySetResult()))
                {
                    await cancelled.Task.WaitAsync(TestWait);
                }

                throw neutral;
            },
            caller.Token);

        (await admitted.Task.WaitAsync(TestWait)).Should().Be(CircuitState.HalfOpen, "the probe runs inside a real half-open transition");
        probe.IsCompleted.Should().BeFalse("the probe is still in flight when its caller cancels");
        await caller.CancelAsync();

        Func<Task> cancelledProbe = async () => await probe.WaitAsync(TestWait);
        (await cancelledProbe.Should().ThrowExactlyAsync<OperationCanceledException>()).Which.Should().BeSameAs(neutral);
        breaker.State.Should().Be(CircuitState.HalfOpen, "a caller-cancelled probe neither closes nor reopens the breaker");
        breaker.FailureCount.Should().Be(1, "a caller-cancelled probe adds no failure");
        breaker.Metrics.LastFailureTime.Should().Be(openedAt);
        log.Failures.Should().ContainSingle().Which.Should().EndWith(": opening failure");

        if (nextProbeSucceeds)
        {
            (await RunAsync(_ => Task.FromResult(7), CancellationToken.None).WaitAsync(TestWait)).Should().Be(nonGeneric ? 0 : 7);
            breaker.State.Should().Be(CircuitState.Closed);
            breaker.FailureCount.Should().Be(0);
            log.Failures.Should().ContainSingle();
        }
        else
        {
            Func<Task> failedProbe = async () =>
                await RunAsync(_ => throw new TimeoutException("probe failure"), CancellationToken.None).WaitAsync(TestWait);
            await failedProbe.Should().ThrowExactlyAsync<TimeoutException>();
            breaker.State.Should().Be(CircuitState.Open);
            breaker.FailureCount.Should().Be(2, "the failed probe adds exactly one failure");
            breaker.Metrics.LastFailureTime.Should().BeOnOrAfter(openedAt);
            log.Failures.Should().HaveCount(2).And.Subject.Last().Should().EndWith(": probe failure");
        }

        async Task<int> RunAsync(Func<CancellationToken, Task<int>> operation, CancellationToken ct)
        {
            if (nonGeneric)
            {
                await breaker.ExecuteAsync(token => (Task)operation(token), ct);
                return 0;
            }

            return await breaker.ExecuteAsync(operation, ct);
        }
    }

    private sealed class HeldSynchronizationContext : SynchronizationContext
    {
        private readonly Channel<(SendOrPostCallback Callback, object? State)> _posted =
            Channel.CreateUnbounded<(SendOrPostCallback Callback, object? State)>();

        public override void Post(SendOrPostCallback d, object? state) =>
            _posted.Writer.TryWrite((d, state)).Should().BeTrue();

        public async Task RunUntilAsync(Task completion, TimeSpan wait)
        {
            while (!completion.IsCompleted)
            {
                // Every await involved captures this context, so the next step is always posted here.
                (SendOrPostCallback Callback, object? State) next = await _posted.Reader.ReadAsync().AsTask().WaitAsync(wait);
                SynchronizationContext? previous = Current;
                SetSynchronizationContext(this);
                try
                {
                    next.Callback(next.State);
                }
                finally
                {
                    SetSynchronizationContext(previous);
                }
            }
        }
    }

    private sealed class FailureLog : ILogger
    {
        private readonly List<string> _failures = [];

        public IReadOnlyList<string> Failures
        {
            get
            {
                lock (_failures)
                {
                    return [.. _failures];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string message = formatter(state, exception);
            if (logLevel == LogLevel.Warning && message.Contains("recorded failure", StringComparison.Ordinal))
            {
                lock (_failures)
                {
                    _failures.Add(message);
                }
            }
        }
    }
}
