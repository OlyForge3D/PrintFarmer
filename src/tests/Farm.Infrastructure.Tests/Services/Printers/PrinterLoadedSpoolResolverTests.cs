using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Spoolman;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Farm.Infrastructure.Tests.Services.Printers;

/// <summary>
/// The printer summary spool (<c>PrinterDto.spoolInfo</c>), which start-print validation reads,
/// must agree with the toolhead-level assignment shown in the Materials panel. Previously it was
/// built from <see cref="Printer.CurrentSpoolId"/> only, so a spool loaded on the primary toolhead
/// produced a false "No Spool Loaded" warning.
/// </summary>
public sealed class PrinterLoadedSpoolResolverTests
{
    [Fact]
    public void ResolveToolheadSpoolId_PrefersToolheadSpool()
    {
        Toolhead toolhead = Physical(0, isPrimary: true, spoolId: 110);

        PrinterLoadedSpoolResolver.ResolveToolheadSpoolId(toolhead, printerSpoolId: 7).Should().Be(110);
    }

    [Fact]
    public void ResolveToolheadSpoolId_PrimaryWithoutSpool_FallsBackToPrinterSpool()
    {
        Toolhead toolhead = Physical(0, isPrimary: true, spoolId: null);

        PrinterLoadedSpoolResolver.ResolveToolheadSpoolId(toolhead, printerSpoolId: 7).Should().Be(7);
    }

    [Fact]
    public void ResolveToolheadSpoolId_NonPrimaryWithoutSpool_DoesNotInheritPrinterSpool()
    {
        Toolhead toolhead = Physical(1, isPrimary: false, spoolId: null);

        PrinterLoadedSpoolResolver.ResolveToolheadSpoolId(toolhead, printerSpoolId: 7).Should().BeNull();
    }

    [Fact]
    public void ResolvePrinterSpoolId_NullToolheads_UsesPrinterSpool()
    {
        PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(printerSpoolId: 7, toolheads: null).Should().Be(7);
    }

    [Fact]
    public void ResolvePrinterSpoolId_NoToolheads_UsesPrinterSpool()
    {
        PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(printerSpoolId: 7, toolheads: []).Should().Be(7);
    }

    [Fact]
    public void ResolvePrinterSpoolId_SingleToolheadSpoolWithoutPrinterSpool_UsesToolheadSpool()
    {
        // The production col1 shape: printer-level spool null, spool 110 on the primary toolhead.
        int? resolved = PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(
            printerSpoolId: null,
            [Physical(0, isPrimary: true, spoolId: 110)]);

        resolved.Should().Be(110);
    }

    [Fact]
    public void ResolvePrinterSpoolId_SingleToolheadWithoutSpool_UsesPrinterSpool()
    {
        int? resolved = PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(
            printerSpoolId: 7,
            [Physical(0, isPrimary: true, spoolId: null)]);

        resolved.Should().Be(7);
    }

    [Fact]
    public void ResolvePrinterSpoolId_SingleToolheadSpool_WinsOverPrinterSpool()
    {
        int? resolved = PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(
            printerSpoolId: 7,
            [Physical(0, isPrimary: true, spoolId: 110)]);

        resolved.Should().Be(110);
    }

    [Fact]
    public void ResolvePrinterSpoolId_NoSpoolAnywhere_ReturnsNull()
    {
        int? resolved = PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(
            printerSpoolId: null,
            [Physical(0, isPrimary: true, spoolId: null)]);

        resolved.Should().BeNull();
    }

    [Fact]
    public void ResolvePrinterSpoolId_MultipleSources_PrefersPrinterSpool()
    {
        int? resolved = PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(
            printerSpoolId: 7,
            [Physical(0, isPrimary: true, spoolId: 110), Physical(1, isPrimary: false, spoolId: 220)]);

        resolved.Should().Be(7);
    }

    [Fact]
    public void ResolvePrinterSpoolId_MultipleSourcesWithoutPrinterSpool_UsesPrimarySourceSpool()
    {
        int? resolved = PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(
            printerSpoolId: null,
            [Physical(1, isPrimary: false, spoolId: 220), Physical(0, isPrimary: true, spoolId: 110)]);

        resolved.Should().Be(110);
    }

    [Fact]
    public void ResolvePrinterSpoolId_MultipleSourcesNoPrimarySpool_DoesNotPickSecondaryTool()
    {
        // Choosing a secondary tool's spool as the printer summary would be a guess; leave it unset.
        int? resolved = PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(
            printerSpoolId: null,
            [Physical(0, isPrimary: true, spoolId: null), Physical(1, isPrimary: false, spoolId: 220)]);

        resolved.Should().BeNull();
    }

    [Fact]
    public void ResolvePrinterSpoolId_MmuPrinter_IgnoresSharedHotendAndUsesSingleGate()
    {
        // With MMU gates, the physical hotend is not a filament source; gate 1 is.
        int? resolved = PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(
            printerSpoolId: null,
            [
                Physical(0, isPrimary: true, spoolId: 999),
                new Toolhead { Index = 1, ToolheadType = ToolheadType.MmuGate, CurrentSpoolId = 55 },
            ]);

        resolved.Should().Be(55);
    }

    [Fact]
    public void ResolvePrinterSpoolId_PrinterOverload_ReadsPrinterToolheads()
    {
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            CurrentSpoolId = null,
            Toolheads = [Physical(0, isPrimary: true, spoolId: 110)],
        };

        PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(printer).Should().Be(110);
    }

    [Fact]
    public async Task ManagedSpoolProvider_ToolheadOnlySpool_ReportsActiveSpool()
    {
        // Regression for the start-print "No Spool Loaded" false positive: the non-Moonraker
        // status clients build PrinterDto.spoolInfo through this helper.
        var cache = new Mock<ISpoolmanStatusCache>();
        _ = cache
            .Setup(c => c.GetSpoolAsync(110, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(110, "Black ASA", "ASA", 640, "000000", true, FilamentName: "Black ASA"));
        ManagedSpoolProviderHelper helper = new(cache.Object, NullLogger<ManagedSpoolProviderHelper>.Instance);
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Backend = (int)PrinterBackend.PrusaLink,
            CurrentSpoolId = null,
            Toolheads = [Physical(0, isPrimary: true, spoolId: 110)],
        };

        PrinterSpoolInfoDto? info = await helper.GetManagedSpoolInfoAsync(printer, CancellationToken.None);

        info.Should().NotBeNull();
        info!.HasActiveSpool.Should().BeTrue();
        info.ActiveSpoolId.Should().Be(110);
        info.Material.Should().Be("ASA");
        info.ColorHex.Should().Be("#000000");
    }

    [Fact]
    public async Task ManagedSpoolProvider_ToolheadOnlySpool_SpoolmanUnavailable_StillReportsActiveSpool()
    {
        var cache = new Mock<ISpoolmanStatusCache>();
        _ = cache
            .Setup(c => c.GetSpoolAsync(110, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Spoolman unreachable"));
        ManagedSpoolProviderHelper helper = new(cache.Object, NullLogger<ManagedSpoolProviderHelper>.Instance);
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            CurrentSpoolId = null,
            Toolheads = [Physical(0, isPrimary: true, spoolId: 110)],
        };

        PrinterSpoolInfoDto? info = await helper.GetManagedSpoolInfoAsync(printer, CancellationToken.None);

        info.Should().BeEquivalentTo(new PrinterSpoolInfoDto(HasActiveSpool: true, ActiveSpoolId: 110));
    }

    [Fact]
    public async Task ManagedSpoolProvider_NoSpoolAnywhere_ReturnsNullWithoutSpoolmanCall()
    {
        var cache = new Mock<ISpoolmanStatusCache>(MockBehavior.Strict);
        ManagedSpoolProviderHelper helper = new(cache.Object, NullLogger<ManagedSpoolProviderHelper>.Instance);
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            CurrentSpoolId = null,
            Toolheads = [Physical(0, isPrimary: true, spoolId: null)],
        };

        PrinterSpoolInfoDto? info = await helper.GetManagedSpoolInfoAsync(printer, CancellationToken.None);

        info.Should().BeNull();
    }

    private static Toolhead Physical(int index, bool isPrimary, int? spoolId) => new()
    {
        Id = Guid.NewGuid(),
        Index = index,
        IsPrimary = isPrimary,
        ToolheadType = ToolheadType.Physical,
        CurrentSpoolId = spoolId,
    };
}
