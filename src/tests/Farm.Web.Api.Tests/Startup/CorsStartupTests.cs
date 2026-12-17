using Farm.Modules.PrintQueue.Controllers;
using Farm.Web.Api.Startup;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Farm.Web.Api.Tests.Startup;

/// <summary>
/// Verifies the CORS origin-validation policy never reflects an arbitrary origin while
/// credentials are allowed (issue #1254). "ALLOW_LOCAL_NETWORK=true" must widen acceptance
/// only to origins that actually resolve to a private/loopback network address, not to every
/// possible origin.
/// </summary>
public class CorsStartupTests
{
    private static readonly string[] ConfiguredOrigins =
    [
        "http://localhost:3000",
        "https://localhost:3000",
    ];

    [Fact]
    public async Task MotionAdmissionAndRecovery_AllowRequiredHeadersAndExposeStrongRevision()
    {
        var services = new ServiceCollection();
        services.AddPrintFarmerCors();
        await using ServiceProvider provider = services.BuildServiceProvider();
        CorsPolicy policy = Assert.IsType<CorsPolicy>(provider.GetRequiredService<IOptions<CorsOptions>>().Value.GetPolicy("Default"));
        Assert.Contains("Idempotency-Key", policy.Headers);
        Assert.Contains("If-Match", policy.Headers);
        Assert.Contains("ETag", policy.ExposedHeaders);
        Assert.Contains("Location", policy.ExposedHeaders);
        Assert.False(policy.AllowAnyOrigin);
        Assert.False(policy.AllowAnyHeader);
    }

    [Fact]
    public async Task QueuePagination_ExposesHasMoreHeaderProducedByQueueController()
    {
        // Issue #3424: the queue endpoint emits X-Has-More, but browsers hide non-safelisted
        // response headers from cross-origin scripts unless the policy exposes them.
        CorsPolicy policy = await GetDefaultPolicyAsync();

        Assert.Contains("X-Has-More", policy.ExposedHeaders);
        Assert.Contains(JobQueueAnalyticsController.HasMoreHeader, policy.ExposedHeaders, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("*", policy.ExposedHeaders);
        Assert.Equal(new[] { "ETag", "Location", "X-Has-More" }, policy.ExposedHeaders.Order(StringComparer.Ordinal));

        // The registered Default policy and the isolated builder used below must share one rule set.
        CorsPolicy isolated = BuildIsolatedPolicy();
        Assert.Equal(policy.ExposedHeaders, isolated.ExposedHeaders);
        Assert.Equal(policy.Headers, isolated.Headers);
        Assert.Equal(policy.Methods, isolated.Methods);
        Assert.Equal(policy.SupportsCredentials, isolated.SupportsCredentials);
    }

    [Fact]
    public void WaitingJobCancellation_PreflightAllowsQueueOnlyWithRevision()
    {
        HttpResponse response = EvaluateRequest(BuildIsolatedPolicy(), "http://localhost:3000", preflight: true);

        string[] headers = response.Headers.AccessControlAllowHeaders.ToString().Split(',', StringSplitOptions.TrimEntries);
        Assert.Contains("If-Match", headers, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("X-Queue-Only", headers, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("POST", response.Headers.AccessControlAllowMethods.ToString().Split(','));
    }

    [Fact]
    public void AllowedOriginActualResponse_ExposesPaginationHeaderWithCredentials()
    {
        HttpResponse response = EvaluateRequest(BuildIsolatedPolicy(), "http://localhost:3000");

        Assert.Equal("http://localhost:3000", response.Headers.AccessControlAllowOrigin.ToString());
        Assert.Equal("true", response.Headers.AccessControlAllowCredentials.ToString());
        string[] exposed = response.Headers.AccessControlExposeHeaders.ToString()
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("X-Has-More", exposed);
        Assert.Contains("ETag", exposed);
        Assert.Contains("Location", exposed);
    }

    [Fact]
    public void DisallowedOriginActualResponse_ReceivesNoCorsHeaders()
    {
        HttpResponse response = EvaluateRequest(BuildIsolatedPolicy(), "https://attacker.example");

        Assert.False(response.Headers.ContainsKey(HeaderNames.AccessControlAllowOrigin));
        Assert.False(response.Headers.ContainsKey(HeaderNames.AccessControlAllowCredentials));
        Assert.False(response.Headers.ContainsKey(HeaderNames.AccessControlExposeHeaders));
    }

    private static async Task<CorsPolicy> GetDefaultPolicyAsync()
    {
        var services = new ServiceCollection();
        services.AddPrintFarmerCors();
        await using ServiceProvider provider = services.BuildServiceProvider();
        return Assert.IsType<CorsPolicy>(provider.GetRequiredService<IOptions<CorsOptions>>().Value.GetPolicy("Default"));
    }

    // Uses fixed origin configuration so ambient ALLOWED_ORIGINS / CORS__AllowedOrigins /
    // ALLOW_LOCAL_NETWORK values in a developer or CI environment cannot change the outcome.
    private static CorsPolicy BuildIsolatedPolicy()
    {
        var builder = new CorsPolicyBuilder();
        CorsStartup.ConfigureDefaultPolicy(builder, ConfiguredOrigins, allowLocalNetwork: false);
        return builder.Build();
    }

    private static HttpResponse EvaluateRequest(CorsPolicy policy, string origin, bool preflight = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCors();
        using ServiceProvider provider = services.BuildServiceProvider();
        ICorsService corsService = provider.GetRequiredService<ICorsService>();

        var context = new DefaultHttpContext();
        context.Request.Method = preflight ? HttpMethods.Options : HttpMethods.Get;
        context.Request.Headers.Origin = origin;
        if (preflight)
        {
            context.Request.Headers.AccessControlRequestMethod = "POST";
            context.Request.Headers.AccessControlRequestHeaders = "authorization,if-match,x-queue-only";
        }
        CorsResult result = corsService.EvaluatePolicy(context, policy);
        corsService.ApplyResult(result, context.Response);
        return context.Response;
    }

    [Fact]
    public void ConfiguredOrigin_IsAllowed_RegardlessOfLocalNetworkFlag()
    {
        Assert.True(CorsStartup.IsOriginAllowed("http://localhost:3000", ConfiguredOrigins, allowLocalNetwork: false));
        Assert.True(CorsStartup.IsOriginAllowed("http://localhost:3000", ConfiguredOrigins, allowLocalNetwork: true));
    }

    [Fact]
    public void RandomExternalOrigin_IsRejected_WhenLocalNetworkDisabled()
    {
        Assert.False(CorsStartup.IsOriginAllowed("https://not-configured.example", ConfiguredOrigins, allowLocalNetwork: false));
    }

    [Fact]
    public void RandomExternalOrigin_IsRejected_EvenWhenLocalNetworkEnabled()
    {
        // This is the core regression check for #1254: ALLOW_LOCAL_NETWORK=true must never
        // reflect an arbitrary, non-local origin back as allowed.
        Assert.False(CorsStartup.IsOriginAllowed("https://not-configured.example", ConfiguredOrigins, allowLocalNetwork: true));
        Assert.False(CorsStartup.IsOriginAllowed("https://attacker.example", ConfiguredOrigins, allowLocalNetwork: true));
    }

    [Fact]
    public void PublicIpOrigin_IsRejected_EvenWhenLocalNetworkEnabled()
    {
        Assert.False(CorsStartup.IsOriginAllowed("http://8.8.8.8:3000", ConfiguredOrigins, allowLocalNetwork: true));
    }

    [Theory]
    [InlineData("http://192.168.1.50:3000")]
    [InlineData("http://10.0.0.5:3000")]
    [InlineData("http://172.16.4.1:3000")]
    [InlineData("http://127.0.0.1:3000")]
    [InlineData("http://localhost:5173")]
    public void LocalNetworkOrigin_IsAllowed_WhenLocalNetworkEnabled(string origin)
    {
        Assert.True(CorsStartup.IsOriginAllowed(origin, ConfiguredOrigins, allowLocalNetwork: true));
    }

    [Theory]
    [InlineData("http://192.168.1.50:3000")]
    [InlineData("http://127.0.0.1:3000")]
    public void LocalNetworkOrigin_IsRejected_WhenLocalNetworkDisabled(string origin)
    {
        Assert.False(CorsStartup.IsOriginAllowed(origin, ConfiguredOrigins, allowLocalNetwork: false));
    }

    [Fact]
    public void MalformedOrigin_IsRejected_WhenLocalNetworkEnabled()
    {
        Assert.False(CorsStartup.IsOriginAllowed("not-a-uri", ConfiguredOrigins, allowLocalNetwork: true));
    }

    [Fact]
    public void UnresolvableLocalHostnameOrigin_IsRejected_WhenLocalNetworkEnabled()
    {
        // A ".local" hostname that cannot be resolved must fail closed rather than being allowed.
        Assert.False(CorsStartup.IsOriginAllowed(
            "http://this-host-does-not-exist.local:3000",
            ConfiguredOrigins,
            allowLocalNetwork: true));
    }

    [Fact]
    public void PublicHostnameOrigin_IsRejected_WhenLocalNetworkEnabled()
    {
        // example.com is a public, non-".local" hostname, so it must never be treated as
        // local-network — this is rejected outright without attempting DNS resolution.
        Assert.False(CorsStartup.IsOriginAllowed("https://example.com", ConfiguredOrigins, allowLocalNetwork: true));
    }

    [Theory]
    [InlineData("http://127.0.0.1.sslip.io:3000")]
    [InlineData("http://127-0-0-1.nip.io:3000")]
    public void DnsRebindingStyleHostname_IsRejected_EvenWhenLocalNetworkEnabled(string origin)
    {
        // Public "DNS rebinding" wildcard services let anyone register an ordinary internet
        // domain that resolves to a private/loopback address. Trusting DNS resolution for
        // arbitrary hostnames would let an attacker-controlled page pass this check, so only
        // the reserved ".local" mDNS TLD (RFC 6762, not delegable in public DNS) is resolved —
        // these non-".local" hostnames must be rejected without ever attempting resolution.
        Assert.False(CorsStartup.IsOriginAllowed(origin, ConfiguredOrigins, allowLocalNetwork: true));
    }
}
