using System.Net;
using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Security;
using Farm.Infrastructure.Settings;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Farm.Web.Api.Tests.Controllers;

/// <summary>
/// A Prusa Connect Local printer's connection belongs to its server record, so the generic printer
/// update must never change it (issue #4419). Older clients send <c>backend: "Unknown"</c> because their
/// backend enum has no Prusa Connect Local member.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PrintersControllerPrusaConnectLocalUpdateTests : IAsyncLifetime, IDisposable
{
    private const string Origin = "http://pcl.local:8080";
    private const string ServerApiKey = "pcl_server-key";
    private readonly CustomWebApplicationFactory _factory = new();
    private HttpClient? _client;

    public async Task InitializeAsync() => _client = await _factory.CreateAdminClientAsync();

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        await _factory.DisposeAsync();
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory.Dispose();
    }

    [Theory]
    [InlineData(PrinterBackend.Unknown)]
    [InlineData(PrinterBackend.PrusaLink)]
    [InlineData(null)]
    public async Task UpdatePrinter_PrusaConnectLocalWithMonitoringOptIn_PreservesConnection(PrinterBackend? sentBackend)
    {
        Guid deviceId = Guid.NewGuid();
        string deviceUrl = $"{Origin}/api/v1/devices/{deviceId:D}";
        Guid printerId = await SeedPrusaConnectLocalPrinterAsync(deviceUrl);
        Printer before = await LoadAsync(printerId);

        await using WebApplicationFactory<Program> host = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.Configure<PrintGuardShadowSettings>(settings =>
            {
                settings.Enabled = true;
                settings.ApiUrl = "http://printguard.local";
            })));
        using HttpClient client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = _client!.DefaultRequestHeaders.Authorization;
        using HttpResponseMessage get = await client.GetAsync($"/api/printers/{printerId}");
        get.EnsureSuccessStatusCode();

        // What the Edit Printer form sends: the fields it shows, echoed back, plus both opt-ins.
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/printers/{printerId}")
        {
            Content = JsonContent.Create(new UpdatePrinterDto(
                Name: before.Name,
                ServerUrl: "http://10.0.0.70",
                Backend: sentBackend,
                ApiKey: ServerApiKey,
                Username: "maker",
                Password: "secret",
                BackendPort: 8080,
                FrontendPort: 80,
                ObicoEnabled: true,
                PrintGuardEnabled: true)),
        };
        request.Headers.IfMatch.ParseAdd(get.Headers.ETag!.Tag);
        using HttpResponseMessage response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Printer saved = await LoadAsync(printerId);
        saved.ObicoEnabled.Should().BeTrue();
        saved.PrintGuardEnabled.Should().BeTrue();
        saved.Backend.Should().Be((int)PrinterBackend.PrusaConnectLocal);
        saved.ServerUrl.Should().Be(before.ServerUrl);
        saved.OriginalServerUrl.Should().Be(before.OriginalServerUrl);
        saved.BackendPort.Should().Be(before.BackendPort);
        saved.FrontendPort.Should().Be(before.FrontendPort);
        saved.Username.Should().Be(before.Username);
        saved.Password.Should().Be(before.Password);
        saved.BackendUrl.Should().Be(deviceUrl);
        AssertStoredEncrypted(saved.ApiKey, ServerApiKey);
    }

    [Fact]
    public async Task UpdatePrinter_NewApiKey_IsStoredEncrypted()
    {
        Guid printerId = await SeedPrinterAsync(PrinterBackend.PrusaLink, "http://prusalink.local", "http://prusalink.local");
        using HttpResponseMessage get = await _client!.GetAsync($"/api/printers/{printerId}");
        get.EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/printers/{printerId}")
        {
            Content = JsonContent.Create(new UpdatePrinterDto(ApiKey: "rotated-key")),
        };
        request.Headers.IfMatch.ParseAdd(get.Headers.ETag!.Tag);
        using HttpResponseMessage response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        string responseJson = await response.Content.ReadAsStringAsync();
        responseJson.Should().NotContain("rotated-key").And.NotContain(ServerApiKey).And.NotContain("CfDJ");
        using (JsonDocument body = JsonDocument.Parse(responseJson))
        {
            body.RootElement.TryGetProperty("apiKey", out _).Should().BeFalse();
            body.RootElement.TryGetProperty("password", out _).Should().BeFalse();
            body.RootElement.GetProperty("apiKeyConfigured").GetBoolean().Should().BeTrue();
            body.RootElement.GetProperty("passwordConfigured").GetBoolean()
                .Should().BeTrue("a legacy PrusaLink printer uses its API key as the password, as /details reports");
        }

        using HttpResponseMessage details = await _client.GetAsync($"/api/printers/{printerId}/details");
        details.EnsureSuccessStatusCode();
        using (JsonDocument detailsBody = JsonDocument.Parse(await details.Content.ReadAsStringAsync()))
        {
            detailsBody.RootElement.GetProperty("passwordConfigured").GetBoolean().Should().BeTrue();
        }

        AssertStoredEncrypted((await LoadAsync(printerId)).ApiKey, "rotated-key");
    }

    [Fact]
    public async Task UpdatePrinter_WhitespacePassword_ReportsNotConfiguredLikeDetails()
    {
        Guid printerId = await SeedPrinterAsync(PrinterBackend.Moonraker, "http://moonraker.local", "http://moonraker.local");
        using HttpResponseMessage get = await _client!.GetAsync($"/api/printers/{printerId}");
        get.EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/printers/{printerId}")
        {
            Content = JsonContent.Create(new UpdatePrinterDto(Password: "   ")),
        };
        request.Headers.IfMatch.ParseAdd(get.Headers.ETag!.Tag);
        using HttpResponseMessage response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("passwordConfigured").GetBoolean()
            .Should().BeFalse("the flag is read from plaintext before the save encrypts it");
        using HttpResponseMessage details = await _client.GetAsync($"/api/printers/{printerId}/details");
        details.EnsureSuccessStatusCode();
        using JsonDocument detailsBody = JsonDocument.Parse(await details.Content.ReadAsStringAsync());
        detailsBody.RootElement.GetProperty("passwordConfigured").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task UpdatePrinter_PrusaConnectLocalNameEdit_StillApplies()
    {
        string deviceUrl = $"{Origin}/api/v1/devices/{Guid.NewGuid():D}";
        Guid printerId = await SeedPrusaConnectLocalPrinterAsync(deviceUrl);
        using HttpResponseMessage get = await _client!.GetAsync($"/api/printers/{printerId}");
        get.EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/printers/{printerId}")
        {
            Content = JsonContent.Create(new UpdatePrinterDto(Name: "col1-renamed", Notes: "Edited", Backend: PrinterBackend.Unknown)),
        };
        request.Headers.IfMatch.ParseAdd(get.Headers.ETag!.Tag);
        using HttpResponseMessage response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Printer saved = await LoadAsync(printerId);
        saved.Name.Should().Be("col1-renamed");
        saved.Notes.Should().Be("Edited");
        saved.Backend.Should().Be((int)PrinterBackend.PrusaConnectLocal);
        saved.ServerUrl.Should().Be(deviceUrl);
    }

    [Fact]
    public async Task UpdatePrinter_PrusaConnectLocalModelChange_PreservesConnection()
    {
        string deviceUrl = $"{Origin}/api/v1/devices/{Guid.NewGuid():D}";
        Guid printerId = await SeedPrusaConnectLocalPrinterAsync(deviceUrl);
        Printer before = await LoadAsync(printerId);
        Guid otherModelId = Guid.NewGuid();
        await using (AsyncServiceScope scope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.PrinterModels.Add(new PrinterModel { Id = otherModelId, Name = $"Pcl-Other-Model-{otherModelId:N}", ManufacturerId = before.ManufacturerId });
            await db.SaveChangesAsync();
        }

        using HttpResponseMessage get = await _client!.GetAsync($"/api/printers/{printerId}");
        get.EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/printers/{printerId}")
        {
            Content = JsonContent.Create(new UpdatePrinterDto(ModelId: otherModelId, Backend: PrinterBackend.Unknown)),
        };
        request.Headers.IfMatch.ParseAdd(get.Headers.ETag!.Tag);
        using HttpResponseMessage response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Printer saved = await LoadAsync(printerId);
        saved.ModelId.Should().Be(otherModelId);
        saved.Backend.Should().Be((int)PrinterBackend.PrusaConnectLocal);
        saved.ServerUrl.Should().Be(deviceUrl);
        saved.BackendPort.Should().Be(before.BackendPort);
        saved.FrontendPort.Should().Be(before.FrontendPort);
    }

    [Fact]
    public async Task UpdatePrinterConfig_PrusaConnectLocal_IgnoresServerKeyAndPorts()
    {
        string deviceUrl = $"{Origin}/api/v1/devices/{Guid.NewGuid():D}";
        Guid printerId = await SeedPrusaConnectLocalPrinterAsync(deviceUrl);
        Printer before = await LoadAsync(printerId);
        using HttpResponseMessage get = await _client!.GetAsync($"/api/printers/{printerId}");
        get.EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/printers/{printerId}/config")
        {
            Content = JsonContent.Create(new { name = "col1-config", apiKey = "stale-key", backendPort = 80, frontendPort = 80 }),
        };
        request.Headers.IfMatch.ParseAdd(get.Headers.ETag!.Tag);
        using HttpResponseMessage response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Printer saved = await LoadAsync(printerId);
        saved.Name.Should().Be("col1-config");
        saved.BackendPort.Should().Be(before.BackendPort);
        saved.FrontendPort.Should().Be(before.FrontendPort);
        AssertStoredEncrypted(saved.ApiKey, ServerApiKey);
    }

    [Fact]
    public async Task UpdatePrinter_OtherBackendCannotBeSwitchedToPrusaConnectLocal()
    {
        Guid printerId = await SeedPrinterAsync(PrinterBackend.PrusaLink, "http://prusalink.local", "http://prusalink.local");
        using HttpResponseMessage get = await _client!.GetAsync($"/api/printers/{printerId}");
        get.EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/printers/{printerId}")
        {
            Content = JsonContent.Create(new UpdatePrinterDto(Backend: PrinterBackend.PrusaConnectLocal)),
        };
        request.Headers.IfMatch.ParseAdd(get.Headers.ETag!.Tag);
        using HttpResponseMessage response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await LoadAsync(printerId)).Backend.Should().Be((int)PrinterBackend.PrusaLink);
    }

    [Fact]
    public async Task UpdatePrinter_NonPrusaConnectLocalBackendRemainsEditable()
    {
        Guid printerId = await SeedPrinterAsync(PrinterBackend.PrusaLink, "http://prusalink.local", "http://prusalink.local");
        using HttpResponseMessage get = await _client!.GetAsync($"/api/printers/{printerId}");
        get.EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/printers/{printerId}")
        {
            Content = JsonContent.Create(new UpdatePrinterDto(Backend: PrinterBackend.Moonraker, BackendPort: 7125)),
        };
        request.Headers.IfMatch.ParseAdd(get.Headers.ETag!.Tag);
        using HttpResponseMessage response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Printer saved = await LoadAsync(printerId);
        saved.Backend.Should().Be((int)PrinterBackend.Moonraker);
        saved.BackendPort.Should().Be(7125);
    }

    private Task<Guid> SeedPrusaConnectLocalPrinterAsync(string deviceUrl) =>
        SeedPrinterAsync(PrinterBackend.PrusaConnectLocal, deviceUrl, deviceUrl, withCamera: true);

    private async Task<Guid> SeedPrinterAsync(PrinterBackend backend, string serverUrl, string originalServerUrl, bool withCamera = false)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        ISensitiveDataProtector protector = scope.ServiceProvider.GetRequiredService<ISensitiveDataProtector>();
        string suffix = Guid.NewGuid().ToString("N")[..8];
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = $"Pcl-Update-Mfr-{suffix}" };
        var model = new PrinterModel { Id = Guid.NewGuid(), Name = $"Pcl-Update-Model-{suffix}", ManufacturerId = manufacturer.Id };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = $"pcl-update-printer-{suffix}",
            ServerUrl = serverUrl,
            OriginalServerUrl = originalServerUrl,
            BackendPort = backend == PrinterBackend.PrusaConnectLocal ? 8080 : 80,
            ApiKey = protector.Protect(ServerApiKey),
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            Backend = (int)backend,
            IsEnabled = false,
        };
        if (withCamera)
        {
            Camera camera = new()
            {
                Id = Guid.NewGuid(),
                Name = $"Pcl-Update-Camera-{suffix}",
                SnapshotUrl = "http://camera.local/snapshot.jpg",
            };
            var link = new CameraPrinter { CameraId = camera.Id, PrinterId = printer.Id, Printer = printer, IsPrimary = true };
            camera.PrinterLinks.Add(link);
            printer.CameraLinks.Add(link);
            db.Cameras.Add(camera);
        }

        db.Manufacturers.Add(manufacturer);
        db.PrinterModels.Add(model);
        db.Printers.Add(printer);
        await db.SaveChangesAsync();
        return printer.Id;
    }

    private void AssertStoredEncrypted(string? storedApiKey, string expected)
    {
        storedApiKey.Should().StartWith("CfDJ", "credentials must never be persisted in plaintext");
        using IServiceScope scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ISensitiveDataProtector>().Unprotect(storedApiKey).Should().Be(expected);
    }

    private async Task<Printer> LoadAsync(Guid printerId)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Printers.AsNoTracking().SingleAsync(p => p.Id == printerId);
    }
}
