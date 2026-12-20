using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Printers;

public sealed class PrintControlVerifierTests : IDisposable
{
    private readonly Printer _printer = PclPrinter(Guid.NewGuid(), "http://192.0.2.10:8080/api/v1/devices/11111111-2222-4333-8444-555555555555");
    private readonly ManualClock _clock = new();
    private readonly Mock<IPrintersService> _printers = new();
    private readonly ServiceProvider _services;
    private readonly PrintControlVerifier _verifier;

    public PrintControlVerifierTests()
    {
        _printers
            .Setup(p => p.ReadControlCompletionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlCompletion.Pending);
        _services = new ServiceCollection().AddSingleton(_printers.Object).BuildServiceProvider();
        _verifier = new PrintControlVerifier(
            _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<PrintControlVerifier>.Instance, timeProvider: _clock);
    }

    private string Endpoint => PrintControlVerifier.EndpointFingerprint(_printer);

    public void Dispose()
    {
        _verifier.Dispose();
        _services.Dispose();
    }

    [Theory]
    [InlineData(BackendControlOperation.Pause, ObservedPrintActivity.Printing, ObservedPrintActivity.Paused)]
    [InlineData(BackendControlOperation.Resume, ObservedPrintActivity.Paused, ObservedPrintActivity.Printing)]
    [InlineData(BackendControlOperation.Cancel, ObservedPrintActivity.Printing, ObservedPrintActivity.Stopped)]
    [InlineData(BackendControlOperation.Abort, ObservedPrintActivity.Paused, ObservedPrintActivity.Stopped)]
    public void TransitionIntoTheRequestedStateAfterTheSend_CompletesTheCommand(
        BackendControlOperation operation, ObservedPrintActivity before, ObservedPrintActivity after)
    {
        _verifier.ObservePrinterActivity(_printer, before);
        Begin(operation, "cmd-1").Status.Should().Be(PrintControlVerificationStatus.Pending);

        _verifier.ObservePrinterActivity(_printer, after);

        PrintControlVerification found = Find("cmd-1");
        found.Status.Should().Be(PrintControlVerificationStatus.Completed);
        found.Reason.Should().Be(PrintControlVerificationReasons.PrinterStateObserved);
    }

    [Theory]
    [InlineData(BackendControlOperation.Pause, ObservedPrintActivity.Paused)]
    [InlineData(BackendControlOperation.Cancel, ObservedPrintActivity.Stopped)]
    [InlineData(BackendControlOperation.Resume, ObservedPrintActivity.Printing)]
    public void PrinterAlreadyInTheRequestedState_IsNeverCompletedByRepublishedState(
        BackendControlOperation operation, ObservedPrintActivity state)
    {
        _verifier.ObservePrinterActivity(_printer, state);
        Begin(operation, "cmd-1");

        _verifier.ObservePrinterActivity(_printer, state);
        _verifier.ObservePrinterActivity(_printer, state);
        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Pending);

        _clock.Advance(PrintControlVerifier.Window);
        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Unknown);
    }

    [Fact]
    public void UnknownPreSendState_RequiresAnObservedTransition()
    {
        Begin(BackendControlOperation.Pause, "cmd-1");

        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Paused);
        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Pending);

        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Printing);
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Paused);
        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Completed);
    }

    [Fact]
    public void ResumeThenPauseToggle_PauseIsNotCompletedUntilThePrinterActuallyResumesAndPausesAgain()
    {
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Paused);
        Begin(BackendControlOperation.Resume, "resume");
        Begin(BackendControlOperation.Pause, "pause");

        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Paused);
        Find("resume").Reason.Should().Be(PrintControlVerificationReasons.Superseded);
        Find("pause").Status.Should().Be(PrintControlVerificationStatus.Pending);

        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Printing);
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Paused);
        Find("pause").Status.Should().Be(PrintControlVerificationStatus.Completed);
    }

    [Fact]
    public void LateRefusal_OverridesAStateBasedCompletion()
    {
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Printing);
        Begin(BackendControlOperation.Pause, "cmd-1");
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Paused);
        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Completed);

        _verifier.ObserveCommandSettled(_printer, "cmd-1", BackendControlCompletion.Failed);

        PrintControlVerification failed = Find("cmd-1");
        failed.Status.Should().Be(PrintControlVerificationStatus.Failed);
        failed.Reason.Should().Be(PrintControlVerificationReasons.CommandFailed);
    }

    [Fact]
    public void LateAcknowledgement_IsRecordedAfterCompletion_AndCannotOverturnFailure()
    {
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Printing);
        Begin(BackendControlOperation.Pause, "done");
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Paused);
        _verifier.ObserveCommandSettled(_printer, "done", BackendControlCompletion.Completed);
        Find("done").Should().Match<PrintControlVerification>(v =>
            v.Status == PrintControlVerificationStatus.Completed && v.PrinterAccepted);

        Begin(BackendControlOperation.Resume, "refused");
        _verifier.ObserveCommandSettled(_printer, "refused", BackendControlCompletion.Failed);
        _verifier.ObserveCommandSettled(_printer, "refused", BackendControlCompletion.Completed);
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Printing);
        Find("refused").Should().Match<PrintControlVerification>(v =>
            v.Status == PrintControlVerificationStatus.Failed && !v.PrinterAccepted);
    }

    [Fact]
    public void ActivityPublishedBeforeTheSend_IsNotEvidence()
    {
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Printing);
        PrintControlEvidenceBaseline staleBaseline = _verifier.CaptureBaseline(_printer.Id, Endpoint);
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Paused);

        _verifier.Begin(_printer.Id, Endpoint, BackendControlOperation.Pause, "cmd-1", _verifier.CaptureBaseline(_printer.Id, Endpoint))!
            .Status.Should().Be(PrintControlVerificationStatus.Pending);
        staleBaseline.Activity.Should().Be(ObservedPrintActivity.Printing);
    }

    [Fact]
    public void EvidenceThatArrivesBeforeTheProviderReply_StillCounts()
    {
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Printing);
        PrintControlEvidenceBaseline baseline = _verifier.CaptureBaseline(_printer.Id, Endpoint);
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Paused);
        _verifier.ObserveCommandSettled(_printer, "cmd-1", BackendControlCompletion.Completed);

        PrintControlVerification begun = _verifier.Begin(_printer.Id, Endpoint, BackendControlOperation.Pause, "cmd-1", baseline)!;

        begun.Status.Should().Be(PrintControlVerificationStatus.Completed);
        begun.PrinterAccepted.Should().BeTrue();
    }

    [Fact]
    public void EarlyRepublishOfAnAlreadyReachedState_DoesNotCountBeforeTheReply()
    {
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Paused);
        PrintControlEvidenceBaseline baseline = _verifier.CaptureBaseline(_printer.Id, Endpoint);
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Paused);

        _verifier.Begin(_printer.Id, Endpoint, BackendControlOperation.Pause, "cmd-1", baseline)!
            .Status.Should().Be(PrintControlVerificationStatus.Pending);
    }

    [Fact]
    public void EvidenceFromAPreviousEndpoint_CannotChangeACommandSentToTheNewOne()
    {
        Printer stale = PclPrinter(_printer.Id, "http://192.0.2.99:8080/api/v1/devices/11111111-2222-4333-8444-555555555555");
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Printing);
        Begin(BackendControlOperation.Pause, "cmd-1");

        _verifier.ObservePrinterActivity(stale, ObservedPrintActivity.Paused);
        _verifier.ObserveCommandSettled(stale, "cmd-1", BackendControlCompletion.Failed);

        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Pending);
        _verifier.CaptureBaseline(_printer.Id, Endpoint).Activity.Should().BeNull("the stale endpoint replaced the history");
    }

    [Fact]
    public void NewerCommandOnTheSamePrinter_SupersedesTheUnconfirmedOne()
    {
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Printing);
        Begin(BackendControlOperation.Pause, "cmd-1");
        Begin(BackendControlOperation.Cancel, "cmd-2");

        PrintControlVerification superseded = Find("cmd-1");
        superseded.Status.Should().Be(PrintControlVerificationStatus.Unknown);
        superseded.Reason.Should().Be(PrintControlVerificationReasons.Superseded);

        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Paused);
        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Unknown);
        Find("cmd-2").Status.Should().Be(PrintControlVerificationStatus.Pending);
    }

    [Fact]
    public void CompletionAfterTheFirstCheck_IsStillConfirmed_WithExactlyOneRecordRead()
    {
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Paused);
        Begin(BackendControlOperation.Resume, "cmd-1");

        _clock.Advance(PrintControlVerifier.RecordCheckDelay);
        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Pending);

        _clock.Advance(TimeSpan.FromSeconds(30));
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Printing);
        _clock.Advance(PrintControlVerifier.Window);

        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Completed);
        _printers.Verify(
            p => p.ReadControlCompletionAsync(_printer.Id, "cmd-1", Endpoint, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void ExplicitFailureFromTheRecordRead_FailsTheCommand()
    {
        _printers
            .Setup(p => p.ReadControlCompletionAsync(_printer.Id, "cmd-1", Endpoint, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlCompletion.Failed);
        Begin(BackendControlOperation.Cancel, "cmd-1");

        _clock.Advance(PrintControlVerifier.RecordCheckDelay);

        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Failed);
    }

    [Theory]
    [InlineData(BackendControlCompletion.Completed)]
    [InlineData(BackendControlCompletion.Unknown)]
    [InlineData(BackendControlCompletion.Pending)]
    public void WithoutPhysicalEvidence_TheWindowEndsUnknown_NeverCompletedOrFailed(BackendControlCompletion record)
    {
        _printers
            .Setup(p => p.ReadControlCompletionAsync(_printer.Id, "cmd-1", Endpoint, It.IsAny<CancellationToken>()))
            .ReturnsAsync(record);
        _verifier.ObservePrinterActivity(_printer, ObservedPrintActivity.Printing);
        Begin(BackendControlOperation.Pause, "cmd-1");

        _clock.Advance(PrintControlVerifier.RecordCheckDelay);
        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Pending);
        _clock.Advance(PrintControlVerifier.Window);

        PrintControlVerification expired = Find("cmd-1");
        expired.Status.Should().Be(PrintControlVerificationStatus.Unknown);
        expired.Reason.Should().Be(PrintControlVerificationReasons.NotObserved);
        expired.PrinterAccepted.Should().Be(record == BackendControlCompletion.Completed);
    }

    [Fact]
    public void UntrackedOrForeignEndpointCommands_AreNotFound()
    {
        Begin(BackendControlOperation.Pause, "cmd-1");

        _verifier.Find(_printer.Id, "cmd-1", "ENDPOINT-B").Should().BeNull();
        _verifier.Find(_printer.Id, "cmd-2", Endpoint).Should().BeNull();
        _verifier.Begin(_printer.Id, Endpoint, BackendControlOperation.EmergencyStop, "cmd-3", default).Should().BeNull();
    }

    private static Printer PclPrinter(Guid id, string url) => new()
    {
        Id = id,
        Name = "Synthetic PCL",
        Backend = (int)PrinterBackend.PrusaConnectLocal,
        ServerUrl = url,
    };

    private PrintControlVerification Begin(BackendControlOperation operation, string commandId) =>
        _verifier.Begin(_printer.Id, Endpoint, operation, commandId, _verifier.CaptureBaseline(_printer.Id, Endpoint))!;

    private PrintControlVerification Find(string commandId) => _verifier.Find(_printer.Id, commandId, Endpoint)!;

    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ManualTimer timer = new(callback, state, _now + dueTime);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            _now += by;
            foreach (ManualTimer timer in _timers.Where(t => !t.Disposed && t.Due <= _now).ToList())
            {
                timer.Disposed = true;
                timer.Callback(timer.State);
            }
        }

        private sealed class ManualTimer(TimerCallback callback, object? state, DateTimeOffset due) : ITimer
        {
            public TimerCallback Callback { get; } = callback;

            public object? State { get; } = state;

            public DateTimeOffset Due { get; } = due;

            public bool Disposed { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period) => false;

            public void Dispose() => Disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
