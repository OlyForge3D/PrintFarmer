using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Attention;
using Farm.Infrastructure.Services.Diagnostics;
using Farm.Infrastructure.Services.Printers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Printers;

/// <summary>
/// Diagnostics for telemetry state-epoch resets, which fence post-print bed-clear confirmations:
/// each reset names its cause, the epoch value is unchanged, and only post-print states log.
/// </summary>
public sealed class PrinterStatusCacheEpochResetTests
{
    private static readonly DateTime PreviousObservedAtUtc = new(2026, 12, 30, 21, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime PreviousEpochStartedAtUtc = PreviousObservedAtUtc.AddMinutes(-10);

    public static TheoryData<string, bool, string, string?, double> ResetCases => new()
    {
        { StateEpochResetCauses.OfflineFlap, false, "Complete", "part.gcode", 5 },
        { StateEpochResetCauses.StateTextChange, true, "Idle", "part.gcode", 5 },
        { StateEpochResetCauses.FileNameChange, true, "Complete", null, 5 },
        { StateEpochResetCauses.OutOfOrder, true, "Complete", "part.gcode", -5 },
        { StateEpochResetCauses.PollGap, true, "Complete", "part.gcode", 121 },
    };

    [Theory]
    [MemberData(nameof(ResetCases))]
    public void StateEpochTransition_NamesTheResetCause(
        string expectedCause,
        bool online,
        string state,
        string? fileName,
        double secondsSincePrevious)
    {
        DateTime observedAtUtc = PreviousObservedAtUtc.AddSeconds(secondsSincePrevious);

        (DateTime epoch, string? cause) = PrinterStatusCache.StateEpochTransition(
            new PrinterStatusDto(Guid.NewGuid(), online, state) { FileName = fileName },
            Previous(),
            observedAtUtc);

        cause.Should().Be(expectedCause);
        epoch.Should().Be(observedAtUtc, "a reset epoch starts at the new observation");
    }

    [Fact]
    public void StateEpochTransition_UnchangedState_KeepsEpochWithoutCause()
    {
        (DateTime epoch, string? cause) = PrinterStatusCache.StateEpochTransition(
            new PrinterStatusDto(Guid.NewGuid(), true, " complete ") { FileName = "part.gcode" },
            Previous(),
            PreviousObservedAtUtc.AddSeconds(30));

        cause.Should().BeNull();
        epoch.Should().Be(PreviousEpochStartedAtUtc);
    }

    [Fact]
    public void StateEpochTransition_NoPreviousEpoch_IsNoSnapshot()
    {
        (DateTime epoch, string? cause) = PrinterStatusCache.StateEpochTransition(
            new PrinterStatusDto(Guid.NewGuid(), true, "Complete"),
            previous: null,
            PreviousObservedAtUtc);

        cause.Should().Be(StateEpochResetCauses.NoSnapshot);
        epoch.Should().Be(PreviousObservedAtUtc);
    }


    [Fact]
    public void StateEpochTransition_PreviousWithoutEpoch_IsNoPreviousEpoch()
    {
        var previous = new PrinterStatusCacheSnapshot(
            new PrinterStatusDto(Guid.NewGuid(), true, "Complete"),
            PreviousObservedAtUtc);

        (DateTime epoch, string? cause) = PrinterStatusCache.StateEpochTransition(
            new PrinterStatusDto(Guid.NewGuid(), true, "Complete"),
            previous,
            PreviousObservedAtUtc.AddSeconds(5));

        cause.Should().Be(StateEpochResetCauses.NoPreviousEpoch);
        epoch.Should().Be(PreviousObservedAtUtc.AddSeconds(5));
    }

    [Fact]
    public void UpdateStatus_CompletePrinterFileNameCleared_PublishesResetWithOldAndNewFile()
    {
        var sink = new CapturingSink();
        PrinterStatusCache cache = CreateCache(sink);
        var printerId = Guid.NewGuid();

        cache.UpdateStatus(new PrinterStatusDto(printerId, true, "Complete", JobName: "jobs/part.gcode"));
        cache.UpdateStatus(new PrinterStatusDto(printerId, true, "Complete"));

        sink.Resets.Select(reset => reset.Cause).Should().Equal(
            StateEpochResetCauses.NoSnapshot,
            StateEpochResetCauses.FileNameChange);
        sink.Resets[^1].PreviousFileName.Should().Be("part.gcode");
        sink.Resets[^1].NewFileName.Should().BeNull();
        sink.Resets[^1].PrinterId.Should().Be(printerId);
    }

    [Fact]
    public void UpdateStatus_ResetOutsidePostPrintStates_DoesNotPublish()
    {
        var sink = new CapturingSink();
        PrinterStatusCache cache = CreateCache(sink);
        var printerId = Guid.NewGuid();

        cache.UpdateStatus(new PrinterStatusDto(printerId, true, "Printing", JobName: "a.gcode"));
        cache.UpdateStatus(new PrinterStatusDto(printerId, true, "Printing", JobName: "b.gcode"));
        cache.UpdateStatuses([new PrinterStatusDto(printerId, true, "Idle")]);

        sink.Resets.Should().BeEmpty();
    }

    [Fact]
    public void UpdateStatuses_LeavingComplete_PublishesStateTextChange()
    {
        var sink = new CapturingSink();
        PrinterStatusCache cache = CreateCache(sink);
        var printerId = Guid.NewGuid();

        cache.UpdateStatuses([new PrinterStatusDto(printerId, true, "Complete")]);
        cache.UpdateStatuses([new PrinterStatusDto(printerId, true, "Idle")]);

        sink.Resets.Select(reset => reset.Cause).Should().Equal(
            StateEpochResetCauses.NoSnapshot,
            StateEpochResetCauses.StateTextChange);
        sink.Resets[^1].PreviousState.Should().Be("Complete");
        sink.Resets[^1].NewState.Should().Be("Idle");
    }

    [Fact]
    public void ResetLogger_RateLimitsPerPrinterAndCause_AndCountsSuppressed()
    {
        var time = new ManualTimeProvider(PreviousObservedAtUtc);
        using var resetLogger = new PrinterStateEpochResetLogger(
            new Mock<IServiceScopeFactory>().Object,
            NullLogger<PrinterStateEpochResetLogger>.Instance,
            time);
        var printerId = Guid.NewGuid();

        resetLogger.Publish(Reset(printerId, StateEpochResetCauses.PollGap));
        resetLogger.Publish(Reset(printerId, StateEpochResetCauses.PollGap));
        resetLogger.Publish(Reset(printerId, StateEpochResetCauses.PollGap));
        resetLogger.Publish(Reset(printerId, StateEpochResetCauses.OfflineFlap));
        time.Now = time.Now + PrinterStateEpochResetLogger.RateLimitWindow;
        resetLogger.Publish(Reset(printerId, StateEpochResetCauses.PollGap));

        var drained = new List<(string Cause, int Suppressed)>();
        while (resetLogger.TryDequeue(out PrinterStateEpochResetEvent reset, out int suppressed))
        {
            drained.Add((reset.Cause, suppressed));
        }

        drained.Should().Equal(
            (StateEpochResetCauses.PollGap, 0),
            (StateEpochResetCauses.OfflineFlap, 0),
            (StateEpochResetCauses.PollGap, 2));
    }

    [Fact]
    public void ResetLogger_ManyUniqueTransitionsWithinWindow_StayWithinHardCap()
    {
        var time = new ManualTimeProvider(PreviousObservedAtUtc);
        using var resetLogger = new PrinterStateEpochResetLogger(
            new Mock<IServiceScopeFactory>().Object,
            NullLogger<PrinterStateEpochResetLogger>.Instance,
            time);
        var printerId = Guid.NewGuid();
        int total = PrinterStateEpochResetLogger.MaxRateEntries + 100;

        for (int index = 0; index < total; index++)
        {
            time.Now = PreviousObservedAtUtc.AddMilliseconds(index);
            resetLogger.Publish(FileChange(printerId, $"{index}.gcode", $"{index + 1}.gcode"));
        }

        resetLogger.RateEntryCount.Should().Be(PrinterStateEpochResetLogger.MaxRateEntries);
        PrinterStateEpochResetEvent? last = null;
        while (resetLogger.TryDequeue(out PrinterStateEpochResetEvent reset, out _))
        {
            last = reset;
        }

        last!.NewFileName.Should().Be($"{total}.gcode", "new distinct transitions are still logged at the cap");
    }

    [Fact]
    public void ResetLogger_DistinctFileChanges_AreAllLogged_IdenticalRepeatIsSuppressed()
    {
        var time = new ManualTimeProvider(PreviousObservedAtUtc);
        using var resetLogger = new PrinterStateEpochResetLogger(
            new Mock<IServiceScopeFactory>().Object,
            NullLogger<PrinterStateEpochResetLogger>.Instance,
            time);
        var printerId = Guid.NewGuid();

        resetLogger.Publish(FileChange(printerId, "a.gcode", "b.gcode"));
        resetLogger.Publish(FileChange(printerId, "b.gcode", "c.gcode"));
        resetLogger.Publish(FileChange(printerId, "b.gcode", "c.gcode"));

        var drained = new List<(string? From, string? To)>();
        while (resetLogger.TryDequeue(out PrinterStateEpochResetEvent reset, out _))
        {
            drained.Add((reset.PreviousFileName, reset.NewFileName));
        }

        drained.Should().Equal(("a.gcode", "b.gcode"), ("b.gcode", "c.gcode"));
    }

    [Fact]
    public void ResetLogger_LeavingCompleteRightAfterEnteringIt_IsNotSuppressed()
    {
        var time = new ManualTimeProvider(PreviousObservedAtUtc);
        using var resetLogger = new PrinterStateEpochResetLogger(
            new Mock<IServiceScopeFactory>().Object,
            NullLogger<PrinterStateEpochResetLogger>.Instance,
            time);
        PrinterStatusCache cache = CreateCache(resetLogger);
        var printerId = Guid.NewGuid();

        cache.UpdateStatus(new PrinterStatusDto(printerId, true, "Printing", JobName: "part.gcode"));
        cache.UpdateStatus(new PrinterStatusDto(printerId, true, "Complete", JobName: "part.gcode"));
        cache.UpdateStatus(new PrinterStatusDto(printerId, true, "Idle", JobName: "part.gcode"));
        cache.UpdateStatus(new PrinterStatusDto(printerId, true, "Complete", JobName: "part.gcode"));

        var drained = new List<PrinterStateEpochResetEvent>();
        while (resetLogger.TryDequeue(out PrinterStateEpochResetEvent reset, out _))
        {
            drained.Add(reset);
        }

        drained.Select(reset => (reset.Cause, reset.PreviousState, reset.NewState)).Should().Equal(
            (StateEpochResetCauses.StateTextChange, "Printing", "Complete"),
            (StateEpochResetCauses.StateTextChange, "Complete", "Idle"),
            (StateEpochResetCauses.StateTextChange, "Idle", "Complete"));
    }

    [Fact]
    public async Task ResetLogger_LogsCauseWithPrinterBackendAndModel()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(connection));
        using ServiceProvider provider = services.BuildServiceProvider();
        Guid printerId;
        using (IServiceScope scope = provider.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Database.EnsureCreated();
            Manufacturer manufacturer = new() { Id = Guid.NewGuid(), Name = "Prusa" };
            PrinterModel model = new() { Id = Guid.NewGuid(), Name = "Core One L", ManufacturerId = manufacturer.Id };
            Printer printer = new()
            {
                Id = Guid.NewGuid(),
                Name = "core-one-l",
                ServerUrl = "http://core-one-l.local",
                BackendPort = 80,
                Backend = (int)PrinterBackend.PrusaConnectLocal,
                ManufacturerId = manufacturer.Id,
                ModelId = model.Id,
            };
            db.AddRange(manufacturer, model, printer);
            await db.SaveChangesAsync();
            printerId = printer.Id;
        }

        var logger = new CapturingLogger<PrinterStateEpochResetLogger>();
        using var resetLogger = new PrinterStateEpochResetLogger(
            provider.GetRequiredService<IServiceScopeFactory>(),
            logger);

        await resetLogger.LogAsync(Reset(printerId, StateEpochResetCauses.PollGap), 3, CancellationToken.None);

        IReadOnlyDictionary<string, object?> fields = logger.Entries.Single().Fields;
        logger.Entries.Single().Level.Should().Be(LogLevel.Information);
        fields["StateEpochResetCause"].Should().Be(StateEpochResetCauses.PollGap);
        fields["PrinterBackend"].Should().Be(PrinterBackend.PrusaConnectLocal);
        fields["PrinterModel"].Should().Be("Core One L");
        fields["PrinterName"].Should().Be("core-one-l");
        fields["ObservationGapSeconds"].Should().Be(121d);
        fields["SuppressedResetCount"].Should().Be(3);
    }

    private static PrinterStateEpochResetEvent FileChange(Guid printerId, string from, string to) =>
        Reset(printerId, StateEpochResetCauses.FileNameChange) with { PreviousFileName = from, NewFileName = to };

    private static PrinterStateEpochResetEvent Reset(Guid printerId, string cause) =>
        new(
            printerId,
            cause,
            PreviousObservedAtUtc,
            PreviousOnline: true,
            NewOnline: true,
            PreviousState: "Complete",
            NewState: "Complete",
            PreviousRawState: null,
            NewRawState: null,
            PreviousFileName: "part.gcode",
            NewFileName: "part.gcode",
            ObservationGapSeconds: 121,
            PreviousEpochStartedAtUtc: PreviousEpochStartedAtUtc);

    private static PrinterStatusCacheSnapshot Previous() =>
        new(
            new PrinterStatusDto(Guid.NewGuid(), true, "Complete") { FileName = "part.gcode" },
            PreviousObservedAtUtc,
            StateEpochStartedAtUtc: PreviousEpochStartedAtUtc);

    private static PrinterStatusCache CreateCache(IPrinterStateEpochResetSink sink)
    {
        var broadcaster = new Mock<IAttentionBroadcaster>(MockBehavior.Loose);
        return new PrinterStatusCache(
            NullLogger<PrinterStatusCache>.Instance,
            new Mock<IDiagnosticChannelService>(MockBehavior.Loose).Object,
            broadcaster.Object,
            epochResetSink: sink);
    }

    private sealed class CapturingSink : IPrinterStateEpochResetSink
    {
        public List<PrinterStateEpochResetEvent> Resets { get; } = [];

        public void Publish(PrinterStateEpochResetEvent reset) => Resets.Add(reset);
    }

    private sealed class ManualTimeProvider(DateTime now) : TimeProvider
    {
        public DateTime Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }
}

internal sealed record CapturedLogEntry(LogLevel Level, string Message, IReadOnlyDictionary<string, object?> Fields, Exception? Exception);

/// <summary>Captures log entries with their structured fields.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly List<CapturedLogEntry> _entries = [];

    public IReadOnlyList<CapturedLogEntry> Entries
    {
        get
        {
            lock (_entries)
            {
                return [.. _entries];
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        Dictionary<string, object?> fields = state is IEnumerable<KeyValuePair<string, object?>> values
            ? values.ToDictionary(pair => pair.Key, pair => pair.Value)
            : [];
        lock (_entries)
        {
            _entries.Add(new CapturedLogEntry(logLevel, formatter(state, exception), fields, exception));
        }
    }
}
