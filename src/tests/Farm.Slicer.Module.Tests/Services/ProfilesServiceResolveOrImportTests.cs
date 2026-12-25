using System.Globalization;
using System.Net;
using System.Text.Json;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Catalog;
using Farm.Infrastructure.Services.Gcode;
using Farm.Slicer.Module.Api.Hubs;
using Farm.Slicer.Module.Api.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Slicer.Module.Tests.Services;

/// <summary>
/// Regression tests for #2004: a printer whose OrcaSlicer profiles have never been imported into
/// PrintFarmer's database could not be filament-calibrated at all, because only an admin-only
/// import wizard could provision a database Guid for a catalog profile. These tests cover
/// <see cref="ProfilesService.ResolveOrImportProfileForModelAsync"/>, the new non-admin
/// resolve-or-import path, plus a regression check that the existing import wizard
/// (<see cref="ProfilesService.ImportSelectedProfilesForModelAsync"/>) still behaves correctly
/// after being changed to accept an injected <see cref="HttpClient"/> instead of creating one
/// internally.
/// </summary>
public class ProfilesServiceResolveOrImportTests
{
    private const string ManufacturerName = "Qidi Technology";
    private const string ModelName = "Qidi X-Plus 4";

    /// <summary>
    /// The common case once a model has been used at least once: the profile already exists in
    /// PrintFarmer's database, so resolution must short-circuit on the DB lookup and return the
    /// existing Guid without ever touching the catalog service or the OrcaSlicer worker. Verified
    /// here via strict mocks on both dependencies (any invocation of either throws a Moq
    /// verification failure).
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_AlreadyImported_ReturnsExistingIdWithoutTouchingCatalogOrWorker()
    {
        Guid modelId = Guid.NewGuid();
        Guid existingProfileId = Guid.NewGuid();
        MachineProfile existing = new()
        {
            Id = existingProfileId,
            Name = ModelName,
            Manufacturer = ManufacturerName,
            SlicerType = SlicerType.OrcaSlicer,
            Hash = "hash-existing"
        };

        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Strict);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile> { existing });

        Mock<ICatalogService> catalogService = new(MockBehavior.Strict);
        Mock<Farm.Slicer.Module.Services.ISlicersService> slicersService = new(MockBehavior.Strict);

        ProfilesService svc = CreateService(
            machineRepoOverride: machineRepo.Object,
            catalogServiceOverride: catalogService.Object,
            slicersServiceOverride: slicersService.Object);

        using HttpClient httpClient = new(new StubHttpMessageHandler(_ => throw new InvalidOperationException("Worker should not be called for an already-imported profile")));

        ResolveProfileForModelResultDto result = await svc.ResolveOrImportProfileForModelAsync(
            httpClient, modelId, ProfileResolutionType.Machine, ModelName, ProfileViewer.Administrator, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.False(result.Imported);
        Assert.Equal(existingProfileId, result.ProfileId);

        machineRepo.Verify(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()), Times.Once);
        catalogService.VerifyNoOtherCalls();
        slicersService.VerifyNoOtherCalls();
    }

    /// <summary>
    /// The bug's actual reproduction (#2004): a catalog model (e.g. Qidi X-Plus 4) that has never
    /// been imported must now resolve successfully in one call, with no prior admin action —
    /// auto-importing the requested profile from the OrcaSlicer worker catalog and returning its
    /// new database Guid.
    /// </summary>
    /// <remarks>
    /// Runs for both an administrator and an ordinary non-admin submitter (#3180): auto-import is
    /// available to any interactive caller, and the freshly imported catalog row must be visible to
    /// the non-admin viewer who triggered it.
    /// </remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolveOrImportProfileForModelAsync_NeverImported_AutoImportsFromWorkerAndReturnsNewId(bool isAdmin)
    {
        ProfileViewer viewer = isAdmin ? ProfileViewer.Administrator : new ProfileViewer(Guid.NewGuid(), false);
        Guid modelId = Guid.NewGuid();
        Guid manufacturerId = Guid.NewGuid();

        List<MachineProfile> persisted = new();
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new List<MachineProfile>(persisted));
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MachineProfile?)null);
        _ = machineRepo
            .Setup(r => r.AddAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()))
            .Callback<MachineProfile, CancellationToken>((p, _) => persisted.Add(p))
            .Returns(Task.CompletedTask);

        Mock<ICatalogService> catalogService = new(MockBehavior.Loose);
        _ = catalogService
            .Setup(c => c.GetModelByIdAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterModelDto(modelId, ModelName, manufacturerId));
        _ = catalogService
            .Setup(c => c.GetManufacturerByIdAsync(manufacturerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ManufacturerDto(manufacturerId, ManufacturerName));
        _ = catalogService
            .Setup(c => c.GetModelAliasesAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SlicerModelAliasDto> { new(Guid.NewGuid(), modelId, ModelName, "OrcaSlicer") });

        Mock<Farm.Slicer.Module.Services.ISlicersService> slicersService = new(MockBehavior.Loose);
        _ = slicersService
            .Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SlicerService>
            {
                new()
                {
                    Name = "orca",
                    SlicerType = 1,
                    Host = "http://worker",
                    Status = "Online",
                    LastSeen = DateTime.UtcNow,
                    Version = Farm.Infrastructure.PrinterCalibration.CalibrationContractConstants.SlicerVersion,
                    CapabilitiesJson = $"[\"{Farm.Infrastructure.PrinterCalibration.CalibrationContractConstants.UpstreamSlicerCapability}\"]"
                }
            });

        Mock<IProcessProfileRepository> processRepo = new(MockBehavior.Loose);
        Mock<IFilamentProfileRepository> filamentRepo = new(MockBehavior.Loose);
        Mock<IProfileParsingService> parsingService = new(MockBehavior.Loose);
        _ = parsingService
            .Setup(p => p.ParseAndPrepare(It.IsAny<string>()))
            .Returns((string json) => (json, json, "hash-" + json.GetHashCode(StringComparison.Ordinal).ToString("x", CultureInfo.InvariantCulture)));

        ProfilesService svc = CreateService(
            machineRepoOverride: machineRepo.Object,
            processRepoOverride: processRepo.Object,
            filamentRepoOverride: filamentRepo.Object,
            catalogServiceOverride: catalogService.Object,
            slicersServiceOverride: slicersService.Object,
            parsingServiceOverride: parsingService.Object);

        MachineProfileDto workerMachineProfile = new()
        {
            Name = ModelName,
            Manufacturer = ManufacturerName,
            PrinterModel = ModelName
        };

        using HttpClient httpClient = CreateWorkerHttpClient(BuildWorkerProfilesResponseJson(
            ManufacturerName,
            ModelName,
            new List<MachineProfileDto> { workerMachineProfile }));

        ResolveProfileForModelResultDto result = await svc.ResolveOrImportProfileForModelAsync(
            httpClient, modelId, ProfileResolutionType.Machine, ModelName, viewer, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.True(result.Imported);
        Assert.NotNull(result.ProfileId);
        Assert.NotEqual(Guid.Empty, result.ProfileId!.Value);
        Assert.Single(persisted);
        Assert.Equal(result.ProfileId, persisted[0].Id);
    }

    /// <summary>
    /// When no OrcaSlicer worker is registered, resolution must fail gracefully with a surfaced
    /// <see cref="ResolveProfileForModelResultDto.Error"/> rather than throwing an unhandled
    /// exception — the same worker-unavailable contract the existing import wizard already
    /// honors.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_NeverImportedAndWorkerUnavailable_ReturnsGracefulError()
    {
        Guid modelId = Guid.NewGuid();
        Guid manufacturerId = Guid.NewGuid();

        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile>());

        Mock<ICatalogService> catalogService = new(MockBehavior.Loose);
        _ = catalogService
            .Setup(c => c.GetModelByIdAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterModelDto(modelId, ModelName, manufacturerId));
        _ = catalogService
            .Setup(c => c.GetManufacturerByIdAsync(manufacturerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ManufacturerDto(manufacturerId, ManufacturerName));
        _ = catalogService
            .Setup(c => c.GetModelAliasesAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SlicerModelAliasDto> { new(Guid.NewGuid(), modelId, ModelName, "OrcaSlicer") });

        // No workers registered at all — GetOrcaSlicerWorkerUrlAsync resolves to null.
        Mock<Farm.Slicer.Module.Services.ISlicersService> slicersService = new(MockBehavior.Loose);
        _ = slicersService
            .Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SlicerService>());

        ProfilesService svc = CreateService(
            machineRepoOverride: machineRepo.Object,
            catalogServiceOverride: catalogService.Object,
            slicersServiceOverride: slicersService.Object);

        using HttpClient httpClient = new(new StubHttpMessageHandler(_ => throw new InvalidOperationException("No HTTP call should be attempted when no worker is registered")));

        ResolveProfileForModelResultDto result = await svc.ResolveOrImportProfileForModelAsync(
            httpClient, modelId, ProfileResolutionType.Machine, ModelName, ProfileViewer.Administrator, CancellationToken.None);

        Assert.Null(result.ProfileId);
        Assert.False(result.Imported);
        Assert.NotNull(result.Error);
        Assert.Contains("worker", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Regression check for the refactor that made <see cref="ProfilesService.ImportSelectedProfilesForModelAsync"/>
    /// accept an injected <see cref="HttpClient"/> instead of creating one internally: the existing
    /// Profile Import Wizard flow must still succeed unchanged.
    /// </summary>
    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_WithInjectedHttpClient_StillSucceeds()
    {
        Guid modelId = Guid.NewGuid();
        Guid manufacturerId = Guid.NewGuid();

        List<MachineProfile> persisted = new();
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MachineProfile?)null);
        _ = machineRepo
            .Setup(r => r.AddAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()))
            .Callback<MachineProfile, CancellationToken>((p, _) => persisted.Add(p))
            .Returns(Task.CompletedTask);

        Mock<ICatalogService> catalogService = new(MockBehavior.Loose);
        _ = catalogService
            .Setup(c => c.GetModelByIdAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterModelDto(modelId, ModelName, manufacturerId));
        _ = catalogService
            .Setup(c => c.GetModelAliasesAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SlicerModelAliasDto> { new(Guid.NewGuid(), modelId, ModelName, "OrcaSlicer") });

        Mock<Farm.Slicer.Module.Services.ISlicersService> slicersService = new(MockBehavior.Loose);
        _ = slicersService
            .Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SlicerService>
            {
                new()
                {
                    Name = "orca",
                    SlicerType = 1,
                    Host = "http://worker",
                    Status = "Online",
                    LastSeen = DateTime.UtcNow,
                    Version = Farm.Infrastructure.PrinterCalibration.CalibrationContractConstants.SlicerVersion,
                    CapabilitiesJson = $"[\"{Farm.Infrastructure.PrinterCalibration.CalibrationContractConstants.UpstreamSlicerCapability}\"]"
                }
            });

        Mock<IProfileParsingService> parsingService = new(MockBehavior.Loose);
        _ = parsingService
            .Setup(p => p.ParseAndPrepare(It.IsAny<string>()))
            .Returns((string json) => (json, json, "hash-" + json.GetHashCode(StringComparison.Ordinal).ToString("x", CultureInfo.InvariantCulture)));

        ProfilesService svc = CreateService(
            machineRepoOverride: machineRepo.Object,
            catalogServiceOverride: catalogService.Object,
            slicersServiceOverride: slicersService.Object,
            parsingServiceOverride: parsingService.Object);

        MachineProfileDto workerMachineProfile = new()
        {
            Name = ModelName,
            Manufacturer = ManufacturerName,
            PrinterModel = ModelName
        };

        using HttpClient httpClient = CreateWorkerHttpClient(BuildWorkerProfilesResponseJson(
            ManufacturerName,
            ModelName,
            new List<MachineProfileDto> { workerMachineProfile }));

        SelectiveProfileImportRequest request = new()
        {
            ManufacturerName = ManufacturerName,
            SelectedMachineProfiles = new List<string> { ModelName }
        };

        SelectiveProfileImportResultDto result = await svc.ImportSelectedProfilesForModelAsync(httpClient, modelId, request, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(1, result.MachineProfilesImported);
        Assert.Equal(1, result.TotalImported);
        Assert.Single(persisted);
        SelectiveProfileImportOutcomeDto outcome = Assert.Single(result.Outcomes);
        Assert.Equal(("machine", ModelName, SelectiveProfileImportOutcome.Created), (outcome.ProfileType, outcome.ProfileName, outcome.Outcome));
    }

    public static TheoryData<string, SelectiveProfileImportOutcome> ExistingMachineOutcomes => new()
    {
        { "same-model", SelectiveProfileImportOutcome.AlreadyImported },
        { "other-model", SelectiveProfileImportOutcome.OwnedByOtherModel },
        { "unscoped", SelectiveProfileImportOutcome.LinkedToModel },
    };

    /// <summary>
    /// Issue #3839: a skipped machine must say whether it is an expected duplicate (for this model
    /// or owned by another model) rather than only incrementing the aggregate skip count.
    /// </summary>
    [Theory]
    [MemberData(nameof(ExistingMachineOutcomes))]
    public async Task ImportSelectedProfilesForModelAsync_ExistingMachine_ReportsDuplicateOutcome(string existingScope, SelectiveProfileImportOutcome expected)
    {
        Guid modelId = Guid.NewGuid();
        MachineProfile existing = new()
        {
            Id = Guid.NewGuid(),
            Name = ModelName,
            IsSystem = true,
            SlicerType = SlicerType.OrcaSlicer,
            PrinterModelId = existingScope switch
            {
                "same-model" => modelId,
                "other-model" => Guid.NewGuid(),
                _ => null,
            },
        };
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);
        _ = machineRepo
            .Setup(r => r.TryLinkToPrinterModelAsync(existing.Id, existing.Hash, modelId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        SelectiveProfileImportResultDto result = await ImportSingleMachineAsync(modelId, machineRepo);

        bool imported = expected == SelectiveProfileImportOutcome.LinkedToModel;
        Assert.Null(result.Error);
        Assert.Equal(imported ? 1 : 0, result.MachineProfilesImported);
        Assert.Equal(imported ? 0 : 1, result.Skipped);
        SelectiveProfileImportOutcomeDto outcome = Assert.Single(result.Outcomes);
        Assert.Equal(expected, outcome.Outcome);
        Assert.Equal(imported, outcome.Imported);
        machineRepo.Verify(r => r.AddAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_MachinePersistenceFailure_ReportsPersistenceFailed()
    {
        Guid modelId = Guid.NewGuid();
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MachineProfile?)null);
        _ = machineRepo
            .Setup(r => r.AddAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));

        SelectiveProfileImportResultDto result = await ImportSingleMachineAsync(modelId, machineRepo);

        Assert.Null(result.Error);
        Assert.Equal(0, result.MachineProfilesImported);
        Assert.Equal(1, result.Skipped);
        SelectiveProfileImportOutcomeDto outcome = Assert.Single(result.Outcomes);
        Assert.Equal(SelectiveProfileImportOutcome.PersistenceFailed, outcome.Outcome);
        Assert.False(outcome.Imported);
    }

    /// <summary>
    /// A same-named system machine stored under a different hash must be reported as an expected
    /// duplicate, not attempted as an insert that violates the unowned name index (#3839).
    /// </summary>
    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_SameNameDifferentHash_ReportsOwnedByOtherModel()
    {
        Guid modelId = Guid.NewGuid();
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MachineProfile?)null);
        _ = machineRepo
            .Setup(r => r.GetUnownedByNameAsync(ModelName, SlicerType.OrcaSlicer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MachineProfile
            {
                Id = Guid.NewGuid(),
                Name = ModelName,
                IsSystem = true,
                SlicerType = SlicerType.OrcaSlicer,
                PrinterModelId = Guid.NewGuid(),
                RawJson = JsonSerializer.Serialize(CreateWorkerMachineProfile()),
            });

        SelectiveProfileImportResultDto result = await ImportSingleMachineAsync(modelId, machineRepo, new ProfileParsingService());

        Assert.Equal(1, result.Skipped);
        Assert.Equal(SelectiveProfileImportOutcome.OwnedByOtherModel, Assert.Single(result.Outcomes).Outcome);
        machineRepo.Verify(r => r.AddAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// An unlinked same-named system machine stored by the legacy seeder (default serializer
    /// options, so a different hash) holds the same settings and is linked to the model.
    /// </summary>
    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_UnlinkedSameNameEquivalentSerialization_LinksToModel()
    {
        Guid modelId = Guid.NewGuid();
        MachineProfile stored = new()
        {
            Id = Guid.NewGuid(),
            Name = ModelName,
            IsSystem = true,
            SlicerType = SlicerType.OrcaSlicer,
            RawJson = JsonSerializer.Serialize(CreateWorkerMachineProfile()),
        };
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MachineProfile?)null);
        _ = machineRepo
            .Setup(r => r.GetUnownedByNameAsync(ModelName, SlicerType.OrcaSlicer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        _ = machineRepo
            .Setup(r => r.TryLinkToPrinterModelAsync(stored.Id, stored.Hash, modelId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        SelectiveProfileImportResultDto result = await ImportSingleMachineAsync(modelId, machineRepo, new ProfileParsingService());

        Assert.Equal(1, result.MachineProfilesImported);
        Assert.Equal(SelectiveProfileImportOutcome.LinkedToModel, Assert.Single(result.Outcomes).Outcome);
        machineRepo.Verify(
            r => r.TryLinkToPrinterModelAsync(stored.Id, stored.Hash, modelId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
        machineRepo.Verify(r => r.UpdateAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
        machineRepo.Verify(r => r.AddAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Issue #4377: when a concurrent import links the row first, the conditional link reports no
    /// change and the re-read classification wins; the stale snapshot is never written back.
    /// </summary>
    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_LinkLostToConcurrentImport_ReportsCommittedOwner()
    {
        Guid modelId = Guid.NewGuid();
        Guid profileId = Guid.NewGuid();
        MachineProfile unlinked = new() { Id = profileId, Name = ModelName, IsSystem = true, SlicerType = SlicerType.OrcaSlicer, Hash = "h" };
        MachineProfile linkedElsewhere = new() { Id = profileId, Name = ModelName, IsSystem = true, SlicerType = SlicerType.OrcaSlicer, Hash = "h", PrinterModelId = Guid.NewGuid() };
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .SetupSequence(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(unlinked)
            .ReturnsAsync(linkedElsewhere);
        _ = machineRepo
            .Setup(r => r.TryLinkToPrinterModelAsync(profileId, "h", modelId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        SelectiveProfileImportResultDto result = await ImportSingleMachineAsync(modelId, machineRepo);

        Assert.Null(result.Error);
        Assert.Equal(0, result.MachineProfilesImported);
        SelectiveProfileImportOutcomeDto outcome = Assert.Single(result.Outcomes);
        Assert.Equal(SelectiveProfileImportOutcome.OwnedByOtherModel, outcome.Outcome);
        Assert.False(outcome.Imported);
        machineRepo.Verify(
            r => r.TryLinkToPrinterModelAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
        machineRepo.Verify(r => r.UpdateAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
        machineRepo.Verify(r => r.AddAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Issue #4377: a row that keeps changing under the conditional link is reported as a conflict
    /// after the bounded retry rather than inserted as a duplicate or overwritten.
    /// </summary>
    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_LinkRepeatedlyLost_ReportsConflictWithoutWriting()
    {
        Guid modelId = Guid.NewGuid();
        MachineProfile unlinked = new() { Id = Guid.NewGuid(), Name = ModelName, IsSystem = true, SlicerType = SlicerType.OrcaSlicer, Hash = "h" };
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(unlinked);
        _ = machineRepo
            .Setup(r => r.TryLinkToPrinterModelAsync(unlinked.Id, "h", modelId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _ = machineRepo
            .Setup(r => r.GetPrinterModelIdsWithProfilesAsync(It.IsAny<IEnumerable<Guid>>(), SlicerType.OrcaSlicer, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        SelectiveProfileImportResultDto result = await ImportSingleMachineAsync(modelId, machineRepo);

        Assert.Contains("conflicts with an existing profile", result.Error);
        SelectiveProfileImportOutcomeDto outcome = Assert.Single(result.Outcomes);
        Assert.Equal(SelectiveProfileImportOutcome.ConflictsWithExistingProfile, outcome.Outcome);
        Assert.False(outcome.Imported);
        machineRepo.Verify(
            r => r.TryLinkToPrinterModelAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        machineRepo.Verify(r => r.UpdateAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
        machineRepo.Verify(r => r.AddAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// VSQ-4350-05: equivalence compares canonical JSON with object keys sorted at every depth, so a
    /// stored row whose nested settings were serialized in another key order (a genuine hash miss)
    /// is linked exactly once. Changed nested values and reordered arrays remain real differences:
    /// they are reported as conflicts and nothing is written. So is stored JSON that repeats a
    /// property name, even when the last repeated value matches: deserializing it would drop the
    /// other value, so the stored settings can't be shown to be the same. Settings keys that
    /// differ only in case are distinct keys, not duplicates, and a key that can't be read as text
    /// is a conflict.
    /// </summary>
    [Theory]
    [InlineData("reordered-nested-keys", true)]
    [InlineData("case-variant-settings-keys", true)]
    [InlineData("changed-nested-value", false)]
    [InlineData("reordered-array", false)]
    [InlineData("duplicate-settings-key", false)]
    [InlineData("duplicate-nested-key", false)]
    [InlineData("duplicate-root-key-case-variant", false)]
    [InlineData("invalid-surrogate-key", false)]
    public async Task ImportSelectedProfilesForModelAsync_UnlinkedSameNameNestedSettings_ComparesKeyOrderInsensitively(string storedShape, bool equivalent)
    {
        Guid modelId = Guid.NewGuid();
        MachineProfileDto worker = CreateWorkerMachineProfile();
        worker.Settings["extruder"] = JsonDocument.Parse("""{"nozzle":{"diameter":0.4,"type":"brass"},"offsets":[{"x":0,"y":0},{"x":1,"y":2}]}""").RootElement.Clone();
        worker.Settings["bed_mesh"] = JsonDocument.Parse("""[3,1,2]""").RootElement.Clone();
        if (storedShape == "case-variant-settings-keys")
        {
            worker.Settings["Bed_Mesh"] = JsonDocument.Parse("""[7]""").RootElement.Clone();
        }

        string storedSettings = storedShape switch
        {
            "reordered-nested-keys" or "duplicate-root-key-case-variant" => """{"bed_mesh":[3,1,2],"extruder":{"offsets":[{"y":0,"x":0},{"y":2,"x":1}],"nozzle":{"type":"brass","diameter":0.4}}}""",
            "case-variant-settings-keys" => """{"Bed_Mesh":[7],"bed_mesh":[3,1,2],"extruder":{"offsets":[{"y":0,"x":0},{"y":2,"x":1}],"nozzle":{"type":"brass","diameter":0.4}}}""",
            "changed-nested-value" => """{"bed_mesh":[3,1,2],"extruder":{"offsets":[{"y":0,"x":0},{"y":2,"x":1}],"nozzle":{"type":"steel","diameter":0.4}}}""",
            "duplicate-settings-key" => """{"bed_mesh":[9,9,9],"bed_mesh":[3,1,2],"extruder":{"offsets":[{"y":0,"x":0},{"y":2,"x":1}],"nozzle":{"type":"brass","diameter":0.4}}}""",
            "duplicate-nested-key" => """{"bed_mesh":[3,1,2],"extruder":{"offsets":[{"y":0,"x":0},{"y":2,"x":1}],"nozzle":{"type":"steel","type":"brass","diameter":0.4}}}""",
            "invalid-surrogate-key" => """{"\ud800":1,"bed_mesh":[3,1,2],"extruder":{"offsets":[{"y":0,"x":0},{"y":2,"x":1}],"nozzle":{"type":"brass","diameter":0.4}}}""",
            _ => """{"bed_mesh":[1,2,3],"extruder":{"offsets":[{"y":0,"x":0},{"y":2,"x":1}],"nozzle":{"type":"brass","diameter":0.4}}}""",
        };
        string storedRootPrefix = storedShape == "duplicate-root-key-case-variant" ? "\"Manufacturer\":\"Other Vendor\"," : string.Empty;
        MachineProfile stored = new()
        {
            Id = Guid.NewGuid(),
            Name = ModelName,
            IsSystem = true,
            SlicerType = SlicerType.OrcaSlicer,
            Hash = "stored-hash",
            RawJson = $$"""{{{storedRootPrefix}}"settings":{{storedSettings}},"printer_model":"{{ModelName}}","manufacturer":"{{ManufacturerName}}","name":"{{ModelName}}"}""",
        };
        ProfileParsingService parsing = new();
        if (storedShape is not ("duplicate-nested-key" or "invalid-surrogate-key"))
        {
            // These shapes can't be cloned or deserialized, so they skip the hash-miss
            // precondition; the repository still finds the row only by name.
            string workerJson = JsonSerializer.Serialize(worker);
            string storedReserialized = JsonSerializer.Serialize(JsonSerializer.Deserialize<MachineProfileDto>(stored.RawJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }));
            Assert.NotEqual(parsing.ParseAndPrepare(workerJson).Hash, parsing.ParseAndPrepare(storedReserialized).Hash);
        }

        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MachineProfile?)null);
        _ = machineRepo
            .Setup(r => r.GetUnownedByNameAsync(ModelName, SlicerType.OrcaSlicer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        _ = machineRepo
            .Setup(r => r.TryLinkToPrinterModelAsync(stored.Id, stored.Hash, modelId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        SelectiveProfileImportResultDto result = await ImportSingleMachineAsync(modelId, machineRepo, parsing, worker);

        SelectiveProfileImportOutcomeDto outcome = Assert.Single(result.Outcomes);
        Assert.Equal(
            equivalent ? SelectiveProfileImportOutcome.LinkedToModel : SelectiveProfileImportOutcome.ConflictsWithExistingProfile,
            outcome.Outcome);
        Assert.Equal(equivalent, outcome.Imported);
        machineRepo.Verify(
            r => r.TryLinkToPrinterModelAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            equivalent ? Times.Once() : Times.Never());
        machineRepo.Verify(r => r.UpdateAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
        machineRepo.Verify(r => r.AddAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// VSQ-4350-05: an unlinked same-named system machine with different settings must not be
    /// linked to the model in place of the selected worker profile; it is reported as a conflict
    /// and left untouched.
    /// </summary>
    [Theory]
    [InlineData("different-settings")]
    [InlineData("missing-raw-json")]
    [InlineData("unreadable-raw-json")]
    public async Task ImportSelectedProfilesForModelAsync_UnlinkedSameNameDifferentSettings_ReportsConflictWithoutWriting(string storedShape)
    {
        Guid modelId = Guid.NewGuid();
        MachineProfileDto differentSettings = CreateWorkerMachineProfile();
        differentSettings.NozzleDiameter = 0.6;
        MachineProfile stored = new()
        {
            Id = Guid.NewGuid(),
            Name = ModelName,
            IsSystem = true,
            SlicerType = SlicerType.OrcaSlicer,
            RawJson = storedShape switch
            {
                "different-settings" => JsonSerializer.Serialize(differentSettings),
                "unreadable-raw-json" => "{not json",
                _ => null,
            },
        };
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MachineProfile?)null);
        _ = machineRepo
            .Setup(r => r.GetUnownedByNameAsync(ModelName, SlicerType.OrcaSlicer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        _ = machineRepo
            .Setup(r => r.GetPrinterModelIdsWithProfilesAsync(It.IsAny<IEnumerable<Guid>>(), SlicerType.OrcaSlicer, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        SelectiveProfileImportResultDto result = await ImportSingleMachineAsync(modelId, machineRepo, new ProfileParsingService());

        Assert.Contains("conflicts with an existing profile", result.Error);
        Assert.Contains(ModelName, result.Error);
        Assert.Equal(0, result.MachineProfilesImported);
        Assert.Equal(1, result.Skipped);
        SelectiveProfileImportOutcomeDto outcome = Assert.Single(result.Outcomes);
        Assert.Equal(SelectiveProfileImportOutcome.ConflictsWithExistingProfile, outcome.Outcome);
        Assert.False(outcome.Imported);
        Assert.Null(stored.PrinterModelId);
        machineRepo.Verify(
            r => r.TryLinkToPrinterModelAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
        machineRepo.Verify(r => r.UpdateAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
        machineRepo.Verify(r => r.AddAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// VSQ-4350-08: a machine conflict is not a failure when the model already has a usable
    /// machine profile, so the import still succeeds.
    /// </summary>
    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_ConflictWithMachineAlreadyAvailable_DoesNotReportError()
    {
        Guid modelId = Guid.NewGuid();
        MachineProfileDto differentSettings = CreateWorkerMachineProfile();
        differentSettings.NozzleDiameter = 0.6;
        MachineProfile conflicting = new()
        {
            Id = Guid.NewGuid(),
            Name = ModelName,
            IsSystem = true,
            SlicerType = SlicerType.OrcaSlicer,
            RawJson = JsonSerializer.Serialize(differentSettings),
        };
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MachineProfile?)null);
        _ = machineRepo
            .Setup(r => r.GetUnownedByNameAsync(ModelName, SlicerType.OrcaSlicer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(conflicting);
        _ = machineRepo
            .Setup(r => r.GetPrinterModelIdsWithProfilesAsync(It.IsAny<IEnumerable<Guid>>(), SlicerType.OrcaSlicer, It.IsAny<CancellationToken>()))
            .ReturnsAsync([modelId]);

        SelectiveProfileImportResultDto result = await ImportSingleMachineAsync(modelId, machineRepo, new ProfileParsingService());

        Assert.Null(result.Error);
        Assert.Equal(SelectiveProfileImportOutcome.ConflictsWithExistingProfile, Assert.Single(result.Outcomes).Outcome);
        machineRepo.Verify(r => r.AddAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// VSQ-4350-08: successful secondary (process) imports must not mask a machine conflict that
    /// leaves the model without a usable machine profile.
    /// </summary>
    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_ConflictWithSecondaryImportSucceeding_StillReportsError()
    {
        Guid modelId = Guid.NewGuid();
        MachineProfile conflicting = CreateConflictingStoredMachine();
        Mock<IMachineProfileRepository> machineRepo = CreateConflictingMachineRepo(conflicting);
        ProcessProfileDto process = new() { Name = "0.20mm Standard", CompatiblePrinters = [ModelName] };

        SelectiveProfileImportResultDto result = await ImportSingleMachineAsync(
            modelId, machineRepo, new ProfileParsingService(), processProfiles: [process]);

        Assert.Equal(1, result.ProcessProfilesImported);
        Assert.Contains("conflicts with an existing profile", result.Error);
        Assert.Contains(result.Outcomes, o => o.ProfileType == "machine" && o.Outcome == SelectiveProfileImportOutcome.ConflictsWithExistingProfile);
    }

    /// <summary>
    /// VSQ-4350-08: calibration resolution must not silently hand back a same-named model-agnostic
    /// system machine whose settings conflict with the worker profile; it surfaces the conflict.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_UnscopedSystemMachineWithConflictingSettings_ReturnsConflictError()
    {
        Guid modelId = Guid.NewGuid();
        Guid manufacturerId = Guid.NewGuid();
        MachineProfile conflicting = CreateConflictingStoredMachine();
        Mock<IMachineProfileRepository> machineRepo = CreateConflictingMachineRepo(conflicting);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile> { conflicting });

        Mock<ICatalogService> catalogService = new(MockBehavior.Loose);
        _ = catalogService
            .Setup(c => c.GetModelByIdAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterModelDto(modelId, ModelName, manufacturerId));
        _ = catalogService
            .Setup(c => c.GetManufacturerByIdAsync(manufacturerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ManufacturerDto(manufacturerId, ManufacturerName));
        _ = catalogService
            .Setup(c => c.GetModelAliasesAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SlicerModelAliasDto> { new(Guid.NewGuid(), modelId, ModelName, "OrcaSlicer") });

        ProfilesService svc = CreateService(
            machineRepoOverride: machineRepo.Object,
            catalogServiceOverride: catalogService.Object,
            slicersServiceOverride: CreateOnlineWorkerSlicersService().Object,
            parsingServiceOverride: new ProfileParsingService());

        using HttpClient httpClient = CreateWorkerHttpClient(BuildWorkerProfilesResponseJson(
            ManufacturerName, ModelName, new List<MachineProfileDto> { CreateWorkerMachineProfile() }));

        ResolveProfileForModelResultDto result = await svc.ResolveOrImportProfileForModelAsync(
            httpClient, modelId, ProfileResolutionType.Machine, ModelName, ProfileViewer.Administrator, CancellationToken.None);

        Assert.Null(result.ProfileId);
        Assert.Contains("conflicts with an existing profile", result.Error);
        machineRepo.Verify(
            r => r.TryLinkToPrinterModelAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// VSQ-4350-08d: an equivalent model-agnostic system machine is linked to the requested model
    /// during resolution (the same write the wizard import makes) and its id is returned.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_UnscopedEquivalentSystemMachine_LinksAndReturnsId()
    {
        Guid modelId = Guid.NewGuid();
        MachineProfile equivalent = new()
        {
            Id = Guid.NewGuid(),
            Name = ModelName,
            IsSystem = true,
            IsPublic = true,
            SlicerType = SlicerType.OrcaSlicer,
            Hash = "h",
        };
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile> { equivalent });
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(equivalent);
        _ = machineRepo
            .Setup(r => r.TryLinkToPrinterModelAsync(equivalent.Id, "h", modelId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        ProfilesService svc = CreateUnscopedMachineResolveService(modelId, machineRepo);
        using HttpClient httpClient = CreateWorkerHttpClient(BuildWorkerProfilesResponseJson(
            ManufacturerName, ModelName, new List<MachineProfileDto> { CreateWorkerMachineProfile() }));

        ResolveProfileForModelResultDto result = await svc.ResolveOrImportProfileForModelAsync(
            httpClient, modelId, ProfileResolutionType.Machine, ModelName, ProfileViewer.Administrator, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(equivalent.Id, result.ProfileId);
        machineRepo.Verify(
            r => r.TryLinkToPrinterModelAsync(equivalent.Id, "h", modelId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// VSQ-4350-08e: when the worker is unreachable the conflict check cannot prove anything, so
    /// resolution falls back to the existing model-agnostic row as it did before.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_UnscopedSystemMachineWorkerFails_ReturnsExistingId()
    {
        Guid modelId = Guid.NewGuid();
        MachineProfile unscoped = new()
        {
            Id = Guid.NewGuid(),
            Name = ModelName,
            IsSystem = true,
            IsPublic = true,
            SlicerType = SlicerType.OrcaSlicer,
        };
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile> { unscoped });

        ProfilesService svc = CreateUnscopedMachineResolveService(modelId, machineRepo);
        using HttpClient httpClient = new(new StubHttpMessageHandler(_ => throw new HttpRequestException("worker down")));

        ResolveProfileForModelResultDto result = await svc.ResolveOrImportProfileForModelAsync(
            httpClient, modelId, ProfileResolutionType.Machine, ModelName, ProfileViewer.Administrator, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.False(result.Imported);
        Assert.Equal(unscoped.Id, result.ProfileId);
        machineRepo.Verify(r => r.AddAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static ProfilesService CreateUnscopedMachineResolveService(Guid modelId, Mock<IMachineProfileRepository> machineRepo)
    {
        Guid manufacturerId = Guid.NewGuid();
        Mock<ICatalogService> catalogService = new(MockBehavior.Loose);
        _ = catalogService
            .Setup(c => c.GetModelByIdAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterModelDto(modelId, ModelName, manufacturerId));
        _ = catalogService
            .Setup(c => c.GetManufacturerByIdAsync(manufacturerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ManufacturerDto(manufacturerId, ManufacturerName));
        _ = catalogService
            .Setup(c => c.GetModelAliasesAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SlicerModelAliasDto> { new(Guid.NewGuid(), modelId, ModelName, "OrcaSlicer") });

        return CreateService(
            machineRepoOverride: machineRepo.Object,
            catalogServiceOverride: catalogService.Object,
            slicersServiceOverride: CreateOnlineWorkerSlicersService().Object,
            parsingServiceOverride: new ProfileParsingService());
    }

    /// <summary>
    /// VSQ-4350-08: coverage that exists only for another slicer engine cannot satisfy the
    /// OrcaSlicer import, so the conflict is still reported.
    /// </summary>
    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_ConflictWithOnlyOtherEngineCoverage_ReportsError()
    {
        Guid modelId = Guid.NewGuid();
        Mock<IMachineProfileRepository> machineRepo = CreateConflictingMachineRepo(CreateConflictingStoredMachine());
        _ = machineRepo
            .Setup(r => r.GetPrinterModelIdsWithProfilesAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([modelId]);

        SelectiveProfileImportResultDto result = await ImportSingleMachineAsync(modelId, machineRepo, new ProfileParsingService());

        Assert.Contains("conflicts with an existing profile", result.Error);
        machineRepo.Verify(
            r => r.GetPrinterModelIdsWithProfilesAsync(
                It.Is<IEnumerable<Guid>>(ids => ids.Single() == modelId), SlicerType.OrcaSlicer, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// VSQ-4350-09: a usable machine covering the model suppresses the aggregate import error, but
    /// exact-name resolution must still refuse the specific row proven to conflict.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_ConflictingUnscopedMachineWithModelCovered_ReturnsNoId()
    {
        Guid modelId = Guid.NewGuid();
        MachineProfile conflicting = CreateConflictingStoredMachine();
        Mock<IMachineProfileRepository> machineRepo = CreateConflictingMachineRepo(conflicting);
        _ = machineRepo
            .Setup(r => r.GetPrinterModelIdsWithProfilesAsync(It.IsAny<IEnumerable<Guid>>(), SlicerType.OrcaSlicer, It.IsAny<CancellationToken>()))
            .ReturnsAsync([modelId]);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile> { conflicting });

        ResolveProfileForModelResultDto result = await ResolveUnscopedMachineAsync(modelId, machineRepo);

        Assert.Null(result.ProfileId);
        Assert.Contains("not found or is not compatible", result.Error);
        machineRepo.Verify(
            r => r.TryLinkToPrinterModelAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// VSQ-4350-09: a competing import that links the row to another model before this link
    /// lands must not leak that row's id to this model.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_CompetingLinkToOtherModel_ReturnsNoId()
    {
        Guid modelId = Guid.NewGuid();
        Guid profileId = Guid.NewGuid();
        MachineProfile unscoped = new() { Id = profileId, Name = ModelName, IsSystem = true, IsPublic = true, SlicerType = SlicerType.OrcaSlicer, Hash = "h" };
        MachineProfile linkedElsewhere = new() { Id = profileId, Name = ModelName, IsSystem = true, IsPublic = true, SlicerType = SlicerType.OrcaSlicer, Hash = "h", PrinterModelId = Guid.NewGuid() };
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile> { unscoped });
        _ = machineRepo
            .SetupSequence(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(unscoped)
            .ReturnsAsync(linkedElsewhere);
        _ = machineRepo
            .Setup(r => r.TryLinkToPrinterModelAsync(profileId, "h", modelId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        ResolveProfileForModelResultDto result = await ResolveUnscopedMachineAsync(modelId, machineRepo);

        Assert.Null(result.ProfileId);
        Assert.Contains("not found or is not compatible", result.Error);
    }

    /// <summary>
    /// VSQ-4350-09: when the link succeeds but a competing writer moves the row to another model
    /// before the re-read, the stale pre-check id is not returned.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_LinkedRowMovedBeforeReread_ReturnsNoId()
    {
        Guid modelId = Guid.NewGuid();
        Guid profileId = Guid.NewGuid();
        MachineProfile unscoped = new() { Id = profileId, Name = ModelName, IsSystem = true, IsPublic = true, SlicerType = SlicerType.OrcaSlicer, Hash = "h" };
        MachineProfile movedElsewhere = new() { Id = profileId, Name = ModelName, IsSystem = true, IsPublic = true, SlicerType = SlicerType.OrcaSlicer, Hash = "h", PrinterModelId = Guid.NewGuid() };
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .SetupSequence(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile> { unscoped })
            .ReturnsAsync(new List<MachineProfile> { movedElsewhere });
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(unscoped);
        _ = machineRepo
            .Setup(r => r.TryLinkToPrinterModelAsync(profileId, "h", modelId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        ResolveProfileForModelResultDto result = await ResolveUnscopedMachineAsync(modelId, machineRepo);

        Assert.Null(result.ProfileId);
        Assert.Contains("not found or is not compatible", result.Error);
    }

    /// <summary>
    /// VSQ-4350-09: the first same-name candidate fails to persist and the second proves a conflict;
    /// the earlier failure must not hide that conflict and return the pre-check id.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_PersistenceFailureThenConflict_ReturnsNoId()
    {
        Guid modelId = Guid.NewGuid();
        MachineProfile conflicting = CreateConflictingStoredMachine();
        Mock<IMachineProfileRepository> machineRepo = CreateConflictingMachineRepo(conflicting);
        _ = machineRepo
            .SetupSequence(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("transient"))
            .ReturnsAsync((MachineProfile?)null);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile> { conflicting });

        ResolveProfileForModelResultDto result = await ResolveUnscopedMachineAsync(modelId, machineRepo, modelGroupCount: 2);

        Assert.Null(result.ProfileId);
        Assert.False(string.IsNullOrEmpty(result.Error));
        machineRepo.Verify(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        machineRepo.Verify(
            r => r.TryLinkToPrinterModelAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// VSQ-4350-09, reverse order: the first same-name candidate proves the conflict and the later
    /// one is only a duplicate; the conflict still decides and no id is returned.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_ConflictThenLaterSameNameCandidate_ReturnsNoId()
    {
        Guid modelId = Guid.NewGuid();
        MachineProfile conflicting = CreateConflictingStoredMachine();
        Mock<IMachineProfileRepository> machineRepo = CreateConflictingMachineRepo(conflicting);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile> { conflicting });

        ResolveProfileForModelResultDto result = await ResolveUnscopedMachineAsync(modelId, machineRepo, modelGroupCount: 2);

        Assert.Null(result.ProfileId);
        Assert.False(string.IsNullOrEmpty(result.Error));
        machineRepo.Verify(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// VSQ-4350-09: the first same-name candidate fails to persist and the second finds the row
    /// already linked to another model; the pre-check id must not be returned.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_PersistenceFailureThenOwnedByOtherModel_ReturnsNoId()
    {
        Guid modelId = Guid.NewGuid();
        Guid profileId = Guid.NewGuid();
        MachineProfile unscoped = new() { Id = profileId, Name = ModelName, IsSystem = true, IsPublic = true, SlicerType = SlicerType.OrcaSlicer, Hash = "h" };
        MachineProfile linkedElsewhere = new() { Id = profileId, Name = ModelName, IsSystem = true, IsPublic = true, SlicerType = SlicerType.OrcaSlicer, Hash = "h", PrinterModelId = Guid.NewGuid() };
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile> { unscoped });
        _ = machineRepo
            .SetupSequence(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("transient"))
            .ReturnsAsync(linkedElsewhere);

        ResolveProfileForModelResultDto result = await ResolveUnscopedMachineAsync(modelId, machineRepo, modelGroupCount: 2);

        Assert.Null(result.ProfileId);
        Assert.Contains("not found or is not compatible", result.Error);
        machineRepo.Verify(
            r => r.TryLinkToPrinterModelAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// VSQ-4350-09: an earlier persistence failure does not block a later candidate that links the
    /// equivalent row to this model; resolution still returns that row.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_PersistenceFailureThenEquivalentLink_ReturnsLinkedId()
    {
        Guid modelId = Guid.NewGuid();
        MachineProfile equivalent = new() { Id = Guid.NewGuid(), Name = ModelName, IsSystem = true, IsPublic = true, SlicerType = SlicerType.OrcaSlicer, Hash = "h" };
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile> { equivalent });
        _ = machineRepo
            .SetupSequence(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("transient"))
            .ReturnsAsync(equivalent);
        _ = machineRepo
            .Setup(r => r.TryLinkToPrinterModelAsync(equivalent.Id, "h", modelId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        ResolveProfileForModelResultDto result = await ResolveUnscopedMachineAsync(modelId, machineRepo, modelGroupCount: 2);

        Assert.Null(result.Error);
        Assert.Equal(equivalent.Id, result.ProfileId);
        machineRepo.Verify(
            r => r.TryLinkToPrinterModelAsync(equivalent.Id, "h", modelId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static async Task<ResolveProfileForModelResultDto> ResolveUnscopedMachineAsync(
        Guid modelId, Mock<IMachineProfileRepository> machineRepo, int modelGroupCount = 1)
    {
        ProfilesService svc = CreateUnscopedMachineResolveService(modelId, machineRepo);
        using HttpClient httpClient = CreateWorkerHttpClient(BuildWorkerProfilesResponseJson(
            ManufacturerName, ModelName, new List<MachineProfileDto> { CreateWorkerMachineProfile() },
            modelGroupCount: modelGroupCount));
        return await svc.ResolveOrImportProfileForModelAsync(
            httpClient, modelId, ProfileResolutionType.Machine, ModelName, ProfileViewer.Administrator, CancellationToken.None);
    }

    private static MachineProfile CreateConflictingStoredMachine()
    {
        MachineProfileDto differentSettings = CreateWorkerMachineProfile();
        differentSettings.NozzleDiameter = 0.6;
        return new MachineProfile
        {
            Id = Guid.NewGuid(),
            Name = ModelName,
            IsSystem = true,
            IsPublic = true,
            SlicerType = SlicerType.OrcaSlicer,
            RawJson = JsonSerializer.Serialize(differentSettings),
        };
    }

    private static Mock<IMachineProfileRepository> CreateConflictingMachineRepo(MachineProfile conflicting)
    {
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MachineProfile?)null);
        _ = machineRepo
            .Setup(r => r.GetUnownedByNameAsync(ModelName, SlicerType.OrcaSlicer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(conflicting);
        _ = machineRepo
            .Setup(r => r.GetPrinterModelIdsWithProfilesAsync(It.IsAny<IEnumerable<Guid>>(), SlicerType.OrcaSlicer, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return machineRepo;
    }

    private static Mock<Farm.Slicer.Module.Services.ISlicersService> CreateOnlineWorkerSlicersService()
    {
        Mock<Farm.Slicer.Module.Services.ISlicersService> slicersService = new(MockBehavior.Loose);
        _ = slicersService
            .Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SlicerService>
            {
                new()
                {
                    Name = "orca",
                    SlicerType = 1,
                    Host = "http://worker",
                    Status = "Online",
                    LastSeen = DateTime.UtcNow,
                    Version = Farm.Infrastructure.PrinterCalibration.CalibrationContractConstants.SlicerVersion,
                    CapabilitiesJson = $"[\"{Farm.Infrastructure.PrinterCalibration.CalibrationContractConstants.UpstreamSlicerCapability}\"]"
                }
            });
        return slicersService;
    }

    private static MachineProfileDto CreateWorkerMachineProfile() =>
        new() { Name = ModelName, Manufacturer = ManufacturerName, PrinterModel = ModelName };

    private static async Task<SelectiveProfileImportResultDto> ImportSingleMachineAsync(
        Guid modelId,
        Mock<IMachineProfileRepository> machineRepo,
        IProfileParsingService? parsingServiceOverride = null,
        MachineProfileDto? workerProfile = null,
        IReadOnlyList<ProcessProfileDto>? processProfiles = null)
    {
        Mock<ICatalogService> catalogService = new(MockBehavior.Loose);
        _ = catalogService
            .Setup(c => c.GetModelByIdAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterModelDto(modelId, ModelName, Guid.NewGuid()));
        _ = catalogService
            .Setup(c => c.GetModelAliasesAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SlicerModelAliasDto> { new(Guid.NewGuid(), modelId, ModelName, "OrcaSlicer") });

        Mock<Farm.Slicer.Module.Services.ISlicersService> slicersService = new(MockBehavior.Loose);
        _ = slicersService
            .Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SlicerService>
            {
                new()
                {
                    Name = "orca",
                    SlicerType = 1,
                    Host = "http://worker",
                    Status = "Online",
                    LastSeen = DateTime.UtcNow,
                    Version = Farm.Infrastructure.PrinterCalibration.CalibrationContractConstants.SlicerVersion,
                    CapabilitiesJson = $"[\"{Farm.Infrastructure.PrinterCalibration.CalibrationContractConstants.UpstreamSlicerCapability}\"]"
                }
            });

        Mock<IProfileParsingService> parsingService = new(MockBehavior.Loose);
        _ = parsingService
            .Setup(p => p.ParseAndPrepare(It.IsAny<string>()))
            .Returns((string json) => (json, json, "hash"));

        ProfilesService svc = CreateService(
            machineRepoOverride: machineRepo.Object,
            catalogServiceOverride: catalogService.Object,
            slicersServiceOverride: slicersService.Object,
            parsingServiceOverride: parsingServiceOverride ?? parsingService.Object);

        using HttpClient httpClient = CreateWorkerHttpClient(BuildWorkerProfilesResponseJson(
            ManufacturerName,
            ModelName,
            new List<MachineProfileDto> { workerProfile ?? CreateWorkerMachineProfile() },
            processProfiles));

        return await svc.ImportSelectedProfilesForModelAsync(
            httpClient,
            modelId,
            new SelectiveProfileImportRequest
            {
                ManufacturerName = ManufacturerName,
                SelectedMachineProfiles = new List<string> { ModelName },
                SelectedProcessProfiles = processProfiles?.Select(p => p.Name).ToList() ?? new List<string>(),
            },
            CancellationToken.None);
    }

    /// <summary>
    /// Same-named process profiles are not unique in this codebase — OrcaSlicer ships process
    /// profiles with the same display name scoped to different printer models (review finding on
    /// #2004: <c>Name</c> alone is not a unique key for <see cref="ProcessProfile"/>/
    /// <see cref="FilamentProfile"/>, mirroring <c>SliceJobController.SelectCompatibleProfile</c>).
    /// When two same-named process profiles exist — one scoped to the requested model, one scoped
    /// to a different model — resolution must return the model-scoped candidate, not just the
    /// first name match, and must not touch the worker.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_DuplicateNameAcrossModels_ReturnsModelScopedCandidate()
    {
        Guid modelId = Guid.NewGuid();
        Guid otherModelId = Guid.NewGuid();
        const string ProcessName = "0.20mm Standard";

        Guid correctProfileId = Guid.NewGuid();
        Guid wrongProfileId = Guid.NewGuid();
        List<ProcessProfile> existingProcesses = new()
        {
            new ProcessProfile { Id = wrongProfileId, Name = ProcessName, SlicerType = SlicerType.OrcaSlicer, PrinterModelId = otherModelId, Hash = "hash-wrong" },
            new ProcessProfile { Id = correctProfileId, Name = ProcessName, SlicerType = SlicerType.OrcaSlicer, PrinterModelId = modelId, Hash = "hash-correct" }
        };

        Mock<IProcessProfileRepository> processRepo = new(MockBehavior.Strict);
        _ = processRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(existingProcesses);

        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Strict);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile>());

        Mock<ICatalogService> catalogService = new(MockBehavior.Strict);
        Mock<Farm.Slicer.Module.Services.ISlicersService> slicersService = new(MockBehavior.Strict);

        ProfilesService svc = CreateService(
            processRepoOverride: processRepo.Object,
            machineRepoOverride: machineRepo.Object,
            catalogServiceOverride: catalogService.Object,
            slicersServiceOverride: slicersService.Object);

        using HttpClient httpClient = new(new StubHttpMessageHandler(_ => throw new InvalidOperationException("Worker should not be called when a model-scoped candidate already exists")));

        ResolveProfileForModelResultDto result = await svc.ResolveOrImportProfileForModelAsync(
            httpClient, modelId, ProfileResolutionType.Process, ProcessName, ProfileViewer.Administrator, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.False(result.Imported);
        Assert.Equal(correctProfileId, result.ProfileId);

        catalogService.VerifyNoOtherCalls();
        slicersService.VerifyNoOtherCalls();
    }

    /// <summary>
    /// Filament profiles are unique on <c>(Name, Material, SlicerType)</c>, not <c>Name</c> alone —
    /// OrcaSlicer legally ships same-named filaments in different materials (see
    /// <c>ProfilesServiceRealRepositorySeedTests.SeedSystemProfiles_BundleHasSameFilamentNameInTwoMaterials_ImportsBoth</c>).
    /// <see cref="FilamentProfile"/> has no <c>PrinterModelId</c>, so when two same-named filaments
    /// both declare the requested model's machine in <c>CompatiblePrinters</c> (review finding on
    /// #2004: name + CompatiblePrinters alone cannot tell the materials apart), resolution must
    /// refuse to guess which one the caller meant rather than silently handing back an arbitrary
    /// one — a caller asking to calibrate with one material must never be handed the Guid for a
    /// same-named profile in a different material.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_AmbiguousSameNameFilamentsDifferByMaterial_DoesNotGuessWrongProfile()
    {
        Guid modelId = Guid.NewGuid();
        const string FilamentName = "Prusa Generic";
        const string MachineName = "Qidi X-Plus 4 0.4 nozzle";

        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Strict);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile>
            {
                new() { Id = Guid.NewGuid(), Name = MachineName, SlicerType = SlicerType.OrcaSlicer, PrinterModelId = modelId, Hash = "hash-machine" }
            });

        List<FilamentProfile> existingFilaments = new()
        {
            new FilamentProfile { Id = Guid.NewGuid(), Name = FilamentName, Material = "PLA", SlicerType = SlicerType.OrcaSlicer, CompatiblePrinters = MachineName, Hash = "hash-pla" },
            new FilamentProfile { Id = Guid.NewGuid(), Name = FilamentName, Material = "PETG", SlicerType = SlicerType.OrcaSlicer, CompatiblePrinters = MachineName, Hash = "hash-petg" }
        };
        Mock<IFilamentProfileRepository> filamentRepo = new(MockBehavior.Strict);
        _ = filamentRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(existingFilaments);

        Mock<ICatalogService> catalogService = new(MockBehavior.Loose);
        _ = catalogService
            .Setup(c => c.GetModelByIdAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterModelDto(modelId, ModelName, Guid.NewGuid()));

        ProfilesService svc = CreateService(
            machineRepoOverride: machineRepo.Object,
            filamentRepoOverride: filamentRepo.Object,
            catalogServiceOverride: catalogService.Object);

        using HttpClient httpClient = new(new StubHttpMessageHandler(_ => throw new InvalidOperationException("Worker should not be called; this test asserts the ambiguity is surfaced as an error, not a worker retry")));

        ResolveProfileForModelResultDto result = await svc.ResolveOrImportProfileForModelAsync(
            httpClient, modelId, ProfileResolutionType.Filament, FilamentName, ProfileViewer.Administrator, CancellationToken.None);

        // Neither the DB lookup nor the (attempted) import may silently pick one of the two
        // ambiguous rows — an explicit error is the only acceptable outcome here.
        Assert.NotNull(result.Error);
        Assert.Null(result.ProfileId);
    }

    /// <summary>
    /// #3192 review finding R3196-B01: filament names are unique per owner, so a caller may own a
    /// same-named copy of a stock filament that declares the same compatible printers. That copy
    /// must not make the stock row ambiguous; the caller's own row wins.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_CallerOwnsSameNameFilamentAsStock_ReturnsCallersOwnRow()
    {
        Guid modelId = Guid.NewGuid();
        Guid callerId = Guid.NewGuid();
        Guid stockId = Guid.NewGuid();
        Guid ownId = Guid.NewGuid();

        ProfilesService svc = CreateSameNameFilamentService(modelId, new List<FilamentProfile>
        {
            SameNameFilament(stockId, ownerId: null),
            SameNameFilament(ownId, ownerId: callerId),
        });

        using HttpClient httpClient = new(new StubHttpMessageHandler(_ => throw new InvalidOperationException("Worker should not be called for an already-imported profile")));

        ResolveProfileForModelResultDto result = await svc.ResolveOrImportProfileForModelAsync(
            httpClient, modelId, ProfileResolutionType.Filament, SameNameFilamentName, new ProfileViewer(callerId, false), CancellationToken.None);

        Assert.Null(result.Error);
        Assert.False(result.Imported);
        Assert.Equal(ownId, result.ProfileId);
    }

    /// <summary>
    /// #3192 review finding R3196-B01: an administrator can see every user's private filament
    /// rows. Another user's private same-named row must not make the stock row ambiguous for the
    /// administrator, and must never be resolved in place of it.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_AdminSeesOtherUsersSameNamePrivateFilament_ReturnsStockRow()
    {
        Guid modelId = Guid.NewGuid();
        Guid stockId = Guid.NewGuid();

        ProfilesService svc = CreateSameNameFilamentService(modelId, new List<FilamentProfile>
        {
            SameNameFilament(stockId, ownerId: null),
            SameNameFilament(Guid.NewGuid(), ownerId: Guid.NewGuid()),
        });

        using HttpClient httpClient = new(new StubHttpMessageHandler(_ => throw new InvalidOperationException("Worker should not be called for an already-imported profile")));

        ResolveProfileForModelResultDto result = await svc.ResolveOrImportProfileForModelAsync(
            httpClient, modelId, ProfileResolutionType.Filament, SameNameFilamentName, ProfileViewer.Administrator, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.False(result.Imported);
        Assert.Equal(stockId, result.ProfileId);
    }

    /// <summary>
    /// #3192 review finding R3196-B08: ownership only breaks ties after compatibility narrowing. A
    /// caller's own same-named row that is scoped to a different printer, or declares no printers
    /// at all, must not shadow a stock row that explicitly declares the requested model's machine.
    /// </summary>
    [Theory]
    [InlineData("Some Other Printer 0.4 nozzle")]
    [InlineData(null)]
    public async Task ResolveOrImportProfileForModelAsync_CallerOwnsLessSpecificSameNameFilament_ReturnsCompatibleStockRow(string? ownCompatiblePrinters)
    {
        Guid modelId = Guid.NewGuid();
        Guid callerId = Guid.NewGuid();
        Guid stockId = Guid.NewGuid();

        ProfilesService svc = CreateSameNameFilamentService(modelId, new List<FilamentProfile>
        {
            SameNameFilament(stockId, ownerId: null),
            SameNameFilament(Guid.NewGuid(), ownerId: callerId, compatiblePrinters: ownCompatiblePrinters),
        });

        using HttpClient httpClient = new(new StubHttpMessageHandler(_ => throw new InvalidOperationException("Worker should not be called for an already-imported profile")));

        ResolveProfileForModelResultDto result = await svc.ResolveOrImportProfileForModelAsync(
            httpClient, modelId, ProfileResolutionType.Filament, SameNameFilamentName, new ProfileViewer(callerId, false), CancellationToken.None);

        Assert.Null(result.Error);
        Assert.False(result.Imported);
        Assert.Equal(stockId, result.ProfileId);
    }

    /// <summary>
    /// #3198: machine and process names are unique per owner, so the caller's own same-named,
    /// model-scoped copy and the stock row can coexist. The caller's own row wins.
    /// </summary>
    [Theory]
    [InlineData(ProfileResolutionType.Machine)]
    [InlineData(ProfileResolutionType.Process)]
    public async Task ResolveOrImportProfileForModelAsync_CallerOwnsSameNameMachineOrProcessAsStock_ReturnsCallersOwnRow(ProfileResolutionType type)
    {
        Guid modelId = Guid.NewGuid();
        Guid callerId = Guid.NewGuid();
        Guid ownId = Guid.NewGuid();

        ProfilesService svc = CreateSameNameMachineProcessService(type, modelId, stockId: Guid.NewGuid(), (ownId, callerId, modelId));

        ResolveProfileForModelResultDto result = await ResolveSameNameAsync(svc, type, modelId, new ProfileViewer(callerId, false));

        Assert.Null(result.Error);
        Assert.False(result.Imported);
        Assert.Equal(ownId, result.ProfileId);
    }

    /// <summary>
    /// #3198: an administrator can see every user's private machine and process rows. Another
    /// user's private same-named row must not make the stock row ambiguous, nor replace it.
    /// </summary>
    [Theory]
    [InlineData(ProfileResolutionType.Machine)]
    [InlineData(ProfileResolutionType.Process)]
    public async Task ResolveOrImportProfileForModelAsync_AdminSeesOtherUsersSameNamePrivateMachineOrProcess_ReturnsStockRow(ProfileResolutionType type)
    {
        Guid modelId = Guid.NewGuid();
        Guid stockId = Guid.NewGuid();

        ProfilesService svc = CreateSameNameMachineProcessService(type, modelId, stockId, (Guid.NewGuid(), Guid.NewGuid(), modelId));

        ResolveProfileForModelResultDto result = await ResolveSameNameAsync(svc, type, modelId, ProfileViewer.Administrator);

        Assert.Null(result.Error);
        Assert.False(result.Imported);
        Assert.Equal(stockId, result.ProfileId);
    }

    /// <summary>
    /// #3198: ownership only breaks ties after compatibility narrowing (as R3196-B08 for filaments).
    /// A caller's own same-named row scoped to a different printer model must not shadow a stock
    /// row scoped to the requested model.
    /// </summary>
    [Theory]
    [InlineData(ProfileResolutionType.Machine)]
    [InlineData(ProfileResolutionType.Process)]
    public async Task ResolveOrImportProfileForModelAsync_CallerOwnsSameNameMachineOrProcessForOtherModel_ReturnsCompatibleStockRow(ProfileResolutionType type)
    {
        Guid modelId = Guid.NewGuid();
        Guid callerId = Guid.NewGuid();
        Guid stockId = Guid.NewGuid();

        ProfilesService svc = CreateSameNameMachineProcessService(type, modelId, stockId, (Guid.NewGuid(), callerId, Guid.NewGuid()));

        ResolveProfileForModelResultDto result = await ResolveSameNameAsync(svc, type, modelId, new ProfileViewer(callerId, false));

        Assert.Null(result.Error);
        Assert.False(result.Imported);
        Assert.Equal(stockId, result.ProfileId);
    }

    private const string SameNameProcessName = "0.20mm Standard @Qidi";

    private static async Task<ResolveProfileForModelResultDto> ResolveSameNameAsync(
        ProfilesService svc, ProfileResolutionType type, Guid modelId, ProfileViewer viewer)
    {
        using HttpClient httpClient = new(new StubHttpMessageHandler(_ => throw new InvalidOperationException("Worker should not be called for an already-imported profile")));
        string name = type == ProfileResolutionType.Machine ? SameNameMachineName : SameNameProcessName;
        return await svc.ResolveOrImportProfileForModelAsync(httpClient, modelId, type, name, viewer, CancellationToken.None);
    }

    /// <summary>
    /// Builds a service whose repositories hold a stock machine (and, for processes, a stock
    /// process) scoped to <paramref name="modelId"/>, plus one owned same-named row of the
    /// requested type.
    /// </summary>
    private static ProfilesService CreateSameNameMachineProcessService(
        ProfileResolutionType type, Guid modelId, Guid stockId, (Guid Id, Guid OwnerId, Guid ModelId) owned)
    {
        bool machine = type == ProfileResolutionType.Machine;
        List<MachineProfile> machines =
        [
            new() { Id = machine ? stockId : Guid.NewGuid(), Name = SameNameMachineName, SlicerType = SlicerType.OrcaSlicer, PrinterModelId = modelId, IsSystem = true, Hash = "hash-machine" }
        ];
        List<ProcessProfile> processes = [];
        if (machine)
        {
            machines.Add(new() { Id = owned.Id, Name = SameNameMachineName, SlicerType = SlicerType.OrcaSlicer, PrinterModelId = owned.ModelId, CreatedByUserId = owned.OwnerId, Hash = $"hash-{owned.Id}" });
        }
        else
        {
            processes.Add(new() { Id = stockId, Name = SameNameProcessName, SlicerType = SlicerType.OrcaSlicer, PrinterModelId = modelId, IsSystem = true, Hash = "hash-stock-process" });
            processes.Add(new() { Id = owned.Id, Name = SameNameProcessName, SlicerType = SlicerType.OrcaSlicer, PrinterModelId = owned.ModelId, CreatedByUserId = owned.OwnerId, Hash = $"hash-{owned.Id}" });
        }

        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Strict);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(machines);

        Mock<IProcessProfileRepository> processRepo = new(MockBehavior.Strict);
        _ = processRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(processes);

        return CreateService(
            processRepoOverride: processRepo.Object,
            machineRepoOverride: machineRepo.Object,
            catalogServiceOverride: new Mock<ICatalogService>(MockBehavior.Strict).Object);
    }

    private const string SameNameFilamentName = "Generic PLA";
    private const string SameNameMachineName = "Qidi X-Plus 4 0.4 nozzle";

    private static FilamentProfile SameNameFilament(Guid id, Guid? ownerId, string? compatiblePrinters = SameNameMachineName) => new()
    {
        Id = id,
        Name = SameNameFilamentName,
        Material = "PLA",
        SlicerType = SlicerType.OrcaSlicer,
        CompatiblePrinters = compatiblePrinters,
        IsSystem = ownerId is null,
        CreatedByUserId = ownerId,
        Hash = $"hash-{id}"
    };

    private static ProfilesService CreateSameNameFilamentService(Guid modelId, List<FilamentProfile> filaments)
    {
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Strict);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MachineProfile>
            {
                new() { Id = Guid.NewGuid(), Name = SameNameMachineName, SlicerType = SlicerType.OrcaSlicer, PrinterModelId = modelId, IsSystem = true, Hash = "hash-machine" }
            });

        Mock<IFilamentProfileRepository> filamentRepo = new(MockBehavior.Strict);
        _ = filamentRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(filaments);

        return CreateService(
            machineRepoOverride: machineRepo.Object,
            filamentRepoOverride: filamentRepo.Object,
            catalogServiceOverride: new Mock<ICatalogService>(MockBehavior.Strict).Object);
    }

    /// <summary>
    /// TOCTOU race (#2004 review finding): if a concurrent caller imports the same profile between
    /// this call's initial "not yet imported" lookup and its worker-backed import attempt,
    /// <c>Persist*ProfileAsync</c>'s duplicate check reports the row as <c>Skipped</c> rather than
    /// newly <c>Imported</c> — leaving <c>TotalImported == 0</c> even though the profile now exists.
    /// Resolution must re-check the DB before declaring failure, so the loser of the race still
    /// gets back a usable Guid instead of a false "not found or incompatible" error.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_ConcurrentImportWonByAnotherCaller_ReturnsExistingIdInsteadOfError()
    {
        Guid modelId = Guid.NewGuid();
        Guid manufacturerId = Guid.NewGuid();
        Guid winningProfileId = Guid.NewGuid();

        // First lookup (short-circuit): nothing imported yet. Second lookup (after the "import"
        // attempt below reports zero new imports): another caller has since persisted the row.
        int machineLookupCall = 0;
        Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
        _ = machineRepo
            .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                machineLookupCall++;
                return machineLookupCall == 1
                    ? new List<MachineProfile>()
                    : new List<MachineProfile>
                    {
                        new() { Id = winningProfileId, Name = ModelName, SlicerType = SlicerType.OrcaSlicer, PrinterModelId = modelId, Hash = "hash-won-race" }
                    };
            });

        // Simulates the winner of the race: PersistMachineProfileAsync's duplicate check
        // (checkDuplicates: true) finds a hash match already persisted as a system OrcaSlicer
        // profile already linked to this model, so it returns false (Skipped) rather than
        // throwing or setting importResult.Error — exactly the ambiguous "Skipped" signal the
        // real race produces.
        _ = machineRepo
            .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MachineProfile
            {
                Id = winningProfileId,
                Name = ModelName,
                SlicerType = SlicerType.OrcaSlicer,
                IsSystem = true,
                PrinterModelId = modelId,
                Hash = "hash-won-race"
            });

        Mock<ICatalogService> catalogService = new(MockBehavior.Loose);
        _ = catalogService
            .Setup(c => c.GetModelByIdAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterModelDto(modelId, ModelName, manufacturerId));
        _ = catalogService
            .Setup(c => c.GetManufacturerByIdAsync(manufacturerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ManufacturerDto(manufacturerId, ManufacturerName));
        _ = catalogService
            .Setup(c => c.GetModelAliasesAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SlicerModelAliasDto> { new(Guid.NewGuid(), modelId, ModelName, "OrcaSlicer") });

        Mock<Farm.Slicer.Module.Services.ISlicersService> slicersService = new(MockBehavior.Loose);
        _ = slicersService
            .Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SlicerService>
            {
                new()
                {
                    Name = "orca",
                    SlicerType = 1,
                    Host = "http://worker",
                    Status = "Online",
                    LastSeen = DateTime.UtcNow,
                    Version = Farm.Infrastructure.PrinterCalibration.CalibrationContractConstants.SlicerVersion,
                    CapabilitiesJson = $"[\"{Farm.Infrastructure.PrinterCalibration.CalibrationContractConstants.UpstreamSlicerCapability}\"]"
                }
            });

        Mock<IProfileParsingService> parsingService = new(MockBehavior.Loose);
        _ = parsingService
            .Setup(p => p.ParseAndPrepare(It.IsAny<string>()))
            .Returns((string json) => (json, json, "hash-won-race"));

        ProfilesService svc = CreateService(
            machineRepoOverride: machineRepo.Object,
            catalogServiceOverride: catalogService.Object,
            slicersServiceOverride: slicersService.Object,
            parsingServiceOverride: parsingService.Object);

        // Worker catalog has a matching machine profile for this name, so the import attempt
        // proceeds to the persist step — where the duplicate check above reports it as already
        // persisted (Skipped, TotalImported == 0), simulating a concurrent caller having already
        // won the race for this exact profile.
        MachineProfileDto workerMachineProfile = new()
        {
            Name = ModelName,
            Manufacturer = ManufacturerName,
            PrinterModel = ModelName
        };

        using HttpClient httpClient = CreateWorkerHttpClient(BuildWorkerProfilesResponseJson(
            ManufacturerName,
            ModelName,
            new List<MachineProfileDto> { workerMachineProfile }));

        ResolveProfileForModelResultDto result = await svc.ResolveOrImportProfileForModelAsync(
            httpClient, modelId, ProfileResolutionType.Machine, ModelName, ProfileViewer.Administrator, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.False(result.Imported);
        Assert.Equal(winningProfileId, result.ProfileId);
    }

    private const string MicronCatalogManufacturer = "PrintersForAnts";
    private const string MicronModelName = "Micron 180";
    private const string MicronWorkerVendor = "PrintFarmer-0123456789abcdef0123456789abcdef";
    private const string MicronMachineName = "Micron 180 0.4 nozzle";
    private const string MicronProcessName = "0.06mm Fine 0.4 nozzle @Micron 180";

    /// <summary>
    /// "Save as custom" of a Micron 180 default process profile failed with "Manufacturer
    /// 'PrintersForAnts' not found in worker profiles": Micron has no stock OrcaSlicer vendor, so
    /// its profiles live in a rendered custom family bundle keyed "PrintFarmer-{familyId}" rather
    /// than the catalog manufacturer name. Resolution must find the alias-matched bucket, import
    /// the compatible process with its worker-resolved settings, and resolve the persisted row
    /// again on the next call without contacting the worker.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_CustomFamilyVendorDiffersFromCatalog_ImportsProcessAndReusesIt()
    {
        MicronHarness harness = new();
        ProcessProfileDto micronProcess = MicronProcess(layerHeight: 0.06, MicronMachineName);
        ProcessProfileDto unrelatedSameName = MicronProcess(layerHeight: 0.3, "Voron 2.4 350 0.4 nozzle");

        using HttpClient httpClient = CreateMicronWorkerHttpClient(new Dictionary<string, (MachineProfileDto[], ProcessProfileDto[])>
        {
            [MicronWorkerVendor] = ([MicronMachine()], [micronProcess]),
            ["Voron"] = ([new MachineProfileDto { Name = "Voron 2.4 350 0.4 nozzle", Manufacturer = "Voron", PrinterModel = "Voron 2.4 350" }], [unrelatedSameName])
        });

        ResolveProfileForModelResultDto result = await harness.Service.ResolveOrImportProfileForModelAsync(
            httpClient, harness.ModelId, ProfileResolutionType.Process, MicronProcessName, new ProfileViewer(Guid.NewGuid(), false), CancellationToken.None);

        Assert.Null(result.Error);
        Assert.True(result.Imported);
        ProcessProfile persisted = Assert.Single(harness.Processes);
        Assert.Equal(result.ProfileId, persisted.Id);
        Assert.Equal(harness.ModelId, persisted.PrinterModelId);
        Assert.Equal(MicronMachineName, persisted.CompatiblePrinters);
        Assert.Equal(0.06, persisted.LayerHeight);
        Assert.True(persisted.IsSystem);
        Assert.Null(persisted.CreatedByUserId);

        using HttpClient noWorker = new(new StubHttpMessageHandler(_ => throw new InvalidOperationException("Worker should not be called for an already-imported profile")));
        ResolveProfileForModelResultDto reused = await harness.Service.ResolveOrImportProfileForModelAsync(
            noWorker, harness.ModelId, ProfileResolutionType.Process, MicronProcessName, new ProfileViewer(Guid.NewGuid(), false), CancellationToken.None);

        Assert.Null(reused.Error);
        Assert.False(reused.Imported);
        Assert.Equal(persisted.Id, reused.ProfileId);
    }

    /// <summary>
    /// A machine imported from a custom family bundle is attributed to the catalog manufacturer,
    /// not the opaque worker bundle name.
    /// </summary>
    [Fact]
    public async Task ResolveOrImportProfileForModelAsync_CustomFamilyMachine_AttributesCatalogManufacturer()
    {
        MicronHarness harness = new();
        using HttpClient httpClient = CreateMicronWorkerHttpClient(new Dictionary<string, (MachineProfileDto[], ProcessProfileDto[])>
        {
            [MicronWorkerVendor] = ([MicronMachine()], [])
        });

        ResolveProfileForModelResultDto result = await harness.Service.ResolveOrImportProfileForModelAsync(
            httpClient, harness.ModelId, ProfileResolutionType.Machine, MicronMachineName, ProfileViewer.Administrator, CancellationToken.None);

        Assert.Null(result.Error);
        MachineProfile machine = Assert.Single(harness.Machines);
        Assert.Equal(MicronCatalogManufacturer, machine.Manufacturer);
        Assert.Equal(harness.ModelId, machine.PrinterModelId);
    }

    /// <summary>
    /// Vendor bucket selection must not widen what is importable: a same-named process that is
    /// only compatible with another vendor's machine, whether it sits in an unrelated bucket or in
    /// the alias-matched bucket, is never substituted.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveOrImportProfileForModelAsync_SameNameProcessIncompatibleWithAliasMachines_IsNotImported(bool inAliasBucket)
    {
        MicronHarness harness = new();
        ProcessProfileDto incompatible = MicronProcess(layerHeight: 0.3, "Voron 2.4 350 0.4 nozzle");
        Dictionary<string, (MachineProfileDto[], ProcessProfileDto[])> buckets = inAliasBucket
            ? new() { [MicronWorkerVendor] = ([MicronMachine()], [incompatible]) }
            : new()
            {
                [MicronWorkerVendor] = ([MicronMachine()], []),
                ["Voron"] = ([new MachineProfileDto { Name = "Voron 2.4 350 0.4 nozzle", Manufacturer = "Voron", PrinterModel = "Voron 2.4 350" }], [incompatible])
            };
        using HttpClient httpClient = CreateMicronWorkerHttpClient(buckets);

        ResolveProfileForModelResultDto result = await harness.Service.ResolveOrImportProfileForModelAsync(
            httpClient, harness.ModelId, ProfileResolutionType.Process, MicronProcessName, ProfileViewer.Administrator, CancellationToken.None);

        Assert.Null(result.ProfileId);
        Assert.Contains("not found or is not compatible", result.Error, StringComparison.Ordinal);
        Assert.Empty(harness.Processes);
    }

    /// <summary>
    /// Conflicting compatible profiles resolve from the catalog bucket first, then alias buckets
    /// in ordinal key order, regardless of the worker dictionary's insertion order.
    /// </summary>
    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_ConflictingProcessNames_PrefersCatalogThenOrdinalBucket()
    {
        const string aliasOnlyProcessName = "0.12mm Standard @Micron 180";
        MicronHarness harness = new();
        using HttpClient httpClient = CreateMicronWorkerHttpClient(new Dictionary<string, (MachineProfileDto[], ProcessProfileDto[])>
        {
            ["PrintFarmer-z"] = ([MicronMachine()], [
                MicronProcess(0.3, MicronMachineName, aliasOnlyProcessName),
                MicronProcess(0.2, MicronMachineName)
            ]),
            [MicronCatalogManufacturer] = ([MicronMachine()], [MicronProcess(0.06, MicronMachineName)]),
            ["PrintFarmer-a"] = ([MicronMachine()], [
                MicronProcess(0.08, MicronMachineName, aliasOnlyProcessName),
                MicronProcess(0.1, MicronMachineName)
            ])
        });

        SelectiveProfileImportRequest request = new() { ManufacturerName = MicronCatalogManufacturer };
        request.SelectedProcessProfiles.Add(MicronProcessName);
        request.SelectedProcessProfiles.Add(aliasOnlyProcessName);

        SelectiveProfileImportResultDto result = await harness.Service.ImportSelectedProfilesForModelAsync(
            httpClient, harness.ModelId, request, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(2, result.ProcessProfilesImported);
        Assert.Equal(2, harness.Processes.Count);
        Assert.Equal(0.06, Assert.Single(harness.Processes, profile => profile.Name == MicronProcessName).LayerHeight);
        Assert.Equal(0.08, Assert.Single(harness.Processes, profile => profile.Name == aliasOnlyProcessName).LayerHeight);
    }

    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_ConflictingProcessNames_UsesOrdinalModelOrder()
    {
        MicronHarness harness = new();
        using HttpClient httpClient = CreateMicronWorkerHttpClient(
            new Dictionary<string, (MachineProfileDto[], ProcessProfileDto[])>
            {
                [MicronCatalogManufacturer] = ([MicronMachine()], [])
            },
            modelGroups: new Dictionary<string, PrinterModelProfilesDto[]>
            {
                [MicronCatalogManufacturer] =
                [
                    new()
                    {
                        Name = "Later model",
                        ModelId = "model-z",
                        MachineProfiles = [MicronMachine()],
                        ProcessProfiles = [MicronProcess(0.3, MicronMachineName)]
                    },
                    new()
                    {
                        Name = "Earlier model",
                        ModelId = "model-a",
                        MachineProfiles = [MicronMachine()],
                        ProcessProfiles = [MicronProcess(0.06, MicronMachineName)]
                    }
                ]
            });

        SelectiveProfileImportRequest request = new() { ManufacturerName = MicronCatalogManufacturer };
        request.SelectedProcessProfiles.Add(MicronProcessName);

        SelectiveProfileImportResultDto result = await harness.Service.ImportSelectedProfilesForModelAsync(
            httpClient, harness.ModelId, request, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(0.06, Assert.Single(harness.Processes).LayerHeight);
        Assert.Equal(1, result.Skipped);
    }

    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_ProcessPersistFailure_AllowsLaterDuplicateCandidate()
    {
        MicronHarness harness = new(failFirstProcessAdd: true);
        using HttpClient httpClient = CreateMicronWorkerHttpClient(new Dictionary<string, (MachineProfileDto[], ProcessProfileDto[])>
        {
            [MicronCatalogManufacturer] = ([MicronMachine()], [
                MicronProcess(0.06, MicronMachineName),
                MicronProcess(0.08, MicronMachineName)
            ])
        });

        SelectiveProfileImportRequest request = new() { ManufacturerName = MicronCatalogManufacturer };
        request.SelectedProcessProfiles.Add(MicronProcessName);

        SelectiveProfileImportResultDto result = await harness.Service.ImportSelectedProfilesForModelAsync(
            httpClient, harness.ModelId, request, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(1, result.ProcessProfilesImported);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0.08, Assert.Single(harness.Processes).LayerHeight);
    }

    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_ProcessHashDuplicate_AllowsLaterCandidateForModel()
    {
        MicronHarness harness = new(duplicateFirstProcessByHash: true);
        using HttpClient httpClient = CreateMicronWorkerHttpClient(new Dictionary<string, (MachineProfileDto[], ProcessProfileDto[])>
        {
            [MicronCatalogManufacturer] = ([MicronMachine()], [
                MicronProcess(0.06, MicronMachineName),
                MicronProcess(0.08, MicronMachineName)
            ])
        });

        SelectiveProfileImportRequest request = new() { ManufacturerName = MicronCatalogManufacturer };
        request.SelectedProcessProfiles.Add(MicronProcessName);

        SelectiveProfileImportResultDto result = await harness.Service.ImportSelectedProfilesForModelAsync(
            httpClient, harness.ModelId, request, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(1, result.ProcessProfilesImported);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0.08, Assert.Single(harness.Processes).LayerHeight);
    }

    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_DuplicateMachineNames_ArePersistedOnce()
    {
        MicronHarness harness = new();
        using HttpClient httpClient = CreateMicronWorkerHttpClient(new Dictionary<string, (MachineProfileDto[], ProcessProfileDto[])>
        {
            ["PrintFarmer-z"] = ([MicronMachine()], []),
            ["PrintFarmer-a"] = ([MicronMachine()], [])
        });

        SelectiveProfileImportRequest request = new() { ManufacturerName = MicronCatalogManufacturer };
        request.SelectedMachineProfiles.Add(MicronMachineName);

        SelectiveProfileImportResultDto result = await harness.Service.ImportSelectedProfilesForModelAsync(
            httpClient, harness.ModelId, request, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(1, result.MachineProfilesImported);
        Assert.Equal(1, result.Skipped);
        Assert.Single(harness.Machines);
    }

    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_DuplicateFilamentIdentities_ArePersistedOnce()
    {
        MicronHarness harness = new();
        FilamentProfileDto[] filaments =
        [
            new() { Name = "PLA @Micron", Material = "PLA", NozzleTemperature = 210, CompatiblePrinters = [MicronMachineName] },
            new() { Name = "PLA @Micron", Material = "PLA", NozzleTemperature = 220, CompatiblePrinters = [MicronMachineName] }
        ];
        using HttpClient httpClient = CreateMicronWorkerHttpClient(
            new Dictionary<string, (MachineProfileDto[], ProcessProfileDto[])>
            {
                [MicronCatalogManufacturer] = ([MicronMachine()], [])
            },
            filaments: filaments);

        SelectiveProfileImportRequest request = new() { ManufacturerName = MicronCatalogManufacturer };
        request.SelectedFilamentProfiles.Add("PLA @Micron");

        SelectiveProfileImportResultDto result = await harness.Service.ImportSelectedProfilesForModelAsync(
            httpClient, harness.ModelId, request, CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Equal(1, result.FilamentProfilesImported);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(210, Assert.Single(harness.Filaments).NozzleTemperature);
    }

    /// <summary>
    /// When no worker bucket holds an alias-matched machine and none is named after the catalog
    /// manufacturer, the import still fails with the manufacturer error rather than scanning
    /// unrelated vendors.
    /// </summary>
    [Fact]
    public async Task ImportSelectedProfilesForModelAsync_NoBucketHoldsAliasMachine_ReturnsManufacturerError()
    {
        MicronHarness harness = new();
        using HttpClient httpClient = CreateMicronWorkerHttpClient(
            new Dictionary<string, (MachineProfileDto[], ProcessProfileDto[])>
            {
                ["Voron"] = ([new MachineProfileDto { Name = "Voron 2.4 350 0.4 nozzle", Manufacturer = "Voron", PrinterModel = "Voron 2.4 350" }], [MicronProcess(0.06, "Voron 2.4 350 0.4 nozzle")])
            },
            aliasMachines: [MicronMachine()]);

        SelectiveProfileImportRequest request = new() { ManufacturerName = MicronCatalogManufacturer };
        request.SelectedProcessProfiles.Add(MicronProcessName);

        SelectiveProfileImportResultDto result = await harness.Service.ImportSelectedProfilesForModelAsync(
            httpClient, harness.ModelId, request, CancellationToken.None);

        Assert.Equal($"Manufacturer '{MicronCatalogManufacturer}' not found in worker profiles", result.Error);
        Assert.Empty(harness.Processes);
    }

    private static MachineProfileDto MicronMachine() => new()
    {
        Name = MicronMachineName,
        Manufacturer = MicronWorkerVendor,
        PrinterModel = MicronModelName
    };

    private static ProcessProfileDto MicronProcess(double layerHeight, string compatibleMachine, string? name = null) => new()
    {
        Name = name ?? MicronProcessName,
        Quality = "fine",
        LayerHeight = layerHeight,
        CompatiblePrinters = [compatibleMachine]
    };

    private sealed class MicronHarness
    {
        public Guid ModelId { get; } = Guid.NewGuid();

        public List<MachineProfile> Machines { get; } = [];

        public List<FilamentProfile> Filaments { get; } = [];

        public List<ProcessProfile> Processes { get; } = [];

        public ProfilesService Service { get; }

        public MicronHarness(bool failFirstProcessAdd = false, bool duplicateFirstProcessByHash = false)
        {
            Guid manufacturerId = Guid.NewGuid();

            Mock<IMachineProfileRepository> machineRepo = new(MockBehavior.Loose);
            _ = machineRepo
                .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new List<MachineProfile>(Machines));
            _ = machineRepo
                .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((MachineProfile?)null);
            _ = machineRepo
                .Setup(r => r.AddAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()))
                .Callback<MachineProfile, CancellationToken>((p, _) => Machines.Add(p))
                .Returns(Task.CompletedTask);

            Mock<IProcessProfileRepository> processRepo = new(MockBehavior.Loose);
            _ = processRepo
                .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new List<ProcessProfile>(Processes));
            int processHashLookupCount = 0;
            _ = processRepo
                .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => duplicateFirstProcessByHash && processHashLookupCount++ == 0
                    ? new ProcessProfile
                    {
                        IsSystem = true,
                        SlicerType = SlicerType.OrcaSlicer,
                        PrinterModelId = Guid.NewGuid()
                    }
                    : null);
            int processAddCount = 0;
            _ = processRepo
                .Setup(r => r.AddAsync(It.IsAny<ProcessProfile>(), It.IsAny<CancellationToken>()))
                .Callback<ProcessProfile, CancellationToken>((p, _) =>
                {
                    if (failFirstProcessAdd && processAddCount++ == 0)
                    {
                        throw new InvalidOperationException("Simulated process profile persistence failure");
                    }

                    Processes.Add(p);
                })
                .Returns(Task.CompletedTask);

            Mock<IFilamentProfileRepository> filamentRepo = new(MockBehavior.Loose);
            _ = filamentRepo
                .Setup(r => r.GetByEngineAsync(SlicerType.OrcaSlicer, true, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new List<FilamentProfile>(Filaments));
            _ = filamentRepo
                .Setup(r => r.GetByHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((FilamentProfile?)null);
            _ = filamentRepo
                .Setup(r => r.AddAsync(It.IsAny<FilamentProfile>(), It.IsAny<CancellationToken>()))
                .Callback<FilamentProfile, CancellationToken>((p, _) => Filaments.Add(p))
                .Returns(Task.CompletedTask);

            Mock<ICatalogService> catalogService = new(MockBehavior.Loose);
            _ = catalogService
                .Setup(c => c.GetModelByIdAsync(ModelId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PrinterModelDto(ModelId, MicronModelName, manufacturerId));
            _ = catalogService
                .Setup(c => c.GetManufacturerByIdAsync(manufacturerId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ManufacturerDto(manufacturerId, MicronCatalogManufacturer));
            _ = catalogService
                .Setup(c => c.GetModelAliasesAsync(ModelId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<SlicerModelAliasDto> { new(Guid.NewGuid(), ModelId, MicronModelName, "OrcaSlicer") });

            Mock<Farm.Slicer.Module.Services.ISlicersService> slicersService = new(MockBehavior.Loose);
            _ = slicersService
                .Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new List<SlicerService>
                {
                    new()
                    {
                        Name = "orca",
                        SlicerType = 1,
                        Host = "http://worker",
                        Status = "Online",
                        LastSeen = DateTime.UtcNow,
                        Version = Farm.Infrastructure.PrinterCalibration.CalibrationContractConstants.SlicerVersion,
                        CapabilitiesJson = $"[\"{Farm.Infrastructure.PrinterCalibration.CalibrationContractConstants.UpstreamSlicerCapability}\"]"
                    }
                });

            Mock<IProfileParsingService> parsingService = new(MockBehavior.Loose);
            _ = parsingService
                .Setup(p => p.ParseAndPrepare(It.IsAny<string>()))
                .Returns((string json) => (json, json, "hash-" + json.GetHashCode(StringComparison.Ordinal).ToString("x", CultureInfo.InvariantCulture)));

            Service = CreateService(
                processRepoOverride: processRepo.Object,
                machineRepoOverride: machineRepo.Object,
                filamentRepoOverride: filamentRepo.Object,
                catalogServiceOverride: catalogService.Object,
                slicersServiceOverride: slicersService.Object,
                parsingServiceOverride: parsingService.Object);
        }
    }

    /// <summary>
    /// Worker stub whose hierarchy is keyed by worker vendor bucket. The alias lookup returns
    /// <paramref name="aliasMachines"/> when given, otherwise every machine whose PrinterModel
    /// matches the requested alias.
    /// </summary>
    private static HttpClient CreateMicronWorkerHttpClient(
        Dictionary<string, (MachineProfileDto[] Machines, ProcessProfileDto[] Processes)> buckets,
        MachineProfileDto[]? aliasMachines = null,
        Dictionary<string, PrinterModelProfilesDto[]>? modelGroups = null,
        FilamentProfileDto[]? filaments = null)
    {
        AllProfilesResponseDto response = new();
        foreach ((string vendor, (MachineProfileDto[] machines, ProcessProfileDto[] processes)) in buckets)
        {
            Dictionary<string, PrinterModelProfilesDto> models = new(StringComparer.Ordinal);
            if (modelGroups != null && modelGroups.TryGetValue(vendor, out PrinterModelProfilesDto[]? configuredModels))
            {
                for (int i = 0; i < configuredModels.Length; i++)
                {
                    PrinterModelProfilesDto model = configuredModels[i];
                    models[model.ModelId.Length == 0 ? vendor + "-model-" + i.ToString(CultureInfo.InvariantCulture) : model.ModelId] = model;
                }
            }
            else
            {
                models[vendor + "-model"] = new PrinterModelProfilesDto
                {
                    Name = machines.FirstOrDefault()?.PrinterModel ?? vendor,
                    ModelId = vendor + "-model",
                    MachineProfiles = [.. machines],
                    FilamentProfiles = [.. filaments ?? []],
                    ProcessProfiles = [.. processes]
                };
            }

            response.ByHierarchy[vendor] = new ManufacturerProfilesDto
            {
                Name = vendor,
                Models = models
            };
        }

        string profilesJson = JsonSerializer.Serialize(response);

        return new HttpClient(new StubHttpMessageHandler(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/version", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            const string machinePrefix = "/api/profiles/machine/";
            int machineIndex = path.IndexOf(machinePrefix, StringComparison.Ordinal);
            if (machineIndex >= 0)
            {
                string alias = Uri.UnescapeDataString(path[(machineIndex + machinePrefix.Length)..]);
                MachineProfileDto[] matches = aliasMachines ?? buckets.Values
                    .SelectMany(bucket => bucket.Machines)
                    .Where(machine => string.Equals(machine.PrinterModel, alias, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(matches)) };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(profilesJson) };
        }));
    }

    private static ProfilesService CreateService(
        IProcessProfileRepository? processRepoOverride = null,
        IMachineProfileRepository? machineRepoOverride = null,
        IFilamentProfileRepository? filamentRepoOverride = null,
        ICatalogService? catalogServiceOverride = null,
        Farm.Slicer.Module.Services.ISlicersService? slicersServiceOverride = null,
        IProfileParsingService? parsingServiceOverride = null)
    {
        Mock<IProfilesRepository> profilesRepo = new(MockBehavior.Loose);
        Mock<IProcessProfileRepository> processProfileRepo = new(MockBehavior.Loose);
        Mock<IMachineProfileRepository> machineProfileRepo = new(MockBehavior.Loose);
        Mock<IFilamentProfileRepository> filamentProfileRepo = new(MockBehavior.Loose);
        Mock<IUnitOfWork> unitOfWork = new(MockBehavior.Loose);
        Mock<ICatalogService> catalogService = new(MockBehavior.Loose);
        Mock<IProfileParsingService> parsingService = new(MockBehavior.Loose);
        Mock<IHubContext<SlicerHub>> hubContext = new(MockBehavior.Loose);
        Mock<Farm.Slicer.Module.Services.ISlicersService> slicersService = new(MockBehavior.Loose);
        Mock<IPrinterModelAliasService> aliasService = new(MockBehavior.Loose);

        return new ProfilesService(
            profilesRepo.Object,
            NullLogger<ProfilesService>.Instance,
            processRepoOverride ?? processProfileRepo.Object,
            machineRepoOverride ?? machineProfileRepo.Object,
            filamentRepoOverride ?? filamentProfileRepo.Object,
            unitOfWork.Object,
            catalogServiceOverride ?? catalogService.Object,
            parsingServiceOverride ?? parsingService.Object,
            hubContext.Object,
            slicersServiceOverride ?? slicersService.Object,
            aliasService.Object);
    }

    private static HttpClient CreateWorkerHttpClient(string profilesResponseJson)
    {
        return new HttpClient(new StubHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/version", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.RequestUri!.AbsolutePath.Contains("/api/profiles/machine/", StringComparison.Ordinal))
            {
                // Alias-matching lookup (GetMachineProfilesByAliasAsync): return the same machine
                // list embedded in the full-catalog response below, as a flat array.
                using JsonDocument doc = JsonDocument.Parse(profilesResponseJson);
                foreach (JsonProperty manufacturer in doc.RootElement.GetProperty("ByHierarchy").EnumerateObject())
                {
                    foreach (JsonProperty model in manufacturer.Value.GetProperty("Models").EnumerateObject())
                    {
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(model.Value.GetProperty("MachineProfiles").GetRawText())
                        };
                    }
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(profilesResponseJson)
            };
        }))
        {
            BaseAddress = null
        };
    }

    private static string BuildWorkerProfilesResponseJson(
        string manufacturerName,
        string modelGroupName,
        IReadOnlyList<MachineProfileDto> machineProfiles,
        IReadOnlyList<ProcessProfileDto>? processProfiles = null,
        int modelGroupCount = 1)
    {
        // Extra groups repeat the same profiles, so one name yields one import candidate per group.
        Dictionary<string, PrinterModelProfilesDto> models = Enumerable.Range(1, modelGroupCount)
            .ToDictionary(
                index => $"model{index}",
                index => new PrinterModelProfilesDto
                {
                    Name = modelGroupName,
                    ModelId = $"model{index}",
                    MachineProfiles = [.. machineProfiles],
                    FilamentProfiles = [],
                    ProcessProfiles = [.. processProfiles ?? []]
                });

        AllProfilesResponseDto response = new()
        {
            ByHierarchy = new Dictionary<string, ManufacturerProfilesDto>
            {
                [manufacturerName] = new ManufacturerProfilesDto
                {
                    Name = manufacturerName,
                    Models = models
                }
            }
        };

        return JsonSerializer.Serialize(response);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(send(request));
        }
    }
}
