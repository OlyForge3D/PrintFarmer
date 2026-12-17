using System.Data;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Queue;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Farm.Infrastructure.Tests.Services.Queue;

/// <summary>
/// Reproduces, on SQL Server, the lock order of a History rerun (queue position, then the
/// outbox sequence) against an accepted control (outbox sequence, then the active job).
/// </summary>
[Collection(ProviderDatabaseTestCollection.Name)]
public sealed class HistoryRerunLockOrderProviderTests
{
    private const string SqlServerConnectionVariable = "PFARM_TEST_SQLSERVER_CONN";

    [Theory]
    [Trait("Category", "Docker")]
    [InlineData(IsolationLevel.ReadCommitted, false)]
    [InlineData(IsolationLevel.Serializable, true)]
    public async Task HistoryRerunAndAcceptedControl_OnSqlServer_DeadlockOnlyWhenRerunIsSerializable(
        IsolationLevel rerunIsolation,
        bool expectDeadlock)
    {
        string? configured = Environment.GetEnvironmentVariable(SqlServerConnectionVariable);
        Assert.False(
            string.IsNullOrWhiteSpace(configured),
            $"SQL Server lock-order verification did not run: set {SqlServerConnectionVariable}.");
        string connection = new SqlConnectionStringBuilder(configured)
        {
            InitialCatalog = $"pfarm_rerun_locks_{Guid.NewGuid():N}",
        }.ConnectionString;
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connection, provider => provider.MigrationsAssembly("Farm.Migrations.SqlServer"))
            .Options;

        await using var setup = new AppDbContext(options);
        try
        {
            await setup.Database.MigrateAsync();
            Guid activeJobId = Guid.NewGuid();
            setup.PrintJobs.Add(new PrintJob
            {
                Id = activeJobId,
                Name = "Active job",
                Status = PrintJobStatus.Printing,
                QueuePosition = 1,
            });
            _ = await setup.SaveChangesAsync();
            long initialSequence = await setup.OutboxSequenceStates.Select(state => state.NextSequence).SingleAsync();

            await using var rerun = new AppDbContext(options);
            await using var control = new AppDbContext(options);
            await using var rerunTransaction = await rerun.Database.BeginTransactionAsync(rerunIsolation);
            await using var controlTransaction = await control.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);

            // The rerun scans the printer's jobs for its queue position before taking the sequence.
            _ = await new QueuePositionAllocator(rerun).AllocateAsync(null);
            _ = await new DbOutboxSequenceAllocator().AllocateAsync(control);

            Task controlCompletes = Task.Run(async () =>
            {
                _ = await control.PrintJobs
                    .Where(job => job.Id == activeJobId)
                    .ExecuteUpdateAsync(job => job
                        .SetProperty(row => row.Status, PrintJobStatus.Paused)
                        .SetProperty(row => row.Revision, row => row.Revision + 1));
                await controlTransaction.CommitAsync();
            });
            Task rerunCompletes = Task.Run(async () =>
            {
                _ = await new DbOutboxSequenceAllocator().AllocateAsync(rerun);
                await rerunTransaction.CommitAsync();
            });

            Task both = Task.WhenAll(controlCompletes, rerunCompletes);
            Task finished = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(60)));
            Assert.Same(both, finished);
            Exception[] failures = new[] { controlCompletes, rerunCompletes }
                .Where(task => task.IsFaulted)
                .Select(task => task.Exception!.InnerException!)
                .ToArray();

            if (expectDeadlock)
            {
                // Proves this interleaving reaches the hazard; otherwise the passing case means nothing.
                // Either side may be the victim; EF wraps the control's provider error as transient.
                Exception failure = Assert.Single(failures);
                SqlException deadlock = Assert.IsType<SqlException>(failure as SqlException ?? failure.InnerException);
                Assert.Equal(1205, deadlock.Number);
                return;
            }

            Assert.Empty(failures);
            setup.ChangeTracker.Clear();
            Assert.Equal(PrintJobStatus.Paused, (await setup.PrintJobs.SingleAsync(job => job.Id == activeJobId)).Status);
            Assert.Equal(
                initialSequence + 2,
                await setup.OutboxSequenceStates.Select(state => state.NextSequence).SingleAsync());
        }
        finally
        {
            _ = await setup.Database.EnsureDeletedAsync();
        }
    }
}
