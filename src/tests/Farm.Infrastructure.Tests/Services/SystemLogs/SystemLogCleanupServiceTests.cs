using System.Data.Common;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.SystemLogs;
using Farm.Infrastructure.Services.SystemLogs;
using Farm.Infrastructure.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace Farm.Infrastructure.Tests.Services.SystemLogs;

/// <summary>
/// Verifies SystemLog retention cleanup deletes in bounded, independently committed
/// batches so a large backlog never needs one statement that outlives the command timeout.
/// </summary>
public class SystemLogCleanupServiceTests : IDisposable
{
    private const int RetentionDays = 30;

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly DeleteObserver _observer = new();
    private readonly Mock<ILogger<SystemLogCleanupService>> _logger = new();

    public SystemLogCleanupServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(_observer)
            .Options;

        using AppDbContext db = new(_options);
        _ = db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task RunOnce_DrainsBacklogInBoundedBatchesAndKeepsRecentLogs()
    {
        await SeedAsync(DateTime.UtcNow.AddDays(-RetentionDays - 5), 2_501);
        await SeedAsync(DateTime.UtcNow, 1);

        using ServiceProvider sp = BuildProvider(repo => repo);
        await CreateService(sp).RunOnceAsync(CancellationToken.None);

        _ = _observer.DeletedPerStatement.Should().Equal(1_000, 1_000, 501);
        _ = (await CountAsync()).Should().Be(1);
        VerifyErrorLogged(Times.Never());
    }

    [Fact]
    public async Task RunOnce_ReusesCutoffAcrossAllBatches()
    {
        List<DateTime> cutoffs = [];
        Mock<ISystemLogRepository> repository = new();
        _ = repository.Setup(r => r.DeleteLogsOlderThanBatchAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Callback<DateTime, CancellationToken>((cutoff, _) => cutoffs.Add(cutoff))
            .ReturnsAsync(() => cutoffs.Count < 3 ? 1_000 : 0);

        using ServiceProvider sp = BuildProvider(_ => repository.Object);
        await CreateService(sp).RunOnceAsync(CancellationToken.None);

        _ = cutoffs.Should().HaveCount(3);
        _ = cutoffs.Should().OnlyContain(cutoff => cutoff == cutoffs[0]);
    }

    [Fact]
    public async Task DeleteBatch_SelectsOldestExpiredRowsFirst()
    {
        DateTime cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
        await SeedAsync(cutoff.AddDays(-1), 1_000);
        await SeedAsync(cutoff.AddDays(-2), 1);

        using AppDbContext db = new(_options);
        EfSystemLogRepository repository = new(db);
        _ = (await repository.DeleteLogsOlderThanBatchAsync(cutoff, CancellationToken.None)).Should().Be(1_000);

        List<SystemLog> remaining = await db.SystemLogs.AsNoTracking().ToListAsync(CancellationToken.None);
        _ = remaining.Should().ContainSingle();
        _ = remaining[0].Timestamp.Should().Be(cutoff.AddDays(-1));
    }

    [Fact]
    public async Task DeleteBatch_UsesStrictCutoff()
    {
        DateTime cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
        await SeedAsync(cutoff.AddTicks(-1), 1);
        await SeedAsync(cutoff, 1);
        await SeedAsync(cutoff.AddTicks(1), 1);

        using AppDbContext db = new(_options);
        EfSystemLogRepository repo = new(db);

        _ = (await repo.DeleteLogsOlderThanBatchAsync(cutoff, CancellationToken.None)).Should().Be(1);
        _ = (await repo.DeleteLogsOlderThanBatchAsync(cutoff, CancellationToken.None)).Should().Be(0);
        _ = (await CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task RunOnce_WithNothingExpired_IssuesNoDelete()
    {
        await SeedAsync(DateTime.UtcNow, 3);

        using ServiceProvider sp = BuildProvider(repo => repo);
        await CreateService(sp).RunOnceAsync(CancellationToken.None);

        _ = _observer.DeletedPerStatement.Should().BeEmpty();
        _ = (await CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task RunOnce_CancelledAfterFirstBatch_KeepsCommittedProgressWithoutErrorLog()
    {
        await SeedAsync(DateTime.UtcNow.AddDays(-RetentionDays - 1), 2_501);
        using CancellationTokenSource cts = new();

        using (ServiceProvider sp = BuildProvider(repo => new InterruptingRepository(repo, cts.Cancel)))
        {
            await CreateService(sp).RunOnceAsync(cts.Token);
        }

        _ = _observer.DeletedPerStatement.Should().Equal(1_000);
        _ = (await CountAsync()).Should().Be(1_501);
        VerifyErrorLogged(Times.Never());

        _observer.DeletedPerStatement.Clear();
        using ServiceProvider retry = BuildProvider(repo => repo);
        await CreateService(retry).RunOnceAsync(CancellationToken.None);

        _ = _observer.DeletedPerStatement.Should().Equal(1_000, 501);
        _ = (await CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RunOnce_FailureAfterFirstBatch_KeepsCommittedProgressAndLogsError()
    {
        await SeedAsync(DateTime.UtcNow.AddDays(-RetentionDays - 1), 2_501);

        using ServiceProvider sp = BuildProvider(repo => new InterruptingRepository(
            repo, () => throw new TimeoutException("simulated command timeout")));
        await CreateService(sp).RunOnceAsync(CancellationToken.None);

        _ = _observer.DeletedPerStatement.Should().Equal(1_000);
        _ = (await CountAsync()).Should().Be(1_501);
        VerifyErrorLogged(Times.Once());
    }

    [Fact]
    public async Task Service_StopsCleanlyWhenHostShutsDown()
    {
        await SeedAsync(DateTime.UtcNow.AddDays(-RetentionDays - 1), 10);

        // The worker and this test share one SqliteConnection, which is not thread-safe, so the
        // test must not query the database until the worker has finished using it (#4134).
        TaskCompletionSource passCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ServiceProvider sp = BuildProvider(repo => new PassCompletionRepository(repo, passCompleted));
        using SystemLogCleanupService service = CreateService(sp);
        await service.StartAsync(CancellationToken.None);
        await passCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None);

        _ = service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
        _ = _observer.DeletedPerStatement.Should().Equal(10);
        _ = (await CountAsync()).Should().Be(0);
        VerifyErrorLogged(Times.Never());
    }

    private ServiceProvider BuildProvider(Func<ISystemLogRepository, ISystemLogRepository> decorate)
    {
        Mock<ISettingsService> settings = new();
        _ = settings.Setup(s => s.Get<SystemLogSettings>())
            .Returns(new SystemLogSettings { RetentionDays = RetentionDays });

        ServiceCollection services = new();
        _ = services.AddScoped(_ => new AppDbContext(_options));
        _ = services.AddScoped(p => decorate(new EfSystemLogRepository(p.GetRequiredService<AppDbContext>())));
        _ = services.AddSingleton(settings.Object);
        return services.BuildServiceProvider();
    }

    private SystemLogCleanupService CreateService(ServiceProvider sp) =>
        new(sp.GetRequiredService<IServiceScopeFactory>(), _logger.Object);

    private void VerifyErrorLogged(Times times) =>
        _logger.Verify(
            l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);

    private async Task SeedAsync(DateTime timestamp, int count)
    {
        using AppDbContext db = new(_options);
        for (int i = 0; i < count; i++)
        {
            _ = db.SystemLogs.Add(new SystemLog { Timestamp = timestamp, Level = "Information", Message = "m" });
        }

        _ = await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task<int> CountAsync()
    {
        using AppDbContext db = new(_options);
        return await db.SystemLogs.CountAsync(CancellationToken.None);
    }

    private sealed class DeleteObserver : DbCommandInterceptor
    {
        public List<int> DeletedPerStatement { get; } = [];

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("SystemLogs", StringComparison.Ordinal))
            {
                lock (DeletedPerStatement)
                {
                    DeletedPerStatement.Add(result);
                }
            }

            return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// Completes <paramref name="passCompleted"/> when the worker's drain loop observes an empty
    /// batch, or faults it with the delete failure so the test reports the worker's real error.
    /// </summary>
    private sealed class PassCompletionRepository(ISystemLogRepository inner, TaskCompletionSource passCompleted) : ISystemLogRepository
    {
        public async Task<int> DeleteLogsOlderThanBatchAsync(DateTime cutoff, CancellationToken ct)
        {
            try
            {
                int deleted = await inner.DeleteLogsOlderThanBatchAsync(cutoff, ct);
                if (deleted == 0)
                {
                    _ = passCompleted.TrySetResult();
                }

                return deleted;
            }
            catch (Exception ex)
            {
                _ = passCompleted.TrySetException(ex);
                throw;
            }
        }

        public IAsyncEnumerable<SystemLog> QueryAsync(string? correlationId, string? level, DateTime? from, DateTime? to, string? metadata) =>
            inner.QueryAsync(correlationId, level, from, to, metadata);

        public IAsyncEnumerable<SystemLog> QueryAllAsync(string? correlationId, string? level, DateTime? from, DateTime? to, string? metadata, CancellationToken ct) =>
            inner.QueryAllAsync(correlationId, level, from, to, metadata, ct);

        public Task AddAsync(SystemLog log, CancellationToken ct) => inner.AddAsync(log, ct);

        public Task<int> GetRowCountAsync(CancellationToken ct) => inner.GetRowCountAsync(ct);
    }

    /// <summary>Runs <paramref name="beforeSecondBatch"/> once the first batch has committed.</summary>
    private sealed class InterruptingRepository(ISystemLogRepository inner, Action beforeSecondBatch) : ISystemLogRepository
    {
        private int _calls;

        public async Task<int> DeleteLogsOlderThanBatchAsync(DateTime cutoff, CancellationToken ct)
        {
            if (++_calls == 2)
            {
                beforeSecondBatch();
                ct.ThrowIfCancellationRequested();
            }

            return await inner.DeleteLogsOlderThanBatchAsync(cutoff, ct);
        }

        public IAsyncEnumerable<SystemLog> QueryAsync(string? correlationId, string? level, DateTime? from, DateTime? to, string? metadata) =>
            inner.QueryAsync(correlationId, level, from, to, metadata);

        public IAsyncEnumerable<SystemLog> QueryAllAsync(string? correlationId, string? level, DateTime? from, DateTime? to, string? metadata, CancellationToken ct) =>
            inner.QueryAllAsync(correlationId, level, from, to, metadata, ct);

        public Task AddAsync(SystemLog log, CancellationToken ct) => inner.AddAsync(log, ct);

        public Task<int> GetRowCountAsync(CancellationToken ct) => inner.GetRowCountAsync(ct);
    }
}
