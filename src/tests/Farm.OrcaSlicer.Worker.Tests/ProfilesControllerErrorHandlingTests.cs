using System.Text.Json;
using Farm.OrcaSlicer.Worker.Controllers;
using Farm.Slicer.Module.Dtos;
using Farm.Slicer.Worker.Core;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Farm.OrcaSlicer.Worker.Tests;

/// <summary>
/// Issue #4357: every guarded profile endpoint must let a cancelled request abort instead of
/// reporting a 500, and must not echo exception text (paths, internals) in its 500 body.
/// </summary>
public sealed class ProfilesControllerErrorHandlingTests
{
    private const string SecretDetail = "/srv/orca/resources/profiles/secret.json is unreadable";

    private static readonly MachineNamesRequest MachineRequest = new() { MachineNames = ["Voron 2.4 0.4 nozzle"] };

    private static readonly Dictionary<string, Func<ProfilesController, CancellationToken, Task<IConvertToActionResult>>> Endpoints = new()
    {
        ["GetAllProfiles"] = async (c, ct) => await c.GetAllProfilesAsync(null, ct),
        ["GetMachineSummary"] = async (c, ct) => await c.GetMachineSummaryAsync(null, ct),
        ["GetMachineProfiles"] = async (c, ct) => await c.GetMachineProfilesAsync(ct),
        ["GetFilamentProfiles"] = async (c, ct) => await c.GetFilamentProfilesAsync(ct),
        ["GetProcessProfiles"] = async (c, ct) => await c.GetProcessProfilesAsync(ct),
        ["GetManufacturerProfiles"] = async (c, ct) => await c.GetManufacturerProfilesAsync("Voron", ct),
        ["GetPrinterModels"] = async (c, ct) => await c.GetPrinterModelsAsync("Voron", ct),
        ["GetMachineProfilesByPrinterModel"] = async (c, ct) => await c.GetMachineProfilesAsync("Voron 2.4", ct),
        ["GetMachineProfilesByManufacturerAndModel"] = async (c, ct) => await c.GetMachineProfilesByManufacturerAndModelAsync("Voron", "Voron 2.4", ct),
        ["GetProcessProfilesByPrinterModel"] = async (c, ct) => await c.GetProcessProfilesAsync("Voron 2.4", ct),
        ["GetFilamentProfilesByPrinterModel"] = async (c, ct) => await c.GetFilamentProfilesAsync("Voron 2.4", ct),
        ["GetAllProfilesForModel"] = async (c, ct) => await c.GetAllProfilesForModelAsync("Voron 2.4", ct),
        ["GetManufacturers"] = async (c, ct) => await c.GetManufacturersAsync(ct),
        ["GetProcessProfilesForMachines"] = async (c, ct) => await c.GetProcessProfilesForMachinesAsync(MachineRequest, ct),
        ["GetFilamentProfilesForMachines"] = async (c, ct) => await c.GetFilamentProfilesForMachinesAsync(MachineRequest, ct),
        ["GetFilamentTemplates"] = async (c, ct) => await c.GetFilamentTemplatesAsync(ct),
    };

    public static TheoryData<string> EndpointNames => [.. Endpoints.Keys];

    [Theory]
    [MemberData(nameof(EndpointNames))]
    public async Task CancelledRequest_PropagatesCancellationInsteadOf500Async(string endpoint)
    {
        using var requestAborted = new CancellationTokenSource();
        await requestAborted.CancelAsync();
        var controller = CreateController(new OperationCanceledException(requestAborted.Token));

        Func<Task> act = async () => await Endpoints[endpoint](controller, requestAborted.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [MemberData(nameof(EndpointNames))]
    public async Task ServiceFailure_Returns500WithoutExceptionDetailAsync(string endpoint)
    {
        var controller = CreateController(new InvalidOperationException(SecretDetail));

        IConvertToActionResult response = await Endpoints[endpoint](controller, CancellationToken.None);

        AssertGeneric500(response);
    }

    [Theory]
    [MemberData(nameof(EndpointNames))]
    public async Task CancellationNotRequestedByCaller_StillReturns500Async(string endpoint)
    {
        // An internal timeout must not be mistaken for a client disconnect.
        using var internalTimeout = new CancellationTokenSource();
        await internalTimeout.CancelAsync();
        var controller = CreateController(new OperationCanceledException(SecretDetail, internalTimeout.Token));
        using var liveRequest = new CancellationTokenSource();

        IConvertToActionResult response = await Endpoints[endpoint](controller, liveRequest.Token);

        AssertGeneric500(response);
    }

    private static void AssertGeneric500(IConvertToActionResult response)
    {
        ObjectResult result = response.Convert().Should().BeOfType<ObjectResult>().Subject;
        result.StatusCode.Should().Be(500);

        using JsonDocument body = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        body.RootElement.EnumerateObject().Select(property => property.Name).Should().Equal("error");
        body.RootElement.GetProperty("error").GetString().Should().StartWith("Failed to fetch ");
        body.RootElement.GetRawText().Should().NotContain("secret.json");
    }

    private static ProfilesController CreateController(Exception failure) =>
        new(new ThrowingProfilesService(failure), NullLogger<ProfilesController>.Instance);

    private sealed class ThrowingProfilesService(Exception failure) : ISlicerProfilesService
    {
        public Task<IList<MachineModelProfileDto>> ListAvailableMachineModelProfilesAsync(CancellationToken ct = default) =>
            Task.FromException<IList<MachineModelProfileDto>>(failure);

        public Task<IList<MachineProfileDto>> ListAvailableMachineProfilesAsync(CancellationToken ct = default) =>
            Task.FromException<IList<MachineProfileDto>>(failure);

        public Task<IList<FilamentProfileDto>> ListAvailableFilamentProfilesAsync(CancellationToken ct = default) =>
            Task.FromException<IList<FilamentProfileDto>>(failure);

        public Task<IList<ProcessProfileDto>> ListAvailableProcessProfilesAsync(CancellationToken ct = default) =>
            Task.FromException<IList<ProcessProfileDto>>(failure);
    }
}
