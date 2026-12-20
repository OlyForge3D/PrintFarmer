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
    private Guid _manufacturerId;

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
        stored.ApiKey.Should().Be("protected:server-key");
        stored.Username.Should().BeNull();
        stored.Password.Should().BeNull();
        stored.ConfigurationRevision.Should().BeGreaterThan(revisionBefore, "cached clients and dispatch claims must see a new configuration");
        PrusaConnectLocalDevice ledger = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        ledger.ResolvedBy.Should().Be(Actor);
        ledger.ResolvedAtUtc.Should().NotBeNull();
        ledger.RollbackSnapshot.Should().StartWith("protected:", "the earlier credentials must stay protected");
        _invalidator.Verify(i => i.Invalidate(printer.Id), Times.Once);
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
    }

    private const PrinterBackend PrusaLinkBackend = PrinterBackend.PrusaLink;

    private PrusaConnectLocalDeviceResolutionService CreateService()
    {
        _db.ChangeTracker.Clear();
        return new PrusaConnectLocalDeviceResolutionService(
            _db,
            _protector,
            _monitoring.Object,
            _enroller.Object,
            new PrusaConnectLocalServerService(_db, _protector),
            NullLogger<PrusaConnectLocalDeviceResolutionService>.Instance,
            _invalidator.Object);
    }

    private async Task<(PrusaConnectLocalServer Server, PrusaConnectLocalDevice Device)> AddDeviceAsync(string model)
    {
        PrusaConnectLocalServer server = new()
        {
            Id = Guid.NewGuid(),
            Name = "pcl-01",
            BaseUrl = Origin,
            EncryptedApiKey = _protector.Protect("server-key"),
            IsEnabled = true,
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
            State = PrusaConnectLocalDeviceState.IdentityUnverified,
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

        string host = name switch { "col1" => "192.0.2.36", "col2" => "192.0.2.38", "col3" => "192.0.2.37", "col-1" => "192.0.2.39", _ => "192.0.2.86" };
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            ServerUrl = $"http://{host}",
            OriginalServerUrl = $"http://{host}",
            BackendPort = 80,
            Backend = (int)backend,
            ApiKey = _protector.Protect("printer-key"),
            Username = "maker",
            Password = _protector.Protect("printer-password"),
            IsEnabled = enabled,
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
