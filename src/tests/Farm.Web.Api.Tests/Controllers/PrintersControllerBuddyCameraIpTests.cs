using System.Net;
using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Printers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Farm.Web.Api.Tests.Controllers;

/// <summary>
/// Integration tests verifying that PUT /api/printers/{id} validates BuddyCameraIp
/// against injection payloads and correctly handles the clear (empty-string) case.
/// </summary>
[Trait("Category", "Integration")]
public class PrintersControllerBuddyCameraIpTests : IClassFixture<PrintersControllerBuddyCameraIpTests.BuddyFactory>, IAsyncLifetime
{
    private readonly BuddyFactory _factory;
    private HttpClient? _client;

    public PrintersControllerBuddyCameraIpTests(BuddyFactory factory)
    {
        _factory = factory;
    }

    public async Task InitializeAsync()
    {
        _factory.Relay.Available = false;
        _factory.Relay.Sources.Clear();
        _factory.Relay.AfterRegistration = null;
        _factory.Relay.RemovalToken = default;
        _factory.Relay.LoseNextResponse = false;
        await _factory.ResetDataAsync();
        _client = await _factory.CreateAdminClientAsync();
    }

    public Task DisposeAsync()
    {
        _client?.Dispose();
        return Task.CompletedTask;
    }

    private async Task<Guid> SeedPrinterAsync()
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        string suffix = Guid.NewGuid().ToString("N")[..8];

        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = $"Mfr-{suffix}" };
        db.Manufacturers.Add(manufacturer);
        await db.SaveChangesAsync();

        var model = new PrinterModel
        {
            Id = Guid.NewGuid(),
            Name = $"Model-{suffix}",
            ManufacturerId = manufacturer.Id
        };
        db.PrinterModels.Add(model);
        await db.SaveChangesAsync();

        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = $"printer-{suffix}",
            ServerUrl = $"http://printer-{suffix}.local",
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
        };
        db.Printers.Add(printer);
        await db.SaveChangesAsync();

        return printer.Id;
    }

    [Fact]
    public async Task UpdatePrinter_BuddyCameraIp_WhenValidIp_ReturnsOk()
    {
        Guid id = await SeedPrinterAsync();
        var dto = new UpdatePrinterDto(BuddyCameraIp: "192.168.1.100");

        HttpResponseMessage response = await PutPrinterAsync(id, dto);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task UpdatePrinter_BuddyCameraIp_WhenValidHostname_ReturnsOk()
    {
        Guid id = await SeedPrinterAsync();
        var dto = new UpdatePrinterDto(BuddyCameraIp: "myprinter.local");

        HttpResponseMessage response = await PutPrinterAsync(id, dto);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task UpdatePrinter_BuddyCameraIp_WhenEmptyString_ReturnsOkAndClearsCamera()
    {
        Guid id = await SeedPrinterAsync();
        var dto = new UpdatePrinterDto(BuddyCameraIp: "");

        HttpResponseMessage response = await PutPrinterAsync(id, dto);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("http://192.168.1.100/snapshot")]
    [InlineData("rtsp://192.168.1.100/live")]
    [InlineData("file:///etc/passwd")]
    public async Task UpdatePrinter_BuddyCameraIp_WhenContainsScheme_ReturnsBadRequest(string injection)
    {
        Guid id = await SeedPrinterAsync();
        var dto = new UpdatePrinterDto(BuddyCameraIp: injection);

        HttpResponseMessage response = await PutPrinterAsync(id, dto);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("192.168.1.100/snapshot")]
    [InlineData("192.168.1.100\\share")]
    [InlineData("user@192.168.1.100")]
    [InlineData("192.168.1.100?query=1")]
    [InlineData("192.168.1.100#frag")]
    public async Task UpdatePrinter_BuddyCameraIp_WhenContainsInjectionChars_ReturnsBadRequest(string injection)
    {
        Guid id = await SeedPrinterAsync();
        var dto = new UpdatePrinterDto(BuddyCameraIp: injection);

        HttpResponseMessage response = await PutPrinterAsync(id, dto);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task UpdatePrinter_BuddyCameraIp_WhenBadRequest_ResponseBodyDoesNotEchoInput()
    {
        Guid id = await SeedPrinterAsync();
        string injection = "http://evil.example.com/payload";
        var dto = new UpdatePrinterDto(BuddyCameraIp: injection);

        HttpResponseMessage response = await PutPrinterAsync(id, dto);
        string body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.Should().NotContain(injection, because: "raw user input must not be reflected in error responses");
    }

    // IPv6 acceptance tests (#267)

    [Theory]
    [InlineData("2001:db8::1")]
    [InlineData("[2001:db8::1]")]
    [InlineData("::1")]
    public async Task UpdatePrinter_BuddyCameraIp_WhenValidIpv6_ReturnsOk(string ipv6)
    {
        Guid id = await SeedPrinterAsync();
        var dto = new UpdatePrinterDto(BuddyCameraIp: ipv6);

        HttpResponseMessage response = await PutPrinterAsync(id, dto);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("notanip:colon")]
    [InlineData("hostname:with:colons")]
    public async Task UpdatePrinter_BuddyCameraIp_WhenHostnameContainsColon_ReturnsBadRequest(string injection)
    {
        Guid id = await SeedPrinterAsync();
        var dto = new UpdatePrinterDto(BuddyCameraIp: injection);

        HttpResponseMessage response = await PutPrinterAsync(id, dto);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task UpdatePrinter_ClearsBuddyCameraIp_WhenCameraHasSnapshots_Succeeds()
    {
        // Arrange: printer with a PrusaLink buddy camera + one snapshot row
        Guid printerId = await SeedPrinterAsync();

        await using (AsyncServiceScope scope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var camera = new Camera
            {
                Id = Guid.NewGuid(),
                PrinterLinks = { new CameraPrinter { PrinterId = printerId, IsPrimary = true } },
                Name = "Buddy Camera",
                Source = CameraSource.PrusaLink,
                StreamUrl = "rtsp://192.168.1.50:554/live/",
            };
            db.Cameras.Add(camera);
            await db.SaveChangesAsync();

            var snapshot = new CameraSnapshot
            {
                Id = Guid.NewGuid(),
                PrinterId = printerId,
                CameraId = camera.Id,
                EventType = "test",
                FilePath = "/snapshots/test.jpg",
                CapturedAt = DateTime.UtcNow,
            };
            db.CameraSnapshots.Add(snapshot);
            await db.SaveChangesAsync();

            // Also stamp BuddyCameraIp on the printer row so the service finds an existing camera
            var printer = await db.Printers.FindAsync(printerId);
            printer!.BuddyCameraIp = "192.168.1.50";
            await db.SaveChangesAsync();
        }

        // Act: clear BuddyCameraIp — this would throw FK violation before the fix
        var dto = new UpdatePrinterDto(BuddyCameraIp: "");
        HttpResponseMessage response = await PutPrinterAsync(printerId, dto);

        // Assert: succeeds and camera + snapshot rows are gone
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        await using (AsyncServiceScope scope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Cameras.Where(c => c.PrinterLinks.Any(l => l.PrinterId == printerId)).Should().BeEmpty(
                because: "the buddy camera must be removed when BuddyCameraIp is cleared");
            db.CameraSnapshots.Where(s => s.PrinterId == printerId).Should().BeEmpty(
                because: "snapshots must be pre-deleted to avoid FK violation on the Restrict constraint");
        }
    }

    [Fact]
    public async Task UpdatePrinter_BuddyCameraIp_WhenValidIp_CreatesCameraRowInDb()
    {
        // Arrange
        Guid printerId = await SeedPrinterAsync();
        const string ip = "192.168.10.55";
        var dto = new UpdatePrinterDto(BuddyCameraIp: ip);

        // Act
        HttpResponseMessage response = await PutPrinterAsync(printerId, dto);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Assert: re-query in a fresh scope to avoid first-level cache hits
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        List<Camera> cameras = await db.Cameras
            .Where(c => c.PrinterLinks.Any(l => l.PrinterId == printerId) && c.Source == CameraSource.PrusaLink)
            .ToListAsync();

        cameras.Should().ContainSingle(because: "a single Buddy camera row must be created for the printer");
        Camera cam = cameras[0];
        cam.StreamUrl.Should().Be($"rtsp://{ip}:554/live",
            because: "the RTSP stream URL must encode the supplied IP on the standard buddy port");
        cam.IsEnabled.Should().BeTrue(because: "newly created Buddy cameras must be enabled by default");

        Printer? printer = await db.Printers.FindAsync(printerId);
        printer!.BuddyCameraIp.Should().Be(ip,
            because: "BuddyCameraIp on the Printer row must be persisted after the update");
    }

    [Fact]
    public async Task UpdatePrinter_BuddyCameraIp_WhenCleared_RemovesCameraRowFromDb()
    {
        // Arrange: set an IP first so a camera row exists
        Guid printerId = await SeedPrinterAsync();
        HttpResponseMessage setupResponse = await PutPrinterAsync(
            printerId,
            new UpdatePrinterDto(BuddyCameraIp: "10.0.0.1"));
        Assert.True(setupResponse.IsSuccessStatusCode, $"setup failed: {await setupResponse.Content.ReadAsStringAsync()}");

        // Arrange: also seed a non-PrusaLink camera on the same printer (Vasquez #3)
        await using (AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var customCamera = new Camera
            {
                Id = Guid.NewGuid(),
                PrinterLinks = { new CameraPrinter { PrinterId = printerId, IsPrimary = true } },
                Name = "Custom Camera",
                Source = CameraSource.Standalone,
                StreamUrl = "rtsp://custom.local:554/live/",
                IsEnabled = true,
            };
            seedDb.Cameras.Add(customCamera);
            await seedDb.SaveChangesAsync();
        }

        // Act: clear the IP
        HttpResponseMessage response = await PutPrinterAsync(
            printerId,
            new UpdatePrinterDto(BuddyCameraIp: ""));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Assert: camera row must be gone and BuddyCameraIp must be null
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        List<Camera> cameras = await db.Cameras
            .Where(c => c.PrinterLinks.Any(l => l.PrinterId == printerId) && c.Source == CameraSource.PrusaLink)
            .ToListAsync();

        cameras.Should().BeEmpty(because: "clearing BuddyCameraIp must delete the Buddy camera row from the Cameras table");

        Printer? printer = await db.Printers.FindAsync(printerId);
        printer!.BuddyCameraIp.Should().BeNull(because: "BuddyCameraIp on the Printer row must be nulled after the clear");

        // Vasquez #3: non-PrusaLink camera on same printer must survive the clear
        List<Camera> survivingCameras = await db.Cameras
            .Where(c => c.PrinterLinks.Any(l => l.PrinterId == printerId) && c.Source == CameraSource.Standalone)
            .ToListAsync();
        survivingCameras.Should().ContainSingle(because: "clearing BuddyCameraIp must not remove cameras from other sources");
        survivingCameras[0].StreamUrl.Should().Be("rtsp://custom.local:554/live/",
            because: "the non-PrusaLink camera's stream URL must be unchanged after the clear");
    }

    [Fact]
    public async Task UpdatePrinter_BuddyCameraIp_DoesNotAffectOtherPrintersCameras()
    {
        // Arrange: two independent printers; give printer A an existing Buddy camera
        Guid printerAId = await SeedPrinterAsync();
        Guid printerBId = await SeedPrinterAsync();

        HttpResponseMessage setupResponseA = await PutPrinterAsync(
            printerAId,
            new UpdatePrinterDto(BuddyCameraIp: "172.16.0.1"));
        Assert.True(setupResponseA.IsSuccessStatusCode, $"setup failed: {await setupResponseA.Content.ReadAsStringAsync()}");

        // Act: update printer B's BuddyCameraIp — must not touch printer A
        HttpResponseMessage response = await PutPrinterAsync(
            printerBId,
            new UpdatePrinterDto(BuddyCameraIp: "172.16.0.2"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Assert: printer A's Buddy camera is unaffected
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        List<Camera> camerasA = await db.Cameras
            .Where(c => c.PrinterLinks.Any(l => l.PrinterId == printerAId) && c.Source == CameraSource.PrusaLink)
            .ToListAsync();

        camerasA.Should().ContainSingle(because: "printer A's Buddy camera must not be touched when printer B is updated");
        camerasA[0].StreamUrl.Should().Be("rtsp://172.16.0.1:554/live",
            because: "printer A's stream URL must remain unchanged after printer B is updated");
    }

    /// <summary>
    /// Vasquez blocker #1: a stale disabled PrusaLink camera row must be re-enabled (not duplicated)
    /// when a new BuddyCameraIp is set on the printer.
    /// </summary>
    [Fact]
    public async Task UpdatePrinter_BuddyCameraIp_WhenStaleDisabledRowExists_ReEnablesCamera()
    {
        // Arrange: printer with a pre-existing PrusaLink camera that has IsEnabled = false
        Guid printerId = await SeedPrinterAsync();

        await using (AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

            var staleCamera = new Camera
            {
                Id = Guid.NewGuid(),
                PrinterLinks = { new CameraPrinter { PrinterId = printerId, IsPrimary = true } },
                Name = "Stale Buddy Camera",
                Source = CameraSource.PrusaLink,
                StreamUrl = "rtsp://10.0.0.1:554/live/",
                IsEnabled = false,
            };
            seedDb.Cameras.Add(staleCamera);

            var printer = await seedDb.Printers.FindAsync(printerId);
            printer!.BuddyCameraIp = "10.0.0.1";
            await seedDb.SaveChangesAsync();

        }

        // Act: set a new BuddyCameraIp
        HttpResponseMessage response = await PutPrinterAsync(
            printerId,
            new UpdatePrinterDto(BuddyCameraIp: "10.0.0.2"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Assert: single camera row, updated URL, re-enabled
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        List<Camera> cameras = await db.Cameras
            .Where(c => c.PrinterLinks.Any(l => l.PrinterId == printerId) && c.Source == CameraSource.PrusaLink)
            .ToListAsync();

        cameras.Should().ContainSingle(because: "the existing disabled row must be updated in place — not duplicated");
        Camera cam = cameras[0];
        cam.StreamUrl.Should().Be("rtsp://10.0.0.2:554/live",
            because: "the stream URL must reflect the new IP");
        cam.IsEnabled.Should().BeTrue(
            because: "a stale disabled Buddy camera must be re-enabled when a new IP is assigned");
    }

    /// <summary>
    /// Vasquez blocker #2: changing an existing BuddyCameraIp must update the existing camera row
    /// in place — it must not create a duplicate row.
    /// </summary>
    [Fact]
    public async Task UpdatePrinter_BuddyCameraIp_WhenIpChanges_UpdatesExistingCameraRow()
    {
        // Arrange: printer with an existing active PrusaLink Buddy camera
        Guid printerId = await SeedPrinterAsync();
        HttpResponseMessage setupResponse = await PutPrinterAsync(
            printerId,
            new UpdatePrinterDto(BuddyCameraIp: "10.0.0.1"));
        Assert.True(setupResponse.IsSuccessStatusCode, $"setup failed: {await setupResponse.Content.ReadAsStringAsync()}");

        // Act: update to a different IP
        HttpResponseMessage response = await PutPrinterAsync(
            printerId,
            new UpdatePrinterDto(BuddyCameraIp: "10.0.0.2"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Assert: still exactly one PrusaLink camera row, stream URL points to new IP
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        List<Camera> cameras = await db.Cameras
            .Where(c => c.PrinterLinks.Any(l => l.PrinterId == printerId) && c.Source == CameraSource.PrusaLink)
            .ToListAsync();

        cameras.Should().ContainSingle(because: "changing the IP must update the existing row, not create a duplicate");
        cameras[0].StreamUrl.Should().Be("rtsp://10.0.0.2:554/live",
            because: "the stream URL must be updated to reflect the new IP");
    }

    [Fact]
    public async Task UpdatePrinter_BuddyCameraIp_WhenExistingUrlHasTrailingSlash_UpdatesSameCamera()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid cameraId = Guid.NewGuid();
        await using (AsyncServiceScope scope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Cameras.Add(new Camera
            {
                Id = cameraId,
                Name = "Buddy Camera",
                Source = CameraSource.PrusaLink,
                StreamUrl = "rtsp://camera.example:554/live/",
                PrinterLinks = { new CameraPrinter { PrinterId = printerId, IsPrimary = true } },
            });
            Printer printer = (await db.Printers.FindAsync(printerId))!;
            printer.BuddyCameraIp = "camera.example";
            await db.SaveChangesAsync();
        }

        HttpResponseMessage response = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: "camera.example"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await using AsyncServiceScope verifyScope = _factory.Services.CreateAsyncScope();
        AppDbContext verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Camera camera = await verifyDb.Cameras.SingleAsync(c => c.Id == cameraId);
        camera.StreamUrl.Should().Be("rtsp://camera.example:554/live");
    }

    [Fact]
    public async Task UpdatePrinter_BuddyCameraIp_WhenNewCamera_IsEnabledForMobilePreview()
    {
        Guid printerId = await SeedPrinterAsync();
        _factory.Relay.Available = true;
        using HttpResponseMessage setup = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: "camera.example"));
        setup.EnsureSuccessStatusCode();

        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Camera camera = await db.Cameras.SingleAsync(c => c.PrinterLinks.Any(l => l.PrinterId == printerId));
        camera.IsEnabled.Should().BeTrue();
        using HttpResponseMessage metadata = await _client!.GetAsync($"/api/printers/{printerId}/camera/url");
        metadata.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("camera.example", "camera.example", "rtsp://camera.example:554/live/", true)]
    [InlineData("camera.example", "camera.example", "rtsp://camera.example:554/live/", false)]
    [InlineData("camera.example", "camera.example", "rtsp://camera.example:554/live", false)]
    [InlineData("camera.example", "CAMERA.example", "rtsp://camera.example:554/live", true)]
    [InlineData("2001:db8::1", "[2001:db8:0::1]", "rtsp://[2001:db8::1]:554/live/", true)]
    [InlineData(null, "camera.example", "rtsp://camera.example:554/live/", true)]
    public async Task UpdatePrinter_DisabledBuddySameHost_StaysDisabledThroughRepairAndRetry(
        string? previousHost, string host, string original, bool relayInitiallyAvailable)
    {
        Guid printerId = await SeedPrinterAsync();
        Guid cameraId = Guid.NewGuid();
        string proxy = $"/api/printers/{printerId}/camera";
        BuddyRelay relay = _factory.Relay;
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Cameras.Add(new Camera
        {
            Id = cameraId,
            Name = "Disabled Buddy",
            Source = CameraSource.PrusaLink,
            IsEnabled = false,
            StreamUrl = original,
            SnapshotUrl = relay.GetSnapshotUrl(cameraId),
            PrinterLinks = { new CameraPrinter { PrinterId = printerId, IsPrimary = true } },
        });
        (await db.Printers.FindAsync(printerId))!.BuddyCameraIp = previousHost;
        await db.SaveChangesAsync();

        using HttpResponseMessage before = await _client!.GetAsync($"{proxy}/url");
        before.StatusCode.Should().Be(HttpStatusCode.NotFound);

        foreach (bool available in new[] { relayInitiallyAvailable, true })
        {
            relay.Available = available;
            using HttpResponseMessage edit = await PutPrinterAsync(printerId, new UpdatePrinterDto(Notes: "Routine edit", BuddyCameraIp: host));
            edit.EnsureSuccessStatusCode();

            Camera saved = await db.Cameras.AsNoTracking().SingleAsync(c => c.PrinterLinks.Any(l => l.PrinterId == printerId));
            saved.Id.Should().Be(cameraId);
            saved.StreamUrl.Should().Be($"rtsp://{host}:554/live");
            using HttpResponseMessage metadata = await _client.GetAsync($"{proxy}/url");
            using HttpResponseMessage snapshot = await _client.GetAsync($"{proxy}/snapshot");
            (saved.IsEnabled, metadata.StatusCode, snapshot.StatusCode).Should().Be(
                (false, HttpStatusCode.NotFound, HttpStatusCode.NotFound));
        }
    }

    [Theory]
    [InlineData("old.example", "new.example", "rtsp://new.example:554/live", true)]
    [InlineData("old.example", "new.example", "rtsp://new.example:554/live/", true)]
    [InlineData("old.example", "old.example", "rtsp://new.example:554/live", false)]
    public async Task UpdatePrinter_DisabledBuddy_ReEnablesOnlyWhenTheConfiguredHostChanges(
        string previousHost, string host, string original, bool reEnabled)
    {
        Guid printerId = await SeedPrinterAsync();
        Guid cameraId = Guid.NewGuid();
        _factory.Relay.Available = true;
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Cameras.Add(new Camera
        {
            Id = cameraId,
            Name = "Disabled Buddy",
            Source = CameraSource.PrusaLink,
            IsEnabled = false,
            // The camera editor can move the stream without changing the printer's Buddy host.
            StreamUrl = original,
            PrinterLinks = { new CameraPrinter { PrinterId = printerId, IsPrimary = true } },
        });
        (await db.Printers.FindAsync(printerId))!.BuddyCameraIp = previousHost;
        await db.SaveChangesAsync();

        using HttpResponseMessage edit = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: host));
        edit.EnsureSuccessStatusCode();

        Camera saved = await db.Cameras.AsNoTracking().SingleAsync(c => c.PrinterLinks.Any(l => l.PrinterId == printerId));
        saved.Id.Should().Be(cameraId);
        saved.StreamUrl.Should().Be($"rtsp://{host}:554/live");
        using HttpResponseMessage metadata = await _client!.GetAsync($"/api/printers/{printerId}/camera/url");
        (saved.IsEnabled, metadata.StatusCode).Should().Be(
            (reEnabled, reEnabled ? HttpStatusCode.OK : HttpStatusCode.NotFound));
    }

    [Fact]
    public async Task UpdatePrinter_BuddyCameraIp_WhenHostChangesWithoutRelay_DropsTheRelaySnapshotOfTheOldHost()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid cameraId = Guid.NewGuid();
        await using (AsyncServiceScope scope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Cameras.Add(new Camera
            {
                Id = cameraId,
                Name = "Buddy Camera",
                Source = CameraSource.PrusaLink,
                StreamUrl = "rtsp://old.example:554/live",
                SnapshotUrl = $"http://go2rtc:1984/api/frame.jpeg?src={cameraId}",
                PrinterLinks = { new CameraPrinter { PrinterId = printerId, IsPrimary = true } },
            });
            Printer printer = (await db.Printers.FindAsync(printerId))!;
            printer.BuddyCameraIp = "old.example";
            await db.SaveChangesAsync();
        }

        // The test host has no relay, so registering the new host cannot succeed.
        HttpResponseMessage response = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: "new.example"));

        response.StatusCode.Should().Be(HttpStatusCode.OK, "saving the printer must not depend on the relay");
        await using AsyncServiceScope verifyScope = _factory.Services.CreateAsyncScope();
        AppDbContext verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Camera camera = await verifyDb.Cameras.SingleAsync(c => c.Id == cameraId);
        camera.StreamUrl.Should().Be("rtsp://new.example:554/live");
        camera.SnapshotUrl.Should().BeNull("the relay may still serve the old host under this camera's name");
    }

    [Theory]
    [InlineData("rtsp://old.example:554/live")]
    [InlineData("rtsp://camera.example:554/live/")]
    [InlineData("rtsp://camera.example:554/live")]
    public async Task UpdatePrinter_ResavingBuddyHost_RestoresMobileSnapshot(string original)
    {
        const string host = "camera.example";
        const string target = "rtsp://camera.example:554/live";
        HttpClient client = _client!;
        Guid printerId = await SeedPrinterAsync();
        Guid cameraId = Guid.NewGuid();
        string proxy = $"/api/printers/{printerId}/camera";
        BuddyRelay relay = _factory.Relay;
        relay.Sources[cameraId] = original;
        await using (AsyncServiceScope scope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Cameras.Add(new Camera
            {
                Id = cameraId,
                Name = "Buddy",
                Source = CameraSource.PrusaLink,
                StreamUrl = original,
                SnapshotUrl = relay.GetSnapshotUrl(cameraId),
                PrinterLinks = { new CameraPrinter { PrinterId = printerId, IsPrimary = true } },
            });
            (await db.Printers.FindAsync(printerId))!.BuddyCameraIp = new Uri(original).Host;
            await db.SaveChangesAsync();
        }

        if (original == target)
        {
            relay.Sources.Clear(); // A restart loses the registration, not the persisted URL.
            using HttpResponseMessage missing = await client.GetAsync($"{proxy}/snapshot");
            missing.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        }
        else
        {
            using HttpResponseMessage offline = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: host));
            offline.StatusCode.Should().Be(HttpStatusCode.OK);
            JsonElement unavailable = await client.GetFromJsonAsync<JsonElement>($"{proxy}/url");
            unavailable.GetProperty("streamFormat").GetString().Should().Be("Rtsp");
            unavailable.GetProperty("accessMode").GetString().Should().Be("StreamOnly");
            unavailable.TryGetProperty("snapshotUrl", out _).Should().BeFalse();
            using HttpResponseMessage missing = await client.GetAsync($"{proxy}/snapshot");
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        relay.Available = true;
        using HttpResponseMessage retry = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: host));
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonElement metadata = await client.GetFromJsonAsync<JsonElement>($"{proxy}/url");
        metadata.GetProperty("streamFormat").GetString().Should().Be("Rtsp");
        metadata.GetProperty("accessMode").GetString().Should().Be("StreamAndSnapshot");
        metadata.GetProperty("snapshotStrategy").GetString().Should().Be("DirectUrl");
        metadata.GetProperty("streamUrl").GetString().Should().Be($"{proxy}/stream");
        string? snapshot = metadata.GetProperty("snapshotUrl").GetString();
        snapshot.Should().Be($"{proxy}/snapshot");
        using HttpResponseMessage frame = await client.GetAsync(snapshot);
        frame.StatusCode.Should().Be(HttpStatusCode.OK);
        frame.Content.Headers.ContentType!.MediaType.Should().Be("image/jpeg");
        (await frame.Content.ReadAsByteArrayAsync()).Should().Equal(BuddyRelay.Frame);
        relay.Sources.Should().ContainSingle().Which.Should().Be(new KeyValuePair<Guid, string>(cameraId, target));
        await using AsyncServiceScope verify = _factory.Services.CreateAsyncScope();
        Camera saved = await verify.ServiceProvider.GetRequiredService<AppDbContext>().Cameras
            .SingleAsync(c => c.PrinterLinks.Any(l => l.PrinterId == printerId));
        saved.Id.Should().Be(cameraId);
        saved.StreamUrl.Should().Be(target);
        saved.SnapshotUrl.Should().Be(relay.GetSnapshotUrl(cameraId));
    }

    [Fact]
    public async Task UpdatePrinter_BuddyHostChanges_KeepsIndependentSnapshot()
    {
        Guid printerId = await SeedPrinterAsync();
        const string snapshot = "http://camera.example/independent.jpg";
        using HttpResponseMessage setup = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: "old.example"));
        setup.EnsureSuccessStatusCode();
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Camera camera = await db.Cameras.SingleAsync(c => c.PrinterLinks.Any(l => l.PrinterId == printerId));
        camera.SnapshotUrl = snapshot;
        await db.SaveChangesAsync();
        _factory.Relay.Available = true;

        using HttpResponseMessage response = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: "new.example"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await db.Entry(camera).ReloadAsync();
        camera.SnapshotUrl.Should().Be(snapshot);
        _factory.Relay.Sources[camera.Id].Should().Be("rtsp://new.example:554/live");
    }

    [Theory]
    [InlineData("rejected.example", false)]
    [InlineData("rejected.example", true)]
    [InlineData("old.example", false)]
    public async Task UpdatePrinter_RevisionConflictAfterBuddyRegistration_RestoresCommittedSource(string host, bool loseResponse)
    {
        Guid printerId = await SeedPrinterAsync();
        BuddyRelay relay = _factory.Relay;
        relay.Available = true;
        using HttpResponseMessage setup = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: "old.example"));
        setup.EnsureSuccessStatusCode();
        Guid cameraId = relay.Sources.Single().Key;
        relay.LoseNextResponse = loseResponse;
        relay.AfterRegistration = async () =>
        {
            await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Printers.Where(p => p.Id == printerId)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.Revision, p => p.Revision + 1));
        };

        using HttpResponseMessage response = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: host));

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("printer_revision_conflict");
        await using AsyncServiceScope verify = _factory.Services.CreateAsyncScope();
        Camera saved = await verify.ServiceProvider.GetRequiredService<AppDbContext>().Cameras.SingleAsync(c => c.Id == cameraId);
        saved.StreamUrl.Should().Be("rtsp://old.example:554/live");
        relay.Sources[cameraId].Should().Be(saved.StreamUrl);
    }

    [Fact]
    public async Task SaveWithBuddyCameraAsync_StalePrinterAndFreshCamera_RejectsRetryOfPreviousHost()
    {
        Guid printerId = await SeedPrinterAsync();
        BuddyRelay relay = _factory.Relay;
        relay.Available = true;
        using HttpResponseMessage setup = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: "old.example"));
        setup.EnsureSuccessStatusCode();
        Guid cameraId = relay.Sources.Single().Key;
        await using AsyncServiceScope pending = _factory.Services.CreateAsyncScope();
        AppDbContext db = pending.ServiceProvider.GetRequiredService<AppDbContext>();
        Printer printer = await db.Printers.SingleAsync(p => p.Id == printerId);

        // A second writer commits between the printer and camera parts of the tracked split query.
        using HttpResponseMessage update = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: "new.example"));
        update.EnsureSuccessStatusCode();
        await db.Entry(printer).Collection(p => p.Cameras).LoadAsync();
        IPrintersService service = pending.ServiceProvider.GetRequiredService<IPrintersService>();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            service.SaveWithBuddyCameraAsync(printer, "old.example", CancellationToken.None));

        (await db.Printers.AsNoTracking().SingleAsync(p => p.Id == printerId)).BuddyCameraIp.Should().Be("new.example");
        Camera saved = await db.Cameras.AsNoTracking().SingleAsync(c => c.Id == cameraId);
        saved.StreamUrl.Should().Be("rtsp://new.example:554/live");
        relay.Sources[cameraId].Should().Be(saved.StreamUrl);
    }

    [Fact]
    public async Task SaveWithBuddyCameraAsync_ReassignedCamera_RejectsStalePrinterEdit()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid other = await SeedPrinterAsync();
        BuddyRelay relay = _factory.Relay;
        relay.Available = true;
        using HttpResponseMessage setup = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: "old.example"));
        setup.EnsureSuccessStatusCode();
        Guid cameraId = relay.Sources.Single().Key;
        await using AsyncServiceScope pending = _factory.Services.CreateAsyncScope();
        IPrintersService service = pending.ServiceProvider.GetRequiredService<IPrintersService>();
        Printer printer = (await service.FindByIdForTemplateUpdateAsync(printerId, CancellationToken.None))!;
        using HttpResponseMessage move = await _client!.PutAsJsonAsync($"/api/cameras/{cameraId}", new { printerIds = new[] { other } });
        move.EnsureSuccessStatusCode();

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            service.SaveWithBuddyCameraAsync(printer, "rejected.example", CancellationToken.None));

        AppDbContext db = pending.ServiceProvider.GetRequiredService<AppDbContext>();
        Camera saved = await db.Cameras.AsNoTracking().Include(c => c.PrinterLinks).SingleAsync(c => c.Id == cameraId);
        saved.PrinterLinks.Should().ContainSingle().Which.PrinterId.Should().Be(other);
        saved.StreamUrl.Should().Be("rtsp://old.example:554/live");
        relay.Sources[cameraId].Should().Be(saved.StreamUrl);
    }

    [Fact]
    public async Task SaveWithBuddyCameraAsync_CancelledAfterLostResponse_RestoresPreviousSource()
    {
        Guid printerId = await SeedPrinterAsync();
        BuddyRelay relay = _factory.Relay;
        relay.Available = true;
        using HttpResponseMessage setup = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: "old.example"));
        setup.EnsureSuccessStatusCode();
        Guid cameraId = relay.Sources.Single().Key;
        await using AsyncServiceScope pending = _factory.Services.CreateAsyncScope();
        IPrintersService service = pending.ServiceProvider.GetRequiredService<IPrintersService>();
        Printer printer = (await service.FindByIdForTemplateUpdateAsync(printerId, CancellationToken.None))!;
        using var cancel = new CancellationTokenSource();
        relay.LoseNextResponse = true;
        relay.AfterRegistration = cancel.CancelAsync;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.SaveWithBuddyCameraAsync(printer, "rejected.example", cancel.Token));

        relay.Sources[cameraId].Should().Be("rtsp://old.example:554/live");
    }

    [Fact]
    public async Task SaveWithBuddyCameraAsync_CancelledAfterDeletionCommit_StillRemovesRelayStream()
    {
        Guid printerId = await SeedPrinterAsync();
        BuddyRelay relay = _factory.Relay;
        relay.Available = true;
        using HttpResponseMessage setup = await PutPrinterAsync(printerId, new UpdatePrinterDto(BuddyCameraIp: "old.example"));
        setup.EnsureSuccessStatusCode();
        Guid cameraId = relay.Sources.Single().Key;
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        IPrintersService service = scope.ServiceProvider.GetRequiredService<IPrintersService>();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using var request = new CancellationTokenSource();
        Printer printer = (await service.FindByIdForTemplateUpdateAsync(printerId, request.Token))!;
        db.SavedChanges += (_, _) => request.Cancel();

        await service.SaveWithBuddyCameraAsync(printer, "", request.Token);

        request.IsCancellationRequested.Should().BeTrue();
        (await db.Cameras.AsNoTracking().AnyAsync(c => c.Id == cameraId)).Should().BeFalse();
        (await db.Printers.AsNoTracking().SingleAsync(p => p.Id == printerId)).BuddyCameraIp.Should().BeNull();
        relay.Sources.Should().NotContainKey(cameraId);
        relay.RemovalToken.CanBeCanceled.Should().BeTrue();
        relay.RemovalToken.Should().NotBe(request.Token);
    }

    public sealed class BuddyFactory : CustomWebApplicationFactory
    {
        internal BuddyRelay Relay { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGo2RtcService>();
                services.AddSingleton<IGo2RtcService>(Relay);
                services.AddHttpClient("VettedEgress").ConfigurePrimaryHttpMessageHandler(() => Relay);
            });
        }
    }

    internal sealed class BuddyRelay : HttpMessageHandler, IGo2RtcService
    {
        internal static readonly byte[] Frame = [0xff, 0xd8, 0xff, 0xd9];
        internal Dictionary<Guid, string> Sources { get; } = [];
        internal bool Available { get; set; }
        internal bool LoseNextResponse { get; set; }
        internal Func<Task>? AfterRegistration { get; set; }
        public bool IsEnabled => true;
        public string GetSnapshotUrl(Guid cameraId) => $"http://192.0.2.8:1984/api/frame.jpeg?src={cameraId}";

        public async Task<RelayRegistration> AddStreamAsync(Guid cameraId, string rtspUrl, CancellationToken ct)
        {
            if (!Available || ct.IsCancellationRequested)
            {
                return new(false, null);
            }

            Sources[cameraId] = rtspUrl;
            if (AfterRegistration is { } callback)
            {
                AfterRegistration = null;
                await callback();
            }

            if (LoseNextResponse)
            {
                LoseNextResponse = false;
                return new(true, null);
            }

            return new(true, GetSnapshotUrl(cameraId));
        }

        internal CancellationToken RemovalToken { get; set; }

        public Task<bool> RemoveStreamAsync(Guid cameraId, CancellationToken ct)
        {
            RemovalToken = ct;
            return Task.FromResult(!ct.IsCancellationRequested && Sources.Remove(cameraId));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!Sources.Keys.Any(id => GetSnapshotUrl(id) == request.RequestUri?.AbsoluteUri))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Frame) };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            return Task.FromResult(response);
        }
    }

    // Bishop blocker B: bracketed IPv4 must be rejected (#428)

    [Theory]
    [InlineData("[127.0.0.1]")]
    [InlineData("[192.168.1.100]")]
    [InlineData("[10.0.0.1]")]
    public async Task UpdatePrinter_BuddyCameraIp_WhenBracketedIpv4_ReturnsBadRequest(string bracketedIpv4)
    {
        Guid id = await SeedPrinterAsync();
        var dto = new UpdatePrinterDto(BuddyCameraIp: bracketedIpv4);

        HttpResponseMessage response = await PutPrinterAsync(id, dto);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "brackets are only valid around an IPv6 address");
    }

    private async Task<HttpResponseMessage> PutPrinterAsync(
        Guid printerId,
        UpdatePrinterDto dto)
    {
        HttpResponseMessage current = await _client!.GetAsync(
            $"/api/printers/{printerId}");
        current.EnsureSuccessStatusCode();
        string etag = current.Headers.ETag?.Tag
            ?? throw new InvalidOperationException("Printer GET did not return an ETag.");
        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/printers/{printerId}")
        {
            Content = JsonContent.Create(dto),
        };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await _client.SendAsync(request);
    }
}
