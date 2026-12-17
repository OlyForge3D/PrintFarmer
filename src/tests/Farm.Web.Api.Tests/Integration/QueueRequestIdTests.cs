using System.Net;
using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Security;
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

        using HttpResponseMessage found = await LookupAsync(client, requestId);
        _ = found.StatusCode.Should().Be(HttpStatusCode.OK);
        using JsonDocument foundJson = JsonDocument.Parse(await found.Content.ReadAsStringAsync());
        JsonElement job = foundJson.RootElement;
        _ = job.GetProperty("id").GetGuid().Should().Be(createdJobId).And.NotBe(otherJobId);
        _ = job.GetProperty("status").GetString().Should().Be("Queued");
        _ = job.GetProperty("rowVersion").GetString().Should().Be(createdRowVersion);
        _ = found.Headers.ETag?.Tag.Should().Be($"\"{createdRowVersion}\"");

        using HttpResponseMessage unknown = await LookupAsync(client, Guid.NewGuid().ToString());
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
        object body = new
        {
            gcodeFileId,
            assignedPrinterId = printerId,
            priority = "Normal",
            requiredCapabilities = new[] { "enclosure", "hardened_nozzle" },
        };

        using HttpResponseMessage first = await EnqueueAsync(client, body, requestId);
        _ = first.StatusCode.Should().Be(HttpStatusCode.Created);
        using HttpResponseMessage second = await EnqueueAsync(client, body, requestId);
        _ = second.StatusCode.Should().Be(HttpStatusCode.OK);
        _ = second.Headers.GetValues("Idempotency-Replayed").Should().ContainSingle().Which.Should().Be("true");
        _ = (await ReadIdAsync(second)).Should().Be(await ReadIdAsync(first));

        using HttpResponseMessage reordered = await EnqueueAsync(
            client,
            new
            {
                gcodeFileId,
                assignedPrinterId = printerId,
                priority = "Normal",
                requiredCapabilities = new[] { "HARDENED_NOZZLE", "Enclosure" },
            },
            requestId);
        _ = reordered.StatusCode.Should().Be(HttpStatusCode.OK);

        using HttpResponseMessage changed = await EnqueueAsync(
            client,
            new
            {
                gcodeFileId,
                assignedPrinterId = printerId,
                priority = "High",
                requiredCapabilities = new[] { "enclosure", "hardened_nozzle" },
            },
            requestId);
        _ = changed.StatusCode.Should().Be(HttpStatusCode.Conflict);

        using HttpResponseMessage capabilitiesOnly = await EnqueueAsync(
            client,
            new { gcodeFileId, assignedPrinterId = printerId, priority = "Normal", requiredCapabilities = new[] { "enclosure" } },
            requestId);
        _ = capabilitiesOnly.StatusCode.Should().Be(HttpStatusCode.Conflict);

        using IServiceScope scope = _factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        int jobs = await db.PrintJobs.CountAsync(j => j.GcodeFileId == gcodeFileId);
        _ = jobs.Should().Be(1);
    }

    [Fact]
    public async Task SimultaneousCreatesWithOneRequestId_CreateASingleJobAsync()
    {
        (Guid printerId, Guid gcodeFileId) = await SeedPrinterAndFileAsync();
        using HttpClient client = await _factory.CreateAdminClientAsync(
            username: "request-id-race",
            email: "request-id-race@example.com");
        string requestId = Guid.NewGuid().ToString();
        object body = new { gcodeFileId, assignedPrinterId = printerId, priority = "Normal" };

        HttpResponseMessage[] responses = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(_ => EnqueueAsync(client, body, requestId)));
        try
        {
            _ = responses.Select(r => r.StatusCode).Should()
                .OnlyContain(status => status == HttpStatusCode.Created || status == HttpStatusCode.OK);
            Guid[] ids = await Task.WhenAll(responses.Select(ReadIdAsync));
            _ = ids.Distinct().Should().ContainSingle();
        }
        finally
        {
            foreach (HttpResponseMessage response in responses)
            {
                response.Dispose();
            }
        }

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

        using HttpResponseMessage hidden = await LookupAsync(stranger, requestId);
        _ = hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using HttpResponseMessage separate = await EnqueueAsync(stranger, body, requestId);
        _ = separate.StatusCode.Should().Be(HttpStatusCode.Created);
        _ = (await ReadIdAsync(separate)).Should().NotBe(await ReadIdAsync(created));
    }

    [Fact]
    public async Task RequestId_WithReservedUrlCharacters_RoundTripsThroughTheLookupAsync()
    {
        (Guid printerId, Guid gcodeFileId) = await SeedPrinterAndFileAsync();
        using HttpClient client = await _factory.CreateAdminClientAsync(
            username: "request-id-reserved",
            email: "request-id-reserved@example.com");
        object body = new { gcodeFileId, assignedPrinterId = printerId, priority = "Normal" };

        foreach (string requestId in new[] { "a/b", "..", ".", "%2F", "q?x=1&y=2#z", "a+b" })
        {
            using HttpResponseMessage created = await EnqueueAsync(client, body, requestId);
            _ = created.StatusCode.Should().Be(HttpStatusCode.Created, requestId);

            using HttpResponseMessage found = await LookupAsync(client, requestId);
            _ = found.StatusCode.Should().Be(HttpStatusCode.OK, requestId);
            _ = (await ReadIdAsync(found)).Should().Be(await ReadIdAsync(created), requestId);
        }
    }

    [Fact]
    public async Task Replay_AfterJobAccessIsRevoked_ReturnsNotFoundLikeTheLookupAsync()
    {
        await using CustomWebApplicationFactory factory = new(
            new Dictionary<string, string?>
            {
                ["Testing:UseTestAuthentication"] = "true",
                ["Security:DevModeBypassAuth"] = "false",
            });
        (Guid printerId, Guid gcodeFileId) = await SeedPrinterAndFileAsync(factory);
        using HttpClient client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", Guid.NewGuid().ToString());
        client.DefaultRequestHeaders.Add("X-Test-Roles", "operator");
        client.DefaultRequestHeaders.Add(
            "X-Test-Permissions",
            $"{PrintFarmerPermissions.Queue.Read},{PrintFarmerPermissions.Queue.Write}");
        string requestId = Guid.NewGuid().ToString();
        object body = new { gcodeFileId, assignedPrinterId = printerId, priority = "Normal" };

        using HttpResponseMessage created = await EnqueueAsync(client, body, requestId);
        _ = created.StatusCode.Should().Be(HttpStatusCode.Created);

        await using (AsyncServiceScope scope = factory.Services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            DateTime now = DateTime.UtcNow;
            PrinterGroup restricted = new() { Id = Guid.NewGuid(), Name = "Request ID restricted" };
            Role other = new()
            {
                Id = Guid.NewGuid(),
                Name = $"request-id-other-{Guid.NewGuid():N}",
                DisplayName = "Request ID other",
                CreatedAt = now,
                UpdatedAt = now,
            };
            _ = db.PrinterGroups.Add(restricted);
            _ = db.Roles.Add(other);
            _ = db.PrinterGroupAccesses.Add(new PrinterGroupAccess
            {
                Id = Guid.NewGuid(),
                PrinterGroupId = restricted.Id,
                RoleId = other.Id,
                AccessLevel = PrinterGroupAccessLevel.View,
            });
            Printer printer = await db.Printers.SingleAsync(p => p.Id == printerId);
            printer.PrinterGroupId = restricted.Id;
            _ = await db.SaveChangesAsync();
        }

        using HttpResponseMessage replay = await EnqueueAsync(client, body, requestId);
        _ = replay.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _ = (await replay.Content.ReadAsStringAsync()).Should().NotContain(printerId.ToString());
        using HttpResponseMessage lookup = await LookupAsync(client, requestId);
        _ = lookup.StatusCode.Should().Be(HttpStatusCode.NotFound);

        await using AsyncServiceScope verify = factory.Services.CreateAsyncScope();
        int jobs = await verify.ServiceProvider.GetRequiredService<AppDbContext>()
            .PrintJobs.CountAsync(j => j.GcodeFileId == gcodeFileId);
        _ = jobs.Should().Be(1);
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

    private static Task<HttpResponseMessage> LookupAsync(HttpClient client, string requestId) =>
        client.GetAsync($"/api/job-queue/requests?requestId={Uri.EscapeDataString(requestId)}");

    private static async Task<Guid> ReadIdAsync(HttpResponseMessage response)
    {
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("id").GetGuid();
    }

    private Task<(Guid PrinterId, Guid GcodeFileId)> SeedPrinterAndFileAsync() => SeedPrinterAndFileAsync(_factory);

    private static async Task<(Guid PrinterId, Guid GcodeFileId)> SeedPrinterAndFileAsync(CustomWebApplicationFactory factory)
    {
        Guid printerId = Guid.NewGuid();
        Guid manufacturerId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();
        Guid folderId = Guid.NewGuid();
        Guid gcodeFileId = Guid.NewGuid();
        DateTime now = DateTime.UtcNow;

        using IServiceScope scope = factory.Services.CreateScope();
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
