using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Domain.Webhooks;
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
/// bypassed <see cref="AppUnitOfWork"/> used to write them back in plaintext (issue #4426).
/// These tests use the production <c>AddPrintFarmerDatabase</c> registration.
/// </summary>
public sealed class PrinterSecretPersistenceTests : IDisposable
{
    private const string ApiKey = "col1-plaintext-api-key";
    private const string Password = "col1-plaintext-password";
    private const string RotatedApiKey = "col1-rotated-api-key";
    private const string RotatedPassword = "col1-rotated-password";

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RawSaveOfChangedSecrets_AfterDecryptingLoad_PersistsEncryptedSecrets(bool useContextFactory)
    {
        Guid printerId = await SeedEncryptedPrinterAsync();

        await using (AsyncServiceScope scope = _services.CreateAsyncScope())
        {
            await using AppDbContext db = useContextFactory
                ? await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync()
                : scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var repository = new EfPrintersRepository(db, Protector);
            Printer printer = (await repository.FindByIdAsync(printerId, CancellationToken.None))!;
            printer.ApiKey.Should().Be(ApiKey, "the repository decrypts credentials in place for callers");

            printer.ApiKey = RotatedApiKey;
            printer.Password = RotatedPassword;
            await db.SaveChangesAsync();

            printer.Credential!.ApiKey.Should().Be(ApiKey, "backend clients authenticate with the credential built at load");
            printer.Credential.Password.Should().Be(Password);
        }

        await AssertStoredSecretsAsync(printerId, RotatedApiKey, RotatedPassword);
    }

    [Fact]
    public async Task RawSaveOfNewPrinter_PersistsEncryptedSecrets()
    {
        Guid printerId = await SeedPrinterAsync(ApiKey, Password);

        await AssertStoredSecretsAsync(printerId, ApiKey, Password);
    }

    [Fact]
    public async Task RawSaveOfCiphertextLookalikePlaintext_PersistsEncryptedSecret()
    {
        string lookalike = "CfDJ" + new string('x', 120);
        Guid printerId = await SeedPrinterAsync(lookalike, Password);

        await AssertStoredSecretsAsync(printerId, lookalike, Password);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrelatedEdit_AfterDecryptingLoad_KeepsStoredCiphertext(bool useUnitOfWork)
    {
        Guid printerId = await SeedEncryptedPrinterAsync();
        Printer before = await LoadStoredAsync(printerId);

        await using (AsyncServiceScope scope = _services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var unitOfWork = new AppUnitOfWork(db, Protector);
            Printer printer = (await unitOfWork.Printers.FindByIdAsync(printerId, CancellationToken.None))!;
            printer.Notes = "unrelated edit";
            if (useUnitOfWork)
            {
                await unitOfWork.SaveChangesAsync(CancellationToken.None);
            }
            else
            {
                await db.SaveChangesAsync();
            }

            printer.ApiKey.Should().Be(ApiKey, "an unchanged secret stays decrypted for the rest of the scope");
        }

        Printer after = await LoadStoredAsync(printerId);
        after.Notes.Should().Be("unrelated edit");
        after.ApiKey.Should().Be(before.ApiKey, "an unchanged secret must not be re-encrypted on every save");
        after.Password.Should().Be(before.Password);
    }

    [Fact]
    public async Task SaveWithoutEdits_AfterDecryptingLoad_DoesNotAdvanceRevision()
    {
        Guid printerId = await SeedEncryptedPrinterAsync();
        Printer before = await LoadStoredAsync(printerId);

        await using (AsyncServiceScope scope = _services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var unitOfWork = new AppUnitOfWork(db, Protector);
            _ = await unitOfWork.Printers.FindByIdAsync(printerId, CancellationToken.None);
            (await unitOfWork.SaveChangesAsync(CancellationToken.None)).Should().Be(0);
        }

        Printer after = await LoadStoredAsync(printerId);
        after.Revision.Should().Be(before.Revision);
        after.ApiKey.Should().Be(before.ApiKey);
    }

    [Fact]
    public async Task UnitOfWorkSaveOfChangedSecret_EncryptsExactlyOnce()
    {
        Guid printerId = await SeedEncryptedPrinterAsync();

        await using (AsyncServiceScope scope = _services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var unitOfWork = new AppUnitOfWork(db, Protector);
            Printer printer = (await unitOfWork.Printers.FindByIdAsync(printerId, CancellationToken.None))!;
            printer.ApiKey = RotatedApiKey;
            await unitOfWork.SaveChangesAsync(CancellationToken.None);
        }

        await AssertStoredSecretsAsync(printerId, RotatedApiKey, Password);
    }

    [Fact]
    public async Task RawSaveOfWebhookSecret_PersistsEncryptedSecret()
    {
        var webhook = new WebhookSubscription { Name = "hook", Url = "https://hooks.example/printer", Secret = "webhook-secret" };
        await using (AsyncServiceScope scope = _services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.WebhookSubscriptions.Add(webhook);
            await db.SaveChangesAsync();
        }

        await using AsyncServiceScope verify = _services.CreateAsyncScope();
        string? stored = await verify.ServiceProvider.GetRequiredService<AppDbContext>()
            .WebhookSubscriptions.AsNoTracking().Where(w => w.Id == webhook.Id).Select(w => w.Secret).SingleAsync();
        stored.Should().StartWith("CfDJ");
        Protector.Unprotect(stored).Should().Be("webhook-secret");
    }

    public void Dispose()
    {
        _services.Dispose();
        _keepAlive.Dispose();
    }

    private ISensitiveDataProtector Protector => _services.GetRequiredService<ISensitiveDataProtector>();

    private Task<Guid> SeedEncryptedPrinterAsync() =>
        SeedPrinterAsync(Protector.Protect(ApiKey), Protector.Protect(Password));

    [Fact]
    public void IsProtected_ProtectorReturnsNullOnFailure_TreatsCiphertextLookalikeAsPlaintext()
    {
        string lookalike = "CfDJ8" + new string('A', 120);
        var protector = new Mock<ISensitiveDataProtector>();
        protector.Setup(p => p.Unprotect(It.IsAny<string?>())).Returns((string?)null);

        Farm.Infrastructure.Data.Interceptors.SensitiveDataEncryptionInterceptor.IsProtected(lookalike, protector.Object)
            .Should().BeFalse("ISensitiveDataProtector documents null on decryption failure");
    }

    [Fact]
    public void PrinterDto_KeepsPreviousConstructorSignatureForPrebuiltPlugins()
    {
        Type[] previous = typeof(Farm.Infrastructure.PrinterDto).GetConstructors()
            .Select(ctor => ctor.GetParameters())
            .Single(parameters => parameters.Any(parameter => parameter.Name == "apiKey"))
            .Select(parameter => parameter.ParameterType)
            .ToArray();

        previous.Should().HaveCount(50);
        object?[] args = previous.Select(type => type.IsValueType ? Activator.CreateInstance(type) : null).ToArray();
        args[0] = Guid.NewGuid();
        args[1] = "plugin";
        args[21] = "secret-key";
        args[23] = "secret-password";
        var dto = (Farm.Infrastructure.PrinterDto)typeof(Farm.Infrastructure.PrinterDto).GetConstructor(previous)!.Invoke(args);

        dto.Name.Should().Be("plugin");
        dto.ApiKeyConfigured.Should().BeNull("credential arguments are discarded");
        System.Text.Json.JsonSerializer.Serialize(dto).Should().NotContain("secret-");
    }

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

    private async Task<Printer> LoadStoredAsync(Guid printerId)
    {
        await using AsyncServiceScope scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>()
            .Printers.AsNoTracking().SingleAsync(p => p.Id == printerId);
    }

    private async Task AssertStoredSecretsAsync(Guid printerId, string expectedApiKey, string expectedPassword)
    {
        Printer stored = await LoadStoredAsync(printerId);

        stored.ApiKey.Should().StartWith("CfDJ", "printer API keys must never be persisted in plaintext")
            .And.NotBe(expectedApiKey, "a CfDJ-looking plaintext must not be stored unchanged");
        stored.Password.Should().StartWith("CfDJ", "printer passwords must never be persisted in plaintext")
            .And.NotBe(expectedPassword);
        Protector.Unprotect(stored.ApiKey).Should().Be(expectedApiKey, "the secret is encrypted exactly once");
        Protector.Unprotect(stored.Password).Should().Be(expectedPassword);
    }
}
