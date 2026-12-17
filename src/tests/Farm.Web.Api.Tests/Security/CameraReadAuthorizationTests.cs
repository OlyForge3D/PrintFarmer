using System.Net;
using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Discovery;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Cameras;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace Farm.Web.Api.Tests.Security;

/// <summary>
/// Regression coverage for issue #1421: <c>CamerasController</c> read and proxy endpoints must
/// enforce the same <see cref="PrinterGroupAccess"/> check that <c>PrintersController</c>
/// already enforces on printer-scoped reads and its camera proxy (issue #1292). A caller
/// without a matching role on a restricted <see cref="PrinterGroup"/> must never observe a
/// printer-attached camera belonging to that group, whether via a collection endpoint,
/// a per-id read, or the stream/snapshot proxy.
///
/// Standalone cameras (<c>PrinterId == null</c>) have no <see cref="PrinterGroup"/> to scope
/// against and remain visible to any authenticated caller by deliberate, documented design
/// (see <c>CamerasController.CanAccessCameraPrinterAsync</c>).
/// </summary>
public sealed class CameraReadAuthorizationTests : IAsyncLifetime, IDisposable
{
    private readonly Mock<ICameraService> _cameras = new();
    private readonly Mock<IPrinterCameraEndpointDetectionService> _detection = new();
    private readonly CameraReadFactory _factory;

    public CameraReadAuthorizationTests()
    {
        _factory = new CameraReadFactory(_cameras, _detection);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    public void Dispose() => _factory.Dispose();

    // --- Restricted printer / camera fixtures -----------------------------------------------

    private void SeedCameraMocks(Guid restrictedPrinterId, Guid restrictedCameraId, Guid standaloneCameraId)
    {
        var restrictedCamera = new Camera
        {
            Id = restrictedCameraId,
            Name = "Restricted printer camera",
            PrinterLinks = { new CameraPrinter { PrinterId = restrictedPrinterId, IsPrimary = true } },
            StreamUrl = "http://camera.example.invalid/stream",
            SnapshotUrl = "http://camera.example.invalid/snapshot",
            IsEnabled = true,
        };
        var standaloneCamera = new Camera
        {
            Id = standaloneCameraId,
            Name = "Standalone camera",
            StreamUrl = "http://camera.example.invalid/stream",
            SnapshotUrl = "http://camera.example.invalid/snapshot",
            IsEnabled = true,
        };

        _cameras
            .Setup(s => s.FindByIdAsync(restrictedCameraId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(restrictedCamera);
        _cameras
            .Setup(s => s.FindByIdAsync(standaloneCameraId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(standaloneCamera);

        CameraDto[] allDtos =
        [
            ToCameraDto(restrictedCameraId, restrictedPrinterId),
            ToCameraDto(standaloneCameraId, null),
        ];
        _cameras.Setup(s => s.GetAllDtosAsync(It.IsAny<CancellationToken>())).ReturnsAsync(allDtos);
        _cameras.Setup(s => s.GetEnabledCamerasAsync(It.IsAny<CancellationToken>())).ReturnsAsync(allDtos);

        List<DisplayCameraDto> displayDtos =
        [
            ToDisplayCameraDto(restrictedCameraId, restrictedPrinterId),
            ToDisplayCameraDto(standaloneCameraId, null),
        ];
        _cameras.Setup(s => s.GetDisplayCamerasAsync(It.IsAny<CancellationToken>())).ReturnsAsync(displayDtos);

        _cameras
            .Setup(s => s.GetByPrinterIdAsync(restrictedPrinterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([ToCameraDto(restrictedCameraId, restrictedPrinterId)]);

        // A non-null detection result proves a matching-role/admin caller reached the real
        // handler logic, rather than merely observing a coincidental unconfigured-mock 404.
        _detection
            .Setup(s => s.DetectAsync(restrictedPrinterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterCameraProbeResult("http://camera.example.invalid/stream", null, true, "moonraker"));
    }

    private static CameraDto ToCameraDto(Guid id, Guid? printerId) => new()
    {
        Id = id,
        Name = "camera",
        PrinterId = printerId,
        IsEnabled = true,
    };

    private static DisplayCameraDto ToDisplayCameraDto(Guid id, Guid? printerId) => new()
    {
        Id = id,
        Name = "camera",
        PrinterId = printerId,
        IsStandalone = !printerId.HasValue,
        StreamUrl = "http://camera.example.invalid/stream",
        SnapshotUrl = "http://camera.example.invalid/snapshot",
        IsEnabled = true,
    };

    private static readonly HashSet<string> ProxyEndpoints = new(StringComparer.Ordinal)
    {
        "stream",
        "snapshot",
    };

    // --- Cross-group caller denied on every read/proxy endpoint ------------------------------

    public static IEnumerable<object[]> RestrictedCameraIdEndpoints()
    {
        yield return new object[] { "" };
        yield return new object[] { "stream" };
        yield return new object[] { "snapshot" };
    }

    [Theory]
    [MemberData(nameof(RestrictedCameraIdEndpoints))]
    public async Task PerCameraEndpoint_CrossGroupCallerDenied_Returns404(string suffix)
    {
        (_, Guid cameraId, _) = await SeedRestrictedFixtureAsync();
        using HttpClient client = CreateForeignRoleClient();

        HttpResponseMessage response = await client.GetAsync(BuildCameraUrl(cameraId, suffix));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetCamerasByPrinter_CrossGroupCallerDenied_Returns404()
    {
        (Guid printerId, _, _) = await SeedRestrictedFixtureAsync();
        using HttpClient client = CreateForeignRoleClient();

        HttpResponseMessage response = await client.GetAsync($"/api/cameras/by-printer/{printerId}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DetectEndpoints_CrossGroupCallerDenied_Returns404()
    {
        (Guid printerId, _, _) = await SeedRestrictedFixtureAsync();
        using HttpClient client = CreateForeignRoleClient();

        HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/cameras/detect-endpoints",
            new { printerId });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/enabled")]
    [InlineData("/display")]
    public async Task ListEndpoint_CrossGroupCaller_OmitsRestrictedCamera(string suffix)
    {
        (_, Guid cameraId, Guid standaloneCameraId) = await SeedRestrictedFixtureAsync();
        using HttpClient client = CreateForeignRoleClient();

        HttpResponseMessage response = await client.GetAsync($"/api/cameras{suffix}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        string body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(cameraId.ToString());
        body.Should().Contain(standaloneCameraId.ToString());
    }

    // --- Matching-role caller is not denied (regression guard against over-blocking) --------

    [Theory]
    [MemberData(nameof(RestrictedCameraIdEndpoints))]
    public async Task PerCameraEndpoint_MatchingRoleCaller_IsNotDeniedByGroupCheck(string suffix)
    {
        (_, Guid cameraId, Guid allowedRoleId) = await SeedRestrictedFixtureWithRoleAsync();
        using HttpClient client = await CreateClientWithRoleAsync(allowedRoleId);

        HttpResponseMessage response = await client.GetAsync(BuildCameraUrl(cameraId, suffix));

        if (ProxyEndpoints.Contains(suffix))
        {
            // The proxy call goes out to a non-routable stub URL, which fails independently of
            // authorization (e.g. 502). Only the authorization-shaped 404 is disallowed here.
            response.StatusCode.Should().NotBe(HttpStatusCode.NotFound);
        }
        else
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task GetCamerasByPrinter_MatchingRoleCaller_IsNotDeniedByGroupCheck()
    {
        (Guid printerId, _, Guid allowedRoleId) = await SeedRestrictedFixtureWithRoleAsync();
        using HttpClient client = await CreateClientWithRoleAsync(allowedRoleId);

        HttpResponseMessage response = await client.GetAsync($"/api/cameras/by-printer/{printerId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DetectEndpoints_MatchingRoleCaller_IsNotDeniedByGroupCheck()
    {
        (Guid printerId, _, Guid allowedRoleId) = await SeedRestrictedFixtureWithRoleAsync();
        using HttpClient client = await CreateClientWithRoleAsync(allowedRoleId);

        HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/cameras/detect-endpoints",
            new { printerId });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/enabled")]
    [InlineData("/display")]
    public async Task ListEndpoint_MatchingRoleCaller_SeesRestrictedCamera(string suffix)
    {
        (_, Guid cameraId, Guid allowedRoleId) = await SeedRestrictedFixtureWithRoleAsync();
        using HttpClient client = await CreateClientWithRoleAsync(allowedRoleId);

        HttpResponseMessage response = await client.GetAsync($"/api/cameras{suffix}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        string body = await response.Content.ReadAsStringAsync();
        body.Should().Contain(cameraId.ToString());
    }

    // --- farm_admin bypasses the group check -------------------------------------------------

    [Theory]
    [MemberData(nameof(RestrictedCameraIdEndpoints))]
    public async Task PerCameraEndpoint_FarmAdmin_BypassesGroupCheck(string suffix)
    {
        (_, Guid cameraId, _) = await SeedRestrictedFixtureAsync();
        using HttpClient client = CreateAdminClient();

        HttpResponseMessage response = await client.GetAsync(BuildCameraUrl(cameraId, suffix));

        if (ProxyEndpoints.Contains(suffix))
        {
            response.StatusCode.Should().NotBe(HttpStatusCode.NotFound);
        }
        else
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task GetCamerasByPrinter_FarmAdmin_BypassesGroupCheck()
    {
        (Guid printerId, _, _) = await SeedRestrictedFixtureAsync();
        using HttpClient client = CreateAdminClient();

        HttpResponseMessage response = await client.GetAsync($"/api/cameras/by-printer/{printerId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task DetectEndpoints_FarmAdmin_BypassesGroupCheck()
    {
        (Guid printerId, _, _) = await SeedRestrictedFixtureAsync();
        using HttpClient client = CreateAdminClient();

        HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/cameras/detect-endpoints",
            new { printerId });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/enabled")]
    [InlineData("/display")]
    public async Task ListEndpoint_FarmAdmin_SeesRestrictedCamera(string suffix)
    {
        (_, Guid cameraId, _) = await SeedRestrictedFixtureAsync();
        using HttpClient client = CreateAdminClient();

        HttpResponseMessage response = await client.GetAsync($"/api/cameras{suffix}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        string body = await response.Content.ReadAsStringAsync();
        body.Should().Contain(cameraId.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetCameraConfig_DelegatedCameraAdmin_RespectsSeparatePrinterAccess(bool restricted)
    {
        (_, Guid restrictedCameraId, Guid standaloneCameraId) = await SeedRestrictedFixtureAsync();
        Guid cameraId = restricted ? restrictedCameraId : standaloneCameraId;
        using HttpClient client = CreateForeignRoleClient();
        client.DefaultRequestHeaders.Add("X-Test-Permissions", "cameras:admin");

        HttpResponseMessage response = await client.GetAsync($"/api/cameras/{cameraId}/config");

        response.StatusCode.Should().Be(restricted ? HttpStatusCode.NotFound : HttpStatusCode.OK);
        _cameras.Verify(s => s.FindByIdAsync(cameraId, It.IsAny<CancellationToken>()), Times.Once);
        if (!restricted)
        {
            CameraConfigDto? config = await response.Content.ReadFromJsonAsync<CameraConfigDto>();
            config!.StreamUrl.Should().Be("http://camera.example.invalid/stream");
        }
    }

    [Fact]
    public async Task GetCameraConfig_FarmAdmin_RetainsRestrictedPrinterAccess()
    {
        (_, Guid cameraId, _) = await SeedRestrictedFixtureAsync();
        using HttpClient client = CreateAdminClient();

        HttpResponseMessage response = await client.GetAsync($"/api/cameras/{cameraId}/config");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        CameraConfigDto? config = await response.Content.ReadFromJsonAsync<CameraConfigDto>();
        config!.StreamUrl.Should().Be("http://camera.example.invalid/stream");
    }

    [Fact]
    public async Task GetCameraConfig_UnexpectedFailure_ReturnsSanitizedCorrelatedProblem()
    {
        Guid cameraId = Guid.NewGuid();
        string credentialedTarget = new UriBuilder("http", "camera.example.invalid")
        {
            UserName = "sentinel-user",
            Password = "sentinel-pass-4417",
            Path = "/stream",
        }.Uri.AbsoluteUri;
        NotSupportedException failure = new(
            $"outer-sentinel-message {credentialedTarget}",
            new InvalidOperationException("inner-sentinel-message database provider detail"));
        _cameras.Setup(s => s.FindByIdAsync(cameraId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        using HttpClient client = CreateAdminClient();

        HttpResponseMessage response = await client.GetAsync($"/api/cameras/{cameraId}/config");

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        string body = await response.Content.ReadAsStringAsync();
        using JsonDocument json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("code").GetString().Should().Be("camera_config_read_failed");
        json.RootElement.GetProperty("correlationId").GetString().Should().NotBeNullOrWhiteSpace();
        json.RootElement.TryGetProperty("details", out _).Should().BeFalse();
        body.Should().NotContain(nameof(NotSupportedException));
        body.Should().NotContain(nameof(InvalidOperationException));
        body.Should().NotContain("outer-sentinel-message");
        body.Should().NotContain("inner-sentinel-message");
        body.Should().NotContain("sentinel-user");
        body.Should().NotContain("sentinel-pass-4417");
        body.Should().NotContain("camera.example.invalid");
    }

    // --- Open-by-default scenarios stay visible (documents current behavior) ---------------

    [Fact]
    public async Task ZeroAclGroup_And_UngroupedPrinter_CamerasRemainVisible()
    {
        (Guid zeroAclCameraId, Guid ungroupedCameraId) = await SeedOpenByDefaultFixtureAsync();
        using HttpClient client = CreateForeignRoleClient();

        HttpResponseMessage zeroAclResponse = await client.GetAsync(BuildCameraUrl(zeroAclCameraId, ""));
        HttpResponseMessage ungroupedResponse = await client.GetAsync(BuildCameraUrl(ungroupedCameraId, ""));

        zeroAclResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        ungroupedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task StandaloneCamera_DirectGetById_IsVisibleToAnyAuthenticatedCaller()
    {
        (_, _, Guid standaloneCameraId) = await SeedRestrictedFixtureAsync();
        using HttpClient client = CreateForeignRoleClient();

        HttpResponseMessage response = await client.GetAsync(BuildCameraUrl(standaloneCameraId, ""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        string body = await response.Content.ReadAsStringAsync();
        body.Should().Contain(standaloneCameraId.ToString());
    }

    // --- Multi-printer cameras (#3329): access when the caller can view ANY linked printer ------

    private async Task<(Guid CameraId, Guid FirstPrinterId, Guid SecondPrinterId, Guid SecondRoleId)> SeedMultiPrinterCameraAsync()
    {
        (Guid firstPrinterId, _) = await SeedRestrictedPrinterWithRoleAsync();
        (Guid secondPrinterId, Guid secondRoleId) = await SeedRestrictedPrinterWithRoleAsync();
        Guid cameraId = Guid.NewGuid();
        var camera = new Camera
        {
            Id = cameraId,
            Name = "Shared camera",
            PrinterLinks =
            {
                new CameraPrinter { PrinterId = firstPrinterId, IsPrimary = true, SortOrder = 0 },
                new CameraPrinter { PrinterId = secondPrinterId, IsPrimary = false, SortOrder = 1 },
            },
            StreamUrl = "http://camera.example.invalid/stream",
            IsEnabled = true,
        };
        _cameras.Setup(s => s.FindByIdAsync(cameraId, It.IsAny<CancellationToken>())).ReturnsAsync(camera);
        _cameras.Setup(s => s.GetAllDtosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [ToMultiPrinterDto(cameraId, firstPrinterId, secondPrinterId)]);
        return (cameraId, firstPrinterId, secondPrinterId, secondRoleId);
    }

    private static CameraDto ToMultiPrinterDto(Guid cameraId, Guid firstPrinterId, Guid secondPrinterId) => new()
    {
        Id = cameraId,
        Name = "Shared camera",
        PrinterId = firstPrinterId,
        PrinterName = "First printer",
        PrinterIds = [firstPrinterId, secondPrinterId],
        Printers =
        [
            new CameraPrinterSummaryDto { Id = firstPrinterId, Name = "First printer", IsPrimary = true },
            new CameraPrinterSummaryDto { Id = secondPrinterId, Name = "Second printer", IsPrimary = false },
        ],
        IsEnabled = true,
    };

    [Fact]
    public async Task MultiPrinterCamera_CallerWhoCanViewOnlySecondPrinter_CanReadCamera()
    {
        (Guid cameraId, _, _, Guid secondRoleId) = await SeedMultiPrinterCameraAsync();
        using HttpClient client = await CreateClientWithRoleAsync(secondRoleId);

        HttpResponseMessage response = await client.GetAsync(BuildCameraUrl(cameraId, ""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task MultiPrinterCamera_ListForSecondPrinterViewer_IncludesCameraAndRedactsHiddenPrinter()
    {
        (Guid cameraId, Guid firstPrinterId, Guid secondPrinterId, Guid secondRoleId) = await SeedMultiPrinterCameraAsync();
        using HttpClient client = await CreateClientWithRoleAsync(secondRoleId);

        HttpResponseMessage response = await client.GetAsync("/api/cameras");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement camera = json.RootElement.EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == cameraId);
        camera.GetProperty("printerIds").EnumerateArray().Select(e => e.GetGuid()).Should().Equal(secondPrinterId);
        camera.GetProperty("printerId").GetGuid().Should().Be(secondPrinterId);
        json.RootElement.GetRawText().Should().NotContain(firstPrinterId.ToString());
    }

    [Fact]
    public async Task MultiPrinterCamera_CallerWithoutAnyLinkedPrinterAccess_IsDenied()
    {
        (Guid cameraId, _, _, _) = await SeedMultiPrinterCameraAsync();
        using HttpClient client = CreateForeignRoleClient();

        HttpResponseMessage single = await client.GetAsync(BuildCameraUrl(cameraId, ""));
        HttpResponseMessage list = await client.GetAsync("/api/cameras");

        single.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await list.Content.ReadAsStringAsync()).Should().NotContain(cameraId.ToString());
    }

    [Fact]
    public async Task ListFilteredByInaccessiblePrinter_ReturnsEmptyWithoutQuerying()
    {
        (_, Guid firstPrinterId, _, _) = await SeedMultiPrinterCameraAsync();
        using HttpClient client = CreateForeignRoleClient();

        HttpResponseMessage response = await client.GetAsync($"/api/cameras?printerId={firstPrinterId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be("[]");
        _cameras.Verify(
            s => s.QueryDtosAsync(It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task UnlinkedCamera_IsVisibleToAnyAuthenticatedCaller()
    {
        Guid cameraId = Guid.NewGuid();
        _cameras.Setup(s => s.FindByIdAsync(cameraId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Camera { Id = cameraId, Name = "Unlinked", IsEnabled = true });
        using HttpClient client = CreateForeignRoleClient();

        HttpResponseMessage response = await client.GetAsync(BuildCameraUrl(cameraId, ""));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task RemoveCameraFromPrinter_CallerWithoutPrinterAccess_Returns404WithoutMutation()
    {
        (Guid cameraId, Guid firstPrinterId, _, _) = await SeedMultiPrinterCameraAsync();
        using HttpClient client = CreateForeignRoleClient();
        client.DefaultRequestHeaders.Add("X-Test-Permissions", "printers:admin");

        HttpResponseMessage response = await client.DeleteAsync($"/api/printers/{firstPrinterId}/cameras/{cameraId}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _cameras.Verify(
            s => s.RemoveFromPrinterAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>(), It.IsAny<CameraAccessCheck?>()),
            Times.Never);
    }

    // --- Camera mutations (#3329 review R-H-01/R-V-01): authorize the existing camera ----------

    [Fact]
    public async Task UpdateCamera_CrossGroupCaller_Returns404WithoutMutation()
    {
        (Guid cameraId, _, _, _) = await SeedMultiPrinterCameraAsync();
        using HttpClient client = CreateForeignRoleClient();
        client.DefaultRequestHeaders.Add("X-Test-Permissions", "cameras:admin");

        HttpResponseMessage response = await client.PutAsJsonAsync($"/api/cameras/{cameraId}", new { name = "Hijacked" });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        VerifyNoCameraMutation();
    }

    [Fact]
    public async Task DeleteCamera_CrossGroupCaller_Returns404WithoutMutation()
    {
        (Guid cameraId, _, _, _) = await SeedMultiPrinterCameraAsync();
        using HttpClient client = CreateForeignRoleClient();
        client.DefaultRequestHeaders.Add("X-Test-Permissions", "cameras:admin");

        HttpResponseMessage response = await client.DeleteAsync($"/api/cameras/{cameraId}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        VerifyNoCameraMutation();
    }

    [Fact]
    public async Task ToggleCamera_CrossGroupCaller_Returns404WithoutMutation()
    {
        (Guid cameraId, _, _, _) = await SeedMultiPrinterCameraAsync();
        using HttpClient client = CreateForeignRoleClient();
        client.DefaultRequestHeaders.Add("X-Test-Permissions", "cameras:admin");

        HttpResponseMessage response = await client.PatchAsJsonAsync($"/api/cameras/{cameraId}/toggle", new { isEnabled = false });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        VerifyNoCameraMutation();
    }

    [Fact]
    public async Task UpdateCamera_CallerSeeingOnlySecondPrinter_PreservesHiddenFirstPrinterLink()
    {
        (Guid cameraId, Guid firstPrinterId, Guid secondPrinterId, Guid secondRoleId) = await SeedMultiPrinterCameraAsync();
        IReadOnlyCollection<Guid>? preserved = null;
        _cameras
            .Setup(s => s.UpdateAsync(cameraId, It.IsAny<UpdateCameraDto>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>(), It.IsNotNull<CameraUpdateAccessCheck>()))
            .Callback<Guid, UpdateCameraDto, IReadOnlyCollection<Guid>, CancellationToken, CameraUpdateAccessCheck?>((_, _, hidden, _, _) => preserved = hidden)
            .ReturnsAsync(() => ToMultiPrinterDto(cameraId, firstPrinterId, secondPrinterId));
        using HttpClient client = await CreateClientWithRoleAsync(secondRoleId);
        client.DefaultRequestHeaders.Add("X-Test-Permissions", "cameras:admin");

        HttpResponseMessage response = await client.PutAsJsonAsync(
            $"/api/cameras/{cameraId}",
            new { name = "Shared camera", printerIds = new[] { secondPrinterId } });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        preserved.Should().Equal(firstPrinterId);
        string body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(firstPrinterId.ToString(), "the hidden printer must stay redacted in the update response");
        _cameras.Verify(
            s => s.UpdateAsync(It.IsAny<Guid>(), It.IsAny<UpdateCameraDto>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private void VerifyNoCameraMutation()
    {
        _cameras.Verify(
            s => s.UpdateAsync(It.IsAny<Guid>(), It.IsAny<UpdateCameraDto>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _cameras.Verify(
            s => s.UpdateAsync(It.IsAny<Guid>(), It.IsAny<UpdateCameraDto>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>(), It.IsAny<CameraUpdateAccessCheck?>()),
            Times.Never);
        _cameras.Verify(s => s.DeleteAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>(), It.IsAny<CameraAccessCheck?>()), Times.Never);
        _cameras.Verify(s => s.ToggleEnabledAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<CameraAccessCheck?>()), Times.Never);
    }

    // --- Architecture guard: every action taking a camera/printer id must call the
    // authorization helper, so a newly added action cannot silently regress (supplements,
    // does not replace, the behavioral tests above). ----------------------------------------

    private static readonly IReadOnlyDictionary<string, (string Signature, string RequiredCall)> MethodsRequiringAuthCheck =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["GetCamerasAsync"] = ("Task<ActionResult<IEnumerable<CameraDto>>> GetCamerasAsync(", "FilterAccessibleCamerasAsync"),
            ["GetEnabledCamerasAsync"] = ("Task<ActionResult<IEnumerable<CameraDto>>> GetEnabledCamerasAsync(", "FilterAccessibleCamerasAsync"),
            ["GetDisplayCamerasAsync"] = ("Task<ActionResult<IEnumerable<DisplayCameraDto>>> GetDisplayCamerasAsync(", "FilterAccessibleCamerasAsync"),
            ["GetCameraAsync"] = ("Task<ActionResult<CameraDto>> GetCameraAsync(Guid id, CancellationToken ct)", "CanAccessCameraPrinterAsync"),
            ["GetCamerasByPrinterAsync"] = ("Task<ActionResult<IEnumerable<CameraDto>>> GetCamerasByPrinterAsync(Guid printerId, CancellationToken ct)", "CanAccessCameraPrinterAsync"),
            ["DetectCameraEndpointsAsync"] = ("Task<ActionResult<CameraEndpointDetectionDto>> DetectCameraEndpointsAsync(DetectCameraEndpointsRequest request, CancellationToken ct)", "CanAccessCameraPrinterAsync"),
            ["ProxyCameraAsync"] = ("Task<IActionResult> ProxyCameraAsync(Guid id, bool useSnapshot, CancellationToken ct)", "CanAccessCameraPrinterAsync"),
            ["LinkCameraToPrinterAsync"] = ("Task<ActionResult<CameraDto>> LinkCameraToPrinterAsync(", "CanAccessCameraPrinterAsync"),
            ["UnlinkCameraFromPrinterAsync"] = ("Task<IActionResult> UnlinkCameraFromPrinterAsync(Guid id, Guid printerId, CancellationToken ct)", "CanAccessCameraPrinterAsync"),
            ["RemoveCameraFromPrinterAsync"] = ("Task<ActionResult<RemoveCameraFromPrinterResponse>> RemoveCameraFromPrinterAsync(", "CanAccessCameraPrinterAsync"),
            ["UpdateCameraAsync"] = ("Task<ActionResult<CameraDto>> UpdateCameraAsync(Guid id, UpdateCameraDto request, CancellationToken ct)", "CanAccessCameraPrinterAsync"),
            ["DeleteCameraAsync"] = ("Task<IActionResult> DeleteCameraAsync(Guid id, CancellationToken ct)", "CanAccessCameraPrinterAsync"),
            ["ToggleCameraAsync"] = ("Task<ActionResult<CameraDto>> ToggleCameraAsync(Guid id, ToggleCameraDto request, CancellationToken ct)", "CanAccessCameraPrinterAsync"),
        };

    [Fact]
    public void EveryReadAndProxyAction_CallsTheAuthorizationHelper()
    {
        string source = ReadControllerSource();

        foreach ((string methodName, (string signature, string requiredCall)) in MethodsRequiringAuthCheck)
        {
            string body = ExtractMethodBody(source, methodName, signature);
            body.Should().Contain(
                requiredCall,
                because: $"{methodName} must enforce PrinterGroup access via {requiredCall} (issue #1421)");
        }
    }

    private static string ReadControllerSource()
    {
        string? current = AppContext.BaseDirectory;
        while (current is not null)
        {
            // Issue #2043 (Phase 15): CamerasController.cs moved from src/api/Controllers to
            // Farm.Modules.Devices, so it must be located there now rather than in src/api.
            string candidate = Path.Join(current, "src", "modules", "Farm.Modules.Devices", "Controllers", "CamerasController.cs");
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            DirectoryInfo? parent = Directory.GetParent(current);
            current = parent?.FullName;
        }

        throw new FileNotFoundException("Could not locate CamerasController.cs relative to the test assembly.");
    }

    private static string ExtractMethodBody(string source, string methodName, string signature)
    {
        // Anchor on the exact method signature (not just the name) so a call-site reference to
        // the same method elsewhere in the file (e.g. ProxyCameraStreamAsync calling
        // ProxyCameraAsync(...)) can never be mistaken for the declaration.
        int signatureIndex = source.IndexOf(signature, StringComparison.Ordinal);
        signatureIndex.Should().BeGreaterThan(-1, because: $"{methodName}'s declaration should match the expected signature");

        int braceStart = source.IndexOf('{', signatureIndex);
        int depth = 0;
        for (int i = braceStart; i < source.Length; i++)
        {
            if (source[i] == '{')
            {
                depth++;
            }
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return source[braceStart..(i + 1)];
                }
            }
        }

        throw new InvalidOperationException($"Could not find the closing brace for {methodName}.");
    }

    // --- Fixture seeding -----------------------------------------------------------------

    private async Task<(Guid PrinterId, Guid CameraId, Guid StandaloneCameraId)> SeedRestrictedFixtureAsync()
    {
        (Guid printerId, _) = await SeedRestrictedPrinterWithRoleAsync();
        Guid cameraId = Guid.NewGuid();
        Guid standaloneCameraId = Guid.NewGuid();
        SeedCameraMocks(printerId, cameraId, standaloneCameraId);
        return (printerId, cameraId, standaloneCameraId);
    }

    private async Task<(Guid PrinterId, Guid CameraId, Guid AllowedRoleId)> SeedRestrictedFixtureWithRoleAsync()
    {
        (Guid printerId, Guid allowedRoleId) = await SeedRestrictedPrinterWithRoleAsync();
        Guid cameraId = Guid.NewGuid();
        Guid standaloneCameraId = Guid.NewGuid();
        SeedCameraMocks(printerId, cameraId, standaloneCameraId);
        return (printerId, cameraId, allowedRoleId);
    }

    private async Task<(Guid ZeroAclCameraId, Guid UngroupedCameraId)> SeedOpenByDefaultFixtureAsync()
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = $"Open maker {Guid.NewGuid():N}" };
        var model = new PrinterModel { Id = Guid.NewGuid(), ManufacturerId = manufacturer.Id, Name = $"Open model {Guid.NewGuid():N}" };
        var zeroAclGroup = new PrinterGroup { Id = Guid.NewGuid(), Name = $"Zero ACL group {Guid.NewGuid():N}" };
        var zeroAclPrinter = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "Zero-ACL printer",
            ServerUrl = $"http://zero-acl-{Guid.NewGuid():N}",
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            PrinterGroupId = zeroAclGroup.Id,
            IsEnabled = true,
            IsAvailable = true,
        };
        var ungroupedPrinter = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "Ungrouped printer",
            ServerUrl = $"http://ungrouped-{Guid.NewGuid():N}",
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            PrinterGroupId = null,
            IsEnabled = true,
            IsAvailable = true,
        };
        db.AddRange(
            manufacturer,
            model,
            zeroAclGroup,
            zeroAclPrinter,
            ungroupedPrinter,
            new PrinterDispatchState { PrinterId = zeroAclPrinter.Id },
            new PrinterDispatchState { PrinterId = ungroupedPrinter.Id });
        await db.SaveChangesAsync();

        Guid zeroAclCameraId = Guid.NewGuid();
        Guid ungroupedCameraId = Guid.NewGuid();
        _cameras
            .Setup(s => s.FindByIdAsync(zeroAclCameraId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Camera { Id = zeroAclCameraId, Name = "Zero ACL camera", PrinterLinks = { new CameraPrinter { PrinterId = zeroAclPrinter.Id, IsPrimary = true } }, IsEnabled = true });
        _cameras
            .Setup(s => s.FindByIdAsync(ungroupedCameraId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Camera { Id = ungroupedCameraId, Name = "Ungrouped camera", PrinterLinks = { new CameraPrinter { PrinterId = ungroupedPrinter.Id, IsPrimary = true } }, IsEnabled = true });

        return (zeroAclCameraId, ungroupedCameraId);
    }

    private async Task<(Guid PrinterId, Guid AllowedRoleId)> SeedRestrictedPrinterWithRoleAsync()
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        DateTime now = DateTime.UtcNow;
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = $"Camera ACL maker {Guid.NewGuid():N}" };
        var model = new PrinterModel { Id = Guid.NewGuid(), ManufacturerId = manufacturer.Id, Name = $"Camera ACL model {Guid.NewGuid():N}" };
        var group = new PrinterGroup { Id = Guid.NewGuid(), Name = $"Camera ACL group {Guid.NewGuid():N}" };
        var allowedRole = new Role
        {
            Id = Guid.NewGuid(),
            Name = $"camera-read-allowed-{Guid.NewGuid():N}",
            DisplayName = "Allowed camera read role",
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "Restricted camera printer",
            ServerUrl = $"http://restricted-camera-printer-{Guid.NewGuid():N}",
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
                Username = $"camera-read-authz-{userId:N}",
                Email = $"camera-read-authz-{userId:N}@example.com",
                PasswordHash = "unused",
                FirstName = "Camera",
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

    private static string BuildCameraUrl(Guid cameraId, string suffix) =>
        string.IsNullOrEmpty(suffix)
            ? $"/api/cameras/{cameraId}"
            : $"/api/cameras/{cameraId}/{suffix}";

    private HttpClient CreateForeignRoleClient()
    {
        HttpClient client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", Guid.NewGuid().ToString());
        client.DefaultRequestHeaders.Add("X-Test-Roles", "unrelated-role");

        // Deliberately do not grant this actor any UserRole row: the actor has no role that
        // could ever satisfy a PrinterGroupAccess rule, so the group check must deny.
        return client;
    }

    private async Task<HttpClient> CreateClientWithRoleAsync(Guid roleId)
    {
        Guid actorId = Guid.NewGuid();
        HttpClient client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", actorId.ToString());
        client.DefaultRequestHeaders.Add("X-Test-Roles", "matching-role");
        await EnsureUserRoleAsync(actorId, roleId);
        return client;
    }

    private HttpClient CreateAdminClient()
    {
        HttpClient client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User-Id", Guid.NewGuid().ToString());
        client.DefaultRequestHeaders.Add("X-Test-Roles", "farm_admin");
        return client;
    }

    private sealed class CameraReadFactory(
        Mock<ICameraService> cameras,
        Mock<IPrinterCameraEndpointDetectionService> detection)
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
                services.RemoveAll<ICameraService>();
                services.AddSingleton(cameras.Object);
                services.RemoveAll<IPrinterCameraEndpointDetectionService>();
                services.AddSingleton(detection.Object);
            });
        }
    }
}
