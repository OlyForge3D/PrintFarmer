using Farm.OrcaSlicer.Worker.Controllers;
using Farm.Slicer.Module.Dtos;
using Farm.Slicer.Worker.Core;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Farm.OrcaSlicer.Worker.Tests;

/// <summary>
/// Issue #4334: the machine-summary view must mirror the full hierarchy's machine rows
/// without loading filament, process, or machine-model profiles.
/// </summary>
public sealed class ProfilesControllerMachineSummaryTests
{
    private static readonly IList<MachineProfileDto> Machines =
    [
        new() { Name = "Voron 2.4 0.4 nozzle", Manufacturer = "Voron", PrinterModel = "Voron 2.4", NozzleDiameter = 0.4 },
        new() { Name = "Bambu X1C 0.4 nozzle", Manufacturer = "Bambu Lab", PrinterModel = "Bambu Lab X1 Carbon", NozzleDiameter = 0.4 },
        new() { Name = "Voron 2.4 0.6 nozzle", Manufacturer = "Voron", PrinterModel = "Voron 2.4", NozzleDiameter = 0.6 },
        new() { Name = "Voron Trident 0.4 nozzle", Manufacturer = "Voron", PrinterModel = "Voron Trident", NozzleDiameter = null },
        new() { Name = "Orphan 0.4 nozzle", Manufacturer = null!, PrinterModel = null }
    ];

    [Fact]
    public async Task MachineSummary_MatchesFullHierarchyMachineRows_WithoutLoadingOtherProfiles()
    {
        AllProfilesResponseDto full = await GetFullAsync(null);
        var summaryService = new RecordingProfilesService(Machines, allowNonMachineLoads: false);

        MachineSummaryHierarchyDto summary = await GetSummaryAsync(summaryService, null);

        summaryService.NonMachineLoads.Should().Be(0);
        summary.ByHierarchy.Keys.Should().Equal(full.ByHierarchy.Keys);
        foreach ((string manufacturerKey, ManufacturerProfilesDto manufacturer) in full.ByHierarchy)
        {
            ManufacturerMachineSummaryDto summaryManufacturer = summary.ByHierarchy[manufacturerKey];
            summaryManufacturer.Name.Should().Be(manufacturer.Name);
            summaryManufacturer.Models.Keys.Should().Equal(manufacturer.Models.Keys);
            foreach ((string modelKey, PrinterModelProfilesDto model) in manufacturer.Models)
            {
                PrinterModelMachineSummaryDto summaryModel = summaryManufacturer.Models[modelKey];
                summaryModel.Name.Should().Be(model.Name);
                summaryModel.ModelId.Should().Be(model.ModelId);
                summaryModel.MachineProfiles
                    .Select(machine => (machine.Name, machine.Manufacturer, machine.NozzleDiameter))
                    .Should().Equal(model.MachineProfiles
                        .Select(machine => (machine.Name, machine.Manufacturer, machine.NozzleDiameter)));
            }
        }

        summary.ByHierarchy["Voron"].Models["Voron 2.4"].MachineProfiles
            .Select(machine => machine.Name)
            .Should().Equal("Voron 2.4 0.4 nozzle", "Voron 2.4 0.6 nozzle");
        summary.ByHierarchy.Should().ContainKey("Unknown")
            .WhoseValue.Models.Should().ContainKey("Orphan 0.4 nozzle");
    }

    [Fact]
    public async Task MachineSummary_ManufacturerFilter_MatchesFullHierarchyFilter()
    {
        AllProfilesResponseDto full = await GetFullAsync("voron");

        MachineSummaryHierarchyDto summary =
            await GetSummaryAsync(new RecordingProfilesService(Machines, allowNonMachineLoads: false), "voron");

        summary.ByHierarchy.Keys.Should().Equal("Voron").And.Equal(full.ByHierarchy.Keys);
        summary.ByHierarchy["Voron"].Models.Keys.Should().Equal("Voron 2.4", "Voron Trident");
    }

    [Theory]
    [InlineData("Machine-Summary")]
    [InlineData("summary")]
    public async Task UnknownView_ReturnsBadRequest_WithoutLoadingProfiles(string view)
    {
        var service = new RecordingProfilesService(Machines, allowNonMachineLoads: false);
        var controller = new ProfilesController(service, NullLogger<ProfilesController>.Instance);

        ActionResult<AllProfilesResponseDto> response =
            await controller.GetAllProfilesAsync(null, view, CancellationToken.None);

        response.Result.Should().BeOfType<BadRequestObjectResult>();
        service.MachineLoads.Should().Be(0);
    }

    private static async Task<AllProfilesResponseDto> GetFullAsync(string? manufacturer)
    {
        var controller = new ProfilesController(
            new RecordingProfilesService(Machines, allowNonMachineLoads: true),
            NullLogger<ProfilesController>.Instance);

        ActionResult<AllProfilesResponseDto> response =
            await controller.GetAllProfilesAsync(manufacturer, ProfileHierarchyViews.Full, CancellationToken.None);

        return response.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<AllProfilesResponseDto>().Subject;
    }

    private static async Task<MachineSummaryHierarchyDto> GetSummaryAsync(
        RecordingProfilesService service,
        string? manufacturer)
    {
        var controller = new ProfilesController(service, NullLogger<ProfilesController>.Instance);

        ActionResult<AllProfilesResponseDto> response = await controller.GetAllProfilesAsync(
            manufacturer,
            ProfileHierarchyViews.MachineSummary,
            CancellationToken.None);

        return response.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<MachineSummaryHierarchyDto>().Subject;
    }

    private sealed class RecordingProfilesService(
        IList<MachineProfileDto> machines,
        bool allowNonMachineLoads) : ISlicerProfilesService
    {
        public int MachineLoads { get; private set; }

        public int NonMachineLoads { get; private set; }

        public Task<IList<MachineModelProfileDto>> ListAvailableMachineModelProfilesAsync(
            CancellationToken ct = default) =>
            NonMachineAsync<MachineModelProfileDto>();

        public Task<IList<MachineProfileDto>> ListAvailableMachineProfilesAsync(
            CancellationToken ct = default)
        {
            MachineLoads++;
            return Task.FromResult<IList<MachineProfileDto>>(machines.ToList());
        }

        public Task<IList<FilamentProfileDto>> ListAvailableFilamentProfilesAsync(
            CancellationToken ct = default) =>
            NonMachineAsync<FilamentProfileDto>();

        public Task<IList<ProcessProfileDto>> ListAvailableProcessProfilesAsync(
            CancellationToken ct = default) =>
            NonMachineAsync<ProcessProfileDto>();

        private Task<IList<T>> NonMachineAsync<T>()
        {
            NonMachineLoads++;
            return allowNonMachineLoads
                ? Task.FromResult<IList<T>>([])
                : throw new InvalidOperationException("machine-summary must not load non-machine profiles");
        }
    }
}
