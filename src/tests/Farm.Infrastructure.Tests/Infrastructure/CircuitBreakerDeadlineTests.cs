namespace Farm.Infrastructure.Tests.Infrastructure;

public sealed class CircuitBreakerDeadlineTests
{
    private static readonly TimeSpan ShortBreaker = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan TestWait = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task BreakerDeadlineFirst_CountsOnce_EvenWhenTheOperationReportsALaterCallerCancellation()
    {
        var breaker = new CircuitBreaker(timeout: ShortBreaker);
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
        (await completed.Should().ThrowExactlyAsync<OperationCanceledException>()).Which.Should().BeSameAs(neutral);
        breaker.FailureCount.Should().Be(1, "the breaker deadline fired before the caller cancelled");
    }

    [Fact]
    public async Task BreakerDeadlineFirst_TransientFailure_CountsExactlyOnce()
    {
        var breaker = new CircuitBreaker(timeout: ShortBreaker);

        Func<Task> read = async () => await breaker.ExecuteAsync(
            async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }).WaitAsync(TestWait);

        await read.Should().ThrowAsync<TaskCanceledException>();
        breaker.FailureCount.Should().Be(1);
    }

    [Fact]
    public async Task CallerFirst_NeutralCancellation_IsNotCounted_AndUnmarkedTaskCancellationStillIs()
    {
        var breaker = new CircuitBreaker();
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

        // Unchanged policy: any TaskCanceledException is counted; adapters neutralise caller aborts themselves.
        Func<Task> unmarked = async () => await breaker.ExecuteAsync(
            token => Task.FromException(new TaskCanceledException("unmarked", null, token)),
            caller.Token).WaitAsync(TestWait);

        await unmarked.Should().ThrowExactlyAsync<TaskCanceledException>();
        breaker.FailureCount.Should().Be(1);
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
}
