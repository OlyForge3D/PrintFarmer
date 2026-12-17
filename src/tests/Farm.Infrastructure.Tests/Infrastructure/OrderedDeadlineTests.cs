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
}
