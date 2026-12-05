using Farm.Backend.Plugin.Moonraker;
using Xunit;

namespace Farm.Backend.Plugins.Tests.Backends;

public sealed class MoonrakerSubscriptionReadbackTests
{
    [Theory]
    [InlineData("complete", "printing", "old.gcode", "new.gcode", 100d, null)]
    [InlineData("printing", "printing", "same.gcode", "same.gcode", 100d, 200d)]
    [InlineData("ready", "paused", "same.gcode", "same.gcode", null, null)]
    public void ResetLayerReadbacksForNewJob_JobChanges_ClearsPreviousCounters(
        string previousState,
        string incomingState,
        string previousJobName,
        string incomingJobName,
        double? previousStartTime,
        double? incomingStartTime)
    {
        var state = new PrinterState
        {
            State = previousState,
            JobName = previousJobName,
            ThumbnailJobStartTime = previousStartTime,
            CurrentLayer = 41,
            TotalLayers = 180,
        };

        MoonrakerSubscriptionService.ResetLayerReadbacksForNewJob(
            state,
            incomingState,
            incomingJobName,
            incomingStartTime);

        Assert.Null(state.CurrentLayer);
        Assert.Null(state.TotalLayers);
    }

    [Fact]
    public void ResetLayerReadbacksForNewJob_SameActiveJob_PreservesCounters()
    {
        var state = new PrinterState
        {
            State = "printing",
            JobName = "same.gcode",
            ThumbnailJobStartTime = 100,
            CurrentLayer = 41,
            TotalLayers = 180,
        };

        MoonrakerSubscriptionService.ResetLayerReadbacksForNewJob(
            state,
            "printing",
            "same.gcode",
            100);

        Assert.Equal(41, state.CurrentLayer);
        Assert.Equal(180, state.TotalLayers);
    }

    [Fact]
    public void ActiveJobElapsed_ExtrapolatesStoredTotalDurationToCurrentObservation()
    {
        DateTime observedAt = new(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var state = new PrinterState
        {
            State = "printing",
            JobName = "cube.gcode",
            ThumbnailJobStartTime = 100,
            ObservationStartedAtUtc = observedAt,
        };

        MoonrakerSubscriptionService.TrackActiveJobTotalDuration(state, null, null, null, 600);
        state.ObservationStartedAtUtc = observedAt.AddSeconds(15);

        Assert.Equal(615d, MoonrakerSubscriptionService.GetActiveJobElapsedSeconds(state));
    }

    [Theory]
    [InlineData("complete", null, null)]
    [InlineData(null, "other.gcode", null)]
    [InlineData(null, null, 250d)]
    public void ActiveJobElapsed_JobEndsOrChangesWithoutNewDuration_ClearsStoredDuration(
        string? incomingState,
        string? incomingJobName,
        double? incomingStartTime)
    {
        var state = new PrinterState
        {
            State = "printing",
            JobName = "cube.gcode",
            ThumbnailJobStartTime = 100,
            ObservationStartedAtUtc = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc),
        };
        MoonrakerSubscriptionService.TrackActiveJobTotalDuration(state, null, null, null, 600);

        MoonrakerSubscriptionService.TrackActiveJobTotalDuration(
            state,
            incomingState,
            incomingJobName,
            incomingStartTime,
            incomingTotalDurationSeconds: null);

        Assert.Null(MoonrakerSubscriptionService.GetActiveJobElapsedSeconds(state));
    }

    [Fact]
    public void ActiveJobElapsed_NotReportedWhenPrinterIsNotPrintingOrPaused()
    {
        var state = new PrinterState
        {
            State = "printing",
            JobName = "cube.gcode",
            ObservationStartedAtUtc = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc),
        };
        MoonrakerSubscriptionService.TrackActiveJobTotalDuration(state, null, null, null, 600);
        state.State = "standby";

        Assert.Null(MoonrakerSubscriptionService.GetActiveJobElapsedSeconds(state));
    }
}
