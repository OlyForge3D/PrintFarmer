using Farm.Infrastructure.Services.Printers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Printers;

public sealed class PrintControlVerifierTests : IDisposable
{
    private const string Endpoint = "ENDPOINT-A";
    private readonly Guid _printerId = Guid.NewGuid();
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

    public void Dispose()
    {
        _verifier.Dispose();
        _services.Dispose();
    }

    [Theory]
    [InlineData(BackendControlOperation.Pause, ObservedPrintActivity.Paused)]
    [InlineData(BackendControlOperation.Resume, ObservedPrintActivity.Printing)]
    [InlineData(BackendControlOperation.Cancel, ObservedPrintActivity.Stopped)]
    [InlineData(BackendControlOperation.Abort, ObservedPrintActivity.Stopped)]
    public void MatchingActivityAfterTheSend_CompletesTheCommand(BackendControlOperation operation, ObservedPrintActivity activity)
    {
        Begin(operation, "cmd-1").Status.Should().Be(PrintControlVerificationStatus.Pending);

        _verifier.ObservePrinterActivity(_printerId, activity);

        PrintControlVerification found = Find("cmd-1");
        found.Status.Should().Be(PrintControlVerificationStatus.Completed);
        found.Reason.Should().Be(PrintControlVerificationReasons.PrinterStateObserved);
    }

    [Fact]
    public void NonMatchingOrOtherPrinterActivity_LeavesThePausePending()
    {
        Begin(BackendControlOperation.Pause, "cmd-1");

        _verifier.ObservePrinterActivity(_printerId, ObservedPrintActivity.Printing);
        _verifier.ObservePrinterActivity(_printerId, ObservedPrintActivity.Stopped);
        _verifier.ObservePrinterActivity(Guid.NewGuid(), ObservedPrintActivity.Paused);

        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Pending);
    }

    [Fact]
    public void ActivityPublishedBeforeTheSend_IsNotEvidence()
    {
        _verifier.ObservePrinterActivity(_printerId, ObservedPrintActivity.Paused);

        Begin(BackendControlOperation.Pause, "cmd-1").Status.Should().Be(PrintControlVerificationStatus.Pending);
    }

    [Fact]
    public void EvidenceThatArrivesBeforeTheProviderReply_StillCounts()
    {
        long since = _verifier.EvidenceSequence;
        _verifier.ObservePrinterActivity(_printerId, ObservedPrintActivity.Paused);
        _verifier.ObserveCommandSettled(_printerId, "cmd-1", BackendControlCompletion.Completed);

        PrintControlVerification begun = _verifier.Begin(_printerId, Endpoint, BackendControlOperation.Pause, "cmd-1", since)!;

        begun.Status.Should().Be(PrintControlVerificationStatus.Completed);
        begun.PrinterAccepted.Should().BeTrue();
    }

    [Fact]
    public void NewerCommandOnTheSamePrinter_SupersedesTheUnconfirmedOne()
    {
        Begin(BackendControlOperation.Pause, "cmd-1");
        Begin(BackendControlOperation.Resume, "cmd-2");

        PrintControlVerification superseded = Find("cmd-1");
        superseded.Status.Should().Be(PrintControlVerificationStatus.Unknown);
        superseded.Reason.Should().Be(PrintControlVerificationReasons.Superseded);

        // A late pause frame belongs to the superseded command and does not confirm the resume.
        _verifier.ObservePrinterActivity(_printerId, ObservedPrintActivity.Paused);
        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Unknown);
        Find("cmd-2").Status.Should().Be(PrintControlVerificationStatus.Pending);
    }

    [Fact]
    public void CompletionAfterTheFirstCheck_IsStillConfirmed_WithExactlyOneRecordRead()
    {
        Begin(BackendControlOperation.Resume, "cmd-1");

        _clock.Advance(PrintControlVerifier.RecordCheckDelay);
        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Pending);

        _clock.Advance(TimeSpan.FromSeconds(30));
        _verifier.ObservePrinterActivity(_printerId, ObservedPrintActivity.Printing);
        _clock.Advance(PrintControlVerifier.Window);

        Find("cmd-1").Status.Should().Be(PrintControlVerificationStatus.Completed);
        _printers.Verify(
            p => p.ReadControlCompletionAsync(_printerId, "cmd-1", Endpoint, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void ExplicitFailureFromTheSettledEvent_FailsTheCommand_AndLaterActivityCannotOverturnIt()
    {
        Begin(BackendControlOperation.Pause, "cmd-1");

        _verifier.ObserveCommandSettled(_printerId, "cmd-1", BackendControlCompletion.Failed);
        _verifier.ObservePrinterActivity(_printerId, ObservedPrintActivity.Paused);

        PrintControlVerification failed = Find("cmd-1");
        failed.Status.Should().Be(PrintControlVerificationStatus.Failed);
        failed.Reason.Should().Be(PrintControlVerificationReasons.CommandFailed);
    }

    [Fact]
    public void ExplicitFailureFromTheRecordRead_FailsTheCommand()
    {
        _printers
            .Setup(p => p.ReadControlCompletionAsync(_printerId, "cmd-1", Endpoint, It.IsAny<CancellationToken>()))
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
            .Setup(p => p.ReadControlCompletionAsync(_printerId, "cmd-1", Endpoint, It.IsAny<CancellationToken>()))
            .ReturnsAsync(record);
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

        _verifier.Find(_printerId, "cmd-1", "ENDPOINT-B").Should().BeNull();
        _verifier.Find(_printerId, "cmd-2", Endpoint).Should().BeNull();
        _verifier.Begin(_printerId, Endpoint, BackendControlOperation.EmergencyStop, "cmd-3", 0).Should().BeNull();
    }

    private PrintControlVerification Begin(BackendControlOperation operation, string commandId) =>
        _verifier.Begin(_printerId, Endpoint, operation, commandId, _verifier.EvidenceSequence)!;

    private PrintControlVerification Find(string commandId) => _verifier.Find(_printerId, commandId, Endpoint)!;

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
