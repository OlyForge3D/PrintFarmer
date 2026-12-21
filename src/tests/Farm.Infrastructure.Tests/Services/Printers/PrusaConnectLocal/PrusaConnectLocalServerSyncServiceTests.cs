using System.Data.Common;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.PrusaConnectLocal;
using Farm.Infrastructure.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Infrastructure.Tests.Services.Printers.PrusaConnectLocal;

/// <summary>
/// Server-level discovery and automatic enrolment (issue #4242). The Prusa Connect Local transport is
/// emulated by <see cref="FakeDirectory"/>; no request reaches a real server.
/// </summary>
public sealed class PrusaConnectLocalServerSyncServiceTests : IDisposable
{
    private const string Origin = "http://192.0.2.10:8080";
    private static readonly Guid DeviceA = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid DeviceB = Guid.Parse("66666666-7777-4888-9999-aaaaaaaaaaaa");

    private readonly AppDbContext _db = AppDbTestHelpers.CreateSqliteInMemoryDb();
    private readonly FakeProtector _protector = new();
    private readonly FakeDirectory _directory = new();
    private readonly FakeSerialReader _serials = new();
    private readonly FakeEnroller _enroller;
    private readonly PrusaConnectLocalSyncCoordinator _coordinator;
    private TimeProvider? _clock;
    private Guid _manufacturerId;
    private Guid _modelId;

    public PrusaConnectLocalServerSyncServiceTests()
    {
        _enroller = new FakeEnroller(this);
        _coordinator = new PrusaConnectLocalSyncCoordinator(
            new SharedConnectionFactory(_db),
            NullLogger<PrusaConnectLocalSyncCoordinator>.Instance);
    }

    public void Dispose()
    {
        _db.Database.CloseConnection();
        _db.Dispose();
    }

    [Fact]
    public async Task Sync_EnrolsNewDevicesOnce_WithServerKey()
    {
        PrusaConnectLocalServer server = await AddServerAsync("server-key");
        _directory.Devices = [Device(DeviceA, "SN-A"), Device(DeviceB, "SN-B")];

        PrusaConnectLocalSyncResult? first = await CreateSync().SyncAsync(server.Id, default);
        PrusaConnectLocalSyncResult? second = await CreateSync().SyncAsync(server.Id, default);

        first!.Succeeded.Should().BeTrue();
        first.Enrolled.Should().Be(2);
        second!.Enrolled.Should().Be(0);
        _enroller.Requests.Should().HaveCount(2);
        _enroller.Requests.Should().OnlyContain(r => r.ApiKey == "server-key" && r.Origin == new Uri(Origin));
        _directory.ApiKeys.Should().OnlyContain(k => k == "server-key");
        List<PrusaConnectLocalDevice> rows = await _db.PrusaConnectLocalDevices.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(2).And.OnlyContain(d => d.State == PrusaConnectLocalDeviceState.Enrolled && d.PrinterId != null);
        (await _db.Printers.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Sync_ServerOutage_RecordsSanitizedErrorAndLeavesLedgerAndPrintersUntouched()
    {
        PrusaConnectLocalServer server = await AddServerAsync("server-key");
        _directory.Devices = [Device(DeviceA, "SN-A")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        _directory.Failure = new HttpRequestException("secret detail token=abc123 from 192.0.2.10", null, System.Net.HttpStatusCode.Unauthorized);

        PrusaConnectLocalSyncResult? result = await CreateSync().SyncAsync(server.Id, default);

        result!.Succeeded.Should().BeFalse();
        result.Error.Should().Be("Authentication failed. Check the API key.");
        PrusaConnectLocalServer stored = await _db.PrusaConnectLocalServers.AsNoTracking().SingleAsync();
        stored.LastSyncError.Should().Be(result.Error);
        PrusaConnectLocalDevice row = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        row.State.Should().Be(PrusaConnectLocalDeviceState.Enrolled);
        row.PresentOnServer.Should().BeTrue();
        (await _db.Printers.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Sync_DeviceMissingFromServer_IsFlaggedButPrinterIsNeverDeleted()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _directory.Devices = [Device(DeviceA, "SN-A")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        _directory.Devices = [];

        PrusaConnectLocalSyncResult? result = await CreateSync().SyncAsync(server.Id, default);

        result!.Succeeded.Should().BeTrue();
        PrusaConnectLocalDevice row = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        row.PresentOnServer.Should().BeFalse();
        row.Connected.Should().BeFalse();
        row.PrinterId.Should().NotBeNull();
        (await _db.Printers.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(PrusaConnectLocalListingCompleteness.TotalNotReported)]
    [InlineData(PrusaConnectLocalListingCompleteness.PageLimitReached)]
    [InlineData(PrusaConnectLocalListingCompleteness.EndedBeforeTotal)]
    [InlineData(PrusaConnectLocalListingCompleteness.Inconsistent)]
    public async Task Sync_PartialListing_LeavesUnlistedDevicesUnchangedAndEnrolsListedOnes(PrusaConnectLocalListingCompleteness completeness)
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _directory.Devices = [Device(DeviceA, "SN-A")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        _directory.Devices = [Device(DeviceB, "SN-B")];
        _directory.Completeness = completeness;

        PrusaConnectLocalSyncResult? result = await CreateSync().SyncAsync(server.Id, default);

        result!.Succeeded.Should().BeTrue();
        result.Error.Should().Be(PrusaConnectLocalServerSyncService.PartialListing);
        result.DevicesSeen.Should().Be(1);
        result.Enrolled.Should().Be(1);
        PrusaConnectLocalServer stored = await _db.PrusaConnectLocalServers.AsNoTracking().SingleAsync();
        stored.LastSyncError.Should().Be(PrusaConnectLocalServerSyncService.PartialListing);
        PrusaConnectLocalDevice unlisted = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync(d => d.DeviceId == DeviceA);
        unlisted.PresentOnServer.Should().BeTrue("a partial listing cannot prove the device left the server");
        unlisted.Connected.Should().BeTrue();
        unlisted.State.Should().Be(PrusaConnectLocalDeviceState.Enrolled);
        PrusaConnectLocalDevice listed = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync(d => d.DeviceId == DeviceB);
        listed.State.Should().Be(PrusaConnectLocalDeviceState.Enrolled);
        (await _db.Printers.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Sync_CompleteListingAfterPartial_FlagsMissingDeviceAndClearsWarning()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _directory.Devices = [Device(DeviceA, "SN-A"), Device(DeviceB, "SN-B")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        _directory.Devices = [Device(DeviceB, "SN-B")];
        _directory.Completeness = PrusaConnectLocalListingCompleteness.PageLimitReached;
        _ = await CreateSync().SyncAsync(server.Id, default);
        _directory.Completeness = PrusaConnectLocalListingCompleteness.Complete;

        PrusaConnectLocalSyncResult? result = await CreateSync().SyncAsync(server.Id, default);

        result!.Succeeded.Should().BeTrue();
        result.Error.Should().BeNull();
        PrusaConnectLocalServer stored = await _db.PrusaConnectLocalServers.AsNoTracking().SingleAsync();
        stored.LastSyncError.Should().BeNull();
        PrusaConnectLocalDevice missing = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync(d => d.DeviceId == DeviceA);
        missing.PresentOnServer.Should().BeFalse();
        missing.Connected.Should().BeFalse();
        missing.PrinterId.Should().NotBeNull();
        PrusaConnectLocalDevice present = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync(d => d.DeviceId == DeviceB);
        present.PresentOnServer.Should().BeTrue();
        (await _db.Printers.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Sync_SerialMatchesPrusaLinkPrinter_IsMigrationCandidateAndNotAdded()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        Printer prusaLink = await AddPrinterAsync(PrinterBackend.PrusaLink, "http://192.0.2.50");
        _serials.Serials[prusaLink.Id] = "sn-a";
        _directory.Devices = [Device(DeviceA, "SN-A")];

        _ = await CreateSync().SyncAsync(server.Id, default);

        PrusaConnectLocalDevice row = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        row.State.Should().Be(PrusaConnectLocalDeviceState.MigrationCandidate);
        row.ConflictPrinterId.Should().Be(prusaLink.Id);
        row.PrinterId.Should().BeNull();
        _enroller.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Sync_UnreadableCandidateSerial_FailsClosedThenEnrolsOnceVerified()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        Printer other = await AddPrinterAsync(PrinterBackend.PrusaConnectLocal, "http://192.0.2.50");
        _directory.Devices = [Device(DeviceA, "SN-A")];

        _ = await CreateSync().SyncAsync(server.Id, default);
        PrusaConnectLocalDevice unverified = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        _serials.Serials[other.Id] = "SN-OTHER";
        _ = await CreateSync().SyncAsync(server.Id, default);

        unverified.State.Should().Be(PrusaConnectLocalDeviceState.IdentityUnverified);
        unverified.ConflictPrinterId.Should().Be(other.Id);
        unverified.StateDetail.Should().Contain(other.Name, "operators need to know which printer blocks enrolment");
        PrusaConnectLocalDevice enrolled = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        enrolled.State.Should().Be(PrusaConnectLocalDeviceState.Enrolled);
        _enroller.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Sync_SameModelPrusaLinkPrinters_BlockDevicesDespiteSerialMismatch_AndDisabledPrintersNeverBlock()
    {
        // Mirrors a farm whose PrusaLink printers report serials in a different format from the server.
        PrusaConnectLocalServer server = await AddServerAsync(null);
        Printer retired = await AddPrinterAsync(PrinterBackend.PrusaLink, "http://192.0.2.57", modelName: "Prusa CORE One", enabled: false, name: "co-01");
        Printer coreOneL = await AddPrinterAsync(PrinterBackend.PrusaLink, "http://192.0.2.36", modelName: "Prusa CORE One L", name: "col1");
        Printer mk35 = await AddPrinterAsync(PrinterBackend.PrusaLink, "http://192.0.2.86", modelName: "Prusa MK3.5", name: "mk35-01");
        _serials.Serials[coreOneL.Id] = "13052-0000000000000001";
        _serials.Serials[mk35.Id] = "10589-0000000000000002";
        _directory.Devices =
        [
            new(DeviceA, "col-1", "COREONEL", "SYNTHETICSERIAL1", "6.4.0", true),
            new(DeviceB, "mk35-1", "MK3.5", "SYNTHETICSERIAL2", "6.4.0", true),
        ];

        _ = await CreateSync().SyncAsync(server.Id, default);

        List<PrusaConnectLocalDevice> rows = await _db.PrusaConnectLocalDevices.AsNoTracking().ToListAsync();
        PrusaConnectLocalDevice coreRow = rows.Single(r => r.DeviceId == DeviceA);
        PrusaConnectLocalDevice mkRow = rows.Single(r => r.DeviceId == DeviceB);
        coreRow.State.Should().Be(PrusaConnectLocalDeviceState.IdentityUnverified);
        coreRow.ConflictPrinterId.Should().Be(coreOneL.Id);
        coreRow.StateDetail.Should().Contain("col1").And.NotContain("co-01");
        mkRow.State.Should().Be(PrusaConnectLocalDeviceState.IdentityUnverified);
        mkRow.ConflictPrinterId.Should().Be(mk35.Id);
        rows.Should().NotContain(r => r.ConflictPrinterId == retired.Id, "a disabled printer that cannot answer must not block enrolment");
        _enroller.Requests.Should().BeEmpty("one physical printer must never become two PrintFarmer printers");
    }

    [Fact]
    public async Task Sync_OnlyOtherModelPrusaLinkPrinters_EnrolsTheDevice()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        Printer coreOneL = await AddPrinterAsync(PrinterBackend.PrusaLink, "http://192.0.2.36", modelName: "Prusa CORE One L");
        _ = await AddPrinterAsync(PrinterBackend.PrusaLink, "http://192.0.2.57", modelName: "Prusa CORE One", enabled: false);
        _serials.Serials[coreOneL.Id] = "13052-0000000000000001";
        _directory.Devices = [new(DeviceA, "mk35-1", "MK3.5", "SYNTHETICSERIAL2", "6.4.0", true)];

        _ = await CreateSync().SyncAsync(server.Id, default);

        PrusaConnectLocalDevice row = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        row.State.Should().Be(PrusaConnectLocalDeviceState.Enrolled);
        _enroller.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("SOMEFUTUREMODEL", "Prusa CORE One L")]
    [InlineData(null, "Prusa CORE One L")]
    [InlineData("MK4", "Unmapped catalog model")]
    [InlineData("MK4S", "Prusa MK4")]
    [InlineData("COREONE", "Prusa MK4S")]
    public async Task Sync_UnknownModelOrUpgradeFamily_IsBlockedByPrusaLinkPrinter(string? deviceModel, string printerModel)
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        Printer prusaLink = await AddPrinterAsync(PrinterBackend.PrusaLink, "http://192.0.2.36", modelName: printerModel);
        _serials.Serials[prusaLink.Id] = "13052-0000000000000001";
        _directory.Devices = [new(DeviceA, "new", deviceModel, "SYNTHETICSERIAL1", "6.4.0", true)];

        _ = await CreateSync().SyncAsync(server.Id, default);

        PrusaConnectLocalDevice row = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        row.State.Should().Be(PrusaConnectLocalDeviceState.IdentityUnverified);
        row.ConflictPrinterId.Should().Be(prusaLink.Id);
        _enroller.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Sync_DeviceWithoutSerial_IsUnverifiedWhenOtherPrintersExist()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        Printer prusaLink = await AddPrinterAsync(PrinterBackend.PrusaLink, "http://192.0.2.50");
        _serials.Serials[prusaLink.Id] = "SN-OTHER";
        _directory.Devices = [Device(DeviceA, null)];

        _ = await CreateSync().SyncAsync(server.Id, default);

        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync()).State
            .Should().Be(PrusaConnectLocalDeviceState.IdentityUnverified);
        _enroller.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Sync_AdoptsExistingPrinterForSameDeviceAndOrigin_AndPropagatesServerKey()
    {
        PrusaConnectLocalServer server = await AddServerAsync("new-key");
        Printer phaseOne = await AddPrinterAsync(
            PrinterBackend.PrusaConnectLocal,
            $"http://192.0.2.10/api/v1/devices/{DeviceA:D}",
            port: 8080,
            apiKey: _protector.Protect("old-key"));
        _directory.Devices = [Device(DeviceA, "SN-A")];

        PrusaConnectLocalSyncResult? result = await CreateSync().SyncAsync(server.Id, default);

        result!.Adopted.Should().Be(1);
        _enroller.Requests.Should().BeEmpty();
        PrusaConnectLocalDevice row = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        row.PrinterId.Should().Be(phaseOne.Id);
        Printer stored = await _db.Printers.AsNoTracking().SingleAsync();
        _protector.Unprotect(stored.ApiKey).Should().Be("new-key");
        stored.ApiKey.Should().NotBe("new-key", "keys are stored protected");
    }

    [Fact]
    public async Task Sync_KeepsFrontendPortSoALegacyUndoSnapshotCanRestoreIt()
    {
        PrusaConnectLocalServer server = await AddServerAsync("new-key");
        Printer switched = await AddPrinterAsync(
            PrinterBackend.PrusaConnectLocal,
            $"http://192.0.2.10/api/v1/devices/{DeviceA:D}",
            port: 8080,
            apiKey: _protector.Protect("old-key"));
        _ = await _db.Printers.Where(p => p.Id == switched.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.FrontendPort, 80));
        _directory.Devices = [Device(DeviceA, "SN-A")];

        _ = await CreateSync().SyncAsync(server.Id, default);

        Printer stored = await _db.Printers.AsNoTracking().SingleAsync();
        stored.FrontendPort.Should().Be(
            80,
            "a snapshot taken before the port was captured leaves it unchanged on undo, so sync must not erase it");
        stored.FrontendUrl.Should().EndWith($"/printers/{DeviceA:D}", "the port does not affect the printer page");
    }

    [Fact]
    public async Task Sync_SameDeviceUnderDifferentOrigin_IsConflictNotDuplicate()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        Printer elsewhere = await AddPrinterAsync(
            PrinterBackend.PrusaConnectLocal,
            $"http://192.0.2.99/api/v1/devices/{DeviceA:D}",
            port: 8080);
        _directory.Devices = [Device(DeviceA, "SN-A")];

        _ = await CreateSync().SyncAsync(server.Id, default);

        PrusaConnectLocalDevice row = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        row.State.Should().Be(PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere);
        row.ConflictPrinterId.Should().Be(elsewhere.Id);
        _enroller.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Sync_SerialAlreadyEnrolledThroughAnotherServer_IsNotAddedTwice()
    {
        PrusaConnectLocalServer first = await AddServerAsync(null);
        PrusaConnectLocalServer second = await AddServerAsync(null, "http://192.0.2.20:8080");
        _directory.Devices = [Device(DeviceA, "SN-A")];
        _ = await CreateSync().SyncAsync(first.Id, default);
        _directory.Devices = [Device(DeviceB, "SN-A")];

        _ = await CreateSync().SyncAsync(second.Id, default);

        PrusaConnectLocalDevice row = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync(d => d.ServerId == second.Id);
        row.State.Should().Be(PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere);
        (await _db.Printers.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ListDevices_ReturnsLinkedPrinterAndOtherServerNames()
    {
        PrusaConnectLocalServer first = await AddServerAsync(null);
        PrusaConnectLocalServer second = await AddServerAsync(null, "http://192.0.2.20:8080");
        _directory.Devices = [Device(DeviceA, "SN-A")];
        _ = await CreateSync().SyncAsync(first.Id, default);
        _directory.Devices = [Device(DeviceB, "SN-A")];
        _ = await CreateSync().SyncAsync(second.Id, default);
        var service = new PrusaConnectLocalServerService(_db, _protector, _coordinator);

        PrusaConnectLocalDeviceDto enrolled = (await service.ListDevicesAsync(first.Id, default))!.Single();
        PrusaConnectLocalDeviceDto conflict = (await service.ListDevicesAsync(second.Id, default))!.Single();

        enrolled.PrinterName.Should().Be("Printer SN-A");
        enrolled.ConflictServerName.Should().BeNull();
        conflict.State.Should().Be(PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere);
        conflict.ConflictPrinterName.Should().Be("Printer SN-A");
        conflict.ConflictServerName.Should().Be(first.Name, "the other server is named, not this one");
    }

    [Fact]
    public async Task ServerAndDevices_NeverSynced_ReportNeverAndDoNotFlagRows()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _ = _db.PrusaConnectLocalDevices.Add(new PrusaConnectLocalDevice
        {
            Id = Guid.NewGuid(),
            ServerId = server.Id,
            DeviceId = DeviceA,
            PresentOnServer = true,
            Connected = true,
        });
        _ = await _db.SaveChangesAsync();
        var service = new PrusaConnectLocalServerService(_db, _protector, _coordinator);

        (await service.ListAsync(default)).Single().LastSyncStatus.Should().Be(PrusaConnectLocalSyncStatus.Never);
        (await service.ListDevicesAsync(server.Id, default))!.Single().ListedByLastSync.Should().BeTrue();
    }

    [Fact]
    public async Task ServerAndDevices_CompleteSync_ReportSucceededAndListedRows()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _directory.Devices = [Device(DeviceA, "SN-A")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        var service = new PrusaConnectLocalServerService(_db, _protector, _coordinator);

        (await service.ListAsync(default)).Single().LastSyncStatus.Should().Be(PrusaConnectLocalSyncStatus.Succeeded);
        (await service.ListDevicesAsync(server.Id, default))!.Single().ListedByLastSync.Should().BeTrue();
    }

    [Fact]
    public async Task ServerAndDevices_PartialListing_ReportWarningAndFlagOnlyUnlistedRows()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _directory.Devices = [Device(DeviceA, "SN-A"), Device(DeviceB, "SN-B")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        _directory.Devices = [Device(DeviceB, "SN-B")];
        _directory.Completeness = PrusaConnectLocalListingCompleteness.PageLimitReached;
        _ = await CreateSync().SyncAsync(server.Id, default);
        var service = new PrusaConnectLocalServerService(_db, _protector, _coordinator);

        PrusaConnectLocalServerDto dto = (await service.ListAsync(default)).Single();
        IReadOnlyList<PrusaConnectLocalDeviceDto> devices = (await service.ListDevicesAsync(server.Id, default))!;

        dto.LastSyncStatus.Should().Be(PrusaConnectLocalSyncStatus.Warning);
        dto.LastSyncError.Should().Be(PrusaConnectLocalServerSyncService.PartialListing);
        PrusaConnectLocalDeviceDto unlisted = devices.Single(d => d.DeviceId == DeviceA);
        unlisted.PresentOnServer.Should().BeTrue();
        unlisted.ListedByLastSync.Should().BeFalse("its Connected value predates the last sync");
        devices.Single(d => d.DeviceId == DeviceB).ListedByLastSync.Should().BeTrue();
    }

    [Fact]
    public async Task ServerAndDevices_FailedSyncAfterSuccess_ReportFailedAndFlagEveryRow()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _directory.Devices = [Device(DeviceA, "SN-A")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        _directory.Failure = new HttpRequestException("down");
        _ = await CreateSync().SyncAsync(server.Id, default);
        var service = new PrusaConnectLocalServerService(_db, _protector, _coordinator);

        PrusaConnectLocalServerDto dto = (await service.ListAsync(default)).Single();

        dto.LastSyncStatus.Should().Be(PrusaConnectLocalSyncStatus.Failed);
        dto.LastSyncSucceededAtUtc.Should().NotBeNull("an earlier sync succeeded");
        (await service.ListDevicesAsync(server.Id, default))!.Single().ListedByLastSync.Should().BeFalse();
    }

    [Fact]
    public async Task ServerAndDevices_UnexpectedFailure_ReportsFailedNotWarning()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _directory.Devices = [Device(DeviceA, "SN-A")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        _ = await AddPrinterAsync(PrinterBackend.PrusaLink, "http://192.0.2.50");
        _serials.Failure = new InvalidOperationException("database exploded");
        _directory.Devices = [Device(DeviceA, "SN-A"), Device(DeviceB, "SN-B")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        var service = new PrusaConnectLocalServerService(_db, _protector, _coordinator);

        (await service.ListAsync(default)).Single().LastSyncStatus.Should().Be(PrusaConnectLocalSyncStatus.Failed);
        (await service.ListDevicesAsync(server.Id, default))!.Should().NotBeEmpty().And.OnlyContain(d => !d.ListedByLastSync);
    }

    [Fact]
    public async Task ServerAndDevices_FailedSyncAfterSuccess_WithRepeatedClockReading_ReportFailed()
    {
        _clock = new TestClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _directory.Devices = [Device(DeviceA, "SN-A")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        _directory.Failure = new HttpRequestException("down");
        _ = await CreateSync().SyncAsync(server.Id, default);
        var service = new PrusaConnectLocalServerService(_db, _protector, _coordinator);

        (await service.ListAsync(default)).Single().LastSyncStatus.Should().Be(PrusaConnectLocalSyncStatus.Failed);
        (await service.ListDevicesAsync(server.Id, default))!.Single().ListedByLastSync.Should().BeFalse();
    }

    [Fact]
    public async Task ServerAndDevices_PartialListingAfterClockStepsBack_FlagOnlyUnlistedRows()
    {
        TestClock clock = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        _clock = clock;
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _directory.Devices = [Device(DeviceA, "SN-A"), Device(DeviceB, "SN-B")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        clock.Now = clock.Now.AddHours(-1);
        _directory.Devices = [Device(DeviceB, "SN-B")];
        _directory.Completeness = PrusaConnectLocalListingCompleteness.PageLimitReached;
        _ = await CreateSync().SyncAsync(server.Id, default);
        var service = new PrusaConnectLocalServerService(_db, _protector, _coordinator);

        (await service.ListAsync(default)).Single().LastSyncStatus.Should().Be(PrusaConnectLocalSyncStatus.Warning);
        IReadOnlyList<PrusaConnectLocalDeviceDto> devices = (await service.ListDevicesAsync(server.Id, default))!;
        devices.Single(d => d.DeviceId == DeviceA).ListedByLastSync.Should().BeFalse("the newer partial listing omitted it");
        devices.Single(d => d.DeviceId == DeviceB).ListedByLastSync.Should().BeTrue();
    }

    [Fact]
    public async Task Server_WhileSyncIsRunning_KeepsReportingThePreviousOutcome()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _ = await CreateSync().SyncAsync(server.Id, default);
        var service = new PrusaConnectLocalServerService(_db, _protector, _coordinator);
        List<PrusaConnectLocalSyncStatus> duringSync = [];
        _enroller.BeforeEnroll = async () => duringSync.Add((await service.ListAsync(default)).Single().LastSyncStatus);
        _directory.Devices = [Device(DeviceA, "SN-A"), Device(DeviceB, "SN-B")];

        _ = await CreateSync().SyncAsync(server.Id, default);

        // The second enrolment runs after the first device's decision was saved.
        duringSync.Should().HaveCount(2).And.OnlyContain(s => s == PrusaConnectLocalSyncStatus.Succeeded);
    }

    [Fact]
    public async Task ListDevices_PartialSyncFinishingBetweenReads_KeepsOmittedRowUnlisted()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _directory.Devices = [Device(DeviceA, "SN-A"), Device(DeviceB, "SN-B")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        _directory.Devices = [Device(DeviceB, "SN-B")];
        _directory.Completeness = PrusaConnectLocalListingCompleteness.PageLimitReached;
        SyncBeforeDeviceRead interleave = new(() => CreateSync().SyncAsync(server.Id, default));
        await using AppDbContext reader = new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_db.Database.GetDbConnection())
            .AddInterceptors(interleave)
            .Options);

        IReadOnlyList<PrusaConnectLocalDeviceDto> devices = (await new PrusaConnectLocalServerService(reader, _protector, _coordinator).ListDevicesAsync(server.Id, default))!;

        interleave.Ran.Should().BeTrue("the partial sync must finish between the attempt and device reads");
        devices.Single(d => d.DeviceId == DeviceA).ListedByLastSync.Should().BeFalse("the partial sync omitted it");
        devices.Single(d => d.DeviceId == DeviceB).ListedByLastSync.Should().BeTrue();
    }

    [Fact]
    public async Task TestConnection_UsesStoredKeyOnlyForTheSavedOriginAndSavesNothing()
    {
        PrusaConnectLocalServer server = await AddServerAsync("secret");
        _directory.Devices = [Device(DeviceA, "SN-A"), Device(DeviceB, "SN-B")];

        PrusaConnectLocalConnectionTestResult? same = await CreateSync().TestConnectionAsync(
            new PrusaConnectLocalConnectionTestRequest { ServerId = server.Id, BaseUrl = "HTTP://192.0.2.10:8080/" }, default);
        PrusaConnectLocalConnectionTestResult? moved = await CreateSync().TestConnectionAsync(
            new PrusaConnectLocalConnectionTestRequest { ServerId = server.Id, BaseUrl = "http://198.51.100.7:8080" }, default);

        same.Should().Be(new PrusaConnectLocalConnectionTestResult(true, null, 2));
        moved.Should().Be(new PrusaConnectLocalConnectionTestResult(false, PrusaConnectLocalServerSyncService.KeyRequiredForNewUrl, 0));
        _directory.ApiKeys.Should().Equal("secret");
        _directory.Origins.Should().Equal(new Uri(Origin));
        PrusaConnectLocalServer stored = await _db.PrusaConnectLocalServers.AsNoTracking().SingleAsync();
        stored.LastSyncAttemptAtUtc.Should().BeNull();
        (await _db.PrusaConnectLocalDevices.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task TestConnection_EnteredKeyIsSentToTheEnteredOriginAndFailuresAreSanitized()
    {
        PrusaConnectLocalServer server = await AddServerAsync("secret");
        _directory.Failure = new HttpRequestException("denied: Bearer typed", null, System.Net.HttpStatusCode.Unauthorized);

        PrusaConnectLocalConnectionTestResult? result = await CreateSync().TestConnectionAsync(
            new PrusaConnectLocalConnectionTestRequest { ServerId = server.Id, BaseUrl = "http://198.51.100.7:8080", ApiKey = " typed " }, default);

        result.Should().Be(new PrusaConnectLocalConnectionTestResult(false, "Authentication failed. Check the API key.", 0));
        _directory.ApiKeys.Should().Equal("typed");
        _directory.Origins.Should().Equal(new Uri("http://198.51.100.7:8080"));
    }

    [Fact]
    public async Task TestConnection_RejectsUnknownServersAndInvalidUrls()
    {
        PrusaConnectLocalConnectionTestResult? unknown = await CreateSync().TestConnectionAsync(
            new PrusaConnectLocalConnectionTestRequest { ServerId = Guid.NewGuid(), BaseUrl = Origin, ApiKey = "typed" }, default);
        Func<Task> invalid = () => CreateSync().TestConnectionAsync(
            new PrusaConnectLocalConnectionTestRequest { BaseUrl = "http://192.0.2.10/api/v1/devices" }, default);

        unknown.Should().BeNull();
        await invalid.Should().ThrowAsync<ArgumentException>();
        _directory.ApiKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task Sync_DeletedEnrolledPrinter_IsNotReAddedUntilRetried()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _directory.Devices = [Device(DeviceA, "SN-A")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        _db.ChangeTracker.Clear();
        Printer printer = await _db.Printers.SingleAsync();
        _ = _db.Printers.Remove(printer);
        _ = await _db.SaveChangesAsync();

        _ = await CreateSync().SyncAsync(server.Id, default);
        PrusaConnectLocalDevice removed = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        _db.ChangeTracker.Clear();
        _ = await new PrusaConnectLocalServerService(_db, _protector, _coordinator).RetryDeviceAsync(server.Id, removed.Id, default);
        _ = await CreateSync().SyncAsync(server.Id, default);

        removed.State.Should().Be(PrusaConnectLocalDeviceState.Removed);
        _enroller.Requests.Should().HaveCount(2);
        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync()).State.Should().Be(PrusaConnectLocalDeviceState.Enrolled);
    }

    [Fact]
    public async Task Sync_SameServerNewDeviceIdWithSameSerial_IsNotAddedTwice()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _directory.Devices = [Device(DeviceA, "SN-A")];
        _ = await CreateSync().SyncAsync(server.Id, default);
        _directory.Devices = [Device(DeviceA, "SN-A"), Device(DeviceB, " sn-a ")];

        _ = await CreateSync().SyncAsync(server.Id, default);

        PrusaConnectLocalDevice row = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync(d => d.DeviceId == DeviceB);
        row.State.Should().Be(PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere);
        row.Serial.Should().Be("SN-A");
        (await _db.Printers.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Sync_FailedPrinterInsert_DoesNotBlockOtherDevicesAndIsRetried()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _enroller.FailAfterAdd = DeviceA;
        _directory.Devices = [Device(DeviceA, "SN-A"), Device(DeviceB, "SN-B")];

        PrusaConnectLocalSyncResult? result = await CreateSync().SyncAsync(server.Id, default);

        result!.Succeeded.Should().BeTrue();
        result.Enrolled.Should().Be(1);
        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync(d => d.DeviceId == DeviceA)).State
            .Should().Be(PrusaConnectLocalDeviceState.EnrollmentFailed);
        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync(d => d.DeviceId == DeviceB)).State
            .Should().Be(PrusaConnectLocalDeviceState.Enrolled);
        (await _db.Printers.CountAsync()).Should().Be(1, "the failed insert must not be saved by a later save");
        (await _db.PrusaConnectLocalServers.AsNoTracking().SingleAsync()).LastSyncSucceededAtUtc.Should().NotBeNull();

        _enroller.FailAfterAdd = null;
        _ = await CreateSync().SyncAsync(server.Id, default);
        (await _db.Printers.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task Sync_InsertFailingAtSave_IsContainedToThatDevice()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _enroller.StageInvalidFor = DeviceA;
        _directory.Devices = [Device(DeviceA, "SN-A"), Device(DeviceB, "SN-B")];

        PrusaConnectLocalSyncResult? result = await CreateSync().SyncAsync(server.Id, default);

        result!.Succeeded.Should().BeTrue();
        PrusaConnectLocalDevice failed = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync(d => d.DeviceId == DeviceA);
        failed.State.Should().Be(PrusaConnectLocalDeviceState.EnrollmentFailed);
        failed.PrinterId.Should().BeNull();
        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync(d => d.DeviceId == DeviceB)).State
            .Should().Be(PrusaConnectLocalDeviceState.Enrolled);
        (await _db.Printers.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Sync_UnexpectedFailure_RecordsErrorAndAttemptTime()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _ = await AddPrinterAsync(PrinterBackend.PrusaLink, "http://192.0.2.50");
        _serials.Failure = new InvalidOperationException("database exploded");
        _directory.Devices = [Device(DeviceA, "SN-A")];

        PrusaConnectLocalSyncResult? result = await CreateSync().SyncAsync(server.Id, default);

        result!.Succeeded.Should().BeFalse();
        result.Error.Should().Be(PrusaConnectLocalServerSyncService.UnexpectedFailure);
        PrusaConnectLocalServer stored = await _db.PrusaConnectLocalServers.AsNoTracking().SingleAsync();
        stored.LastSyncError.Should().Be(PrusaConnectLocalServerSyncService.UnexpectedFailure);
        stored.LastSyncAttemptAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Sync_UndecryptableKey_FailsWithoutContactingServer()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null);
        _db.ChangeTracker.Clear();
        PrusaConnectLocalServer tracked = await _db.PrusaConnectLocalServers.SingleAsync();
        tracked.EncryptedApiKey = "not-decryptable";
        _ = await _db.SaveChangesAsync();

        PrusaConnectLocalSyncResult? result = await CreateSync().SyncAsync(server.Id, default);

        result!.Error.Should().Be(PrusaConnectLocalServerSyncService.KeyUnreadable);
        _directory.ApiKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task Sync_AdoptsPrinterWhoseHostnameWasResolvedToAnIp()
    {
        const string hostOrigin = "http://pcl.example:8080";
        PrusaConnectLocalServer server = await AddServerAsync(null, hostOrigin);
        Printer created = await AddPrinterAsync(
            PrinterBackend.PrusaConnectLocal,
            $"http://192.0.2.10/api/v1/devices/{DeviceA:D}",
            port: 8080,
            originalServerUrl: $"{hostOrigin}/api/v1/devices/{DeviceA:D}");
        _directory.Devices = [Device(DeviceA, "SN-A")];

        PrusaConnectLocalSyncResult? result = await CreateSync().SyncAsync(server.Id, default);

        result!.Adopted.Should().Be(1);
        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync()).PrinterId.Should().Be(created.Id);
        _enroller.Requests.Should().BeEmpty();
        (await _db.Printers.AsNoTracking().SingleAsync()).ServerUrl.Should().Be(created.ServerUrl, "the resolved address is not rewritten");
    }

    [Fact]
    public void NormalizeBaseUrl_RejectsOriginsTooLongForDeviceUrls()
    {
        Action act = () => PrusaConnectLocalServerService.NormalizeBaseUrl($"http://{new string('a', 200)}.example");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task Sync_AutoEnrolDisabled_RecordsDevicesWithoutAddingPrinters()
    {
        PrusaConnectLocalServer server = await AddServerAsync(null, autoEnroll: false);
        _directory.Devices = [Device(DeviceA, "SN-A")];

        _ = await CreateSync().SyncAsync(server.Id, default);

        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync()).State.Should().Be(PrusaConnectLocalDeviceState.Discovered);
        _enroller.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task SyncAllEnabled_SkipsDisabledServers()
    {
        _ = await AddServerAsync(null, enabled: false);
        _directory.Devices = [Device(DeviceA, "SN-A")];

        IReadOnlyList<PrusaConnectLocalSyncResult> results = await CreateSync().SyncAllEnabledAsync(default);

        results.Should().BeEmpty();
        _directory.ApiKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task ServerService_StoresKeyProtectedAndNeverReturnsIt()
    {
        var service = new PrusaConnectLocalServerService(_db, _protector, _coordinator);

        PrusaConnectLocalServerDto dto = await service.CreateAsync(
            new CreatePrusaConnectLocalServerRequest { Name = "Farm PCL", BaseUrl = "HTTP://192.0.2.10:8080/", ApiKey = "secret" },
            default);

        dto.BaseUrl.Should().Be(Origin);
        dto.HasApiKey.Should().BeTrue();
        System.Text.Json.JsonSerializer.Serialize(dto).Should().NotContain("secret");
        PrusaConnectLocalServer stored = await _db.PrusaConnectLocalServers.AsNoTracking().SingleAsync();
        stored.EncryptedApiKey.Should().NotBe("secret");
        _protector.Unprotect(stored.EncryptedApiKey).Should().Be("secret");
        Func<Task> duplicate = () => service.CreateAsync(
            new CreatePrusaConnectLocalServerRequest { Name = "Again", BaseUrl = Origin }, default);
        await duplicate.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task ServerService_ChangingUrlKeepsNoStoredKeyWithoutANewKey()
    {
        var service = new PrusaConnectLocalServerService(_db, _protector, _coordinator);
        PrusaConnectLocalServerDto created = await service.CreateAsync(
            new CreatePrusaConnectLocalServerRequest { Name = "Farm PCL", BaseUrl = Origin, ApiKey = "secret" }, default);
        const string moved = "http://198.51.100.7:8080";

        Func<Task> blankKey = () => service.UpdateAsync(created.Id, new UpdatePrusaConnectLocalServerRequest { BaseUrl = moved }, default);
        await blankKey.Should().ThrowAsync<ArgumentException>().WithMessage(PrusaConnectLocalServerService.KeyRequiredForNewUrl);
        (await _db.PrusaConnectLocalServers.AsNoTracking().SingleAsync()).BaseUrl.Should().Be(Origin, "a rejected update changes nothing");

        PrusaConnectLocalServerDto? sameOrigin = await service.UpdateAsync(
            created.Id, new UpdatePrusaConnectLocalServerRequest { BaseUrl = "HTTP://192.0.2.10:8080/", Name = "Renamed" }, default);
        sameOrigin!.HasApiKey.Should().BeTrue("the saved origin keeps its key");

        PrusaConnectLocalServerDto? newKey = await service.UpdateAsync(
            created.Id, new UpdatePrusaConnectLocalServerRequest { BaseUrl = moved, ApiKey = "replacement" }, default);
        newKey!.BaseUrl.Should().Be(moved);
        _protector.Unprotect((await _db.PrusaConnectLocalServers.AsNoTracking().SingleAsync()).EncryptedApiKey).Should().Be("replacement");

        PrusaConnectLocalServerDto? cleared = await service.UpdateAsync(
            created.Id, new UpdatePrusaConnectLocalServerRequest { BaseUrl = Origin, ClearApiKey = true }, default);
        cleared!.HasApiKey.Should().BeFalse();
        cleared.BaseUrl.Should().Be(Origin);
    }

    [Fact]
    public void NormalizeBaseUrl_RejectsUserInfo()
    {
        string url = new UriBuilder("http", "192.0.2.10") { UserName = "user", Password = "pw" }.Uri.ToString();

        Action act = () => PrusaConnectLocalServerService.NormalizeBaseUrl(url);

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("ftp://192.0.2.10")]
    [InlineData("http://192.0.2.10/api/v1/devices")]
    [InlineData("http://192.0.2.10/?x=1")]
    [InlineData("not a url")]
    public void NormalizeBaseUrl_RejectsAnythingButAnOrigin(string url)
    {
        Action act = () => PrusaConnectLocalServerService.NormalizeBaseUrl(url);

        act.Should().Throw<ArgumentException>();
    }

    private static PrusaConnectLocalDeviceInfo Device(Guid id, string? serial) =>
        new(id, $"Printer {serial}", "MK4", serial, "6.2.0", true);

    private PrusaConnectLocalServerSyncService CreateSync()
    {
        _db.ChangeTracker.Clear();
        return new PrusaConnectLocalServerSyncService(
            _db,
            _protector,
            _serials,
            _enroller,
            _coordinator,
            NullLogger<PrusaConnectLocalServerSyncService>.Instance,
            _directory,
            _clock);
    }

    private async Task<PrusaConnectLocalServer> AddServerAsync(
        string? apiKey,
        string baseUrl = Origin,
        bool autoEnroll = true,
        bool enabled = true)
    {
        // Seed the catalog outside any enrolment: a failed enrolment rolls back everything it created.
        await EnsureCatalogAsync();
        PrusaConnectLocalServer server = new()
        {
            Id = Guid.NewGuid(),
            Name = baseUrl,
            BaseUrl = baseUrl,
            EncryptedApiKey = apiKey is null ? null : _protector.Protect(apiKey),
            AutoEnrollEnabled = autoEnroll,
            IsEnabled = enabled,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        _ = _db.PrusaConnectLocalServers.Add(server);
        _ = await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return server;
    }

    private async Task EnsureCatalogAsync()
    {
        if (_manufacturerId != Guid.Empty)
        {
            return;
        }

        (_manufacturerId, _modelId) = await AppDbTestHelpers.GetUnknownCatalogIdsAsync(_db);
        if (_manufacturerId == Guid.Empty || _modelId == Guid.Empty)
        {
            Manufacturer manufacturer = new() { Id = Guid.NewGuid(), Name = "Prusa" };
            PrinterModel model = new() { Id = Guid.NewGuid(), Name = "MK4", ManufacturerId = manufacturer.Id };
            _ = _db.Manufacturers.Add(manufacturer);
            _ = _db.PrinterModels.Add(model);
            _ = await _db.SaveChangesAsync();
            (_manufacturerId, _modelId) = (manufacturer.Id, model.Id);
        }
    }

    private async Task<Printer> AddPrinterAsync(PrinterBackend backend, string serverUrl, int port = 80, string? apiKey = null, string? originalServerUrl = null, string? modelName = null, bool enabled = true, string? name = null)
    {
        await EnsureCatalogAsync();
        Guid modelId = _modelId;
        if (modelName is not null)
        {
            PrinterModel? model = await _db.PrinterModels.FirstOrDefaultAsync(m => m.Name == modelName);
            if (model is null)
            {
                model = new PrinterModel { Id = Guid.NewGuid(), Name = modelName, ManufacturerId = _manufacturerId };
                _ = _db.PrinterModels.Add(model);
            }

            modelId = model.Id;
        }

        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = name ?? $"{backend} {serverUrl}",
            ServerUrl = serverUrl,
            OriginalServerUrl = originalServerUrl,
            BackendPort = port,
            Backend = (int)backend,
            ApiKey = apiKey,
            IsEnabled = enabled,
            ManufacturerId = _manufacturerId,
            ModelId = modelId,
        };
        _ = _db.Printers.Add(printer);
        _ = await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return printer;
    }

    /// <summary>Gives the coordinator its own contexts over the test's single in-memory connection.</summary>
    private sealed class SharedConnectionFactory(AppDbContext db) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(db.Database.GetDbConnection()).Options);
    }

    private sealed class FakeProtector : ISensitiveDataProtector
    {
        public string? Protect(string? plainText) => plainText is null ? null : "protected:" + plainText;

        public string? Unprotect(string? protectedText) =>
            protectedText is not null && protectedText.StartsWith("protected:", StringComparison.Ordinal)
                ? protectedText["protected:".Length..]
                : protectedText;
    }

    private sealed class FakeDirectory : IPrusaConnectLocalDeviceDirectory
    {
        public IReadOnlyList<PrusaConnectLocalDeviceInfo> Devices { get; set; } = [];

        public PrusaConnectLocalListingCompleteness Completeness { get; set; } = PrusaConnectLocalListingCompleteness.Complete;

        public Exception? Failure { get; set; }

        public List<string?> ApiKeys { get; } = [];

        public List<Uri> Origins { get; } = [];

        public Task<PrusaConnectLocalDeviceListing> ListDevicesAsync(Uri origin, string? apiKey, CancellationToken ct)
        {
            ApiKeys.Add(apiKey);
            Origins.Add(origin);
            return Failure is null
                ? Task.FromResult(new PrusaConnectLocalDeviceListing(Devices, Completeness))
                : Task.FromException<PrusaConnectLocalDeviceListing>(Failure);
        }
    }

    private sealed class FakeSerialReader : IPrinterSerialReader
    {
        public Dictionary<Guid, string?> Serials { get; } = [];

        public Exception? Failure { get; set; }

        public Task<string?> TryReadSerialAsync(Printer printer, CancellationToken ct) =>
            Failure is null ? Task.FromResult(Serials.GetValueOrDefault(printer.Id)) : Task.FromException<string?>(Failure);
    }

    /// <summary>Runs a sync once, just before the first device query executes, to land it between two reads.</summary>
    private sealed class SyncBeforeDeviceRead(Func<Task> sync) : DbCommandInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (!Ran && command.CommandText.Contains("FROM \"PrusaConnectLocalDevices\"", StringComparison.Ordinal))
            {
                Ran = true;
                await sync();
            }

            return result;
        }
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeEnroller(PrusaConnectLocalServerSyncServiceTests owner) : IPrusaConnectLocalPrinterEnroller
    {
        public List<PrusaConnectLocalEnrollmentRequest> Requests { get; } = [];

        /// <summary>Runs before each enrolment, while the sync is in progress.</summary>
        public Func<Task>? BeforeEnroll { get; set; }

        /// <summary>Leaves an added printer tracked and throws, like a failed insert.</summary>
        public Guid? FailAfterAdd { get; set; }

        /// <summary>Returns a staged printer whose insert fails when the sync saves it.</summary>
        public Guid? StageInvalidFor { get; set; }

        public async Task<Guid> EnrollAsync(PrusaConnectLocalEnrollmentRequest request, CancellationToken ct)
        {
            if (BeforeEnroll is not null)
            {
                await BeforeEnroll();
            }

            Requests.Add(request);
            await owner.EnsureCatalogAsync();
            Printer printer = new()
            {
                Id = Guid.NewGuid(),
                Name = request.Device.Name ?? "Prusa",
                ServerUrl = Farm.Infrastructure.Services.Printers.PrusaConnectLocalDeviceUrl.Build(request.Origin, request.Device.DeviceId),
                BackendPort = request.Origin.Port,
                Backend = (int)PrinterBackend.PrusaConnectLocal,
                ManufacturerId = owner._manufacturerId,
                ModelId = owner._modelId,
            };
            _ = owner._db.Printers.Add(printer);
            if (FailAfterAdd == request.Device.DeviceId)
            {
                throw new DbUpdateException("synthetic insert failure");
            }

            if (StageInvalidFor == request.Device.DeviceId)
            {
                // Staged but unsaved, with a dangling foreign key, so the sync's own save fails.
                printer.ManufacturerId = Guid.NewGuid();
                return printer.Id;
            }

            _ = await owner._db.SaveChangesAsync(ct);
            return printer.Id;
        }
    }
}
