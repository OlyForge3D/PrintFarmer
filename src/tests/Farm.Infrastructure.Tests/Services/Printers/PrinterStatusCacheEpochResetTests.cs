using Farm.Infrastructure.Services.Attention;
using Farm.Infrastructure.Services.Diagnostics;
using Farm.Infrastructure.Services.Printers;
using Microsoft.Extensions.Logging;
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
    public void UpdateStatus_CompletePrinterFileNameCleared_LogsResetWithOldAndNewFile()
    {
        var logger = new CapturingLogger();
        PrinterStatusCache cache = CreateCache(logger);
        var printerId = Guid.NewGuid();

        cache.UpdateStatus(new PrinterStatusDto(printerId, true, "Complete", JobName: "jobs/part.gcode"));
        cache.UpdateStatus(new PrinterStatusDto(printerId, true, "Complete"));

        logger.EpochResets.Select(entry => entry.Cause).Should().Equal(
            StateEpochResetCauses.NoSnapshot,
            StateEpochResetCauses.FileNameChange);
        logger.EpochResets[^1].Message.Should().Contain("file 'part.gcode' -> '(null)'");
        logger.EpochResets[^1].Level.Should().Be(LogLevel.Information);
    }

    [Fact]
    public void UpdateStatus_ResetOutsidePostPrintStates_DoesNotLog()
    {
        var logger = new CapturingLogger();
        PrinterStatusCache cache = CreateCache(logger);
        var printerId = Guid.NewGuid();

        cache.UpdateStatus(new PrinterStatusDto(printerId, true, "Printing", JobName: "a.gcode"));
        cache.UpdateStatus(new PrinterStatusDto(printerId, true, "Printing", JobName: "b.gcode"));
        cache.UpdateStatuses([new PrinterStatusDto(printerId, true, "Idle")]);

        logger.EpochResets.Should().BeEmpty();
    }

    [Fact]
    public void UpdateStatuses_LeavingComplete_LogsStateTextChange()
    {
        var logger = new CapturingLogger();
        PrinterStatusCache cache = CreateCache(logger);
        var printerId = Guid.NewGuid();

        cache.UpdateStatuses([new PrinterStatusDto(printerId, true, "Complete")]);
        cache.UpdateStatuses([new PrinterStatusDto(printerId, true, "Idle")]);

        logger.EpochResets.Select(entry => entry.Cause).Should().Equal(
            StateEpochResetCauses.NoSnapshot,
            StateEpochResetCauses.StateTextChange);
        logger.EpochResets[^1].Message.Should().Contain("state 'Complete' -> 'Idle'");
    }

    private static PrinterStatusCacheSnapshot Previous() =>
        new(
            new PrinterStatusDto(Guid.NewGuid(), true, "Complete") { FileName = "part.gcode" },
            PreviousObservedAtUtc,
            StateEpochStartedAtUtc: PreviousEpochStartedAtUtc);

    private static PrinterStatusCache CreateCache(ILogger<PrinterStatusCache> logger)
    {
        var broadcaster = new Mock<IAttentionBroadcaster>(MockBehavior.Loose);
        return new PrinterStatusCache(logger, new Mock<IDiagnosticChannelService>(MockBehavior.Loose).Object, broadcaster.Object);
    }

    private sealed record LogEntry(LogLevel Level, string Message, string? Cause);

    private sealed class CapturingLogger : ILogger<PrinterStatusCache>
    {
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> EpochResets =>
            [.. _entries.Where(entry => entry.Message.StartsWith("PrinterStateEpochReset", StringComparison.Ordinal))];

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
            string? cause = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.FirstOrDefault(pair => pair.Key == "StateEpochResetCause").Value as string
                : null;
            _entries.Add(new LogEntry(logLevel, formatter(state, exception), cause));
        }
    }
}
