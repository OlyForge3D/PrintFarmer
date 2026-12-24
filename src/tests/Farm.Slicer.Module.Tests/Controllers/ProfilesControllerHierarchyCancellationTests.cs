using Farm.Slicer.Module.Api.Controllers.Slicing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Slicer.Module.Tests.Controllers;

/// <summary>
/// Regression tests for issue #2348: a client abort (request cancellation) on the
/// slicer profile hierarchy endpoints must propagate as an aborted-connection
/// cancellation, not be swallowed by the controller's general exception handler
/// and reported as an HTTP 500.
/// </summary>
public class ProfilesControllerHierarchyCancellationTests
{
    [Fact]
    public async Task GetWorkerProfilesHierarchyAsync_ForwardsEngineVersion()
    {
        Mock<IProfilesService> profilesService = new(MockBehavior.Strict);
        Mock<ICatalogServiceAdapter> catalogService = new(MockBehavior.Strict);
        AllProfilesResponseDto hierarchy = new();
        using HttpClient httpClient = new();
        _ = profilesService
            .Setup(s => s.GetWorkerProfilesHierarchyAsync(httpClient, CancellationToken.None, "2.4.2"))
            .ReturnsAsync(hierarchy);

        IActionResult result = await CreateController(profilesService, catalogService)
            .GetWorkerProfilesHierarchyAsync(httpClient, CancellationToken.None, "2.4.2");

        Assert.Same(hierarchy, Assert.IsType<OkObjectResult>(result).Value);
    }

    [Fact]
    public async Task GetWorkerProfilesHierarchyAsync_ClientCancels_PropagatesOperationCanceledException()
    {
        Mock<IProfilesService> profilesService = new(MockBehavior.Strict);
        Mock<ICatalogServiceAdapter> catalogService = new(MockBehavior.Strict);
        using CancellationTokenSource cts = new();
        cts.Cancel();

        _ = profilesService
            .Setup(s => s.GetWorkerProfilesHierarchyAsync(It.IsAny<HttpClient>(), cts.Token, null))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        ProfilesController controller = CreateController(profilesService, catalogService);
        using HttpClient httpClient = new();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => controller.GetWorkerProfilesHierarchyAsync(httpClient, cts.Token));
    }

    [Fact]
    public async Task GetLibraryProfilesHierarchyAsync_ClientCancels_PropagatesOperationCanceledException()
    {
        Mock<IProfilesService> profilesService = new(MockBehavior.Strict);
        Mock<ICatalogServiceAdapter> catalogService = new(MockBehavior.Strict);
        using CancellationTokenSource cts = new();
        cts.Cancel();

        _ = profilesService
            .Setup(s => s.GetCatalogAttributedWorkerHierarchyAsync(It.IsAny<HttpClient>(), "catalog", cts.Token))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        ProfilesController controller = CreateController(profilesService, catalogService);
        using HttpClient httpClient = new();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => controller.GetLibraryProfilesHierarchyAsync(httpClient, "catalog", ProfileHierarchyViews.Full, cts.Token));
    }

    [Fact]
    public async Task GetWorkerProfilesHierarchyAsync_InternalCancellationUnrelatedToRequest_Returns500()
    {
        // The service throws OperationCanceledException tied to a DIFFERENT, already-cancelled
        // token (e.g. an internal timeout), while the request's own token is still live. The
        // guard `when (ct.IsCancellationRequested)` must NOT treat this as a client abort - it
        // should fall through to the general handler and still surface as a 500, so a genuine
        // internal fault is not silently masked as a benign disconnect.
        Mock<IProfilesService> profilesService = new(MockBehavior.Strict);
        Mock<ICatalogServiceAdapter> catalogService = new(MockBehavior.Strict);
        using CancellationTokenSource unrelatedCts = new();
        unrelatedCts.Cancel();
        CancellationToken requestToken = CancellationToken.None;

        _ = profilesService
            .Setup(s => s.GetWorkerProfilesHierarchyAsync(It.IsAny<HttpClient>(), requestToken, null))
            .ThrowsAsync(new OperationCanceledException(unrelatedCts.Token));

        ProfilesController controller = CreateController(profilesService, catalogService);
        using HttpClient httpClient = new();

        IActionResult result = await controller.GetWorkerProfilesHierarchyAsync(httpClient, requestToken);

        ObjectResult objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(500, objectResult.StatusCode);
    }

    [Fact]
    public async Task GetLibraryProfilesHierarchyAsync_InternalCancellationUnrelatedToRequest_Returns500()
    {
        // Same discrimination as the worker-hierarchy negative test above, but for the
        // library-hierarchy action's own independent catch clause: an unrelated internal
        // cancellation (different, already-cancelled token) must still 500, not be masked
        // by the `when (ct.IsCancellationRequested)` guard.
        Mock<IProfilesService> profilesService = new(MockBehavior.Strict);
        Mock<ICatalogServiceAdapter> catalogService = new(MockBehavior.Strict);
        using CancellationTokenSource unrelatedCts = new();
        unrelatedCts.Cancel();
        CancellationToken requestToken = CancellationToken.None;

        _ = profilesService
            .Setup(s => s.GetCatalogAttributedWorkerHierarchyAsync(It.IsAny<HttpClient>(), "catalog", requestToken))
            .ThrowsAsync(new OperationCanceledException(unrelatedCts.Token));

        ProfilesController controller = CreateController(profilesService, catalogService);
        using HttpClient httpClient = new();

        IActionResult result =
            await controller.GetLibraryProfilesHierarchyAsync(httpClient, "catalog", ProfileHierarchyViews.Full, requestToken);

        ObjectResult objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(500, objectResult.StatusCode);
    }

    [Fact]
    public async Task GetLibraryProfilesHierarchyAsync_MachineSummaryView_UsesSummaryService()
    {
        Mock<IProfilesService> profilesService = new(MockBehavior.Strict);
        Mock<ICatalogServiceAdapter> catalogService = new(MockBehavior.Strict);
        MachineSummaryHierarchyDto summary = new();
        using HttpClient httpClient = new();
        _ = profilesService
            .Setup(s => s.GetCatalogAttributedMachineSummaryAsync(httpClient, "all", CancellationToken.None))
            .ReturnsAsync(summary);

        IActionResult result = await CreateController(profilesService, catalogService)
            .GetLibraryProfilesHierarchyAsync(httpClient, "all", ProfileHierarchyViews.MachineSummary, CancellationToken.None);

        Assert.Same(summary, Assert.IsType<OkObjectResult>(result).Value);
    }

    [Theory]
    [InlineData("summary")]
    [InlineData("Machine-Summary")]
    [InlineData("FULL")]
    public async Task GetLibraryProfilesHierarchyAsync_UnknownView_ReturnsBadRequest(string view)
    {
        Mock<IProfilesService> profilesService = new(MockBehavior.Strict);
        Mock<ICatalogServiceAdapter> catalogService = new(MockBehavior.Strict);
        using HttpClient httpClient = new();

        IActionResult result = await CreateController(profilesService, catalogService)
            .GetLibraryProfilesHierarchyAsync(httpClient, "all", view, CancellationToken.None);

        _ = Assert.IsType<BadRequestObjectResult>(result);
    }

    [Theory]
    [InlineData("?scope=all&view=")]
    [InlineData("?scope=all&view=%20%20")]
    public async Task GetLibraryProfilesHierarchyAsync_BlankViewInQuery_ReturnsBadRequest(string query)
    {
        // MVC binds blank and whitespace-only query values to null, which must not read as omission.
        Mock<IProfilesService> profilesService = new(MockBehavior.Strict);
        Mock<ICatalogServiceAdapter> catalogService = new(MockBehavior.Strict);
        using HttpClient httpClient = new();
        ProfilesController controller = CreateController(profilesService, catalogService);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { Request = { QueryString = new QueryString(query) } }
        };

        IActionResult result =
            await controller.GetLibraryProfilesHierarchyAsync(httpClient, "all", null, CancellationToken.None);

        _ = Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task GetLibraryProfilesHierarchyAsync_ViewOmitted_ReturnsFullHierarchy()
    {
        Mock<IProfilesService> profilesService = new(MockBehavior.Strict);
        Mock<ICatalogServiceAdapter> catalogService = new(MockBehavior.Strict);
        AllProfilesResponseDto hierarchy = new();
        using HttpClient httpClient = new();
        _ = profilesService
            .Setup(s => s.GetCatalogAttributedWorkerHierarchyAsync(httpClient, "all", CancellationToken.None))
            .ReturnsAsync(hierarchy);
        ProfilesController controller = CreateController(profilesService, catalogService);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { Request = { QueryString = new QueryString("?scope=all") } }
        };

        IActionResult result =
            await controller.GetLibraryProfilesHierarchyAsync(httpClient, "all", null, CancellationToken.None);

        Assert.Same(hierarchy, Assert.IsType<OkObjectResult>(result).Value);
    }

    [Fact]
    public async Task GetLibraryProfilesHierarchyAsync_MachineSummaryWorkerUnavailable_Returns503()
    {
        Mock<IProfilesService> profilesService = new(MockBehavior.Strict);
        Mock<ICatalogServiceAdapter> catalogService = new(MockBehavior.Strict);
        using HttpClient httpClient = new();
        _ = profilesService
            .Setup(s => s.GetCatalogAttributedMachineSummaryAsync(httpClient, "catalog", CancellationToken.None))
            .ThrowsAsync(new HttpRequestException("down"));

        IActionResult result = await CreateController(profilesService, catalogService)
            .GetLibraryProfilesHierarchyAsync(httpClient, "catalog", ProfileHierarchyViews.MachineSummary, CancellationToken.None);

        Assert.Equal(503, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public async Task GetLibraryProfilesHierarchyAsync_MachineSummaryClientCancels_PropagatesOperationCanceledException()
    {
        Mock<IProfilesService> profilesService = new(MockBehavior.Strict);
        Mock<ICatalogServiceAdapter> catalogService = new(MockBehavior.Strict);
        using CancellationTokenSource cts = new();
        cts.Cancel();
        _ = profilesService
            .Setup(s => s.GetCatalogAttributedMachineSummaryAsync(It.IsAny<HttpClient>(), "catalog", cts.Token))
            .ThrowsAsync(new OperationCanceledException(cts.Token));
        using HttpClient httpClient = new();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => CreateController(profilesService, catalogService)
                .GetLibraryProfilesHierarchyAsync(httpClient, "catalog", ProfileHierarchyViews.MachineSummary, cts.Token));
    }

    private static ProfilesController CreateController(
        Mock<IProfilesService> profilesService,
        Mock<ICatalogServiceAdapter> catalogService)
    {
        return new ProfilesController(
            NullLogger<ProfilesController>.Instance,
            profilesService.Object,
            catalogService.Object);
    }
}
