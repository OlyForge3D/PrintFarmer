using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.SystemLogs;

/// <summary>
/// Service for querying application system logs.
/// </summary>
public interface ISystemLogService
{
    /// <summary>Queries logs with optional filtering, returning recent entries.</summary>
    Task<IReadOnlyList<SystemLog>> QueryLogsAsync(string? correlationId, string? level, DateTime? from, DateTime? to, string? metadata, CancellationToken ct);

    /// <summary>Streams all logs matching filters without row limits (admin-only).</summary>
    IAsyncEnumerable<SystemLog> QueryAllLogsAsync(string? correlationId, string? level, DateTime? from, DateTime? to, string? metadata, CancellationToken ct);
}
