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
