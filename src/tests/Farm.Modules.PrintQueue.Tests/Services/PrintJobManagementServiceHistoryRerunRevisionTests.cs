using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Dtos.PrintQueue;
using Farm.Infrastructure.Repositories.Queue;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Cost;
using Farm.Infrastructure.Services.FileManagement;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Notifications;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.StorageManagement;
using Farm.Modules.PrintQueue.Services.PrintQueue;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Modules.PrintQueue.Tests.Services;

/// <summary>
/// History verifies a file selection, not the revision used for editing a job.
/// </summary>
public sealed class PrintJobManagementServiceHistoryRerunRevisionTests : IDisposable
{
    private readonly DirectoryInfo _library = Directory.CreateTempSubdirectory("pf-history-");
    private readonly byte[] _bytes = "; test print\nG1 X10 Y20\n"u8.ToArray();
    private readonly EphemeralDataProtectionProvider _protection = new();
    private const string Operator = "6f1c1f4e-3a52-4c1e-9a43-0d6c3bb0e8a1";
    private const string FileUnavailable =
        "Original G-code unavailable or changed. Choose a file in the G-code library to queue a new print.";
    private const string PrinterUnavailable =
        "Original printer unavailable. Choose a file in the G-code library to queue a new print.";

    public void Dispose() => _library.Delete(recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RerunFromHistory_RecentOriginalImported_PreservesRerunIdentityAsync(bool startCopyBeforeReplay)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        DateTimeOffset start = DateTimeOffset.UtcNow.AddMinutes(-3);
        DateTimeOffset end = start.AddMinutes(2);
        DateTime priorWatermark = start.AddMinutes(-1).UtcDateTime;
        PrintJob original = await SeedJobAsync(db, job =>
        {
            job.AssignedPrinter!.ServiceState = new PrinterServiceState { LastHistorySeedUtc = priorWatermark };
            job.ActualStartTime = start.UtcDateTime;
            job.ActualEndTime = end.UtcDateTime;
            job.UpdatedAt = end.UtcDateTime;
            job.CompletedCopies = 1;
            job.CreatorSubject = "original-owner";
        });
        PrintJobManagementService rerunService = CreateService(db);
        QueuedPrintJobDto rerun = await rerunService.RerunFromHistoryAsync(
            original.Id, Operator, await ReviewAsync(rerunService));
        Guid copyId = Guid.Parse(rerun.Id);
        TimeSpan providerSkew = startCopyBeforeReplay ? TimeSpan.FromMinutes(5) : TimeSpan.Zero;
        PrintJobManagementService importer = CreateService(db, printers: HistoryProvider(
            new HistoryJob
            {
                JobId = "original-completion",
                Filename = original.Name,
                StartTime = start.Add(providerSkew).ToUnixTimeSeconds(),
                EndTime = end.Add(providerSkew).ToUnixTimeSeconds(),
                Status = "completed",
            }).Object);

        for (int pass = 0; pass < 2; pass++)
        {
            db.ChangeTracker.Clear();
            bool copyStarted = pass == 1 && startCopyBeforeReplay;
            DateTime? copyStart = null;
            if (copyStarted)
            {
                PrintJob startedCopy = await db.PrintJobs.SingleAsync(job => job.Id == copyId);
                copyStart = end.AddMinutes(2).UtcDateTime;
                startedCopy.ActualStartTime = copyStart;
                startedCopy.UpdatedAt = copyStart.Value;
                startedCopy.Status = PrintJobStatus.Printing;
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }

            await importer.SeedHistoryFromPrintersAsync();
            Dictionary<Guid, PrintJob> jobs = await db.PrintJobs.AsNoTracking().ToDictionaryAsync(job => job.Id);
            Assert.Equal(startCopyBeforeReplay ? 3 : 2, jobs.Count);
            PrintJob copy = jobs[copyId];
            Assert.Equal(copyStarted ? PrintJobStatus.Printing : PrintJobStatus.Queued, copy.Status);
            Assert.Null(copy.ExternalJobId);
            Assert.Null(copy.SourcePrinterId);
            Assert.Equal(copyStart, copy.ActualStartTime);
            Assert.Null(copy.ActualEndTime);
            Assert.Equal(0, copy.CompletedCopies);
            Assert.Equal(Operator, copy.CreatorSubject);
            Assert.Equal(original.AssignedPrinterId, copy.AssignedPrinterId);
            PrintJob storedOriginal = jobs[original.Id];
            Assert.Equal(PrintJobStatus.Completed, storedOriginal.Status);
            Assert.Equal(startCopyBeforeReplay ? null : "original-completion", storedOriginal.ExternalJobId);
            Assert.Equal(startCopyBeforeReplay ? null : original.AssignedPrinterId, storedOriginal.SourcePrinterId);
            Assert.Equal(1, storedOriginal.CompletedCopies);
            Assert.Equal("original-owner", storedOriginal.CreatorSubject);
            if (startCopyBeforeReplay)
            {
                PrintJob providerRow = Assert.Single(jobs.Values, job => job.ExternalJobId == "original-completion");
                Assert.True(providerRow.WasSeededFromHistory);
                Assert.Equal(PrintJobStatus.Completed, providerRow.Status);
                Assert.Equal(original.AssignedPrinterId, providerRow.SourcePrinterId);
            }

            Assert.Equal(
                startCopyBeforeReplay ? priorWatermark : DateTimeOffset.FromUnixTimeSeconds(start.ToUnixTimeSeconds()).UtcDateTime,
                (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc);
        }
    }

    [Theory]
    [InlineData(false, "maximum")]
    [InlineData(true, "maximum")]
    [InlineData(false, "start")]
    [InlineData(true, "start")]
    [InlineData(false, "end")]
    [InlineData(true, "end")]
    public async Task ImportHistory_WithTimestampAtOrBeyondUpperBound_PreservesValidNeighborAsync(
        bool activeOnly, string timestampCase)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        long startSeconds = DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeSeconds();
        DateTime start = DateTimeOffset.FromUnixTimeSeconds(startSeconds).UtcDateTime;
        long maxSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
        DateTime? lastSeed = null;
        PrintJob original = await SeedJobAsync(db, job =>
        {
            lastSeed = start.AddMinutes(-1);
            job.AssignedPrinter!.ServiceState = new PrinterServiceState { LastHistorySeedUtc = lastSeed };
            if (timestampCase == "maximum")
            {
                job.ActualStartTime = DateTimeOffset.FromUnixTimeSeconds(maxSeconds).UtcDateTime.AddMilliseconds(900);
            }
        });
        PrintJobManagementService importer = CreateService(db, printers: HistoryProvider(
            new HistoryJob
            {
                JobId = "neighbor",
                Filename = "neighbor.gcode",
                StartTime = startSeconds,
                Status = "in_progress",
            },
            new HistoryJob
            {
                JobId = "boundary",
                Filename = "boundary.gcode",
                StartTime = timestampCase switch
                {
                    "maximum" => maxSeconds,
                    "start" => maxSeconds + 1,
                    _ => startSeconds + 1,
                },
                EndTime = timestampCase == "end" ? maxSeconds + 1 : null,
                Status = "in_progress",
            }).Object);

        if (activeOnly)
        {
            await importer.SyncActiveExternalJobsFromPrintersAsync();
        }
        else
        {
            await importer.SeedHistoryFromPrintersAsync();
        }

        PrintJob neighbor = Assert.Single(await db.PrintJobs.AsNoTracking().Where(job => job.Id != original.Id).ToListAsync());
        Assert.Equal("neighbor", neighbor.ExternalJobId);
        Assert.Equal(PrintJobStatus.Printing, neighbor.Status);
        Assert.Equal(start, neighbor.ActualStartTime);
        Assert.Null(neighbor.ActualEndTime);
        Assert.Equal(activeOnly ? lastSeed : start,
            (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc);
    }

    [Fact]
    public async Task SeedHistoryFromPrinters_PersistedFutureWatermark_RecoversIncrementalSyncAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeSeconds());
        PrintJob original = await SeedJobAsync(db, job =>
            job.AssignedPrinter!.ServiceState = new PrinterServiceState { LastHistorySeedUtc = DateTime.MaxValue });
        Guid printerId = original.AssignedPrinterId!.Value;
        Mock<IPrintersService> provider = HistoryProvider(new HistoryJob
        {
            JobId = "completion-after-poisoned-watermark",
            Filename = "another-file.gcode",
            StartTime = start.ToUnixTimeSeconds(),
            EndTime = start.AddMinutes(2).ToUnixTimeSeconds(),
            Status = "completed",
        });
        PrintJobManagementService importer = CreateService(db, printers: provider.Object);

        await importer.SeedHistoryFromPrintersAsync();
        db.ChangeTracker.Clear();
        await importer.SeedHistoryFromPrintersAsync();

        PrintJob imported = Assert.Single(await db.PrintJobs.AsNoTracking().Where(job => job.Id != original.Id).ToListAsync());
        Assert.Equal("completion-after-poisoned-watermark", imported.ExternalJobId);
        Assert.Equal(PrintJobStatus.Completed, imported.Status);
        Assert.Equal(start.UtcDateTime,
            (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc);
        provider.Verify(p => p.GetHistoryListAsync(printerId, It.IsAny<int?>(), 0, null,
            null, null, It.IsAny<CancellationToken>()), Times.Once);
        provider.Verify(p => p.GetHistoryListAsync(printerId, It.IsAny<int?>(), 0, start.UtcDateTime,
            null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, false, true, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, true, true)]
    [InlineData(false, false, false, true)]
    public async Task SeedHistoryFromPrinters_RecoveryReplay_DoesNotLinkAnUnverifiedOccurrenceAsync(
        bool sameStart, bool futureCompletion, bool previouslySeeded, bool alreadyDispatchedRerun)
    {
        const string historyId = "seeded-completion";
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        DateTimeOffset start = now.AddMinutes(futureCompletion ? 2 : -8);
        DateTimeOffset end = start.AddMinutes(2);
        DateTime nativeStart = sameStart
            ? start.UtcDateTime.AddMilliseconds(600)
            : (futureCompletion ? now.AddMinutes(-1) : start.AddSeconds(-7)).UtcDateTime;
        DateTime initialWatermark = alreadyDispatchedRerun && !sameStart
            ? now.AddMinutes(-15).UtcDateTime
            : DateTime.MaxValue;
        PrintJob native = await SeedJobAsync(db, job =>
        {
            job.AssignedPrinter!.ServiceState = new PrinterServiceState { LastHistorySeedUtc = initialWatermark };
            job.Status = PrintJobStatus.Printing;
            job.ActualStartTime = nativeStart;
            job.ActualEndTime = null;
            job.UpdatedAt = nativeStart;
        });
        PrintJob seeded = new()
        {
            Id = Guid.NewGuid(),
            Name = native.Name,
            AssignedPrinterId = native.AssignedPrinterId,
            SourcePrinterId = native.AssignedPrinterId,
            ExternalJobId = historyId,
            WasSeededFromHistory = true,
            Status = PrintJobStatus.Completed,
            CreatedAt = start.UtcDateTime,
            QueuedAt = start.UtcDateTime,
            UpdatedAt = end.UtcDateTime,
            ActualStartTime = start.UtcDateTime,
            ActualEndTime = end.UtcDateTime,
        };
        if (previouslySeeded)
        {
            db.PrintJobs.Add(seeded);
        }

        Guid? competingRunId = null;
        if (alreadyDispatchedRerun)
        {
            competingRunId = Guid.NewGuid();
            DateTime laterStart = end.UtcDateTime.AddMinutes(2);
            db.PrintJobs.Add(new PrintJob
            {
                Id = competingRunId.Value,
                Name = native.Name,
                AssignedPrinterId = native.AssignedPrinterId,
                Status = PrintJobStatus.Printing,
                CreatedAt = laterStart,
                QueuedAt = laterStart,
                UpdatedAt = laterStart,
                ActualStartTime = laterStart,
            });
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        DateTimeOffset validNeighborStart = now.AddMinutes(-12);
        const string neighborId = "valid-neighbor";
        PrintJobManagementService importer = CreateService(db, printers: HistoryProvider(
            new HistoryJob
            {
                JobId = historyId,
                Filename = seeded.Name,
                StartTime = start.ToUnixTimeSeconds(),
                EndTime = end.ToUnixTimeSeconds(),
                Status = "completed",
            },
            new HistoryJob
            {
                JobId = neighborId,
                Filename = "neighbor.gcode",
                StartTime = validNeighborStart.ToUnixTimeSeconds(),
                EndTime = validNeighborStart.AddMinutes(2).ToUnixTimeSeconds(),
                Status = "completed",
            }).Object);

        await importer.SeedHistoryFromPrintersAsync();
        DateTime expectedWatermark = (futureCompletion ? validNeighborStart : start).UtcDateTime;
        Assert.Equal(expectedWatermark, (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc);
        db.ChangeTracker.Clear();
        await importer.SeedHistoryFromPrintersAsync();

        Assert.Equal(1, await db.PrintJobs.CountAsync(job => job.ExternalJobId == neighborId));
        Dictionary<Guid, PrintJob> jobs = await db.PrintJobs.AsNoTracking()
            .Where(job => job.ExternalJobId != neighborId)
            .ToDictionaryAsync(job => job.Id);
        PrintJob storedNative = jobs[native.Id];
        if (sameStart && !alreadyDispatchedRerun)
        {
            Assert.Single(jobs);
            Assert.DoesNotContain(seeded.Id, jobs.Keys);
            Assert.Equal(historyId, storedNative.ExternalJobId);
            Assert.Equal(PrintJobStatus.Completed, storedNative.Status);
        }
        else
        {
            Assert.Equal(alreadyDispatchedRerun ? 3 : 2, jobs.Count);
            PrintJob storedCompletion = Assert.Single(jobs.Values, job => job.ExternalJobId == historyId);
            if (previouslySeeded)
            {
                Assert.Equal(seeded.Id, storedCompletion.Id);
            }

            Assert.Equal(PrintJobStatus.Completed, storedCompletion.Status);
            Assert.Null(storedNative.ExternalJobId);
            Assert.Null(storedNative.SourcePrinterId);
            Assert.Null(storedNative.ActualEndTime);
            Assert.Equal(nativeStart, storedNative.ActualStartTime);
            Assert.Equal(PrintJobStatus.Printing, storedNative.Status);
        }

        if (competingRunId is Guid copyId)
        {
            PrintJob laterRun = jobs[copyId];
            Assert.Null(laterRun.ExternalJobId);
            Assert.Equal(PrintJobStatus.Printing, laterRun.Status);
            Assert.Null(laterRun.ActualEndTime);
        }

        Assert.Equal(expectedWatermark, (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeedHistoryFromPrinters_RecoveryWithoutUsableStart_RetriesAfterWatermarkExpiresAsync(bool malformedRow)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        DateTimeOffset initialNow = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        DateTimeOffset now = initialNow;
        Mock<TimeProvider> clock = new();
        clock.Setup(value => value.GetUtcNow()).Returns(() => now);
        PrintJob original = await SeedJobAsync(db, job =>
            job.AssignedPrinter!.ServiceState = new PrinterServiceState { LastHistorySeedUtc = initialNow.AddSeconds(5).UtcDateTime });
        HistoryJob intervening = HistoryCompletion("gap", initialNow.AddSeconds(3));
        int calls = 0;
        Mock<IPrintersService> provider = HistoryProvider();
        provider.Setup(p => p.GetHistoryListAsync(It.IsAny<Guid>(), It.IsAny<int?>(), 0, It.IsAny<DateTime?>(),
                null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, int? _, int? _, DateTime? cutoff, DateTime? _, string? _, CancellationToken _) =>
            {
                now = initialNow.AddSeconds(10);
                if (calls++ == 0)
                {
                    return new HistoryListResponse
                    {
                        Jobs = malformedRow ? [HistoryCompletion("bad", initialNow, double.MaxValue)] : [],
                    };
                }

                return new HistoryListResponse
                {
                    Jobs = cutoff >= initialNow.AddSeconds(3).UtcDateTime ? [] : [intervening],
                };
            });
        PrintJobManagementService importer = CreateService(db, printers: provider.Object, timeProvider: clock.Object);

        await importer.SeedHistoryFromPrintersAsync();
        PrinterServiceState afterRecovery = await db.PrinterServiceStates.AsNoTracking().SingleAsync();
        Assert.True(afterRecovery.LastHistorySeedUtc < initialNow.AddSeconds(3).UtcDateTime);
        db.ChangeTracker.Clear();
        await importer.SeedHistoryFromPrintersAsync();

        PrintJob imported = Assert.Single(await db.PrintJobs.AsNoTracking().Where(job => job.Id != original.Id).ToListAsync());
        Assert.Equal("gap", imported.ExternalJobId);
        Assert.Equal(initialNow.AddSeconds(3).UtcDateTime,
            (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc);
    }

    [Fact]
    public async Task SeedHistoryFromPrinters_CorrectedEndTime_ImportsOlderRowAfterNewerNeighborAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeSeconds());
        await SeedJobAsync(db, job =>
            job.AssignedPrinter!.ServiceState = new PrinterServiceState { LastHistorySeedUtc = start.AddMinutes(-1).UtcDateTime });
        HistoryJob older = HistoryCompletion("older", start, double.MaxValue);
        HistoryJob newer = HistoryCompletion("newer", start.AddSeconds(30));
        Mock<IPrintersService> provider = HistoryProvider(older, newer);
        PrintJobManagementService importer = CreateService(db, printers: provider.Object);

        await importer.SeedHistoryFromPrintersAsync();
        Assert.True(await db.PrintJobs.AnyAsync(job => job.ExternalJobId == "newer"));
        Assert.False(await db.PrintJobs.AnyAsync(job => job.ExternalJobId == "older"));
        Assert.True((await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc < start.UtcDateTime);

        older.EndTime = start.AddSeconds(15).ToUnixTimeSeconds();
        for (int pass = 0; pass < 2; pass++)
        {
            db.ChangeTracker.Clear();
            await importer.SeedHistoryFromPrintersAsync();
        }

        Assert.Equal(1, await db.PrintJobs.CountAsync(job => job.ExternalJobId == "newer"));
        PrintJob imported = await db.PrintJobs.SingleAsync(job => job.ExternalJobId == "older");
        Assert.Equal(start.AddSeconds(15).UtcDateTime, imported.ActualEndTime);
        Assert.Equal(start.AddSeconds(30).UtcDateTime,
            (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ImportHistory_KnownIdForAnotherOccurrence_PreservesLocalJobAsync(bool activeOnly, bool seeded)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds());
        DateTime? currentStart = seeded ? start.AddMinutes(3).UtcDateTime : null;
        PrintJob known = await SeedJobAsync(db, job =>
        {
            Printer printer = job.AssignedPrinter!;
            printer.Id = Guid.NewGuid();
            printer.Backend = (int)PrinterBackend.OctoPrint;
            printer.ServiceState = new PrinterServiceState { LastHistorySeedUtc = DateTime.MaxValue };
            job.SourcePrinterId = printer.Id;
            job.ExternalJobId = "reused.gcode";
            job.WasSeededFromHistory = seeded;
            job.Status = seeded ? PrintJobStatus.Printing : PrintJobStatus.Queued;
            job.ActualStartTime = currentStart;
            job.ActualEndTime = null;
        });
        PrintJobManagementService importer = CreateService(db, printers: HistoryProvider(
            HistoryCompletion("reused.gcode", start)).Object);

        if (activeOnly)
        {
            await importer.SyncActiveExternalJobsFromPrintersAsync();
        }
        else
        {
            await importer.SeedHistoryFromPrintersAsync();
        }

        PrintJob stored = await db.PrintJobs.AsNoTracking().SingleAsync(job => job.Id == known.Id);
        Assert.Equal(seeded ? PrintJobStatus.Printing : PrintJobStatus.Queued, stored.Status);
        Assert.Equal(currentStart, stored.ActualStartTime);
        Assert.Null(stored.ActualEndTime);
        Assert.Equal("reused.gcode", stored.ExternalJobId);

        // A full sync retains the newer run under an occurrence-qualified ID; replays do not add it again.
        if (!activeOnly)
        {
            db.ChangeTracker.Clear();
            await importer.SeedHistoryFromPrintersAsync();
        }

        List<PrintJob> others = await db.PrintJobs.AsNoTracking().Where(job => job.Id != known.Id).ToListAsync();
        if (activeOnly)
        {
            Assert.Empty(others);
            return;
        }

        PrintJob occurrence = Assert.Single(others);
        Assert.Equal($"reused.gcode@{start.ToUnixTimeSeconds()}", occurrence.ExternalJobId);
        Assert.Equal(PrintJobStatus.Completed, occurrence.Status);
        Assert.Equal(start.UtcDateTime, occurrence.ActualStartTime);
        Assert.True(occurrence.WasSeededFromHistory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeedHistoryFromPrinters_OctoPrintReusedIdInOnePage_KeepsEachOccurrenceAsync(bool newestFirst)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        DateTimeOffset first = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeSeconds());
        DateTimeOffset second = first.AddMinutes(10);
        PrintJob original = await SeedJobAsync(db, job => job.AssignedPrinter!.Backend = (int)PrinterBackend.OctoPrint);
        HistoryJob[] page = [HistoryCompletion("reused.gcode", first), HistoryCompletion("reused.gcode", second)];
        if (newestFirst)
        {
            Array.Reverse(page);
        }

        PrintJobManagementService importer = CreateService(db, printers: HistoryProvider(page).Object);

        for (int pass = 0; pass < 2; pass++)
        {
            // Clear the watermark so the replay refetches and reprocesses the whole page.
            await db.PrinterServiceStates.ExecuteUpdateAsync(setters => setters
                .SetProperty(state => state.LastHistorySeedUtc, (DateTime?)null));
            db.ChangeTracker.Clear();
            await importer.SeedHistoryFromPrintersAsync();
        }

        Dictionary<string, DateTime?> occurrences = await db.PrintJobs.AsNoTracking()
            .Where(job => job.Id != original.Id)
            .ToDictionaryAsync(job => job.ExternalJobId!, job => job.ActualStartTime);
        Assert.Equal(2, occurrences.Count);
        (DateTimeOffset rawStart, DateTimeOffset qualifiedStart) = newestFirst ? (second, first) : (first, second);
        Assert.Equal(rawStart.UtcDateTime, occurrences["reused.gcode"]);
        Assert.Equal(qualifiedStart.UtcDateTime, occurrences[$"reused.gcode@{qualifiedStart.ToUnixTimeSeconds()}"]);
    }

    [Fact]
    public async Task SeedHistoryFromPrinters_SecondRecordInBatch_DoesNotStealAnUnsavedLinkAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds());
        DateTime end = start.AddSeconds(10).UtcDateTime;
        PrintJob native = await SeedJobAsync(db, job =>
        {
            job.AssignedPrinter!.ServiceState = new PrinterServiceState { LastHistorySeedUtc = start.AddMinutes(-1).UtcDateTime };
            job.ActualStartTime = start.UtcDateTime;
            job.ActualEndTime = end;
            job.UpdatedAt = end;
        });
        HistoryJob first = HistoryCompletion("history-benchy", start);
        HistoryJob second = HistoryCompletion("history-benchy", start.AddMinutes(1));
        second.JobId = "second-run";
        PrintJobManagementService importer = CreateService(db, printers: HistoryProvider(first, second).Object);

        await importer.SeedHistoryFromPrintersAsync();

        Assert.Equal("history-benchy", (await db.PrintJobs.AsNoTracking().SingleAsync(job => job.Id == native.Id)).ExternalJobId);
        PrintJob separate = await db.PrintJobs.AsNoTracking().SingleAsync(job => job.ExternalJobId == "second-run");
        Assert.True(separate.WasSeededFromHistory);
        Assert.Equal(2, await db.PrintJobs.CountAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeedHistoryFromPrinters_DeferredRecoveryRow_DoesNotCompleteALaterRerunAsync(bool excludedBeforeCorrection)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds());
        DateTime rerunStart = start.AddMinutes(2).UtcDateTime;
        PrintJob rerun = await SeedJobAsync(db, job =>
        {
            job.AssignedPrinter!.ServiceState = new PrinterServiceState { LastHistorySeedUtc = DateTime.MaxValue };
            job.Status = PrintJobStatus.Printing;
            job.ActualStartTime = rerunStart;
            job.ActualEndTime = null;
            job.UpdatedAt = rerunStart;
        });
        HistoryJob older = HistoryCompletion("history-benchy", start, double.MaxValue);
        HistoryJob neighbor = HistoryCompletion("neighbor", start.AddSeconds(30));
        HistoryListResponse page = new() { Jobs = [older, neighbor] };
        Mock<IPrintersService> provider = new();
        provider.Setup(p => p.GetHistoryListAsync(It.IsAny<Guid>(), It.IsAny<int?>(), 0, It.IsAny<DateTime?>(), null,
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => page);
        PrintJobManagementService importer = CreateService(db, printers: provider.Object);

        await importer.SeedHistoryFromPrintersAsync();
        Assert.True(await db.PrintJobs.AnyAsync(job => job.ExternalJobId == "neighbor"));
        Assert.Equal(DateTime.UnixEpoch, (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc);

        if (excludedBeforeCorrection)
        {
            // The provider reports the malformed row as excluded evidence instead of a job.
            page = new HistoryListResponse
            {
                Jobs = [neighbor],
                ExcludedEntries = [new HistoryExcludedEntryEvidence(older.JobId, older.Filename, older.StartTime, "malformed")],
            };
            db.ChangeTracker.Clear();
            await importer.SeedHistoryFromPrintersAsync();
            Assert.Equal(DateTime.UnixEpoch, (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc);
            page = new HistoryListResponse { Jobs = [older, neighbor] };
        }

        older.EndTime = start.AddSeconds(15).ToUnixTimeSeconds();
        for (int pass = 0; pass < 2; pass++)
        {
            db.ChangeTracker.Clear();
            await importer.SeedHistoryFromPrintersAsync();
        }

        PrintJob storedRerun = await db.PrintJobs.AsNoTracking().SingleAsync(job => job.Id == rerun.Id);
        Assert.Equal(PrintJobStatus.Printing, storedRerun.Status);
        Assert.Null(storedRerun.ExternalJobId);
        Assert.Null(storedRerun.ActualEndTime);
        PrintJob imported = await db.PrintJobs.AsNoTracking().SingleAsync(job => job.ExternalJobId == "history-benchy");
        Assert.True(imported.WasSeededFromHistory);
        Assert.Equal(PrintJobStatus.Completed, imported.Status);
        Assert.Equal(1, await db.PrintJobs.CountAsync(job => job.ExternalJobId == "neighbor"));
        Assert.Equal(start.AddSeconds(30).UtcDateTime,
            (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc);
    }

    [Theory]
    [InlineData(PrinterBackend.Moonraker, false)]
    [InlineData(PrinterBackend.Moonraker, true)]
    [InlineData(PrinterBackend.OctoPrint, false)]
    [InlineData(PrinterBackend.OctoPrint, true)]
    [InlineData(PrinterBackend.PrusaLink, false)]
    [InlineData(PrinterBackend.PrusaLink, true)]
    public async Task SeedHistoryFromPrinters_DelayedTerminalReport_LeavesNativeJobUnlinkedAsync(
        PrinterBackend backend, bool incremental)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds());
        DateTime claim = start.AddSeconds(-7).UtcDateTime;
        PrintJob native = await SeedJobAsync(db, job =>
        {
            job.AssignedPrinter!.Backend = (int)backend;
            if (incremental)
            {
                job.AssignedPrinter.ServiceState = new PrinterServiceState { LastHistorySeedUtc = claim.AddMinutes(-1) };
            }

            job.Status = PrintJobStatus.Printing;
            job.ActualStartTime = claim;
            job.ActualEndTime = null;
            job.UpdatedAt = claim;
        });
        const string historyId = "history-benchy";
        PrintJobManagementService importer = CreateService(db, printers: HistoryProvider(
            new HistoryJob
            {
                JobId = historyId,
                Filename = native.Name,
                StartTime = start.ToUnixTimeSeconds(),
                EndTime = start.AddSeconds(10).ToUnixTimeSeconds(),
                Status = "completed",
            }).Object);

        await importer.SeedHistoryFromPrintersAsync();
        db.ChangeTracker.Clear();
        await importer.SeedHistoryFromPrintersAsync();

        List<PrintJob> jobs = await db.PrintJobs.AsNoTracking().ToListAsync();
        Assert.Equal(2, jobs.Count);
        PrintJob unchanged = Assert.Single(jobs, job => job.Id == native.Id);
        Assert.Null(unchanged.ExternalJobId);
        Assert.Null(unchanged.SourcePrinterId);
        Assert.Equal(claim, unchanged.ActualStartTime);
        Assert.Null(unchanged.ActualEndTime);
        Assert.Equal(PrintJobStatus.Printing, unchanged.Status);

        PrintJob imported = Assert.Single(jobs, job => job.ExternalJobId == historyId);
        Assert.True(imported.WasSeededFromHistory);
        Assert.Equal(native.AssignedPrinterId, imported.SourcePrinterId);
        Assert.Equal(start.UtcDateTime, imported.ActualStartTime);
        Assert.Equal(PrintJobStatus.Completed, imported.Status);
    }

    [Fact]
    public async Task SeedHistoryFromPrinters_AmbiguousExactStart_KeepsProviderRecordUnlinkedAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds());
        DateTime end = start.AddSeconds(10).UtcDateTime;
        PrintJob exact = await SeedJobAsync(db, job =>
        {
            job.AssignedPrinter!.ServiceState = new PrinterServiceState { LastHistorySeedUtc = start.AddMinutes(-1).UtcDateTime };
            job.ActualStartTime = start.UtcDateTime.AddMilliseconds(600);
            job.ActualEndTime = end;
            job.UpdatedAt = end;
        });
        Guid competingId = Guid.NewGuid();
        DateTime competingStart = start.AddMinutes(1).UtcDateTime;
        db.PrintJobs.Add(new PrintJob
        {
            Id = competingId,
            Name = exact.Name,
            AssignedPrinterId = exact.AssignedPrinterId,
            Status = PrintJobStatus.Completed,
            CreatedAt = competingStart,
            QueuedAt = competingStart,
            UpdatedAt = competingStart.AddSeconds(10),
            ActualStartTime = competingStart,
            ActualEndTime = competingStart.AddSeconds(10),
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        PrintJobManagementService importer = CreateService(db, printers: HistoryProvider(
            HistoryCompletion("history-benchy", start)).Object);

        for (int pass = 0; pass < 2; pass++)
        {
            db.ChangeTracker.Clear();
            await importer.SeedHistoryFromPrintersAsync();
        }

        PrintJob provider = await db.PrintJobs.AsNoTracking().SingleAsync(job => job.ExternalJobId == "history-benchy");
        Assert.True(provider.WasSeededFromHistory);
        Assert.Null((await db.PrintJobs.AsNoTracking().SingleAsync(job => job.Id == exact.Id)).ExternalJobId);
        Assert.Null((await db.PrintJobs.AsNoTracking().SingleAsync(job => job.Id == competingId)).ExternalJobId);
        Assert.Equal(3, await db.PrintJobs.CountAsync());
    }

    private static HistoryJob HistoryCompletion(string id, DateTimeOffset start, double? end = null) =>
        new()
        {
            JobId = id,
            Filename = $"{id}.gcode",
            StartTime = start.ToUnixTimeSeconds(),
            EndTime = end ?? start.AddSeconds(10).ToUnixTimeSeconds(),
            Status = "completed",
        };

    private static Mock<IPrintersService> HistoryProvider(params HistoryJob[] jobs)
    {
        var printers = new Mock<IPrintersService>();
        printers.Setup(p => p.GetHistoryListAsync(
                It.IsAny<Guid>(), It.IsAny<int?>(), 0, It.IsAny<DateTime?>(), null,
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryListResponse { Jobs = jobs });
        return printers;
    }

    [Theory]
    [InlineData(PrintJobStatus.Completed)]
    [InlineData(PrintJobStatus.Failed)]
    [InlineData(PrintJobStatus.Cancelled)]
    public async Task RerunFromHistory_NotesAndHarvestChanged_QueuesOnePinnedCopyAsync(PrintJobStatus status)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db, job =>
        {
            job.Status = status;
            job.Copies = 3;
            job.CompletedCopies = 2;
        });
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);
        string oldEtag = Convert.ToBase64String(original.RowVersion!);

        Assert.True(await service.UpdateJobNotesAsync(original.Id.ToString(), "changed after review"));
        PrintJob edited = await db.PrintJobs.SingleAsync();
        edited.HarvestedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<QueueRevisionConflictException>(
            () => service.RerunJobAsync(original.Id.ToString(), Operator, oldEtag));
        QueuedPrintJobDto rerun = await CreateService(db).RerunFromHistoryAsync(original.Id, Operator, reviewed);

        PrintJob created = await db.PrintJobs.AsNoTracking().SingleAsync(job => job.Id != original.Id);
        Assert.Equal(rerun.Id, created.Id.ToString());
        Assert.Equal(PrintJobStatus.Queued, created.Status);
        Assert.Equal(1, created.Copies);
        Assert.Equal(0, created.CompletedCopies);
        Assert.Equal(Operator, created.CreatorSubject);
        Assert.Equal(original.AssignedPrinterId, created.AssignedPrinterId);
        Assert.Equal(original.GcodeFileId, created.GcodeFileId);
        Assert.Equal(original.GcodeContentSha256, created.GcodeContentSha256);
        Assert.Equal(_bytes.LongLength, created.PinnedGcodeFileSizeBytes);
        Assert.Null(created.HarvestedAt);
        Assert.Null(created.Notes);
        Assert.Equal(created.Id, (await db.QueueDispatchOutbox.SingleAsync(
            row => row.EventType == QueueLifecycleEventWriter.EventTypeJobQueued)).AggregateId);

        await File.WriteAllBytesAsync(FilePath, "; replaced later\n"u8.ToArray());
        StoredGcodeIntegrityResult dispatchCheck = await CreateVerifier().VerifyAsync(
            original.GcodeFile!, created.GcodeContentSha256!, created.PinnedGcodeFileSizeBytes);
        Assert.False(dispatchCheck.Success);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RerunFromHistory_ChunkedUpload_DispatchesOnlyPinnedBytesAsync(bool bedClear, bool replaceAfterQueue)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db, job => job.GcodeFile!.FilePath = Path.GetDirectoryName(FilePath)!);
        PrintJobManagementService service = CreateService(db);
        QueuedPrintJobDto copy = await service.RerunFromHistoryAsync(original.Id, Operator, await ReviewAsync(service));
        db.ChangeTracker.Clear();
        PrintJob queued = await db.PrintJobs.AsNoTracking().SingleAsync(job => job.Status == PrintJobStatus.Queued);
        Assert.Equal(queued.Id.ToString(), copy.Id);
        Assert.Equal(original.GcodeContentSha256, queued.GcodeContentSha256);
        Assert.Equal(_bytes.LongLength, queued.PinnedGcodeFileSizeBytes);
        if (replaceAfterQueue)
        {
            await File.WriteAllBytesAsync(FilePath, "; test print\nG1 X99 Y20\n"u8.ToArray());
        }

        var attempt = new QueueDispatchAttempt
        {
            Id = Guid.NewGuid(),
            PrintJobId = queued.Id,
            PrinterId = original.AssignedPrinterId!.Value,
            BackendFileName = "dispatch.gcode",
        };
        var claims = new Mock<IDispatchClaimService>();
        claims.Setup(c => c.AcquireClaimAsync(It.Is<DispatchClaimRequest>(r =>
                r.JobId == queued.Id && r.PrinterId == attempt.PrinterId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DispatchClaimResult.Ok(attempt));
        claims.Setup(c => c.RecordBackendCallStartedAsync(attempt.Id, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        claims.Setup(c => c.RecordBackendAcceptedAsync(attempt.Id, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        claims.Setup(c => c.RecordBackendAcceptedAsync(attempt.Id, It.IsAny<string?>(), attempt.BackendFileName,
            It.IsAny<CancellationToken>())).ReturnsAsync(true);
        claims.Setup(c => c.ReleaseClaimOnKnownFailureAsync(attempt.Id, "gcode_byte_hash_mismatch",
            It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var printers = new Mock<IPrintersService>();
        using var received = new MemoryStream();
        printers.Setup(p => p.UploadAndStartPrintAsync(attempt.PrinterId, attempt.BackendFileName, It.IsAny<Stream>(),
                It.IsAny<IProgress<UploadAndPrintStage>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, string _, Stream stream, IProgress<UploadAndPrintStage>? _, CancellationToken ct) =>
            {
                await stream.CopyToAsync(received, ct);
                return UploadAndPrintResult.Ok();
            });

        PrintJobManagementService dispatch = CreateService(db, printers: printers.Object, claims: claims.Object);
        if (bedClear)
        {
            BackendStartOutcome outcome = await dispatch.DispatchJobWithAckAsync(copy.Id, Operator, "ack");
            Assert.Equal(replaceAfterQueue ? BackendStartStatus.FailedBeforeStart : BackendStartStatus.Accepted, outcome.Status);
        }
        else
        {
            await dispatch.DispatchJobAsync(copy.Id, Operator, Convert.ToBase64String(queued.RowVersion!));
        }

        printers.Verify(p => p.UploadAndStartPrintAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(),
            It.IsAny<IProgress<UploadAndPrintStage>?>(), It.IsAny<CancellationToken>()),
            replaceAfterQueue ? Times.Never() : Times.Once());
        if (replaceAfterQueue)
        {
            claims.Verify(c => c.ReleaseClaimOnKnownFailureAsync(attempt.Id, "gcode_byte_hash_mismatch",
                It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        else
        {
            Assert.Equal(_bytes, received.ToArray());
        }
    }

    [Fact]
    public async Task RerunFromHistory_LostResponse_ReplaysSameCopyAndNewIntentQueuesAnotherAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);
        QueuedPrintJobDto first = await service.RerunFromHistoryAsync(original.Id, Operator, reviewed);

        await using AppDbContext retryDb = await CreateContextAsync(connection);
        PrintJobManagementService retryService = CreateService(retryDb);
        QueuedPrintJobDto replay = await retryService.RerunFromHistoryAsync(original.Id, Operator, reviewed);
        Assert.Equal(first.Id, replay.Id);
        Assert.False(first.ReplayedExistingCopy);
        Assert.True(replay.ReplayedExistingCopy);
        Assert.Equal("History printer", replay.PrinterName);
        Assert.Equal("History model", replay.PrinterModel);
        Assert.False(string.IsNullOrEmpty(replay.FileName));
        Assert.Equal(2, await retryDb.PrintJobs.CountAsync());
        Assert.Single(await retryDb.QueueDispatchOutbox.ToListAsync());
        await Assert.ThrowsAsync<ValidationException>(() => retryService.RerunFromHistoryAsync(
            original.Id, Operator, reviewed with { FileVersion = "another selection" }));

        QueuedPrintJobDto second = await retryService.RerunFromHistoryAsync(
            original.Id, Operator, await ReviewAsync(retryService));
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(2, await retryDb.PrintJobs.CountAsync(job => job.Status == PrintJobStatus.Queued));
        Assert.Equal(2, await retryDb.QueueDispatchOutbox.CountAsync());

        PrintJob deleted = await retryDb.PrintJobs.SingleAsync(job => job.Id == Guid.Parse(first.Id));
        retryDb.PrintJobs.Remove(deleted);
        await retryDb.SaveChangesAsync();
        await Assert.ThrowsAsync<ValidationException>(() => retryService.RerunFromHistoryAsync(
            original.Id, Operator, reviewed));
        Assert.Equal(1, await retryDb.PrintJobs.CountAsync(job => job.Status == PrintJobStatus.Queued));
        Assert.Equal(2, await retryDb.IdempotencyRecords.CountAsync());
        Assert.Equal(2, await retryDb.QueueDispatchOutbox.CountAsync());
    }

    [Fact]
    public async Task RerunFromHistory_ConcurrentSameIntent_CommitsOneCopyAsync()
    {
        string connectionString = $"Data Source={Path.Join(_library.FullName, "concurrent.db")};Pooling=False";
        await using SqliteConnection firstConnection = new(connectionString);
        await using SqliteConnection secondConnection = new(connectionString);
        await firstConnection.OpenAsync();
        await secondConnection.OpenAsync();
        await using AppDbContext firstDb = await CreateContextAsync(firstConnection);
        PrintJob original = await SeedJobAsync(firstDb);
        await using AppDbContext secondDb = await CreateContextAsync(secondConnection);
        HistoryRerunIdentity reviewed = await ReviewAsync(CreateService(firstDb));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int verifications = 0;
        var verifier = new Mock<IStoredGcodeIntegrityVerifier>();
        verifier.Setup(value => value.VerifyAsync(
                It.IsAny<GcodeFile>(), original.GcodeContentSha256!, _bytes.LongLength, It.IsAny<CancellationToken>()))
            .Returns(async (GcodeFile file, string digest, long? size, CancellationToken ct) =>
            {
                if (Interlocked.Increment(ref verifications) == 2)
                {
                    ready.SetResult();
                }

                await ready.Task.WaitAsync(ct);
                return await CreateVerifier().VerifyAsync(file, digest, size, ct);
            });

        QueuedPrintJobDto[] results = await Task.WhenAll(RerunAsync(firstDb), RerunAsync(secondDb));
        Assert.Equal(results[0].Id, results[1].Id);
        Assert.Single(results, result => result.ReplayedExistingCopy);
        Assert.Equal(2, await firstDb.PrintJobs.CountAsync(deadline.Token));
        Assert.Single(await firstDb.QueueDispatchOutbox.ToListAsync(deadline.Token));

        async Task<QueuedPrintJobDto> RerunAsync(AppDbContext context) => await Task.Run(
            () => CreateService(context, verifier: verifier.Object)
                .RerunFromHistoryAsync(original.Id, Operator, reviewed, deadline.Token), deadline.Token);
    }

    [Fact]
    public async Task RerunFromHistory_DifferentSignedInActor_RefusesWithoutRecordingOutcomeAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);

        await Assert.ThrowsAsync<QueueSemanticConflictException>(
            () => service.RerunFromHistoryAsync(original.Id, Guid.NewGuid().ToString(), reviewed));
        await Assert.ThrowsAsync<ValidationException>(
            () => service.RerunFromHistoryAsync(original.Id, Operator, reviewed with { ActorId = Guid.Empty }));
        Assert.Equal(1, await db.PrintJobs.CountAsync());
        Assert.Empty(await db.IdempotencyRecords.ToListAsync());

        // The confirming operator can still finish the same intent.
        QueuedPrintJobDto copy = await service.RerunFromHistoryAsync(original.Id, Operator, reviewed);
        Assert.Equal(copy.Id, (await service.RerunFromHistoryAsync(original.Id, Operator, reviewed)).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RerunFromHistory_RetryRejectedWhileFirstAttemptInFlight_NeverQueuesAsync(bool stalePrinter)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext firstDb = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(firstDb);
        HistoryRerunIdentity reviewed = await ReviewAsync(CreateService(firstDb));
        var reachedVerification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = new Mock<IStoredGcodeIntegrityVerifier>();
        blocking.Setup(value => value.VerifyAsync(
                It.IsAny<GcodeFile>(), It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .Returns(async (GcodeFile file, string digest, long? size, CancellationToken ct) =>
            {
                reachedVerification.TrySetResult();
                await release.Task.WaitAsync(ct);
                return await CreateVerifier().VerifyAsync(file, digest, size, ct);
            });

        // The first attempt passes its selection checks and pauses, as if its response will be lost.
        Task<Exception?> first = Record.ExceptionAsync(async () => await CreateService(firstDb, verifier: blocking.Object)
            .RerunFromHistoryAsync(original.Id, Operator, reviewed));
        await reachedVerification.Task.WaitAsync(TimeSpan.FromSeconds(15));

        await using AppDbContext retryDb = await CreateContextAsync(connection);
        PrintJobManagementService retryService;
        if (stalePrinter)
        {
            Printer printer = await retryDb.Printers.SingleAsync();
            printer.ConfigurationRevision++;
            await retryDb.SaveChangesAsync();
            retryService = CreateService(retryDb);
        }
        else
        {
            var failing = new Mock<IStoredGcodeIntegrityVerifier>();
            failing.Setup(value => value.VerifyAsync(
                    It.IsAny<GcodeFile>(), It.IsAny<string>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(StoredGcodeIntegrityResult.Invalid("changed", "changed"));
            retryService = CreateService(retryDb, verifier: failing.Object);
        }

        Exception retry = Assert.IsAssignableFrom<Exception>(await Record.ExceptionAsync(
            async () => await retryService.RerunFromHistoryAsync(original.Id, Operator, reviewed)));
        Assert.IsType(stalePrinter ? typeof(QueueRevisionConflictException) : typeof(ValidationException), retry);

        if (stalePrinter)
        {
            Printer printer = await retryDb.Printers.SingleAsync();
            printer.ConfigurationRevision--;
            await retryDb.SaveChangesAsync();
        }

        release.SetResult();
        Exception winner = Assert.IsAssignableFrom<Exception>(await first);
        Assert.IsType(retry.GetType(), winner);
        Assert.Equal(retry.Message, winner.Message);
        Assert.Equal(1, await retryDb.PrintJobs.CountAsync());
        Assert.Empty(await retryDb.QueueDispatchOutbox.ToListAsync());
        IdempotencyRecord receipt = await retryDb.IdempotencyRecords.SingleAsync();
        Assert.Equal(stalePrinter ? 412 : 400, receipt.ResponseStatusCode);
    }

    [Fact]
    public async Task RerunFromHistory_ReplayOfCopyNowInaccessible_SettlesIntentWithoutDetailsAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(CreateService(db));
        QueuedPrintJobDto first = await CreateService(db).RerunFromHistoryAsync(original.Id, Operator, reviewed);

        PrintJobManagementService hidden = CreateService(db, hiddenJob: Guid.Parse(first.Id));
        ValidationException error = await Assert.ThrowsAsync<ValidationException>(
            () => hidden.RerunFromHistoryAsync(original.Id, Operator, reviewed));

        Assert.DoesNotContain(first.Id, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, await db.PrintJobs.CountAsync());
        Assert.Single(await db.IdempotencyRecords.ToListAsync());
    }

    [Fact]
    public async Task RerunFromHistory_ReplayAfterSourceAccessRevoked_ReturnsAccessibleCopyAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(CreateService(db));
        QueuedPrintJobDto first = await CreateService(db).RerunFromHistoryAsync(original.Id, Operator, reviewed);

        // The intent settles from its receipt; a new intent still needs access to the source job.
        PrintJobManagementService revoked = CreateService(db, hiddenJob: original.Id);
        QueuedPrintJobDto replay = await revoked.RerunFromHistoryAsync(original.Id, Operator, reviewed);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => revoked.RerunFromHistoryAsync(
            original.Id, Operator, reviewed with { IntentId = Guid.NewGuid() }));

        Assert.Equal(first.Id, replay.Id);
        Assert.True(replay.ReplayedExistingCopy);
        Assert.Equal(2, await db.PrintJobs.CountAsync());
        Assert.Single(await db.IdempotencyRecords.ToListAsync());
    }

    [Fact]
    public async Task RerunFromHistory_CompletedCopy_RequiresTheSameOriginalBytesAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity first = await ReviewAsync(service);
        await service.RerunFromHistoryAsync(original.Id, Operator, first);
        PrintJob copy = await db.PrintJobs.SingleAsync(job => job.Id != original.Id);
        copy.Status = PrintJobStatus.Completed;
        await db.SaveChangesAsync();
        HistoryRerunIdentity reviewed = Assert.IsType<HistoryRerunIdentity>(
            (await service.GetQueueHistoryAsync()).Entries.Single(row => row.Id == copy.Id.ToString()).RerunIdentity)
            with
        { IntentId = Guid.NewGuid(), ActorId = Guid.Parse(Operator) };

        await Assert.ThrowsAsync<ValidationException>(
            () => service.RerunFromHistoryAsync(copy.Id, Operator, first));
        await File.WriteAllBytesAsync(FilePath, "; test print\nG1 X99 Y20\n"u8.ToArray());
        ValidationException error = await Assert.ThrowsAsync<ValidationException>(
            () => service.RerunFromHistoryAsync(copy.Id, Operator, reviewed));
        Assert.Equal(FileUnavailable, error.Message);
        Assert.Equal(2, await db.PrintJobs.CountAsync());

        await File.WriteAllBytesAsync(FilePath, _bytes);
        // A rejected intent keeps its outcome; only a new confirmation can queue.
        ValidationException replayed = await Assert.ThrowsAsync<ValidationException>(
            () => service.RerunFromHistoryAsync(copy.Id, Operator, reviewed));
        Assert.Equal(FileUnavailable, replayed.Message);
        await service.RerunFromHistoryAsync(copy.Id, Operator, reviewed with { IntentId = Guid.NewGuid() });
        PrintJob next = await db.PrintJobs.SingleAsync(job => job.Status == PrintJobStatus.Queued);
        Assert.Equal(original.GcodeContentSha256, next.GcodeContentSha256);
        Assert.Equal(original.AssignedPrinterId, next.AssignedPrinterId);
    }

    [Theory]
    [InlineData("missing checksum")]
    [InlineData("invalid checksum")]
    [InlineData("missing link")]
    [InlineData("missing file")]
    [InlineData("invalid path")]
    [InlineData("same size replacement")]
    [InlineData("replacement with updated library hash")]
    [InlineData("wrong pinned size")]
    [InlineData("different file selection")]
    public async Task RerunFromHistory_UnverifiableOriginal_RejectsWithoutQueueWriteAsync(string reason)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db, job =>
        {
            switch (reason)
            {
                case "missing checksum":
                    job.GcodeContentSha256 = null;
                    break;
                case "invalid checksum":
                    job.GcodeContentSha256 += "-";
                    break;
                case "missing link":
                    job.GcodeFile = null;
                    break;
                case "wrong pinned size":
                    job.PinnedGcodeFileSizeBytes = 1;
                    break;
                case "invalid path":
                    job.GcodeFile!.FilePath = "..";
                    break;
            }
        });
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);
        if (reason == "missing file")
        {
            File.Delete(FilePath);
        }
        else if (reason is "same size replacement" or "replacement with updated library hash")
        {
            byte[] replacement = "; test print\nG1 X99 Y20\n"u8.ToArray();
            Assert.Equal(_bytes.Length, replacement.Length);
            await File.WriteAllBytesAsync(FilePath, replacement);
            if (reason == "replacement with updated library hash")
            {
                (await db.GcodeFiles.SingleAsync()).FileHash = Convert.ToHexString(SHA256.HashData(replacement));
                await db.SaveChangesAsync();
            }
        }
        else if (reason == "different file selection")
        {
            reviewed = reviewed with { FileVersion = "another-selection" };
        }

        ValidationException error = await Assert.ThrowsAsync<ValidationException>(
            () => service.RerunFromHistoryAsync(original.Id, Operator, reviewed));

        Assert.Equal(FileUnavailable, error.Message);
        Assert.Equal(1, await db.PrintJobs.CountAsync());
        Assert.Empty(await db.QueueDispatchOutbox.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RerunFromHistory_AllocatesOutboxBeforeDispatchRevisionWriteAsync(bool hasDispatchState)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        if (hasDispatchState)
        {
            db.PrinterDispatchStates.Add(new PrinterDispatchState
            {
                PrinterId = original.AssignedPrinterId!.Value,
                QueueRevision = 12,
            });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        var allocator = new DbOutboxSequenceAllocator();
        var observed = new Mock<IDbOutboxSequenceAllocator>(MockBehavior.Strict);
        observed.Setup(value => value.AllocateAsync(db, It.IsAny<CancellationToken>()))
            .Returns(async (AppDbContext context, CancellationToken ct) =>
            {
                PrinterDispatchState? stored = await context.PrinterDispatchStates.AsNoTracking().SingleOrDefaultAsync(ct);
                Assert.Equal(hasDispatchState ? 12L : (long?)null, stored?.QueueRevision);
                return await allocator.AllocateAsync(context, ct);
            });
        PrintJobManagementService service = CreateService(db, outbox: observed.Object);
        QueuedPrintJobDto rerun = await service.RerunFromHistoryAsync(original.Id, Operator, await ReviewAsync(service));

        await using AppDbContext persisted = await CreateContextAsync(connection);
        PrinterDispatchState? state = await persisted.PrinterDispatchStates.SingleOrDefaultAsync();
        Assert.Equal(hasDispatchState ? 13L : (long?)null, state?.QueueRevision);
        PrintJob copy = await persisted.PrintJobs.SingleAsync(job => job.Id != original.Id);
        Assert.Equal(rerun.Id, copy.Id.ToString());
        Assert.Equal(copy.Id, (await persisted.QueueDispatchOutbox.SingleAsync()).AggregateId);
        observed.Verify(value => value.AllocateAsync(db, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RerunFromHistory_RequestsReadCommittedSoControlsCannotDeadlockAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        var transactions = new IsolationCapture();
        await using AppDbContext db = await CreateContextAsync(connection, transactions);
        PrintJob original = await SeedJobAsync(db);
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);
        transactions.Requested.Clear();

        await service.RerunFromHistoryAsync(original.Id, Operator, reviewed);

        // Serializable range locks on the queue-position scan deadlock with accepted controls on SQL
        // Server; HistoryRerunLockOrderProviderTests reproduces that interleaving.
        Assert.Equal([IsolationLevel.ReadCommitted], transactions.Requested);
    }

    private sealed class IsolationCapture : DbTransactionInterceptor
    {
        public List<IsolationLevel> Requested { get; } = [];

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            Requested.Add(eventData.IsolationLevel);
            return ValueTask.FromResult(result);
        }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RerunFromHistory_FileChangedDuringInsert_RollsBackJobAndOutboxAsync(bool delete)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        db.PrinterDispatchStates.Add(new PrinterDispatchState
        {
            PrinterId = original.AssignedPrinterId!.Value,
            QueueRevision = 12,
        });
        await db.SaveChangesAsync();
        Mock<IDbOutboxSequenceAllocator> outbox = new(MockBehavior.Strict);
        PrintJobManagementService service = CreateService(db, outbox: outbox.Object);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);
        bool changed = false;
        db.SavedChanges += (_, _) =>
        {
            if (!db.PrintJobs.Local.Any(job => job.Id != original.Id && job.Status == PrintJobStatus.Queued))
            {
                return;
            }

            if (delete)
            {
                File.Delete(FilePath);
            }
            else
            {
                byte[] replacement = "; test print\nG1 X99 Y20\n"u8.ToArray();
                Assert.Equal(_bytes.Length, replacement.Length);
                File.WriteAllBytes(FilePath, replacement);
            }

            changed = true;
        };

        ValidationException error = await Assert.ThrowsAsync<ValidationException>(
            () => service.RerunFromHistoryAsync(original.Id, Operator, reviewed));

        Assert.True(changed);
        Assert.Equal(FileUnavailable, error.Message);
        outbox.VerifyNoOtherCalls();
        await using AppDbContext persisted = await CreateContextAsync(connection);
        Assert.Equal(original.Id, (await persisted.PrintJobs.SingleAsync()).Id);
        Assert.Equal(12, (await persisted.PrinterDispatchStates.SingleAsync()).QueueRevision);
        Assert.Empty(await persisted.QueueDispatchOutbox.ToListAsync());
        Assert.Equal(400, (await persisted.IdempotencyRecords.SingleAsync()).ResponseStatusCode);
    }

    [Theory]
    [InlineData("printer", 412)]
    [InlineData("job", 412)]
    [InlineData("file", 400)]
    public async Task RerunFromHistory_SelectionChangedAfterRecheck_RejectsAtCommitLockAsync(string change, int status)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        Guid printerId = original.AssignedPrinterId!.Value;
        db.PrinterDispatchStates.Add(new PrinterDispatchState { PrinterId = printerId, QueueRevision = 12 });
        await db.SaveChangesAsync();
        long sequence = await db.OutboxSequenceStates.Select(state => state.NextSequence).SingleAsync();
        var allocator = new DbOutboxSequenceAllocator();
        var outbox = new Mock<IDbOutboxSequenceAllocator>(MockBehavior.Strict);
        outbox.Setup(value => value.AllocateAsync(db, It.IsAny<CancellationToken>()))
            .Returns(async (AppDbContext context, CancellationToken ct) =>
            {
                long allocated = await allocator.AllocateAsync(context, ct);
                // Another writer commits after the in-transaction recheck, before the commit lock.
                _ = change switch
                {
                    "printer" => await context.Printers.Where(printer => printer.Id == printerId)
                        .ExecuteUpdateAsync(printer => printer.SetProperty(row => row.ServerUrl, "http://moved.invalid"), ct),
                    "job" => await context.PrintJobs.Where(job => job.Id == original.Id)
                        .ExecuteUpdateAsync(job => job.SetProperty(row => row.Status, PrintJobStatus.Queued), ct),
                    _ => await context.GcodeFiles.Where(gcode => gcode.Id == original.GcodeFileId)
                        .ExecuteUpdateAsync(gcode => gcode.SetProperty(row => row.FileName, "renamed.gcode"), ct),
                };
                return allocated;
            });
        PrintJobManagementService service = CreateService(db, outbox: outbox.Object);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);

        Exception error = await Assert.ThrowsAnyAsync<Exception>(
            () => service.RerunFromHistoryAsync(original.Id, Operator, reviewed));
        Assert.IsType(status == 412 ? typeof(QueueRevisionConflictException) : typeof(ValidationException), error);

        await using AppDbContext persisted = await CreateContextAsync(connection);
        Assert.Equal(original.Id, (await persisted.PrintJobs.SingleAsync()).Id);
        Assert.Empty(await persisted.QueueDispatchOutbox.ToListAsync());
        Assert.Equal(sequence, await persisted.OutboxSequenceStates.Select(state => state.NextSequence).SingleAsync());
        Assert.Equal(12, (await persisted.PrinterDispatchStates.SingleAsync()).QueueRevision);
        Assert.Equal(status, (await persisted.IdempotencyRecords.SingleAsync()).ResponseStatusCode);
    }

    [Theory]
    [InlineData("40001", true)]
    [InlineData("40P01", false)]
    [InlineData("23503", true)]
    public async Task RerunFromHistory_TransactionFailure_OnlyAbortsRequireReviewAsync(string code, bool wrapped)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        db.PrinterDispatchStates.Add(new PrinterDispatchState
        {
            PrinterId = original.AssignedPrinterId!.Value,
            QueueRevision = 12,
        });
        await db.SaveChangesAsync();
        long initialSequence = (await db.OutboxSequenceStates.AsNoTracking().SingleAsync()).NextSequence;
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);
        var provider = new Npgsql.PostgresException("Simulated failure", "ERROR", "ERROR", code);
        Exception failure = wrapped ? new DbUpdateException("Save failed", provider) : provider;
        db.SavingChanges += (_, _) =>
        {
            if (db.QueueDispatchOutbox.Local.Any())
            {
                throw failure;
            }
        };

        Exception? observed = await Record.ExceptionAsync(
            () => service.RerunFromHistoryAsync(original.Id, Operator, reviewed));

        if (code == "23503")
        {
            Assert.Same(failure, observed);
        }
        else
        {
            Assert.Same(failure, Assert.IsType<QueueSemanticConflictException>(observed).InnerException);
        }

        await using AppDbContext persisted = await CreateContextAsync(connection);
        Assert.Equal(original.Id, (await persisted.PrintJobs.SingleAsync()).Id);
        Assert.Equal(12, (await persisted.PrinterDispatchStates.SingleAsync()).QueueRevision);
        Assert.Equal(initialSequence, (await persisted.OutboxSequenceStates.SingleAsync()).NextSequence);
        Assert.Empty(await persisted.QueueDispatchOutbox.ToListAsync());
        Assert.Empty(await persisted.IdempotencyRecords.ToListAsync());
    }

    [Theory]
    [InlineData("reassigned")]
    [InlineData("active")]
    [InlineData("printer configuration")]
    [InlineData("server address")]
    [InlineData("backend port")]
    [InlineData("backend")]
    [InlineData("invalid selection")]
    public async Task RerunFromHistory_TargetChanged_RequiresFreshReviewAsync(string change)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);
        PrintJob current = await db.PrintJobs.Include(job => job.AssignedPrinter).SingleAsync();
        switch (change)
        {
            case "reassigned":
                current.AssignedPrinter = db.Printers.Add(NewPrinter()).Entity;
                break;
            case "active":
                current.Status = PrintJobStatus.Queued;
                break;
            case "printer configuration":
                current.AssignedPrinter!.ConfigurationRevision++;
                break;
            case "server address":
                current.AssignedPrinter!.ServerUrl = "http://replacement.local";
                break;
            case "backend port":
                current.AssignedPrinter!.BackendPort++;
                break;
            case "backend":
                current.AssignedPrinter!.Backend = (int)PrinterBackend.OctoPrint;
                break;
            case "invalid selection":
                reviewed = reviewed with { PrinterVersion = "invalid-token" };
                break;
        }

        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<QueueRevisionConflictException>(
            () => service.RerunFromHistoryAsync(original.Id, Operator, reviewed));
        Assert.Equal(1, await db.PrintJobs.CountAsync());
        Assert.Empty(await db.QueueDispatchOutbox.ToListAsync());
        if (change != "active")
        {
            QueuedPrintJobDto copy = await service.RerunFromHistoryAsync(original.Id, Operator, await ReviewAsync(service));
            Assert.Equal(current.AssignedPrinterId.ToString(), copy.AssignedPrinterId);
        }
    }

    [Theory]
    [InlineData("unassigned", PrinterUnavailable)]
    [InlineData("guid name", PrinterUnavailable)]
    [InlineData("out of service", "History printer is out of service. Return it to service or queue a new print from the G-code library.")]
    public async Task RerunFromHistory_UnavailablePrinter_RejectsEvenAfterRefreshAsync(string reason, string expected)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);
        PrintJob current = await db.PrintJobs.Include(job => job.AssignedPrinter).SingleAsync();
        if (reason == "unassigned")
        {
            current.AssignedPrinter = null;
        }
        else
        {
            current.AssignedPrinter!.IsEnabled = false;
            current.AssignedPrinter.ConfigurationRevision++;
            if (reason == "guid name")
            {
                current.AssignedPrinter.Name = current.AssignedPrinter.Id.ToString();
            }
        }

        await db.SaveChangesAsync();
        foreach (HistoryRerunIdentity selection in new[] { reviewed, await ReviewAsync(service) })
        {
            ValidationException error = await Assert.ThrowsAsync<ValidationException>(
                () => service.RerunFromHistoryAsync(original.Id, Operator, selection));
            Assert.Equal(expected, error.Message);
        }

        Assert.Equal(1, await db.PrintJobs.CountAsync());
        Assert.Empty(await db.QueueDispatchOutbox.ToListAsync());
    }

    [Fact]
    public async Task RerunFromHistory_OfflineButInService_QueuesForThatPrinterAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        Guid printerId = original.AssignedPrinterId!.Value;
        var offline = new PrinterStatusDto(printerId, IsOnline: false, State: "offline");
        var cache = Mock.Of<IPrinterStatusCacheReader>(reader => reader.GetStatus(printerId) == offline);
        PrintJobManagementService service = CreateService(db, statusCache: cache);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);
        (await db.Printers.SingleAsync()).Notes = "Operator notes";
        await db.SaveChangesAsync();

        await service.RerunFromHistoryAsync(original.Id, Operator, reviewed);

        PrintJob queued = await db.PrintJobs.SingleAsync(job => job.Status == PrintJobStatus.Queued);
        Assert.Equal(printerId, queued.AssignedPrinterId);
    }

    [Fact]
    public async Task RerunFromHistory_PrinterChangedDuringVerification_DoesNotQueueAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        Mock<IStoredGcodeIntegrityVerifier> verifier = new();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<GcodeFile>(), original.GcodeContentSha256!,
                _bytes.LongLength, It.IsAny<CancellationToken>()))
            .Returns(async (GcodeFile file, string digest, long? size, CancellationToken ct) =>
            {
                StoredGcodeIntegrityResult result = await CreateVerifier().VerifyAsync(file, digest, size, ct);
                (await db.PrintJobs.SingleAsync(ct)).AssignedPrinterId = null;
                await db.SaveChangesAsync(ct);
                return result;
            });
        PrintJobManagementService service = CreateService(db, verifier: verifier.Object);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);

        ValidationException error = await Assert.ThrowsAsync<ValidationException>(
            () => service.RerunFromHistoryAsync(original.Id, Operator, reviewed));
        Assert.Equal(PrinterUnavailable, error.Message);
        Assert.Equal(1, await db.PrintJobs.CountAsync());
        Assert.Empty(await db.QueueDispatchOutbox.ToListAsync());
    }

    [Theory]
    [InlineData("printer")]
    [InlineData("file")]
    [InlineData("job")]
    public async Task RerunFromHistory_SubmitDenied_DoesNotQueueAsync(string denied)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db, job =>
        {
            if (denied == "file")
            {
                job.AssignedPrinter = null;
            }
            else if (denied == "printer")
            {
                job.AssignedPrinter!.IsEnabled = false;
            }
        });
        PrintJobManagementService service = CreateService(db, denied);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);

        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.RerunFromHistoryAsync(original.Id, Operator, reviewed));
        Assert.Equal(1, await db.PrintJobs.CountAsync());
    }

    [Theory]
    [InlineData(true, "enabled")]
    [InlineData(false, "enabled")]
    [InlineData(true, "out of service")]
    [InlineData(false, "unassigned")]
    public async Task RerunFromHistory_CalibrationJobOrArtifact_DoesNotQueueAsync(bool classified, string target)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db, job =>
        {
            if (classified)
            {
                job.JobKind = JobKind.FilamentCalibration;
            }
            else
            {
                job.GcodeFile!.CalibrationAttemptId = Guid.NewGuid();
            }

            if (target == "unassigned")
            {
                job.AssignedPrinter = null;
            }
            else if (target == "out of service")
            {
                job.AssignedPrinter!.IsEnabled = false;
            }
        });
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);

        ValidationException error = await Assert.ThrowsAsync<ValidationException>(
            () => service.RerunFromHistoryAsync(original.Id, Operator, reviewed));
        Assert.Contains("Calibration jobs cannot be rerun", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, await db.PrintJobs.CountAsync());
    }

    [Fact]
    public async Task GetQueueHistory_ActiveJob_OmitsRerunIdentityAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob active = await SeedJobAsync(db, job => job.Status = PrintJobStatus.Queued);

        QueueHistoryEntryDto entry = (await CreateService(db).GetQueueHistoryAsync(statuses: ["queued"])).Entries.Single();

        Assert.Equal(active.Id.ToString(), entry.Id);
        Assert.Null(entry.RerunIdentity);
    }

    private static async Task<HistoryRerunIdentity> ReviewAsync(PrintJobManagementService service) =>
        Assert.IsType<HistoryRerunIdentity>((await service.GetQueueHistoryAsync()).Entries.Single().RerunIdentity)
            with
        { IntentId = Guid.NewGuid(), ActorId = Guid.Parse(Operator) };

    private string FilePath => Path.Join(_library.FullName, "prints", "stored.gcode");

    private static Printer NewPrinter()
    {
        Manufacturer maker = new() { Id = Guid.NewGuid(), Name = $"Maker-{Guid.NewGuid():N}" };
        return new Printer
        {
            Name = "History printer",
            ServerUrl = $"http://test-{Guid.NewGuid():N}.local",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            Manufacturer = maker,
            Model = new PrinterModel { Manufacturer = maker, Name = "History model" },
        };
    }

    private async Task<PrintJob> SeedJobAsync(AppDbContext db, Action<PrintJob>? configure = null)
    {
        _library.CreateSubdirectory("prints");
        await File.WriteAllBytesAsync(FilePath, _bytes);
        string digest = Convert.ToHexString(SHA256.HashData(_bytes));
        PrintJob job = new()
        {
            Id = Guid.NewGuid(),
            Name = "history-benchy.gcode",
            AssignedPrinter = NewPrinter(),
            GcodeContentSha256 = digest,
            GcodeFile = new GcodeFile
            {
                Name = "history-benchy.gcode",
                FileName = "stored.gcode",
                FilePath = "/prints",
                Folder = new FolderNode { Path = "/prints", FolderType = "gcode" },
                FileHash = digest.ToLowerInvariant(),
                FileSizeBytes = _bytes.LongLength,
            },
            Status = PrintJobStatus.Completed,
            Priority = (int)PrintJobPriority.Normal,
            CreatedAt = DateTime.UtcNow.AddHours(-2),
            UpdatedAt = DateTime.UtcNow.AddHours(-1),
            ActualStartTime = DateTime.UtcNow.AddHours(-2),
            ActualEndTime = DateTime.UtcNow.AddHours(-1),
        };
        configure?.Invoke(job);
        db.PrintJobs.Add(job);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return job;
    }

    private static async Task<SqliteConnection> OpenAsync()
    {
        SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<AppDbContext> CreateContextAsync(SqliteConnection connection, params IInterceptor[] interceptors)
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptors)
            .Options;
        AppDbContext db = new(options);
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    private StoredGcodeIntegrityVerifier CreateVerifier() =>
        new(Mock.Of<IStoragePathService>(paths => paths.GetGcodeStorageDirectory() == _library.FullName));

    private PrintJobManagementService CreateService(
        AppDbContext db, string? denied = null, IStoredGcodeIntegrityVerifier? verifier = null,
        IPrinterStatusCacheReader? statusCache = null, IDbOutboxSequenceAllocator? outbox = null,
        IPrintersService? printers = null, IDispatchClaimService? claims = null, Guid? hiddenJob = null,
        TimeProvider? timeProvider = null)
    {
        Mock<IQueueResourceAuthorizationService> access = new();
        access.Setup(a => a.CanActorAccessJobAsync(Operator, It.IsAny<Guid>(), PrinterGroupAccessLevel.Submit,
            It.IsAny<CancellationToken>())).ReturnsAsync((string _, Guid id, PrinterGroupAccessLevel _, CancellationToken _) =>
                denied != "job" && id != hiddenJob);
        access.Setup(a => a.CanActorAccessPrinterAsync(Operator, It.IsAny<Guid>(), PrinterGroupAccessLevel.Submit,
            It.IsAny<CancellationToken>())).ReturnsAsync(denied != "printer");
        access.Setup(a => a.CanActorAccessGcodeFileAsync(Operator, It.IsAny<Guid>(), PrinterGroupAccessLevel.Submit,
            It.IsAny<CancellationToken>())).ReturnsAsync(denied != "file");
        Mock<IClientProxy> clientProxy = new();
        clientProxy.Setup(proxy => proxy.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        Mock<IHubClients> clients = new();
        clients.Setup(value => value.Group(It.IsAny<string>())).Returns(clientProxy.Object);
        Mock<IHubContext<PrinterHub>> hub = new();
        hub.SetupGet(value => value.Clients).Returns(clients.Object);

        return new PrintJobManagementService(
            new EfPrintJobManagementRepository(db),
            NullLogger<PrintJobManagementService>.Instance,
            printers ?? Mock.Of<IPrintersService>(),
            Mock.Of<IStoragePathService>(paths => paths.GetGcodeStorageDirectory() == _library.FullName),
            hub.Object,
            Mock.Of<IStoredFileOperationsService>(),
            statusCache ?? Mock.Of<IPrinterStatusCacheReader>(),
            notificationService: Mock.Of<INotificationService>(),
            retryService: null,
            printerStatusRefreshService: null,
            jobCostCalculationService: Mock.Of<IJobCostCalculationService>(),
            cameraSnapshotService: Mock.Of<ICameraSnapshotService>(),
            serviceScopeFactory: Mock.Of<IServiceScopeFactory>(),
            timeProvider: timeProvider,
            dispatchClaimService: claims,
            appDbContext: db,
            outboxSequenceAllocator: outbox ?? new DbOutboxSequenceAllocator(),
            queuePositionAllocator: new QueuePositionAllocator(db),
            resourceAuthorization: access.Object,
            integrityVerifier: verifier ?? CreateVerifier(),
            dataProtectionProvider: _protection);
    }
}
