using System.Net;
using System.Security.Cryptography;
using System.Text;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Dtos.DataManagement;
using Farm.Infrastructure.Services.DataManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.DataManagement;

/// <summary>
/// Older app versions hard-code catalog-manifest.yaml, so current versions must read and save only the
/// v2 manifest; otherwise they fall back onto the legacy channel and stop receiving content (issue #4044).
/// </summary>
public sealed class CatalogUpdateServiceManifestChannelTests : IDisposable
{
    private const string BaseUrl = "https://catalog.test/seed/";
    private const string LegacyManifestName = "catalog-manifest.yaml";
    private const string CurrentManifestName = "catalog-manifest.v2.yaml";

    private const string LocalLegacyManifest = """
        version: "1"
        files:
          nozzles:
            path: "legacy/v1/components/nozzles.yaml"
            sha256: "remote-hash"
        """;

    private const string LocalCurrentManifest = """
        version: "2"
        files:
          nozzles:
            path: "components/nozzles.yaml"
            sha256: "local-hash"
        """;

    private const string RemoteNozzles = "- name: Diamondback\n  nozzleType: Diamond\n";

    // Apply verifies downloaded bytes against the manifest it applies, so the remote hash must be real.
    private static readonly string RemoteCurrentManifest = $$"""
        version: "3"
        files:
          nozzles:
            path: "components/nozzles.yaml"
            sha256: "{{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(RemoteNozzles)))}}"
        """;

    private readonly string _seedDirectory = Path.Join(Path.GetTempPath(), $"catalog-channel-{Guid.NewGuid():N}");
    private readonly AppDbContext _context;
    private readonly RecordingHandler _handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [BaseUrl + CurrentManifestName] = RemoteCurrentManifest,
        [BaseUrl + "components/nozzles.yaml"] = RemoteNozzles,
    });

    private readonly CatalogUpdateService _service;

    public CatalogUpdateServiceManifestChannelTests()
    {
        Directory.CreateDirectory(_seedDirectory);
        File.WriteAllText(Path.Join(_seedDirectory, LegacyManifestName), LocalLegacyManifest);
        File.WriteAllText(Path.Join(_seedDirectory, CurrentManifestName), LocalCurrentManifest);

        _context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"CatalogChannel_{Guid.NewGuid()}")
            .Options);

        Mock<IHttpClientFactory> httpClientFactory = new();
        httpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_handler, disposeHandler: false));

        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SeedData:Path"] = _seedDirectory,
                ["CatalogUpdate:GitHubBaseUrl"] = BaseUrl,
            })
            .Build();

        _service = new CatalogUpdateService(
            _context,
            Mock.Of<IDataSeedService>(),
            httpClientFactory.Object,
            NullLogger<CatalogUpdateService>.Instance,
            configuration);
    }

    public void Dispose()
    {
        _context.Dispose();
        _handler.Dispose();
        Directory.Delete(_seedDirectory, recursive: true);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_ComparesTheV2ManifestsOnly()
    {
        CatalogUpdateCheckResult result = await _service.CheckForUpdatesAsync();

        result.Error.Should().BeNull();
        _handler.RequestedUrls.Should().Equal(BaseUrl + CurrentManifestName);
        result.AvailableVersion.Should().Be("3");
        result.ChangedFiles.Should().ContainSingle(change => change.FileName == "nozzles" && change.ChangeType == "Modified");
    }

    [Fact]
    public async Task ApplyUpdatesAsync_SavesLiveFileAndV2ManifestAndLeavesLegacyManifestUntouched()
    {
        CatalogUpdateApplyResult result = await _service.ApplyUpdatesAsync();

        result.Error.Should().BeNull();
        result.Success.Should().BeTrue();
        File.ReadAllText(Path.Join(_seedDirectory, "components", "nozzles.yaml")).Should().Be(RemoteNozzles);
        File.ReadAllText(Path.Join(_seedDirectory, CurrentManifestName)).Should().Be(RemoteCurrentManifest);
        File.ReadAllText(Path.Join(_seedDirectory, LegacyManifestName)).Should().Be(LocalLegacyManifest);
        _handler.RequestedUrls.Should().NotContain(url => url.EndsWith(LegacyManifestName, StringComparison.Ordinal));
    }

    private sealed class RecordingHandler(IReadOnlyDictionary<string, string> responses) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.AbsoluteUri;
            RequestedUrls.Add(url);

            return Task.FromResult(responses.TryGetValue(url, out string? body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
