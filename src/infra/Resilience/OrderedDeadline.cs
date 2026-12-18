using System.Collections.Concurrent;

namespace Farm.Infrastructure;

/// <summary>
/// Links an incoming token with an owned deadline. When the deadline fires it decides, before it cancels anything,
/// whether the incoming side had already requested cancellation, so a deadline that fired first stays a timeout even
/// if the caller cancels before the exception is handled, and a caller that cancelled first is never reported as a
/// timeout, even while its cancellation is still propagating.
/// </summary>
/// <remarks>
/// <para>
/// The incoming side includes any enclosing <see cref="OrderedDeadline"/> whose <see cref="Token"/> was passed in as
/// the incoming token: that deadline's own incoming side and its own decided deadline count as caller cancellation,
/// so the original caller is recognised even before its cancellation reaches the enclosing token.
/// </para>
/// <para>
/// The decision is one compare-and-swap made when the deadline fires. A caller cancellation that is visible when the
/// deadline samples the incoming side wins; one requested after that sample loses. The decision never depends on
/// the order in which cancellation callbacks run.
/// </para>
/// <para>
/// Every instance must be disposed. A live instance is held by a process-wide registry, together with its linked
/// token source and caller registration, until <see cref="Dispose"/> runs.
/// </para>
/// </remarks>
public sealed class OrderedDeadline : IDisposable
{
    private const int Pending = 0;
    private const int IncomingFirst = 1;
    private const int DeadlineFirst = 2;
    private const int Disposed = 3;
    private const int OperationFirst = 4;

    private static readonly ConcurrentDictionary<CancellationToken, OrderedDeadline> Live = new();

    private readonly CancellationToken _incoming;
    private readonly OrderedDeadline? _enclosing;
    private readonly CancellationTokenSource _deadline = new();
    private readonly CancellationTokenSource _linked;
    private readonly CancellationToken _token;
    private readonly ITimer _timer;
    private Task? _operation;
    private int _state;
    private int _disposed;

    public OrderedDeadline(TimeSpan timeout, CancellationToken caller, TimeProvider? timeProvider = null)
    {
        _incoming = caller;
        _enclosing = Live.TryGetValue(caller, out OrderedDeadline? enclosing) ? enclosing : null;
        _linked = CancellationTokenSource.CreateLinkedTokenSource(caller, _deadline.Token);
        _token = _linked.Token;
        try
        {
            _timer = (timeProvider ?? TimeProvider.System).CreateTimer(
                static state => ((OrderedDeadline)state!).Expire(),
                this,
                timeout,
                Timeout.InfiniteTimeSpan);
        }
        catch
        {
            // Nothing is registered yet, so a rejected timeout leaves no static root or caller registration.
            _linked.Dispose();
            _deadline.Dispose();
            throw;
        }

        // Registered last: the token is not yet visible to anyone who could nest inside this deadline.
        Live[_token] = this;
    }

    public CancellationToken Token => _token;

    /// <summary>
    /// Gets whether the owned deadline fired before the incoming side requested cancellation and before any observed
    /// operation finished.
    /// </summary>
    public bool TimedOut => Volatile.Read(ref _state) == DeadlineFirst;

    private bool CancellationRequested => Volatile.Read(ref _state) == DeadlineFirst || IncomingRequested;

    private bool IncomingRequested => _incoming.IsCancellationRequested || (_enclosing?.CancellationRequested ?? false);

    internal static int CountLive(CancellationToken incoming) =>
        Live.Values.Count(deadline => deadline._incoming.Equals(incoming));

    /// <summary>
    /// Gives the deadline the task of the operation it guards. A deadline that fires once that task has been observed
    /// and has finished is not <see cref="TimedOut"/>, however late the outcome is observed, because completion is read
    /// from the task itself rather than from any continuation. A deadline that fires before this call decides as if no
    /// task were observed.
    /// </summary>
    internal void Observe(Task? operation) => Volatile.Write(ref _operation, operation);

    public TaskCanceledException CreateTimeoutException(string message, Exception cancellation) =>
        new(message, new TimeoutException(message, cancellation), Token);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _ = Interlocked.CompareExchange(ref _state, Disposed, Pending);
        _timer.Dispose();
        _ = Live.TryRemove(new KeyValuePair<CancellationToken, OrderedDeadline>(_token, this));
        _linked.Dispose();
        _deadline.Dispose();
    }

    private void Expire()
    {
        int decision = Volatile.Read(ref _operation)?.IsCompleted == true ? OperationFirst
            : IncomingRequested ? IncomingFirst
            : DeadlineFirst;
        if (Interlocked.CompareExchange(ref _state, decision, Pending) != Pending)
        {
            return;
        }

        try
        {
            _deadline.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Disposed after the decision; the operation has already finished.
        }
    }
}
