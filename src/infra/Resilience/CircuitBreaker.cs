using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Infrastructure;

public class CircuitBreaker(int failureThreshold = 5, TimeSpan? timeout = null, TimeSpan? retryDelay = null, ILogger? logger = null)
{
    private readonly int _failureThreshold = failureThreshold;
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(1);
    private readonly TimeSpan _retryDelay = retryDelay ?? TimeSpan.FromSeconds(30);
    private readonly ILogger _logger = logger ?? NullLogger<CircuitBreaker>.Instance;
    private readonly TimeProvider _timeProvider = TimeProvider.System;

    private readonly Lock _lock = new();
    private int _failureCount;
    private DateTime _lastFailureTime;
    private CircuitState _state = CircuitState.Closed;

    /// <summary>Test-only overload whose breaker deadline runs on <paramref name="timeProvider"/>.</summary>
    internal CircuitBreaker(
        int failureThreshold,
        TimeSpan? timeout,
        TimeSpan? retryDelay,
        ILogger? logger,
        TimeProvider timeProvider)
        : this(failureThreshold, timeout, retryDelay, logger)
    {
        _timeProvider = timeProvider;
    }

    public string Name { get; set; } = "CircuitBreaker";

    public CircuitState State => _state;

    public int FailureCount => _failureCount;

    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return await ExecuteCoreAsync(
            deadline =>
            {
                Task<T> pending = operation(deadline.Token);
                deadline.Observe(pending);
                return pending;
            },
            ct);
    }

    public async Task ExecuteAsync(Func<CancellationToken, Task> operation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        _ = await ExecuteCoreAsync(
            async deadline =>
            {
                // Observes the operation's own task, not this wrapper's, which may finish later.
                Task pending = operation(deadline.Token);
                deadline.Observe(pending);
                await pending;
                return (object?)null;
            },
            ct);
    }

    /// <summary>
    /// Runs <paramref name="run"/> under the breaker deadline. It must pass the operation's own task to
    /// <see cref="OrderedDeadline.Observe"/> as soon as it has one, so a deadline that fires after that task finished
    /// does not make its outcome a breaker-deadline failure, however late the outcome is observed. A deadline that fires
    /// before the task is observed is classified as if no task were observed. Transient failures count on their own,
    /// whenever they finished.
    /// </summary>
    private async Task<TResult> ExecuteCoreAsync<TResult>(Func<OrderedDeadline, Task<TResult>> run, CancellationToken ct)
    {
        if (_state == CircuitState.Open)
        {
            if (DateTime.UtcNow - _lastFailureTime < _retryDelay)
            {
                _logger.LogWarning("Circuit breaker {Name} is OPEN. Request blocked", Name);
                throw new CircuitBreakerOpenException($"Circuit breaker {Name} is open");
            }

            lock (_lock)
            {
                if (DateTime.UtcNow - _lastFailureTime >= _retryDelay)
                {
                    _state = CircuitState.HalfOpen;
                    _logger.LogInformation("Circuit breaker {Name} moved to HALF-OPEN", Name);
                }
            }
        }

        using OrderedDeadline deadline = new(_timeout, ct, _timeProvider);
        try
        {
            TResult result = await run(deadline);

            OnSuccess();
            return result;
        }
        catch (Exception ex) when (IsTransientFailure(ex) || (ex is OperationCanceledException && deadline.TimedOut))
        {
            // A breaker deadline that fired before the caller cancelled, and before the operation finished, is a failure
            // even if the operation reports the later caller cancellation. Such a cancellation's message need not
            // describe the timeout, so the failure is logged as the breaker timeout it is counted as; the original is
            // still rethrown.
            OnFailure(IsTransientFailure(ex)
                ? ex
                : new TimeoutException($"Breaker deadline of {_timeout} elapsed", ex));
            throw;
        }
    }

    private void OnSuccess()
    {
        lock (_lock)
        {
            if (_state == CircuitState.HalfOpen || _failureCount > 0)
            {
                _logger.LogInformation("Circuit breaker {Name} reset after successful operation", Name);
            }

            _failureCount = 0;
            _state = CircuitState.Closed;
        }
    }

    private void OnFailure(Exception ex)
    {
        lock (_lock)
        {
            _failureCount++;
            _lastFailureTime = DateTime.UtcNow;

            _logger.LogWarning("Circuit breaker {Name} recorded failure {FailureCount}/{FailureThreshold}: {Message}", Name, _failureCount, _failureThreshold, ex.Message);

            if (_failureCount >= _failureThreshold)
            {
                _state = CircuitState.Open;
                _logger.LogError("Circuit breaker {Name} is now OPEN after {FailureCount} consecutive failures", Name, _failureCount);
            }
        }
    }

    private static bool IsTransientFailure(Exception ex) => ex switch
    {
        TimeoutException => true,
        HttpRequestException => true,
        OperationCanceledException when ex.InnerException is TimeoutException => true,
        TaskCanceledException => true,
        _ => false
    };

    public void Reset()
    {
        lock (_lock)
        {
            _failureCount = 0;
            _state = CircuitState.Closed;
            _logger.LogInformation("Circuit breaker {Name} manually reset", Name);
        }
    }

    public CircuitBreakerMetrics Metrics => new()
    {
        Name = Name,
        State = _state,
        FailureCount = _failureCount,
        LastFailureTime = _lastFailureTime,
        FailureThreshold = _failureThreshold
    };
}
