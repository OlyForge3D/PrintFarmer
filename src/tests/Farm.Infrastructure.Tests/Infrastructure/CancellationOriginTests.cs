namespace Farm.Infrastructure.Tests.Infrastructure;

public sealed class CancellationOriginTests
{
    private static readonly TimeSpan TestWait = TimeSpan.FromSeconds(10);

    [Fact]
    public void OtherSourceFirst_StaysAttributedToOtherSource_WhenCallerCancelsLater()
    {
        using var caller = new CancellationTokenSource();
        using var other = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, other.Token);
        using var origin = new CancellationOrigin(linked.Token, caller.Token);

        other.Cancel();
        caller.Cancel();

        origin.CancelledByOtherSource.Should().BeTrue();
        origin.CancelledByCaller.Should().BeFalse();
        origin.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void CallerFirst_StaysAttributedToCaller_WhenOtherSourceFiresLater()
    {
        using var caller = new CancellationTokenSource();
        using var other = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, other.Token);
        using var origin = new CancellationOrigin(linked.Token, caller.Token);

        caller.Cancel();
        other.Cancel();

        origin.CancelledByCaller.Should().BeTrue();
        origin.CancelledByOtherSource.Should().BeFalse();
    }

    [Fact]
    public void CallerCancelledBetweenLinkingAndRegistration_IsAttributedToCaller()
    {
        using var caller = new CancellationTokenSource();
        using var other = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, other.Token);
        caller.Cancel();

        using var origin = new CancellationOrigin(linked.Token, caller.Token);
        other.Cancel();

        origin.CancelledByCaller.Should().BeTrue();
        origin.CancelledByOtherSource.Should().BeFalse();
        origin.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void OtherSourceCancelledBeforeRegistration_WithoutCaller_IsAttributedToOtherSource()
    {
        using var caller = new CancellationTokenSource();
        using var other = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, other.Token);
        other.Cancel();

        using var origin = new CancellationOrigin(linked.Token, caller.Token);
        caller.Cancel();

        origin.CancelledByOtherSource.Should().BeTrue();
        origin.CancelledByCaller.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Origin_IsRecordedBeforeTheOperationTokenIsCancelled(bool callerFirst)
    {
        using var caller = new CancellationTokenSource();
        using var other = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, other.Token);
        using var origin = new CancellationOrigin(linked.Token, caller.Token);
        (bool ByCaller, bool ByOther)? observed = null;
        using CancellationTokenRegistration registration = origin.Token.Register(
            () => observed = (origin.CancelledByCaller, origin.CancelledByOtherSource));

        (callerFirst ? caller : other).Cancel();

        observed.Should().Be((callerFirst, !callerFirst), "the operation must never observe an unrecorded origin");
    }

    [Fact]
    public async Task DelayedCallerNotification_IsStillAttributedToCaller()
    {
        using var caller = new CancellationTokenSource();
        using var other = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, other.Token);
        using var origin = new CancellationOrigin(linked.Token, caller.Token);
        using var notifying = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();

        // Registered last, so it runs first and holds back the caller's propagation to the linked token.
        using CancellationTokenRegistration delay = caller.Token.Register(() =>
        {
            notifying.Set();
            proceed.Wait(TestWait);
        });
        Task cancelling = Task.Run(caller.Cancel);
        notifying.Wait(TestWait).Should().BeTrue();
        caller.IsCancellationRequested.Should().BeTrue();
        linked.IsCancellationRequested.Should().BeFalse("the caller's notification is still delayed");

        other.Cancel();

        origin.CancelledByCaller.Should().BeTrue("the caller requested cancellation before the other source fired");
        origin.CancelledByOtherSource.Should().BeFalse();
        proceed.Set();
        await cancelling.WaitAsync(TestWait);
    }
}
