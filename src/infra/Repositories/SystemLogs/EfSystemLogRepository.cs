using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Microsoft.EntityFrameworkCore;

namespace Farm.Infrastructure.Repositories.SystemLogs;

public class EfSystemLogRepository(AppDbContext db) : ISystemLogRepository
{
    private const int DeleteBatchSize = 1_000;
    private readonly AppDbContext _db = db ?? throw new ArgumentNullException(nameof(db));

    public async IAsyncEnumerable<SystemLog> QueryAsync(string? correlationId, string? level, DateTime? from, DateTime? to, string? metadata)
    {
        IQueryable<SystemLog> query = _db.SystemLogs.AsQueryable();
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            query = query.Where(l => l.CorrelationId == correlationId);
        }

        if (!string.IsNullOrWhiteSpace(level))
        {
            query = query.Where(l => l.Level == level);
        }

        if (from.HasValue)
        {
            query = query.Where(l => l.Timestamp >= from.Value);
        }

        if (to.HasValue)
        {
            query = query.Where(l => l.Timestamp <= to.Value);
        }

        if (!string.IsNullOrWhiteSpace(metadata))
        {
            string lower = metadata.ToLower();
            query = query.Where(l => l.Metadata != null && EF.Functions.Like(l.Metadata.ToLower(), $"%{lower}%"));
        }

        await foreach (SystemLog? item in query.OrderByDescending(l => l.Timestamp).AsAsyncEnumerable())
        {
            yield return item;
        }
    }

    public async IAsyncEnumerable<SystemLog> QueryAllAsync(string? correlationId, string? level, DateTime? from, DateTime? to, string? metadata, [EnumeratorCancellation] CancellationToken ct)
    {
        IQueryable<SystemLog> query = _db.SystemLogs.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            query = query.Where(l => l.CorrelationId == correlationId);
        }

        if (!string.IsNullOrWhiteSpace(level))
        {
            query = query.Where(l => l.Level == level);
        }

        if (from.HasValue)
        {
            query = query.Where(l => l.Timestamp >= from.Value);
        }

        if (to.HasValue)
        {
            query = query.Where(l => l.Timestamp <= to.Value);
        }

        if (!string.IsNullOrWhiteSpace(metadata))
        {
            string lower = metadata.ToLower();
            query = query.Where(l => l.Metadata != null && EF.Functions.Like(l.Metadata.ToLower(), $"%{lower}%"));
        }

        await foreach (SystemLog item in query.OrderByDescending(l => l.Timestamp).AsAsyncEnumerable().WithCancellation(ct))
        {
            yield return item;
        }
    }

    public Task AddAsync(SystemLog log, CancellationToken ct)
    {
        _ = _db.SystemLogs.Add(log);
        return _db.SaveChangesAsync(ct);
    }

    public async Task<int> DeleteLogsOlderThanBatchAsync(DateTime cutoff, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        List<int> ids = await _db.SystemLogs
            .Where(l => l.Timestamp < cutoff)
            .OrderBy(l => l.Timestamp)
            .Select(l => l.Id)
            .Take(DeleteBatchSize)
            .ToListAsync(ct);

        if (ids.Count == 0)
        {
            return 0;
        }

        ct.ThrowIfCancellationRequested();
        return await _db.SystemLogs
            .Where(l => ids.Contains(l.Id) && l.Timestamp < cutoff)
            .ExecuteDeleteAsync(ct);
    }

    public async Task<int> GetRowCountAsync(CancellationToken ct)
    {
        return await _db.SystemLogs.CountAsync(ct);
    }
}
