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
/// Description handling in <see cref="ProfilesService.UpdateCustomProfileAsync"/>: the
/// Edit Custom Profile dialog sends a description that was previously dropped (issue #3839).
/// </summary>
public class ProfilesServiceUpdateCustomProfileDescriptionTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();

    private readonly Mock<IProcessProfileRepository> _processRepo = new(MockBehavior.Loose);
    private readonly Mock<IFilamentProfileRepository> _filamentRepo = new(MockBehavior.Loose);
    private readonly Mock<IMachineProfileRepository> _machineRepo = new(MockBehavior.Loose);

    private ProfilesService CreateService() => new(
        new Mock<IProfilesRepository>(MockBehavior.Loose).Object,
        NullLogger<ProfilesService>.Instance,
        _processRepo.Object,
        _machineRepo.Object,
        _filamentRepo.Object,
        new Mock<IUnitOfWork>(MockBehavior.Loose).Object,
        new Mock<ICatalogService>(MockBehavior.Loose).Object,
        new Mock<IProfileParsingService>(MockBehavior.Loose).Object,
        new Mock<IHubContext<SlicerHub>>(MockBehavior.Loose).Object,
        new Mock<Farm.Slicer.Module.Services.ISlicersService>(MockBehavior.Loose).Object,
        new Mock<IPrinterModelAliasService>(MockBehavior.Loose).Object);

    private Task<CustomProfileDto> UpdateAsync(Guid id, string? description) =>
        CreateService().UpdateCustomProfileAsync(
            id,
            new UpdateCustomProfileRequestDto { Description = description },
            new ProfileViewer(OwnerId, IsAdmin: false),
            CancellationToken.None);

    [Fact]
    public async Task UpdateCustomProfileAsync_PersistsAndReturnsDescription_ForEveryProfileType()
    {
        ProcessProfile process = new() { Id = Guid.NewGuid(), Name = "Process", CreatedByUserId = OwnerId };
        FilamentProfile filament = new() { Id = Guid.NewGuid(), Name = "Filament", CreatedByUserId = OwnerId };
        MachineProfile machine = new() { Id = Guid.NewGuid(), Name = "Machine", CreatedByUserId = OwnerId };
        _ = _processRepo.Setup(r => r.GetByIdAsync(process.Id, It.IsAny<CancellationToken>())).ReturnsAsync(process);
        _ = _filamentRepo.Setup(r => r.GetByIdAsync(filament.Id, It.IsAny<CancellationToken>())).ReturnsAsync(filament);
        _ = _machineRepo.Setup(r => r.GetByIdAsync(machine.Id, It.IsAny<CancellationToken>())).ReturnsAsync(machine);

        CustomProfileDto processResult = await UpdateAsync(process.Id, "  Process notes  ");
        CustomProfileDto filamentResult = await UpdateAsync(filament.Id, "Filament notes");
        CustomProfileDto machineResult = await UpdateAsync(machine.Id, "Machine notes");

        Assert.Equal("Process notes", process.Description);
        Assert.Equal("Process notes", processResult.Description);
        Assert.Equal("Filament notes", filament.Description);
        Assert.Equal("Filament notes", filamentResult.Description);
        Assert.Equal("Machine notes", machine.Description);
        Assert.Equal("Machine notes", machineResult.Description);
        _processRepo.Verify(r => r.UpdateAsync(process, It.IsAny<CancellationToken>()), Times.Once);
        _filamentRepo.Verify(r => r.UpdateAsync(filament, It.IsAny<CancellationToken>()), Times.Once);
        _machineRepo.Verify(r => r.UpdateAsync(machine, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(null, "Existing")]
    [InlineData("   ", null)]
    public async Task UpdateCustomProfileAsync_NullKeepsAndBlankClearsDescription(string? requested, string? expected)
    {
        ProcessProfile process = new() { Id = Guid.NewGuid(), Name = "Process", CreatedByUserId = OwnerId, Description = "Existing" };
        _ = _processRepo.Setup(r => r.GetByIdAsync(process.Id, It.IsAny<CancellationToken>())).ReturnsAsync(process);

        CustomProfileDto result = await UpdateAsync(process.Id, requested);

        Assert.Equal(expected, process.Description);
        Assert.Equal(expected, result.Description);
    }

    [Fact]
    public async Task UpdateCustomProfileAsync_DescriptionOverColumnLimit_IsRejectedWithoutSaving()
    {
        MachineProfile machine = new() { Id = Guid.NewGuid(), Name = "Machine", CreatedByUserId = OwnerId, Description = "Existing" };
        _ = _machineRepo.Setup(r => r.GetByIdAsync(machine.Id, It.IsAny<CancellationToken>())).ReturnsAsync(machine);

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => UpdateAsync(machine.Id, new string('x', 1001)));

        Assert.Equal("Existing", machine.Description);
        _machineRepo.Verify(r => r.UpdateAsync(It.IsAny<MachineProfile>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
