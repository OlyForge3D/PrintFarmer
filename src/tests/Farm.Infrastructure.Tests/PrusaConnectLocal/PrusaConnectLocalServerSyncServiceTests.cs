using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.PrusaConnectLocal;
using Farm.Infrastructure.Services.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Infrastructure.Tests.PrusaConnectLocal;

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
    private Guid _manufacturerId;
    private Guid _modelId;

    public PrusaConnectLocalServerSyncServiceTests()
    {
        _enroller = new FakeEnroller(this);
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
        _directory.Failure = new HttpRequestException("secret detail http://user:pw@host", null, System.Net.HttpStatusCode.Unauthorized);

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
        Printer prusaLink = await AddPrinterAsync(PrinterBackend.PrusaLink, "http://192.0.2.50");
        _directory.Devices = [Device(DeviceA, "SN-A")];

        _ = await CreateSync().SyncAsync(server.Id, default);
        PrusaConnectLocalDevice unverified = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        _serials.Serials[prusaLink.Id] = "SN-OTHER";
        _ = await CreateSync().SyncAsync(server.Id, default);

        unverified.State.Should().Be(PrusaConnectLocalDeviceState.IdentityUnverified);
        unverified.ConflictPrinterId.Should().Be(prusaLink.Id);
        PrusaConnectLocalDevice enrolled = await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync();
        enrolled.State.Should().Be(PrusaConnectLocalDeviceState.Enrolled);
        _enroller.Requests.Should().ContainSingle();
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
        _ = await new PrusaConnectLocalServerService(_db, _protector).RetryDeviceAsync(server.Id, removed.Id, default);
        _ = await CreateSync().SyncAsync(server.Id, default);

        removed.State.Should().Be(PrusaConnectLocalDeviceState.Removed);
        _enroller.Requests.Should().HaveCount(2);
        (await _db.PrusaConnectLocalDevices.AsNoTracking().SingleAsync()).State.Should().Be(PrusaConnectLocalDeviceState.Enrolled);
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
        var service = new PrusaConnectLocalServerService(_db, _protector);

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

    [Theory]
    [InlineData("ftp://192.0.2.10")]
    [InlineData("http://user:pw@192.0.2.10")]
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
            NullLogger<PrusaConnectLocalServerSyncService>.Instance,
            _directory);
    }

    private async Task<PrusaConnectLocalServer> AddServerAsync(
        string? apiKey,
        string baseUrl = Origin,
        bool autoEnroll = true,
        bool enabled = true)
    {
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

    private async Task<Printer> AddPrinterAsync(PrinterBackend backend, string serverUrl, int port = 80, string? apiKey = null)
    {
        await EnsureCatalogAsync();
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = $"{backend} {serverUrl}",
            ServerUrl = serverUrl,
            BackendPort = port,
            Backend = (int)backend,
            ApiKey = apiKey,
            ManufacturerId = _manufacturerId,
            ModelId = _modelId,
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

    private sealed class FakeDirectory : IPrusaConnectLocalDeviceDirectory
    {
        public IReadOnlyList<PrusaConnectLocalDeviceInfo> Devices { get; set; } = [];

        public Exception? Failure { get; set; }

        public List<string?> ApiKeys { get; } = [];

        public Task<IReadOnlyList<PrusaConnectLocalDeviceInfo>> ListDevicesAsync(Uri origin, string? apiKey, CancellationToken ct)
        {
            ApiKeys.Add(apiKey);
            return Failure is null ? Task.FromResult(Devices) : Task.FromException<IReadOnlyList<PrusaConnectLocalDeviceInfo>>(Failure);
        }
    }

    private sealed class FakeSerialReader : IPrinterSerialReader
    {
        public Dictionary<Guid, string?> Serials { get; } = [];

        public Task<string?> TryReadSerialAsync(Printer printer, CancellationToken ct) =>
            Task.FromResult(Serials.GetValueOrDefault(printer.Id));
    }

    private sealed class FakeEnroller(PrusaConnectLocalServerSyncServiceTests owner) : IPrusaConnectLocalPrinterEnroller
    {
        public List<PrusaConnectLocalEnrollmentRequest> Requests { get; } = [];

        public async Task<Guid> EnrollAsync(PrusaConnectLocalEnrollmentRequest request, CancellationToken ct)
        {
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
            _ = await owner._db.SaveChangesAsync(ct);
            return printer.Id;
        }
    }
}
