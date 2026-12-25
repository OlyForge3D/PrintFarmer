using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Dtos.DataManagement;
using Farm.Infrastructure.Services.DataManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.DataManagement;

/// <summary>
/// A seed directory persisted from an older app version only has the legacy catalog-manifest.yaml. The first
/// v2 update must compare against it instead of replacing every file, and must keep local edits (issue #4363).
/// Kept edits must stay protected on every later v2 update too (issue #4373), and an interrupted apply must
/// not turn the updater's own writes into apparent local edits (VSQ-4350-10), and updaters sharing one seed
/// directory must never interleave their writes.
/// </summary>
public sealed class CatalogUpdateServiceLegacyBaselineTests : IDisposable
{
    private const string BaseUrl = "https://catalog.test/seed/";
    private const string LegacyManifestName = "catalog-manifest.yaml";
    private const string CurrentManifestName = "catalog-manifest.v2.yaml";
    private const string UpdaterWritesName = ".catalog-update-writes.json";
    private const string ApplyLockName = ".catalog-update.lock";

    private const string PublishedPrinterModels = "- name: Published Printer\n";
    private const string CustomPrinterModels = "- name: Published Printer\n- name: My Custom Printer\n";
    private const string PublishedNozzlesOld = "- name: Old Nozzle\n  nozzleType: Brass\n";
    private const string PublishedNozzlesNew = "- name: Diamondback\n  nozzleType: Diamond\n";
    private const string PublishedHotendsOld = "- name: Old Hotend\n";
    private const string PublishedHotendsNew = "- name: New Hotend\n";
    private const string CustomHotends = "- name: Old Hotend\n- name: My Hotend\n";
    private const string CustomExtras = "- name: My v1-only extra\n";
    private const string CustomToolheads = "- name: My Toolhead\n";
    private const string PublishedToolheads = "- name: Published Toolhead\n";

    private readonly string _seedDirectory = Path.Join(Path.GetTempPath(), $"catalog-legacy-{Guid.NewGuid():N}");
    private readonly string _databaseName = $"CatalogLegacy_{Guid.NewGuid()}";
    private readonly Mock<IDataSeedService> _seedService = new();
    private readonly AppDbContext _context;

    public CatalogUpdateServiceLegacyBaselineTests()
    {
        Directory.CreateDirectory(_seedDirectory);
        _context = new AppDbContext(DatabaseOptions(_databaseName));
    }

    public void Dispose()
    {
        _context.Dispose();
        Directory.Delete(_seedDirectory, recursive: true);
    }

    [Fact]
    public async Task ApplyUpdatesAsync_FromLegacyOnlyDirectory_UpdatesOnlyUnmodifiedChangedFiles()
    {
        WriteLocal("printer-models.yaml", CustomPrinterModels);
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        // A representation-only edit (BOM + CRLF) is still a local edit and must survive byte for byte.
        WriteLocalBytes("components/hotends.yaml", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(CustomHotends.Replace("\n", "\r\n", StringComparison.Ordinal))]);
        WriteLocal("extras/v1-only.yaml", CustomExtras);
        WriteLocal("components/extra/toolheads.yaml", CustomToolheads);
        string legacyManifest = Manifest(
            "1",
            ("printer-models", "printer-models.yaml", PublishedPrinterModels),
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld),
            ("extras", "extras/v1-only.yaml", "- name: Published extra\n"));
        WriteLocal(LegacyManifestName, legacyManifest);

        string remoteManifest = Manifest(
            "2",
            ("printer-models", "printer-models.yaml", PublishedPrinterModels),
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew),
            ("hotends", "components/hotends.yaml", PublishedHotendsNew),
            ("toolheads", "components/extra/toolheads.yaml", PublishedToolheads));
        using RecordingHandler handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = remoteManifest,
            [BaseUrl + "printer-models.yaml"] = PublishedPrinterModels,
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
            [BaseUrl + "components/hotends.yaml"] = PublishedHotendsNew,
            [BaseUrl + "components/extra/toolheads.yaml"] = PublishedToolheads,
        });
        CatalogUpdateService service = CreateService(handler);
        Dictionary<string, byte[]> preserved = SnapshotBytes(
            "printer-models.yaml",
            "components/hotends.yaml",
            "extras/v1-only.yaml",
            "components/extra/toolheads.yaml",
            LegacyManifestName);

        CatalogUpdateCheckResult check = await service.CheckForUpdatesAsync();
        CatalogUpdateApplyResult apply = await service.ApplyUpdatesAsync();

        check.Error.Should().BeNull();
        // Kept local edits (printer-models, hotends, the unvouched toolheads file) are not reported as changes.
        check.ChangedFiles.Select(change => (change.FileName, change.ChangeType)).Should().BeEquivalentTo(
            [("nozzles", "Modified"), ("extras", "Removed")]);
        check.UpdateAvailable.Should().BeTrue();

        apply.Error.Should().BeNull();
        apply.Success.Should().BeTrue();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);
        AssertBytesUnchanged(preserved);
        ReadLocal(CurrentManifestName).Should().Be(remoteManifest);
        handler.RequestedUrls.Should().NotContain(BaseUrl + "printer-models.yaml");
        handler.RequestedUrls.Should().NotContain(url => url.EndsWith(LegacyManifestName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ApplyUpdatesAsync_FromLegacyOnlyDirectoryWithNoChanges_AdoptsV2ManifestWithoutTouchingFiles()
    {
        WriteLocal("printer-models.yaml", CustomPrinterModels);
        string legacyManifest = Manifest("1", ("printer-models", "printer-models.yaml", PublishedPrinterModels));
        WriteLocal(LegacyManifestName, legacyManifest);
        string remoteManifest = Manifest("2", ("printer-models", "printer-models.yaml", PublishedPrinterModels));
        using RecordingHandler handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = remoteManifest,
        });
        Dictionary<string, byte[]> preserved = SnapshotBytes("printer-models.yaml", LegacyManifestName);

        CatalogUpdateApplyResult apply = await CreateService(handler).ApplyUpdatesAsync();

        apply.Error.Should().BeNull();
        apply.Success.Should().BeTrue();
        AssertBytesUnchanged(preserved);
        ReadLocal(CurrentManifestName).Should().Be(remoteManifest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyUpdatesAsync_LegacyBaselinePointingAtFrozenCopy_VouchesForLiveFileOnlyWhenUnedited(bool editedLocally)
    {
        // An old client that synced the legacy manifest after #4361 records nozzles at its frozen legacy/v1/ path.
        string liveNozzles = editedLocally ? PublishedNozzlesOld + "- name: My Nozzle\n" : PublishedNozzlesOld;
        WriteLocal("components/nozzles.yaml", liveNozzles);
        WriteLocal("legacy/v1/components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal(LegacyManifestName, Manifest("1", ("nozzles", "legacy/v1/components/nozzles.yaml", PublishedNozzlesOld)));
        string remoteManifest = Manifest("2", ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew));
        using RecordingHandler handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = remoteManifest,
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        });
        Dictionary<string, byte[]> before = SnapshotBytes("components/nozzles.yaml");

        CatalogUpdateApplyResult apply = await CreateService(handler).ApplyUpdatesAsync();

        apply.Error.Should().BeNull();
        apply.Success.Should().BeTrue();
        if (editedLocally)
        {
            AssertBytesUnchanged(before);
        }
        else
        {
            ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);
        }

        ReadLocal(CurrentManifestName).Should().Be(remoteManifest);
    }

    [Fact]
    public async Task ApplyUpdatesAsync_WithNoLocalManifest_DownloadsOnlyAbsentOrEquivalentFiles()
    {
        WriteLocal("printer-models.yaml", CustomPrinterModels);
        // Same content as published, CRLF line endings: LF-normalized hashing treats it as equivalent.
        WriteLocal("components/hotends.yaml", PublishedHotendsNew.Replace("\n", "\r\n", StringComparison.Ordinal));
        string remoteManifest = Manifest(
            "2",
            ("printer-models", "printer-models.yaml", PublishedPrinterModels),
            ("hotends", "components/hotends.yaml", PublishedHotendsNew),
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew));
        using RecordingHandler handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = remoteManifest,
            [BaseUrl + "printer-models.yaml"] = PublishedPrinterModels,
            [BaseUrl + "components/hotends.yaml"] = PublishedHotendsNew,
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        });
        Dictionary<string, byte[]> preserved = SnapshotBytes("printer-models.yaml", "components/hotends.yaml");

        CatalogUpdateApplyResult apply = await CreateService(handler).ApplyUpdatesAsync();

        apply.Error.Should().BeNull();
        apply.Success.Should().BeTrue();

        // The CRLF copy already matches the published hash, so it is converged and left byte for byte.
        AssertBytesUnchanged(preserved);
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);
        ReadLocal(CurrentManifestName).Should().Be(remoteManifest);
        handler.RequestedUrls.Should().NotContain(BaseUrl + "printer-models.yaml");
        handler.RequestedUrls.Should().NotContain(BaseUrl + "components/hotends.yaml");
    }

    [Fact]
    public async Task ApplyUpdatesAsync_SuccessiveUpdatesAfterLegacyAdoption_KeepPreservedEditsAndUpdateUneditedFiles()
    {
        const string publishedHotendsV3 = "- name: Newest Hotend\n";
        const string publishedNozzlesV3 = "- name: Diamondback\n  nozzleType: Diamond\n- name: Ruby\n  nozzleType: Ruby\n";
        WriteLocalBytes("components/hotends.yaml", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(CustomHotends.Replace("\n", "\r\n", StringComparison.Ordinal))]);
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal(LegacyManifestName, Manifest(
            "1",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld)));
        Dictionary<string, byte[]> preserved = SnapshotBytes("components/hotends.yaml");

        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest(
                "2",
                ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew),
                ("hotends", "components/hotends.yaml", PublishedHotendsNew)),
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
            [BaseUrl + "components/hotends.yaml"] = PublishedHotendsNew,
        };
        using RecordingHandler handler = new(responses);
        CatalogUpdateService service = CreateService(handler);

        CatalogUpdateApplyResult first = await service.ApplyUpdatesAsync();

        first.Error.Should().BeNull();
        AssertBytesUnchanged(preserved);
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);

        // A later release changes both files again and adds one this directory has never had.
        string v3Manifest = Manifest(
            "3",
            ("nozzles", "components/nozzles.yaml", publishedNozzlesV3),
            ("hotends", "components/hotends.yaml", publishedHotendsV3),
            ("toolheads", "components/extra/toolheads.yaml", PublishedToolheads));
        responses[BaseUrl + CurrentManifestName] = v3Manifest;
        responses[BaseUrl + "components/nozzles.yaml"] = publishedNozzlesV3;
        responses[BaseUrl + "components/hotends.yaml"] = publishedHotendsV3;
        responses[BaseUrl + "components/extra/toolheads.yaml"] = PublishedToolheads;

        CatalogUpdateApplyResult second = await service.ApplyUpdatesAsync();

        second.Error.Should().BeNull();
        second.Success.Should().BeTrue();
        AssertBytesUnchanged(preserved);
        ReadLocal("components/nozzles.yaml").Should().Be(publishedNozzlesV3, "an unedited file still updates");
        ReadLocal("components/extra/toolheads.yaml").Should().Be(PublishedToolheads, "a missing file is still downloaded");
        ReadLocal(CurrentManifestName).Should().Be(v3Manifest);
        handler.RequestedUrls.Should().NotContain(BaseUrl + "components/hotends.yaml");
    }

    [Fact]
    public async Task ApplyUpdatesAsync_ExistingV2DirectoryWithDivergentBytes_KeepsEditAndUpdatesControls()
    {
        WriteLocal("components/hotends.yaml", CustomHotends);
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal(CurrentManifestName, Manifest(
            "2",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld)));
        Dictionary<string, byte[]> preserved = SnapshotBytes("components/hotends.yaml");
        string remoteManifest = Manifest(
            "3",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew),
            ("hotends", "components/hotends.yaml", PublishedHotendsNew),
            ("toolheads", "components/extra/toolheads.yaml", PublishedToolheads));
        using RecordingHandler handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = remoteManifest,
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
            [BaseUrl + "components/hotends.yaml"] = PublishedHotendsNew,
            [BaseUrl + "components/extra/toolheads.yaml"] = PublishedToolheads,
        });

        CatalogUpdateApplyResult apply = await CreateService(handler).ApplyUpdatesAsync();

        apply.Error.Should().BeNull();
        apply.Success.Should().BeTrue();
        AssertBytesUnchanged(preserved);
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew, "it still matches the v2 baseline");
        ReadLocal("components/extra/toolheads.yaml").Should().Be(PublishedToolheads);
        ReadLocal(CurrentManifestName).Should().Be(remoteManifest);
        handler.RequestedUrls.Should().NotContain(BaseUrl + "components/hotends.yaml");
    }

    [Fact]
    public async Task ApplyUpdatesAsync_DeletedKeptFile_IsRestoredWithoutAnUpstreamChange()
    {
        WriteLocal("components/hotends.yaml", CustomHotends);
        WriteLocal(LegacyManifestName, Manifest("1", ("hotends", "components/hotends.yaml", PublishedHotendsOld)));
        string remoteManifest = Manifest("2", ("hotends", "components/hotends.yaml", PublishedHotendsNew));
        using RecordingHandler handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = remoteManifest,
            [BaseUrl + "components/hotends.yaml"] = PublishedHotendsNew,
        });
        CatalogUpdateService service = CreateService(handler);

        (await service.ApplyUpdatesAsync()).Error.Should().BeNull();
        ReadLocal("components/hotends.yaml").Should().Be(CustomHotends);
        (await service.CheckForUpdatesAsync()).UpdateAvailable.Should().BeFalse();

        // The operator opts into the published version by deleting the kept file.
        File.Delete(Path.Join(_seedDirectory, "components", "hotends.yaml"));
        CatalogUpdateCheckResult check = await service.CheckForUpdatesAsync();
        CatalogUpdateApplyResult apply = await service.ApplyUpdatesAsync();

        check.ChangedFiles.Select(change => (change.FileName, change.ChangeType)).Should().Equal(("hotends", "New"));
        apply.Error.Should().BeNull();
        apply.Success.Should().BeTrue();
        ReadLocal("components/hotends.yaml").Should().Be(PublishedHotendsNew);
    }

    [Fact]
    public async Task ApplyUpdatesAsync_PublishedFileWithBom_IsSavedVerbatimAndStillUpdatesLater()
    {
        const string publishedWithBom = "\uFEFF- name: BOM Hotend\n";
        WriteLocal("components/hotends.yaml", PublishedHotendsOld);
        WriteLocal(CurrentManifestName, Manifest("1", ("hotends", "components/hotends.yaml", PublishedHotendsOld)));
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest("2", ("hotends", "components/hotends.yaml", publishedWithBom)),
            [BaseUrl + "components/hotends.yaml"] = publishedWithBom,
        };
        using RecordingHandler handler = new(responses);
        CatalogUpdateService service = CreateService(handler);

        (await service.ApplyUpdatesAsync()).Error.Should().BeNull();
        File.ReadAllBytes(Path.Join(_seedDirectory, "components", "hotends.yaml"))
            .Should().Equal(Encoding.UTF8.GetBytes(publishedWithBom), "the manifest hash covers the published bytes");

        responses[BaseUrl + CurrentManifestName] = Manifest("3", ("hotends", "components/hotends.yaml", PublishedHotendsNew));
        responses[BaseUrl + "components/hotends.yaml"] = PublishedHotendsNew;
        CatalogUpdateApplyResult second = await service.ApplyUpdatesAsync();

        second.Error.Should().BeNull();
        ReadLocal("components/hotends.yaml").Should().Be(PublishedHotendsNew, "an unedited downloaded file is not a local edit");
    }

    [Fact]
    public async Task ApplyUpdatesAsync_InterruptedApplyThenNewerManifest_ConvergesAndKeepsLocalEdits()
    {
        const string publishedNozzlesV3 = "- name: Diamondback v3\n  nozzleType: Diamond\n";
        const string publishedPrinterModelsV3 = "- name: Published Printer v3\n";
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal("components/hotends.yaml", PublishedHotendsOld);
        WriteLocal("printer-models.yaml", CustomPrinterModels);
        WriteLocal(CurrentManifestName, Manifest(
            "1",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld),
            ("printer-models", "printer-models.yaml", PublishedPrinterModels)));

        // v2 writes nozzles, then the hotends download fails, leaving the v1 manifest in place.
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest(
                "2",
                ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew),
                ("hotends", "components/hotends.yaml", PublishedHotendsNew),
                ("printer-models", "printer-models.yaml", PublishedPrinterModels)),
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        };
        using RecordingHandler handler = new(responses);
        CatalogUpdateService service = CreateService(handler);
        Dictionary<string, byte[]> preserved = SnapshotBytes("printer-models.yaml");

        CatalogUpdateApplyResult interrupted = await service.ApplyUpdatesAsync();

        interrupted.Success.Should().BeFalse();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew, "the interrupted apply wrote nozzles first");
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeTrue("the interrupted apply recorded its write");

        string v3Manifest = Manifest(
            "3",
            ("nozzles", "components/nozzles.yaml", publishedNozzlesV3),
            ("hotends", "components/hotends.yaml", PublishedHotendsNew),
            ("printer-models", "printer-models.yaml", publishedPrinterModelsV3));
        responses[BaseUrl + CurrentManifestName] = v3Manifest;
        responses[BaseUrl + "components/nozzles.yaml"] = publishedNozzlesV3;
        responses[BaseUrl + "components/hotends.yaml"] = PublishedHotendsNew;
        responses[BaseUrl + "printer-models.yaml"] = publishedPrinterModelsV3;

        CatalogUpdateApplyResult recovered = await service.ApplyUpdatesAsync();

        recovered.Error.Should().BeNull();
        recovered.Success.Should().BeTrue();
        ReadLocal("components/nozzles.yaml").Should().Be(publishedNozzlesV3, "the updater's own earlier bytes are not a local edit");
        ReadLocal("components/hotends.yaml").Should().Be(PublishedHotendsNew);
        AssertBytesUnchanged(preserved);
        handler.RequestedUrls.Should().NotContain(BaseUrl + "printer-models.yaml");
        ReadLocal(CurrentManifestName).Should().Be(v3Manifest);
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse("the saved manifest now vouches for every write");
    }

    [Theory]
    [InlineData(UpdaterWritesName, 2)]
    [InlineData("hotends.yaml", 1)]
    public async Task ApplyUpdatesAsync_InterruptedPersistenceWrite_LeavesCompleteFilesAndConverges(string failingFile, int occurrence)
    {
        const string publishedNozzlesV3 = "- name: Diamondback v3\n  nozzleType: Diamond\n";
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal("components/hotends.yaml", PublishedHotendsOld);
        WriteLocal("printer-models.yaml", CustomPrinterModels);
        WriteLocal(CurrentManifestName, Manifest(
            "1",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld),
            ("printer-models", "printer-models.yaml", PublishedPrinterModels)));
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest(
                "2",
                ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew),
                ("hotends", "components/hotends.yaml", PublishedHotendsNew),
                ("printer-models", "printer-models.yaml", PublishedPrinterModels)),
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
            [BaseUrl + "components/hotends.yaml"] = PublishedHotendsNew,
        };
        using RecordingHandler handler = new(responses);

        // Fails the replace step once, after the nozzles write: either the next journal update or the hotends file.
        FaultingCatalogUpdateService service = CreateFaultingService(handler, failingFile, occurrence);
        Dictionary<string, byte[]> preserved = SnapshotBytes("printer-models.yaml", "components/hotends.yaml");

        CatalogUpdateApplyResult interrupted = await service.ApplyUpdatesAsync();

        interrupted.Success.Should().BeFalse();
        service.Faulted.Should().BeTrue();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);
        AssertBytesUnchanged(preserved);
        Directory.EnumerateFiles(_seedDirectory, "*.tmp", SearchOption.AllDirectories).Should().BeEmpty();

        string v3Manifest = Manifest(
            "3",
            ("nozzles", "components/nozzles.yaml", publishedNozzlesV3),
            ("hotends", "components/hotends.yaml", PublishedHotendsNew),
            ("printer-models", "printer-models.yaml", PublishedPrinterModels));
        responses[BaseUrl + CurrentManifestName] = v3Manifest;
        responses[BaseUrl + "components/nozzles.yaml"] = publishedNozzlesV3;
        preserved = SnapshotBytes("printer-models.yaml");

        CatalogUpdateApplyResult recovered = await service.ApplyUpdatesAsync();

        recovered.Error.Should().BeNull();
        ReadLocal("components/nozzles.yaml").Should().Be(publishedNozzlesV3, "the journal still vouches for the earlier write");
        ReadLocal("components/hotends.yaml").Should().Be(PublishedHotendsNew);
        AssertBytesUnchanged(preserved);
        ReadLocal(CurrentManifestName).Should().Be(v3Manifest);
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse();
    }

    private FaultingCatalogUpdateService CreateFaultingService(RecordingHandler handler, string failingFile, int occurrence) =>
        new(_context, _seedService.Object, CreateHttpClientFactory(handler), CreateConfiguration(), failingFile, occurrence);

    private sealed class FaultingCatalogUpdateService(
        AppDbContext context,
        IDataSeedService seedService,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        string failingFile,
        int occurrence)
        : CatalogUpdateService(context, seedService, httpClientFactory, NullLogger<CatalogUpdateService>.Instance, configuration)
    {
        private int _matches;

        public bool Faulted { get; private set; }

        protected override Task ReplaceFileAsync(string tempPath, string destinationPath)
        {
            if (Path.GetFileName(destinationPath) == failingFile && ++_matches == occurrence)
            {
                Faulted = true;
                throw new IOException("Simulated interruption before the replace");
            }

            return base.ReplaceFileAsync(tempPath, destinationPath);
        }
    }

    [Fact]
    public async Task ApplyUpdatesAsync_InterruptedApplyFileEditedBeforeRetry_IsKept()
    {
        const string publishedNozzlesV3 = "- name: Diamondback v3\n  nozzleType: Diamond\n";
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal(CurrentManifestName, Manifest(
            "1",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld)));
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest(
                "2",
                ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew),
                ("hotends", "components/hotends.yaml", PublishedHotendsNew)),
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        };
        using RecordingHandler handler = new(responses);
        CatalogUpdateService service = CreateService(handler);
        (await service.ApplyUpdatesAsync()).Success.Should().BeFalse();

        // The operator edits the file the interrupted apply wrote.
        WriteLocal("components/nozzles.yaml", PublishedNozzlesNew + "- name: My Nozzle\n");
        Dictionary<string, byte[]> preserved = SnapshotBytes("components/nozzles.yaml");
        responses[BaseUrl + CurrentManifestName] = Manifest(
            "3",
            ("nozzles", "components/nozzles.yaml", publishedNozzlesV3),
            ("hotends", "components/hotends.yaml", PublishedHotendsNew));
        responses[BaseUrl + "components/nozzles.yaml"] = publishedNozzlesV3;
        responses[BaseUrl + "components/hotends.yaml"] = PublishedHotendsNew;

        CatalogUpdateApplyResult recovered = await service.ApplyUpdatesAsync();

        recovered.Error.Should().BeNull();
        AssertBytesUnchanged(preserved);
        ReadLocal("components/hotends.yaml").Should().Be(PublishedHotendsNew);
    }

    [Fact]
    public async Task ApplyUpdatesAsync_SameFileInterruptedTwice_KeepsEveryJournaledHashAndConverges()
    {
        const string publishedNozzlesV3 = "- name: Diamondback v3\n  nozzleType: Diamond\n";
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal("components/hotends.yaml", PublishedHotendsOld);
        WriteLocal(CurrentManifestName, Manifest(
            "1",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld)));

        // First interruption: v2 writes nozzles, then the hotends download fails.
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest(
                "2",
                ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew),
                ("hotends", "components/hotends.yaml", PublishedHotendsNew)),
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        };
        using RecordingHandler handler = new(responses);
        (await CreateService(handler).ApplyUpdatesAsync()).Success.Should().BeFalse();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);

        // Second interruption: v3 journals the new nozzles hash, then the nozzles replace fails, so the file
        // still holds the first interruption's bytes.
        string v3Manifest = Manifest(
            "3",
            ("nozzles", "components/nozzles.yaml", publishedNozzlesV3),
            ("hotends", "components/hotends.yaml", PublishedHotendsNew));
        responses[BaseUrl + CurrentManifestName] = v3Manifest;
        responses[BaseUrl + "components/nozzles.yaml"] = publishedNozzlesV3;
        responses[BaseUrl + "components/hotends.yaml"] = PublishedHotendsNew;
        FaultingCatalogUpdateService faulting = CreateFaultingService(handler, "nozzles.yaml", 1);
        (await faulting.ApplyUpdatesAsync()).Success.Should().BeFalse();
        faulting.Faulted.Should().BeTrue();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);

        CatalogUpdateApplyResult recovered = await CreateService(handler).ApplyUpdatesAsync();

        recovered.Error.Should().BeNull();
        ReadLocal("components/nozzles.yaml").Should().Be(publishedNozzlesV3, "the first interruption's hash is still journaled");
        ReadLocal("components/hotends.yaml").Should().Be(PublishedHotendsNew);
        ReadLocal(CurrentManifestName).Should().Be(v3Manifest);
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse();
    }

    [Fact]
    public async Task ApplyUpdatesAsync_ManifestRevertsJournaledFileWithUnrelatedChange_RewritesItBeforeClearingJournal()
    {
        const string publishedToolheadsNew = "- name: Published Toolhead v2\n";
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal("components/hotends.yaml", PublishedHotendsOld);
        WriteLocal("components/toolheads.yaml", PublishedToolheads);
        WriteLocal(CurrentManifestName, Manifest(
            "1",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld),
            ("toolheads", "components/toolheads.yaml", PublishedToolheads)));

        // v2 writes nozzles, then the hotends download fails.
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest(
                "2",
                ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew),
                ("hotends", "components/hotends.yaml", PublishedHotendsNew),
                ("toolheads", "components/toolheads.yaml", PublishedToolheads)),
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        };
        using RecordingHandler handler = new(responses);
        CatalogUpdateService service = CreateService(handler);
        (await service.ApplyUpdatesAsync()).Success.Should().BeFalse();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);

        // v3 reverts nozzles and hotends to the local baseline and changes only toolheads.
        string v3Manifest = Manifest(
            "3",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld),
            ("toolheads", "components/toolheads.yaml", publishedToolheadsNew));
        responses[BaseUrl + CurrentManifestName] = v3Manifest;
        responses[BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesOld;
        responses[BaseUrl + "components/toolheads.yaml"] = publishedToolheadsNew;
        Dictionary<string, byte[]> untouched = SnapshotBytes("components/hotends.yaml");

        CatalogUpdateCheckResult check = await service.CheckForUpdatesAsync();
        check.ChangedFiles.Select(change => change.FileName).Should().BeEquivalentTo(["nozzles", "toolheads"]);

        CatalogUpdateApplyResult recovered = await service.ApplyUpdatesAsync();

        recovered.Error.Should().BeNull();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesOld, "journaled updater bytes must converge before recovery is cleared");
        ReadLocal("components/toolheads.yaml").Should().Be(publishedToolheadsNew);
        AssertBytesUnchanged(untouched);
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse();
    }

    [Fact]
    public async Task ApplyUpdatesAsync_JournaledFileRemovedThenReintroduced_StillConverges()
    {
        const string publishedNozzlesV4 = "- name: Diamondback v4\n  nozzleType: Diamond\n";
        const string publishedToolheadsNew = "- name: Published Toolhead v2\n";
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal("components/hotends.yaml", PublishedHotendsOld);
        WriteLocal("components/toolheads.yaml", PublishedToolheads);
        WriteLocal(CurrentManifestName, Manifest(
            "1",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld),
            ("toolheads", "components/toolheads.yaml", PublishedToolheads)));

        // v2 writes nozzles, then the hotends download fails.
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest(
                "2",
                ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew),
                ("hotends", "components/hotends.yaml", PublishedHotendsNew),
                ("toolheads", "components/toolheads.yaml", PublishedToolheads)),
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        };
        using RecordingHandler handler = new(responses);
        CatalogUpdateService service = CreateService(handler);
        (await service.ApplyUpdatesAsync()).Success.Should().BeFalse();

        // v3 drops nozzles and changes only toolheads. The unlisted nozzles file is left on disk.
        responses[BaseUrl + CurrentManifestName] = Manifest(
            "3",
            ("hotends", "components/hotends.yaml", PublishedHotendsOld),
            ("toolheads", "components/toolheads.yaml", publishedToolheadsNew));
        responses[BaseUrl + "components/toolheads.yaml"] = publishedToolheadsNew;
        (await service.ApplyUpdatesAsync()).Error.Should().BeNull();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeTrue("the unlisted file still holds journaled bytes");

        // v4 lists nozzles again.
        string v4Manifest = Manifest(
            "4",
            ("nozzles", "components/nozzles.yaml", publishedNozzlesV4),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld),
            ("toolheads", "components/toolheads.yaml", publishedToolheadsNew));
        responses[BaseUrl + CurrentManifestName] = v4Manifest;
        responses[BaseUrl + "components/nozzles.yaml"] = publishedNozzlesV4;

        CatalogUpdateApplyResult reintroduced = await service.ApplyUpdatesAsync();

        reintroduced.Error.Should().BeNull();
        ReadLocal("components/nozzles.yaml").Should().Be(publishedNozzlesV4, "the updater's own bytes are not a local edit");
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse();
    }

    [Fact]
    public async Task ApplyUpdatesAsync_JournalWithSingleHashPerFile_IsStillHonoured()
    {
        WriteLocal("components/nozzles.yaml", PublishedNozzlesNew);
        WriteLocal(CurrentManifestName, Manifest("1", ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld)));
        WriteLocal(UpdaterWritesName, $"{{\"components/nozzles.yaml\":\"{Sha256(PublishedNozzlesNew)}\"}}");
        const string publishedNozzlesV3 = "- name: Diamondback v3\n  nozzleType: Diamond\n";
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest("3", ("nozzles", "components/nozzles.yaml", publishedNozzlesV3)),
            [BaseUrl + "components/nozzles.yaml"] = publishedNozzlesV3,
        };
        using RecordingHandler handler = new(responses);

        CatalogUpdateApplyResult result = await CreateService(handler).ApplyUpdatesAsync();

        result.Error.Should().BeNull();
        ReadLocal("components/nozzles.yaml").Should().Be(publishedNozzlesV3);
    }

    [Fact]
    public async Task ApplyUpdatesAsync_FailureAfterManifestCommit_RetryReseedsAndOlderOperatorBytesSurvive()
    {
        // VSQ-4350-13: obsolete hashes are retired before the commit, and a failed apply is never reported applied.
        const string nozzlesV3 = "- name: Diamondback v3\n  nozzleType: Diamond\n";
        const string nozzlesV4 = "- name: Diamondback v4\n  nozzleType: Diamond\n";
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal("components/hotends.yaml", PublishedHotendsOld);
        WriteLocal(CurrentManifestName, Manifest(
            "1",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld)));

        // v2 writes nozzles, then the hotends download fails.
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest(
                "2",
                ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew),
                ("hotends", "components/hotends.yaml", PublishedHotendsNew)),
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        };
        using RecordingHandler handler = new(responses);
        (await CreateService(handler).ApplyUpdatesAsync()).Success.Should().BeFalse();

        // v3 converges both files and commits its manifest, then recording the version fails.
        string v3Manifest = Manifest(
            "3",
            ("nozzles", "components/nozzles.yaml", nozzlesV3),
            ("hotends", "components/hotends.yaml", PublishedHotendsNew));
        responses[BaseUrl + CurrentManifestName] = v3Manifest;
        responses[BaseUrl + "components/nozzles.yaml"] = nozzlesV3;
        responses[BaseUrl + "components/hotends.yaml"] = PublishedHotendsNew;
        using (FailingSaveAppDbContext failingContext = new(DatabaseOptions(_databaseName)))
        {
            CatalogUpdateApplyResult failed = await CreateService(handler, context: failingContext).ApplyUpdatesAsync();
            failed.Success.Should().BeFalse();
        }

        ReadLocal(CurrentManifestName).Should().Be(v3Manifest);
        (bool pendingCommit, Dictionary<string, string[]> writes) = ReadJournal();
        pendingCommit.Should().BeTrue();
        writes["components/nozzles.yaml"].Should().Equal([Sha256(nozzlesV3)], "the interrupted v2 hash is retired before the commit");

        // The retry has no file changes but still reseeds and records the version before it reports success.
        _seedService.Invocations.Clear();
        handler.RequestedUrls.Clear();
        CatalogUpdateApplyResult retried = await CreateService(handler).ApplyUpdatesAsync();

        retried.Error.Should().BeNull();
        retried.Success.Should().BeTrue();
        _seedService.Verify(seed => seed.SeedAllAsync(), Times.Once);
        handler.RequestedUrls.Should().Equal(BaseUrl + CurrentManifestName);
        _context.CatalogVersions.Select(version => version.Version).Should().Equal("3");
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse();
        (await CreateService(handler).CheckForUpdatesAsync()).UpdateAvailable.Should().BeFalse();

        // The operator restores the bytes the interrupted v2 apply once wrote; a later update keeps them.
        WriteLocal("components/nozzles.yaml", PublishedNozzlesNew);
        Dictionary<string, byte[]> preserved = SnapshotBytes("components/nozzles.yaml");
        responses[BaseUrl + CurrentManifestName] = Manifest(
            "4",
            ("nozzles", "components/nozzles.yaml", nozzlesV4),
            ("hotends", "components/hotends.yaml", PublishedHotendsNew));
        responses[BaseUrl + "components/nozzles.yaml"] = nozzlesV4;

        (await CreateService(handler).ApplyUpdatesAsync()).Error.Should().BeNull();

        AssertBytesUnchanged(preserved);
    }

    [Fact]
    public async Task ApplyUpdatesAsync_PublishedContentMovesDuringApply_CommitsOnlyTheSnapshotItVerified()
    {
        // VSQ-4350-14: downloads are verified against the one snapshot that is committed; it is never refetched.
        const string hotendsV3 = "- name: Hotend v3\n";
        string v1Manifest = Manifest(
            "1",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld));
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal("components/hotends.yaml", PublishedHotendsOld);
        WriteLocal(CurrentManifestName, v1Manifest);

        // The v2 manifest is fetched, but hotends has already moved on to v3 when it is downloaded.
        string v2Manifest = Manifest(
            "2",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew),
            ("hotends", "components/hotends.yaml", PublishedHotendsNew));
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = v2Manifest,
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
            [BaseUrl + "components/hotends.yaml"] = hotendsV3,
        };
        using RecordingHandler handler = new(responses);
        Dictionary<string, byte[]> hotendsBefore = SnapshotBytes("components/hotends.yaml");

        CatalogUpdateApplyResult aborted = await CreateService(handler).ApplyUpdatesAsync();

        aborted.Success.Should().BeFalse();
        aborted.Error.Should().Contain("components/hotends.yaml").And.Contain(Sha256(PublishedHotendsNew)).And.Contain(Sha256(hotendsV3));
        ReadLocal(CurrentManifestName).Should().Be(v1Manifest, "nothing is committed for a snapshot the disk does not match");
        AssertBytesUnchanged(hotendsBefore);
        ReadJournal().PendingCommit.Should().BeTrue();
        _context.CatalogVersions.Should().BeEmpty();

        // The retry applies v3. Upstream publishes v4 while it runs, but the committed manifest is the verified v3.
        string v3Manifest = Manifest(
            "3",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew),
            ("hotends", "components/hotends.yaml", hotendsV3));
        responses[BaseUrl + CurrentManifestName] = v3Manifest;
        handler.RequestedUrls.Clear();
        handler.OnRequest = url =>
        {
            if (url == BaseUrl + "components/hotends.yaml")
            {
                responses[BaseUrl + CurrentManifestName] = Manifest(
                    "4",
                    ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
                    ("hotends", "components/hotends.yaml", PublishedHotendsOld));
            }
        };

        CatalogUpdateApplyResult applied = await CreateService(handler).ApplyUpdatesAsync();

        applied.Error.Should().BeNull();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);
        ReadLocal("components/hotends.yaml").Should().Be(hotendsV3);
        ReadLocal(CurrentManifestName).Should().Be(v3Manifest);
        handler.RequestedUrls.Count(url => url == BaseUrl + CurrentManifestName).Should().Be(1);
        _context.CatalogVersions.Select(version => version.Version).Should().Equal("3");
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse();
    }

    [Fact]
    public async Task ApplyUpdatesAsync_FileEditedDuringItsDownload_IsKeptByteForByte()
    {
        // VSQ-4350-15: the file is re-read immediately before the replace, after the download.
        const string operatorNozzles = PublishedNozzlesOld + "- name: My Nozzle\n";
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal(CurrentManifestName, Manifest("1", ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld)));
        string v2Manifest = Manifest("2", ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew));
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = v2Manifest,
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        };
        using RecordingHandler handler = new(responses);
        handler.OnRequest = url =>
        {
            if (url == BaseUrl + "components/nozzles.yaml")
            {
                WriteLocal("components/nozzles.yaml", operatorNozzles);
            }
        };

        CatalogUpdateApplyResult result = await CreateService(handler).ApplyUpdatesAsync();

        result.Error.Should().BeNull();
        result.UpdatedCategories.Should().BeEmpty();
        ReadLocal("components/nozzles.yaml").Should().Be(operatorNozzles);
        ReadLocal(CurrentManifestName).Should().Be(v2Manifest);
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse("the unwritten hash is retired");
        Directory.EnumerateFiles(_seedDirectory, "*.tmp", SearchOption.AllDirectories).Should().BeEmpty();

        // The edit stays protected on later updates.
        handler.OnRequest = null;
        responses[BaseUrl + CurrentManifestName] = Manifest("3", ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld));
        responses[BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesOld;
        (await CreateService(handler).ApplyUpdatesAsync()).Error.Should().BeNull();
        ReadLocal("components/nozzles.yaml").Should().Be(operatorNozzles);
    }

    [Fact]
    public async Task ApplyUpdatesAsync_InterruptedWriteThenPathDropped_StillReseedsAndClearsPending()
    {
        // Seeding reads fixed paths, so an unseeded updater write must be reseeded even if the manifest drops it.
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal("components/hotends.yaml", PublishedHotendsOld);
        WriteLocal(CurrentManifestName, Manifest(
            "1",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld)));
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest(
                "2",
                ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew),
                ("hotends", "components/hotends.yaml", PublishedHotendsNew)),
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        };
        using RecordingHandler handler = new(responses);
        (await CreateService(handler).ApplyUpdatesAsync()).Success.Should().BeFalse();
        _seedService.Invocations.Clear();

        // v3 drops nozzles and leaves hotends unchanged, so this apply writes nothing itself.
        responses[BaseUrl + CurrentManifestName] = Manifest("3", ("hotends", "components/hotends.yaml", PublishedHotendsOld));

        CatalogUpdateApplyResult result = await CreateService(handler).ApplyUpdatesAsync();

        result.Error.Should().BeNull();
        _seedService.Verify(seed => seed.SeedAllAsync(), Times.Once);
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);
        (bool pendingCommit, Dictionary<string, string[]> writes) = ReadJournal();
        pendingCommit.Should().BeFalse();
        writes.Should().ContainKey("components/nozzles.yaml").WhoseValue.Should().Equal(Sha256(PublishedNozzlesNew));
        writes.Should().NotContainKey("components/hotends.yaml");
    }

    [Fact]
    public async Task ApplyUpdatesAsync_UnreadableJournal_GrantsNoTrustButStillReseeds()
    {
        // An earlier interrupted apply wrote nozzles, and its journal is corrupt.
        const string nozzlesV3 = "- name: Diamondback v3\n  nozzleType: Diamond\n";
        WriteLocal("components/nozzles.yaml", PublishedNozzlesNew);
        WriteLocal(CurrentManifestName, Manifest("1", ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld)));
        WriteLocal(UpdaterWritesName, "{\"formatVersion\":2,\"pendingCommit\":");
        using RecordingHandler handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest("3", ("nozzles", "components/nozzles.yaml", nozzlesV3)),
            [BaseUrl + "components/nozzles.yaml"] = nozzlesV3,
        });
        Dictionary<string, byte[]> preserved = SnapshotBytes("components/nozzles.yaml");

        CatalogUpdateApplyResult result = await CreateService(handler).ApplyUpdatesAsync();

        result.Error.Should().BeNull();
        AssertBytesUnchanged(preserved);
        handler.RequestedUrls.Should().NotContain(BaseUrl + "components/nozzles.yaml");
        _seedService.Verify(seed => seed.SeedAllAsync(), Times.Once);
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse();
    }

    [Fact]
    public async Task ApplyUpdatesAsync_DroppedPaths_KeepBaselineBytesRecoverableButNotEdits()
    {
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal("components/hotends.yaml", CustomHotends);
        WriteLocal(CurrentManifestName, Manifest(
            "1",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld)));

        // v2 drops both paths: nozzles still holds the baseline bytes, hotends is an operator edit.
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest("2", ("printer-models", "printer-models.yaml", PublishedPrinterModels)),
            [BaseUrl + "printer-models.yaml"] = PublishedPrinterModels,
        };
        using RecordingHandler handler = new(responses);
        (await CreateService(handler).ApplyUpdatesAsync()).Error.Should().BeNull();

        (bool pendingCommit, Dictionary<string, string[]> writes) = ReadJournal();
        pendingCommit.Should().BeFalse();
        writes.Keys.Should().Equal("components/nozzles.yaml");

        // v3 reintroduces both.
        const string nozzlesV3 = "- name: Diamondback v3\n  nozzleType: Diamond\n";
        Dictionary<string, byte[]> preserved = SnapshotBytes("components/hotends.yaml");
        responses[BaseUrl + CurrentManifestName] = Manifest(
            "3",
            ("printer-models", "printer-models.yaml", PublishedPrinterModels),
            ("nozzles", "components/nozzles.yaml", nozzlesV3),
            ("hotends", "components/hotends.yaml", PublishedHotendsNew));
        responses[BaseUrl + "components/nozzles.yaml"] = nozzlesV3;
        responses[BaseUrl + "components/hotends.yaml"] = PublishedHotendsNew;

        (await CreateService(handler).ApplyUpdatesAsync()).Error.Should().BeNull();

        ReadLocal("components/nozzles.yaml").Should().Be(nozzlesV3);
        AssertBytesUnchanged(preserved);
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse();
    }

    [Fact]
    public async Task ApplyUpdatesAsync_ManifestKeyRenamedForSamePath_StillUpdatesBaselineBytes()
    {
        // HCK-4350-01: baseline trust follows the path, not the manifest key.
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal(CurrentManifestName, Manifest("1", ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld)));
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest("2", ("nozzle-catalog", "components/nozzles.yaml", PublishedNozzlesNew)),
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        };
        using RecordingHandler handler = new(responses);

        CatalogUpdateCheckResult check = await CreateService(handler).CheckForUpdatesAsync();
        CatalogUpdateApplyResult apply = await CreateService(handler).ApplyUpdatesAsync();

        check.ChangedFiles.Select(change => (change.FileName, change.ChangeType)).Should().Equal([("nozzle-catalog", "Modified")]);
        apply.Error.Should().BeNull();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);

        const string nozzlesV3 = "- name: Diamondback v3\n  nozzleType: Diamond\n";
        responses[BaseUrl + CurrentManifestName] = Manifest("3", ("nozzle-catalog", "components/nozzles.yaml", nozzlesV3));
        responses[BaseUrl + "components/nozzles.yaml"] = nozzlesV3;

        (await CreateService(handler).ApplyUpdatesAsync()).Error.Should().BeNull();

        ReadLocal("components/nozzles.yaml").Should().Be(nozzlesV3);
    }

    [Fact]
    public async Task ApplyUpdatesAsync_JournalTemporarilyUnreadable_FailsWithoutDiscardingItThenConverges()
    {
        // VSQ-4350-16: an I/O error reading the journal is not corruption, so the journal must survive for a retry.
        const string interruptedNozzles = "- name: Diamondback interim\n  nozzleType: Diamond\n";
        WriteLocal("components/nozzles.yaml", interruptedNozzles);
        WriteLocal(CurrentManifestName, Manifest("1", ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld)));
        WriteLocal(
            UpdaterWritesName,
            $"{{\"formatVersion\":2,\"pendingCommit\":true,\"writes\":{{\"components/nozzles.yaml\":[\"{Sha256(interruptedNozzles)}\"]}}}}");
        Dictionary<string, byte[]> preserved = SnapshotBytes(UpdaterWritesName, CurrentManifestName, "components/nozzles.yaml");
        using RecordingHandler handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest("2", ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew)),
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        });

        CatalogUpdateApplyResult blocked;
        using (new FileStream(Path.Join(_seedDirectory, UpdaterWritesName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            blocked = await CreateService(handler).ApplyUpdatesAsync();
        }

        blocked.Success.Should().BeFalse();
        blocked.Error.Should().NotBeNull();
        AssertBytesUnchanged(preserved);
        _seedService.Verify(seed => seed.SeedAllAsync(), Times.Never);

        CatalogUpdateApplyResult retry = await CreateService(handler).ApplyUpdatesAsync();

        retry.Error.Should().BeNull();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);
        _seedService.Verify(seed => seed.SeedAllAsync(), Times.Once);
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse();
    }

    [Fact]
    public async Task CheckAndApply_JournalPathExistsButIsNotAReadableFile_FailWithoutTreatingItAsAbsent()
    {
        // HCK-4350-03: File.Exists reports false for a path it can't open as a file; a directory stands in for that.
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal(CurrentManifestName, Manifest("1", ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld)));
        Directory.CreateDirectory(Path.Join(_seedDirectory, UpdaterWritesName));
        Dictionary<string, byte[]> preserved = SnapshotBytes(CurrentManifestName, "components/nozzles.yaml");
        using RecordingHandler handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest("2", ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew)),
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        });

        CatalogUpdateCheckResult check = await CreateService(handler).CheckForUpdatesAsync();
        CatalogUpdateApplyResult apply = await CreateService(handler).ApplyUpdatesAsync();

        check.Error.Should().NotBeNull();
        apply.Success.Should().BeFalse();
        apply.Error.Should().NotBeNull();
        handler.RequestedUrls.Should().NotContain(BaseUrl + "components/nozzles.yaml");
        AssertBytesUnchanged(preserved);
        _seedService.Verify(seed => seed.SeedAllAsync(), Times.Never);
    }

    [Fact]
    public async Task CheckAndApply_LocalManifestTemporarilyUnreadable_FailWithoutDroppingTheBaselineThenConverge()
    {
        // VSQ-4350-18: an I/O error reading the baseline is not absence; planning without it would strand its files.
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal(CurrentManifestName, Manifest("1", ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld)));
        Dictionary<string, byte[]> preserved = SnapshotBytes(CurrentManifestName, "components/nozzles.yaml");
        string remoteManifest = Manifest("2", ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew));
        using RecordingHandler handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = remoteManifest,
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        });

        CatalogUpdateCheckResult check;
        CatalogUpdateApplyResult blocked;
        using (new FileStream(Path.Join(_seedDirectory, CurrentManifestName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            check = await CreateService(handler).CheckForUpdatesAsync();
            blocked = await CreateService(handler).ApplyUpdatesAsync();
        }

        check.Error.Should().NotBeNull();
        blocked.Success.Should().BeFalse();
        blocked.Error.Should().NotBeNull();
        AssertBytesUnchanged(preserved);
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse();
        _seedService.Verify(seed => seed.SeedAllAsync(), Times.Never);

        CatalogUpdateApplyResult retry = await CreateService(handler).ApplyUpdatesAsync();

        retry.Error.Should().BeNull();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);
        ReadLocal(CurrentManifestName).Should().Be(remoteManifest);
    }

    [Fact]
    public async Task CheckForUpdatesAsync_VersionOnlyChange_MatchesWhatApplyDoes()
    {
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal(CurrentManifestName, Manifest("1", ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld)));
        _context.CatalogVersions.Add(new Farm.Infrastructure.Domain.CatalogVersion { Id = Guid.NewGuid(), Version = "1", ManifestHash = "x", AppliedAt = DateTime.UtcNow.AddDays(-1), Source = "github" });
        await _context.SaveChangesAsync();
        string v2Manifest = Manifest("2", ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld));
        using RecordingHandler handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = v2Manifest,
        });
        CatalogUpdateService service = CreateService(handler);

        CatalogUpdateCheckResult before = await service.CheckForUpdatesAsync();
        CatalogUpdateApplyResult applied = await service.ApplyUpdatesAsync();
        CatalogUpdateCheckResult after = await service.CheckForUpdatesAsync();

        before.UpdateAvailable.Should().BeTrue();
        before.ChangedFiles.Should().BeEmpty();
        applied.Error.Should().BeNull();
        ReadLocal(CurrentManifestName).Should().Be(v2Manifest);
        _context.CatalogVersions.OrderBy(version => version.AppliedAt).Select(version => version.Version).Should().Equal("1", "2");
        _seedService.Verify(seed => seed.SeedAllAsync(), Times.Never);
        after.UpdateAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task CheckForUpdatesAsync_CommittedManifestWithStaleVersionRow_RecordsVersionWithoutReseeding()
    {
        string v2Manifest = Manifest("2", ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld));
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal(CurrentManifestName, v2Manifest);
        _context.CatalogVersions.Add(new Farm.Infrastructure.Domain.CatalogVersion { Id = Guid.NewGuid(), Version = "1", ManifestHash = "x", AppliedAt = DateTime.UtcNow.AddDays(-1), Source = "github" });
        await _context.SaveChangesAsync();
        using RecordingHandler handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = v2Manifest,
        });
        CatalogUpdateService service = CreateService(handler);

        CatalogUpdateCheckResult before = await service.CheckForUpdatesAsync();
        CatalogUpdateApplyResult applied = await service.ApplyUpdatesAsync();
        CatalogUpdateCheckResult after = await service.CheckForUpdatesAsync();

        before.UpdateAvailable.Should().BeTrue();
        before.ChangedFiles.Should().BeEmpty();
        applied.Error.Should().BeNull();
        _context.CatalogVersions.OrderBy(version => version.AppliedAt).Select(version => version.Version).Should().Equal("1", "2");
        _seedService.Verify(seed => seed.SeedAllAsync(), Times.Never);
        after.UpdateAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task CheckForUpdatesAsync_PendingCommitOnly_MatchesWhatApplyDoes()
    {
        string v1Manifest = Manifest("1", ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld));
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal(CurrentManifestName, v1Manifest);
        WriteLocal(UpdaterWritesName, "{\"formatVersion\":2,\"pendingCommit\":true,\"writes\":{}}");
        _context.CatalogVersions.Add(new Farm.Infrastructure.Domain.CatalogVersion { Id = Guid.NewGuid(), Version = "1", ManifestHash = "x", AppliedAt = DateTime.UtcNow, Source = "github" });
        await _context.SaveChangesAsync();
        using RecordingHandler handler = new(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = v1Manifest,
        });
        CatalogUpdateService service = CreateService(handler);

        CatalogUpdateCheckResult before = await service.CheckForUpdatesAsync();
        CatalogUpdateApplyResult applied = await service.ApplyUpdatesAsync();
        CatalogUpdateCheckResult after = await service.CheckForUpdatesAsync();

        before.UpdateAvailable.Should().BeTrue();
        applied.Error.Should().BeNull();
        _seedService.Verify(seed => seed.SeedAllAsync(), Times.Once);
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse();
        _context.CatalogVersions.Should().ContainSingle();
        after.UpdateAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task ApplyUpdatesAsync_FailureBeforeFinalJournalWrite_RetryCompletesWithoutRewritingFiles()
    {
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal("components/hotends.yaml", PublishedHotendsOld);
        WriteLocal(CurrentManifestName, Manifest(
            "1",
            ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld),
            ("hotends", "components/hotends.yaml", PublishedHotendsOld)));

        // v2 updates nozzles and drops hotends, so the final journal write keeps the hotends entry.
        string v2Manifest = Manifest("2", ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew));
        Dictionary<string, string> responses = new(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = v2Manifest,
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        };
        using RecordingHandler handler = new(responses);

        // Journal writes: before the nozzles write, before the commit, then the final one, which fails.
        FaultingCatalogUpdateService faulting = CreateFaultingService(handler, UpdaterWritesName, 3);
        (await faulting.ApplyUpdatesAsync()).Success.Should().BeFalse();
        faulting.Faulted.Should().BeTrue();
        ReadLocal(CurrentManifestName).Should().Be(v2Manifest);
        ReadJournal().PendingCommit.Should().BeTrue();
        _context.CatalogVersions.Select(version => version.Version).Should().Equal("2");

        _seedService.Invocations.Clear();
        handler.RequestedUrls.Clear();
        CatalogUpdateApplyResult retried = await CreateService(handler).ApplyUpdatesAsync();

        retried.Error.Should().BeNull();
        handler.RequestedUrls.Should().Equal(BaseUrl + CurrentManifestName);
        _seedService.Verify(seed => seed.SeedAllAsync(), Times.Once);
        _context.CatalogVersions.Should().ContainSingle();
        (bool pendingCommit, Dictionary<string, string[]> writes) = ReadJournal();
        pendingCommit.Should().BeFalse();
        writes.Keys.Should().Equal("components/hotends.yaml");
    }

    [Fact]
    public async Task ApplyUpdatesAsync_SeedDirectoryLockedByAnotherUpdater_WaitsWithoutWritingThenApplies()
    {
        Dictionary<string, string> responses = SetUpSingleFileUpdate();
        using RecordingHandler handler = new(responses);
        CatalogUpdateService service = CreateService(handler, lockTimeoutSeconds: "30");
        Dictionary<string, byte[]> before = SnapshotBytes("components/nozzles.yaml", CurrentManifestName);
        Task<CatalogUpdateApplyResult> apply;

        // An independent handle stands in for another process's updater holding the seed directory.
        using (FileStream otherUpdater = OpenLockExclusively())
        {
            apply = service.ApplyUpdatesAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(500));

            apply.IsCompleted.Should().BeFalse("the apply waits for the other updater");
            handler.RequestedUrls.Should().BeEmpty();
            AssertBytesUnchanged(before);
        }

        CatalogUpdateApplyResult result = await apply;

        result.Error.Should().BeNull();
        result.Success.Should().BeTrue();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);
    }

    [Fact]
    public async Task ApplyUpdatesAsync_SeedDirectoryStillLockedAfterWait_SkipsCleanlyWithoutWriting()
    {
        Dictionary<string, string> responses = SetUpSingleFileUpdate();
        using RecordingHandler handler = new(responses);
        CatalogUpdateService service = CreateService(handler, lockTimeoutSeconds: "0.2");
        Dictionary<string, byte[]> before = SnapshotBytes("components/nozzles.yaml", CurrentManifestName);

        CatalogUpdateApplyResult skipped;
        using (OpenLockExclusively())
        {
            skipped = await service.ApplyUpdatesAsync();
        }

        skipped.Success.Should().BeFalse();
        skipped.Error.Should().Contain("Another catalog update");
        handler.RequestedUrls.Should().BeEmpty();
        AssertBytesUnchanged(before);
        File.Exists(Path.Join(_seedDirectory, UpdaterWritesName)).Should().BeFalse();
        _context.CatalogVersions.Should().BeEmpty();

        // The skipped apply released nothing it did not own, and a later apply proceeds.
        (await service.ApplyUpdatesAsync()).Success.Should().BeTrue();
        ReadLocal("components/nozzles.yaml").Should().Be(PublishedNozzlesNew);
    }

    [Fact]
    public async Task ApplyUpdatesAsync_WhileWritingSeedFiles_HoldsTheSeedDirectoryLock()
    {
        Dictionary<string, string> responses = SetUpSingleFileUpdate();
        using RecordingHandler handler = new(responses);
        List<bool> lockHeldDuringRequests = [];
        handler.OnRequest = _ => lockHeldDuringRequests.Add(IsLockHeldByAnotherHandle());
        CatalogUpdateService service = CreateService(handler);

        CatalogUpdateApplyResult result = await service.ApplyUpdatesAsync();

        result.Success.Should().BeTrue();
        lockHeldDuringRequests.Should().NotBeEmpty().And.OnlyContain(held => held);
        IsLockHeldByAnotherHandle().Should().BeFalse("the lock is released when the apply finishes");
    }

    [Theory]
    [InlineData("Infinity")]
    [InlineData("1e300")]
    [InlineData("1e11")]
    public async Task ApplyUpdatesAsync_UnboundedLockTimeoutSetting_StillConstructsAndApplies(string lockTimeoutSeconds)
    {
        Dictionary<string, string> responses = SetUpSingleFileUpdate();
        using RecordingHandler handler = new(responses);

        CatalogUpdateService service = CreateService(handler, lockTimeoutSeconds);
        CatalogUpdateApplyResult result = await service.ApplyUpdatesAsync();

        result.Error.Should().BeNull();
        result.Success.Should().BeTrue();
    }

    private Dictionary<string, string> SetUpSingleFileUpdate()
    {
        WriteLocal("components/nozzles.yaml", PublishedNozzlesOld);
        WriteLocal(CurrentManifestName, Manifest("1", ("nozzles", "components/nozzles.yaml", PublishedNozzlesOld)));
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BaseUrl + CurrentManifestName] = Manifest("2", ("nozzles", "components/nozzles.yaml", PublishedNozzlesNew)),
            [BaseUrl + "components/nozzles.yaml"] = PublishedNozzlesNew,
        };
    }

    private FileStream OpenLockExclusively() =>
        new(Path.Join(_seedDirectory, ApplyLockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private bool IsLockHeldByAnotherHandle()
    {
        try
        {
            using FileStream probe = OpenLockExclusively();
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private CatalogUpdateService CreateService(RecordingHandler handler, string? lockTimeoutSeconds = null, AppDbContext? context = null) =>
        new(context ?? _context, _seedService.Object, CreateHttpClientFactory(handler), NullLogger<CatalogUpdateService>.Instance, CreateConfiguration(lockTimeoutSeconds));

    private static DbContextOptions<AppDbContext> DatabaseOptions(string databaseName) =>
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(databaseName).Options;

    private (bool PendingCommit, Dictionary<string, string[]> Writes) ReadJournal()
    {
        using JsonDocument journal = JsonDocument.Parse(File.ReadAllBytes(Path.Join(_seedDirectory, UpdaterWritesName)));
        Dictionary<string, string[]> writes = journal.RootElement.GetProperty("writes").EnumerateObject().ToDictionary(
            entry => entry.Name,
            entry => entry.Value.EnumerateArray().Select(hash => hash.GetString()!).ToArray(),
            StringComparer.Ordinal);
        return (journal.RootElement.GetProperty("pendingCommit").GetBoolean(), writes);
    }

    /// <summary>
    /// Shares the test's in-memory store but fails every save, to interrupt an apply after the manifest commit.
    /// </summary>
    private sealed class FailingSaveAppDbContext(DbContextOptions<AppDbContext> options) : AppDbContext(options)
    {
        public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default) =>
            throw new IOException("Simulated failure recording the catalog version");
    }

    private static IHttpClientFactory CreateHttpClientFactory(RecordingHandler handler)
    {
        Mock<IHttpClientFactory> httpClientFactory = new();
        httpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        return httpClientFactory.Object;
    }

    private IConfiguration CreateConfiguration(string? lockTimeoutSeconds = null) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SeedData:Path"] = _seedDirectory,
                ["CatalogUpdate:GitHubBaseUrl"] = BaseUrl,
                ["CatalogUpdate:ApplyLockTimeoutSeconds"] = lockTimeoutSeconds,
            })
            .Build();

    private static string Manifest(string version, params (string Key, string Path, string Content)[] entries)
    {
        StringBuilder yaml = new($"version: \"{version}\"\nfiles:\n");
        foreach ((string key, string path, string content) in entries)
        {
            yaml.Append($"  {key}:\n    path: \"{path}\"\n    sha256: \"{Sha256(content)}\"\n");
        }

        return yaml.ToString();
    }

    private static string Sha256(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private void WriteLocal(string relativePath, string content)
    {
        string path = Path.Join(_seedDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private void WriteLocalBytes(string relativePath, byte[] content)
    {
        string path = Path.Join(_seedDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    private string ReadLocal(string relativePath) => File.ReadAllText(Path.Join(_seedDirectory, relativePath));

    private Dictionary<string, byte[]> SnapshotBytes(params string[] relativePaths) =>
        relativePaths.ToDictionary(path => path, path => File.ReadAllBytes(Path.Join(_seedDirectory, path)), StringComparer.Ordinal);

    private void AssertBytesUnchanged(Dictionary<string, byte[]> snapshot)
    {
        foreach ((string path, byte[] bytes) in snapshot)
        {
            File.ReadAllBytes(Path.Join(_seedDirectory, path)).Should().Equal(bytes, $"{path} must be preserved byte for byte");
        }
    }

    private sealed class RecordingHandler(IReadOnlyDictionary<string, string> responses) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        public Action<string>? OnRequest { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.AbsoluteUri;
            RequestedUrls.Add(url);
            OnRequest?.Invoke(url);

            return Task.FromResult(responses.TryGetValue(url, out string? body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
