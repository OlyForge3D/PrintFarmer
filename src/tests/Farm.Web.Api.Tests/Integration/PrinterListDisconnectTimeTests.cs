using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace Farm.Web.Api.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class PrinterListDisconnectTimeTests
{
    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(OperationCanceledException))]
    public async Task GetPrinters_WithPartialConnectionHealth_ReturnsObservedDisconnectOrExplicitNull(Type providerFailure)
    {
        Guid disconnectedId = Guid.NewGuid();
        Guid neverDisconnectedId = Guid.NewGuid();
        Guid untrackedId = Guid.NewGuid();
        var disconnected = new DateTime(2026, 3, 10, 4, 17, 29, DateTimeKind.Utc);
        Mock<IPrinterConnectionHealthProvider> provider = new();
        provider.Setup(p => p.GetConnectionHealth()).Returns(new Dictionary<Guid, PrinterConnectionHealth>
        {
            [disconnectedId] = new()
            {
                PrinterId = disconnectedId,
                PrinterName = "Disconnected",
                Backend = PrinterBackend.Moonraker,
                LastDisconnectedUtc = disconnected,
            },
            [neverDisconnectedId] = new()
            {
                PrinterId = neverDisconnectedId,
                PrinterName = "Never disconnected",
                Backend = PrinterBackend.Moonraker,
                LastConnectedUtc = disconnected.AddDays(1),
            },
        });
        Mock<IPrinterConnectionHealthProvider> unavailable = new();
        // A provider failure, including cancellation the request did not request, stays fail-soft.
        unavailable.Setup(p => p.GetConnectionHealth()).Throws((Exception)Activator.CreateInstance(providerFailure, "Snapshot unavailable")!);

        await using var factory = new HealthFactory(unavailable.Object, provider.Object);
        using HttpClient client = await factory.CreateAdminClientAsync();
        await SeedDisabledPrintersAsync(factory, disconnectedId, neverDisconnectedId, untrackedId);

        using HttpResponseMessage response = await client.GetAsync("/api/printers?includeDisabled=true");
        response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var byId = document.RootElement.EnumerateArray().ToDictionary(p => p.GetProperty("id").GetGuid());

        Assert.Equal("2026-03-10T04:17:29Z", byId[disconnectedId].GetProperty("lastDisconnectedUtc").GetString());
        Assert.Equal(JsonValueKind.Null, byId[neverDisconnectedId].GetProperty("lastDisconnectedUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, byId[untrackedId].GetProperty("lastDisconnectedUtc").ValueKind);
        provider.Verify(p => p.GetConnectionHealth(), Times.Once);
        unavailable.Verify(p => p.GetConnectionHealth(), Times.Once);
    }

    private static async Task SeedDisabledPrintersAsync(HealthFactory factory, params Guid[] ids)
    {
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "Fleet test" };
        var model = new PrinterModel { Id = Guid.NewGuid(), Name = "Fleet model", ManufacturerId = manufacturer.Id };
        db.Manufacturers.Add(manufacturer);
        db.PrinterModels.Add(model);
        db.Printers.AddRange(ids.Select(id => new Printer
        {
            Id = id,
            Name = $"Printer {id}",
            ServerUrl = $"http://{id}.invalid",
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            IsEnabled = false,
            Backend = (int)PrinterBackend.Moonraker,
        }));
        await db.SaveChangesAsync();
    }

    private sealed class HealthFactory(params IPrinterConnectionHealthProvider[] providers) : CustomWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IPrinterConnectionHealthProvider>();
                foreach (IPrinterConnectionHealthProvider provider in providers)
                {
                    services.AddSingleton(provider);
                }
            });
        }
    }
}
