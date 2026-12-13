using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Discovery;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Web.Api.Tests.TestInfrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Farm.Web.Api.Tests.Services.Printers;

/// <summary>
/// Integration tests for Phase 3: automatic MmuGate virtual toolhead creation
/// when a printer is created with MultiMaterial=true or toggled to MultiMaterial.
/// Tests the CreateMmuVirtualToolheads path inside PrintersService.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public class MmuGateAutoCreationTests : IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;
    private AsyncServiceScope _scope;
    private IPrintersService _printersService = null!;
    private AppDbContext _dbContext = null!;

    public MmuGateAutoCreationTests()
    {
        _factory = CustomWebApplicationFactory.CreateWithIsolatedDatabase();
    }

    public async Task InitializeAsync()
    {
        _scope = _factory.Services.CreateAsyncScope();
        _dbContext = _scope.ServiceProvider.GetRequiredService<AppDbContext>();
        _printersService = _scope.ServiceProvider.GetRequiredService<IPrintersService>();
        await Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _scope.DisposeAsync();
        _factory?.Dispose();
    }

    private async Task<(Guid ManufacturerId, Guid ModelId)> SeedCatalogAsync(string prefix = "Test")
    {
        await using AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope();
        AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

        Guid manufacturerId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();

        seedDb.Manufacturers.Add(new Manufacturer { Id = manufacturerId, Name = $"{prefix} Mfg" });
        seedDb.PrinterModels.Add(new PrinterModel { Id = modelId, ManufacturerId = manufacturerId, Name = $"{prefix} Model" });
        await seedDb.SaveChangesAsync();

        return (manufacturerId, modelId);
    }

    private static int _portCounter;

    private CreatePrinterFromDiscoveryDto CreatePrinterDto(
        string name,
        Guid manufacturerId,
        Guid modelId,
        bool multiMaterial,
        PrinterBackend backend = PrinterBackend.Moonraker)
    {
        int port = Interlocked.Increment(ref _portCounter);
        return new CreatePrinterFromDiscoveryDto
        {
            Name = name,
            ServerUrl = $"http://192.168.1.{10 + (port % 240)}",
            BackendPort = 7125,
            Backend = backend,
            ManufacturerId = manufacturerId,
            ModelId = modelId,
            MultiMaterial = multiMaterial,
            IsEnabled = true
        };
    }

    // ------- CreatePrinter with MultiMaterial=true auto-creates MmuGate toolheads -------

    [Fact]
    public async Task CreatePrinter_MultiMaterialTrue_CreatesFourMmuGateToolheads()
    {
        (Guid mfgId, Guid modelId) = await SeedCatalogAsync("MMU");

        // Seed a model template with MultiMaterial=true so CreatePrinterFromDto picks it up
        await using (AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            PrinterModel? model = await seedDb.PrinterModels.FindAsync(modelId);
            model!.MultiMaterial = true;
            await seedDb.SaveChangesAsync();
        }

        CreatePrinterFromDiscoveryDto dto = CreatePrinterDto("MMU Printer", mfgId, modelId, true);
        PrinterDto created = await _printersService.CreatePrinterFromDtoAsync(dto, CancellationToken.None);

        List<Toolhead> toolheads = await _dbContext.Toolheads
            .Where(t => t.PrinterId == created.Id)
            .OrderBy(t => t.Index)
            .ToListAsync();

        // 1 physical (T0) + 4 MmuGate (T1, T2, T3, T4) = 5 total — matches AMS hardware capacity (#302)
        toolheads.Should().HaveCount(5);
        toolheads[0].ToolheadType.Should().Be(ToolheadType.Physical);
        toolheads[0].Index.Should().Be(0);
        for (int i = 1; i <= 4; i++)
        {
            toolheads[i].ToolheadType.Should().Be(ToolheadType.MmuGate);
            toolheads[i].Index.Should().Be(i);
        }
    }

    [Fact]
    public async Task CreatePrinter_MultiMaterialTrue_MmuGatesAreNotPrimary()
    {
        (Guid mfgId, Guid modelId) = await SeedCatalogAsync("NotPrimary");

        await using (AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            PrinterModel? model = await seedDb.PrinterModels.FindAsync(modelId);
            model!.MultiMaterial = true;
            await seedDb.SaveChangesAsync();
        }

        CreatePrinterFromDiscoveryDto dto = CreatePrinterDto("NotPrimary Printer", mfgId, modelId, true);
        PrinterDto created = await _printersService.CreatePrinterFromDtoAsync(dto, CancellationToken.None);

        List<Toolhead> mmuGates = await _dbContext.Toolheads
            .Where(t => t.PrinterId == created.Id && t.ToolheadType == ToolheadType.MmuGate)
            .ToListAsync();

        mmuGates.Should().HaveCount(4);
        mmuGates.Should().AllSatisfy(g => g.IsPrimary.Should().BeFalse("MMU gates are virtual — only the physical T0 is primary"));
    }

    [Fact]
    public async Task CreatePrinter_MultiMaterialTrue_MmuGatesCopyPrimaryToolheadComponents()
    {
        Guid mfgId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();
        Guid hotendId = Guid.NewGuid();
        Guid extruderId = Guid.NewGuid();

        // Seed manufacturer, component definitions, and model with toolhead template in one scope
        await using (AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

            seedDb.Manufacturers.Add(new Manufacturer { Id = mfgId, Name = "CopyComponents Mfg" });
            seedDb.HotendModelDefinitions.Add(new HotendModelDefinition { Id = hotendId, ManufacturerId = mfgId, Name = "Test Hotend" });
            seedDb.ExtruderModelDefinitions.Add(new ExtruderModelDefinition { Id = extruderId, ManufacturerId = mfgId, Name = "Test Extruder" });

            var model = new PrinterModel { Id = modelId, ManufacturerId = mfgId, Name = "CopyComponents Model", MultiMaterial = true };
            model.Toolheads.Add(new PrinterModelToolhead
            {
                Id = Guid.NewGuid(),
                PrinterModelId = modelId,
                Name = "Primary",
                Index = 0,
                IsPrimary = true,
                HotendModelId = hotendId,
                ExtruderModelId = extruderId
            });
            seedDb.PrinterModels.Add(model);

            await seedDb.SaveChangesAsync();
        }

        CreatePrinterFromDiscoveryDto dto = CreatePrinterDto("ComponentCopy Printer", mfgId, modelId, true);
        PrinterDto created = await _printersService.CreatePrinterFromDtoAsync(dto, CancellationToken.None);

        List<Toolhead> mmuGates = await _dbContext.Toolheads
            .Where(t => t.PrinterId == created.Id && t.ToolheadType == ToolheadType.MmuGate)
            .ToListAsync();

        mmuGates.Should().HaveCount(4);
        mmuGates.Should().AllSatisfy(g =>
        {
            g.HotendModelId.Should().Be(hotendId, "MmuGate should copy HotendModelId from primary");
            g.ExtruderModelId.Should().Be(extruderId, "MmuGate should copy ExtruderModelId from primary");
        });
    }

    [Fact]
    public async Task CreatePrinter_TemplateNozzleModel_SeedsStoredNozzleDiameterOnAllToolheads()
    {
        Guid mfgId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();
        Guid nozzleMaterialId = Guid.NewGuid();
        Guid nozzleModelId = Guid.NewGuid();

        await using (AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

            seedDb.Manufacturers.Add(new Manufacturer { Id = mfgId, Name = "NozzleSeed Mfg" });
            seedDb.NozzleMaterials.Add(new NozzleMaterial
            {
                Id = nozzleMaterialId,
                Name = $"NozzleSeed Brass {nozzleMaterialId:N}",
                DefaultMaxTemp = 300
            });
            seedDb.NozzleModelDefinitions.Add(new NozzleModelDefinition
            {
                Id = nozzleModelId,
                ManufacturerId = mfgId,
                Name = "NozzleSeed 0.4",
                Diameter = 0.4,
                NozzleMaterialId = nozzleMaterialId
            });

            var model = new PrinterModel { Id = modelId, ManufacturerId = mfgId, Name = "NozzleSeed Model", MultiMaterial = true };
            model.Toolheads.Add(new PrinterModelToolhead
            {
                Id = Guid.NewGuid(),
                PrinterModelId = modelId,
                Name = "Primary",
                Index = 0,
                IsPrimary = true,
                NozzleModelId = nozzleModelId
            });
            seedDb.PrinterModels.Add(model);

            await seedDb.SaveChangesAsync();
        }

        CreatePrinterFromDiscoveryDto dto = CreatePrinterDto("NozzleSeed Printer", mfgId, modelId, true);
        PrinterDto created = await _printersService.CreatePrinterFromDtoAsync(dto, CancellationToken.None);

        List<Toolhead> toolheads = await _dbContext.Toolheads
            .Where(t => t.PrinterId == created.Id)
            .ToListAsync();

        toolheads.Should().HaveCount(5);
        toolheads.Should().AllSatisfy(t =>
            t.NozzleDiameter.Should().Be(0.4, "the model's nozzle diameter seeds the stored per-printer default at creation"));
    }

    // ------- Stored nozzle diameter is per-printer and admin-owned -------

    private async Task<(Guid PrinterId, Guid NozzleModelId)> SeedPrinterWithNozzleModelAsync(
        string prefix, double? primaryStoredDiameter, bool multiMaterial)
    {
        await using AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope();
        AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

        Guid mfgId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();
        Guid nozzleMaterialId = Guid.NewGuid();
        Guid nozzleModelId = Guid.NewGuid();

        seedDb.Manufacturers.Add(new Manufacturer { Id = mfgId, Name = $"{prefix} Mfg" });
        seedDb.NozzleMaterials.Add(new NozzleMaterial
        {
            Id = nozzleMaterialId,
            Name = $"{prefix} Brass {nozzleMaterialId:N}",
            DefaultMaxTemp = 300
        });
        seedDb.NozzleModelDefinitions.Add(new NozzleModelDefinition
        {
            Id = nozzleModelId,
            ManufacturerId = mfgId,
            Name = $"{prefix} 0.4",
            Diameter = 0.4,
            NozzleMaterialId = nozzleMaterialId
        });

        var model = new PrinterModel { Id = modelId, ManufacturerId = mfgId, Name = $"{prefix} Model", MultiMaterial = multiMaterial };
        model.Toolheads.Add(new PrinterModelToolhead
        {
            Id = Guid.NewGuid(),
            PrinterModelId = modelId,
            Name = "Primary",
            Index = 0,
            IsPrimary = true,
            NozzleModelId = nozzleModelId
        });
        seedDb.PrinterModels.Add(model);

        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = $"{prefix} Printer",
            ServerUrl = $"http://192.168.2.{10 + (Interlocked.Increment(ref _portCounter) % 240)}",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            MultiMaterial = multiMaterial,
            ManufacturerId = mfgId,
            ModelId = modelId
        };
        printer.Toolheads.Add(new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "Extruder",
            Index = 0,
            ToolheadType = ToolheadType.Physical,
            IsPrimary = true,
            NozzleModelId = nozzleModelId,
            NozzleDiameter = primaryStoredDiameter,
            UpdatedAt = DateTime.UtcNow
        });
        seedDb.Printers.Add(printer);

        await seedDb.SaveChangesAsync();
        return (printer.Id, nozzleModelId);
    }

    [Fact]
    public async Task EnsureMmuToolheads_PrimaryDiameterUnset_SeedsGatesFromNozzleModel()
    {
        (Guid printerId, _) = await SeedPrinterWithNozzleModelAsync("GateSeed", primaryStoredDiameter: null, multiMaterial: true);

        CommandResult result = await _printersService.EnsureMmuToolheadsAsync(printerId, CancellationToken.None);
        result.Success.Should().BeTrue();

        List<Toolhead> gates = await _dbContext.Toolheads
            .Where(t => t.PrinterId == printerId && t.ToolheadType == ToolheadType.MmuGate)
            .ToListAsync();

        gates.Should().HaveCount(4);
        gates.Should().AllSatisfy(g =>
            g.NozzleDiameter.Should().Be(0.4, "a new gate falls back to its copied nozzle model when the primary has no stored diameter"));
    }

    [Fact]
    public async Task ApplyModelTemplate_ForceOverwrite_PreservesStoredNozzleDiameter()
    {
        (Guid printerId, _) = await SeedPrinterWithNozzleModelAsync("ForceKeep", primaryStoredDiameter: 0.6, multiMaterial: false);

        Printer printer = await _dbContext.Printers
            .Include(p => p.Toolheads)
            .SingleAsync(p => p.Id == printerId);

        _ = await _printersService.ApplyModelTemplateAsync(printer, forceOverwrite: true, CancellationToken.None);
        await _dbContext.SaveChangesAsync();

        Toolhead primary = await _dbContext.Toolheads.AsNoTracking().SingleAsync(t => t.PrinterId == printerId);
        primary.NozzleDiameter.Should().Be(0.6, "an admin-saved per-printer diameter must survive a template re-apply");
    }

    [Fact]
    public async Task ApplyModelTemplate_StoredDiameterUnset_FillsFromNozzleModel()
    {
        (Guid printerId, _) = await SeedPrinterWithNozzleModelAsync("FillBlank", primaryStoredDiameter: null, multiMaterial: false);

        Printer printer = await _dbContext.Printers
            .Include(p => p.Toolheads)
            .SingleAsync(p => p.Id == printerId);

        _ = await _printersService.ApplyModelTemplateAsync(printer, forceOverwrite: true, CancellationToken.None);
        await _dbContext.SaveChangesAsync();

        Toolhead primary = await _dbContext.Toolheads.AsNoTracking().SingleAsync(t => t.PrinterId == printerId);
        primary.NozzleDiameter.Should().Be(0.4);
    }

    [Fact]
    public async Task CreatePrinter_MultiMaterialFalse_NoMmuGatesCreated()
    {
        (Guid mfgId, Guid modelId) = await SeedCatalogAsync("NoMMU");

        CreatePrinterFromDiscoveryDto dto = CreatePrinterDto("Single Extruder", mfgId, modelId, false);
        PrinterDto created = await _printersService.CreatePrinterFromDtoAsync(dto, CancellationToken.None);

        List<Toolhead> toolheads = await _dbContext.Toolheads
            .Where(t => t.PrinterId == created.Id)
            .ToListAsync();

        // Only the physical T0 — no virtual gates
        toolheads.Should().HaveCount(1);
        toolheads.Should().AllSatisfy(t => t.ToolheadType.Should().Be(ToolheadType.Physical));
    }

    // ------- Idempotency: re-toggle MultiMaterial=true doesn't create duplicates -------

    [Fact]
    public async Task EnsureMmuToolheads_AlreadyHasGates_NoDuplicatesCreated()
    {
        // Seed a printer with MultiMaterial=true that already has MMU gates
        await using AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope();
        AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

        Guid mfgId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();
        seedDb.Manufacturers.Add(new Manufacturer { Id = mfgId, Name = "Idempotent Mfg" });
        seedDb.PrinterModels.Add(new PrinterModel { Id = modelId, ManufacturerId = mfgId, Name = "Idempotent Model" });

        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "Idempotent MMU Printer",
            ServerUrl = "http://192.168.1.99",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            MultiMaterial = true,
            ManufacturerId = mfgId,
            ModelId = modelId
        };

        // Add physical T0
        printer.Toolheads.Add(new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "Extruder",
            Index = 0,
            ToolheadType = ToolheadType.Physical,
            IsPrimary = true,
            UpdatedAt = DateTime.UtcNow
        });

        // Pre-create a full MMU gate set (indices 1-4)
        for (int i = 1; i <= 4; i++)
        {
            printer.Toolheads.Add(new Toolhead
            {
                Id = Guid.NewGuid(),
                PrinterId = printer.Id,
                Name = $"Gate {i}",
                Index = i,
                ToolheadType = ToolheadType.MmuGate,
                IsPrimary = false,
                UpdatedAt = DateTime.UtcNow
            });
        }

        seedDb.Printers.Add(printer);
        await seedDb.SaveChangesAsync();

        // Now call EnsureMmuToolheads again — should be idempotent
        CommandResult result = await _printersService.EnsureMmuToolheadsAsync(printer.Id, CancellationToken.None);

        result.Success.Should().BeTrue();

        int totalToolheads = await _dbContext.Toolheads.CountAsync(t => t.PrinterId == printer.Id);
        totalToolheads.Should().Be(5, "should not create duplicate gates when the gate set is already complete");
    }

    // ------- Toggle MultiMaterial off removes MmuGate toolheads -------

    [Fact]
    public async Task SyncMmuToolheadsOnEntity_ToggleOff_RemovesMmuGateToolheads()
    {
        // Seed a printer with MultiMaterial=true and MMU gates
        await using AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope();
        AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

        Guid mfgId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();
        seedDb.Manufacturers.Add(new Manufacturer { Id = mfgId, Name = "Toggle Mfg" });
        seedDb.PrinterModels.Add(new PrinterModel { Id = modelId, ManufacturerId = mfgId, Name = "Toggle Model" });

        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "Toggle MMU Printer",
            ServerUrl = "http://192.168.1.98",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            MultiMaterial = true,
            ManufacturerId = mfgId,
            ModelId = modelId
        };

        printer.Toolheads.Add(new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "Extruder",
            Index = 0,
            ToolheadType = ToolheadType.Physical,
            IsPrimary = true,
            UpdatedAt = DateTime.UtcNow
        });

        for (int i = 1; i < 4; i++)
        {
            printer.Toolheads.Add(new Toolhead
            {
                Id = Guid.NewGuid(),
                PrinterId = printer.Id,
                Name = $"Gate {i}",
                Index = i,
                ToolheadType = ToolheadType.MmuGate,
                IsPrimary = false,
                UpdatedAt = DateTime.UtcNow
            });
        }

        seedDb.Printers.Add(printer);
        await seedDb.SaveChangesAsync();

        // Reload printer with toolheads in the test scope
        Printer reloaded = await _dbContext.Printers
            .Include(p => p.Toolheads)
            .FirstAsync(p => p.Id == printer.Id);

        reloaded.Toolheads.Should().HaveCount(4, "should have T0 + 3 MMU gates before toggle");

        // Toggle MultiMaterial off and sync
        reloaded.MultiMaterial = false;
        await _printersService.SyncMmuToolheadsOnEntityAsync(reloaded, wasMultiMaterial: true);
        await _dbContext.SaveChangesAsync();

        // Verify gates removed
        List<Toolhead> afterToolheads = await _dbContext.Toolheads
            .Where(t => t.PrinterId == printer.Id)
            .ToListAsync();

        afterToolheads.Should().HaveCount(1, "only the physical T0 should remain after toggling MultiMaterial off");
        afterToolheads[0].ToolheadType.Should().Be(ToolheadType.Physical);
    }

    [Theory]
    [InlineData("toggle")]
    [InlineData("review")]
    [InlineData("auto")]
    [InlineData("keep")]
    public async Task SyncMmuToolheadsOnEntityAsync_FallbackGroupReferencesGates_PreservesOnlyKeptGates(string updatePath)
    {
        Guid manufacturerId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "MMU Fallback Toggle Printer",
            ServerUrl = $"http://192.168.2.{Interlocked.Increment(ref _portCounter) % 240 + 2}",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            MultiMaterial = true,
            ManufacturerId = manufacturerId,
            ModelId = modelId
        };
        Toolhead physical = new()
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "Extruder",
            Index = 0,
            ToolheadType = ToolheadType.Physical,
            IsPrimary = true
        };
        Toolhead gate1 = new()
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "Gate 1",
            Index = 1,
            ToolheadType = ToolheadType.MmuGate
        };
        Toolhead gate2 = new()
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "Gate 2",
            Index = 2,
            ToolheadType = ToolheadType.MmuGate
        };
        var group = new FilamentFallbackGroup
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "MMU fallback",
            NameNormalized = "mmu fallback",
            MaterialType = "PLA",
            Members =
            [
                new FilamentFallbackGroupMember
                {
                    Id = Guid.NewGuid(),
                    ToolheadId = gate1.Id,
                    Position = 0
                },
                new FilamentFallbackGroupMember
                {
                    Id = Guid.NewGuid(),
                    ToolheadId = gate2.Id,
                    Position = 1
                }
            ]
        };

        _dbContext.Manufacturers.Add(new Manufacturer { Id = manufacturerId, Name = "MMU Cascade Mfg" });
        _dbContext.PrinterModels.Add(new PrinterModel { Id = modelId, ManufacturerId = manufacturerId, Name = "MMU Cascade Model" });
        _dbContext.Printers.Add(printer);
        _dbContext.Toolheads.AddRange(physical, gate1, gate2);
        _dbContext.FilamentFallbackGroups.Add(group);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        Printer reloaded = await _dbContext.Printers
            .Include(candidate => candidate.Toolheads)
            .Include(candidate => candidate.Model)
            .SingleAsync(candidate => candidate.Id == printer.Id);

        if (updatePath == "toggle")
        {
            reloaded.MultiMaterial = false;
            await _printersService.SyncMmuToolheadsOnEntityAsync(reloaded, wasMultiMaterial: true);
        }
        else if (updatePath == "auto")
        {
            await _printersService.ApplyModelTemplateAsync(reloaded, forceOverwrite: true, CancellationToken.None);
        }
        else
        {
            string[] accepted = PrinterModelTemplateDiff.GetDifferences(reloaded)
                .Where(d => updatePath != "keep" || d.Field != "multiMaterial")
                .Select(d => d.Field).ToArray();
            await _printersService.ApplyModelTemplateReviewAsync(
                reloaded, accepted, updatePath == "keep" ? ["multiMaterial"] : [], CancellationToken.None);
        }

        await _dbContext.SaveChangesAsync();

        (await _dbContext.Toolheads.CountAsync(toolhead => toolhead.PrinterId == printer.Id))
            .Should().Be(updatePath == "keep" ? 3 : 1);
        (await _dbContext.FilamentFallbackGroups.CountAsync(candidate => candidate.PrinterId == printer.Id))
            .Should().Be(updatePath == "keep" ? 1 : 0);
        (await _dbContext.FilamentFallbackGroupMembers.CountAsync())
            .Should().Be(updatePath == "keep" ? 2 : 0);
    }

    [Fact]
    public async Task ApplyModelTemplateReviewAsync_EnableMultiMaterial_CreatesMmuGates()
    {
        (Guid manufacturerId, Guid modelId) = await SeedCatalogAsync("CatalogReview");
        PrinterModel model = await _dbContext.PrinterModels.SingleAsync(m => m.Id == modelId);
        model.MultiMaterial = true;
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "Review MMU",
            ManufacturerId = manufacturerId,
            ModelId = modelId,
            Model = model,
            ServerUrl = "http://review-mmu.invalid",
            Backend = (int)PrinterBackend.Moonraker,
            Toolheads = [new Toolhead { Id = Guid.NewGuid(), Index = 0, Name = "Primary", IsPrimary = true, ToolheadType = ToolheadType.Physical }]
        };
        _dbContext.Printers.Add(printer);
        await _dbContext.SaveChangesAsync();

        await _printersService.ApplyModelTemplateReviewAsync(
            printer, PrinterModelTemplateDiff.GetDifferences(printer).Select(d => d.Field).ToArray(), [], CancellationToken.None);
        await _dbContext.SaveChangesAsync();

        printer.MultiMaterial.Should().BeTrue();
        (await _dbContext.Toolheads.CountAsync(t => t.PrinterId == printer.Id && t.ToolheadType == ToolheadType.MmuGate))
            .Should().Be(4);
    }

    [Fact]
    public async Task SyncMmuToolheadsOnEntity_ToggleOn_CreatesMmuGateToolheads()
    {
        // Seed a non-MMU printer
        Guid printerId;
        await using (AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

            Guid mfgId = Guid.NewGuid();
            Guid modelId = Guid.NewGuid();
            seedDb.Manufacturers.Add(new Manufacturer { Id = mfgId, Name = "ToggleOn Mfg" });
            seedDb.PrinterModels.Add(new PrinterModel { Id = modelId, ManufacturerId = mfgId, Name = "ToggleOn Model" });

            var printer = new Printer
            {
                Id = Guid.NewGuid(),
                Name = "ToggleOn Printer",
                ServerUrl = "http://192.168.1.97",
                BackendPort = 7125,
                Backend = (int)PrinterBackend.Moonraker,
                MultiMaterial = false,
                ManufacturerId = mfgId,
                ModelId = modelId
            };

            printer.Toolheads.Add(new Toolhead
            {
                Id = Guid.NewGuid(),
                PrinterId = printer.Id,
                Name = "Extruder",
                Index = 0,
                ToolheadType = ToolheadType.Physical,
                IsPrimary = true,
                UpdatedAt = DateTime.UtcNow
            });

            seedDb.Printers.Add(printer);
            await seedDb.SaveChangesAsync();
            printerId = printer.Id;
        }

        // Toggle MultiMaterial on via raw update to bypass RowVersion concurrency on tracked entity
        await _dbContext.Printers
            .Where(p => p.Id == printerId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.MultiMaterial, true));

        // EnsureMmuToolheadsAsync loads a fresh entity and uses AddToolheads to avoid RowVersion issues
        CommandResult result = await _printersService.EnsureMmuToolheadsAsync(printerId, CancellationToken.None);
        result.Success.Should().BeTrue();

        List<Toolhead> afterToolheads = await _dbContext.Toolheads
            .Where(t => t.PrinterId == printerId)
            .OrderBy(t => t.Index)
            .ToListAsync();

        afterToolheads.Should().HaveCount(5);
        afterToolheads.Count(t => t.ToolheadType == ToolheadType.MmuGate).Should().Be(4);
        afterToolheads.Where(t => t.ToolheadType == ToolheadType.MmuGate)
            .Select(t => t.Index)
            .Should().BeEquivalentTo(new[] { 1, 2, 3, 4 });
    }

    // ------- Gate-count semantics: mmuGateCount equals the number of AMS gates created (#302) -------

    [Theory]
    [InlineData(1, new[] { 1 })]
    [InlineData(4, new[] { 1, 2, 3, 4 })]
    [InlineData(16, new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 })]
    public async Task SyncMmuToolheadsOnEntity_ToggleOn_CreatesGateCountGates(int mmuGateCount, int[] expectedGateIndices)
    {
        Guid printerId;
        await using (AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

            Guid mfgId = Guid.NewGuid();
            Guid modelId = Guid.NewGuid();
            seedDb.Manufacturers.Add(new Manufacturer { Id = mfgId, Name = $"GateCount{mmuGateCount} Mfg" });
            seedDb.PrinterModels.Add(new PrinterModel { Id = modelId, ManufacturerId = mfgId, Name = $"GateCount{mmuGateCount} Model" });

            var printer = new Printer
            {
                Id = Guid.NewGuid(),
                Name = $"GateCount{mmuGateCount} Printer",
                ServerUrl = $"http://192.168.1.{100 + mmuGateCount}",
                BackendPort = 7125,
                Backend = (int)PrinterBackend.Moonraker,
                MultiMaterial = false,
                ManufacturerId = mfgId,
                ModelId = modelId
            };
            printer.Toolheads.Add(new Toolhead
            {
                Id = Guid.NewGuid(),
                PrinterId = printer.Id,
                Name = "Extruder",
                Index = 0,
                ToolheadType = ToolheadType.Physical,
                IsPrimary = true,
                UpdatedAt = DateTime.UtcNow
            });

            seedDb.Printers.Add(printer);
            await seedDb.SaveChangesAsync();
            printerId = printer.Id;
        }

        Printer reloaded = await _dbContext.Printers
            .Include(p => p.Toolheads)
            .FirstAsync(p => p.Id == printerId);

        reloaded.MultiMaterial = true;
        await _printersService.SyncMmuToolheadsOnEntityAsync(
            reloaded,
            wasMultiMaterial: false,
            mmuGateCount: mmuGateCount);
        await _dbContext.SaveChangesAsync();

        List<int> mmuIndices = await _dbContext.Toolheads
            .Where(t => t.PrinterId == printerId && t.ToolheadType == ToolheadType.MmuGate)
            .Select(t => t.Index)
            .OrderBy(i => i)
            .ToListAsync();

        mmuIndices.Should().BeEquivalentTo(expectedGateIndices, $"mmuGateCount={mmuGateCount} should produce that many AMS gates at indices 1..{mmuGateCount}");
    }

    [Fact]
    public async Task SyncMmuToolheadsOnEntity_ToggleOn_GateCountZero_CreatesNoGates()
    {
        Guid printerId;
        await using (AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

            Guid mfgId = Guid.NewGuid();
            Guid modelId = Guid.NewGuid();
            seedDb.Manufacturers.Add(new Manufacturer { Id = mfgId, Name = "GateCountZero Mfg" });
            seedDb.PrinterModels.Add(new PrinterModel { Id = modelId, ManufacturerId = mfgId, Name = "GateCountZero Model" });

            var printer = new Printer
            {
                Id = Guid.NewGuid(),
                Name = "GateCountZero Printer",
                ServerUrl = "http://192.168.1.50",
                BackendPort = 7125,
                Backend = (int)PrinterBackend.Moonraker,
                MultiMaterial = false,
                ManufacturerId = mfgId,
                ModelId = modelId
            };
            printer.Toolheads.Add(new Toolhead
            {
                Id = Guid.NewGuid(),
                PrinterId = printer.Id,
                Name = "Extruder",
                Index = 0,
                ToolheadType = ToolheadType.Physical,
                IsPrimary = true,
                UpdatedAt = DateTime.UtcNow
            });

            seedDb.Printers.Add(printer);
            await seedDb.SaveChangesAsync();
            printerId = printer.Id;
        }

        Printer reloaded = await _dbContext.Printers
            .Include(p => p.Toolheads)
            .FirstAsync(p => p.Id == printerId);

        reloaded.MultiMaterial = true;
        await _printersService.SyncMmuToolheadsOnEntityAsync(
            reloaded,
            wasMultiMaterial: false,
            mmuGateCount: 0);
        await _dbContext.SaveChangesAsync();

        int mmuCount = await _dbContext.Toolheads
            .CountAsync(t => t.PrinterId == printerId && t.ToolheadType == ToolheadType.MmuGate);

        mmuCount.Should().Be(0, "mmuGateCount=0 should not create any gates");
    }
}
