namespace Farm.Infrastructure;

/// <summary>
/// Links an incoming token with an owned deadline and records which of the two cancelled first, so a deadline
/// that fired before the caller stays a timeout even if the caller cancels before the exception is handled.
/// </summary>
public sealed class OrderedDeadline : IDisposable
{
    private readonly CancellationTokenSource _deadline;
    private readonly CancellationTokenSource _linked;
    private readonly CancellationOrigin _origin;

    public OrderedDeadline(TimeSpan timeout, CancellationToken caller, TimeProvider? timeProvider = null)
    {
        _deadline = new CancellationTokenSource(Timeout.InfiniteTimeSpan, timeProvider ?? TimeProvider.System);
        _linked = CancellationTokenSource.CreateLinkedTokenSource(caller, _deadline.Token);
        _origin = new CancellationOrigin(_linked.Token, caller);

        // Start the deadline only after the origin is recorded, so it cannot fire before observation begins.
        _deadline.CancelAfter(timeout);
    }

    public CancellationToken Token => _origin.Token;

    /// <summary>Gets whether the owned deadline fired before the incoming token was cancelled.</summary>
    public bool TimedOut => _origin.CancelledByOtherSource;

    public TaskCanceledException CreateTimeoutException(string message, Exception cancellation) =>
        new(message, new TimeoutException(message, cancellation), Token);

    public void Dispose()
    {
        _origin.Dispose();
        _linked.Dispose();
        _deadline.Dispose();
    }
}
