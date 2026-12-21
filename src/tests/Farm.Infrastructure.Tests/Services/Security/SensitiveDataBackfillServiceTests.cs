using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Domain.Webhooks;
using Farm.Infrastructure.Services.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Infrastructure.Tests.Services.Security;

public sealed class SensitiveDataBackfillServiceTests : IAsyncLifetime, IDisposable
{
    private const string InvalidProtected = "CfDJ8synthetic-invalid-payload-";

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DirectoryInfo _keys = Directory.CreateTempSubdirectory("pf-backfill-keys-");
    private readonly IDataProtectionProvider _provider;

    // A persisted key ring uses the production algorithm (CBC + HMAC), unlike the ephemeral provider.
    public SensitiveDataBackfillServiceTests() => _provider = DataProtectionProvider.Create(_keys);
    private DbContextOptions<AppDbContext> _options = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        await using AppDbContext db = new(_options);
        _ = await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    public void Dispose()
    {
        _connection.Dispose();
        _keys.Delete(recursive: true);
    }

    [Fact]
    public async Task RunAsync_ProtectsLegacyPlaintextOnce_AndReadsStillDecrypt()
    {
        (Guid printerId, Guid webhookId) = await SeedAsync("legacy-key", "legacy-password", "legacy-secret");
        SensitiveDataBackfillStatus status = new();

        SensitiveDataBackfillResult first = await RunAsync(status);

        first.Should().Be(new SensitiveDataBackfillResult(Protected: 3, AlreadyProtected: 0, Unreadable: 0, Changed: 0));
        (string? apiKey, string? password, string? secret) = await ReadRawAsync(printerId, webhookId);
        new[] { apiKey, password, secret }.Should().OnlyContain(v => v != null && v.StartsWith("CfDJ", StringComparison.Ordinal) && v.Length > 100);
        SensitiveDataProtector reader = new(_provider, NullLogger<SensitiveDataProtector>.Instance);
        reader.Unprotect(apiKey).Should().Be("legacy-key");
        reader.Unprotect(password).Should().Be("legacy-password");
        reader.Unprotect(secret).Should().Be("legacy-secret");

        SensitiveDataBackfillResult second = await RunAsync(status);

        second.Should().Be(new SensitiveDataBackfillResult(Protected: 0, AlreadyProtected: 3, Unreadable: 0, Changed: 0));
        (await ReadRawAsync(printerId, webhookId)).Should().Be((apiKey, password, secret), "protected values must not be protected twice");
        status.Current!.Result.Should().Be(second);
    }

    [Fact]
    public async Task RunAsync_LeavesUnreadableProtectedValuesUnchanged_AndReportsThem()
    {
        string invalid = InvalidProtected + new string('x', 100);
        string valid = _provider.CreateProtector(SensitiveDataProtector.Purpose).Protect("existing-key");
        (Guid printerId, Guid webhookId) = await SeedAsync(valid, invalid, invalid);
        SensitiveDataBackfillStatus status = new();

        SensitiveDataBackfillResult result = await RunAsync(status);

        result.Should().Be(new SensitiveDataBackfillResult(Protected: 0, AlreadyProtected: 1, Unreadable: 2, Changed: 0));
        (await ReadRawAsync(printerId, webhookId)).Should().Be((valid, invalid, invalid));
    }

    [Fact]
    public async Task RunAsync_ProtectsWithTheSensitiveDataProtectorPurpose()
    {
        (Guid printerId, Guid webhookId) = await SeedAsync("legacy-key", null, null);

        SensitiveDataBackfillResult result = await RunAsync(new SensitiveDataBackfillStatus());

        result.Protected.Should().Be(1);
        (string? apiKey, _, _) = await ReadRawAsync(printerId, webhookId);
        _provider.CreateProtector(SensitiveDataProtector.Purpose).Unprotect(apiKey!).Should().Be("legacy-key");
        FluentActions.Invoking(() => _provider.CreateProtector("other-purpose").Unprotect(apiKey!))
            .Should().Throw<System.Security.Cryptography.CryptographicException>();
    }

    private async Task<SensitiveDataBackfillResult> RunAsync(SensitiveDataBackfillStatus status)
    {
        await using AppDbContext db = new(_options);
        return await new SensitiveDataBackfillService(
            db, _provider, status, NullLogger<SensitiveDataBackfillService>.Instance).RunAsync();
    }

    private async Task<(Guid PrinterId, Guid WebhookId)> SeedAsync(string? apiKey, string? password, string? secret)
    {
        await using AppDbContext db = new(_options);
        Guid manufacturerId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();
        db.Manufacturers.Add(new Manufacturer { Id = manufacturerId, Name = "TestCo" });
        db.PrinterModels.Add(new PrinterModel { Id = modelId, Name = "Model", ManufacturerId = manufacturerId });
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = "P",
            ServerUrl = "http://printer.local",
            ManufacturerId = manufacturerId,
            ModelId = modelId,
            ApiKey = apiKey,
            Password = password,
        };
        WebhookSubscription webhook = new() { Name = "hook", Url = "http://hook.local/", Secret = secret };
        db.Printers.Add(printer);
        db.WebhookSubscriptions.Add(webhook);
        await db.SaveChangesAsync();
        return (printer.Id, webhook.Id);
    }

    private async Task<(string? ApiKey, string? Password, string? Secret)> ReadRawAsync(Guid printerId, Guid webhookId)
    {
        await using AppDbContext db = new(_options);
        Printer printer = await db.Printers.AsNoTracking().SingleAsync(p => p.Id == printerId);
        WebhookSubscription webhook = await db.WebhookSubscriptions.AsNoTracking().SingleAsync(w => w.Id == webhookId);
        return (printer.ApiKey, printer.Password, webhook.Secret);
    }
}
