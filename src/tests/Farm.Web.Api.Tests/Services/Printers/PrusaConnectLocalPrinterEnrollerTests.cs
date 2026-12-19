using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.PrusaConnectLocal;
using Farm.Infrastructure.Services.Security;
using Farm.Web.Api.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Farm.Web.Api.Tests.Services.Printers;

/// <summary>
/// Automatic enrolment creates printers through the real printer creation path with auto-dispatch
/// off even when the model template would enable it (issue #4242, decision (d)).
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public sealed class PrusaConnectLocalPrinterEnrollerTests : IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory = CustomWebApplicationFactory.CreateWithIsolatedDatabase();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task EnrollAsync_CreatesInServicePrinterWithAutoDispatchOffAndProtectedKey()
    {
        await using (AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            Manufacturer? prusa = await seedDb.Manufacturers.FirstOrDefaultAsync(m => m.Name == "Prusa");
            if (prusa is null)
            {
                prusa = new Manufacturer { Id = Guid.NewGuid(), Name = "Prusa" };
                _ = seedDb.Manufacturers.Add(prusa);
            }

            PrinterModel? model = await seedDb.PrinterModels.FirstOrDefaultAsync(m => m.ManufacturerId == prusa.Id && m.Name == "MK4");
            if (model is null)
            {
                model = new PrinterModel { Id = Guid.NewGuid(), ManufacturerId = prusa.Id, Name = "MK4" };
                _ = seedDb.PrinterModels.Add(model);
            }

            // A model default that would otherwise enable auto-dispatch on new printers.
            model.DefaultAutoDispatchState = AutoDispatchState.Ready;
            _ = await seedDb.SaveChangesAsync();
        }

        Guid deviceId = Guid.Parse("11111111-2222-4333-8444-555555555555");
        Guid printerId;
        await using (AsyncServiceScope scope = _factory.Services.CreateAsyncScope())
        {
            IPrusaConnectLocalPrinterEnroller enroller = scope.ServiceProvider.GetRequiredService<IPrusaConnectLocalPrinterEnroller>();
            printerId = await enroller.EnrollAsync(
                new PrusaConnectLocalEnrollmentRequest(
                    new Uri("http://192.0.2.10:8080"),
                    new PrusaConnectLocalDeviceInfo(deviceId, new string('M', 150), "MK4", "SN-A", "6.2.0", true),
                    "server-key"),
                CancellationToken.None);
        }

        await using AsyncServiceScope verifyScope = _factory.Services.CreateAsyncScope();
        AppDbContext db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Printer printer = await db.Printers.AsNoTracking().SingleAsync(p => p.Id == printerId);
        printer.Backend.Should().Be((int)PrinterBackend.PrusaConnectLocal);
        printer.Name.Should().Be(new string('M', 128), "names are clamped to the printer column limit");
        printer.IsEnabled.Should().BeTrue();
        printer.AutoDispatchEnabled.Should().BeFalse();
        printer.UseModelDispatchDefaults.Should().BeFalse();
        printer.BackendPort.Should().Be(8080);
        printer.BackendUrl.Should().Be($"http://192.0.2.10:8080/api/v1/devices/{deviceId:D}");
        printer.ApiKey.Should().NotBe("server-key");
        verifyScope.ServiceProvider.GetRequiredService<ISensitiveDataProtector>().Unprotect(printer.ApiKey).Should().Be("server-key");
    }
}
