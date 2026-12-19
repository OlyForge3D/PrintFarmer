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
        DbContextOptions<AppDbContext> options = CreateIsolatedOptions();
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

    [Theory]
    [Trait("Category", "Docker")]
    [InlineData("job")]
    [InlineData("file")]
    [InlineData("printer")]
    public async Task HistoryRerunCommitGuard_OnSqlServer_HoldsReviewedRowsUntilCommit(string editedRow)
    {
        DbContextOptions<AppDbContext> options = CreateIsolatedOptions();
        await using var setup = new AppDbContext(options);
        try
        {
            await setup.Database.MigrateAsync();
            Guid sourceJobId = Guid.NewGuid();
            Guid fileId = Guid.NewGuid();
            Guid printerId = Guid.NewGuid();
            var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "History maker" };
            var model = new PrinterModel { Id = Guid.NewGuid(), ManufacturerId = manufacturer.Id, Name = "History model" };
            setup.Manufacturers.Add(manufacturer);
            setup.PrinterModels.Add(model);
            setup.Printers.Add(new Printer
            {
                Id = printerId,
                Name = "History printer",
                ServerUrl = "http://history-printer",
                ManufacturerId = manufacturer.Id,
                ModelId = model.Id,
            });
            var folder = new FolderNode { Id = Guid.NewGuid(), Path = "/", FolderType = "gcode" };
            setup.GcodeFiles.Add(new GcodeFile
            {
                Id = fileId,
                Folder = folder,
                Name = "history.gcode",
                FileName = "history.gcode",
                FilePath = "/tmp",
                FileHash = new string('a', 64),
                FileSizeBytes = 1,
            });
            setup.PrintJobs.Add(new PrintJob
            {
                Id = sourceJobId,
                Name = "History job",
                Status = PrintJobStatus.Completed,
                GcodeFileId = fileId,
                AssignedPrinterId = printerId,
            });
            _ = await setup.SaveChangesAsync();

            await using var rerun = new AppDbContext(options);
            await using var editor = new AppDbContext(options);
            await using var rerunTransaction = await rerun.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            Assert.True(await HistoryRerunCommitGuard.TryLockPrinterAsync(rerun, printerId));
            _ = await new DbOutboxSequenceAllocator().AllocateAsync(rerun);
            await HistoryRerunCommitGuard.LockSourceAsync(rerun, sourceJobId, fileId);

            // An edit that arrives after the guard waits, so the rerun's final recheck stays valid.
            Task<int> edit = editedRow switch
            {
                "job" => editor.PrintJobs.Where(job => job.Id == sourceJobId)
                    .ExecuteUpdateAsync(job => job.SetProperty(row => row.Status, PrintJobStatus.Queued)),
                "file" => editor.GcodeFiles.Where(gcode => gcode.Id == fileId)
                    .ExecuteUpdateAsync(gcode => gcode.SetProperty(row => row.FileName, "renamed.gcode")),
                "printer" => editor.Printers.Where(printer => printer.Id == printerId)
                    .ExecuteUpdateAsync(printer => printer.SetProperty(row => row.Name, "Renamed printer")),
                _ => throw new ArgumentOutOfRangeException(nameof(editedRow)),
            };
            Assert.NotSame(edit, await Task.WhenAny(edit, Task.Delay(TimeSpan.FromSeconds(2))));
            await rerunTransaction.CommitAsync();

            Assert.Equal(1, await edit.WaitAsync(TimeSpan.FromSeconds(30)));
        }
        finally
        {
            _ = await setup.Database.EnsureDeletedAsync();
        }
    }

    private static DbContextOptions<AppDbContext> CreateIsolatedOptions()
    {
        string? configured = Environment.GetEnvironmentVariable(SqlServerConnectionVariable);
        Assert.False(
            string.IsNullOrWhiteSpace(configured),
            $"SQL Server lock-order verification did not run: set {SqlServerConnectionVariable}.");
        string connection = new SqlConnectionStringBuilder(configured)
        {
            InitialCatalog = $"pfarm_rerun_locks_{Guid.NewGuid():N}",
        }.ConnectionString;
        return new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connection, provider => provider.MigrationsAssembly("Farm.Migrations.SqlServer"))
            .Options;
    }
}
