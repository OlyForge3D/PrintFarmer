using Farm.Backend.Plugin.Core;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Catalog;
using Farm.Infrastructure.Services.Printers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Farm.Infrastructure.Tests.Services.Printers;

/// <summary>
/// Covers the value-based "catalog update available" flag (#4031): a printer is flagged only when a
/// current catalog template value differs from its stored PrintFarmer value and the operator has not
/// kept that exact template value. Sync timestamps and rotation-cursor-only
/// <see cref="PrinterServiceState"/> rows (#2061) must never flip the flag on their own.
/// </summary>
public class PrintersServiceCatalogUpdateFlagTests
{
    [Fact]
    public async Task GetAllSummaryDtosAsync_ServiceStateExistsOnlyFromRotationCursor_HasCatalogUpdateStaysFalse()
    {
        // The printer's ServiceState row exists (as it eventually will for every printer once the
        // rotation cursor has touched it at least once) but LastModelSyncAt is still null — i.e.
        // the row was created purely as a side effect of MarkStatsSyncAttemptedAsync /
        // MarkMaintenanceAlertEvaluatedAsync, never by an actual model sync.
        (AppDbContext db, Guid printerId) = await SeedAsync(
            modelUpdatedAt: DateTime.UtcNow.AddDays(-1),
            serviceStateExists: true,
            lastModelSyncAt: null);

        PrintersService service = CreateService(db);

        PrinterSummaryDto[] summaries = await service.GetAllSummaryDtosAsync(CancellationToken.None);

        summaries.Should().ContainSingle(s => s.Id == printerId)
            .Which.HasCatalogUpdate.Should().BeFalse(
                "a PrinterServiceState row created only as a rotation-cursor side effect (issue #2061) " +
                "must not be mistaken for 'catalog update available'");
    }

    [Fact]
    public async Task GetAllSummaryDtosAsync_NoServiceStateAtAll_HasCatalogUpdateStaysFalse()
    {
        // Sanity check: a printer that has never been touched by rotation or model sync at all
        // (no PrinterServiceState row whatsoever) must behave exactly as it did before the fix.
        (AppDbContext db, Guid printerId) = await SeedAsync(
            modelUpdatedAt: DateTime.UtcNow.AddDays(-1),
            serviceStateExists: false,
            lastModelSyncAt: null);

        PrintersService service = CreateService(db);

        PrinterSummaryDto[] summaries = await service.GetAllSummaryDtosAsync(CancellationToken.None);

        summaries.Should().ContainSingle(s => s.Id == printerId)
            .Which.HasCatalogUpdate.Should().BeFalse();
    }

    [Fact]
    public async Task GetAllSummaryDtosAsync_TemplateValueDiffers_HasCatalogUpdateIsTrue()
    {
        // True-positive case must still work: a real, prior model sync exists, but the model was
        // updated again afterwards, so a catalog update genuinely is available.
        DateTime revision = DateTime.UtcNow.AddMinutes(-1);
        (AppDbContext db, Guid printerId) = await SeedAsync(
            modelUpdatedAt: revision,
            serviceStateExists: true,
            lastModelSyncAt: DateTime.UtcNow.AddDays(-1),
            modelMaxBedTemp: 100);

        PrintersService service = CreateService(db);

        PrinterSummaryDto[] summaries = await service.GetAllSummaryDtosAsync(CancellationToken.None);

        summaries.Should().ContainSingle(s => s.Id == printerId)
            .Which.HasCatalogUpdate.Should().BeTrue(
                "the model was updated after the printer's last real model sync, so a catalog update genuinely is available");
        summaries.Single().CatalogUpdateRevision.Should().Be(revision);

        PrinterModel model = await db.PrinterModels.SingleAsync();
        model.Name = "Updated model template";
        await db.SaveChangesAsync();

        PrinterSummaryDto updated = (await service.GetAllSummaryDtosAsync(CancellationToken.None)).Single();
        updated.HasCatalogUpdate.Should().BeTrue();
        updated.CatalogUpdateRevision.Should().Be(model.UpdatedAt).And.BeAfter(revision);
    }

    [Fact]
    public async Task GetAllSummaryDtosAsync_PrinterAlreadyMatchesNewTemplate_HasCatalogUpdateIsFalse()
    {
        // A newer catalog revision must not flag the printer when its stored value already
        // matches that revision, regardless of LastModelSyncAt.
        (AppDbContext db, Guid printerId) = await SeedAsync(
            modelUpdatedAt: DateTime.UtcNow,
            serviceStateExists: true,
            lastModelSyncAt: DateTime.UtcNow.AddDays(-1),
            modelMaxBedTemp: 100,
            printerMaxBedTemp: 100);

        PrintersService service = CreateService(db);

        PrinterSummaryDto[] summaries = await service.GetAllSummaryDtosAsync(CancellationToken.None);

        summaries.Should().ContainSingle(s => s.Id == printerId)
            .Which.HasCatalogUpdate.Should().BeFalse();
    }

    [Fact]
    public async Task ApplyModelTemplateReviewAsync_AppliesAcceptedAndPersistsKeptTemplateValues()
    {
        AppDbContext db = CreateDbContext();
        Guid modelId = Guid.NewGuid();
        var model = new PrinterModel
        {
            Id = modelId,
            Name = "Review model",
            MaxX = 300,
            MaxY = 350,
            MaxZ = null,
            MaxPrintSpeed = null,
            MaxBedTemp = null
        };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "Review printer",
            ModelId = modelId,
            Model = model,
            MaxBuildVolumeX = 250,
            MaxBuildVolumeY = 250
        };
        PrintersService service = CreateService(db);

        bool updated = await service.ApplyModelTemplateReviewAsync(
            printer,
            ["maxBuildVolumeX"],
            ["maxBuildVolumeY"],
            CancellationToken.None);

        updated.Should().BeTrue();
        printer.MaxBuildVolumeX.Should().Be(300);
        printer.MaxBuildVolumeY.Should().Be(250);
        PrinterModelTemplateDiff.GetDifferences(printer).Should().BeEmpty();

        model.MaxY = 400;
        PrinterModelTemplateDiff.GetDifferences(printer)
            .Should().ContainSingle(difference => difference.Field == "maxBuildVolumeY");
    }

    [Fact]
    public async Task ApplyModelTemplateAsync_ForceOverwrite_DoesNotReplaceKeptTemplateValue()
    {
        AppDbContext db = CreateDbContext();
        Guid modelId = Guid.NewGuid();
        var catalogService = new Mock<ICatalogService>();
        catalogService
            .Setup(service => service.GetModelByIdAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterModelDto(
                modelId,
                "Keep model",
                Guid.NewGuid(),
                MaxX: 300,
                MaxY: 350));
        var model = new PrinterModel
        {
            Id = modelId,
            Name = "Keep model",
            MaxX = 300,
            MaxY = 350,
            MaxBedTemp = null,
            MaxPrintSpeed = null
        };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "Keep printer",
            ModelId = modelId,
            Model = model,
            MaxBuildVolumeX = 250,
            MaxBuildVolumeY = 250,
            ServiceState = new PrinterServiceState
            {
                CatalogUpdateKeptValuesJson = "{\"maxBuildVolumeY\":\"350\"}"
            }
        };
        PrintersService service = CreateService(db, catalogService.Object);

        await service.ApplyModelTemplateAsync(printer, forceOverwrite: true, CancellationToken.None);

        printer.MaxBuildVolumeX.Should().Be(300);
        printer.MaxBuildVolumeY.Should().Be(250);
        PrinterModelTemplateDiff.GetDifferences(printer).Should().BeEmpty();
    }

    [Fact]
    public async Task ApplyModelTemplateAsync_ForceOverwrite_PreservesAdminNozzleDiameterWithoutFlaggingIt()
    {
        // #3300: a stored toolhead nozzle diameter is admin-authoritative. The catalog only fills a
        // missing value, so AutoApply must not overwrite it and the review must not offer it.
        AppDbContext db = CreateDbContext();
        Guid modelId = Guid.NewGuid();
        var nozzle = new NozzleModelDefinition { Id = Guid.NewGuid(), Name = "0.4 mm", Diameter = 0.4 };
        var catalogService = new Mock<ICatalogService>();
        catalogService
            .Setup(service => service.GetModelByIdAsync(modelId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterModelDto(
                modelId,
                "Nozzle model",
                Guid.NewGuid(),
                HasHeatedBed: false,
                Toolheads:
                [
                    new PrinterModelToolheadDto(
                        Guid.NewGuid(),
                        "Extruder 1",
                        0,
                        NozzleModelId: nozzle.Id,
                        NozzleDiameter: nozzle.Diameter,
                        IsPrimary: true)
                ]));
        var model = new PrinterModel
        {
            Id = modelId,
            Name = "Nozzle model",
            HasHeatedBed = false,
            MaxBedTemp = null,
            MaxPrintSpeed = null
        };
        model.Toolheads.Add(new PrinterModelToolhead
        {
            Id = Guid.NewGuid(),
            PrinterModelId = modelId,
            Name = "Extruder 1",
            Index = 0,
            IsPrimary = true,
            NozzleModelId = nozzle.Id,
            NozzleModel = nozzle
        });
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "Nozzle printer",
            ModelId = modelId,
            Model = model,
            HasHeatedBed = false,
            Toolheads =
            [
                new Toolhead { Id = Guid.NewGuid(), Name = "Extruder 1", Index = 0, NozzleModelId = nozzle.Id, NozzleDiameter = 0.6 },
                new Toolhead { Id = Guid.NewGuid(), Name = "Extruder 2", Index = 1, NozzleModelId = nozzle.Id }
            ]
        };

        PrinterModelTemplateDiff.GetDifferences(printer)
            .Should().ContainSingle()
            .Which.Field.Should().Be("toolhead.1.nozzleDiameter");

        PrintersService service = CreateService(db, catalogService.Object);
        await service.ApplyModelTemplateAsync(printer, forceOverwrite: true, CancellationToken.None);

        printer.Toolheads.Single(toolhead => toolhead.Index == 0).NozzleDiameter.Should().Be(0.6);
        printer.Toolheads.Single(toolhead => toolhead.Index == 1).NozzleDiameter.Should().Be(0.4);
        PrinterModelTemplateDiff.GetDifferences(printer).Should().BeEmpty();
    }

    [Fact]
    public void GetDifferences_MalformedKeptValuesJson_BlocksRatherThanDiscardingDecisions()
    {
        var printer = new Printer
        {
            Name = "Corrupt keep printer",
            Model = new PrinterModel { Name = "Corrupt keep model", MaxX = 300, MaxBedTemp = null, MaxPrintSpeed = null },
            MaxBuildVolumeX = 250,
            ServiceState = new PrinterServiceState { CatalogUpdateKeptValuesJson = "{not-json" }
        };

        Action compare = () => PrinterModelTemplateDiff.GetDifferences(printer);
        compare.Should().Throw<InvalidOperationException>().WithMessage("*template updates are blocked*");
    }

    private static async Task<(AppDbContext Db, Guid PrinterId)> SeedAsync(
        DateTime modelUpdatedAt,
        bool serviceStateExists,
        DateTime? lastModelSyncAt,
        int? modelMaxBedTemp = 120,
        int? printerMaxBedTemp = 120)
    {
        AppDbContext db = CreateDbContext();

        Guid modelId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();

        db.PrinterModels.Add(new PrinterModel
        {
            Id = modelId,
            Name = "Test model",
            UpdatedAt = modelUpdatedAt,
            MaxBedTemp = modelMaxBedTemp,
            MaxPrintSpeed = 150,
        });

        db.Printers.Add(new Printer
        {
            Id = printerId,
            Name = "Catalog flag test printer",
            Backend = (int)PrinterBackend.Moonraker,
            ModelId = modelId,
            ServerUrl = "http://catalog-flag-test.local",
            MaxBedTemp = printerMaxBedTemp,
            MaxPrintSpeed = 150,
        });

        if (serviceStateExists)
        {
            db.PrinterServiceStates.Add(new PrinterServiceState
            {
                PrinterId = printerId,
                LastModelSyncAt = lastModelSyncAt
            });
        }

        await db.SaveChangesAsync();
        return (db, printerId);
    }

    private static AppDbContext CreateDbContext()
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"PrintersServiceCatalogUpdateFlagTests_{Guid.NewGuid():N}")
            .Options;

        return new AppDbContext(options);
    }

    private static PrintersService CreateService(AppDbContext db, ICatalogService? catalogService = null)
    {
        var statusCache = new Mock<IPrinterStatusCacheReader>();
        statusCache.Setup(cache => cache.GetAllStatuses())
            .Returns(new Dictionary<Guid, PrinterStatusDto>());

        return new PrintersService(
            Mock.Of<IUnitOfWork>(),
            db,
            Mock.Of<IBackendClientFactory>(),
            Mock.Of<IBackendCapabilityFactory>(),
            catalogService ?? Mock.Of<ICatalogService>(),
            Mock.Of<IHttpClientFactory>(),
            NullLogger<PrintersService>.Instance,
            Mock.Of<IPrinterStatusBroadcaster>(),
            Mock.Of<IMultiPrinterStatusCoordinator>(),
            Mock.Of<IPrinterStatusClientFactory>(),
            statusCache.Object,
            Mock.Of<Farm.Infrastructure.Services.Locations.ILocationService>(),
            Mock.Of<Farm.Infrastructure.Services.Security.ISensitiveDataProtector>(),
            Mock.Of<Farm.Infrastructure.Services.Interfaces.ISpoolmanService>(),
            Mock.Of<Farm.Infrastructure.Services.Cameras.IGo2RtcService>(),
            Mock.Of<Farm.Infrastructure.Services.StorageManagement.IStoragePathService>(),
            Mock.Of<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageSpoolResolver>(),
            coverageBroadcaster: null,
            activityAccumulator: null,
            configuration: null,
            membershipNotifier: null);
    }
}
