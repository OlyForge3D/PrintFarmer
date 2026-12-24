using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Data.Migrations;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Startup;
using Farm.Slicer.Module.Data;
using Farm.Slicer.Module.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Web.Api.Tests.Infrastructure;

public sealed class DatabaseMigrationTests
{
    [Fact]
    public async Task CoreMigration_CreatesFreshDatabaseAndIsIdempotent()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);

        DatabaseMigrationResult first = await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Core,
            NullLogger.Instance);
        DatabaseMigrationResult second = await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Core,
            NullLogger.Instance);

        first.LegacySchemaBaselined.Should().BeFalse();
        first.AppliedMigrations.Should().Equal(
            "20260730231403_InitialV2",
            "20260806232640_CanonicalizePrintJobPriority",
            "20260807023655_UsePortableRevisionConcurrency",
            "20260808054302_AddNfcDeviceApproval",
            "20260808162833_AddPowerReadingCompositeIndex",
            "20260811235527_AddRoleUpdatedAtConcurrencyToken",
            "20260812020851_HardenBedClearReplayStorage",
            "20260816094836_RenameHasHeatedChamberToCalibrationHasHeatedChamber",
            "20260820064025_AddQueueRetentionIndexes",
            "20260821152002_AddNozzleHardnessOverride",
            "20260821205923_AddNozzleMaterialCatalog",
            "20260823210035_AddPrinterModelAccelerationFields",
            "20260824020853_RenameCalibrationHasHeatedChamberToHasHeatedChamber",
            "20260825084406_MakeCalibrationAttemptSnapshotIdOptional",
            "20260825110105_RemoveDeprecatedCalibrationPrinterColumns",
            "20260825141109_DropGeneratedProfileRevisionTables",
            "20260825150550_DeletePrinterConfigurationSnapshot",
            "20260825185839_DropDeadCalibrationOrchestrationColumns",
            "20260826051847_AddPrinterModelAliasNormalizedLookup",
            "20260827005237_EnforceNormalizedPrinterModelAliasUniqueness",
            "20260827161050_AddPrinterRotationCursors",
            "20260828155919_AddPrinterCorneringFields",
            "20260829174516_AddCalibrationMethodProgressAndDraftProfile",
            "20260829182206_AddCalibrationDraftProfilePromotionClaim",
            "20260901184722_AddActualPrintTimeTicksShadowColumn",
            "20260903201543_PersistGcodePromotionVirtualDirectory",
            "20260903210517_AllowSharedGcodeFilePromotionCheckpoints",
            "20260912181957_AddDurablePrinterControlOperations",
            "20260912193436_FenceMotionEmergencyStops",
            "20260912202053_TrackEmergencyStopSenders",
            "20260914014156_AddUserPrinterControlMode",
            "20260915042413_RetireTrackedPrinterMotion",
            "20260925012135_AddDispatchOperatorRecovery",
            "20261012013745_AddPrinterShowExternalSpool",
            "20261013004523_CameraPrinterJoinAndLocation",
            "20261013023326_AddDismissedPrinterCameras",
            "20261025192142_AddPrinterFileCatalog",
            "20261026153717_RetireGcodeHarvest",
            "20261027134803_PersistPrinterFileDetails",
            "20261027212835_AddPrinterFileEnrichment",
            "20261104185036_AddBedClearEvaluations",
            "20261104222416_AddPrinterPrintGuardEnabled",
            "20261105000821_AddFailureDetectionIncidentProvider",
            "20261106201513_AddObicoPrintRouting",
            "20261110024730_AddScanCodeAliases",
            "20261110155826_AddPrinterExpectedOffline",
            "20261111013812_ConsolidatePrinterServiceStatus",
            "20261203193626_AddPrinterBedClearConfirmation",
            "20261204220959_MoveLoadedSpoolToToolheads",
            "20261209211756_AddUserPageTourViews",
            "20261210060127_PersistCatalogUpdateKeptValues",
            "20261216214201_AddPrintJobRequestIdIndex",
            "20261217224328_AddToolheadCurrentSpoolSource",
            "20261218003900_PreserveAbortedPrintIdentity",
            "20261218003930_RetainAppliedAbortForBedClearance",
            "20261218004000_ScopeAbortedHistoryToEndpoint",
            "20261218185639_AddIdleAbsenceReconciliationWindow",
            "20261219201139_AddPrusaConnectLocalServers",
            "20261220155507_AddPrusaConnectLocalSyncLease",
            "20261220232255_AddPrusaConnectLocalDeviceResolution",
            "20261221045656_WidenWebhookSecretForEncryption",
            "20261224165432_RestoreImportedPrinterAvailability");
        second.LegacySchemaBaselined.Should().BeFalse();
        second.AppliedMigrations.Should().BeEquivalentTo(first.AppliedMigrations);
        (await context.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task CoreMigration_MovesPrinterLoadedSpoolOntoPrimaryToolheadRespectingExclusivity()
    {
        const string PreviousMigration = "20261203193626_AddPrinterBedClearConfirmation";
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        IMigrator migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration);

        Manufacturer manufacturer = new() { Name = "Spool migration maker" };
        PrinterModel model = new() { Name = "Spool migration model", Manufacturer = manufacturer };
        Printer NewPrinter(string name) => new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            ServerUrl = $"http://{name}.invalid",
            CurrentMaterial = "PLA",
            Manufacturer = manufacturer,
            Model = model,
        };
        // Seed toolheads with SQL so later Toolhead columns absent from this schema are not written.
        (Printer Printer, int Index, bool Primary, ToolheadType Type, int? SpoolId) NewToolhead(
            Printer printer, int index, bool primary, ToolheadType type, int? spoolId) =>
            (printer, index, primary, type, spoolId);

        Printer noToolheads = NewPrinter("no-toolheads");
        Printer emptyPrimary = NewPrinter("empty-primary");
        Printer conflicting = NewPrinter("conflicting");
        Printer heldElsewhere = NewPrinter("held-elsewhere");
        Printer holder = NewPrinter("holder");
        Printer mmu = NewPrinter("mmu");
        Printer noPrimary = NewPrinter("no-primary");
        Printer noPrimaryIndexZeroFree = NewPrinter("no-primary-index-zero-free");
        Printer noPrimaryGateFirst = NewPrinter("no-primary-gate-first");
        Printer mirrored = NewPrinter("mirrored");
        context.Manufacturers.Add(manufacturer);
        context.Printers.AddRange(
            noToolheads, emptyPrimary, conflicting, heldElsewhere, holder, mmu, noPrimary, noPrimaryIndexZeroFree,
            noPrimaryGateFirst, mirrored);
        (Printer Printer, int Index, bool Primary, ToolheadType Type, int? SpoolId)[] seededToolheads =
        [
            NewToolhead(emptyPrimary, 0, primary: true, ToolheadType.Physical, spoolId: null),
            NewToolhead(conflicting, 0, primary: true, ToolheadType.Physical, spoolId: 31),
            NewToolhead(heldElsewhere, 0, primary: true, ToolheadType.Physical, spoolId: null),
            NewToolhead(holder, 0, primary: true, ToolheadType.Physical, spoolId: 40),
            NewToolhead(mmu, 0, primary: true, ToolheadType.Physical, spoolId: null),
            NewToolhead(mmu, 1, primary: false, ToolheadType.MmuGate, spoolId: null),
            NewToolhead(noPrimary, 0, primary: false, ToolheadType.Physical, spoolId: null),
            NewToolhead(noPrimary, 1, primary: false, ToolheadType.Physical, spoolId: null),
            NewToolhead(noPrimaryIndexZeroFree, 1, primary: false, ToolheadType.Physical, spoolId: null),
            NewToolhead(noPrimaryGateFirst, 0, primary: false, ToolheadType.MmuGate, spoolId: null),
            NewToolhead(noPrimaryGateFirst, 1, primary: false, ToolheadType.Physical, spoolId: null),
            NewToolhead(mirrored, 0, primary: true, ToolheadType.Physical, spoolId: null),
            NewToolhead(mirrored, 1, primary: false, ToolheadType.MmuGate, spoolId: 42),
        ];
        _ = await context.SaveChangesAsync();
        foreach ((Printer printer, int index, bool primary, ToolheadType type, int? spoolId) in seededToolheads)
        {
            Guid toolheadId = Guid.NewGuid();
            string name = $"T{index}";
            int typeValue = (int)type;
            DateTime updatedAt = DateTime.UtcNow;
            _ = await context.Database.ExecuteSqlAsync(
                $"INSERT INTO \"Toolheads\" (\"Id\", \"PrinterId\", \"Name\", \"Index\", \"IsPrimary\", \"ToolheadType\", \"CurrentSpoolId\", \"CumulativePrintHours\", \"UpdatedAt\") VALUES ({toolheadId}, {printer.Id}, {name}, {index}, {primary}, {typeValue}, {spoolId}, 0, {updatedAt});");
        }

        foreach ((Guid printerId, int spoolId) in new[]
        {
            (noToolheads.Id, 10), (emptyPrimary.Id, 20), (conflicting.Id, 30), (heldElsewhere.Id, 40), (mmu.Id, 50),
            (noPrimary.Id, 60), (noPrimaryIndexZeroFree.Id, 70), (noPrimaryGateFirst.Id, 80), (mirrored.Id, 42),
        })
        {
            _ = await context.Database.ExecuteSqlRawAsync(
                "UPDATE \"Printers\" SET \"CurrentSpoolId\" = {0} WHERE \"Id\" = {1};",
                spoolId,
                printerId);
        }

        await migrator.MigrateAsync();
        context.ChangeTracker.Clear();
        List<Toolhead> toolheads = await context.Toolheads.AsNoTracking().ToListAsync();
        Toolhead Single(Printer printer, int index) =>
            toolheads.Single(toolhead => toolhead.PrinterId == printer.Id && toolhead.Index == index);

        Toolhead created = toolheads.Should().ContainSingle(toolhead => toolhead.PrinterId == noToolheads.Id).Subject;
        created.Index.Should().Be(0);
        created.IsPrimary.Should().BeTrue();
        created.ToolheadType.Should().Be(ToolheadType.Physical);
        created.Name.Should().Be("Extruder 1");
        created.CurrentSpoolId.Should().Be(10);
        created.CurrentMaterial.Should().Be("PLA");
        Single(emptyPrimary, 0).CurrentSpoolId.Should().Be(20);
        Single(emptyPrimary, 0).CurrentMaterial.Should().Be("PLA");
        Single(conflicting, 0).CurrentSpoolId.Should().Be(31, "an existing toolhead spool wins over the printer scalar");
        Single(heldElsewhere, 0).CurrentSpoolId.Should().BeNull("spool 40 is already loaded on another printer's toolhead");
        Single(holder, 0).CurrentSpoolId.Should().Be(40);
        Single(mmu, 0).CurrentSpoolId.Should().Be(50, "the legacy scalar always lands on the primary toolhead");
        Single(mmu, 1).CurrentSpoolId.Should().BeNull();
        toolheads.Count(toolhead => toolhead.CurrentSpoolId == 40).Should().Be(1);

        toolheads.Count(toolhead => toolhead.PrinterId == noPrimary.Id).Should().Be(
            2, "an existing non-primary toolhead is promoted rather than adding a phantom toolhead");
        Toolhead promoted = Single(noPrimary, 0);
        promoted.IsPrimary.Should().BeTrue("the lowest-index physical toolhead is promoted to primary");
        promoted.CurrentSpoolId.Should().Be(60);
        promoted.CurrentMaterial.Should().Be("PLA");
        Single(noPrimary, 1).IsPrimary.Should().BeFalse();
        Single(noPrimary, 1).CurrentSpoolId.Should().BeNull();
        Toolhead promotedOnlyToolhead = toolheads.Should()
            .ContainSingle(toolhead => toolhead.PrinterId == noPrimaryIndexZeroFree.Id).Subject;
        promotedOnlyToolhead.Index.Should().Be(1);
        promotedOnlyToolhead.IsPrimary.Should().BeTrue();
        promotedOnlyToolhead.CurrentSpoolId.Should().Be(70);
        toolheads.Count(toolhead => toolhead.PrinterId == noPrimaryGateFirst.Id).Should().Be(2);
        Single(noPrimaryGateFirst, 0).IsPrimary.Should().BeFalse("a physical toolhead is preferred over a lower-index gate");
        Single(noPrimaryGateFirst, 0).CurrentSpoolId.Should().BeNull();
        Single(noPrimaryGateFirst, 1).IsPrimary.Should().BeTrue();
        Single(noPrimaryGateFirst, 1).CurrentSpoolId.Should().Be(80);

        Single(mirrored, 0).CurrentSpoolId.Should().Be(42, "mirroring a spool within the same printer is valid");
        Single(mirrored, 1).CurrentSpoolId.Should().Be(42);

        await migrator.MigrateAsync(PreviousMigration);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT \"CurrentSpoolId\" FROM \"Printers\" WHERE \"Name\" = 'mmu';";
        (await command.ExecuteScalarAsync()).Should().Be(50L);
        command.CommandText = "SELECT \"CurrentSpoolId\" FROM \"Printers\" WHERE \"Name\" = 'conflicting';";
        (await command.ExecuteScalarAsync()).Should().Be(31L);
        command.CommandText = "SELECT \"CurrentSpoolId\" FROM \"Printers\" WHERE \"Name\" = 'no-primary';";
        (await command.ExecuteScalarAsync()).Should().Be(60L);
    }

    [Fact]
    public async Task CoreMigration_ConvertsExpectedOfflineIntentWithoutDisablingPrintersWithAssignedOrActiveJobs()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        IMigrator migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20261110155826_AddPrinterExpectedOffline");

        Guid idlePrinterId = Guid.NewGuid();
        Guid assignedPrinterId = Guid.NewGuid();
        Guid printingPrinterId = Guid.NewGuid();
        Guid completedPrinterId = Guid.NewGuid();
        Guid onlinePrinterId = Guid.NewGuid();
        Manufacturer manufacturer = new() { Name = "Migration maker" };
        PrinterModel model = new() { Name = "Migration model", Manufacturer = manufacturer };
        context.Printers.AddRange(
            new Printer { Id = idlePrinterId, Name = "Expected offline idle", ServerUrl = "http://idle.invalid", IsEnabled = true, Manufacturer = manufacturer, Model = model },
            new Printer { Id = assignedPrinterId, Name = "Expected offline assigned", ServerUrl = "http://assigned.invalid", IsEnabled = true, Manufacturer = manufacturer, Model = model },
            new Printer { Id = printingPrinterId, Name = "Expected offline printing", ServerUrl = "http://printing.invalid", IsEnabled = true, Manufacturer = manufacturer, Model = model },
            new Printer { Id = completedPrinterId, Name = "Expected offline completed", ServerUrl = "http://completed.invalid", IsEnabled = true, Manufacturer = manufacturer, Model = model },
            new Printer { Id = onlinePrinterId, Name = "Online", ServerUrl = "http://online.invalid", IsEnabled = true, Manufacturer = manufacturer, Model = model });
        context.Manufacturers.Add(manufacturer);
        _ = await context.SaveChangesAsync();

        await context.Database.ExecuteSqlRawAsync(
            "UPDATE \"Printers\" SET \"ExpectedOfflineSinceUtc\" = '2026-11-10T00:00:00Z' "
            + "WHERE \"Id\" <> {0};",
            onlinePrinterId);
        DateTime now = DateTime.UtcNow;
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO \"PrintJobs\" (\"Id\", \"Revision\", \"Name\", \"AssignedPrinterId\", \"Status\", \"Priority\", \"QueuePosition\", \"CreatedAt\", \"UpdatedAt\", \"QueuedAt\", \"WasSeededFromHistory\", \"IsExternalPrint\", \"Copies\", \"CompletedCopies\") VALUES ({Guid.NewGuid()}, 1, 'Assigned', {assignedPrinterId}, 1, 0, 0, {now}, {now}, {now}, 0, 0, 1, 0)");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO \"PrintJobs\" (\"Id\", \"Revision\", \"Name\", \"AssignedPrinterId\", \"Status\", \"Priority\", \"QueuePosition\", \"CreatedAt\", \"UpdatedAt\", \"QueuedAt\", \"WasSeededFromHistory\", \"IsExternalPrint\", \"Copies\", \"CompletedCopies\") VALUES ({Guid.NewGuid()}, 1, 'Printing', {printingPrinterId}, 3, 0, 0, {now}, {now}, {now}, 0, 0, 1, 0)");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO \"PrintJobs\" (\"Id\", \"Revision\", \"Name\", \"AssignedPrinterId\", \"Status\", \"Priority\", \"QueuePosition\", \"CreatedAt\", \"UpdatedAt\", \"QueuedAt\", \"WasSeededFromHistory\", \"IsExternalPrint\", \"Copies\", \"CompletedCopies\") VALUES ({Guid.NewGuid()}, 1, 'Completed', {completedPrinterId}, 5, 0, 0, {now}, {now}, {now}, 0, 0, 1, 0)");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO \"PrintJobs\" (\"Id\", \"Revision\", \"Name\", \"AssignedPrinterId\", \"Status\", \"Priority\", \"QueuePosition\", \"CreatedAt\", \"UpdatedAt\", \"QueuedAt\", \"WasSeededFromHistory\", \"IsExternalPrint\", \"Copies\", \"CompletedCopies\") VALUES ({Guid.NewGuid()}, 1, 'Online printing', {onlinePrinterId}, 3, 0, 0, {now}, {now}, {now}, 0, 0, 1, 0)");

        await migrator.MigrateAsync();
        context.ChangeTracker.Clear();
        Dictionary<Guid, bool> enabledByPrinter = await context.Printers
            .AsNoTracking()
            .ToDictionaryAsync(printer => printer.Id, printer => printer.IsEnabled);
        Dictionary<string, bool> reviewByJob = await context.PrintJobs
            .AsNoTracking()
            .ToDictionaryAsync(job => job.Name, job => job.RequiresOperatorReview);

        enabledByPrinter[idlePrinterId].Should().BeFalse();
        enabledByPrinter[completedPrinterId].Should().BeFalse();
        enabledByPrinter[assignedPrinterId].Should().BeTrue();
        enabledByPrinter[printingPrinterId].Should().BeTrue();
        enabledByPrinter[onlinePrinterId].Should().BeTrue();
        reviewByJob["Assigned"].Should().BeTrue();
        reviewByJob["Printing"].Should().BeTrue();
        reviewByJob["Completed"].Should().BeFalse();
        reviewByJob["Online printing"].Should().BeFalse();

        (await context.Printers.Where(printer => printer.Id == idlePrinterId)
            .Select(printer => printer.Revision).SingleAsync()).Should().Be(2);
        (await context.Printers.Where(printer => printer.Id == onlinePrinterId)
            .Select(printer => printer.Revision).SingleAsync()).Should().Be(1);
        (await context.PrintJobs.Where(job => job.Name == "Assigned")
            .Select(job => job.Revision).SingleAsync()).Should().Be(2);
        (await context.PrintJobs.Where(job => job.Name == "Online printing")
            .Select(job => job.Revision).SingleAsync()).Should().Be(1);

        await migrator.MigrateAsync("20261110155826_AddPrinterExpectedOffline");
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM \"Printers\" "
            + "WHERE \"ExpectedOfflineSinceUtc\" IS NOT NULL "
            + "AND \"Id\" IN (SELECT \"AssignedPrinterId\" FROM \"PrintJobs\" "
            + "WHERE \"Status\" IN (1, 2, 3, 4));";
        (await command.ExecuteScalarAsync()).Should().Be(0L);
        command.CommandText = "SELECT \"IsEnabled\" FROM \"Printers\" WHERE \"Name\" = 'Expected offline idle';";
        (await command.ExecuteScalarAsync()).Should().Be(0L);
    }

    [Fact]
    public async Task CoreMigration_RestoresAvailabilityOnlyForInServicePrintersLeftUnavailableByImport()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        IMigrator migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20261221045656_WidenWebhookSecretForEncryption");

        Manufacturer manufacturer = new() { Name = "Availability maker" };
        PrinterModel model = new() { Name = "Availability model", Manufacturer = manufacturer };
        Guid importedId = Guid.NewGuid();
        Guid outOfServiceId = Guid.NewGuid();
        Guid availableId = Guid.NewGuid();
        context.Printers.AddRange(
            new Printer { Id = importedId, Name = "Imported", ServerUrl = "http://imported.invalid", IsEnabled = true, IsAvailable = false, Manufacturer = manufacturer, Model = model },
            new Printer { Id = outOfServiceId, Name = "Out of service", ServerUrl = "http://oos.invalid", IsEnabled = false, IsAvailable = false, Manufacturer = manufacturer, Model = model },
            new Printer { Id = availableId, Name = "Available", ServerUrl = "http://available.invalid", IsEnabled = true, IsAvailable = true, Manufacturer = manufacturer, Model = model });
        DateTime acknowledgedAt = DateTime.UtcNow;
        context.PrinterDispatchStates.AddRange(
            new PrinterDispatchState
            {
                PrinterId = importedId,
                AutoDispatchState = AutoDispatchState.Ready,
                BedPreConfirmed = true,
                AcknowledgedJobId = Guid.NewGuid(),
                AcknowledgedAtUtc = acknowledgedAt,
                AcknowledgedPrinterConfigRevision = 1,
            },
            new PrinterDispatchState
            {
                PrinterId = availableId,
                AutoDispatchState = AutoDispatchState.Ready,
                BedPreConfirmed = true,
                AcknowledgedJobId = Guid.NewGuid(),
                AcknowledgedAtUtc = acknowledgedAt,
            });
        _ = await context.SaveChangesAsync();

        await migrator.MigrateAsync();
        context.ChangeTracker.Clear();
        Dictionary<Guid, (bool IsAvailable, long Revision)> printers = await context.Printers
            .AsNoTracking()
            .ToDictionaryAsync(printer => printer.Id, printer => (printer.IsAvailable, printer.Revision));

        printers[importedId].IsAvailable.Should().BeTrue();
        printers[importedId].Revision.Should().Be(2);
        printers[outOfServiceId].IsAvailable.Should().BeFalse("Out of Service stays the operator's control");
        printers[outOfServiceId].Revision.Should().Be(1);
        printers[availableId].IsAvailable.Should().BeTrue();
        printers[availableId].Revision.Should().Be(1);

        // Confirmations recorded while the printer could not dispatch must not start a print after repair.
        PrinterDispatchState repairedState = await context.PrinterDispatchStates.AsNoTracking()
            .SingleAsync(state => state.PrinterId == importedId);
        repairedState.AutoDispatchState.Should().Be(AutoDispatchState.PendingReady);
        repairedState.BedPreConfirmed.Should().BeFalse();
        repairedState.AcknowledgedJobId.Should().BeNull();
        repairedState.AcknowledgedAtUtc.Should().BeNull();
        repairedState.AcknowledgedPrinterConfigRevision.Should().BeNull();
        repairedState.Revision.Should().Be(2);
        PrinterDispatchState untouchedState = await context.PrinterDispatchStates.AsNoTracking()
            .SingleAsync(state => state.PrinterId == availableId);
        untouchedState.AutoDispatchState.Should().Be(AutoDispatchState.Ready);
        untouchedState.BedPreConfirmed.Should().BeTrue();
        untouchedState.AcknowledgedJobId.Should().NotBeNull();
        untouchedState.Revision.Should().Be(1);
    }

    [Fact]
    public async Task CoreMigration_PrinterCatalogUpgradesPopulatedSchemaWithOrdinalIdentityAndPreservesLocalAssets()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        IMigrator migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20261013023326_AddDismissedPrinterCameras");
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "Existing catalog maker" };
        var model = new PrinterModel { Id = Guid.NewGuid(), Name = "Existing catalog model", Manufacturer = manufacturer };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "Existing printer",
            Manufacturer = manufacturer,
            Model = model,
            ServerUrl = "http://migration.invalid",
        };
        var local = new GcodeFile
        {
            Id = Guid.NewGuid(),
            Name = "Existing owned content",
            FileName = "owned.gcode",
            FileHash = "existing-owned-hash",
            Folder = new FolderNode { Id = Guid.NewGuid(), Path = "/", FolderType = "gcode" },
        };
        await using (PrePrintGuardAppDbContext legacyContext = CreatePrePrintGuardContext(context))
        {
            legacyContext.AddRange(printer, local);
            await legacyContext.SaveChangesAsync();
        }

        await ProviderAwareMigrationRunner.MigrateAsync(context, DatabaseMigrationTarget.Core, NullLogger.Instance);
        Printer migratedPrinter = await context.Printers.SingleAsync(x => x.Id == printer.Id);
        GcodeFile migratedLocal = await context.GcodeFiles.SingleAsync(x => x.Id == local.Id);
        Assert.Equal(local.FileHash, migratedLocal.FileHash);
        Assert.Equal(printer.Name, migratedPrinter.Name);
        foreach (string path in new[] { "Parts/Café.gcode", "parts/Café.gcode" })
        {
            context.PrinterFileLocations.Add(new()
            {
                Id = Guid.NewGuid(),
                SourcePrinterId = migratedPrinter.Id,
                RegisteredPrinterId = migratedPrinter.Id,
                StorageRoot = "gcodes",
                RelativePath = path,
                IdentityKey = Farm.Infrastructure.Services.Printers.PrinterInventoryPath.ComputeIdentity("gcodes", path),
            });
        }

        await context.SaveChangesAsync();
        Assert.Equal(2, await context.PrinterFileLocations.CountAsync());
        PrinterFileLocation source = await context.PrinterFileLocations.FirstAsync();
        context.PrinterFileOrigins.Add(new()
        {
            Id = Guid.NewGuid(),
            OperationId = Guid.NewGuid(),
            SourcePrinterId = migratedPrinter.Id,
            LocationId = source.Id,
            GcodeFileId = migratedLocal.Id,
            StorageRoot = source.StorageRoot,
            RelativePath = source.RelativePath,
            ContentSha256 = migratedLocal.FileHash,
        });
        await context.SaveChangesAsync();
        context.Printers.Remove(migratedPrinter);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        Assert.All(await context.PrinterFileLocations.ToArrayAsync(), location =>
        {
            Assert.Null(location.RegisteredPrinterId);
            Assert.Equal(migratedPrinter.Id, location.SourcePrinterId);
        });
        Assert.Equal(migratedLocal.Id, (await context.PrinterFileOrigins.SingleAsync()).GcodeFileId);
        Assert.Single(await context.GcodeFiles.ToArrayAsync());
        Assert.False(context.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task CoreMigration_BackfillsGuidedPrinterControlModeAndPreservesAccountSettings()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        IMigrator migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20260912202053_TrackEmergencyStopSenders");

        Guid userId = Guid.NewGuid();
        Guid settingsId = Guid.NewGuid();
        context.Users.Add(new User
        {
            Id = userId,
            Username = "existing-preference-user",
            Email = "existing-preference@test.com",
            PasswordHash = "test-hash"
        });
        await context.SaveChangesAsync();
        // The pre-upgrade schema has no PrinterControlMode column; insert through its old contract.
        await context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "UserSettings"
                ("Id", "UserId", "Theme", "Locale", "ItemsPerPage", "DefaultSlicerPreset",
                 "PrintablesUsername", "UpdatedAt", "Revision")
            VALUES ({settingsId}, {userId}, 'dark', 'fr', 75, 'custom-preset',
                    'existing-printables-user', {DateTime.UtcNow}, 7);
            """);

        await ProviderAwareMigrationRunner.MigrateAsync(
            context, DatabaseMigrationTarget.Core, NullLogger.Instance);

        UserSettings settings = await context.UserSettings.SingleAsync(u => u.UserId == userId);
        settings.Id.Should().Be(settingsId);
        settings.PrinterControlMode.Should().Be("Guided");
        settings.Theme.Should().Be("dark");
        settings.Locale.Should().Be("fr");
        settings.ItemsPerPage.Should().Be(75);
        settings.DefaultSlicerPreset.Should().Be("custom-preset");
        settings.PrintablesUsername.Should().Be("existing-printables-user");
        settings.Revision.Should().Be(7);

        settings.PrinterControlMode = "Expert";
        await context.SaveChangesAsync();
        await using AppDbContext reloaded = CreateCoreContext(connection);
        UserSettings persisted = await reloaded.UserSettings.SingleAsync(u => u.UserId == userId);
        persisted.PrinterControlMode.Should().Be("Expert");
        persisted.Revision.Should().Be(8);
        context.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Fact]
    public async Task CoreMigration_BackfillsNormalizedPrinterModelAliasLookupColumns()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        IMigrator migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20260825185839_DropDeadCalibrationOrchestrationColumns");

        Guid manufacturerId = Guid.NewGuid();
        Guid printerModelId = Guid.NewGuid();
        Guid aliasId = Guid.NewGuid();
        context.Manufacturers.Add(new Manufacturer
        {
            Id = manufacturerId,
            Name = "Prusa Research",
        });
        context.PrinterModels.Add(new PrinterModel
        {
            Id = printerModelId,
            ManufacturerId = manufacturerId,
            Name = "CORE One",
        });
        _ = await context.SaveChangesAsync();
        _ = await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO "PrinterModelAliases"
                 ("Id", "PrinterModelId", "SlicerModelName", "SlicerType", "CreatedAt")
             VALUES
                 ({aliasId}, {printerModelId}, {"  Prusa Core One  "}, {"  OrcaSlicer  "}, {DateTime.UtcNow});
             """);

        await migrator.MigrateAsync();

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT "SlicerModelNameNormalized", "SlicerTypeNormalized"
            FROM "PrinterModelAliases"
            WHERE "Id" = $id;
            """;
        _ = command.Parameters.AddWithValue("$id", aliasId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetString(0).Should().Be("PRUSA CORE ONE");
        reader.GetString(1).Should().Be("ORCASLICER");
    }

    [Fact]
    public async Task CoreMigration_BackfillsActualPrintTimeTicksShadowColumn()
    {
        // #2346 / spike #2333: EF Core cannot translate a grouped SUM over ActualPrintTime's
        // Ticks because of its TimeSpan value converter, so a plain long? shadow column is
        // synced alongside it. Existing rows created before this migration must be backfilled
        // from the pre-existing ActualPrintTime column (already stored as raw ticks).
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        IMigrator migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20260829182206_AddCalibrationDraftProfilePromotionClaim");

        Guid jobWithDurationId = Guid.NewGuid();
        Guid jobWithoutDurationId = Guid.NewGuid();
        DateTime now = DateTime.UtcNow;
        long ticks = TimeSpan.FromHours(3.5).Ticks;
        _ = await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO "PrintJobs"
                 ("Id", "Name", "Status", "QueuePosition", "IsExternalPrint", "ActualPrintTime", "CreatedAt", "QueuedAt", "UpdatedAt")
             VALUES
                 ({jobWithDurationId}, {"Backfill target"}, {0}, {0}, {false}, {ticks}, {now}, {now}, {now});
             """);
        _ = await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO "PrintJobs"
                 ("Id", "Name", "Status", "QueuePosition", "IsExternalPrint", "ActualPrintTime", "CreatedAt", "QueuedAt", "UpdatedAt")
             VALUES
                 ({jobWithoutDurationId}, {"Backfill target without duration"}, {0}, {0}, {false}, {null}, {now}, {now}, {now});
             """);

        await migrator.MigrateAsync();

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT "Id", "ActualPrintTimeTicks"
            FROM "PrintJobs"
            WHERE "Id" IN ($withDuration, $withoutDuration);
            """;
        _ = command.Parameters.AddWithValue("$withDuration", jobWithDurationId);
        _ = command.Parameters.AddWithValue("$withoutDuration", jobWithoutDurationId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        var backfilled = new Dictionary<Guid, long?>();
        while (await reader.ReadAsync())
        {
            Guid id = reader.GetGuid(0);
            long? backfilledTicks = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            backfilled[id] = backfilledTicks;
        }

        backfilled.Should().HaveCount(2);
        backfilled[jobWithDurationId].Should().Be(ticks);
        backfilled[jobWithoutDurationId].Should().BeNull();
    }

    [Fact]
    public async Task CoreMigration_RejectsCaseAndWhitespaceVariantDuplicatePrinterModelAlias()
    {
        // #2080 N-NORM-1: EnsureModelAliasAsync persists the trimmed raw name while
        // ResolveModelAliasAsync matches on the normalized columns, so the unique constraint must
        // live on the normalized columns too -- otherwise the DB can silently accept two aliases
        // that differ only by case/whitespace, which the read path can never tell apart.
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        _ = await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Core,
            NullLogger.Instance);

        Guid manufacturerId = Guid.NewGuid();
        Guid printerModelId = Guid.NewGuid();
        context.Manufacturers.Add(new Manufacturer
        {
            Id = manufacturerId,
            Name = "Prusa Research",
        });
        context.PrinterModels.Add(new PrinterModel
        {
            Id = printerModelId,
            ManufacturerId = manufacturerId,
            Name = "CORE One",
        });
        _ = await context.SaveChangesAsync();

        _ = await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO "PrinterModelAliases"
                 ("Id", "PrinterModelId", "SlicerModelName", "SlicerModelNameNormalized",
                  "SlicerType", "SlicerTypeNormalized", "CreatedAt")
             VALUES
                 ({Guid.NewGuid()}, {printerModelId}, {"Prusa Core One"}, {"PRUSA CORE ONE"},
                  {"OrcaSlicer"}, {"ORCASLICER"}, {DateTime.UtcNow});
             """);

        Func<Task> duplicateInsert = async () => await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO "PrinterModelAliases"
                 ("Id", "PrinterModelId", "SlicerModelName", "SlicerModelNameNormalized",
                  "SlicerType", "SlicerTypeNormalized", "CreatedAt")
             VALUES
                 ({Guid.NewGuid()}, {printerModelId}, {"  prusa core one  "}, {"PRUSA CORE ONE"},
                  {"orcaslicer"}, {"ORCASLICER"}, {DateTime.UtcNow});
             """);

        _ = await duplicateInsert.Should().ThrowAsync<SqliteException>();
    }

    [Fact]
    public async Task CoreMigration_DeduplicatesPreExistingCaseVariantAliasesBeforeEnforcingUniqueness()
    {
        // #2080 N-NORM-1 (review finding, Vasquez): a database that already accumulated
        // case/whitespace-variant duplicate aliases under the old raw-column unique index would
        // otherwise fail outright when EnforceNormalizedPrinterModelAliasUniqueness tries to
        // create its normalized-column unique index. The migration must dedupe first.
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        IMigrator migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20260826051847_AddPrinterModelAliasNormalizedLookup");

        Guid manufacturerId = Guid.NewGuid();
        Guid printerModelId = Guid.NewGuid();
        context.Manufacturers.Add(new Manufacturer
        {
            Id = manufacturerId,
            Name = "Prusa Research",
        });
        context.PrinterModels.Add(new PrinterModel
        {
            Id = printerModelId,
            ManufacturerId = manufacturerId,
            Name = "CORE One",
        });
        _ = await context.SaveChangesAsync();

        // Migration dedup keeps the row with the textually smaller Id per duplicate group (see
        // the migration's own dedup SQL, which self-joins on "Id" > "Id"). Guid.NewGuid() values
        // are random, so assign deterministically here (review finding, Vasquez): otherwise this
        // assertion is flaky -- whichever of the two randomly-generated ids happens to sort lower
        // survives, not necessarily the one this test labels "survivor".
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        (Guid survivorId, Guid duplicateId) = string.CompareOrdinal(first.ToString(), second.ToString()) <= 0
            ? (first, second)
            : (second, first);
        _ = await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO "PrinterModelAliases"
                 ("Id", "PrinterModelId", "SlicerModelName", "SlicerModelNameNormalized",
                  "SlicerType", "SlicerTypeNormalized", "CreatedAt")
             VALUES
                 ({survivorId}, {printerModelId}, {"Prusa Core One"}, {"PRUSA CORE ONE"},
                  {"OrcaSlicer"}, {"ORCASLICER"}, {DateTime.UtcNow});
             """);
        _ = await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO "PrinterModelAliases"
                 ("Id", "PrinterModelId", "SlicerModelName", "SlicerModelNameNormalized",
                  "SlicerType", "SlicerTypeNormalized", "CreatedAt")
             VALUES
                 ({duplicateId}, {printerModelId}, {"  prusa core one  "}, {"PRUSA CORE ONE"},
                  {"orcaslicer"}, {"ORCASLICER"}, {DateTime.UtcNow});
             """);

        Func<Task> migrateFurther = async () => await migrator.MigrateAsync(
            "20260827005237_EnforceNormalizedPrinterModelAliasUniqueness");

        _ = await migrateFurther.Should().NotThrowAsync(
            "the migration must deduplicate pre-existing case/whitespace-variant rows before " +
            "creating the normalized-column unique index");

        List<Guid> remainingIds = await context.Set<PrinterModelAlias>()
            .Where(a => a.PrinterModelId == printerModelId)
            .Select(a => a.Id)
            .ToListAsync();
        _ = remainingIds.Should().ContainSingle()
            .Which.Should().Be(survivorId, "the dedup step must keep the lowest-Id row per group");
    }

    [Fact]
    public async Task CoreMigration_SeedsBuiltInNozzleMaterialsMatchingPreCatalogHardnessBaseline()
    {
        // #1827 dispatch/backward-compat parity: prior to this test, no test asserted the actual
        // seeded IsHardened values from the AddNozzleMaterialCatalog migration's raw SQL --
        // DatabaseMigrationTests only asserted migration name ordering. Baseline recovered from
        // the pre-catalog IsHardenedByMaterial(NozzleType) static switch (commit eb2804eb1's
        // predecessor), which this migration's SQL and DataSeedService.SeedNozzleMaterialsAsync
        // must both continue to reproduce exactly.
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);

        _ = await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Core,
            NullLogger.Instance);
        context.ChangeTracker.Clear();

        var seeded = await context.NozzleMaterials
            .OrderBy(m => m.Name)
            .Select(m => new { m.Name, m.IsHardened, m.IsBuiltIn })
            .ToListAsync();

        seeded.Should().BeEquivalentTo(new[]
        {
            new { Name = "Abrasive", IsHardened = true, IsBuiltIn = true },
            new { Name = "Brass", IsHardened = false, IsBuiltIn = true },
            new { Name = "Diamond", IsHardened = true, IsBuiltIn = true },
            new { Name = "HardenedSteel", IsHardened = true, IsBuiltIn = true },
            new { Name = "PlatedCopper", IsHardened = false, IsBuiltIn = true },
            new { Name = "Ruby", IsHardened = true, IsBuiltIn = true },
            new { Name = "StainlessSteel", IsHardened = false, IsBuiltIn = true },
            new { Name = "ToolSteel", IsHardened = true, IsBuiltIn = true },
            new { Name = "TungstenCarbide", IsHardened = true, IsBuiltIn = true },
        });
    }

    [Fact]
    public async Task CoreMigration_BackfillsLegacyNozzleTypeToMatchingNozzleMaterial()
    {
        // #1827: locks in that a pre-existing NozzleModelDefinition row (created before the
        // catalog existed, with the legacy int NozzleType column) is backfilled to the
        // NozzleMaterial with the matching Name -- and that the resulting IsHardened value is
        // unchanged from what the pre-catalog NozzleType would have implied.
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        IMigrator migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20260821152002_AddNozzleHardnessOverride");

        Guid manufacturerId = Guid.NewGuid();
        context.Manufacturers.Add(new Manufacturer
        {
            Id = manufacturerId,
            Name = "Legacy Mfg",
        });
        _ = await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        // Legacy NozzleType enum value 5 = Diamond (Brass=0, HardenedSteel=1, StainlessSteel=2,
        // TungstenCarbide=3, Abrasive=4, Diamond=5, Ruby=6, PlatedCopper=7, ToolSteel=8).
        Guid nozzleId = Guid.NewGuid();
        _ = await context.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "NozzleModelDefinitions"
                ("Id", "Name", "Diameter", "NozzleType", "HardnessOverride", "NozzleInterface", "MaxTemp", "ManufacturerId")
            VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {6}, {7});
            """,
            nozzleId, "Legacy Diamond 0.4", 0.4, 5, 0, 0, 500, manufacturerId);

        _ = await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Core,
            NullLogger.Instance);
        context.ChangeTracker.Clear();

        NozzleModelDefinition migrated = await context.NozzleModelDefinitions
            .Include(n => n.NozzleMaterial)
            .SingleAsync(n => n.Id == nozzleId);

        _ = migrated.NozzleMaterial!.Name.Should().Be(nameof(NozzleType.Diamond));
        _ = migrated.IsHardened.Should().BeTrue(
            "the pre-catalog NozzleType=Diamond row must backfill to the Diamond " +
            "NozzleMaterial, which is hardened");
    }

    [Fact]
    public async Task CoreMigration_NormalizesLegacyPrintJobPrioritiesBeforeAddingConstraint()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        IMigrator migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20260730231403_InitialV2");

        // Raw SQL insert (rather than context.PrintJobs.Add) because the current PrintJob model
        // includes columns added by later migrations (e.g. ActualPrintTimeTicks, #2346), which do
        // not exist yet in the InitialV2 schema this test intentionally seeds against.
        DateTime now = new(2026, 8, 6, 23, 30, 0, DateTimeKind.Utc);
        Guid negativePriorityId = Guid.NewGuid();
        Guid oversizedPriorityId = Guid.NewGuid();
        _ = await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO "PrintJobs"
                 ("Id", "Revision", "Name", "Status", "Priority", "QueuePosition", "IsExternalPrint", "CreatedAt", "UpdatedAt", "QueuedAt")
             VALUES
                 ({negativePriorityId}, {1L}, {"Legacy negative priority"}, {(int)PrintJobStatus.Queued}, {-1}, {0}, {false}, {now}, {now}, {now});
             """);
        _ = await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO "PrintJobs"
                 ("Id", "Revision", "Name", "Status", "Priority", "QueuePosition", "IsExternalPrint", "CreatedAt", "UpdatedAt", "QueuedAt")
             VALUES
                 ({oversizedPriorityId}, {1L}, {"Legacy oversized priority"}, {(int)PrintJobStatus.Queued}, {100}, {0}, {false}, {now}, {now}, {now});
             """);
        context.ChangeTracker.Clear();

        _ = await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Core,
            NullLogger.Instance);

        int[] priorities = await context.PrintJobs
            .OrderBy(job => job.Name)
            .Select(job => job.Priority)
            .ToArrayAsync();
        priorities.Should().Equal((int)PrintJobPriority.Low, (int)PrintJobPriority.Urgent);
    }

    [Fact]
    public async Task CoreMigration_SeedsOutboxSequenceFenceWithPortableRevision()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);

        _ = await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Core,
            NullLogger.Instance);
        context.ChangeTracker.Clear();

        OutboxSequenceState seeded = await context.OutboxSequenceStates.SingleAsync(s => s.Id == 1);
        seeded.NextSequence.Should().Be(0L);
        seeded.Revision.Should().Be(1L);
        seeded.RowVersion.Should().Equal(RevisionETag.EncodeBytes(1));

        seeded.NextSequence = 1L;
        _ = await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        OutboxSequenceState stamped = await context.OutboxSequenceStates.SingleAsync(s => s.Id == 1);
        stamped.RowVersion.Should().NotBeNullOrEmpty(
            "StampRowVersions() must write a concurrency token once the application saves the row");
    }

    [Fact]
    public async Task CoreMigration_BackfillsExistingZeroRevisionAndAllowsUpdate()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        IMigrator migrator = context.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20260806232640_CanonicalizePrintJobPriority");
        _ = await context.Database.ExecuteSqlRawAsync(
            "UPDATE \"DispatchSettings\" SET \"Revision\" = 0;");

        _ = await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Core,
            NullLogger.Instance);
        context.ChangeTracker.Clear();

        DispatchSettings settings = await context.DispatchSettings.SingleAsync();
        settings.Revision.Should().Be(1);
        settings.IdleThresholdSeconds++;
        _ = await context.SaveChangesAsync();
        settings.Revision.Should().Be(2);
    }

    [Fact]
    public async Task CoreMigration_BaselinesVerifiedEnsureCreatedDatabase()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        _ = await context.Database.EnsureCreatedAsync();

        DatabaseMigrationResult result = await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Core,
            NullLogger.Instance);

        result.LegacySchemaBaselined.Should().BeTrue();
        result.AppliedMigrations.Should().NotBeEmpty();
        (await context.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Migration_ArbitrarilyNamedFirstMigration_WritesHistoryRow()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using ArbitraryBaselineDbContext context = CreateArbitraryBaselineContext(connection);
        _ = await context.Database.EnsureCreatedAsync();

        _ = await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            new DatabaseMigrationTarget("test", "BaselineEntities"),
            NullLogger.Instance);

        context.Database.GetMigrations().Should().Equal(ArbitraryNamedBaselineMigration.MigrationId);
        (await ReadAppliedMigrationIdsAsync(connection))
            .Should().Equal(ArbitraryNamedBaselineMigration.MigrationId);
    }

    [Fact]
    public async Task CoreMigration_WithoutMigrationAssembly_FailsBeforeTouchingSchema()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContextWithoutMigrations(connection);
        _ = await context.Database.EnsureCreatedAsync();

        Func<Task> migrate = async () => await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Core,
            NullLogger.Instance);

        DatabaseMigrationContractException exception =
            (await migrate.Should().ThrowAsync<DatabaseMigrationContractException>()).Which;
        exception.Code.Should().Be("migration_assembly_missing");
        exception.Message.Should().Contain("No SQLite migrations were found");
        (await TableExistsAsync(connection, "Printers")).Should().BeTrue();
        (await TableExistsAsync(connection, "__EFMigrationsHistory")).Should().BeFalse();
    }

    [Fact]
    public async Task ProgramHelpersInitialization_PopulatedSchemaWithoutMigrationAssembly_PropagatesFailure()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        _ = builder.Services.AddLogging();
        _ = builder.Services.AddDbContext<AppDbContext>(options => options.UseSqlite(connection));
        _ = builder.Services.AddScoped(_ => Mock.Of<IDatabaseInitializer>());
        _ = builder.Services.AddSingleton<IStartupStatus, StartupStatus>();
        await using WebApplication app = builder.Build();

        await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
        {
            AppDbContext context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            _ = await context.Database.EnsureCreatedAsync();
        }

        Func<Task> initialize = async () => await ProgramHelpers.InitializeDatabaseAsync(app);

        DatabaseMigrationContractException exception =
            (await initialize.Should().ThrowAsync<DatabaseMigrationContractException>()).Which;
        exception.Code.Should().Be("migration_assembly_missing");
        exception.Message.Should().Contain("No SQLite migrations were found");
        (await TableExistsAsync(connection, "Printers")).Should().BeTrue();
        (await TableExistsAsync(connection, "__EFMigrationsHistory")).Should().BeFalse();
    }

    [Fact]
    public async Task ProgramHelpersInitialization_NativePushPreStepFailure_PropagatesBeforeMigration()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteConnection connection = database.Connection;
        var initializer = new Mock<IDatabaseInitializer>();
        var startupStatus = new StartupStatus();
        await using WebApplication app = CreateTestApplication(connection, initializer, startupStatus);
        await EnsureLegacySchemaAsync(app);
        await ExecuteSqlAsync(
            connection,
            """
            DROP TABLE "DeviceTokens";
            CREATE VIEW "DeviceTokens" AS SELECT 'blocked' AS "Id";
            """);

        Func<Task> initialize = async () => await ProgramHelpers.InitializeDatabaseAsync(app);

        SqliteException exception = (await initialize.Should().ThrowAsync<SqliteException>()).Which;
        exception.Message.Should().Contain("Cannot add a column to a view");
        initializer.Verify(
            service => service.InitializeAsync(
                It.IsAny<string>(),
                It.IsAny<int>(),
                It.IsAny<int>()),
            Times.Never);
        startupStatus.Phase.Should().Be(StartupPhase.Starting);
        (await TableExistsAsync(connection, "__EFMigrationsHistory")).Should().BeFalse();
    }

    [Fact]
    public async Task ProgramHelpersInitialization_MutationWatermarkPreStepFailure_PropagatesAfterNativePushBeforeMigration()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteConnection connection = database.Connection;
        var initializer = new Mock<IDatabaseInitializer>();
        var startupStatus = new StartupStatus();
        await using WebApplication app = CreateTestApplication(connection, initializer, startupStatus);
        await EnsureLegacySchemaAsync(app);
        await ExecuteSqlAsync(
            connection,
            """
            ALTER TABLE "DeviceTokens" DROP COLUMN "RegistrationVersion";
            DROP TABLE "MutationCounters";
            CREATE VIEW "MutationCounters" AS SELECT 1 AS "Id", 0 AS "Value";
            """);

        Func<Task> initialize = async () => await ProgramHelpers.InitializeDatabaseAsync(app);

        SqliteException exception = (await initialize.Should().ThrowAsync<SqliteException>()).Which;
        exception.Message.Should().Contain("MutationCounters");
        (await ColumnExistsAsync(connection, "DeviceTokens", "RegistrationVersion")).Should().BeTrue(
            "the native-push pre-step must commit before the mutation-watermark pre-step runs");
        initializer.Verify(
            service => service.InitializeAsync(
                It.IsAny<string>(),
                It.IsAny<int>(),
                It.IsAny<int>()),
            Times.Never);
        startupStatus.Phase.Should().Be(StartupPhase.Starting);
        (await TableExistsAsync(connection, "__EFMigrationsHistory")).Should().BeFalse();
    }

    [Fact]
    public async Task ProgramHelpersInitialization_LegacyPreStepsCompleteBeforeMigrationHistoryIsRecorded()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteConnection connection = database.Connection;
        var initializer = new Mock<IDatabaseInitializer>();
        var startupStatus = new StartupStatus();
        await using WebApplication app = CreateTestApplication(connection, initializer, startupStatus);
        await EnsureLegacySchemaAsync(app);
        await ExecuteSqlAsync(
            connection,
            """ALTER TABLE "DeviceTokens" DROP COLUMN "RegistrationVersion";""");

        await ProgramHelpers.InitializeDatabaseAsync(app);

        (await ColumnExistsAsync(connection, "DeviceTokens", "RegistrationVersion")).Should().BeTrue();
        (await ReadAppliedMigrationIdsAsync(connection)).Should().Equal(
            "20260730231403_InitialV2",
            "20260806232640_CanonicalizePrintJobPriority",
            "20260807023655_UsePortableRevisionConcurrency",
            "20260808054302_AddNfcDeviceApproval",
            "20260808162833_AddPowerReadingCompositeIndex",
            "20260811235527_AddRoleUpdatedAtConcurrencyToken",
            "20260812020851_HardenBedClearReplayStorage",
            "20260816094836_RenameHasHeatedChamberToCalibrationHasHeatedChamber",
            "20260820064025_AddQueueRetentionIndexes",
            "20260821152002_AddNozzleHardnessOverride",
            "20260821205923_AddNozzleMaterialCatalog",
            "20260823210035_AddPrinterModelAccelerationFields",
            "20260824020853_RenameCalibrationHasHeatedChamberToHasHeatedChamber",
            "20260825084406_MakeCalibrationAttemptSnapshotIdOptional",
            "20260825110105_RemoveDeprecatedCalibrationPrinterColumns",
            "20260825141109_DropGeneratedProfileRevisionTables",
            "20260825150550_DeletePrinterConfigurationSnapshot",
            "20260825185839_DropDeadCalibrationOrchestrationColumns",
            "20260826051847_AddPrinterModelAliasNormalizedLookup",
            "20260827005237_EnforceNormalizedPrinterModelAliasUniqueness",
            "20260827161050_AddPrinterRotationCursors",
            "20260828155919_AddPrinterCorneringFields",
            "20260829174516_AddCalibrationMethodProgressAndDraftProfile",
            "20260829182206_AddCalibrationDraftProfilePromotionClaim",
            "20260901184722_AddActualPrintTimeTicksShadowColumn",
            "20260903201543_PersistGcodePromotionVirtualDirectory",
            "20260903210517_AllowSharedGcodeFilePromotionCheckpoints",
            "20260912181957_AddDurablePrinterControlOperations",
            "20260912193436_FenceMotionEmergencyStops",
            "20260912202053_TrackEmergencyStopSenders",
            "20260914014156_AddUserPrinterControlMode",
            "20260915042413_RetireTrackedPrinterMotion",
            "20260925012135_AddDispatchOperatorRecovery",
            "20261012013745_AddPrinterShowExternalSpool",
            "20261013004523_CameraPrinterJoinAndLocation",
            "20261013023326_AddDismissedPrinterCameras",
            "20261025192142_AddPrinterFileCatalog",
            "20261026153717_RetireGcodeHarvest",
            "20261027134803_PersistPrinterFileDetails",
            "20261027212835_AddPrinterFileEnrichment",
            "20261104185036_AddBedClearEvaluations",
            "20261104222416_AddPrinterPrintGuardEnabled",
            "20261105000821_AddFailureDetectionIncidentProvider",
            "20261106201513_AddObicoPrintRouting",
            "20261110024730_AddScanCodeAliases",
            "20261110155826_AddPrinterExpectedOffline",
            "20261111013812_ConsolidatePrinterServiceStatus",
            "20261203193626_AddPrinterBedClearConfirmation",
            "20261204220959_MoveLoadedSpoolToToolheads",
            "20261209211756_AddUserPageTourViews",
            "20261210060127_PersistCatalogUpdateKeptValues",
            "20261216214201_AddPrintJobRequestIdIndex",
            "20261217224328_AddToolheadCurrentSpoolSource",
            "20261218003900_PreserveAbortedPrintIdentity",
            "20261218003930_RetainAppliedAbortForBedClearance",
            "20261218004000_ScopeAbortedHistoryToEndpoint",
            "20261218185639_AddIdleAbsenceReconciliationWindow",
            "20261219201139_AddPrusaConnectLocalServers",
            "20261220155507_AddPrusaConnectLocalSyncLease",
            "20261220232255_AddPrusaConnectLocalDeviceResolution",
            "20261221045656_WidenWebhookSecretForEncryption",
            "20261224165432_RestoreImportedPrinterAvailability");
        startupStatus.IsDatabaseSchemaReady.Should().BeTrue();
        startupStatus.Phase.Should().Be(StartupPhase.Ready);
    }

    [Fact]
    public async Task ProgramHelpersInitialization_SeedingFailure_RemainsNonFatal()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteConnection connection = database.Connection;
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        var loggerProvider = new RecordingLoggerProvider();
        _ = builder.Logging.AddProvider(loggerProvider);
        _ = builder.Services.AddDbContext<AppDbContext>(
            options => options.UseSqlite(
                connection,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")));
        var initializer = new Mock<IDatabaseInitializer>();
        var seedingException = new InvalidOperationException("Synthetic seeding failure");
        _ = initializer
            .Setup(service => service.InitializeAsync(
                It.IsAny<string>(),
                It.IsAny<int>(),
                It.IsAny<int>()))
            .ThrowsAsync(seedingException);
        _ = builder.Services.AddScoped(_ => initializer.Object);
        var startupStatus = new StartupStatus();
        _ = builder.Services.AddSingleton<IStartupStatus>(startupStatus);
        _ = builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        var backfillStatus = new Farm.Infrastructure.Services.Security.SensitiveDataBackfillStatus();
        _ = builder.Services.AddSingleton(backfillStatus);
        _ = builder.Services.AddScoped<Farm.Infrastructure.Services.Security.SensitiveDataBackfillService>();
        await using WebApplication app = builder.Build();

        Func<Task> initialize = async () => await ProgramHelpers.InitializeDatabaseAsync(app);

        _ = await initialize.Should().NotThrowAsync();
        backfillStatus.Current.Should().NotBeNull(
            "the backfill must run even when reference-data seeding fails");
        backfillStatus.Current!.Result.Should().NotBeNull(
            "legacy plaintext credentials must be protected even when reference-data seeding fails");

        initializer.Verify(
            service => service.InitializeAsync(
                It.IsAny<string>(),
                It.IsAny<int>(),
                It.IsAny<int>()),
            Times.Once);
        startupStatus.Phase.Should().Be(
            StartupPhase.Starting,
            "reference-data seeding failure keeps startup degraded rather than reporting ready");
        startupStatus.IsDatabaseSchemaReady.Should().BeTrue(
            "database-backed infrastructure may start after migration even when optional reference-data seeding fails");
        (await TableExistsAsync(connection, "__EFMigrationsHistory")).Should().BeTrue(
            "migration and schema validation must complete before reference-data seeding");
        loggerProvider.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning
            && ReferenceEquals(entry.Exception, seedingException)
            && entry.Message == "[Startup] Database seeding failed (non-fatal)");

        // The first run created the schema. Store a legacy plaintext secret and restart: the
        // seeding-failure path must still protect it.
        Guid webhookId = Guid.NewGuid();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using (SqliteCommand insert = connection.CreateCommand())
        {
            insert.CommandText =
                "INSERT INTO \"WebhookSubscriptions\" (\"Id\", \"Name\", \"Url\", \"Secret\", \"EventTypes\", \"IsActive\", \"ConsecutiveFailures\", \"MaxConsecutiveFailures\", \"CreatedAt\") " +
                "VALUES ($id, 'legacy', 'http://hook.local/', 'legacy-plaintext-secret', '*', 1, 0, 10, '2026-01-01 00:00:00')";
            _ = insert.Parameters.AddWithValue("$id", webhookId.ToString().ToUpperInvariant());
            _ = await insert.ExecuteNonQueryAsync();
        }

        _ = await initialize.Should().NotThrowAsync();
        string? stored;
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using (SqliteCommand read = connection.CreateCommand())
        {
            read.CommandText = "SELECT \"Secret\" FROM \"WebhookSubscriptions\"";
            stored = (string?)await read.ExecuteScalarAsync();
        }

        stored.Should().NotBe("legacy-plaintext-secret");
        app.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(Farm.Infrastructure.Services.Security.SensitiveDataProtector.Purpose)
            .Unprotect(stored!).Should().Be("legacy-plaintext-secret");
    }

    [Fact]
    public async Task CoreMigration_BaselinePreservesPopulatedLegacyData()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        _ = await context.Database.EnsureCreatedAsync();
        Guid manufacturerId = Guid.NewGuid();
        _ = context.Manufacturers.Add(new Manufacturer
        {
            Id = manufacturerId,
            Name = "Preserved legacy manufacturer",
        });
        _ = await context.SaveChangesAsync();

        DatabaseMigrationResult result = await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Core,
            NullLogger.Instance);

        _ = result.LegacySchemaBaselined.Should().BeTrue();
        _ = (await context.Manufacturers.AsNoTracking()
                .AnyAsync(manufacturer => manufacturer.Id == manufacturerId))
            .Should().BeTrue();
    }

    [Fact]
    public async Task CoreMigration_RejectsPartialLegacySchemaWithoutRecordingHistory()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using (SqliteCommand createCommand = connection.CreateCommand())
        {
            createCommand.CommandText = "CREATE TABLE Printers (Id TEXT NOT NULL PRIMARY KEY)";
            _ = await createCommand.ExecuteNonQueryAsync();
        }

        await using AppDbContext context = CreateCoreContext(connection);

        Func<Task> migrate = async () => await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Core,
            NullLogger.Instance);

        DatabaseMigrationContractException exception =
            (await migrate.Should().ThrowAsync<DatabaseMigrationContractException>()).Which;
        exception.Code.Should().Be("schema_validation_failed");
        (await TableExistsAsync(connection, "__EFMigrationsHistory")).Should().BeFalse();
    }

    [Fact]
    public Task CoreMigration_RejectsLegacySchemaWithMissingIndexWithoutRecordingHistory()
    {
        return AssertCorruptedLegacySchemaRejectedAsync(
            """DROP INDEX "IX_UserTasks_SourceKind_SourceId";""",
            "UserTasks (unique index: SOURCEKIND|SOURCEID)");
    }

    [Fact]
    public Task CoreMigration_RejectsLegacySchemaWithWrongIndexNameWithoutRecordingHistory()
    {
        return AssertCorruptedLegacySchemaRejectedAsync(
            """
            DROP INDEX "IX_FileHealthAudits_AuditType";
            CREATE INDEX "IX_FileHealthAudits_AuditType_Wrong"
                ON "FileHealthAudits" ("AuditType");
            """,
            "FileHealthAudits (index: AUDITTYPE) " +
            "(name: IX_FILEHEALTHAUDITS_AUDITTYPE; sort: ASC; collation: BINARY; source: explicit)");
    }

    [Fact]
    public Task CoreMigration_RejectsLegacySchemaWithWrongIndexDirectionWithoutRecordingHistory()
    {
        return AssertCorruptedLegacySchemaRejectedAsync(
            """
            DROP INDEX "IX_FileHealthAudits_AuditType_AuditDate";
            CREATE INDEX "IX_FileHealthAudits_AuditType_AuditDate"
                ON "FileHealthAudits" ("AuditType" ASC, "AuditDate" ASC);
            """,
            "FileHealthAudits (index: AUDITTYPE|AUDITDATE) " +
            "(name: IX_FILEHEALTHAUDITS_AUDITTYPE_AUDITDATE; sort: ASC|DESC; " +
            "collation: BINARY|BINARY; source: explicit)");
    }

    [Fact]
    public Task CoreMigration_RejectsLegacySchemaWithWrongIndexCollationWithoutRecordingHistory()
    {
        return AssertCorruptedLegacySchemaRejectedAsync(
            """
            DROP INDEX "IX_Bins_Code";
            CREATE UNIQUE INDEX "IX_Bins_Code" ON "Bins" ("Code" COLLATE NOCASE);
            """,
            "Bins (unique index: CODE) " +
            "(name: IX_BINS_CODE; sort: ASC; collation: BINARY; source: explicit)");
    }

    [Fact]
    public Task CoreMigration_RejectsLegacySchemaWithWrongPrimaryKeyDirectionWithoutRecordingHistory()
    {
        return AssertCorruptedLegacySchemaRejectedAsync(
            BuildRetryPoliciesReplacementSql(
                """INTEGER NOT NULL DEFAULT 3""",
                """TEXT NOT NULL CONSTRAINT "PK_RetryPolicies" PRIMARY KEY DESC"""),
            "RetryPolicies (unique index: ID) " +
            "(name: <sqlite-autoindex>; sort: ASC; collation: BINARY; source: primary key)");
    }

    [Fact]
    public Task CoreMigration_RejectsLegacySchemaWithWrongPrimaryKeyCollationWithoutRecordingHistory()
    {
        return AssertCorruptedLegacySchemaRejectedAsync(
            BuildRetryPoliciesReplacementSql(
                """INTEGER NOT NULL DEFAULT 3""",
                """TEXT COLLATE NOCASE NOT NULL CONSTRAINT "PK_RetryPolicies" PRIMARY KEY"""),
            "RetryPolicies (unique index: ID) " +
            "(name: <sqlite-autoindex>; sort: ASC; collation: BINARY; source: primary key)");
    }

    [Fact]
    public Task CoreMigration_RejectsLegacySchemaWithWrongColumnTypeWithoutRecordingHistory()
    {
        return AssertCorruptedLegacySchemaRejectedAsync(
            BuildRetryPoliciesReplacementSql("""TEXT NOT NULL DEFAULT 3"""),
            "RetryPolicies.MaxRetries (store type)");
    }

    [Fact]
    public Task CoreMigration_RejectsLegacySchemaWithWrongNullabilityWithoutRecordingHistory()
    {
        return AssertCorruptedLegacySchemaRejectedAsync(
            BuildRetryPoliciesReplacementSql("""INTEGER NULL DEFAULT 3"""),
            "RetryPolicies.MaxRetries (nullability)");
    }

    [Fact]
    public Task CoreMigration_RejectsLegacySchemaWithoutAutoIncrementWithoutRecordingHistory()
    {
        return AssertCorruptedLegacySchemaRejectedAsync(
            """
            PRAGMA writable_schema = ON;
            UPDATE sqlite_schema
            SET sql = replace(sql, ' AUTOINCREMENT', '')
            WHERE type = 'table' AND name = 'AppSettingsEntities';
            PRAGMA writable_schema = OFF;
            """,
            "AppSettingsEntities.Id (autoincrement)");
    }

    [Fact]
    public Task CoreMigration_RejectsNullableTextPrimaryKeyWithoutRecordingHistory()
    {
        return AssertCorruptedLegacySchemaRejectedAsync(
            BuildRetryPoliciesReplacementSql(
                """INTEGER NOT NULL DEFAULT 3""",
                """TEXT CONSTRAINT "PK_RetryPolicies" PRIMARY KEY"""),
            "RetryPolicies.Id (nullability)");
    }

    [Fact]
    public Task CoreMigration_RejectsLegacySchemaWithWrongForeignKeyWithoutRecordingHistory()
    {
        return AssertCorruptedLegacySchemaRejectedAsync(
            BuildUserRolesReplacementSql("ON DELETE NO ACTION"),
            "UserRoles (foreign key: ROLEID -> ROLES.ID)");
    }

    [Fact]
    public Task CoreMigration_RejectsLegacySchemaWithWrongForeignKeyUpdateWithoutRecordingHistory()
    {
        return AssertCorruptedLegacySchemaRejectedAsync(
            BuildUserRolesReplacementSql("ON UPDATE CASCADE ON DELETE CASCADE"),
            "UserRoles (foreign key: ROLEID -> ROLES.ID)");
    }

    [Fact]
    public Task CoreMigration_RejectsLegacySchemaWithMissingCheckConstraintWithoutRecordingHistory()
    {
        return AssertCorruptedLegacySchemaRejectedAsync(
            """
            PRAGMA foreign_keys = OFF;
            CREATE TABLE "Bins_replacement" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_Bins" PRIMARY KEY,
                "Code" TEXT NOT NULL,
                "Name" TEXT NOT NULL,
                "Location" TEXT NULL,
                "Notes" TEXT NULL,
                "IsActive" INTEGER NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL
                /* CHECK ("Code" = UPPER("Code")) */
            );
            DROP TABLE "Bins";
            ALTER TABLE "Bins_replacement" RENAME TO "Bins";
            CREATE UNIQUE INDEX "IX_Bins_Code" ON "Bins" ("Code");
            CREATE INDEX "IX_Bins_IsActive" ON "Bins" ("IsActive");
            PRAGMA foreign_keys = ON;
            """,
            """Bins (check constraint: "Code" = UPPER("Code"))""");
    }

    [Fact]
    public async Task SlicerMigration_UsesIndependentSqliteMigrationSet()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using SlicerDbContext context = CreateSlicerContext(connection);

        DatabaseMigrationResult result = await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Slicer,
            NullLogger.Instance);

        result.LegacySchemaBaselined.Should().BeFalse();
        result.AppliedMigrations.Should().Equal(
            "20260730231419_SlicerInitialV2",
            "20260807023701_UsePortableRevisionConcurrency",
            "20260809000302_AddSliceJobNormalizedEngineStatusIndex",
            "20260814001455_AddUniqueIndexOnSlicerServiceInstanceId",
            "20260821071431_AddSliceJobLayoutDegradationReason",
            "20260821151953_AddSliceJobFailureReason",
            "20260822141641_AddWorkerDisableSource",
            "20260824024658_AddSliceJobCalibrationFields",
            "20260826021050_AddCustomProfileFamilyRenderingState",
            "20260826063137_EnforceNormalizedMachineModelProfileNames",
            "20260828022254_AddMachineModelProfileRevision",
            "20260829194758_AddFilamentProfilePromotedFromCalibrationDraftProfileId",
            "20260830221213_AddProcessProfileMaterialAndTemperatureFields",
            "20260928195945_ScopeFilamentPromotionIndexPerOwner",
            "20260928205623_ScopeFilamentNameIndexPerOwner",
            "20260928230444_ScopeMachineProcessNameIndexesPerOwner",
            "20261104024657_AddSliceJobExtruderFilamentSnapshots");
        (await context.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// Proves the <c>AddWorkerDisableSource</c> backfill actually classifies pre-existing rows.
    /// </summary>
    /// <remarks>
    /// The other slicer migration tests either migrate an empty database or seed through the
    /// current model, so neither ever produces a Worker row written before the column existed —
    /// the only rows the backfill acts on. Without this the classification SQL could be deleted
    /// or misclassify every legacy row and the whole suite would still pass.
    ///
    /// The stakes are asymmetric: a row left <c>None</c> is an administrator ban the next
    /// registration silently lifts, and a row wrongly promoted to <c>Administrator</c> is a
    /// worker the stale sweep then refuses to collect forever.
    /// </remarks>
    [Fact]
    public async Task SlicerMigration_AddWorkerDisableSource_AttributesLegacyDisablesFromReasonText()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using SlicerDbContext context = CreateSlicerContext(connection);

        // Stop one migration short of the column so the inserts below are genuinely legacy rows.
        await context.GetService<IMigrator>().MigrateAsync("20260821151953_AddSliceJobFailureReason");

        await InsertLegacyWorkerAsync(connection, "admin-ban", isDisabled: true, reason: "Banned by an operator");
        await InsertLegacyWorkerAsync(connection, "admin-ban-oddly-worded", isDisabled: true, reason: "circuit breaker tripped too often, benching it");
        await InsertLegacyWorkerAsync(connection, "deregistered", isDisabled: true, reason: "Slicer service deregistered");
        await InsertLegacyWorkerAsync(connection, "circuit-breaker", isDisabled: true, reason: "Circuit breaker: 5 failures in 60s");
        await InsertLegacyWorkerAsync(connection, "blank-reason", isDisabled: true, reason: "   ");
        await InsertLegacyWorkerAsync(connection, "null-reason", isDisabled: true, reason: null);
        await InsertLegacyWorkerAsync(connection, "enabled", isDisabled: false, reason: null);
        await InsertLegacyWorkerAsync(connection, "enabled-with-stale-reason", isDisabled: false, reason: "Banned by an operator");

        await context.GetService<IMigrator>().MigrateAsync();

        Dictionary<string, int> sources = await ReadDisableSourcesAsync(connection);

        _ = sources["admin-ban"].Should().Be((int)WorkerDisableSource.Administrator,
            "an administrator's ban is the one thing the backfill must never lose");
        _ = sources["deregistered"].Should().Be((int)WorkerDisableSource.Deregistration);
        _ = sources["circuit-breaker"].Should().Be((int)WorkerDisableSource.CircuitBreaker);

        // 'Circuit breaker:' with the colon is the literal the breaker writes. This row only
        // resembles it, so it must stay an administrator ban rather than be swept as automatic.
        _ = sources["admin-ban-oddly-worded"].Should().Be((int)WorkerDisableSource.Administrator,
            "only the exact automatic prefix may be treated as automatic");

        // No reason text is no evidence of an administrator, and DisableWorkerAsync rejects a
        // blank reason, so these cannot be bans. Leaving them clearable is the safe direction.
        _ = sources["blank-reason"].Should().Be((int)WorkerDisableSource.None);
        _ = sources["null-reason"].Should().Be((int)WorkerDisableSource.None);

        // Enabled rows must be untouched even when they still carry a stale reason, or the
        // stale sweep would refuse to collect a worker that is not banned at all.
        _ = sources["enabled"].Should().Be((int)WorkerDisableSource.None);
        _ = sources["enabled-with-stale-reason"].Should().Be((int)WorkerDisableSource.None,
            "the backfill is guarded on IsDisabled, not on the reason text alone");
    }

    /// <summary>
    /// Pins the shape of the backfill in every dialect.
    /// </summary>
    /// <remarks>
    /// PostgreSQL and SQL Server need this because their SQL is hand-written per provider, cannot
    /// run against SQLite, and the live-provider jobs only migrate an empty database.
    ///
    /// SQLite needs it too, despite the behavioural test above, because that test cannot see a
    /// missing exclusion: dropping <c>NOT LIKE 'Circuit breaker:%'</c> from the administrator pass
    /// leaves it over-broad, but the later circuit-breaker pass overwrites the row and hides it.
    /// The exclusions are what make the three passes order-independent, so they are asserted
    /// directly rather than inferred from the end state.
    /// </remarks>
    [Theory]
    [InlineData("postgres", "Farm.Slicer.Migrations.PostgreSQL", "20260821151926_AddSliceJobFailureReason", "20260822141629_AddWorkerDisableSource")]
    [InlineData("sqlserver", "Farm.Slicer.Migrations.SqlServer", "20260821151939_AddSliceJobFailureReason", "20260822141635_AddWorkerDisableSource")]
    [InlineData("sqlite", "Farm.Slicer.Migrations.Sqlite", "20260821151953_AddSliceJobFailureReason", "20260822141641_AddWorkerDisableSource")]
    public void SlicerMigration_AddWorkerDisableSource_ClassifiesEveryCategoryOnEveryProvider(
        string provider,
        string slicerAssembly,
        string fromMigration,
        string toMigration)
    {
        DbContextOptionsBuilder<SlicerDbContext> options = new();
        if (provider == "postgres")
        {
            _ = options.UseNpgsql(
                "Host=localhost;Database=printfarmer;Username=test;******",
                npgsql => npgsql.MigrationsAssembly(slicerAssembly));
        }
        else if (provider == "sqlserver")
        {
            _ = options.UseSqlServer(
                "Server=localhost;Database=printfarmer;User Id=test;******;TrustServerCertificate=true",
                sqlServer => sqlServer.MigrationsAssembly(slicerAssembly));
        }
        else
        {
            _ = options.UseSqlite(
                "Data Source=:memory:",
                sqlite => sqlite.MigrationsAssembly(slicerAssembly));
        }

        using SlicerDbContext slicer = new(options.Options);
        string script = slicer.GetService<IMigrator>().GenerateScript(fromMigration, toMigration);

        // Normalise away the per-provider identifier quoting so one assertion covers all three.
        string normalized = script
            .Replace("\"", string.Empty, StringComparison.Ordinal)
            .Replace("[", string.Empty, StringComparison.Ordinal)
            .Replace("]", string.Empty, StringComparison.Ordinal);

        _ = normalized.Should().Contain("DisableSource = 1", "administrator bans must be backfilled");
        _ = normalized.Should().Contain("DisableSource = 2", "deregistration disables must be backfilled");
        _ = normalized.Should().Contain("DisableSource = 3", "circuit-breaker disables must be backfilled");

        // The administrator pass is the dangerous one: it must exclude both automatic patterns,
        // or a circuit-broken worker is promoted to a ban the stale sweep will never collect.
        _ = normalized.Should().Contain("DisabledReason <> 'Slicer service deregistered'");
        _ = normalized.Should().Contain("DisabledReason NOT LIKE 'Circuit breaker:%'");
    }

    private static async Task InsertLegacyWorkerAsync(
        SqliteConnection connection,
        string name,
        bool isDisabled,
        string? reason)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO "Workers"
                ("Id", "ActiveJobs", "ArtifactBytesProduced", "ArtifactsProduced", "CapabilitiesJson",
                 "CompletedJobs", "CreatedAt", "DisabledReason", "EndpointUrl", "FailedJobs",
                 "IsDisabled", "Name", "RegisteredAt", "ServiceId", "Status", "TotalSlots", "UpdatedAt")
            VALUES
                ($id, 0, 0, 0, '[]', 0, $now, $reason, 'http://worker.invalid', 0,
                 $isDisabled, $name, $now, $serviceId, 'Online', 1, $now);
            """;
        _ = command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
        _ = command.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        _ = command.Parameters.AddWithValue("$reason", reason is null ? DBNull.Value : reason);
        _ = command.Parameters.AddWithValue("$isDisabled", isDisabled ? 1 : 0);
        _ = command.Parameters.AddWithValue("$name", name);
        _ = command.Parameters.AddWithValue("$serviceId", Guid.NewGuid().ToString());
        _ = await command.ExecuteNonQueryAsync();
    }

    private static async Task<Dictionary<string, int>> ReadDisableSourcesAsync(SqliteConnection connection)
    {
        Dictionary<string, int> sources = [];
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """SELECT "Name", "DisableSource" FROM "Workers";""";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            sources[reader.GetString(0)] = reader.GetInt32(1);
        }

        return sources;
    }

    [Fact]
    public async Task SlicerMigration_BaselinePreservesPopulatedLegacyData()
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using SlicerDbContext context = CreateSlicerContext(connection);
        _ = await context.Database.EnsureCreatedAsync();
        Guid jobId = Guid.NewGuid();
        _ = context.SliceJobs.Add(new SliceJob
        {
            Id = jobId,
            UserId = Guid.NewGuid(),
            ModelFileUrl = "file:///legacy/model.stl",
            ModelFileName = "model.stl",
            SlicerEngine = (int)SlicerType.OrcaSlicer,
            Status = SliceJobStatus.Queued,
            QueuedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        _ = await context.SaveChangesAsync();

        DatabaseMigrationResult result = await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Slicer,
            NullLogger.Instance);

        _ = result.LegacySchemaBaselined.Should().BeTrue();
        _ = (await context.SliceJobs.AsNoTracking()
                .AnyAsync(job => job.Id == jobId))
            .Should().BeTrue();
    }

    [Theory]
    [InlineData("postgres", "Farm.Migrations.PostgreSQL", "Farm.Slicer.Migrations.PostgreSQL")]
    [InlineData("sqlserver", "Farm.Migrations.SqlServer", "Farm.Slicer.Migrations.SqlServer")]
    public void ServerProviderMigrationSets_ArePresentAndIndependent(
        string provider,
        string coreAssembly,
        string slicerAssembly)
    {
        DbContextOptionsBuilder<AppDbContext> coreOptions = new();
        DbContextOptionsBuilder<SlicerDbContext> slicerOptions = new();

        if (provider == "postgres")
        {
            _ = coreOptions.UseNpgsql(
                "Host=localhost;Database=printfarmer;Username=test;Password=test",
                options => options.MigrationsAssembly(coreAssembly));
            _ = slicerOptions.UseNpgsql(
                "Host=localhost;Database=printfarmer;Username=test;Password=test",
                options => options.MigrationsAssembly(slicerAssembly));
        }
        else
        {
            _ = coreOptions.UseSqlServer(
                "Server=localhost;Database=printfarmer;User Id=test;Password=test;TrustServerCertificate=true",
                options => options.MigrationsAssembly(coreAssembly));
            _ = slicerOptions.UseSqlServer(
                "Server=localhost;Database=printfarmer;User Id=test;Password=test;TrustServerCertificate=true",
                options => options.MigrationsAssembly(slicerAssembly));
        }

        using AppDbContext core = new(coreOptions.Options);
        using SlicerDbContext slicer = new(slicerOptions.Options);
        core.Database.HasPendingModelChanges().Should().BeFalse();
        string[] coreMigrations = [.. core.Database.GetMigrations()];
        string[] slicerMigrations = [.. slicer.Database.GetMigrations()];

        _ = core.GetService<IMigrationsAssembly>().Assembly.GetName().Name
            .Should().Be(coreAssembly);
        _ = slicer.GetService<IMigrationsAssembly>().Assembly.GetName().Name
            .Should().Be(slicerAssembly);
        _ = coreMigrations.Should().NotBeEmpty();
        _ = slicerMigrations.Should().NotBeEmpty();
        _ = coreMigrations.Should().NotIntersectWith(slicerMigrations);

        string[] expectedCoreMigrations = provider == "postgres"
            ?
            [
                "20260730231346_InitialV2",
                "20260806230920_CanonicalizePrintJobPriority",
                "20260807023649_UsePortableRevisionConcurrency",
                "20260808052051_AddNfcDeviceApproval",
                "20260808162502_AddPowerReadingCompositeIndex",
                "20260811230934_AddRoleUpdatedAtConcurrencyToken",
                "20260812020851_HardenBedClearReplayStorage",
                "20260816094354_RenameHasHeatedChamberToCalibrationHasHeatedChamber",
                "20260820051034_AddQueueRetentionIndexes",
                "20260821151937_AddNozzleHardnessOverride",
                "20260821205704_AddNozzleMaterialCatalog",
                "20260823205528_AddPrinterModelAccelerationFields",
                "20260824020759_RenameCalibrationHasHeatedChamberToHasHeatedChamber",
                "20260825084151_MakeCalibrationAttemptSnapshotIdOptional",
                "20260825110032_RemoveDeprecatedCalibrationPrinterColumns",
                "20260825141045_DropGeneratedProfileRevisionTables",
                "20260825150521_DeletePrinterConfigurationSnapshot",
                "20260825185802_DropDeadCalibrationOrchestrationColumns",
                "20260826051825_AddPrinterModelAliasNormalizedLookup",
                "20260827005201_EnforceNormalizedPrinterModelAliasUniqueness",
                "20260827161010_AddPrinterRotationCursors",
                "20260828155834_AddPrinterCorneringFields",
                "20260829174442_AddCalibrationMethodProgressAndDraftProfile",
                "20260829182140_AddCalibrationDraftProfilePromotionClaim",
                "20260901184652_AddActualPrintTimeTicksShadowColumn",
                "20260903201256_PersistGcodePromotionVirtualDirectory",
                "20260903210453_AllowSharedGcodeFilePromotionCheckpoints",
                "20260912181931_AddDurablePrinterControlOperations",
                "20260912193408_FenceMotionEmergencyStops",
                "20260912202024_TrackEmergencyStopSenders",
                "20260913232205_AddUserPrinterControlMode",
                "20260915042301_RetireTrackedPrinterMotion",
                "20260925010702_AddDispatchOperatorRecovery",
                "20261012013614_AddPrinterShowExternalSpool",
                "20261013004517_CameraPrinterJoinAndLocation",
                "20261013023320_AddDismissedPrinterCameras",
                "20261025192207_AddPrinterFileCatalog",
                "20261026153721_RetireGcodeHarvest",
                "20261027134806_PersistPrinterFileDetails",
                "20261027212852_AddPrinterFileEnrichment",
                "20261104185029_AddBedClearEvaluations",
                "20261104222340_AddPrinterPrintGuardEnabled",
                "20261105000821_AddFailureDetectionIncidentProvider",
                "20261106201434_AddObicoPrintRouting",
                "20261110024722_AddScanCodeAliases",
                "20261110155721_AddPrinterExpectedOffline",
                "20261111013829_ConsolidatePrinterServiceStatus",
                "20261203193609_AddPrinterBedClearConfirmation",
                "20261204220953_MoveLoadedSpoolToToolheads",
                "20261209211746_AddUserPageTourViews",
                "20261210055837_PersistCatalogUpdateKeptValues",
                "20261216214125_AddPrintJobRequestIdIndex",
                "20261217224222_AddToolheadCurrentSpoolSource",
                "20261218003910_PreserveAbortedPrintIdentity",
                "20261218003940_RetainAppliedAbortForBedClearance",
                "20261218004010_ScopeAbortedHistoryToEndpoint",
                "20261218185507_AddIdleAbsenceReconciliationWindow",
                "20261219201125_AddPrusaConnectLocalServers",
                "20261220155452_AddPrusaConnectLocalSyncLease",
                "20261220232238_AddPrusaConnectLocalDeviceResolution",
                "20261221045600_WidenWebhookSecretForEncryption",
                "20261224165327_RestoreImportedPrinterAvailability",
            ]
            :
            [
                "20260730231359_InitialV2",
                "20260806230929_CanonicalizePrintJobPriority",
                "20260807023652_UsePortableRevisionConcurrency",
                "20260808052059_AddNfcDeviceApproval",
                "20260808162518_AddPowerReadingCompositeIndex",
                "20260811230948_AddRoleUpdatedAtConcurrencyToken",
                "20260812011119_UseBinaryBedClearIdempotencyKeys",
                "20260812020851_HardenBedClearReplayStorage",
                "20260816094405_RenameHasHeatedChamberToCalibrationHasHeatedChamber",
                "20260820051046_AddQueueRetentionIndexes",
                "20260821151949_AddNozzleHardnessOverride",
                "20260821205829_AddNozzleMaterialCatalog",
                "20260823205544_AddPrinterModelAccelerationFields",
                "20260824020821_RenameCalibrationHasHeatedChamberToHasHeatedChamber",
                "20260825084201_MakeCalibrationAttemptSnapshotIdOptional",
                "20260825110042_RemoveDeprecatedCalibrationPrinterColumns",
                "20260825141057_DropGeneratedProfileRevisionTables",
                "20260825150540_DeletePrinterConfigurationSnapshot",
                "20260825185812_DropDeadCalibrationOrchestrationColumns",
                "20260826051836_AddPrinterModelAliasNormalizedLookup",
                "20260827005219_EnforceNormalizedPrinterModelAliasUniqueness",
                "20260827161031_AddPrinterRotationCursors",
                "20260828155858_AddPrinterCorneringFields",
                "20260829174453_AddCalibrationMethodProgressAndDraftProfile",
                "20260829182150_AddCalibrationDraftProfilePromotionClaim",
                "20260901184704_AddActualPrintTimeTicksShadowColumn",
                "20260903201308_PersistGcodePromotionVirtualDirectory",
                "20260903210505_AllowSharedGcodeFilePromotionCheckpoints",
                "20260912181944_AddDurablePrinterControlOperations",
                "20260912193422_FenceMotionEmergencyStops",
                "20260912202039_TrackEmergencyStopSenders",
                "20260913232205_AddUserPrinterControlMode",
                "20260915042335_RetireTrackedPrinterMotion",
                "20260925010706_AddDispatchOperatorRecovery",
                "20261012013617_AddPrinterShowExternalSpool",
                "20261013004520_CameraPrinterJoinAndLocation",
                "20261013023323_AddDismissedPrinterCameras",
                "20261025192231_AddPrinterFileCatalog",
                "20261026153726_RetireGcodeHarvest",
                "20261027134809_PersistPrinterFileDetails",
                "20261027212909_AddPrinterFileEnrichment",
                "20261104185033_AddBedClearEvaluations",
                "20261104222359_AddPrinterPrintGuardEnabled",
                "20261105000821_AddFailureDetectionIncidentProvider",
                "20261106201456_AddObicoPrintRouting",
                "20261110024727_AddScanCodeAliases",
                "20261110155749_AddPrinterExpectedOffline",
                "20261111013847_ConsolidatePrinterServiceStatus",
                "20261203193613_AddPrinterBedClearConfirmation",
                "20261204220956_MoveLoadedSpoolToToolheads",
                "20261209211751_AddUserPageTourViews",
                "20261210055855_PersistCatalogUpdateKeptValues",
                "20261216214143_AddPrintJobRequestIdIndex",
                "20261217224301_AddToolheadCurrentSpoolSource",
                "20261218003920_PreserveAbortedPrintIdentity",
                "20261218003950_RetainAppliedAbortForBedClearance",
                "20261218004020_ScopeAbortedHistoryToEndpoint",
                "20261218185602_AddIdleAbsenceReconciliationWindow",
                "20261219201132_AddPrusaConnectLocalServers",
                "20261220155500_AddPrusaConnectLocalSyncLease",
                "20261220232247_AddPrusaConnectLocalDeviceResolution",
                "20261221045629_WidenWebhookSecretForEncryption",
                "20261224165400_RestoreImportedPrinterAvailability",
            ];
        _ = coreMigrations.Should().Equal(expectedCoreMigrations,
            $"the {provider} core migration set must apply in the exact recorded order, including provider-specific schema guarantees");

        string[] expectedSlicerMigrations = provider == "postgres"
            ?
            [
                "20260730231413_SlicerInitialV2",
                "20260807023657_UsePortableRevisionConcurrency",
                "20260809000323_AddSliceJobNormalizedEngine",
                "20260809000341_AddSliceJobNormalizedEngineStatusIndex",
                "20260814001416_AddUniqueIndexOnSlicerServiceInstanceId",
                "20260821065610_AddSliceJobLayoutDegradationReason",
                "20260821151926_AddSliceJobFailureReason",
                "20260822141629_AddWorkerDisableSource",
                "20260824023212_AddSliceJobCalibrationFields",
                "20260826021028_AddCustomProfileFamilyRenderingState",
                "20260826063137_EnforceNormalizedMachineModelProfileNames",
                "20260828022249_AddMachineModelProfileRevision",
                "20260829194246_AddFilamentProfilePromotedFromCalibrationDraftProfileId",
                "20260830221122_AddProcessProfileMaterialAndTemperatureFields",
                "20260928195942_ScopeFilamentPromotionIndexPerOwner",
                "20260928205621_ScopeFilamentNameIndexPerOwner",
                "20260928230440_ScopeMachineProcessNameIndexesPerOwner",
                "20261104024635_AddSliceJobExtruderFilamentSnapshots",
            ]
            :
            [
                "20260730231416_SlicerInitialV2",
                "20260807023659_UsePortableRevisionConcurrency",
                "20260809000253_AddSliceJobNormalizedEngineStatusIndex",
                "20260814001437_AddUniqueIndexOnSlicerServiceInstanceId",
                "20260821065621_AddSliceJobLayoutDegradationReason",
                "20260821151939_AddSliceJobFailureReason",
                "20260822141635_AddWorkerDisableSource",
                "20260824023226_AddSliceJobCalibrationFields",
                "20260826021040_AddCustomProfileFamilyRenderingState",
                "20260826063137_EnforceNormalizedMachineModelProfileNames",
                "20260828022252_AddMachineModelProfileRevision",
                "20260829194255_AddFilamentProfilePromotedFromCalibrationDraftProfileId",
                "20260830221156_AddProcessProfileMaterialAndTemperatureFields",
                "20260928195943_ScopeFilamentPromotionIndexPerOwner",
                "20260928205622_ScopeFilamentNameIndexPerOwner",
                "20260928230442_ScopeMachineProcessNameIndexesPerOwner",
                "20261104024653_AddSliceJobExtruderFilamentSnapshots",
            ];
        _ = slicerMigrations.Should().Equal(expectedSlicerMigrations,
            $"the {provider} slicer migration set must apply in the exact recorded order");
    }

    private static async Task<SqliteConnection> OpenConnectionAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        return connection;
    }

    private static AppDbContext CreateCoreContext(SqliteConnection connection)
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(
                connection,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite"))
            .Options;
        return new AppDbContext(options);
    }

    private static PrePrintGuardAppDbContext CreatePrePrintGuardContext(AppDbContext context)
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(
                context.Database.GetDbConnection(),
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite"))
            .Options;
        return new PrePrintGuardAppDbContext(options);
    }

    private static AppDbContext CreateCoreContextWithoutMigrations(SqliteConnection connection)
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        return new AppDbContext(options);
    }

    private static ArbitraryBaselineDbContext CreateArbitraryBaselineContext(
        SqliteConnection connection)
    {
        string migrationAssembly = typeof(DatabaseMigrationTests).Assembly.GetName().Name!;
        DbContextOptions<ArbitraryBaselineDbContext> options =
            new DbContextOptionsBuilder<ArbitraryBaselineDbContext>()
                .UseSqlite(
                    connection,
                    sqlite => sqlite.MigrationsAssembly(migrationAssembly))
                .Options;
        return new ArbitraryBaselineDbContext(options);
    }

    private static SlicerDbContext CreateSlicerContext(SqliteConnection connection)
    {
        DbContextOptions<SlicerDbContext> options = new DbContextOptionsBuilder<SlicerDbContext>()
            .UseSqlite(
                connection,
                sqlite => sqlite.MigrationsAssembly("Farm.Slicer.Migrations.Sqlite"))
            .Options;
        return new SlicerDbContext(options);
    }

    private static WebApplication CreateTestApplication(
        SqliteConnection connection,
        Mock<IDatabaseInitializer> initializer,
        StartupStatus startupStatus)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        _ = builder.Services.AddLogging();
        _ = builder.Services.AddDbContext<AppDbContext>(
            options => options.UseSqlite(
                connection,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")));
        _ = builder.Services.AddScoped(_ => initializer.Object);
        _ = builder.Services.AddSingleton<IStartupStatus>(startupStatus);
        return builder.Build();
    }

    private static async Task EnsureLegacySchemaAsync(WebApplication app)
    {
        await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
        AppDbContext context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        _ = await context.Database.EnsureCreatedAsync();
    }

    private static async Task ExecuteSqlAsync(SqliteConnection connection, string sql)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        _ = await command.ExecuteNonQueryAsync();
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string tableName)
    {
        await EnsureConnectionOpenAsync(connection);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @tableName)";
        _ = command.Parameters.AddWithValue("@tableName", tableName);
        object? result = await command.ExecuteScalarAsync();
        return Convert.ToBoolean(result);
    }

    private static async Task<bool> ColumnExistsAsync(
        SqliteConnection connection,
        string tableName,
        string columnName)
    {
        await EnsureConnectionOpenAsync(connection);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = tableName switch
        {
            "DeviceTokens" =>
                "SELECT 1 FROM pragma_table_info('DeviceTokens') WHERE name = @columnName",
            _ => throw new ArgumentOutOfRangeException(nameof(tableName), tableName, null),
        };
        _ = command.Parameters.AddWithValue("@columnName", columnName);
        return await command.ExecuteScalarAsync() is not null;
    }

    private static async Task<IReadOnlyList<string>> ReadAppliedMigrationIdsAsync(
        SqliteConnection connection)
    {
        await EnsureConnectionOpenAsync(connection);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId";""";
        var migrationIds = new List<string>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            migrationIds.Add(reader.GetString(0));
        }

        return migrationIds;
    }

    private static async Task EnsureConnectionOpenAsync(SqliteConnection connection)
    {
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }
    }

    private static async Task AssertCorruptedLegacySchemaRejectedAsync(
        string corruptionSql,
        string expectedDetail)
    {
        await using SqliteConnection connection = await OpenConnectionAsync();
        await using AppDbContext context = CreateCoreContext(connection);
        _ = await context.Database.EnsureCreatedAsync();
        await using (SqliteCommand corruptCommand = connection.CreateCommand())
        {
            corruptCommand.CommandText = corruptionSql;
            _ = await corruptCommand.ExecuteNonQueryAsync();
        }

        Func<Task> migrate = async () => await ProviderAwareMigrationRunner.MigrateAsync(
            context,
            DatabaseMigrationTarget.Core,
            NullLogger.Instance);

        DatabaseMigrationContractException exception =
            (await migrate.Should().ThrowAsync<DatabaseMigrationContractException>()).Which;
        exception.Code.Should().Be("schema_validation_failed");
        exception.Message.Should().Contain(expectedDetail);
        (await TableExistsAsync(connection, "__EFMigrationsHistory")).Should().BeFalse();
    }

    private static string BuildRetryPoliciesReplacementSql(
        string maxRetriesDefinition,
        string idDefinition = """TEXT NOT NULL CONSTRAINT "PK_RetryPolicies" PRIMARY KEY""")
    {
        return $"""
            PRAGMA foreign_keys = OFF;
            CREATE TABLE "RetryPolicies_replacement" (
                "Id" {idDefinition},
                "IsEnabled" INTEGER NOT NULL DEFAULT 1,
                "MaxRetries" {maxRetriesDefinition},
                "InitialDelaySeconds" INTEGER NOT NULL DEFAULT 60,
                "ExponentialBase" REAL NOT NULL DEFAULT 2.0,
                "MaxDelaySeconds" INTEGER NOT NULL DEFAULT 3600,
                "RetryOnErrorCategories" TEXT NOT NULL DEFAULT 'Recoverable',
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL
            );
            DROP TABLE "RetryPolicies";
            ALTER TABLE "RetryPolicies_replacement" RENAME TO "RetryPolicies";
            PRAGMA foreign_keys = ON;
            """;
    }

    private static string BuildUserRolesReplacementSql(string roleForeignKeyActions)
    {
        return $"""
            PRAGMA foreign_keys = OFF;
            CREATE TABLE "UserRoles_replacement" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_UserRoles" PRIMARY KEY,
                "UserId" TEXT NOT NULL,
                "RoleId" TEXT NOT NULL,
                "AssignedAt" TEXT NOT NULL,
                "ExpiresAt" TEXT NULL,
                "IsActive" INTEGER NOT NULL,
                CONSTRAINT "FK_UserRoles_Roles_RoleId"
                    FOREIGN KEY ("RoleId") REFERENCES "Roles" ("Id") {roleForeignKeyActions},
                CONSTRAINT "FK_UserRoles_Users_UserId"
                    FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
            );
            DROP TABLE "UserRoles";
            ALTER TABLE "UserRoles_replacement" RENAME TO "UserRoles";
            CREATE INDEX "IX_UserRoles_ExpiresAt" ON "UserRoles" ("ExpiresAt");
            CREATE INDEX "IX_UserRoles_IsActive" ON "UserRoles" ("IsActive");
            CREATE INDEX "IX_UserRoles_RoleId" ON "UserRoles" ("RoleId");
            CREATE UNIQUE INDEX "IX_UserRoles_UserId_RoleId" ON "UserRoles" ("UserId", "RoleId");
            PRAGMA foreign_keys = ON;
            """;
    }

    private sealed class PrePrintGuardAppDbContext(DbContextOptions<AppDbContext> options) : AppDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Printer>().Ignore(printer => printer.PrintGuardEnabled);
        }
    }
}

internal sealed class ArbitraryBaselineDbContext(
    DbContextOptions<ArbitraryBaselineDbContext> options) : DbContext(options)
{
    public DbSet<ArbitraryBaselineEntity> BaselineEntities => Set<ArbitraryBaselineEntity>();
}

internal sealed class ArbitraryBaselineEntity
{
    public int Id { get; set; }
}

internal sealed class TemporarySqliteDatabase : IAsyncDisposable
{
    private TemporarySqliteDatabase(string path, SqliteConnection connection)
    {
        Path = path;
        Connection = connection;
    }

    internal SqliteConnection Connection { get; }

    private string Path { get; }

    internal static async Task<TemporarySqliteDatabase> CreateAsync()
    {
        string path = System.IO.Path.Join(
            System.IO.Path.GetTempPath(),
            $"printfarmer-database-migration-{Guid.NewGuid():N}.db");
        var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        return new TemporarySqliteDatabase(path, connection);
    }

    public async ValueTask DisposeAsync()
    {
        await Connection.DisposeAsync();
        File.Delete(Path);
    }
}

internal sealed record RecordedLogEntry(
    LogLevel Level,
    Exception? Exception,
    string Message);

internal sealed class RecordingLoggerProvider : ILoggerProvider
{
    internal List<RecordedLogEntry> Entries { get; } = [];

    public ILogger CreateLogger(string categoryName)
    {
        return new RecordingLogger(Entries);
    }

    public void Dispose()
    {
    }

    private sealed class RecordingLogger(List<RecordedLogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            entries.Add(new RecordedLogEntry(logLevel, exception, formatter(state, exception)));
        }
    }
}

[DbContext(typeof(ArbitraryBaselineDbContext))]
[Migration(MigrationId)]
internal sealed class ArbitraryNamedBaselineMigration : Migration
{
    public const string MigrationId = "20200101000000_ZzzArbitraryBaseline";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        _ = migrationBuilder.CreateTable(
            name: "BaselineEntities",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
            },
            constraints: table =>
            {
                _ = table.PrimaryKey("PK_BaselineEntities", entity => entity.Id);
            });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        _ = migrationBuilder.DropTable(name: "BaselineEntities");
    }
}
