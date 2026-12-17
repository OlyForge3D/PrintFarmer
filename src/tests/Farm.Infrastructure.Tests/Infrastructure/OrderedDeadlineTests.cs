namespace Farm.Infrastructure.Tests.Infrastructure;

public sealed class OrderedDeadlineTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TestWait = TimeSpan.FromSeconds(10);

    [Fact]
    public void DeadlineFirst_IsTimedOut_EvenWhenCallerCancelsBeforeHandling()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var caller = new CancellationTokenSource();
        using var deadline = new OrderedDeadline(Timeout, caller.Token, clock);

        clock.Advance(Timeout);
        deadline.Token.IsCancellationRequested.Should().BeTrue();
        caller.Cancel();

        deadline.TimedOut.Should().BeTrue();
        TaskCanceledException exception = deadline.CreateTimeoutException("timed out", new OperationCanceledException());
        exception.InnerException.Should().BeOfType<TimeoutException>();
    }

    [Fact]
    public void CallerFirst_IsNotTimedOut_EvenWhenDeadlineElapsesBeforeHandling()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var caller = new CancellationTokenSource();
        using var deadline = new OrderedDeadline(Timeout, caller.Token, clock);

        caller.Cancel();
        clock.Advance(Timeout);

        deadline.Token.IsCancellationRequested.Should().BeTrue();
        deadline.TimedOut.Should().BeFalse();
    }

    [Fact]
    public void CallerAlreadyCancelled_IsNotTimedOut()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        using var deadline = new OrderedDeadline(Timeout, caller.Token, clock);

        clock.Advance(Timeout);

        deadline.Token.IsCancellationRequested.Should().BeTrue();
        deadline.TimedOut.Should().BeFalse();
    }

    [Fact]
    public void DeadlineNotElapsed_DoesNotCancel()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var deadline = new OrderedDeadline(Timeout, CancellationToken.None, clock);

        clock.Advance(Timeout - TimeSpan.FromTicks(1));

        deadline.Token.IsCancellationRequested.Should().BeFalse();
        deadline.TimedOut.Should().BeFalse();
    }

    [Fact]
    public async Task DelayedCallerNotification_IsNotTimedOut_WhenDeadlineFiresDuringTheDelay()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var caller = new CancellationTokenSource();
        using var deadline = new OrderedDeadline(Timeout, caller.Token, clock);
        using var notifying = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();

        // Registered last, so it runs first and holds back the caller's propagation into the deadline.
        using CancellationTokenRegistration delay = caller.Token.Register(() =>
        {
            notifying.Set();
            proceed.Wait(TestWait);
        });
        Task cancelling = Task.Run(caller.Cancel);
        notifying.Wait(TestWait).Should().BeTrue();
        deadline.Token.IsCancellationRequested.Should().BeFalse("the caller's notification is still delayed");

        clock.Advance(Timeout);

        deadline.Token.IsCancellationRequested.Should().BeTrue();
        deadline.TimedOut.Should().BeFalse("the caller requested cancellation before the deadline fired");
        proceed.Set();
        await cancelling.WaitAsync(TestWait);
    }

    [Fact]
    public async Task DecisionPrecedesPropagation_CallerCancellingWhilePropagationIsHeld_StaysTimedOut()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var caller = new CancellationTokenSource();
        using var deadline = new OrderedDeadline(Timeout, caller.Token, clock);
        using var release = new ManualResetEventSlim();
        var propagating = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Holds the deadline's own cancellation inside its propagation, after it fired and before anything handles it.
        using CancellationTokenRegistration hold = deadline.Token.Register(() =>
        {
            propagating.TrySetResult(caller.IsCancellationRequested);
            release.Wait(TestWait);
        });
        Task firing = Task.Run(() => clock.Advance(Timeout));
        (await propagating.Task.WaitAsync(TestWait)).Should().BeFalse();
        await caller.CancelAsync();
        release.Set();
        await firing.WaitAsync(TestWait);

        deadline.TimedOut.Should().BeTrue("the deadline was decided before its cancellation became visible");
    }

    [Fact]
    public async Task EnclosingCallerCancellationStillPropagating_NestedDeadlineIsNotTimedOut()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var caller = new CancellationTokenSource();
        using var enclosing = new OrderedDeadline(TimeSpan.FromMinutes(1), caller.Token, clock);
        using var nested = new OrderedDeadline(Timeout, enclosing.Token, clock);
        using var release = new ManualResetEventSlim();
        var holding = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Registered after the enclosing deadline linked to the caller, so it holds that propagation.
        using CancellationTokenRegistration hold = caller.Token.Register(() =>
        {
            holding.TrySetResult(enclosing.Token.IsCancellationRequested);
            release.Wait(TestWait);
        });
        Task cancelling = Task.Run(caller.Cancel);
        try
        {
            (await holding.Task.WaitAsync(TestWait)).Should().BeFalse("the caller's propagation must still be held");

            clock.Advance(Timeout);

            nested.Token.IsCancellationRequested.Should().BeTrue();
            nested.TimedOut.Should().BeFalse("the original caller cancelled before the nested deadline fired");
        }
        finally
        {
            release.Set();
            await cancelling.WaitAsync(TestWait);
        }

        enclosing.TimedOut.Should().BeFalse();
    }

    [Fact]
    public void UnrelatedDeadlines_DoNotTreatEachOtherAsCallers()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var caller = new CancellationTokenSource();
        using var other = new OrderedDeadline(Timeout, caller.Token, clock);
        using var deadline = new OrderedDeadline(Timeout, CancellationToken.None, clock);

        caller.Cancel();
        clock.Advance(Timeout);

        other.TimedOut.Should().BeFalse();
        deadline.TimedOut.Should().BeTrue("only a deadline whose token was passed in encloses another");
    }

    [Fact]
    public void DisposedBeforeExpiry_NeverFiresOrTimesOut()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var caller = new CancellationTokenSource();
        CancellationToken token;
        OrderedDeadline disposed;
        using (disposed = new OrderedDeadline(Timeout, caller.Token, clock))
        {
            token = disposed.Token;
        }

        clock.Advance(Timeout);

        token.IsCancellationRequested.Should().BeFalse();
        disposed.TimedOut.Should().BeFalse();

        // A disposed deadline must no longer enclose anything, or its cancelled caller would leak into a successor.
        caller.Cancel();
        using var successor = new OrderedDeadline(Timeout, token, clock);
        clock.Advance(Timeout);
        successor.TimedOut.Should().BeTrue();
    }

    [Fact]
    public void RejectedTimeout_LeavesNothingRegistered_AndDisposeIsIdempotent()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var caller = new CancellationTokenSource();

        Action invalid = () => _ = new OrderedDeadline(TimeSpan.FromMilliseconds(-2), caller.Token, TimeProvider.System);

        invalid.Should().Throw<ArgumentOutOfRangeException>();
        LiveDeadlinesFor(caller.Token).Should().BeEmpty("a failed constructor must not leave a static root");
        caller.Cancel();

        OrderedDeadline deadline;
        CancellationToken token;
        using (deadline = new OrderedDeadline(Timeout, CancellationToken.None, clock))
        {
            token = deadline.Token;
        }

        // Disposing again must be harmless and must not touch the disposed token source.
#pragma warning disable IDISP016 // Deliberately disposing twice.
        Action again = deadline.Dispose;
#pragma warning restore IDISP016
        again.Should().NotThrow();
        deadline.Token.Should().Be(token);
    }

    private static List<object> LiveDeadlinesFor(CancellationToken incoming)
    {
        var live = (System.Collections.IEnumerable)typeof(OrderedDeadline)
            .GetField("Live", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .GetValue(null)!;
        System.Reflection.FieldInfo incomingField = typeof(OrderedDeadline)
            .GetField("_incoming", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var matches = new List<object>();
        foreach (object entry in live)
        {
            object deadline = entry.GetType().GetProperty("Value")!.GetValue(entry)!;
            if (((CancellationToken)incomingField.GetValue(deadline)!).Equals(incoming))
            {
                matches.Add(deadline);
            }
        }

        return matches;
    }
}
