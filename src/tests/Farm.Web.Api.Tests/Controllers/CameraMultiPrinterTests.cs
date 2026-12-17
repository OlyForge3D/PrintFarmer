using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Queue;
using Farm.Modules.Devices.Controllers;
using Farm.Web.Api.Tests.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Farm.Web.Api.Tests.Controllers;

/// <summary>
/// Multi-printer camera API contract (#3329): DTO link/location fields, the location rule, link/unlink
/// with the one-primary-per-printer invariant, printer-scoped removal and the list filters.
/// </summary>
public class CameraMultiPrinterTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly CustomWebApplicationFactory _factory;
    private HttpClient? _client;

    public CameraMultiPrinterTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    private HttpClient Client => _client ?? throw new InvalidOperationException("Client not initialized.");

    public async Task InitializeAsync()
    {
        await _factory.ResetDataAsync();
        _client = await _factory.CreateAdminClientAsync();
    }

    public Task DisposeAsync()
    {
        _client?.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Create_WithSinglePrinter_DerivesLocationAndIgnoresSuppliedLocation()
    {
        Location printerLocation = await CreateLocationAsync("Bay A");
        Location otherLocation = await CreateLocationAsync("Bay B");
        Printer printer = await CreatePrinterAsync("Alpha", printerLocation.Id);

        CameraDto camera = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "derived",
            StreamUrl = "http://example.com/stream",
            PrinterIds = [printer.Id],
            LocationId = otherLocation.Id,
        });

        camera.PrinterIds.Should().Equal(printer.Id);
        camera.PrinterId.Should().Be(printer.Id);
        camera.PrinterName.Should().Be("Alpha");
        camera.Printers.Should().ContainSingle().Which.IsPrimary.Should().BeTrue();
        camera.IsLocationDerived.Should().BeTrue();
        camera.LocationId.Should().BeNull();
        camera.EffectiveLocationId.Should().Be(printerLocation.Id);
        camera.EffectiveLocationName.Should().Be("Bay A");
    }

    [Fact]
    public async Task Create_WithTwoPrinters_OrdersPrimaryFirstAndAllowsExplicitLocation()
    {
        Location location = await CreateLocationAsync("Shared bay");
        Printer first = await CreatePrinterAsync("First");
        Printer second = await CreatePrinterAsync("Second");

        CameraDto camera = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "shared",
            StreamUrl = "http://example.com/stream",
            PrinterIds = [first.Id, second.Id],
            LocationId = location.Id,
        });

        camera.PrinterIds.Should().Equal(first.Id, second.Id);
        camera.IsLocationDerived.Should().BeFalse();
        camera.LocationId.Should().Be(location.Id);
        camera.EffectiveLocationId.Should().Be(location.Id);
        camera.EffectiveLocationName.Should().Be("Shared bay");
    }

    [Fact]
    public async Task UpdateEndpoint_ReorderedPrinterIds_PersistsRepresentativePrinterAndLinkOrder()
    {
        Printer first = await CreatePrinterAsync("First");
        Printer second = await CreatePrinterAsync("Second");
        Printer third = await CreatePrinterAsync("Third");
        CameraDto camera = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "reordered",
            StreamUrl = "http://example.com/stream",
            PrinterIds = [first.Id, second.Id, third.Id],
        });

        HttpResponseMessage update = await Client.PutAsJsonAsync(
            $"/api/cameras/{camera.Id}",
            new UpdateCameraDto { PrinterIds = [second.Id, third.Id, first.Id] },
            JsonOptions);
        update.StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage reload = await Client.GetAsync($"/api/cameras/{camera.Id}");
        reload.StatusCode.Should().Be(HttpStatusCode.OK);
        CameraDto reloaded = (await reload.Content.ReadFromJsonAsync<CameraDto>(JsonOptions))!;
        reloaded.PrinterId.Should().Be(second.Id);
        reloaded.PrinterName.Should().Be("Second");
        reloaded.PrinterIds.Should().Equal(second.Id, third.Id, first.Id);
        reloaded.Printers.Select(p => p.Id).Should().Equal(second.Id, third.Id, first.Id);
    }

    [Fact]
    public async Task UpdateEndpoint_OpenApi_DescribesValidationResponseAndOriginalLinks()
    {
        using JsonDocument document = JsonDocument.Parse(await Client.GetStringAsync("/openapi/v1.json"));
        JsonElement put = OpenApiSchemaTestSupport.GetOperation(document, "/api/cameras/{id}", "put");
        put.GetProperty("responses").EnumerateObject().Select(p => p.Name).Should().Contain("400");
        JsonElement schema = put.GetProperty("requestBody").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");
        JsonElement request = OpenApiSchemaTestSupport.ResolveRef(document, schema);
        OpenApiSchemaTestSupport.GetProperty(request, "originalPrinterIds")
            .GetProperty("items").GetProperty("format").GetString().Should().Be("uuid");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task UpdateEndpoint_LinksChangedBeforePut_MergesOnlyEditorChanges(bool removeB, bool editorRemovesB)
    {
        Printer a = await CreatePrinterAsync("A");
        Printer b = await CreatePrinterAsync("B");
        Printer c = await CreatePrinterAsync("C");
        Printer d = await CreatePrinterAsync("D");
        CameraDto opened = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "Shared",
            StreamUrl = "http://example.com/stream",
            PrinterIds = [a.Id, b.Id],
        });
        string url = $"/api/cameras/{opened.Id}";
        if (removeB)
        {
            (await Client.DeleteAsync($"{url}/printers/{b.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        }
        (await Client.PostAsync($"{url}/printers/{c.Id}", content: null)).StatusCode.Should().Be(HttpStatusCode.OK);

        Guid[] submitted = editorRemovesB ? [a.Id] : [a.Id, b.Id, d.Id];
        using HttpResponseMessage update = await Client.PutAsJsonAsync(url,
            new { originalPrinterIds = opened.PrinterIds, printerIds = submitted });

        update.StatusCode.Should().Be(HttpStatusCode.OK);
        Guid[] expected = editorRemovesB ? [a.Id, c.Id] : removeB ? [a.Id, c.Id, d.Id] : [a.Id, b.Id, c.Id, d.Id];
        (await update.Content.ReadFromJsonAsync<CameraDto>(JsonOptions))!.PrinterIds.Should().Equal(expected);
        (await Client.GetFromJsonAsync<CameraDto>(url, JsonOptions))!.PrinterIds.Should().Equal(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateEndpoint_EditorSaveAfterConcurrentEdit_KeepsCurrentLeaderAndOrder(bool selectsRepresentative)
    {
        Printer a = await CreatePrinterAsync("A");
        Printer b = await CreatePrinterAsync("B");
        Printer c = await CreatePrinterAsync("C");
        CameraDto opened = await CreateCameraAsync(new CreateCameraDto
        {
            Name = selectsRepresentative ? "Representative" : "Standalone",
            StreamUrl = "http://example.com/stream",
            PrinterIds = selectsRepresentative ? [a.Id, b.Id, c.Id] : null,
        });
        string url = $"/api/cameras/{opened.Id}";
        object editor;
        Guid[] expected;
        if (selectsRepresentative)
        {
            (await Client.PutAsJsonAsync(url, new { originalPrinterIds = opened.PrinterIds, printerIds = new[] { c.Id, a.Id, b.Id } }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            editor = new { originalPrinterIds = opened.PrinterIds, printerIds = new[] { b.Id, a.Id, c.Id }, representativePrinterId = b.Id };
            expected = [b.Id, c.Id, a.Id];
        }
        else
        {
            (await Client.PostAsync($"{url}/printers/{a.Id}", content: null)).StatusCode.Should().Be(HttpStatusCode.OK);
            editor = new { originalPrinterIds = opened.PrinterIds, printerIds = new[] { b.Id } };
            expected = [a.Id, b.Id];
        }

        using HttpResponseMessage update = await Client.PutAsJsonAsync(url, editor);

        update.StatusCode.Should().Be(HttpStatusCode.OK);
        (await update.Content.ReadFromJsonAsync<CameraDto>(JsonOptions))!.PrinterIds.Should().Equal(expected);
        CameraDto reloaded = (await Client.GetFromJsonAsync<CameraDto>(url, JsonOptions))!;
        reloaded.PrinterId.Should().Be(expected[0]);
        reloaded.PrinterIds.Should().Equal(expected);
    }

    [Theory]
    [InlineData("cleared", false, "AB")]
    [InlineData("cleared", true, "AB")]
    [InlineData("explicit", false, "BA")]
    [InlineData("explicit", true, "BA")]
    [InlineData("implicitLead", false, "BA")]
    [InlineData("implicitLead", true, "AB")]
    public async Task UpdateEndpoint_EditorPrimaryChoice_ReopensWithSavedLeader(string choice, bool concurrent, string expected)
    {
        // The editor opened [A] and the user checked B. "cleared" is the payload after unchecking a chosen primary,
        // "explicit" chooses B, and "implicitLead" lists B first without choosing it.
        Printer a = await CreatePrinterAsync("A");
        Printer b = await CreatePrinterAsync("B");
        CameraDto opened = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "Bench",
            StreamUrl = "http://example.com/stream",
            PrinterIds = [a.Id],
        });
        string url = $"/api/cameras/{opened.Id}";
        if (concurrent)
        {
            (await Client.PostAsync($"{url}/printers/{b.Id}", content: null)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        object editor = choice switch
        {
            "cleared" => new { originalPrinterIds = opened.PrinterIds, printerIds = new[] { a.Id, b.Id } },
            "explicit" => new { originalPrinterIds = opened.PrinterIds, printerIds = new[] { b.Id, a.Id }, representativePrinterId = b.Id },
            _ => new { originalPrinterIds = opened.PrinterIds, printerIds = new[] { b.Id, a.Id } },
        };
        using HttpResponseMessage update = await Client.PutAsJsonAsync(url, editor);

        update.StatusCode.Should().Be(HttpStatusCode.OK);
        Guid[] order = [.. expected.Select(name => name == 'A' ? a.Id : b.Id)];
        // The editor reopens from the camera list or the display list after saving.
        CameraDto[] reads =
        [
            (await Client.GetFromJsonAsync<CameraDto>(url, JsonOptions))!,
            (await Client.GetFromJsonAsync<List<CameraDto>>("/api/cameras", JsonOptions))!.Single(c => c.Id == opened.Id),
            (await Client.GetFromJsonAsync<List<CameraDto>>("/api/cameras/display", JsonOptions))!.Single(c => c.Id == opened.Id),
        ];
        foreach (CameraDto read in reads)
        {
            read.PrinterIds.Should().Equal(order);
            read.PrinterId.Should().Be(order[0]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateEndpoint_AdditionsAfterConcurrentLink_FollowItForRestrictedReader(bool listedBeforeKeptLink)
    {
        Printer x = await CreatePrinterAsync("X");
        Printer y = await CreatePrinterAsync("Y");
        Printer a = await CreatePrinterAsync("A");
        Printer b = await CreatePrinterAsync("B");
        Printer d = await CreatePrinterAsync("D");
        CameraDto opened = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "Shared",
            StreamUrl = "http://example.com/stream",
            PrinterIds = [x.Id, y.Id],
        });
        string url = $"/api/cameras/{opened.Id}";
        (await Client.PostAsync($"{url}/printers/{a.Id}", content: null)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Someone else appended A while the caller edited. B and D are listed after A, so they follow it,
        // in the order listed, even where the caller also listed them before Y.
        Guid[] submitted = listedBeforeKeptLink ? [a.Id, b.Id, x.Id, d.Id, y.Id] : [x.Id, a.Id, b.Id, y.Id];
        using HttpResponseMessage update = await Client.PutAsJsonAsync(url,
            new { originalPrinterIds = opened.PrinterIds, printerIds = submitted });

        update.StatusCode.Should().Be(HttpStatusCode.OK);
        Guid[] visibleOrder = listedBeforeKeptLink ? [a.Id, b.Id, d.Id] : [a.Id, b.Id];
        Guid[] expected = [x.Id, y.Id, .. visibleOrder];
        (await Client.GetFromJsonAsync<CameraDto>(url, JsonOptions))!.PrinterIds.Should().Equal(expected);

        // A reader who can't see X or Y gets A as the representative, not an addition listed after it.
        CameraDto visible = await ReadThroughControllerAsync(opened.Id, id => id != x.Id && id != y.Id);
        visible.PrinterId.Should().Be(a.Id);
        visible.PrinterName.Should().Be("A");
        visible.PrinterIds.Should().Equal(visibleOrder);
        visible.Printers.Select(p => p.Id).Should().Equal(visibleOrder);
    }

    [Fact]
    public async Task UpdateEndpoint_AdditionsAfterConcurrentLink_StayBehindUnseenInsertion()
    {
        Printer x = await CreatePrinterAsync("X");
        Printer a = await CreatePrinterAsync("A");
        Printer c = await CreatePrinterAsync("C");
        Printer b = await CreatePrinterAsync("B");
        Printer d = await CreatePrinterAsync("D");
        CameraDto opened = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "Shared",
            StreamUrl = "http://example.com/stream",
            PrinterIds = [x.Id],
        });
        string url = $"/api/cameras/{opened.Id}";
        (await Client.PostAsync($"{url}/printers/{a.Id}", content: null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Client.PostAsync($"{url}/printers/{c.Id}", content: null)).StatusCode.Should().Be(HttpStatusCode.OK);

        // Someone else linked A, then C. The editor sends X, then the A, B and D the caller checked; C stays after A.
        using HttpResponseMessage update = await Client.PutAsJsonAsync(url,
            new { originalPrinterIds = opened.PrinterIds, printerIds = new[] { x.Id, a.Id, b.Id, d.Id } });

        update.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Client.GetFromJsonAsync<CameraDto>(url, JsonOptions))!.PrinterIds.Should().Equal(x.Id, a.Id, c.Id, b.Id, d.Id);
        CameraDto visible = await ReadThroughControllerAsync(opened.Id, id => id == b.Id || id == c.Id);
        visible.PrinterId.Should().Be(c.Id);
        visible.PrinterName.Should().Be("C");
        visible.PrinterIds.Should().Equal(c.Id, b.Id);
        visible.Printers.Select(p => p.Id).Should().Equal(c.Id, b.Id);
    }

    private async Task<CameraDto> ReadThroughControllerAsync(Guid cameraId, Func<Guid, bool> canView)
    {
        var access = new Mock<IQueueResourceAuthorizationService>();
        access.Setup(s => s.FilterAccessiblePrinterIdsAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<IReadOnlyCollection<Guid>>(),
                PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClaimsPrincipal _, IReadOnlyCollection<Guid> ids, PrinterGroupAccessLevel _, CancellationToken _) =>
                ids.Where(canView).ToHashSet());
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        CamerasController controller = ActivatorUtilities.CreateInstance<CamerasController>(scope.ServiceProvider, access.Object);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        ActionResult<CameraDto> read = await controller.GetCameraAsync(cameraId, CancellationToken.None);
        return read.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<CameraDto>().Subject;
    }

    [Fact]
    public async Task Create_Unlinked_AllowsExplicitLocation()
    {
        Location location = await CreateLocationAsync("Room");

        CameraDto camera = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "room-cam",
            StreamUrl = "http://example.com/stream",
            LocationId = location.Id,
        });

        camera.PrinterIds.Should().BeEmpty();
        camera.IsStandalone.Should().BeTrue();
        camera.IsLocationDerived.Should().BeFalse();
        camera.LocationId.Should().Be(location.Id);
        camera.EffectiveLocationName.Should().Be("Room");
    }

    [Theory]
    [InlineData("update", "restricted")]
    [InlineData("toggle", "restricted")]
    [InlineData("delete", "restricted")]
    [InlineData("link", "restricted")]
    [InlineData("update", "shared")]
    [InlineData("update", "standalone")]
    public async Task CameraWrite_VisiblePrinterUnlinkedAfterAccessCheck_UsesCurrentVisibility(string operation, string remaining)
    {
        Printer visible = await CreatePrinterAsync("Visible");
        Printer hidden = await CreatePrinterAsync("Restricted");
        Printer otherVisible = await CreatePrinterAsync("Other visible");
        List<Guid> kept = remaining switch
        {
            "restricted" => [hidden.Id],
            "shared" => [hidden.Id, otherVisible.Id],
            "standalone" => [],
            _ => throw new ArgumentOutOfRangeException(nameof(remaining))
        };
        CameraDto camera = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "Shared",
            StreamUrl = "http://example.com/stream",
            PrinterIds = [visible.Id, .. kept]
        });
        var access = new Mock<IQueueResourceAuthorizationService>();
        access.Setup(a => a.CanAccessPrinterAsync(It.IsAny<ClaimsPrincipal>(), visible.Id, PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        bool unlinked = false;
        access.Setup(a => a.FilterAccessiblePrinterIdsAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<IReadOnlyCollection<Guid>>(),
                PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .Returns<ClaimsPrincipal, IReadOnlyCollection<Guid>, PrinterGroupAccessLevel, CancellationToken>(async (_, ids, _, ct) =>
            {
                if (!unlinked)
                {
                    // Commit through a second context after the controller read, before the gated write.
                    await using AsyncServiceScope other = _factory.Services.CreateAsyncScope();
                    ICameraService writer = other.ServiceProvider.GetRequiredService<ICameraService>();
                    unlinked = await writer.UnlinkFromPrinterAsync(camera.Id, visible.Id, ct) == CameraPrinterRemovalResult.Unlinked;
                }

                return ids.Where(id => id == visible.Id || id == otherVisible.Id).ToHashSet();
            });
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        CamerasController controller = ActivatorUtilities.CreateInstance<CamerasController>(scope.ServiceProvider, access.Object);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        CancellationToken ct = CancellationToken.None;

        IActionResult? result = operation switch
        {
            "update" => (await controller.UpdateCameraAsync(camera.Id, new UpdateCameraDto { Name = "Changed" }, ct)).Result,
            "toggle" => (await controller.ToggleCameraAsync(camera.Id, new ToggleCameraDto { IsEnabled = false }, ct)).Result,
            "delete" => await controller.DeleteCameraAsync(camera.Id, ct),
            "link" => (await controller.LinkCameraToPrinterAsync(camera.Id, visible.Id, null, ct)).Result,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        unlinked.Should().BeTrue();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Camera? persisted = await db.Cameras.AsNoTracking().Include(c => c.PrinterLinks).SingleOrDefaultAsync(c => c.Id == camera.Id);
        persisted.Should().NotBeNull();
        persisted!.IsEnabled.Should().BeTrue();
        persisted.PrinterLinks.Select(l => l.PrinterId).Should().BeEquivalentTo(kept);
        if (remaining == "restricted")
        {
            persisted.Name.Should().Be("Shared");
            result.Should().BeOfType<NotFoundObjectResult>();
        }
        else
        {
            persisted.Name.Should().Be("Changed");
            CameraDto response = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<CameraDto>().Which;
            response.PrinterIds.Should().Equal(kept.Where(id => id != hidden.Id));
        }
    }

    [Fact]
    public async Task Update_UnrepresentablePrinterOrder_ReturnsOrderProblemWithoutDisclosingPrinter()
    {
        Printer visible = await CreatePrinterAsync("Visible");
        Printer first = await CreatePrinterAsync("First");
        Printer second = await CreatePrinterAsync("Second");
        (Printer hidden, Printer added) = first.Id.CompareTo(second.Id) > 0 ? (first, second) : (second, first);
        CameraDto camera = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "Shared",
            StreamUrl = "http://example.com/stream",
            PrinterIds = [visible.Id, hidden.Id],
        });
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        CameraPrinter link = await db.Set<CameraPrinter>().SingleAsync(l => l.CameraId == camera.Id && l.PrinterId == hidden.Id);
        link.SortOrder = int.MaxValue;
        await db.SaveChangesAsync();
        var access = new Mock<IQueueResourceAuthorizationService>();
        access.Setup(a => a.FilterAccessiblePrinterIdsAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<IReadOnlyCollection<Guid>>(),
                PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClaimsPrincipal _, IReadOnlyCollection<Guid> ids, PrinterGroupAccessLevel _, CancellationToken _) =>
                ids.Where(id => id != hidden.Id).ToHashSet());
        CamerasController controller = ActivatorUtilities.CreateInstance<CamerasController>(scope.ServiceProvider, access.Object);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        ActionResult<CameraDto> result = await controller.UpdateCameraAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [visible.Id, added.Id] }, CancellationToken.None);

        ObjectResult response = result.Result.Should().BeOfType<ObjectResult>().Subject;
        response.StatusCode.Should().Be(400);
        ProblemDetails problem = response.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(400);
        problem.Type.Should().Be("https://printfarmer.dev/problems/camera_printer_order_conflict");
        problem.Extensions.Should().ContainKey("code").WhoseValue.Should().Be("camera_printer_order_conflict");
        problem.Title.Should().Be("The requested printer order cannot be saved.");
        JsonSerializer.Serialize(problem).Should().NotContain(hidden.Id.ToString()).And.NotContain(hidden.Name);
        (await GetPrinterLinksAsync(added.Id)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("omit")]
    [InlineData("clear")]
    [InlineData("replace")]
    [InlineData("legacy")]
    [InlineData("link")]
    [InlineData("promote")]
    [InlineData("unlink")]
    [InlineData("remove")]
    public async Task CameraWrite_PrinterAccessRevokedWhileWaiting_PreservesRestrictedLinks(string operation)
    {
        Printer visible = await CreatePrinterAsync("Visible");
        Printer target = await CreatePrinterAsync("Target");
        CameraDto primary = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "Primary",
            StreamUrl = "http://example.com/primary",
            PrinterIds = [target.Id]
        });
        bool linked = operation is "omit" or "clear" or "promote" or "unlink" or "remove";
        CameraDto camera = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "Shared",
            StreamUrl = "http://example.com/stream",
            PrinterIds = linked ? [visible.Id, target.Id] : [visible.Id]
        });

        bool revoked = false;
        var access = new Mock<IQueueResourceAuthorizationService>();
        access.Setup(a => a.CanAccessPrinterAsync(It.IsAny<ClaimsPrincipal>(), target.Id, PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => !revoked);
        access.Setup(a => a.FilterAccessiblePrinterIdsAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<IReadOnlyCollection<Guid>>(),
                PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClaimsPrincipal _, IReadOnlyCollection<Guid> ids, PrinterGroupAccessLevel _, CancellationToken _) =>
                ids.Where(id => !revoked || id != target.Id).ToHashSet());

        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        CamerasController controller = ActivatorUtilities.CreateInstance<CamerasController>(scope.ServiceProvider, access.Object);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken ct = timeout.Token;
        async Task<IActionResult?> WriteAsync() => operation switch
        {
            "omit" => (await controller.UpdateCameraAsync(camera.Id, new UpdateCameraDto
            {
                Name = "Edited",
                OriginalPrinterIds = [visible.Id, target.Id],
                PrinterIds = [visible.Id]
            }, ct)).Result,
            "clear" => (await controller.UpdateCameraAsync(camera.Id, new UpdateCameraDto { Name = "Edited", PrinterIds = [] }, ct)).Result,
            "replace" => (await controller.UpdateCameraAsync(camera.Id, new UpdateCameraDto
            {
                // An untrusted claim that the target was already linked must not bypass the access recheck.
                OriginalPrinterIds = [visible.Id, target.Id],
                PrinterIds = [target.Id]
            }, ct)).Result,
            "legacy" => (await controller.UpdateCameraAsync(camera.Id, new UpdateCameraDto { PrinterId = target.Id }, ct)).Result,
            "link" or "promote" => (await controller.LinkCameraToPrinterAsync(camera.Id, target.Id, new LinkCameraPrinterRequest { IsPrimary = true }, ct)).Result,
            "unlink" => await controller.UnlinkCameraFromPrinterAsync(camera.Id, target.Id, ct),
            "remove" => (await controller.RemoveCameraFromPrinterAsync(target.Id, camera.Id, ct)).Result,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        Task<IActionResult?> pending;
        using (await CameraRelayWrites.Gate.AcquireAsync(camera.Id, ct))
        {
            pending = WriteAsync();
            while (CameraRelayWrites.Gate.ReferenceCount(camera.Id) < 2 && !pending.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            pending.IsCompleted.Should().BeFalse();
            revoked = true;
        }

        IActionResult? result = await pending.WaitAsync(ct);
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Camera saved = await db.Cameras.AsNoTracking().Include(c => c.PrinterLinks).SingleAsync(c => c.Id == camera.Id, ct);
        saved.OrderedPrinterLinks().Select(l => l.PrinterId).Should().Equal(camera.PrinterIds);
        (await db.Set<CameraPrinter>().AsNoTracking().SingleAsync(l => l.PrinterId == target.Id && l.IsPrimary, ct))
            .CameraId.Should().Be(primary.Id);
        if (operation == "omit")
        {
            saved.Name.Should().Be("Edited");
            result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<CameraDto>().Which.PrinterIds.Should().Equal(visible.Id);
        }
        else if (operation == "clear")
        {
            // Removing the last visible link would hide the camera from its editor, so nothing is saved.
            saved.Name.Should().Be("Shared");
            ValidationProblemDetails problem = result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<ValidationProblemDetails>().Subject;
            problem.Errors.Keys.Should().Equal("PrinterIds");
            problem.Extensions.Should().ContainKey("code").WhoseValue.Should().Be("camera_printer_access_required");
            JsonSerializer.Serialize(problem).Should().NotContain(target.Id.ToString());
        }
        else
        {
            result.Should().BeOfType<NotFoundObjectResult>();
        }
    }

    [Theory]
    [InlineData("granted")]
    [InlineData("partlyGranted")]
    [InlineData("swapped")]
    [InlineData("stillHidden")]
    public async Task CameraUpdate_HiddenPrinterVisibleBeforeWrite_ChecksResultAgainstCurrentAccess(string change)
    {
        Printer visible = await CreatePrinterAsync("Visible");
        Printer hidden = await CreatePrinterAsync("Hidden");
        Printer other = await CreatePrinterAsync("Still hidden");
        CameraDto camera = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "Shared",
            StreamUrl = "http://example.com/stream",
            PrinterIds = change == "partlyGranted" ? [visible.Id, hidden.Id, other.Id] : [visible.Id, hidden.Id]
        });
        Dictionary<Guid, (int SortOrder, bool IsPrimary)> before;
        await using (AsyncServiceScope setup = _factory.Services.CreateAsyncScope())
        {
            AppDbContext setupDb = setup.ServiceProvider.GetRequiredService<AppDbContext>();
            List<CameraPrinter> links = await setupDb.Set<CameraPrinter>().Where(l => l.CameraId == camera.Id).ToListAsync();
            links.Single(l => l.PrinterId == hidden.Id).SortOrder = 40;
            links.Single(l => l.PrinterId == hidden.Id).IsPrimary = false;
            if (links.SingleOrDefault(l => l.PrinterId == other.Id) is { } otherLink)
            {
                otherLink.SortOrder = 50;
            }
            await setupDb.SaveChangesAsync();
            before = links.ToDictionary(l => l.PrinterId, l => (l.SortOrder, l.IsPrimary));
        }

        IReadOnlySet<Guid> allowed = new HashSet<Guid> { visible.Id };
        var access = new Mock<IQueueResourceAuthorizationService>();
        access.Setup(a => a.CanAccessPrinterAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<Guid>(), PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClaimsPrincipal _, Guid id, PrinterGroupAccessLevel _, CancellationToken _) => allowed.Contains(id));
        access.Setup(a => a.FilterAccessiblePrinterIdsAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<IReadOnlyCollection<Guid>>(),
                PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClaimsPrincipal _, IReadOnlyCollection<Guid> ids, PrinterGroupAccessLevel _, CancellationToken _) =>
                ids.Where(allowed.Contains).ToHashSet());

        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        CamerasController controller = ActivatorUtilities.CreateInstance<CamerasController>(scope.ServiceProvider, access.Object);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken ct = timeout.Token;

        // The editor opened with only the visible printer and unlinks it; access changes while the PUT waits.
        Task<ActionResult<CameraDto>> pending;
        using (await CameraRelayWrites.Gate.AcquireAsync(camera.Id, ct))
        {
            pending = controller.UpdateCameraAsync(camera.Id, new UpdateCameraDto
            {
                Name = "Edited",
                OriginalPrinterIds = [visible.Id],
                PrinterIds = []
            }, ct);
            while (CameraRelayWrites.Gate.ReferenceCount(camera.Id) < 2 && !pending.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
            }
            pending.IsCompleted.Should().BeFalse();
            allowed = change switch
            {
                "granted" or "partlyGranted" => new HashSet<Guid> { visible.Id, hidden.Id },
                "swapped" => new HashSet<Guid> { hidden.Id },
                _ => allowed
            };
        }

        ActionResult<CameraDto> result = await pending.WaitAsync(ct);
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Camera saved = await db.Cameras.AsNoTracking().Include(c => c.PrinterLinks).SingleAsync(c => c.Id == camera.Id, ct);
        Guid[] expected = change switch
        {
            "granted" => [hidden.Id],
            "partlyGranted" => [hidden.Id, other.Id],
            // A printer hidden by the time of the write is never unlinked by an edit made without it.
            _ => [visible.Id, hidden.Id]
        };
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved.OrderedPrinterLinks().Select(l => l.PrinterId).Should().Equal(expected);
        saved.PrinterLinks.Select(l => (l.PrinterId, l.SortOrder, l.IsPrimary))
            .Should().BeEquivalentTo(saved.PrinterLinks.Select(l => (l.PrinterId, before[l.PrinterId].SortOrder, before[l.PrinterId].IsPrimary)));
        if (change == "stillHidden")
        {
            saved.Name.Should().Be("Shared");
            ValidationProblemDetails problem = result.Result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<ValidationProblemDetails>().Subject;
            problem.Errors.Keys.Should().Equal("PrinterIds");
            problem.Extensions.Should().ContainKey("code").WhoseValue.Should().Be("camera_printer_access_required");
            JsonSerializer.Serialize(problem).Should().NotContain(hidden.Id.ToString());
        }
        else
        {
            saved.Name.Should().Be("Edited");
            CameraDto returned = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<CameraDto>().Subject;
            returned.PrinterIds.Should().Equal(hidden.Id);
            returned.PrinterId.Should().Be(hidden.Id);
            returned.Printers.Select(p => p.Id).Should().Equal(hidden.Id);
        }
    }

    [Fact]
    public async Task Update_DiscoveredCamera_SetsUserModified_StandaloneDoesNot()
    {
        Printer printer = await CreatePrinterAsync("Moon");
        CameraDto discovered = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "discovered",
            StreamUrl = "http://example.com/stream",
            PrinterIds = [printer.Id],
            Source = CameraSource.Moonraker,
        });
        CameraDto standalone = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "manual",
            StreamUrl = "http://example.com/stream",
        });
        discovered.UserModified.Should().BeFalse();

        CameraDto? updatedDiscovered = await UpdateCameraAsync(discovered.Id, new UpdateCameraDto { Name = "renamed" });
        CameraDto? updatedStandalone = await UpdateCameraAsync(standalone.Id, new UpdateCameraDto { Name = "renamed-manual" });

        updatedDiscovered!.UserModified.Should().BeTrue();
        updatedStandalone!.UserModified.Should().BeFalse();
    }

    [Fact]
    public async Task LinkEndpoint_AsPrimary_KeepsExactlyOnePrimaryPerPrinter()
    {
        Printer printer = await CreatePrinterAsync("Primary test");
        CameraDto firstCamera = await CreateCameraAsync(LinkedCamera("cam-1", printer.Id));
        CameraDto secondCamera = await CreateCameraAsync(new CreateCameraDto { Name = "cam-2", StreamUrl = "http://example.com/s2" });

        HttpResponseMessage response = await Client.PostAsJsonAsync(
            $"/api/cameras/{secondCamera.Id}/printers/{printer.Id}",
            new LinkCameraPrinterRequest { IsPrimary = true },
            JsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        CameraDto? linked = await response.Content.ReadFromJsonAsync<CameraDto>(JsonOptions);
        linked!.PrinterIds.Should().Equal(printer.Id);
        linked.Printers.Single().IsPrimary.Should().BeTrue();
        List<CameraPrinter> links = await GetPrinterLinksAsync(printer.Id);
        links.Should().HaveCount(2);
        links.Should().ContainSingle(l => l.IsPrimary).Which.CameraId.Should().Be(secondCamera.Id);
        links.Single(l => l.CameraId == firstCamera.Id).IsPrimary.Should().BeFalse();
    }

    [Fact]
    public async Task LinkEndpoint_WithoutBody_LinksAsSecondaryWhenPrinterHasPrimary()
    {
        Printer printer = await CreatePrinterAsync("No body");
        CameraDto firstCamera = await CreateCameraAsync(LinkedCamera("cam-1", printer.Id));
        CameraDto secondCamera = await CreateCameraAsync(new CreateCameraDto { Name = "cam-2", StreamUrl = "http://example.com/s2" });

        HttpResponseMessage response = await Client.PostAsync($"/api/cameras/{secondCamera.Id}/printers/{printer.Id}", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        List<CameraPrinter> links = await GetPrinterLinksAsync(printer.Id);
        links.Should().ContainSingle(l => l.IsPrimary).Which.CameraId.Should().Be(firstCamera.Id);
    }

    [Fact]
    public async Task LinkEndpoint_UnknownPrinter_Returns404()
    {
        CameraDto camera = await CreateCameraAsync(new CreateCameraDto { Name = "cam", StreamUrl = "http://example.com/s" });

        HttpResponseMessage response = await Client.PostAsync($"/api/cameras/{camera.Id}/printers/{Guid.NewGuid()}", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UnlinkEndpoint_PrimaryCamera_PromotesNextCameraAndKeepsCamera()
    {
        Printer printer = await CreatePrinterAsync("Unlink");
        CameraDto primary = await CreateCameraAsync(LinkedCamera("primary", printer.Id, CameraSource.Moonraker));
        CameraDto secondary = await CreateCameraAsync(LinkedCamera("secondary", printer.Id));
        (await GetPrinterLinksAsync(printer.Id)).Single(l => l.IsPrimary).CameraId.Should().Be(primary.Id);

        HttpResponseMessage response = await Client.DeleteAsync($"/api/cameras/{primary.Id}/printers/{printer.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        List<CameraPrinter> links = await GetPrinterLinksAsync(printer.Id);
        links.Should().ContainSingle().Which.Should().Match<CameraPrinter>(l => l.CameraId == secondary.Id && l.IsPrimary);
        (await CameraExistsAsync(primary.Id)).Should().BeTrue("the camera-scoped unlink never deletes the camera");
    }

    [Fact]
    public async Task UnlinkEndpoint_NotLinked_Returns404()
    {
        Printer printer = await CreatePrinterAsync("Not linked");
        CameraDto camera = await CreateCameraAsync(new CreateCameraDto { Name = "cam", StreamUrl = "http://example.com/s" });

        HttpResponseMessage response = await Client.DeleteAsync($"/api/cameras/{camera.Id}/printers/{printer.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PrinterScopedRemove_DiscoveredOrphan_IsDeleted()
    {
        Printer printer = await CreatePrinterAsync("Discovered");
        CameraDto camera = await CreateCameraAsync(LinkedCamera("discovered", printer.Id, CameraSource.Moonraker));

        HttpResponseMessage response = await Client.DeleteAsync($"/api/printers/{printer.Id}/cameras/{camera.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadRemovalResultAsync(response)).Should().Be("Deleted");
        (await CameraExistsAsync(camera.Id)).Should().BeFalse();
        (await GetDismissalsAsync(printer.Id)).Should().ContainSingle(d => d.Source == CameraSource.Moonraker && d.Name == "discovered");
    }

    [Fact]
    public async Task PrinterScopedRemove_DiscoveredCameraStillLinkedElsewhere_IsOnlyUnlinked()
    {
        Printer first = await CreatePrinterAsync("First");
        Printer second = await CreatePrinterAsync("Second");
        CameraDto camera = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "shared-discovered",
            StreamUrl = "http://example.com/stream",
            PrinterIds = [first.Id, second.Id],
            Source = CameraSource.Moonraker,
        });

        HttpResponseMessage response = await Client.DeleteAsync($"/api/printers/{first.Id}/cameras/{camera.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadRemovalResultAsync(response)).Should().Be("Unlinked");
        (await GetPrinterLinksAsync(second.Id)).Should().ContainSingle(l => l.CameraId == camera.Id);
        (await GetDismissalsAsync(first.Id)).Should().ContainSingle(d => d.Source == CameraSource.Moonraker);
        (await GetDismissalsAsync(second.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task LinkEndpoint_DismissedDiscoveredCamera_ClearsDismissal()
    {
        Printer first = await CreatePrinterAsync("Relink first");
        Printer second = await CreatePrinterAsync("Relink second");
        CameraDto camera = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "relinked-discovered",
            StreamUrl = "http://example.com/relink",
            PrinterIds = [first.Id, second.Id],
            Source = CameraSource.Moonraker,
        });
        (await Client.DeleteAsync($"/api/printers/{first.Id}/cameras/{camera.Id}")).EnsureSuccessStatusCode();
        (await GetDismissalsAsync(first.Id)).Should().ContainSingle();

        HttpResponseMessage response = await Client.PostAsync($"/api/cameras/{camera.Id}/printers/{first.Id}", content: null);

        response.EnsureSuccessStatusCode();
        (await GetPrinterLinksAsync(first.Id)).Should().ContainSingle(l => l.CameraId == camera.Id);
        (await GetDismissalsAsync(first.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task PrinterScopedRemove_StandaloneCamera_IsKeptUnlinked()
    {
        Printer printer = await CreatePrinterAsync("Standalone");
        CameraDto camera = await CreateCameraAsync(LinkedCamera("manual", printer.Id));

        HttpResponseMessage response = await Client.DeleteAsync($"/api/printers/{printer.Id}/cameras/{camera.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadRemovalResultAsync(response)).Should().Be("Unlinked");
        (await CameraExistsAsync(camera.Id)).Should().BeTrue();
        (await GetPrinterLinksAsync(printer.Id)).Should().BeEmpty();
        (await GetDismissalsAsync(printer.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task PrinterScopedRemove_NotLinked_Returns404()
    {
        Printer printer = await CreatePrinterAsync("Unrelated");
        CameraDto camera = await CreateCameraAsync(new CreateCameraDto { Name = "cam", StreamUrl = "http://example.com/s" });

        HttpResponseMessage response = await Client.DeleteAsync($"/api/printers/{printer.Id}/cameras/{camera.Id}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListCameras_FilteredByPrinterAndEffectiveLocation()
    {
        Location bay = await CreateLocationAsync("Filter bay");
        Printer inBay = await CreatePrinterAsync("In bay", bay.Id);
        Printer elsewhere = await CreatePrinterAsync("Elsewhere");
        CameraDto derived = await CreateCameraAsync(LinkedCamera("derived", inBay.Id));
        CameraDto other = await CreateCameraAsync(LinkedCamera("other", elsewhere.Id));
        CameraDto explicitLocation = await CreateCameraAsync(new CreateCameraDto
        {
            Name = "explicit",
            StreamUrl = "http://example.com/stream",
            LocationId = bay.Id,
        });

        List<CameraDto> byPrinter = await GetListAsync($"/api/cameras?printerId={elsewhere.Id}");
        List<CameraDto> byLocation = await GetListAsync($"/api/cameras?locationId={bay.Id}");
        List<CameraDto> all = await GetListAsync("/api/cameras");

        byPrinter.Select(c => c.Id).Should().Equal(other.Id);
        byLocation.Select(c => c.Id).Should().BeEquivalentTo([derived.Id, explicitLocation.Id]);
        all.Select(c => c.Id).Should().Contain([derived.Id, other.Id, explicitLocation.Id]);
    }

    private static CreateCameraDto LinkedCamera(string name, Guid printerId, CameraSource? source = null) => new()
    {
        Name = name,
        StreamUrl = $"http://example.com/{name}",
        PrinterIds = [printerId],
        Source = source,
    };

    private static async Task<string> ReadRemovalResultAsync(HttpResponseMessage response)
    {
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("result").GetString()!;
    }

    private async Task<List<CameraDto>> GetListAsync(string url)
    {
        HttpResponseMessage response = await Client.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<List<CameraDto>>(JsonOptions))!;
    }

    private async Task<CameraDto> CreateCameraAsync(CreateCameraDto dto)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        ICameraService service = scope.ServiceProvider.GetRequiredService<ICameraService>();
        return await service.CreateAsync(dto, CancellationToken.None);
    }

    private async Task<CameraDto?> UpdateCameraAsync(Guid id, UpdateCameraDto dto)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        ICameraService service = scope.ServiceProvider.GetRequiredService<ICameraService>();
        return await service.UpdateAsync(id, dto, CancellationToken.None);
    }

    private async Task<List<CameraPrinter>> GetPrinterLinksAsync(Guid printerId)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Set<CameraPrinter>().AsNoTracking().Where(l => l.PrinterId == printerId).ToListAsync();
    }

    private async Task<List<DismissedPrinterCamera>> GetDismissalsAsync(Guid printerId)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.DismissedPrinterCameras.AsNoTracking().Where(d => d.PrinterId == printerId).ToListAsync();
    }

    private async Task<bool> CameraExistsAsync(Guid cameraId)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Cameras.AnyAsync(c => c.Id == cameraId);
    }

    private async Task<Location> CreateLocationAsync(string name)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var location = new Location { Id = Guid.NewGuid(), Name = name, Path = $"/{Guid.NewGuid():N}" };
        db.Locations.Add(location);
        await db.SaveChangesAsync();
        return location;
    }

    private async Task<Printer> CreatePrinterAsync(string name, Guid? locationId = null)
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Manufacturer? manufacturer = await db.Manufacturers.FirstOrDefaultAsync();
        if (manufacturer is null)
        {
            manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "Test Manufacturer" };
            db.Manufacturers.Add(manufacturer);
        }

        PrinterModel? model = await db.PrinterModels.FirstOrDefaultAsync();
        if (model is null)
        {
            model = new PrinterModel { Id = Guid.NewGuid(), Name = "Test Model", ManufacturerId = manufacturer.Id };
            db.PrinterModels.Add(model);
        }

        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = name,
            ServerUrl = $"http://printer-{Guid.NewGuid():N}.local",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            LocationId = locationId,
            IsEnabled = true,
        };
        db.Printers.Add(printer);
        await db.SaveChangesAsync();
        return printer;
    }
}
