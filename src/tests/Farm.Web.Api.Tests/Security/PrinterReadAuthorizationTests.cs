using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Authorization;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Security;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Modules.PrintQueue.Controllers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace Farm.Web.Api.Tests.Security;

/// <summary>
/// Regression coverage for issue #1292: printer-scoped read endpoints and the camera-proxy
/// endpoints must enforce the same <see cref="PrinterGroupAccess"/> check that write endpoints
/// and the SignalR hub already enforce. A caller without a matching role on a restricted
/// <see cref="PrinterGroup"/> must never observe another group's printer, whether by id or via
/// the collection endpoints.
/// </summary>
public sealed class PrinterReadAuthorizationTests : IAsyncLifetime, IDisposable
{
    private readonly Mock<IPrintersService> _printers = new();
    private readonly Mock<IPrinterVersionCache> _versionCache = new();
    private readonly Mock<Farm.Infrastructure.Services.Printers.IPrinterToolheadSwapValidator> _swapValidator = new();
    private readonly PrinterReadFactory _factory;

    public PrinterReadAuthorizationTests()
    {
        _factory = new PrinterReadFactory(_printers, _versionCache, _swapValidator);

        _versionCache
            .Setup(cache => cache.GetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
            .ReturnsAsync((Guid id, CancellationToken _, bool _) => new PrinterVersionInfoDto(
                id,
                PrinterBackend.Moonraker,
                Supported: true,
                FirmwareVersion: "1.0.0",
                BackendVersion: "1.0.0",
                ApiVersion: "1",
                RetrievedAtUtc: DateTime.UtcNow));
        _swapValidator
            .Setup(validator => validator.ValidateAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Farm.Infrastructure.Services.Printers.SwapValidationResult(
                Farm.Infrastructure.Services.Printers.SwapValidationOutcome.Validated,
                new Farm.Infrastructure.Services.Printers.SwapValidationResultDto(
                    Farm.Infrastructure.Services.Printers.SwapValidationStatus.Ok,
                    null,
                    null,
                    Array.Empty<Farm.Infrastructure.Services.Printers.SwapValidationAffectedJobDto>(),
                    null)));

        _printers
            .Setup(service => service.FindByIdWithIncludesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken _) => Task.FromResult<Printer?>(new Printer
            {
                Id = id,
                Name = "Stub printer",
                ServerUrl = $"http://stub-{id:N}",
                ManufacturerId = Guid.NewGuid(),
                ModelId = Guid.NewGuid(),
            }));
        _printers
            .Setup(service => service.GetPrintJobStatusAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PrintJobStatusDto?)null);
        _printers
            .Setup(service => service.GetPrintJobObjectsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken _) => Task.FromResult<PrintJobObjectListDto?>(
                new PrintJobObjectListDto(id, null, Array.Empty<PrintJobObjectDto>())));
        _printers
            .Setup(service => service.GetStatusDtoAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken _) => Task.FromResult(
                new PrinterStatusDto(id, IsOnline: false, State: null)));
        _printers
            .Setup(service => service.GetPrinterDtoAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken _) => Task.FromResult(
                new PrinterDto(id, "Stub printer", null, false, null)));
        _printers
            .Setup(service => service.GetCameraUrlsForPrinterAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(("http://camera.example.invalid/stream", "http://camera.example.invalid/snapshot"));
        _printers
            .Setup(service => service.GetCameraSnapshotAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        _printers
            .Setup(service => service.ListPrinterSpoolsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<SpoolmanSpoolDto>?)Array.Empty<SpoolmanSpoolDto>());
        _printers
            .Setup(service => service.GetHistoryListAsync(
                It.IsAny<Guid>(),
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryListResponse { Count = 0, Jobs = [] });
        _printers
            .Setup(service => service.GetHistoryJobAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryJob { JobId = "job-1", Exists = true });
        _printers
            .Setup(service => service.GetHistoryTotalsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryTotals { JobTotals = new JobTotals() });

        // These "success path" setups exist so that a matching-role caller (or a hypothetical
        // guard regression) is *distinguishable* from the authorization-shaped 404: if the
        // PrinterGroup gate on these mutating endpoints were removed, the mocked service would
        // now report success (or, for SetToolheadSpoolAsync, the 428 If-Match precondition
        // reached only once FindByIdAsync resolves a real printer) — never the coincidental 404
        // an unconfigured mock produces — which is what proves the deny tests below are
        // load-bearing rather than tautological.
        _printers
            .Setup(service => service.FindByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken _) => Task.FromResult<Printer?>(new Printer
            {
                Id = id,
                Name = "Stub printer",
                ServerUrl = $"http://stub-{id:N}",
                ManufacturerId = Guid.NewGuid(),
                ModelId = Guid.NewGuid(),
            }));
        _printers
            .Setup(service => service.EnableCameraAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _printers
            .Setup(service => service.DisableCameraAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _printers
            .Setup(service => service.UnloadFilamentAsync(It.IsAny<Guid>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FilamentUnloadResult(true, "unloaded"));
        _printers
            .Setup(service => service.SetToolheadSpoolAsync(
                It.IsAny<Guid>(),
                It.IsAny<int>(),
                It.IsAny<int>(),
                It.IsAny<Farm.Infrastructure.Services.Printers.FilamentSwapOverrideContext?>(),
                It.IsAny<Farm.Infrastructure.Services.Printers.SpoolBindPolicy>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommandResult(true, null));
        _printers
            .Setup(service => service.DeleteHistoryJobAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    public void Dispose() => _factory.Dispose();

    public static IEnumerable<object[]> RestrictedReadEndpoints()
    {
        yield return new object[] { "printjob" };
        yield return new object[] { "printjob/objects" };
        yield return new object[] { "status" };
        yield return new object[] { string.Empty };
        yield return new object[] { "details" };
        yield return new object[] { "camera/url" };
        yield return new object[] { "camera/stream" };
        yield return new object[] { "camera/snapshot" };
        yield return new object[] { "snapshot" };
        yield return new object[] { "spoolman/spools" };
        yield return new object[] { "history" };
        yield return new object[] { "history/totals" };
        yield return new object[] { "history/job-1" };
        yield return new object[] { "version" };
        yield return new object[] { "backend-capabilities" };
        yield return new object[] { "toolheads/0/swap-validation?spoolId=1" };
    }

    [Fact]
    public async Task DeleteHistoryJob_CrossGroupCallerDenied_Returns404()
    {
        Guid printerId = await SeedRestrictedPrinterAsync();
        using HttpClient client = CreateForeignRoleClient(Guid.NewGuid(), PrintFarmerPermissions.Queue.Write);

        HttpResponseMessage response = await client.DeleteAsync(BuildUrl(printerId, "history/job-1"));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyTemplate_NoManageAccess_Returns404WithoutReadingOrWriting(bool hasViewAccess)
    {
        (Guid printerId, Guid roleId) = await SeedRestrictedPrinterWithRoleAsync();
        Printer printer = SetupCatalogReviewPrinter(printerId);
        using HttpClient client = hasViewAccess
            ? await CreateClientWithRoleAsync(Guid.NewGuid(), roleId, "catalog-viewer")
            : CreateForeignRoleClient(Guid.NewGuid());
        client.DefaultRequestHeaders.Add("X-Test-Permissions", "printers:admin");

        if (hasViewAccess)
        {
            PrinterModelTemplateReviewDto review = (await client.GetFromJsonAsync<PrinterModelTemplateReviewDto>(
                BuildUrl(printerId, "template-differences")))!;
            review.CanManage.Should().BeFalse();
        }

        HttpResponseMessage response = await client.PostAsJsonAsync(
            BuildUrl(printerId, "apply-template"),
            new ApplyPrinterModelTemplateReviewDto(
                ["toolhead.0.nozzleDiameter"], [], null, printer.Model!.UpdatedAt,
                PrinterModelTemplateDiff.GetReviewFingerprint(printer)));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _printers.Verify(s => s.FindByIdForTemplateUpdateAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _printers.Verify(s => s.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("template-nozzle")]
    [InlineData("current-nozzle")]
    public async Task ApplyTemplate_ReviewSnapshot_RejectsChangedRelatedValues(string change)
    {
        (Guid printerId, Guid roleId) = await SeedRestrictedPrinterWithRoleAsync();
        await using (AsyncServiceScope scope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.PrinterGroupAccesses.Where(access => access.RoleId == roleId).SingleAsync()).AccessLevel =
                PrinterGroupAccessLevel.Manage;
            await db.SaveChangesAsync();
        }

        Printer printer = SetupCatalogReviewPrinter(printerId);
        using HttpClient client = await CreateClientWithRoleAsync(Guid.NewGuid(), roleId, "catalog-manager");
        client.DefaultRequestHeaders.Add("X-Test-Permissions", "printers:admin");
        PrinterModelTemplateReviewDto review = (await client.GetFromJsonAsync<PrinterModelTemplateReviewDto>(
            BuildUrl(printerId, "template-differences")))!;
        review.CanManage.Should().BeTrue();

        if (change == "template-nozzle")
        {
            printer.Model!.Toolheads.Single().NozzleModel!.Diameter = 0.8;
        }
        else if (change == "current-nozzle")
        {
            printer.Toolheads.Single().NozzleDiameter = 0.6;
        }

        HttpResponseMessage response = await client.PostAsJsonAsync(
            BuildUrl(printerId, "apply-template"),
            new ApplyPrinterModelTemplateReviewDto(
                review.Differences.Select(d => d.Field).ToArray(), [],
                review.RowVersion, review.ModelUpdatedAt, review.ReviewFingerprint));

        response.StatusCode.Should().Be(change == "none" ? HttpStatusCode.OK : HttpStatusCode.Conflict);
        _printers.Verify(s => s.ApplyModelTemplateReviewAsync(
            It.IsAny<Printer>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<string>>(),
            It.IsAny<CancellationToken>()), change == "none" ? Times.Once() : Times.Never());
        _printers.Verify(s => s.SaveChangesAsync(It.IsAny<CancellationToken>()),
            change == "none" ? Times.Once() : Times.Never());
    }

    private Printer SetupCatalogReviewPrinter(Guid printerId)
    {
        var nozzle = new NozzleModelDefinition { Id = Guid.NewGuid(), Name = "Review nozzle", Diameter = 0.4 };
        var model = new PrinterModel
        {
            Id = Guid.NewGuid(),
            Name = "Review model",
            MaxBedTemp = null,
            MaxPrintSpeed = null,
            Toolheads = { new PrinterModelToolhead { Index = 0, Name = "Primary", NozzleModelId = nozzle.Id, NozzleModel = nozzle } }
        };
        var printer = new Printer
        {
            Id = printerId,
            Name = "Review printer",
            ModelId = model.Id,
            Model = model,
            Toolheads = [new Toolhead { Index = 0, Name = "Primary", NozzleModelId = nozzle.Id, NozzleModel = nozzle }]
        };
        _printers.Setup(s => s.FindByIdForTemplateUpdateAsync(printerId, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        _printers.Setup(s => s.FindByIdWithIncludesAsync(printerId, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        return printer;
    }

    [Fact]
    public async Task UnloadFilament_ViewOnlyWithoutQueueStart_CanOperateButCannotSaveSettings()
    {
        (Guid printerId, Guid roleId) = await SeedRestrictedPrinterWithRoleAsync();
        using HttpClient client = await CreateClientWithRoleAsync(Guid.NewGuid(), roleId, "viewer");

        using HttpResponseMessage response = await client.PostAsync(BuildUrl(printerId, "filament-unload"), content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _printers.Verify(s => s.UnloadFilamentAsync(printerId, null, It.IsAny<CancellationToken>()), Times.Once);
        foreach (bool saveToFirmware in new[] { false, true })
        {
            using HttpResponseMessage save = await client.PostAsJsonAsync(
                BuildUrl(printerId, "z-offset"), new { offsetMm = 0.1, saveToFirmware });
            save.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        _printers.Verify(s => s.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("filament-unload")]
    [InlineData("home")]
    public async Task LiveControl_CrossGroupCallerDenied_Returns404(string route)
    {
        Guid printerId = await SeedRestrictedPrinterAsync();
        using HttpClient client = CreateForeignRoleClient(Guid.NewGuid());

        using HttpResponseMessage response = await client.PostAsync(BuildUrl(printerId, route), content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _printers.Verify(s => s.UnloadFilamentAsync(printerId, It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);
        _printers.Verify(s => s.SendHomeAsync(printerId, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SetToolheadSpool_CrossGroupCallerDenied_Returns404()
    {
        Guid printerId = await SeedRestrictedPrinterAsync();
        using HttpClient client = CreateForeignRoleClient(Guid.NewGuid(), PrintFarmerPermissions.Queue.Write);

        HttpResponseMessage response = await client.PutAsJsonAsync(
            BuildUrl(printerId, "toolheads/0/spool"),
            new { spoolId = 1 });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task EnableCamera_CrossGroupCallerDenied_Returns404()
    {
        Guid printerId = await SeedRestrictedPrinterAsync();
        using HttpClient client = CreateForeignRoleClient(Guid.NewGuid(), PrintFarmerPermissions.Queue.Write);

        HttpResponseMessage response = await client.PostAsync(BuildUrl(printerId, "camera/enable"), content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DisableCamera_CrossGroupCallerDenied_Returns404()
    {
        Guid printerId = await SeedRestrictedPrinterAsync();
        using HttpClient client = CreateForeignRoleClient(Guid.NewGuid(), PrintFarmerPermissions.Queue.Write);

        HttpResponseMessage response = await client.PostAsync(BuildUrl(printerId, "camera/disable"), content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [MemberData(nameof(RestrictedReadEndpoints))]
    public async Task ReadEndpoint_CrossGroupCallerDenied_Returns404(string suffix)
    {
        Guid printerId = await SeedRestrictedPrinterAsync();
        using HttpClient client = CreateForeignRoleClient(Guid.NewGuid());

        HttpResponseMessage response = await client.GetAsync(BuildUrl(printerId, suffix));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// Endpoints that proxy an outbound HTTP call to the printer's camera (via
    /// <c>ProxyCameraAsync</c>) against a non-routable stub URL. The proxy's upstream
    /// failure surfaces as some non-2xx status, so these can only be asserted "not the
    /// authorization-shaped 404" rather than a specific success code.
    /// </summary>
    private static readonly HashSet<string> ProxyEndpoints = new(StringComparer.Ordinal)
    {
        "camera/stream",
        "camera/snapshot",
    };

    [Theory]
    [MemberData(nameof(RestrictedReadEndpoints))]
    public async Task ReadEndpoint_MatchingRoleCaller_IsNotDeniedByGroupCheck(string suffix)
    {
        (Guid printerId, Guid allowedRoleId) = await SeedRestrictedPrinterWithRoleAsync();
        using HttpClient client = await CreateClientWithRoleAsync(Guid.NewGuid(), allowedRoleId, "matching-role");

        HttpResponseMessage response = await client.GetAsync(BuildUrl(printerId, suffix));

        if (ProxyEndpoints.Contains(suffix))
        {
            // A caller holding a role granted access on the printer's group must never be
            // turned away by the PrinterGroup gate. The upstream camera call against a
            // non-routable stub URL fails independently of authorization (e.g. 502/503); only
            // the authorization-shaped 404 is disallowed here.
            response.StatusCode.Should().NotBe(HttpStatusCode.NotFound);
        }
        else
        {
            // Every other route here is backed by a deterministic mock/real service that
            // succeeds for an existing, accessible printer, so a matching-role caller must
            // observe an actual 2xx success — not just "any non-404" — to prove the group
            // gate let the request through to the real handler logic.
            ((int)response.StatusCode).Should().BeInRange(200, 299);
        }
    }

    [Theory]
    [MemberData(nameof(RestrictedReadEndpoints))]
    public async Task ReadEndpoint_FarmAdmin_BypassesGroupCheck(string suffix)
    {
        Guid printerId = await SeedRestrictedPrinterAsync();
        using HttpClient client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", Guid.NewGuid().ToString());
        client.DefaultRequestHeaders.Add("X-Test-Roles", "farm_admin");

        HttpResponseMessage response = await client.GetAsync(BuildUrl(printerId, suffix));

        if (ProxyEndpoints.Contains(suffix))
        {
            response.StatusCode.Should().NotBe(HttpStatusCode.NotFound);
        }
        else
        {
            ((int)response.StatusCode).Should().BeInRange(200, 299);
        }
    }

    [Theory]
    [InlineData("printers/{0}/cancel", BackendControlOperation.Cancel, PrintJobStatus.Cancelled)]
    [InlineData("job-queue/{1}/cancel", BackendControlOperation.Cancel, PrintJobStatus.Cancelled)]
    [InlineData("job-queue/{1}/abort-print", BackendControlOperation.Abort, PrintJobStatus.Queued)]
    [InlineData("job-queue-analytics/jobs/{1}/pause", BackendControlOperation.Pause, PrintJobStatus.Paused)]
    [InlineData("job-queue-analytics/jobs/{1}/resume", BackendControlOperation.Resume, PrintJobStatus.Printing)]
    [InlineData("job-queue-analytics/bulk/cancel", BackendControlOperation.Cancel, PrintJobStatus.Cancelled)]
    public async Task ActivePrint_RequiresVisibilityButNotSubmitOrQueueGrants(
        string route, BackendControlOperation operation, PrintJobStatus expected)
    {
        (Guid printerId, Guid roleId) = await SeedRestrictedPrinterWithRoleAsync();
        Guid jobId = Guid.NewGuid();
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Printers.SingleAsync(p => p.Id == printerId)).IsEnabled = false;
        await db.SaveChangesAsync();
        db.PrintJobs.Add(new PrintJob
        {
            Id = jobId,
            Name = "Calibration cube",
            AssignedPrinterId = printerId,
            IsExternalPrint = true,
            ActualStartTime = DateTime.UtcNow,
            ExternalJobId = "observed-cube",
            Status = operation == BackendControlOperation.Resume ? PrintJobStatus.Paused : PrintJobStatus.Printing,
        });
        await db.SaveChangesAsync();
        string path = "/api/" + string.Format(System.Globalization.CultureInfo.InvariantCulture, route, printerId, jobId);
        var request = new { jobIds = new[] { jobId } };
        Guid hiddenActor = Guid.NewGuid();
        using HttpClient hidden = CreateForeignRoleClient(hiddenActor, PrintFarmerPermissions.Queue.Cancel);
        using HttpResponseMessage denial = await hidden.PostAsJsonAsync(path, request);
        denial.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await denial.Content.ReadAsStringAsync()).Should().NotContain("Restricted read printer");
        QueueOperationAudit audit = await db.QueueOperationAudits.AsNoTracking().SingleAsync(a =>
            a.PrinterId == printerId && a.ActorSubject == hiddenActor.ToString() &&
            a.Operation == QueueAuditOperations.PhysicalControl && a.Outcome == QueueAuditOutcomes.Denied);
        audit.ReasonCode.Should().Be("printer_not_found");
        _printers.Verify(p => p.ExecuteControlAsync(It.IsAny<Guid>(), It.IsAny<BackendControlOperation>(),
            It.IsAny<CancellationToken>()), Times.Never);

        _printers.Setup(p => p.ExecuteControlAsync(printerId, operation, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        using HttpClient visible = await CreateClientWithRoleAsync(Guid.NewGuid(), roleId, "viewer");
        using HttpResponseMessage response = await visible.PostAsJsonAsync(path, request);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadAsStringAsync()).Should().NotContain("start_in_progress");
        _printers.Verify(p => p.ExecuteControlAsync(printerId, operation, It.IsAny<CancellationToken>()), Times.Once);
        (await db.PrintJobs.AsNoTracking().SingleAsync(job => job.Id == jobId)).Status.Should().Be(expected);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ReassignedJob_ReportsOnlyThePrinterTargetedByAbort(HttpStatusCode status)
    {
        (Guid originalId, _) = await SeedRestrictedPrinterWithRoleAsync();
        (Guid currentId, Guid roleId) = await SeedRestrictedPrinterWithRoleAsync();
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Printers.SingleAsync(p => p.Id == currentId)).Name = "Workshop";
        var job = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = "Reassigned cube",
            AssignedPrinterId = originalId,
            Status = PrintJobStatus.Assigned,
        };
        db.PrintJobs.Add(job);
        await db.SaveChangesAsync();
        job.AssignedPrinterId = currentId;
        job.Status = PrintJobStatus.Printing;
        await db.SaveChangesAsync();
        BackendControlOutcome outcome = status switch
        {
            HttpStatusCode.OK => BackendControlOutcome.Accepted(),
            HttpStatusCode.BadGateway => BackendControlOutcome.Rejected("unsupported", "Rejected"),
            _ => BackendControlOutcome.Unknown("Timeout"),
        };
        _printers.Setup(p => p.ExecuteControlAsync(currentId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .ReturnsAsync(outcome);
        using HttpClient client = await CreateClientWithRoleAsync(Guid.NewGuid(), roleId, "viewer");
        using HttpResponseMessage response = await client.PostAsync($"/api/job-queue/{job.Id}/abort-print", null);

        response.StatusCode.Should().Be(status);
        JsonElement result = await response.Content.ReadFromJsonAsync<JsonElement>();
        result.GetProperty("printerName").GetString().Should().Be("Workshop");
        result.GetProperty("success").GetBoolean().Should().Be(status == HttpStatusCode.OK);
        _printers.Verify(p => p.ExecuteControlAsync(currentId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        _printers.Verify(p => p.ExecuteControlAsync(originalId, It.IsAny<BackendControlOperation>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("printers/{0}/cancel", BackendControlOperation.Cancel, true)]
    [InlineData("job-queue/{1}/abort-print", BackendControlOperation.Abort, true)]
    [InlineData("job-queue-analytics/bulk/cancel", BackendControlOperation.Cancel, true)]
    [InlineData("printers/{0}/cancel", BackendControlOperation.Cancel, false)]
    public async Task StartInFlight_OnlyAcceptedControlsCarryAdvisory(
        string route, BackendControlOperation operation, bool accepted)
    {
        (Guid printerId, Guid roleId) = await SeedRestrictedPrinterWithRoleAsync();
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Guid jobId = Guid.NewGuid();
        Guid attemptId = Guid.NewGuid();
        db.PrintJobs.Add(new PrintJob
        {
            Id = jobId,
            Name = "Starting cube",
            AssignedPrinterId = printerId,
            Status = PrintJobStatus.Starting,
        });
        db.QueueDispatchAttempts.Add(new QueueDispatchAttempt
        {
            Id = attemptId,
            PrintJobId = jobId,
            PrinterId = printerId,
            AttemptNumber = 1,
            BackendCallPhase = DispatchBackendCallPhase.BackendCall,
        });
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync(s => s.PrinterId == printerId);
        state.ActiveJobId = jobId;
        state.ActiveDispatchAttemptId = attemptId;
        state.PhysicalControlCommandId = attemptId;
        state.PhysicalControlAttemptId = attemptId;
        state.PhysicalControlOperation = "start";
        await db.SaveChangesAsync();
        _printers.Setup(p => p.ExecuteControlAsync(printerId, operation, It.IsAny<CancellationToken>()))
            .ReturnsAsync(accepted ? BackendControlOutcome.Accepted() : BackendControlOutcome.Rejected("unsupported", "Rejected"));
        using HttpClient client = await CreateClientWithRoleAsync(Guid.NewGuid(), roleId, "viewer");
        string path = "/api/" + string.Format(System.Globalization.CultureInfo.InvariantCulture, route, printerId, jobId);
        using HttpResponseMessage response = await client.PostAsJsonAsync(path, new { jobIds = new[] { jobId } });
        response.StatusCode.Should().Be(accepted ? HttpStatusCode.OK : HttpStatusCode.BadGateway);
        JsonElement result = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (route.Contains("bulk", StringComparison.Ordinal))
        {
            result.GetProperty("successfulCount").GetInt32().Should().Be(1);
            result.GetProperty("failedCount").GetInt32().Should().Be(0);
            result = result.GetProperty("warnings").EnumerateArray().Single();
            result.GetProperty("itemId").GetGuid().Should().Be(jobId);
        }
        else
        {
            result.GetProperty("success").GetBoolean().Should().Be(accepted);
            if (accepted)
            {
                result.GetProperty("printerName").GetString().Should().Be("Restricted read printer");
            }
            else
            {
                result.TryGetProperty("printerName", out _).Should().BeFalse();
            }
        }

        if (accepted)
        {
            result.GetProperty("warningCode").GetString().Should().Be("start_in_progress");
            result.GetProperty("message").GetString().Should().Be(
                $"Restricted read printer accepted {operation}, but a print may still start. Check the printer.");
        }
        else
        {
            result.TryGetProperty("warningCode", out _).Should().BeFalse();
            result.GetProperty("message").GetString().Should().Contain("rejected");
        }

        (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == jobId)).Status.Should().Be(PrintJobStatus.Starting);
        _printers.Verify(p => p.ExecuteControlAsync(printerId, operation, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task DesktopExchange_RequiresOwnerSubmitOrDatabaseAdminWithoutRoleClaims(
        bool bulk, bool submit, bool admin)
    {
        (Guid printerId, Guid roleId) = await SeedRestrictedPrinterWithRoleAsync();
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (submit)
        {
            (await db.PrinterGroupAccesses.SingleAsync(rule => rule.RoleId == roleId)).AccessLevel = PrinterGroupAccessLevel.Submit;
        }

        if (admin)
        {
            Role? existing = await db.Roles.SingleOrDefaultAsync(role => role.Name == PrintFarmerPermissions.FarmAdminRole);
            if (existing is null)
            {
                (await db.Roles.SingleAsync(role => role.Id == roleId)).Name = PrintFarmerPermissions.FarmAdminRole;
            }
            else
            {
                roleId = existing.Id;
            }
        }

        var job = new PrintJob
        {
            Id = Guid.NewGuid(),
            AssignedPrinterId = printerId,
            Name = "Desktop print",
            Status = PrintJobStatus.Printing,
            IsExternalPrint = true,
            ActualStartTime = DateTime.UtcNow,
        };
        db.PrintJobs.Add(job);
        await db.SaveChangesAsync();
        Guid ownerId = Guid.NewGuid();
        await EnsureUserRoleAsync(ownerId, roleId);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", ownerId.ToString()),
                new Claim(DesktopScopeClaims.TokenUse, DesktopScopeClaims.DesktopExchangeTokenUse),
                new Claim(PrintFarmerPermissions.ClaimType, PrintFarmerPermissions.Queue.Cancel),
            ],
            "Bearer"));
        _printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Cancel, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());

        int? status;
        if (bulk)
        {
            var controller = ActivatorUtilities.CreateInstance<JobQueueAnalyticsController>(scope.ServiceProvider);
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } };
            IActionResult result = await controller.BulkCancelJobsAsync(new() { JobIds = [job.Id.ToString()] });
            status = result.Should().BeAssignableTo<ObjectResult>().Subject.StatusCode;
        }
        else
        {
            var controls = scope.ServiceProvider.GetRequiredService<OperatorPrintControlService>();
            status = (await controls.ExecuteAsync(principal, printerId, BackendControlOperation.Cancel, default)).StatusCode;
        }

        bool allowed = submit || admin;
        status.Should().Be(allowed ? 200 : 404);
        _printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Cancel, It.IsAny<CancellationToken>()),
            allowed ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task WaitingCancellation_JobAlreadyStarted_DoesNotSendHardwareCommand()
    {
        (Guid printerId, Guid roleId) = await SeedRestrictedPrinterWithRoleAsync();
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.PrinterGroupAccesses.SingleAsync(rule => rule.RoleId == roleId)).AccessLevel = PrinterGroupAccessLevel.Submit;
        var job = new PrintJob { Id = Guid.NewGuid(), AssignedPrinterId = printerId, Name = "Already started", Status = PrintJobStatus.Printing };
        db.PrintJobs.Add(job);
        await db.SaveChangesAsync();
        using HttpClient client = await CreateClientWithRoleAsync(Guid.NewGuid(), roleId, "submitter");
        client.DefaultRequestHeaders.Add("X-Test-Permissions", PrintFarmerPermissions.Queue.Cancel);
        client.DefaultRequestHeaders.Add("X-Queue-Only", "true");
        client.DefaultRequestHeaders.Add("If-Match", $"\"{Convert.ToBase64String(job.RowVersion!)}\"");
        using HttpResponseMessage response = await client.PostAsJsonAsync($"/api/job-queue/{job.Id}/cancel", new { });
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        _printers.Verify(p => p.ExecuteControlAsync(It.IsAny<Guid>(), It.IsAny<BackendControlOperation>(),
            It.IsAny<CancellationToken>()), Times.Never);
        (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Printing);
    }

    [Fact]
    public async Task WaitingJob_CannotBypassQueuePermissionOrSubmitWithActivePrinter()
    {
        (Guid printerId, Guid roleId) = await SeedRestrictedPrinterWithRoleAsync();
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var waiting = new PrintJob { Id = Guid.NewGuid(), AssignedPrinterId = printerId, Name = "Waiting", Status = PrintJobStatus.Assigned };
        var printing = new PrintJob { Id = Guid.NewGuid(), AssignedPrinterId = printerId, Name = "Live", Status = PrintJobStatus.Printing };
        db.PrintJobs.AddRange(waiting, printing);
        await db.SaveChangesAsync();
        using HttpClient viewer = await CreateClientWithRoleAsync(Guid.NewGuid(), roleId, "viewer");
        string path = $"/api/job-queue/{waiting.Id}/cancel";
        using HttpResponseMessage denial = await viewer.PostAsJsonAsync(path, new { });
        denial.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using HttpResponseMessage mixed = await viewer.PostAsJsonAsync(
            "/api/job-queue-analytics/bulk/cancel", new { jobIds = new[] { printing.Id, waiting.Id } });
        mixed.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await db.QueueOperationAudits.CountAsync(a => a.PrintJobId == waiting.Id &&
            a.Operation == QueueAuditOperations.PhysicalControl && a.Outcome == QueueAuditOutcomes.Denied &&
            a.ReasonCode == "permission_denied")).Should().Be(2);
        viewer.DefaultRequestHeaders.Add("X-Test-Permissions", PrintFarmerPermissions.Queue.Cancel);
        viewer.DefaultRequestHeaders.Add("If-Match", $"\"{Convert.ToBase64String(waiting.RowVersion!)}\"");
        using HttpResponseMessage noSubmit = await viewer.DeleteAsync($"/api/job-queue-analytics/jobs/{waiting.Id}");
        noSubmit.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == waiting.Id)).Status.Should().Be(PrintJobStatus.Assigned);
        _printers.Verify(p => p.ExecuteControlAsync(It.IsAny<Guid>(), It.IsAny<BackendControlOperation>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    private static string BuildUrl(Guid printerId, string suffix) =>
        string.IsNullOrEmpty(suffix)
            ? $"/api/printers/{printerId}"
            : $"/api/printers/{printerId}/{suffix}";

    private HttpClient CreateForeignRoleClient(Guid actorId, params string[] permissions)
    {
        HttpClient client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", actorId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Roles", "unrelated-role");
        if (permissions.Length > 0)
        {
            client.DefaultRequestHeaders.Add("X-Test-Permissions", string.Join(',', permissions));
        }

        // Deliberately do not grant this actor any UserRole row: the actor has no role
        // that could ever satisfy a PrinterGroupAccess rule, so the group check must deny.
        return client;
    }

    private async Task<HttpClient> CreateClientWithRoleAsync(Guid actorId, Guid roleId, string roleName)
    {
        HttpClient client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", actorId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Roles", roleName);
        await EnsureUserRoleAsync(actorId, roleId);
        return client;
    }

    private async Task EnsureUserRoleAsync(Guid userId, Guid roleId)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await db.UserRoles.AnyAsync(ur => ur.UserId == userId && ur.RoleId == roleId))
        {
            return;
        }

        if (!await db.Users.AnyAsync(u => u.Id == userId))
        {
            db.Users.Add(new User
            {
                Id = userId,
                Username = $"read-authz-{userId:N}",
                Email = $"read-authz-{userId:N}@example.com",
                PasswordHash = "unused",
                FirstName = "Read",
                LastName = "Authz",
                IsActive = true,
                EmailConfirmed = true,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
        }

        db.UserRoles.Add(new UserRole
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            RoleId = roleId,
            IsActive = true,
            AssignedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> SeedRestrictedPrinterAsync()
    {
        (Guid printerId, _) = await SeedRestrictedPrinterWithRoleAsync();
        return printerId;
    }

    private async Task<(Guid PrinterId, Guid AllowedRoleId)> SeedRestrictedPrinterWithRoleAsync()
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        DateTime now = DateTime.UtcNow;
        var manufacturer = new Manufacturer
        {
            Id = Guid.NewGuid(),
            Name = $"Read ACL maker {Guid.NewGuid():N}",
        };
        var model = new PrinterModel
        {
            Id = Guid.NewGuid(),
            ManufacturerId = manufacturer.Id,
            Name = $"Read ACL model {Guid.NewGuid():N}",
        };
        var group = new PrinterGroup
        {
            Id = Guid.NewGuid(),
            Name = $"Read ACL group {Guid.NewGuid():N}",
        };
        var allowedRole = new Role
        {
            Id = Guid.NewGuid(),
            Name = $"read-allowed-{Guid.NewGuid():N}",
            DisplayName = "Allowed read role",
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "Restricted read printer",
            ServerUrl = $"http://restricted-read-printer-{Guid.NewGuid():N}",
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            PrinterGroupId = group.Id,
            IsEnabled = true,
            IsAvailable = true,
        };
        db.AddRange(
            manufacturer,
            model,
            group,
            allowedRole,
            printer,
            new PrinterGroupAccess
            {
                Id = Guid.NewGuid(),
                PrinterGroupId = group.Id,
                RoleId = allowedRole.Id,
                AccessLevel = PrinterGroupAccessLevel.View,
            },
            new PrinterDispatchState { PrinterId = printer.Id });
        await db.SaveChangesAsync();
        return (printer.Id, allowedRole.Id);
    }

    private sealed class PrinterReadFactory(
        Mock<IPrintersService> printers,
        Mock<IPrinterVersionCache> versionCache,
        Mock<Farm.Infrastructure.Services.Printers.IPrinterToolheadSwapValidator> swapValidator)
        : CustomWebApplicationFactory(
            new Dictionary<string, string?>
            {
                ["Testing:UseTestAuthentication"] = "true",
                ["Security:DevModeBypassAuth"] = "false",
            })
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IPrintersService>();
                services.AddSingleton(printers.Object);
                services.RemoveAll<IPrinterVersionCache>();
                services.AddSingleton(versionCache.Object);
                services.RemoveAll<Farm.Infrastructure.Services.Printers.IPrinterToolheadSwapValidator>();
                services.AddSingleton(swapValidator.Object);
            });
        }
    }
}
