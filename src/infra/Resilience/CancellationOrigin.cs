namespace Farm.Infrastructure;

/// <summary>
/// Records why a linked token was cancelled: by a caller that had already requested cancellation, or by the
/// linked token's other source (a breaker or client deadline). The operation runs on a child token, and the
/// origin is recorded before that child is cancelled, so the operation cannot observe an unrecorded cancellation.
/// </summary>
/// <remarks>
/// The origin reads the caller's cancellation flag, which is set before any of the caller's callbacks run, so a
/// delayed caller notification is still attributed to the caller. If both sources cancelled before this instance
/// was created, the caller is assumed to have been first; that ordering is not observable afterwards.
/// </remarks>
public sealed class CancellationOrigin : IDisposable
{
    private const int Unknown = 0;
    private const int CallerFirst = 1;
    private const int OtherSourceFirst = 2;

    private readonly CancellationToken _caller;
    private readonly CancellationToken _linked;
    private readonly CancellationTokenSource _operation;
    private readonly CancellationTokenRegistration _registration;
    private int _origin;

    public CancellationOrigin(CancellationToken linked, CancellationToken caller)
    {
        _caller = caller;
        _linked = linked;
        _operation = CancellationTokenSource.CreateLinkedTokenSource(linked);

        // Registered after the child link, so it runs before the child is cancelled; an already-cancelled token
        // runs it synchronously here, which also covers a caller cancelled between linking and registration.
        _registration = linked.UnsafeRegister(static state => ((CancellationOrigin)state!).Record(), this);
    }

    /// <summary>Gets the token to hand to the operation.</summary>
    public CancellationToken Token => _operation.Token;

    /// <summary>Gets whether the caller had requested cancellation before the linked token was cancelled.</summary>
    public bool CancelledByCaller => Volatile.Read(ref _origin) == CallerFirst;

    /// <summary>
    /// Gets whether the linked token's other source cancelled first. An unrecorded origin with a cancelled linked
    /// token and no caller cancellation is also attributed to the other source.
    /// </summary>
    public bool CancelledByOtherSource => Volatile.Read(ref _origin) switch
    {
        OtherSourceFirst => true,
        Unknown => _linked.IsCancellationRequested && !_caller.IsCancellationRequested,
        _ => false,
    };

    public void Dispose()
    {
        _registration.Dispose();
        _operation.Dispose();
    }

    private void Record() =>
        Interlocked.CompareExchange(ref _origin, _caller.IsCancellationRequested ? CallerFirst : OtherSourceFirst, Unknown);
}
