using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.PrusaConnectLocal;
using Farm.Infrastructure.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Printers.PrusaConnectLocal;

/// <summary>
/// Manual resolution of Prusa Connect Local devices (issue #4272): switching an existing printer to a device in
/// place, adding a device as a new printer, and undoing a switch. All fixtures are synthetic; nothing contacts a
/// printer or server.
/// </summary>
public sealed class PrusaConnectLocalDeviceResolutionServiceTests : IDisposable
{
    private const string Origin = "http://192.0.2.10:8080";
    private const string Actor = "admin-subject";
    private static readonly Guid DeviceId = Guid.Parse("11111111-2222-4333-8444-555555555555");

    private readonly AppDbContext _db = AppDbTestHelpers.CreateSqliteInMemoryDb();
    private readonly FakeProtector _protector = new();
    private readonly Mock<IPrinterMonitoringReader> _monitoring = new();
    private readonly Mock<IPrusaConnectLocalPrinterEnroller> _enroller = new();
    private readonly Mock<IPrinterCacheInvalidator> _invalidator = new();
    private readonly Mock<IPrinterBackendCapabilitiesService> _capabilities = new();
    private readonly RecordingNotifier _membership = new();
    private readonly RecordingCameraTrigger _cameras = new();
    private Guid _manufacturerId;

    public PrusaConnectLocalDeviceResolutionServiceTests() =>
        _ = _monitoring
            .Setup(m => m.GetPrintersWithActiveWorkAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .Returns(async (IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
            {
                HashSet<Guid> busy = [];
                foreach (Guid id in ids)
                {
                    if (await _monitoring.Object.HasActiveWorkAsync(id, ct))
                    {
                        _ = busy.Add(id);
                    }
                }

                return (IReadOnlySet<Guid>)busy;
            });

    public void Dispose()
    {
        _db.Database.CloseConnection();
        _db.Dispose();
    }

    [Fact]
    public async Task Resolve_SwitchesPrusaLinkPrinterInPlace_KeepingItsIdentity()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer printer = await AddPrinterAsync("col1", PrinterBackend.PrusaLink, "Prusa CORE One L", enabled: false);
        long revisionBefore = printer.ConfigurationRevision;

        PrusaConnectLocalResolutionResult result = await CreateService().ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);

        result.Error.Should().BeNull("an out-of-service printer is not busy");
        result.Device!.State.Should().Be(PrusaConnectLocalDeviceState.Enrolled);
        result.Device.PrinterId.Should().Be(printer.Id);
        result.Device.CanUndoResolution.Should().BeTrue();
        Printer stored = await _db.Printers.AsNoTracking().SingleAsync();
        stored.Id.Should().Be(printer.Id);
        stored.Backend.Should().Be((int)PrinterBackend.PrusaConnectLocal);
        stored.ServerUrl.Should().Be(PrusaConnectLocalDeviceUrl.Build(new Uri(Origin), DeviceId));
        stored.BackendPort.Should().Be(8080);
        stored.FrontendPort.Should().BeNull("PrusaLink's web UI port does not address Prusa Connect Local");
        stored.FrontendUrl.Should().Be($"http://192.0.2.10:8080/printers/{DeviceId}");
        stored.ApiKey.Should().Be("protected:server-key");
        stored.Username.Should().BeNull();
        stored.Password.Should().BeNull();
        stored.ConfigurationRevision.Should().BeGreaterThan(revisionBefore, "cached clients and dispatch claims must see a new configuration");
        stored.BackendVersion.Should().BeNull("the reported version belonged to PrusaLink");
        stored.BackendApiVersion.Should().BeNull();
        _capabilities.Verify(c => c.InvalidateVerifiedSafety(printer.Id), Times.Once);
        PrusaConnectLocalDevice ledger = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        ledger.ResolvedBy.Should().Be(Actor);
        ledger.ResolvedAtUtc.Should().NotBeNull();
        ledger.RollbackSnapshot.Should().StartWith("protected:", "the earlier credentials must stay protected");
        _invalidator.Verify(i => i.Invalidate(printer.Id), Times.Once);
        _membership.Calls.Should().Be(0, "a switch keeps the printer's identity, so queue membership is unchanged");
        _cameras.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("http://192.0.2.10:8080", 8080, null, "http://192.0.2.10:8080/printers/")]
    [InlineData("http://192.0.2.10:8080", 8080, 80, "http://192.0.2.10:8080/printers/")]
    [InlineData("https://pcl.example.test", 443, null, "https://pcl.example.test/printers/")]
    [InlineData("https://pcl.example.test:8443", 8443, 80, "https://pcl.example.test:8443/printers/")]
    public void FrontendUrl_OfPrusaConnectLocalPrinter_IsTheServersPrinterPage(
        string origin, int backendPort, int? frontendPort, string expectedPrefix)
    {
        // Shape written by auto-enrolment and by a switch; a stale PrusaLink port must not redirect it.
        Printer printer = new()
        {
            Backend = (int)PrinterBackend.PrusaConnectLocal,
            ServerUrl = PrusaConnectLocalDeviceUrl.Build(new Uri(origin), DeviceId),
            BackendPort = backendPort,
            FrontendPort = frontendPort,
        };

        printer.FrontendUrl.Should().Be(expectedPrefix + DeviceId.ToString("D"));
    }

    [Fact]
    public async Task Undo_RestoresTheEarlierConnection_AndTheDeviceNeedsResolutionAgain()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer printer = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");
        _ = await CreateService().ResolveAsync(server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);

        PrusaConnectLocalResolutionResult result = await CreateService().UndoAsync(server.Id, device.Id, Actor, default);

        result.Error.Should().BeNull();
        result.Device!.State.Should().Be(PrusaConnectLocalDeviceState.IdentityUnverified);
        result.Device.ConflictPrinterId.Should().Be(printer.Id);
        result.Device.CanUndoResolution.Should().BeFalse();
        Printer stored = await _db.Printers.AsNoTracking().SingleAsync();
        stored.Backend.Should().Be((int)PrinterBackend.PrusaLink);
        stored.ServerUrl.Should().Be(printer.ServerUrl);
        stored.OriginalServerUrl.Should().Be(printer.OriginalServerUrl);
        stored.BackendPort.Should().Be(80);
        stored.FrontendPort.Should().Be(80);
        stored.ApiKey.Should().Be(printer.ApiKey);
        stored.Username.Should().Be("maker");
        stored.Password.Should().Be(printer.Password);
        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync()).RollbackSnapshot.Should().BeNull();
    }

    [Fact]
    public async Task Resolve_BusyPrinter_IsRefusedByNameAndChangesNothing()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer printer = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");
        _ = _monitoring.Setup(m => m.HasActiveWorkAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        PrusaConnectLocalResolutionResult result = await CreateService().ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);

        result.Error.Should().Contain("\"col1\"").And.NotContain(printer.Id.ToString());
        (await _db.Printers.AsNoTracking().SingleAsync()).Backend.Should().Be((int)PrinterBackend.PrusaLink);
        PrusaConnectLocalDevice ledger = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        ledger.State.Should().Be(PrusaConnectLocalDeviceState.IdentityUnverified);
        ledger.RollbackSnapshot.Should().BeNull();
        _invalidator.Verify(i => i.Invalidate(It.IsAny<Guid>()), Times.Never);
    }

    [Theory]
    [InlineData(DispatchAttemptOutcome.InProgress, false)]
    [InlineData(DispatchAttemptOutcome.Unknown, false)]
    [InlineData(DispatchAttemptOutcome.Rejected, true)]
    public async Task Resolve_UnresolvedPrintStart_IsRefused(DispatchAttemptOutcome outcome, bool requiresReconciliation)
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer printer = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");
        _ = _db.QueueDispatchAttempts.Add(new QueueDispatchAttempt
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            AttemptNumber = 1,
            ClaimedAtUtc = DateTime.UtcNow,
            Outcome = outcome,
            RequiresReconciliation = requiresReconciliation,
        });
        _ = await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        PrusaConnectLocalResolutionResult result = await CreateService().ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);

        result.Error.Should().Contain("\"col1\"");
        (await _db.Printers.AsNoTracking().SingleAsync()).Backend.Should().Be((int)PrinterBackend.PrusaLink);
    }

    [Fact]
    public async Task Undo_BusyPrinter_IsRefused()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer printer = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");
        _ = await CreateService().ResolveAsync(server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);
        _ = _monitoring.Setup(m => m.HasActiveWorkAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        PrusaConnectLocalResolutionResult result = await CreateService().UndoAsync(server.Id, device.Id, Actor, default);

        result.Error.Should().Contain("\"col1\"");
        (await _db.Printers.AsNoTracking().SingleAsync()).Backend.Should().Be((int)PrinterBackend.PrusaConnectLocal);
    }

    [Fact]
    public async Task Resolve_PrinterLinkedToAnotherDeviceOrOtherModel_IsRefused()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer linked = await AddPrinterAsync("col2", PrinterBackend.PrusaConnectLocal, "Prusa CORE One L");
        Printer otherModel = await AddPrinterAsync("mk35-01", PrusaLinkBackend, "Prusa MK3.5");
        _ = _db.PrusaConnectLocalDevices.Add(new PrusaConnectLocalDevice
        {
            Id = Guid.NewGuid(),
            ServerId = server.Id,
            DeviceId = Guid.NewGuid(),
            Name = "col-2",
            PrinterId = linked.Id,
            State = PrusaConnectLocalDeviceState.Enrolled,
        });
        _ = await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        PrusaConnectLocalResolutionResult toLinked = await CreateService().ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = linked.Id }, Actor, default);
        PrusaConnectLocalResolutionResult toOtherModel = await CreateService().ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = otherModel.Id }, Actor, default);

        toLinked.Error.Should().Contain("col-2");
        toOtherModel.Error.Should().NotBeNull();
        (await _db.Printers.AsNoTracking().CountAsync(p => p.Backend == (int)PrinterBackend.PrusaConnectLocal)).Should().Be(1);
    }

    [Fact]
    public async Task ListCandidates_OffersSameModelOnly_AndExplainsUnavailablePrinters()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer idle = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");
        Printer busy = await AddPrinterAsync("col3", PrusaLinkBackend, "Prusa CORE One L");
        _ = await AddPrinterAsync("mk35-01", PrusaLinkBackend, "Prusa MK3.5");
        _ = _monitoring.Setup(m => m.HasActiveWorkAsync(busy.Id, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        IReadOnlyList<PrusaConnectLocalResolutionCandidateDto> candidates = (await CreateService().ListCandidatesAsync(server.Id, device.Id, default))!;

        candidates.Select(c => c.Name).Should().Equal("col1", "col3");
        candidates[0].PrinterId.Should().Be(idle.Id);
        candidates[0].UnavailableReason.Should().BeNull();
        candidates[0].ModelKnown.Should().BeTrue();
        candidates[0].Host.Should().Be("192.0.2.36");
        candidates[1].UnavailableReason.Should().NotBeNull();
    }

    [Fact]
    public async Task Resolve_AddAsNew_EnrolsTheDeviceWithoutUndo()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer created = await AddPrinterAsync("col-1", PrinterBackend.PrusaConnectLocal, "Prusa CORE One L");
        _ = _enroller.Setup(e => e.EnrollAsync(It.IsAny<PrusaConnectLocalEnrollmentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(created.Id);

        PrusaConnectLocalResolutionResult result = await CreateService().ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { AddAsNew = true }, Actor, default);

        result.Device!.State.Should().Be(PrusaConnectLocalDeviceState.Enrolled);
        result.Device.PrinterId.Should().Be(created.Id);
        result.Device.CanUndoResolution.Should().BeFalse();
        _enroller.Verify(e => e.EnrollAsync(
            It.Is<PrusaConnectLocalEnrollmentRequest>(r => r.ApiKey == "server-key" && r.Device.DeviceId == DeviceId),
            It.IsAny<CancellationToken>()), Times.Once);
        _cameras.Requests.Should().Equal(created.Id);
        _membership.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Resolve_AddAsNew_FailedMembershipHint_StillSucceeds()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer created = await AddPrinterAsync("col-1", PrinterBackend.PrusaConnectLocal, "Prusa CORE One L");
        _ = _enroller.Setup(e => e.EnrollAsync(It.IsAny<PrusaConnectLocalEnrollmentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(created.Id);
        _membership.Throw = true;

        PrusaConnectLocalResolutionResult result = await CreateService().ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { AddAsNew = true }, Actor, default);

        result.Error.Should().BeNull();
        result.Device!.PrinterId.Should().Be(created.Id);
        _membership.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Resolve_AddAsNew_IsAudited()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer created = await AddPrinterAsync("col-1", PrinterBackend.PrusaConnectLocal, "Prusa CORE One L");
        _ = _enroller.Setup(e => e.EnrollAsync(It.IsAny<PrusaConnectLocalEnrollmentRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(created.Id);

        _ = await CreateService().ResolveAsync(server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { AddAsNew = true }, Actor, default);

        PrusaConnectLocalResolutionAuditEntry entry = await _db.PrusaConnectLocalResolutionAuditEntries.AsNoTracking().SingleAsync();
        entry.Action.Should().Be(PrusaConnectLocalResolutionAction.AddedAsNew);
        entry.PrinterId.Should().Be(created.Id);
        entry.PrinterName.Should().Be("col-1");
        entry.PreviousBackend.Should().BeNull();
        entry.NewBackend.Should().Be(PrinterBackend.PrusaConnectLocal);
        entry.Actor.Should().Be(Actor);
    }

    [Fact]
    public async Task Resolve_AddAsNew_LinkFailure_RollsBackTheAddedPrinter()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer linked = await AddPrinterAsync("col-1", PrinterBackend.PrusaConnectLocal, "Prusa CORE One L");
        Guid modelId = linked.ModelId;
        _ = _db.PrusaConnectLocalDevices.Add(new PrusaConnectLocalDevice
        {
            Id = Guid.NewGuid(),
            ServerId = server.Id,
            DeviceId = Guid.NewGuid(),
            Name = "Other",
            State = PrusaConnectLocalDeviceState.Enrolled,
            PrinterId = linked.Id,
            FirstSeenAtUtc = DateTime.UtcNow,
            LastSeenAtUtc = DateTime.UtcNow,
        });
        _ = await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        // The enroller saves a printer in the open transaction, then the link fails on the unique printer index.
        Guid addedId = Guid.NewGuid();
        _ = _enroller.Setup(e => e.EnrollAsync(It.IsAny<PrusaConnectLocalEnrollmentRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (PrusaConnectLocalEnrollmentRequest request, CancellationToken ct) =>
            {
                _ = _db.Printers.Add(new Printer
                {
                    Id = addedId,
                    Name = "col-added",
                    ServerUrl = "http://192.0.2.40",
                    OriginalServerUrl = "http://192.0.2.40",
                    BackendPort = 80,
                    Backend = (int)PrinterBackend.PrusaConnectLocal,
                    ModelId = modelId,
                    IsEnabled = true,
                });
                _ = await _db.SaveChangesAsync(ct);
                return linked.Id;
            });

        PrusaConnectLocalResolutionResult result = await CreateService().ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { AddAsNew = true }, Actor, default);

        result.Error.Should().Be("Creating the printer failed. Try again.");
        result.ErrorCode.Should().BeNull();
        (await _db.Printers.AsNoTracking().AnyAsync(p => p.Id == addedId)).Should().BeFalse();
        _cameras.Requests.Should().BeEmpty();
        _membership.Calls.Should().Be(0);
        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync(d => d.Id == device.Id)).State
            .Should().Be(PrusaConnectLocalDeviceState.IdentityUnverified);
        (await _db.PrusaConnectLocalResolutionAuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ResolveAndUndo_WhileAnotherInstanceHoldsTheSyncLease_AreRefusedAsBusy()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer printer = await AddPrinterAsync("col1", PrinterBackend.PrusaLink, "Prusa CORE One L");
        Mock<IPrusaConnectLocalSyncCoordinator> held = new();
        _ = held.Setup(c => c.TryAcquireAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IPrusaConnectLocalSyncLease?)null);

        Func<Task> resolve = () => CreateService(held.Object).ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);
        Func<Task> undo = () => CreateService(held.Object).UndoAsync(server.Id, device.Id, Actor, default);

        _ = await resolve.Should().ThrowAsync<PrusaConnectLocalSyncBusyException>();
        _ = await undo.Should().ThrowAsync<PrusaConnectLocalSyncBusyException>();
        held.Verify(c => c.TryAcquireAsync(PrusaConnectLocalServerSyncService.InteractiveLeaseWait, It.IsAny<CancellationToken>()), Times.Exactly(2));
        (await _db.Printers.AsNoTracking().SingleAsync(p => p.Id == printer.Id)).Backend.Should().Be((int)PrinterBackend.PrusaLink);
    }

    [Fact]
    public async Task Resolve_LeaseTakenOverBeforeTheFence_ChangesNothing()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer printer = await AddPrinterAsync("col1", PrinterBackend.PrusaLink, "Prusa CORE One L");
        Mock<IPrusaConnectLocalSyncLease> lost = new();
        _ = lost.Setup(l => l.FenceAsync(It.IsAny<AppDbContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        Mock<IPrusaConnectLocalSyncCoordinator> coordinator = new();
        _ = coordinator.Setup(c => c.TryAcquireAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lost.Object);

        Func<Task> resolve = () => CreateService(coordinator.Object).ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);

        _ = await resolve.Should().ThrowAsync<PrusaConnectLocalSyncBusyException>();
        (await _db.Printers.AsNoTracking().SingleAsync(p => p.Id == printer.Id)).Backend.Should().Be((int)PrinterBackend.PrusaLink);
        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync(d => d.Id == device.Id)).PrinterId.Should().BeNull();
        lost.Verify(l => l.DisposeAsync(), Times.Once);
        _cameras.Requests.Should().BeEmpty();
        _membership.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(PrusaConnectLocalDeviceState.MigrationCandidate)]
    [InlineData(PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere)]
    public async Task Resolve_AddAsNew_ExactMatch_IsRefusedByName(PrusaConnectLocalDeviceState state)
    {
        Printer match = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL", state, match.Id);

        PrusaConnectLocalResolutionResult result = await CreateService().ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { AddAsNew = true }, Actor, default);

        result.Error.Should().Contain("\"col1\"");
        _enroller.Verify(e => e.EnrollAsync(It.IsAny<PrusaConnectLocalEnrollmentRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync()).State.Should().Be(state);
    }

    [Fact]
    public async Task Resolve_DisabledServer_IsRefused()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL", serverEnabled: false);
        Printer printer = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");

        PrusaConnectLocalResolutionResult result = await CreateService().ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);

        result.Error.Should().Contain("pcl-01");
        (await _db.Printers.AsNoTracking().SingleAsync()).Backend.Should().Be((int)PrinterBackend.PrusaLink);
    }

    [Fact]
    public async Task Resolve_UnreadableServerKey_IsRefusedAndChangesNothing()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL", encryptedApiKey: "not-decryptable");
        Printer printer = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");

        PrusaConnectLocalResolutionResult result = await CreateService().ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);

        result.Error.Should().Be(PrusaConnectLocalDeviceResolutionService.KeyUnreadable);
        Printer stored = await _db.Printers.AsNoTracking().SingleAsync();
        stored.Backend.Should().Be((int)PrinterBackend.PrusaLink);
        stored.ApiKey.Should().Be(printer.ApiKey);
        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync()).RollbackSnapshot.Should().BeNull();
    }

    [Fact]
    public async Task Undo_UnreadableSnapshot_IsRefusedAndChangesNothing()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer printer = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");
        _ = await CreateService().ResolveAsync(server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);
        _ = await _db.PrusaConnectLocalDevices.ExecuteUpdateAsync(s => s.SetProperty(d => d.RollbackSnapshot, "corrupt"));

        PrusaConnectLocalResolutionResult result = await CreateService().UndoAsync(server.Id, device.Id, Actor, default);

        result.Error.Should().Be(PrusaConnectLocalDeviceResolutionService.SnapshotUnreadable);
        (await _db.Printers.AsNoTracking().SingleAsync()).Backend.Should().Be((int)PrinterBackend.PrusaConnectLocal);
        PrusaConnectLocalDevice ledger = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        ledger.State.Should().Be(PrusaConnectLocalDeviceState.Enrolled);
        ledger.RollbackSnapshot.Should().Be("corrupt");
    }

    [Fact]
    public async Task Undo_PrinterEditedAfterSwitch_IsRefusedByName()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer printer = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");
        _ = await CreateService().ResolveAsync(server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);
        _ = await _db.Printers.ExecuteUpdateAsync(s => s
            .SetProperty(p => p.Backend, (int)PrinterBackend.PrusaLink)
            .SetProperty(p => p.ServerUrl, "http://192.0.2.99"));

        PrusaConnectLocalResolutionResult result = await CreateService().UndoAsync(server.Id, device.Id, Actor, default);

        result.Error.Should().Contain("\"col1\"").And.Contain("changed");
        (await _db.Printers.AsNoTracking().SingleAsync()).ServerUrl.Should().Be("http://192.0.2.99");
        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync()).RollbackSnapshot.Should().NotBeNull();
    }

    [Fact]
    public async Task Undo_EarlierAddressNowUsedByAnotherPrinter_IsRefusedByName()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer printer = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");
        _ = await CreateService().ResolveAsync(server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);
        Printer readded = await AddPrinterAsync("col1-again", PrusaLinkBackend, "Prusa CORE One L");
        _ = await _db.Printers.Where(p => p.Id == readded.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ServerUrl, printer.ServerUrl));

        PrusaConnectLocalResolutionResult result = await CreateService().UndoAsync(server.Id, device.Id, Actor, default);

        result.Error.Should().Contain("\"col1\"").And.Contain("\"col1-again\"");
        (await _db.Printers.AsNoTracking().SingleAsync(p => p.Id == printer.Id)).Backend.Should().Be((int)PrinterBackend.PrusaConnectLocal);
    }

    [Fact]
    public async Task DeviceFromAnotherServer_IsNotFound()
    {
        (_, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer printer = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");
        Guid otherServer = Guid.NewGuid();

        (await CreateService().ListCandidatesAsync(otherServer, device.Id, default)).Should().BeNull();
        (await CreateService().ResolveAsync(otherServer, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default))
            .NotFound.Should().BeTrue();
        (await CreateService().UndoAsync(otherServer, device.Id, Actor, default)).NotFound.Should().BeTrue();
        (await _db.Printers.AsNoTracking().SingleAsync()).Backend.Should().Be((int)PrinterBackend.PrusaLink);
    }

    [Fact]
    public async Task UpgradeFamilyPrinter_IsListedUnavailable_AndCannotBeSwitchedUntilItsModelIsUpdated()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("MK4S");
        Printer mk4 = await AddPrinterAsync("mk4-01", PrusaLinkBackend, "Prusa MK4");
        Printer mk4s = await AddPrinterAsync("mk4s-01", PrusaLinkBackend, "Prusa MK4S");
        _ = await AddPrinterAsync("xl-01", PrusaLinkBackend, "Prusa XL");

        IReadOnlyList<PrusaConnectLocalResolutionCandidateDto> candidates = (await CreateService().ListCandidatesAsync(server.Id, device.Id, default))!;
        PrusaConnectLocalResolutionResult result = await CreateService().ResolveAsync(
            server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = mk4.Id }, Actor, default);

        candidates.Select(c => c.PrinterId).Should().Equal([mk4s.Id, mk4.Id], "pickable printers come first; another family is not listed");
        candidates[0].UnavailableReason.Should().BeNull();
        candidates[1].UnavailableReason.Should().Be("Different model (Prusa MK4). Update its model to Prusa MK4S first.");
        candidates[1].ModelKnown.Should().BeTrue("both models are known, so the printer shows its catalogued model");
        result.Error.Should().Be("\"mk4-01\" is a Prusa MK4. Update its model to Prusa MK4S first.",
            "a switch would keep the MK4's model and build envelope");
        (await _db.Printers.AsNoTracking().SingleAsync(p => p.Id == mk4.Id)).Backend.Should().Be((int)PrinterBackend.PrusaLink);
        (await _db.PrusaConnectLocalResolutionAuditEntries.CountAsync()).Should().Be(0, "a refusal is not audited as a change");
    }

    [Fact]
    public async Task ListCandidates_UnmappedPrinterModel_IsOfferedAsModelUnknown()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("MK4S");
        Printer custom = await AddPrinterAsync("custom-01", PrusaLinkBackend, "Custom Prusa Frankenstein");

        IReadOnlyList<PrusaConnectLocalResolutionCandidateDto> candidates = (await CreateService().ListCandidatesAsync(server.Id, device.Id, default))!;

        candidates.Should().ContainSingle(c => c.PrinterId == custom.Id && !c.ModelKnown && c.UnavailableReason == null);
    }

    [Fact]
    public async Task ResolveAndUndo_AppendAuditEntries_InTheSameSave()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer printer = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");

        _ = await CreateService().ResolveAsync(server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);
        _ = await CreateService().UndoAsync(server.Id, device.Id, "other-admin", default);

        List<PrusaConnectLocalResolutionAuditEntry> entries = await _db.PrusaConnectLocalResolutionAuditEntries
            .AsNoTracking().ToListAsync();
        entries = [.. entries.OrderBy(e => (int)e.Action)];
        entries.Should().HaveCount(2);
        entries[0].Action.Should().Be(PrusaConnectLocalResolutionAction.SwitchedInPlace);
        entries[0].Actor.Should().Be(Actor);
        entries[0].PrinterId.Should().Be(printer.Id);
        entries[0].PrinterName.Should().Be("col1");
        entries[0].ServerId.Should().Be(server.Id);
        entries[0].DeviceId.Should().Be(DeviceId);
        entries[0].PreviousBackend.Should().Be(PrinterBackend.PrusaLink);
        entries[0].NewBackend.Should().Be(PrinterBackend.PrusaConnectLocal);
        entries[1].Action.Should().Be(PrusaConnectLocalResolutionAction.SwitchedBack);
        entries[1].Actor.Should().Be("other-admin");
        entries[1].PreviousBackend.Should().Be(PrinterBackend.PrusaConnectLocal);
        entries[1].NewBackend.Should().Be(PrinterBackend.PrusaLink);
    }

    [Fact]
    public async Task AuditEntries_OutliveTheServerAndPrinter()
    {
        (PrusaConnectLocalServer server, PrusaConnectLocalDevice device) = await AddDeviceAsync("COREONEL");
        Printer printer = await AddPrinterAsync("col1", PrusaLinkBackend, "Prusa CORE One L");
        _ = await CreateService().ResolveAsync(server.Id, device.Id, new ResolvePrusaConnectLocalDeviceRequest { PrinterId = printer.Id }, Actor, default);

        _ = await _db.PrusaConnectLocalServers.Where(s => s.Id == server.Id).ExecuteDeleteAsync();
        _ = await _db.Printers.Where(p => p.Id == printer.Id).ExecuteDeleteAsync();

        (await _db.PrusaConnectLocalResolutionAuditEntries.AsNoTracking().SingleAsync()).PrinterName.Should().Be("col1");
    }

    [Fact]
    public async Task MonitoringService_BatchedActiveWork_MatchesThePerPrinterCheck()
    {
        Printer withJob = await AddPrinterAsync("job", PrusaLinkBackend, "Prusa MK4");
        Printer printing = await AddPrinterAsync("printing", PrusaLinkBackend, "Prusa MK4");
        Printer offlineStale = await AddPrinterAsync("offline", PrusaLinkBackend, "Prusa MK4");
        Printer idle = await AddPrinterAsync("idle", PrusaLinkBackend, "Prusa MK4");
        _ = _db.PrintJobs.Add(NewJob(withJob.Id, PrintJobStatus.Printing));
        _ = _db.PrintJobs.Add(NewJob(idle.Id, PrintJobStatus.Completed));
        _ = await _db.SaveChangesAsync();
        Mock<IPrinterStatusCacheReader> cache = new();
        _ = cache.Setup(c => c.GetSnapshot(printing.Id))
            .Returns(new PrinterStatusCacheSnapshot(new PrinterStatusDto(printing.Id, true, "Printing"), DateTime.UtcNow));
        _ = cache.Setup(c => c.GetSnapshot(offlineStale.Id))
            .Returns(new PrinterStatusCacheSnapshot(new PrinterStatusDto(offlineStale.Id, false, "Printing"), DateTime.UtcNow));
        PrinterMonitoringService service = new(_db, cache.Object);
        Guid[] ids = [withJob.Id, printing.Id, offlineStale.Id, idle.Id];

        IReadOnlySet<Guid> batched = await service.GetPrintersWithActiveWorkAsync(ids, default);

        batched.Should().BeEquivalentTo([withJob.Id, printing.Id]);
        foreach (Guid id in ids)
        {
            (await service.HasActiveWorkAsync(id, default)).Should().Be(batched.Contains(id));
        }
    }

    private static PrintJob NewJob(Guid printerId, PrintJobStatus status) => new()
    {
        Id = Guid.NewGuid(),
        Revision = 1,
        Name = "Synthetic job",
        AssignedPrinterId = printerId,
        Status = status,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
        QueuedAt = DateTime.UtcNow,
    };

    private const PrinterBackend PrusaLinkBackend = PrinterBackend.PrusaLink;

    private PrusaConnectLocalDeviceResolutionService CreateService(IPrusaConnectLocalSyncCoordinator? coordinator = null)
    {
        _db.ChangeTracker.Clear();
        PrusaConnectLocalSyncCoordinator real = new(
            new SharedConnectionFactory(_db),
            NullLogger<PrusaConnectLocalSyncCoordinator>.Instance);
        return new PrusaConnectLocalDeviceResolutionService(
            _db,
            _protector,
            _monitoring.Object,
            _enroller.Object,
            new PrusaConnectLocalServerService(_db, _protector, real),
            NullLogger<PrusaConnectLocalDeviceResolutionService>.Instance,
            coordinator ?? real,
            _invalidator.Object,
            capabilities: _capabilities.Object,
            membershipNotifier: _membership,
            cameraSyncTrigger: _cameras);
    }

    private sealed class RecordingNotifier : Farm.Infrastructure.Services.Queue.IQueueSubscriptionMembershipNotifier
    {
        public int Calls { get; private set; }

        public bool Throw { get; set; }

        public Task NotifyMembershipChangedAsync(CancellationToken ct = default)
        {
            Calls++;
            return Throw ? Task.FromException(new InvalidOperationException("hub unavailable")) : Task.CompletedTask;
        }
    }

    private sealed class RecordingCameraTrigger : Farm.Infrastructure.Services.Cameras.IPrinterCameraSyncTrigger
    {
        public List<Guid> Requests { get; } = [];

        public void RequestSync(Guid printerId) => Requests.Add(printerId);
    }

    /// <summary>Gives the coordinator its own contexts over the test's single in-memory connection.</summary>
    private sealed class SharedConnectionFactory(AppDbContext db) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(db.Database.GetDbConnection()).Options);
    }

    private async Task<(PrusaConnectLocalServer Server, PrusaConnectLocalDevice Device)> AddDeviceAsync(
        string model,
        PrusaConnectLocalDeviceState state = PrusaConnectLocalDeviceState.IdentityUnverified,
        Guid? conflictPrinterId = null,
        string? encryptedApiKey = null,
        bool serverEnabled = true)
    {
        PrusaConnectLocalServer server = new()
        {
            Id = Guid.NewGuid(),
            Name = "pcl-01",
            BaseUrl = Origin,
            EncryptedApiKey = encryptedApiKey ?? _protector.Protect("server-key"),
            IsEnabled = serverEnabled,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        PrusaConnectLocalDevice device = new()
        {
            Id = Guid.NewGuid(),
            ServerId = server.Id,
            DeviceId = DeviceId,
            Name = "col-1",
            Model = model,
            Serial = "SYNTHETICSERIAL1",
            Connected = true,
            PresentOnServer = true,
            State = state,
            ConflictPrinterId = conflictPrinterId,
        };
        _ = _db.PrusaConnectLocalServers.Add(server);
        _ = _db.PrusaConnectLocalDevices.Add(device);
        _ = await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return (server, device);
    }

    private async Task<Printer> AddPrinterAsync(string name, PrinterBackend backend, string modelName, bool enabled = true)
    {
        if (_manufacturerId == Guid.Empty)
        {
            Manufacturer manufacturer = new() { Id = Guid.NewGuid(), Name = "Synthetic Prusa" };
            _ = _db.Manufacturers.Add(manufacturer);
            _manufacturerId = manufacturer.Id;
        }

        PrinterModel? model = await _db.PrinterModels.FirstOrDefaultAsync(m => m.Name == modelName);
        if (model is null)
        {
            model = new PrinterModel { Id = Guid.NewGuid(), Name = modelName, ManufacturerId = _manufacturerId };
            _ = _db.PrinterModels.Add(model);
        }

        string host = name switch { "col1" => "192.0.2.36", "col2" => "192.0.2.38", "col3" => "192.0.2.37", "col-1" => "192.0.2.39", "mk4-01" => "192.0.2.41", "mk4s-01" => "192.0.2.42", _ => $"{name}.example.test" };
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            ServerUrl = $"http://{host}",
            OriginalServerUrl = $"http://{host}",
            BackendPort = 80,
            FrontendPort = 80,
            Backend = (int)backend,
            ApiKey = _protector.Protect("printer-key"),
            Username = "maker",
            Password = _protector.Protect("printer-password"),
            IsEnabled = enabled,
            BackendVersion = "2.1.2",
            BackendApiVersion = "1.0",
            ManufacturerId = _manufacturerId,
            ModelId = model.Id,
        };
        _ = _db.Printers.Add(printer);
        _ = await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return printer;
    }

    private sealed class FakeProtector : ISensitiveDataProtector
    {
        public string? Protect(string? plainText) => plainText is null ? null : "protected:" + plainText;

        public string? Unprotect(string? protectedText) =>
            protectedText is not null && protectedText.StartsWith("protected:", StringComparison.Ordinal)
                ? protectedText["protected:".Length..]
                : protectedText;
    }
}
