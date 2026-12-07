using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Services.FailureDetection;
using Farm.Infrastructure.Settings;
using Farm.Modules.Administration.Controllers.Admin;
using Farm.Web.Api.Health;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace Farm.Web.Api.Tests.Controllers;

public sealed class PrintGuardSettingsTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string Route = "/api/settings/PrintGuard";
    private readonly CustomWebApplicationFactory _factory;

    public PrintGuardSettingsTests(CustomWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task ReadAndWrite_RequireSystemSettingsAdmin_AndOmitSectionFromGenericSurfaces()
    {
        using HttpClient anonymous = _factory.CreateClient();
        using HttpClient viewer = await _factory.CreateAuthenticatedClientAsync("guard-viewer", "guard-viewer@example.test");
        foreach (var (client, expected) in new[] { (anonymous, HttpStatusCode.Unauthorized), (viewer, HttpStatusCode.Forbidden) })
        {
            using var read = await client.GetAsync(Route);
            using var save = await client.PostAsJsonAsync(Route, new { });
            read.StatusCode.Should().Be(expected);
            save.StatusCode.Should().Be(expected);
        }

        var all = await viewer.GetFromJsonAsync<JsonElement>("/api/settings");
        all.TryGetProperty("PrintGuard", out _).Should().BeFalse();
        var metadata = await viewer.GetFromJsonAsync<JsonElement>("/api/settings/metadata");
        metadata.EnumerateArray().Should().NotContain(section => section.GetProperty("key").GetString() == "PrintGuard");
        using HttpClient admin = await _factory.CreateAdminClientAsync();
        using var batch = await admin.PostAsJsonAsync("/api/settings", new { PrintGuard = new { enabled = true } });
        batch.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task DeploymentThenSavedSettings_DriveHealthAndClassificationWithoutRestart()
    {
        string originalToken = Guid.NewGuid().ToString("N");
        string replacement = Guid.NewGuid().ToString("N");
        var requests = new List<(string Route, string? Token)>();
        await using WebApplicationFactory<Program> host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.Configure<PrintGuardShadowSettings>(s =>
            {
                s.ApiUrl = "http://192.0.2.41";
                s.ApiToken = originalToken;
            });
            services.AddHttpClient("PrintGuard").ConfigurePrimaryHttpMessageHandler(() => new RecordingHandler(requests));
        }));
        using HttpClient auth = await _factory.CreateAdminClientAsync();
        using HttpClient client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = auth.DefaultRequestHeaders.Authorization;
        PrintGuardHealthCheck health = host.Services.GetRequiredService<PrintGuardHealthCheck>();
        (await health.CheckHealthAsync(new())).Data["enabled"].Should().Be(false);

        var initial = await client.GetFromJsonAsync<PrintGuardSettingsDto>(Route);
        initial!.ApiUrl.Should().Be("http://192.0.2.41");
        initial.ApiToken.Should().Be(PrintGuardConfiguration.TokenMask);
        initial.RowVersion.Should().Be(SettingsSectionSnapshot.AbsentRowVersion);

        async Task<PrintGuardSettingsDto> SaveAsync(string? token, string? revision, bool enabled, string url)
        {
            using HttpResponseMessage saved = await client.PostAsJsonAsync(Route, new
            {
                enabled,
                apiUrl = url,
                apiToken = token,
                rowVersion = revision,
                requestTimeoutSeconds = 7,
                captureTimeoutSeconds = 3,
            });
            saved.EnsureSuccessStatusCode();
            string body = await saved.Content.ReadAsStringAsync();
            body.Should().NotContain(originalToken).And.NotContain(replacement).And.NotContain("encryptedApiToken");
            return (await saved.Content.ReadFromJsonAsync<PrintGuardSettingsDto>())!;
        }

        var first = await SaveAsync(initial.ApiToken, initial.RowVersion, true, initial.ApiUrl);
        first.RowVersion.Should().NotBe(initial.RowVersion);
        (await health.CheckHealthAsync(new())).Status.Should().Be(HealthStatus.Healthy);
        requests.Should().Contain(("/api/v1/monitors", originalToken));

        using var stale = await client.PostAsJsonAsync(Route, initial);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var redirect = await client.PostAsJsonAsync(Route, new
        {
            enabled = true,
            apiUrl = "http://192.0.2.42",
            apiToken = first.ApiToken,
            requestTimeoutSeconds = 5,
            captureTimeoutSeconds = 5,
            rowVersion = first.RowVersion,
        });
        redirect.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var second = await SaveAsync(replacement, first.RowVersion, true, "http://192.0.2.42");
        await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
        {
            PrintGuardShadowSettings effective = scope.ServiceProvider.GetRequiredService<PrintGuardShadowSettings>();
            effective.RequestTimeoutSeconds.Should().Be(7);
            effective.CaptureTimeoutSeconds.Should().Be(3);
            effective.TryGetClassificationEndpoint(out Uri? endpoint).Should().BeTrue();
            endpoint!.Host.Should().Be("192.0.2.42");
            var provider = scope.ServiceProvider.GetRequiredService<IPrintGuardFailureDetectionProvider>();
            var result = await provider.AnalyzeAsync(new FailureDetectionProviderRequest([0xFF, 0xD8, 0xFF, 0], endpoint.AbsoluteUri, effective.ApiToken));
            result.Score.Should().Be(0.2m);
            requests.Should().Contain(("/api/v1/classify", replacement));
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var json = await db.AppSettingsEntities.Where(e => e.Key == PrintGuardShadowSettings.StorageKey).Select(e => e.SettingsJson).SingleAsync();
            json.Should().NotContain(replacement).And.NotContain(originalToken).And.NotContain(PrintGuardConfiguration.TokenMask);
            using var document = JsonDocument.Parse(json!);
            document.RootElement.GetProperty("encryptedApiToken").GetString().Should().NotBeNullOrEmpty();
        }

        var cleared = await SaveAsync("", second.RowVersion, false, second.ApiUrl);
        cleared.ApiToken.Should().BeEmpty();
        (await health.CheckHealthAsync(new())).Data["enabled"].Should().Be(false);
        var reloaded = await client.GetFromJsonAsync<PrintGuardSettingsDto>(Route);
        reloaded!.ApiToken.Should().BeEmpty();
        reloaded.Enabled.Should().BeFalse();

        int beforeDeniedProbe = requests.Count;
        await SaveAsync("", cleared.RowVersion, true, "http://127.0.0.1");
        (await health.CheckHealthAsync(new())).Status.Should().Be(HealthStatus.Degraded);
        requests.Should().HaveCount(beforeDeniedProbe, "a blocked UI destination must not reach the transport");
    }

    [Theory]
    [InlineData("", 5, 5)]
    [InlineData("file:///data", 5, 5)]
    [InlineData("https://unit.invalid?key=x", 5, 5)]
    [InlineData("https://unit.invalid", 0, 5)]
    [InlineData("https://unit.invalid", 5, 61)]
    public async Task InvalidSettings_ReturnValidationErrorAndLeaveRevisionUnchanged(string apiUrl, int requestTimeoutSeconds, int captureTimeoutSeconds)
    {
        using var client = await _factory.CreateAdminClientAsync();
        var before = await client.GetFromJsonAsync<PrintGuardSettingsDto>(Route);
        using var response = await client.PostAsJsonAsync(Route, new
        {
            enabled = true,
            apiUrl,
            requestTimeoutSeconds,
            captureTimeoutSeconds,
            rowVersion = before!.RowVersion,
        });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("message").GetString().Should().NotBeNullOrEmpty();
        (await client.GetFromJsonAsync<PrintGuardSettingsDto>(Route))!.RowVersion.Should().Be(before.RowVersion);
    }

    [Fact]
    public async Task CorruptStoredRow_FailsClosedWithoutDisablingOtherSettings()
    {
        await using var host = new CustomWebApplicationFactory();
        using var client = await host.CreateAdminClientAsync();
        await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.AppSettingsEntities.Add(new AppSettingsEntity
            {
                Key = PrintGuardShadowSettings.StorageKey,
                SettingsJson = "{broken",
            });
            await db.SaveChangesAsync();
        }

        using var read = await client.GetAsync(Route);
        read.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var health = host.Services.GetRequiredService<PrintGuardHealthCheck>();
        var result = await health.CheckHealthAsync(new());
        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("unreadable");
        using var obico = await client.GetAsync("/api/settings/Obico");
        obico.EnsureSuccessStatusCode();
    }

    private sealed class RecordingHandler(List<(string Route, string? Token)> seen) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string route = request.RequestUri!.AbsolutePath;
            seen.Add((route, request.Headers.Authorization?.Parameter));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(route switch
                {
                    "/api/health" => """{"ok":true,"version":"test"}""",
                    "/api/v1/monitors" => "[]",
                    "/api/v1/classify" => """{"defect_score":0.2}""",
                    _ => throw new InvalidOperationException("Unexpected provider request."),
                })
            });
        }
    }
}
