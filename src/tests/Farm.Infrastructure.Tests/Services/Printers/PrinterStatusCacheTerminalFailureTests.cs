using Farm.Infrastructure.Services.Diagnostics;
using Farm.Infrastructure.Services.Printers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Printers;

/// <summary>
/// Terminal-failure evidence lets orphan recovery fail a print whose stop write was lost
/// instead of crediting the normalized Complete/Idle state as a successful copy (#4140).
/// </summary>
public sealed class PrinterStatusCacheTerminalFailureTests
{
    private readonly Guid _printerId = Guid.NewGuid();
    private readonly PrinterStatusCache _cache = new(
        NullLogger<PrinterStatusCache>.Instance,
        new Mock<IDiagnosticChannelService>(MockBehavior.Loose).Object);

    [Theory]
    [InlineData("PRINTING")]
    [InlineData("PAUSED")]
    public void StopAfterActivePrint_RecordsRawStateAndJobName(string activeState)
    {
        Observe(activeState, "Printing", "part.gcode");
        Observe("STOPPED", "Complete", jobName: null);

        PrinterStatusCacheSnapshot snapshot = _cache.GetSnapshot(_printerId)!;
        snapshot.TerminalFailureState.Should().Be("STOPPED");
        snapshot.TerminalFailureObservedAtUtc.Should().Be(snapshot.UpdatedAtUtc);
        snapshot.TerminalFailureJobName.Should().Be("part.gcode");
    }

    [Fact]
    public void StopWithoutPrecedingPrint_RecordsNoEvidence()
    {
        Observe("IDLE", "Idle", jobName: null);
        Observe("STOPPED", "Complete", jobName: null);

        _cache.GetSnapshot(_printerId)!.TerminalFailureState.Should().BeNull();
    }

    [Fact]
    public void NormalizedErrorWithoutRawState_RecordsNoEvidence()
    {
        Observe(raw: null, state: "Printing", jobName: "part.gcode");
        Observe(raw: null, state: "Error", jobName: "part.gcode");

        _cache.GetSnapshot(_printerId)!.TerminalFailureState.Should().BeNull(
            "normalized Error can be a recoverable attention state on backends without raw states");
    }

    [Fact]
    public void StopAfterDisconnectDuringPrint_RecordsEvidence()
    {
        Observe("PRINTING", "Printing", "part.gcode");
        _cache.UpdateStatus(new PrinterStatusDto(_printerId, IsOnline: false, State: null));
        Observe("STOPPED", "Complete", "part.gcode");

        _cache.GetSnapshot(_printerId)!.TerminalFailureState.Should().Be("STOPPED");
    }

    [Fact]
    public void Evidence_SurvivesReadyAndOffline_AndClearsOnNextActivePrint()
    {
        Observe("PRINTING", "Printing", "part.gcode");
        Observe("STOPPED", "Complete", "part.gcode");
        DateTime observedAtUtc = _cache.GetSnapshot(_printerId)!.TerminalFailureObservedAtUtc!.Value;

        Observe("READY", "Idle", jobName: null);
        _cache.UpdateStatus(new PrinterStatusDto(_printerId, IsOnline: false, State: null));
        Observe("IDLE", "Idle", jobName: null);
        PrinterStatusCacheSnapshot retained = _cache.GetSnapshot(_printerId)!;
        retained.TerminalFailureState.Should().Be("STOPPED");
        retained.TerminalFailureObservedAtUtc.Should().Be(observedAtUtc);

        Observe("PRINTING", "Printing", "next.gcode");
        PrinterStatusCacheSnapshot cleared = _cache.GetSnapshot(_printerId)!;
        cleared.TerminalFailureState.Should().BeNull();
        cleared.TerminalFailureObservedAtUtc.Should().BeNull();
        cleared.TerminalFailureJobName.Should().BeNull();
    }

    [Fact]
    public void OrphanEvidence_IgnoredWhenObservedBeforeJobBecameActive()
    {
        DateTime observedAtUtc = DateTime.UtcNow.AddMinutes(-10);
        PrinterStatusCacheSnapshot snapshot = Snapshot("Idle", "STOPPED", observedAtUtc, "part.gcode");

        PrintJobCompletionService.TerminalFailureStateDuringJob(
                snapshot, "Idle", observedAtUtc.AddTicks(1), "part.gcode")
            .Should().BeNull();
        PrintJobCompletionService.TerminalFailureStateDuringJob(
                snapshot, "Idle", observedAtUtc, "part.gcode")
            .Should().Be("STOPPED");
    }

    [Fact]
    public void OrphanEvidence_RequiresMatchingIdentityWhenBothAreKnown()
    {
        DateTime observedAtUtc = DateTime.UtcNow;
        DateTime jobActive = observedAtUtc.AddMinutes(-10);

        PrintJobCompletionService.TerminalFailureStateDuringJob(
                Snapshot("Complete", "STOPPED", observedAtUtc, "usb/other.gcode"), "Complete", jobActive, "part.gcode")
            .Should().BeNull();
        PrintJobCompletionService.TerminalFailureStateDuringJob(
                Snapshot("Complete", "STOPPED", observedAtUtc, "usb/part.gcode"), "Complete", jobActive, "part.gcode")
            .Should().Be("STOPPED");
        PrintJobCompletionService.TerminalFailureStateDuringJob(
                Snapshot("Complete", "STOPPED", observedAtUtc, jobName: null), "Complete", jobActive, "part.gcode")
            .Should().Be("STOPPED", "an unnamed stop cannot be attributed elsewhere");
    }

    [Theory]
    [InlineData("Canceled")]
    [InlineData("cancelled")]
    [InlineData("error")]
    public void OrphanEvidence_AcceptsEveryRecordedTerminalSpelling(string terminalState)
    {
        DateTime observedAtUtc = DateTime.UtcNow;

        PrinterStateClassifier.IsPrintTerminatedState(terminalState).Should().BeTrue();
        PrintJobCompletionService.TerminalFailureStateDuringJob(
                Snapshot("Idle", terminalState, observedAtUtc, jobName: null), "Idle", observedAtUtc.AddMinutes(-10))
            .Should().Be(terminalState);
    }

    [Theory]
    [InlineData("STOPPED", true)]
    [InlineData(" stopped ", true)]
    [InlineData("Cancelled", true)]
    [InlineData("CANCELED", true)]
    [InlineData("Error", true)]
    [InlineData("Offline", false)]
    [InlineData("Complete", false)]
    [InlineData("FINISHED", false)]
    [InlineData("Idle", false)]
    [InlineData("Printing", false)]
    [InlineData("ATTENTION", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void IsPrintTerminatedState_OnlyMatchesTerminatedPrints(string? state, bool expected) =>
        PrinterStateClassifier.IsPrintTerminatedState(state).Should().Be(expected);

    [Fact]
    public void BatchUpdates_RecordRetainAndClearEvidence()
    {
        ObserveBatch("PRINTING", "Printing", "part.gcode");
        ObserveBatch("STOPPED", "Complete", "part.gcode");
        PrinterStatusCacheSnapshot stopped = _cache.GetSnapshot(_printerId)!;
        stopped.TerminalFailureState.Should().Be("STOPPED");
        stopped.TerminalFailureObservedAtUtc.Should().Be(stopped.UpdatedAtUtc);
        stopped.TerminalFailureJobName.Should().Be("part.gcode");

        ObserveBatch("READY", "Idle", jobName: null);
        PrinterStatusCacheSnapshot retained = _cache.GetSnapshot(_printerId)!;
        retained.TerminalFailureState.Should().Be("STOPPED");
        retained.TerminalFailureObservedAtUtc.Should().Be(stopped.TerminalFailureObservedAtUtc);
        retained.TerminalFailureJobName.Should().Be("part.gcode");

        ObserveBatch("PRINTING", "Printing", "next.gcode");
        _cache.GetSnapshot(_printerId)!.TerminalFailureState.Should().BeNull();
    }

    [Theory]
    [InlineData("BUSY")]
    [InlineData("PREPARING")]
    public void BusyPrintThenDisconnectThenStop_RecordsEvidence(string activeRaw)
    {
        Observe(activeRaw, "Printing", "part.gcode");
        _cache.UpdateStatus(new PrinterStatusDto(_printerId, IsOnline: false, State: null));
        Observe("STOPPED", "Complete", jobName: null);

        PrinterStatusCacheSnapshot snapshot = _cache.GetSnapshot(_printerId)!;
        snapshot.TerminalFailureState.Should().Be("STOPPED");
        snapshot.TerminalFailureJobName.Should().Be("part.gcode");
    }

    [Fact]
    public void StopOnReconnectCarryingNextPrintName_KeepsPrintActiveBeforeDisconnect()
    {
        Observe("PRINTING", "Printing", "a.gcode");
        _cache.UpdateStatus(new PrinterStatusDto(_printerId, IsOnline: false, State: null));
        Observe("STOPPED", "Complete", "b.gcode");

        _cache.GetSnapshot(_printerId)!.TerminalFailureJobName.Should().Be("a.gcode");
    }

    [Fact]
    public void NonPrintingBusyAfterStop_KeepsEvidence()
    {
        Observe("PRINTING", "Printing", "part.gcode");
        Observe("STOPPED", "Complete", "part.gcode");

        Observe("BUSY", "Printing", jobName: null);
        Observe("READY", "Idle", jobName: null);

        _cache.GetSnapshot(_printerId)!.TerminalFailureState.Should().Be("STOPPED");
    }

    [Fact]
    public void NormalizedPrintingWithoutRawStateAfterStop_KeepsEvidence()
    {
        Observe("PRINTING", "Printing", "part.gcode");
        Observe("STOPPED", "Complete", "part.gcode");
        _cache.ClearRawActivityState(_printerId);

        Observe(raw: null, state: "Printing", jobName: "part.gcode");
        Observe("READY", "Idle", jobName: null);

        _cache.GetSnapshot(_printerId)!.TerminalFailureState.Should().Be("STOPPED");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("part.gcode")]
    [InlineData(" PART.GCODE ")]
    public void BusyAfterFinishedPrint_ThenError_RecordsNoEvidence(string? busyJobName)
    {
        Observe("PRINTING", "Printing", "part.gcode");
        Observe("FINISHED", "Complete", "part.gcode");

        Observe("BUSY", "Printing", busyJobName);
        Observe("ERROR", "Error", busyJobName);
        Observe("READY", "Idle", jobName: null);

        _cache.GetSnapshot(_printerId)!.TerminalFailureState.Should().BeNull(
            "a non-printing operation after a successful print, even one still reporting the "
            + "finished job's stale name, must not fail that print");
    }

    [Fact]
    public void SecondStoppedPrintWithoutRawPrinting_ReplacesEarlierEvidence()
    {
        Observe("PRINTING", "Printing", "a.gcode");
        Observe("STOPPED", "Complete", "a.gcode");
        Observe("READY", "Idle", jobName: null);

        Observe("BUSY", "Printing", "b.gcode");
        Observe("STOPPED", "Complete", jobName: null);
        Observe("READY", "Idle", jobName: null);

        PrinterStatusCacheSnapshot snapshot = _cache.GetSnapshot(_printerId)!;
        snapshot.TerminalFailureState.Should().Be("STOPPED");
        snapshot.TerminalFailureJobName.Should().Be("b.gcode");
    }

    [Fact]
    public void BusyNamingNewJobAfterFinishedPrint_ThenStop_RecordsEvidence()
    {
        Observe("PRINTING", "Printing", "a.gcode");
        Observe("FINISHED", "Complete", "a.gcode");

        Observe("BUSY", "Printing", "b.gcode");
        Observe("STOPPED", "Complete", jobName: null);

        PrinterStatusCacheSnapshot snapshot = _cache.GetSnapshot(_printerId)!;
        snapshot.TerminalFailureState.Should().Be("STOPPED");
        snapshot.TerminalFailureJobName.Should().Be("b.gcode");
    }

    [Fact]
    public void BusyBeforeStop_CountsAsPrecedingPrint()
    {
        Observe("BUSY", "Printing", "part.gcode");
        Observe("STOPPED", "Complete", "part.gcode");

        _cache.GetSnapshot(_printerId)!.TerminalFailureState.Should().Be("STOPPED");
    }

    [Fact]
    public void StopCarryingNextPrintName_KeepsPrecedingActivePrintName()
    {
        Observe("PRINTING", "Printing", "a.gcode");
        Observe("STOPPED", "Complete", "b.gcode");

        _cache.GetSnapshot(_printerId)!.TerminalFailureJobName.Should().Be("a.gcode");
    }

    [Fact]
    public void OrphanEvidence_ShortFileNameAliasIsBoundByTimeOnly()
    {
        DateTime observedAtUtc = DateTime.UtcNow;

        PrintJobCompletionService.TerminalFailureStateDuringJob(
                Snapshot("Complete", "STOPPED", observedAtUtc, "usb/CABLE~1.GCO"),
                "Complete",
                observedAtUtc.AddMinutes(-10),
                "cable_holder_long_name.gcode")
            .Should().Be("STOPPED");
    }

    private void ObserveBatch(string raw, string state, string? jobName) =>
        _cache.UpdateStatuses(
        [
            new PrinterStatusDto(_printerId, IsOnline: true, State: state, JobName: jobName)
            {
                RawActivityState = raw,
            },
        ]);

    [Theory]
    [InlineData("BUSY", null)]
    [InlineData("BUSY", "2")]
    [InlineData("PREPARING", "2")]
    public void SameFileRetryWithNewRunId_ThenStop_RecordsEvidence(string retryRaw, string? stopRunId)
    {
        Observe("PRINTING", "Printing", "part.gcode", runId: "1");
        Observe("FINISHED", "Complete", "part.gcode", runId: "1");

        Observe(retryRaw, "Printing", "part.gcode", runId: "2");
        Observe("STOPPED", "Complete", "part.gcode", stopRunId);
        Observe("READY", "Idle", jobName: null);

        PrinterStatusCacheSnapshot snapshot = _cache.GetSnapshot(_printerId)!;
        snapshot.TerminalFailureState.Should().Be(
            "STOPPED",
            "a new PrusaLink job id is a new print run even when the file name repeats");
        snapshot.TerminalFailureJobName.Should().Be("part.gcode");
        snapshot.ActivePrintRunId.Should().Be("2");
    }

    [Theory]
    [InlineData("STOPPED")]
    [InlineData("ERROR")]
    public void BusyReportingFinishedRunId_ThenStop_RecordsNoEvidence(string terminalRaw)
    {
        Observe("PRINTING", "Printing", "part.gcode", runId: "1");
        Observe("FINISHED", "Complete", "part.gcode", runId: "1");

        Observe("BUSY", "Printing", "part.gcode", runId: "1");
        Observe(terminalRaw, terminalRaw == "ERROR" ? "Error" : "Complete", "part.gcode", runId: "1");
        Observe("READY", "Idle", jobName: null);

        _cache.GetSnapshot(_printerId)!.TerminalFailureState.Should().BeNull(
            "a BUSY still reporting the finished run's job id belongs to that completed print");
    }

    [Fact]
    public void BusyNamingOtherFileWithFinishedRunId_RecordsNoEvidence()
    {
        Observe("PRINTING", "Printing", "a.gcode", runId: "1");
        Observe("FINISHED", "Complete", "a.gcode", runId: "1");

        Observe("BUSY", "Printing", "b.gcode", runId: "1");
        Observe("STOPPED", "Complete", "b.gcode", runId: "1");

        _cache.GetSnapshot(_printerId)!.TerminalFailureState.Should().BeNull(
            "when both observations carry a run id, the run id rather than the file name decides");
    }

    [Fact]
    public void RunIdRetainedAcrossOfflineAndIdle()
    {
        Observe("PRINTING", "Printing", "part.gcode", runId: "7");
        _cache.UpdateStatus(new PrinterStatusDto(_printerId, IsOnline: false, State: "Offline"));
        _cache.GetSnapshot(_printerId)!.ActivePrintRunId.Should().Be("7");

        Observe("FINISHED", "Complete", "part.gcode", runId: "7");
        Observe("READY", "Idle", jobName: null);
        _cache.GetSnapshot(_printerId)!.ActivePrintRunId.Should().Be("7");
    }

    [Fact]
    public void FinishedRunSeenAfterOfflineGap_ThenStaleBusyError_RecordsNoEvidence()
    {
        Observe("PRINTING", "Printing", "part.gcode", runId: "1");
        _cache.UpdateStatus(new PrinterStatusDto(_printerId, IsOnline: false, State: "Offline"));

        // Run 2 of the same file printed and finished while the printer was unreachable.
        Observe("FINISHED", "Complete", "part.gcode", runId: "2");
        _cache.GetSnapshot(_printerId)!.ActivePrintRunId.Should().Be("2");

        Observe("BUSY", "Printing", "part.gcode", runId: "2");
        Observe("ERROR", "Error", "part.gcode", runId: "2");

        _cache.GetSnapshot(_printerId)!.TerminalFailureState.Should().BeNull(
            "a BUSY reporting the run already seen finished is not a new print");
    }

    [Theory]
    [InlineData("FINISHED", "Complete", "BUSY")]
    [InlineData("FINISHED", "Complete", "PREPARING")]
    public void TerminalObservationCarryingNextRunId_ThenNextRunStops_RecordsEvidence(
        string terminalRaw, string terminalState, string nextRaw)
    {
        Observe("PRINTING", "Printing", "part.gcode", runId: "1");

        // Status still reports run 1 ending while the separate job read already returns run 2.
        Observe(terminalRaw, terminalState, "part.gcode", runId: "2");
        _cache.GetSnapshot(_printerId)!.ActivePrintRunId.Should().Be("1");
        Observe("READY", "Idle", jobName: null);

        Observe(nextRaw, "Printing", "part.gcode", runId: "2");
        Observe("STOPPED", "Complete", "part.gcode", runId: "2");

        _cache.GetSnapshot(_printerId)!.TerminalFailureState.Should().Be("STOPPED",
            "run 2 began after run 1 ended, so its stop is evidence even though the terminal read carried its id");
    }

    private void Observe(string? raw, string state, string? jobName, string? runId = null) =>
        _cache.UpdateStatus(new PrinterStatusDto(_printerId, IsOnline: true, State: state, JobName: jobName)
        {
            RawActivityState = raw,
            ActiveJobRunId = runId,
        });

    private PrinterStatusCacheSnapshot Snapshot(
        string state,
        string terminalState,
        DateTime observedAtUtc,
        string? jobName) =>
        new(
            new PrinterStatusDto(_printerId, IsOnline: true, State: state),
            observedAtUtc,
            TerminalFailureState: terminalState,
            TerminalFailureObservedAtUtc: observedAtUtc,
            TerminalFailureJobName: jobName);
}
