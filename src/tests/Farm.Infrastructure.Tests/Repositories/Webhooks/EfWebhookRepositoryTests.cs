using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain.Webhooks;
using Farm.Infrastructure.Repositories.Webhooks;
using Farm.Infrastructure.Services.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Infrastructure.Tests.Repositories.Webhooks;

/// <summary>
/// The production AppDbContext has no encryption interceptor, so the repository must protect
/// webhook secrets on every write path.
/// </summary>
public sealed class EfWebhookRepositoryTests : IAsyncLifetime, IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DirectoryInfo _keys = Directory.CreateTempSubdirectory("pf-webhook-keys-");
    private readonly SensitiveDataProtector _protector;
    private DbContextOptions<AppDbContext> _options = null!;

    // A persisted key ring uses the production algorithm (CBC + HMAC), unlike the ephemeral provider.
    public EfWebhookRepositoryTests() =>
        _protector = new SensitiveDataProtector(DataProtectionProvider.Create(_keys), NullLogger<SensitiveDataProtector>.Instance);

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
    public async Task AddAndRotate_StoreSecretEncrypted_AndKeepUnchangedCiphertext()
    {
        WebhookSubscription webhook = new() { Name = "hook", Url = "http://hook.local/", Secret = "created-secret" };
        await using (AppDbContext db = new(_options))
        {
            await new EfWebhookRepository(db, _protector).AddAsync(webhook);
        }

        string created = await ReadRawSecretAsync(webhook.Id);
        created.Should().StartWith("CfDJ").And.NotContain("created-secret");
        _protector.Unprotect(created).Should().Be("created-secret");

        await using (AppDbContext db = new(_options))
        {
            EfWebhookRepository repository = new(db, _protector);
            WebhookSubscription loaded = (await repository.GetByIdAsync(webhook.Id))!;
            loaded.Name = "renamed";
            await repository.UpdateAsync(loaded);
        }

        (await ReadRawSecretAsync(webhook.Id)).Should().Be(created, "an unchanged protected secret must not be protected again");

        await using (AppDbContext db = new(_options))
        {
            EfWebhookRepository repository = new(db, _protector);
            WebhookSubscription loaded = (await repository.GetByIdAsync(webhook.Id))!;
            loaded.Secret = "rotated-secret";
            await repository.UpdateAsync(loaded);
        }

        string rotated = await ReadRawSecretAsync(webhook.Id);
        rotated.Should().StartWith("CfDJ").And.NotContain("rotated-secret");
        _protector.Unprotect(rotated).Should().Be("rotated-secret");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProtectedLookingPlaintextSecret_IsStillEncrypted(bool rotate)
    {
        string lookalike = "CfDJ" + new string('x', 120);
        WebhookSubscription webhook = new() { Name = "hook", Url = "http://hook.local/", Secret = rotate ? "initial" : lookalike };
        await using (AppDbContext db = new(_options))
        {
            await new EfWebhookRepository(db, _protector).AddAsync(webhook);
        }

        if (rotate)
        {
            await using AppDbContext db = new(_options);
            EfWebhookRepository repository = new(db, _protector);
            WebhookSubscription loaded = (await repository.GetByIdAsync(webhook.Id))!;
            loaded.Secret = lookalike;
            await repository.UpdateAsync(loaded);
        }

        string stored = await ReadRawSecretAsync(webhook.Id);
        stored.Should().NotBe(lookalike);
        _protector.Unprotect(stored).Should().Be(lookalike);
    }

    [Fact]
    public async Task Add_GenuineCiphertext_IsNotProtectedTwice()
    {
        string ciphertext = _protector.Protect("imported-secret")!;
        WebhookSubscription webhook = new() { Name = "hook", Url = "http://hook.local/", Secret = ciphertext };
        await using (AppDbContext db = new(_options))
        {
            await new EfWebhookRepository(db, _protector).AddAsync(webhook);
        }

        (await ReadRawSecretAsync(webhook.Id)).Should().Be(ciphertext);
    }

    [Fact]
    public async Task MaximumLengthMultiByteSecret_FitsTheColumnOnceProtected()
    {
        string secret = new('界', WebhookSubscription.MaxSecretLength);
        WebhookSubscription webhook = new() { Name = "hook", Url = "http://hook.local/", Secret = secret };
        await using AppDbContext db = new(_options);
        int? maxLength = db.Model.FindEntityType(typeof(WebhookSubscription))!.FindProperty(nameof(WebhookSubscription.Secret))!.GetMaxLength();

        await new EfWebhookRepository(db, _protector).AddAsync(webhook);

        (await ReadRawSecretAsync(webhook.Id)).Length.Should().BeLessThanOrEqualTo(maxLength!.Value);
    }

    private async Task<string> ReadRawSecretAsync(Guid id)
    {
        await using AppDbContext db = new(_options);
        return (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(w => w.Id == id)).Secret!;
    }
}
