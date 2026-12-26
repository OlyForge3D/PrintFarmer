using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Security;
using Farm.Infrastructure.Telemetry;
using Farm.Web.Api.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Farm.Web.Api.Tests.Security;

/// <summary>
/// Printer repository loads decrypt credentials in place on tracked entities, so a save that
/// bypasses <see cref="AppUnitOfWork"/> used to write them back in plaintext (issue #4426).
/// These tests use the production <c>AddPrintFarmerDatabase</c> registration, because the
/// integration test factory replaces the production DbContext options.
/// </summary>
public sealed class PrinterSecretPersistenceTests : IDisposable
{
    private const string ApiKey = "col1-plaintext-api-key";
    private const string Password = "col1-plaintext-password";

    private readonly SqliteConnection _keepAlive;
    private readonly ServiceProvider _services;

    public PrinterSecretPersistenceTests()
    {
        string connectionString = $"Data Source=printer-secrets-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(connectionString);
        _keepAlive.Open();

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DB_PROVIDER"] = "sqlite",
                ["ConnectionStrings:Default"] = connectionString,
            })
            .Build();

        ServiceCollection services = new();
        services.AddLogging();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddSingleton<ISensitiveDataProtector, SensitiveDataProtector>();
        services.AddSingleton(Mock.Of<IPrintFarmerTelemetryService>());
        services.AddPrintFarmerDatabase(configuration);
        _services = services.BuildServiceProvider();

        using IServiceScope scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
    }

    [Fact]
    public async Task RawSaveAfterDecryptingRepositoryLoad_PersistsEncryptedSecrets()
    {
        Guid printerId = await SeedEncryptedPrinterAsync();

        await using (AsyncServiceScope scope = _services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var repository = new EfPrintersRepository(db, Protector);
            Printer printer = (await repository.FindByIdAsync(printerId, CancellationToken.None))!;
            printer.ApiKey.Should().Be(ApiKey, "the repository decrypts credentials in place for callers");

            printer.Notes = "unrelated edit";
            await db.SaveChangesAsync();
        }

        await AssertStoredEncryptedAsync(printerId);
    }

    [Fact]
    public async Task RawSaveOfNewPrinter_PersistsEncryptedSecrets()
    {
        Guid printerId = await SeedPrinterAsync(ApiKey, Password);

        await AssertStoredEncryptedAsync(printerId);
    }

    [Fact]
    public async Task UnitOfWorkSave_DoesNotEncryptSecretsTwice()
    {
        Guid printerId = await SeedEncryptedPrinterAsync();

        await using (AsyncServiceScope scope = _services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var unitOfWork = new AppUnitOfWork(db, Protector);
            Printer printer = (await unitOfWork.Printers.FindByIdAsync(printerId, CancellationToken.None))!;
            printer.Notes = "unit of work edit";
            await unitOfWork.SaveChangesAsync(CancellationToken.None);
        }

        await AssertStoredEncryptedAsync(printerId);
    }

    public void Dispose()
    {
        _services.Dispose();
        _keepAlive.Dispose();
    }

    private ISensitiveDataProtector Protector => _services.GetRequiredService<ISensitiveDataProtector>();

    private Task<Guid> SeedEncryptedPrinterAsync() =>
        SeedPrinterAsync(Protector.Protect(ApiKey), Protector.Protect(Password));

    private async Task<Guid> SeedPrinterAsync(string? apiKey, string? password)
    {
        await using AsyncServiceScope scope = _services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = $"Secret-Mfr-{Guid.NewGuid():N}" };
        var model = new PrinterModel { Id = Guid.NewGuid(), Name = $"Secret-Model-{Guid.NewGuid():N}", ManufacturerId = manufacturer.Id };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "col1",
            ServerUrl = "http://col1.local",
            OriginalServerUrl = "http://col1.local",
            ApiKey = apiKey,
            Username = "maker",
            Password = password,
            Backend = (int)PrinterBackend.PrusaLink,
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
        };
        db.Manufacturers.Add(manufacturer);
        db.PrinterModels.Add(model);
        db.Printers.Add(printer);
        await db.SaveChangesAsync();
        return printer.Id;
    }

    private async Task AssertStoredEncryptedAsync(Guid printerId)
    {
        await using AsyncServiceScope scope = _services.CreateAsyncScope();
        Printer stored = await scope.ServiceProvider.GetRequiredService<AppDbContext>()
            .Printers.AsNoTracking().SingleAsync(p => p.Id == printerId);

        stored.ApiKey.Should().StartWith("CfDJ", "printer API keys must never be persisted in plaintext");
        stored.Password.Should().StartWith("CfDJ", "printer passwords must never be persisted in plaintext");
        Protector.Unprotect(stored.ApiKey).Should().Be(ApiKey);
        Protector.Unprotect(stored.Password).Should().Be(Password);
    }
}
