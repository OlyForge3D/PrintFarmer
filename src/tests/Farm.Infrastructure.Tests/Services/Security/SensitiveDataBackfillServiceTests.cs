using System.Data.Common;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Domain.Webhooks;
using Farm.Infrastructure.Services.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Infrastructure.Tests.Services.Security;

public sealed class SensitiveDataBackfillServiceTests : IAsyncLifetime, IDisposable
{
    private const string InvalidProtected = "CfDJ8synthetic-invalid-payload-";

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DirectoryInfo _keys = Directory.CreateTempSubdirectory("pf-backfill-keys-");
    private readonly IDataProtectionProvider _provider;
    private DbContextOptions<AppDbContext> _options = null!;

    // A persisted key ring uses the production algorithm (CBC + HMAC), unlike the ephemeral provider.
    public SensitiveDataBackfillServiceTests() => _provider = DataProtectionProvider.Create(_keys);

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
        result.NeedsAttention.Should().BeTrue();
        (await ReadRawAsync(printerId, webhookId)).Should().Be((valid, invalid, invalid));
    }

    [Theory]
    [InlineData("CfDJ8")]
    [InlineData("CfDJ8truncated-payload")]
    public async Task RunAsync_ShortCorruptedProtectedValue_IsLeftUnchangedAndReported(string corrupted)
    {
        (Guid printerId, Guid webhookId) = await SeedAsync(corrupted, null, null);

        SensitiveDataBackfillResult result = await RunAsync(new SensitiveDataBackfillStatus());

        result.Should().Be(new SensitiveDataBackfillResult(Protected: 0, AlreadyProtected: 0, Unreadable: 1, Changed: 0));
        (await ReadRawAsync(printerId, webhookId)).ApiKey.Should().Be(corrupted);
    }

    [Theory]
    [InlineData("CfDJx-legacy-plaintext")]
    [InlineData("  ")]
    public async Task RunAsync_PlaintextResemblingCiphertextOrSpacesOnly_IsProtected(string legacy)
    {
        (Guid printerId, Guid webhookId) = await SeedAsync(null, legacy, null);

        SensitiveDataBackfillResult result = await RunAsync(new SensitiveDataBackfillStatus());

        result.Should().Be(new SensitiveDataBackfillResult(Protected: 1, AlreadyProtected: 0, Unreadable: 0, Changed: 0));
        string? stored = (await ReadRawAsync(printerId, webhookId)).Password;
        _provider.CreateProtector(SensitiveDataProtector.Purpose).Unprotect(stored!).Should().Be(legacy);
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

    [Fact]
    public async Task RunAsync_ValueTooLongOnceProtected_IsReportedAndRemainingValuesAreStillProtected()
    {
        // Fits the 2048-character column as plaintext but not once protected.
        string tooLong = new('s', 1600);
        WebhookSubscription first = new() { Name = "long", Url = "http://hook.local/a", Secret = tooLong };
        WebhookSubscription second = new() { Name = "short", Url = "http://hook.local/b", Secret = "short-secret" };
        await using (AppDbContext seed = new(_options))
        {
            seed.WebhookSubscriptions.AddRange(first, second);
            await seed.SaveChangesAsync();
        }

        SensitiveDataBackfillResult result = await RunAsync(new SensitiveDataBackfillStatus());

        result.Should().Be(new SensitiveDataBackfillResult(Protected: 1, AlreadyProtected: 0, Unreadable: 0, Changed: 0, Failed: 1));
        result.NeedsAttention.Should().BeTrue();
        await using AppDbContext db = new(_options);
        (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(w => w.Id == first.Id)).Secret.Should().Be(tooLong);
        string? stored = (await db.WebhookSubscriptions.AsNoTracking().SingleAsync(w => w.Id == second.Id)).Secret;
        _provider.CreateProtector(SensitiveDataProtector.Purpose).Unprotect(stored!).Should().Be("short-secret");
    }

    [Fact]
    public async Task RunAsync_ValueEditedConcurrently_IsNotOverwritten()
    {
        (Guid printerId, Guid webhookId) = await SeedAsync("legacy-key", null, null);
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(new ConcurrentEditInterceptor())
            .Options;

        SensitiveDataBackfillResult? result;
        await using (AppDbContext db = new(options))
        {
            result = await new SensitiveDataBackfillService(
                db, _provider, new SensitiveDataBackfillStatus(), NullLogger<SensitiveDataBackfillService>.Instance).RunAsync();
        }

        result.Should().Be(new SensitiveDataBackfillResult(Protected: 1, AlreadyProtected: 0, Unreadable: 0, Changed: 1));
        result.NeedsAttention.Should().BeFalse();
        string? stored = (await ReadRawAsync(printerId, webhookId)).ApiKey;
        _provider.CreateProtector(SensitiveDataProtector.Purpose).Unprotect(stored!)
            .Should().Be(ConcurrentEditInterceptor.EditedValue, "the concurrent edit is kept and then protected, not overwritten");
    }

    [Fact]
    public async Task RunAsync_ValueKeepsChangingConcurrently_IsReportedAsNeedingAttention()
    {
        (Guid printerId, Guid webhookId) = await SeedAsync("legacy-key", null, null);
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(new ConcurrentEditInterceptor(editEveryUpdate: true))
            .Options;

        SensitiveDataBackfillResult? result;
        await using (AppDbContext db = new(options))
        {
            result = await new SensitiveDataBackfillService(
                db, _provider, new SensitiveDataBackfillStatus(), NullLogger<SensitiveDataBackfillService>.Instance).RunAsync();
        }

        result.Should().Be(new SensitiveDataBackfillResult(Protected: 0, AlreadyProtected: 0, Unreadable: 0, Changed: 1, Failed: 1));
        result!.NeedsAttention.Should().BeTrue("a value still plaintext after the retries must not be reported as encrypted");
        (await ReadRawAsync(printerId, webhookId)).ApiKey.Should().StartWith(ConcurrentEditInterceptor.EditedValue);
    }

    [Fact]
    public async Task RunAsync_DeadlineExceeded_RecordsFailureWithoutThrowing()
    {
        _ = await SeedAsync("legacy-key", null, null);
        SensitiveDataBackfillStatus status = new();
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>(_options)
            .AddInterceptors(new WaitForCancellationInterceptor())
            .Options;
        await using AppDbContext db = new(options);
        SensitiveDataBackfillService service = new(db, _provider, status, NullLogger<SensitiveDataBackfillService>.Instance)
        {
            Deadline = TimeSpan.FromMilliseconds(50),
        };

        SensitiveDataBackfillResult? result = await service.RunAsync().WaitAsync(TimeSpan.FromSeconds(15));

        result.Should().BeNull();
        status.Current.Should().Be(new SensitiveDataBackfillSnapshot(null, Failed: true));
    }

    [Fact]
    public async Task RunAsync_KeyStoreFailure_RecordsFailureWithoutThrowing()
    {
        _ = await SeedAsync("legacy-key", null, null);
        SensitiveDataBackfillStatus status = new();
        await using AppDbContext db = new(_options);
        SensitiveDataBackfillService service = new(db, new FailingKeyStoreProvider(), status, NullLogger<SensitiveDataBackfillService>.Instance);

        SensitiveDataBackfillResult? result = await service.RunAsync();

        result.Should().BeNull("an unwritable key ring must not abort application startup");
        status.Current.Should().Be(new SensitiveDataBackfillSnapshot(null, Failed: true));
    }

    [Fact]
    public async Task RunAsync_CallerCancellation_Propagates()
    {
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();
        await using AppDbContext db = new(_options);
        SensitiveDataBackfillService service = new(db, _provider, new SensitiveDataBackfillStatus(), NullLogger<SensitiveDataBackfillService>.Instance);

        Func<Task> run = async () => await service.RunAsync(cancelled.Token);

        _ = await run.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void ConditionalUpdates_OnSqlServer_CompareExactlyIncludingCaseAndTrailingSpaces()
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=unused;Database=unused;TrustServerCertificate=True")
            .Options;
        using AppDbContext db = new(options);
        SensitiveDataBackfillService service = new(db, _provider, new SensitiveDataBackfillStatus(), NullLogger<SensitiveDataBackfillService>.Instance);

        string[] sql =
        [
            service.PrintersWithApiKey(Guid.NewGuid(), "abc").ToQueryString(),
            service.PrintersWithPassword(Guid.NewGuid(), "abc").ToQueryString(),
            service.WebhooksWithSecret(Guid.NewGuid(), "abc").ToQueryString(),
        ];

        sql.Should().OnlyContain(q => q.Contains("COLLATE Latin1_General_BIN2", StringComparison.Ordinal) && q.Contains("N'|'", StringComparison.Ordinal));
    }

    private async Task<SensitiveDataBackfillResult> RunAsync(SensitiveDataBackfillStatus status)
    {
        await using AppDbContext db = new(_options);
        return await new SensitiveDataBackfillService(
            db, _provider, status, NullLogger<SensitiveDataBackfillService>.Instance).RunAsync()
            ?? throw new InvalidOperationException("The backfill run failed.");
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

    /// <summary>Simulates a key ring that cannot be written, as on a read-only key volume.</summary>
    private sealed class FailingKeyStoreProvider : IDataProtector
    {
        public IDataProtector CreateProtector(string purpose) => this;

        public byte[] Protect(byte[] plaintext) => throw new IOException("Key ring is read-only.");

        public byte[] Unprotect(byte[] protectedData) => throw new IOException("Key ring is read-only.");
    }

    // Keep the read pending so the service's deadline wins regardless of query or timer scheduling.
    private sealed class WaitForCancellationInterceptor : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return result;
        }
    }

    /// <summary>Simulates an edit that lands between the backfill read and its conditional update.</summary>
    private sealed class ConcurrentEditInterceptor : DbCommandInterceptor
    {
        public const string EditedValue = "edited-concurrently";

        private readonly bool _editEveryUpdate;
        private int _edits;

        public ConcurrentEditInterceptor(bool editEveryUpdate = false) => _editEveryUpdate = editEveryUpdate;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if ((_editEveryUpdate || _edits == 0) && command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                _edits++;
                string value = _editEveryUpdate ? EditedValue + "-" + _edits : EditedValue;
                await using DbCommand edit = command.Connection!.CreateCommand();
                edit.Transaction = command.Transaction;
                edit.CommandText = "UPDATE \"Printers\" SET \"ApiKey\" = '" + value + "'";
                _ = await edit.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }
}
