using System.Net;
using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Farm.Web.Api.Tests.Integration;

/// <summary>
/// Caller-scoped request IDs on standard <c>POST /api/job-queue</c>: a client whose create
/// reply is lost or late can read back exactly the job its request created, never another job
/// for the same file and printer, and the lookup itself changes nothing.
/// </summary>
public sealed class QueueRequestIdTests : IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory = CustomWebApplicationFactory.CreateWithIsolatedDatabase();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task LostCreateReply_LookupReturnsThatRequestsJobNotAnIndistinguishableOneAsync()
    {
        (Guid printerId, Guid gcodeFileId) = await SeedPrinterAndFileAsync();
        using HttpClient client = await _factory.CreateAdminClientAsync(
            username: "request-id-owner",
            email: "request-id-owner@example.com");
        object body = new { gcodeFileId, assignedPrinterId = printerId, priority = "Normal" };

        using HttpResponseMessage other = await EnqueueAsync(client, body, requestId: null);
        _ = other.StatusCode.Should().Be(HttpStatusCode.Created);
        Guid otherJobId = await ReadIdAsync(other);

        string requestId = Guid.NewGuid().ToString();
        using HttpResponseMessage created = await EnqueueAsync(client, body, requestId);
        _ = created.StatusCode.Should().Be(HttpStatusCode.Created);
        using JsonDocument createdJson = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        Guid createdJobId = createdJson.RootElement.GetProperty("id").GetGuid();
        string? createdRowVersion = createdJson.RootElement.GetProperty("rowVersion").GetString();

        using HttpResponseMessage found = await client.GetAsync($"/api/job-queue/requests/{requestId}");
        _ = found.StatusCode.Should().Be(HttpStatusCode.OK);
        using JsonDocument foundJson = JsonDocument.Parse(await found.Content.ReadAsStringAsync());
        JsonElement job = foundJson.RootElement;
        _ = job.GetProperty("id").GetGuid().Should().Be(createdJobId).And.NotBe(otherJobId);
        _ = job.GetProperty("status").GetString().Should().Be("Queued");
        _ = job.GetProperty("rowVersion").GetString().Should().Be(createdRowVersion);
        _ = found.Headers.ETag?.Tag.Should().Be($"\"{createdRowVersion}\"");

        using HttpResponseMessage unknown = await client.GetAsync($"/api/job-queue/requests/{Guid.NewGuid()}");
        _ = unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using IServiceScope scope = _factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        int jobs = await db.PrintJobs.CountAsync(j => j.GcodeFileId == gcodeFileId);
        _ = jobs.Should().Be(2);
    }

    [Fact]
    public async Task DelayedDuplicateCreate_ReplaysTheSingleJobAndDifferentPayloadConflictsAsync()
    {
        (Guid printerId, Guid gcodeFileId) = await SeedPrinterAndFileAsync();
        using HttpClient client = await _factory.CreateAdminClientAsync(
            username: "request-id-replay",
            email: "request-id-replay@example.com");
        string requestId = Guid.NewGuid().ToString();
        object body = new { gcodeFileId, assignedPrinterId = printerId, priority = "Normal" };

        using HttpResponseMessage first = await EnqueueAsync(client, body, requestId);
        _ = first.StatusCode.Should().Be(HttpStatusCode.Created);
        using HttpResponseMessage second = await EnqueueAsync(client, body, requestId);
        _ = second.StatusCode.Should().Be(HttpStatusCode.OK);
        _ = second.Headers.GetValues("Idempotency-Replayed").Should().ContainSingle().Which.Should().Be("true");
        _ = (await ReadIdAsync(second)).Should().Be(await ReadIdAsync(first));

        using HttpResponseMessage changed = await EnqueueAsync(
            client,
            new { gcodeFileId, assignedPrinterId = printerId, priority = "High" },
            requestId);
        _ = changed.StatusCode.Should().Be(HttpStatusCode.Conflict);

        using IServiceScope scope = _factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        int jobs = await db.PrintJobs.CountAsync(j => j.GcodeFileId == gcodeFileId);
        _ = jobs.Should().Be(1);
    }

    [Fact]
    public async Task RequestId_IsScopedToTheCreatingCallerAsync()
    {
        (Guid printerId, Guid gcodeFileId) = await SeedPrinterAndFileAsync();
        using HttpClient owner = await _factory.CreateAdminClientAsync(
            username: "request-id-first",
            email: "request-id-first@example.com");
        using HttpClient stranger = await _factory.CreateAdminClientAsync(
            username: "request-id-second",
            email: "request-id-second@example.com");
        string requestId = Guid.NewGuid().ToString();
        object body = new { gcodeFileId, assignedPrinterId = printerId, priority = "Normal" };

        using HttpResponseMessage created = await EnqueueAsync(owner, body, requestId);
        _ = created.StatusCode.Should().Be(HttpStatusCode.Created);

        using HttpResponseMessage hidden = await stranger.GetAsync($"/api/job-queue/requests/{requestId}");
        _ = hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using HttpResponseMessage separate = await EnqueueAsync(stranger, body, requestId);
        _ = separate.StatusCode.Should().Be(HttpStatusCode.Created);
        _ = (await ReadIdAsync(separate)).Should().NotBe(await ReadIdAsync(created));
    }

    [Fact]
    public async Task Database_RejectsASecondStandardJobWithTheSameRequestIdAsync()
    {
        using IServiceScope scope = _factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        DateTime now = DateTime.UtcNow;
        PrintJob Job() => new()
        {
            Id = Guid.NewGuid(),
            Name = "Request ID Job",
            Status = PrintJobStatus.Queued,
            Priority = (int)PrintJobPriority.Normal,
            JobKind = JobKind.Standard,
            Copies = 1,
            CreatedAt = now,
            UpdatedAt = now,
            QueuedAt = now,
            IdempotencyScope = "queue-request:user:test",
            IdempotencyKey = "same-request",
            IdempotencyRequestSha256 = new string('a', 64),
        };

        _ = db.PrintJobs.Add(Job());
        _ = await db.SaveChangesAsync();
        _ = db.PrintJobs.Add(Job());

        _ = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    private static async Task<HttpResponseMessage> EnqueueAsync(HttpClient client, object body, string? requestId)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "/api/job-queue")
        {
            Content = JsonContent.Create(body),
        };
        if (requestId is not null)
        {
            request.Headers.Add("Idempotency-Key", requestId);
        }

        return await client.SendAsync(request);
    }

    private static async Task<Guid> ReadIdAsync(HttpResponseMessage response)
    {
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("id").GetGuid();
    }

    private async Task<(Guid PrinterId, Guid GcodeFileId)> SeedPrinterAndFileAsync()
    {
        Guid printerId = Guid.NewGuid();
        Guid manufacturerId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();
        Guid folderId = Guid.NewGuid();
        Guid gcodeFileId = Guid.NewGuid();
        DateTime now = DateTime.UtcNow;

        using IServiceScope scope = _factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        _ = db.Manufacturers.Add(new Manufacturer { Id = manufacturerId, Name = "Request ID Manufacturer" });
        _ = db.PrinterModels.Add(new PrinterModel { Id = modelId, ManufacturerId = manufacturerId, Name = "Request ID Model" });
        _ = db.Printers.Add(new Printer
        {
            Id = printerId,
            Name = "Request ID Printer",
            ServerUrl = "http://10.0.0.52",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            ManufacturerId = manufacturerId,
            ModelId = modelId,
            IsEnabled = true,
            IsAvailable = true,
        });
        _ = db.Set<FolderNode>().Add(new FolderNode
        {
            Id = folderId,
            Path = "/request-id",
            FolderType = "gcode",
            CreatedAt = now,
        });
        _ = db.GcodeFiles.Add(new GcodeFile
        {
            Id = gcodeFileId,
            Name = "request-id.gcode",
            FileName = $"{Guid.NewGuid()}.gcode",
            FilePath = "/request-id/",
            FolderId = folderId,
            FileHash = new string('b', 64),
            UploadedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
            Source = GcodeSource.Upload,
        });
        _ = await db.SaveChangesAsync();
        return (printerId, gcodeFileId);
    }
}
