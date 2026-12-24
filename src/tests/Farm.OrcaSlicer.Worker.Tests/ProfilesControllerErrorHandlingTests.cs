using System.Text.Json;
using Farm.OrcaSlicer.Worker.Controllers;
using Farm.OrcaSlicer.Worker.Services;
using Farm.Slicer.Module.Dtos;
using Farm.Slicer.Worker.Core;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Farm.OrcaSlicer.Worker.Tests;

/// <summary>
/// Issue #4357: every profile endpoint must let a cancelled request abort instead of reporting a
/// 500, must not echo exception text (paths, internals) in its 500 body, and must log exception
/// text sanitized.
/// </summary>
public sealed class ProfilesControllerErrorHandlingTests
{
    private const string SecretDetail = "/srv/orca/resources/profiles/secret.json is unreadable\r\nFORGED log line";

    private static readonly MachineNamesRequest MachineRequest = new() { MachineNames = ["Voron 2.4 0.4 nozzle"] };

    private static readonly Dictionary<string, Func<ProfilesController, CancellationToken, Task<IConvertToActionResult>>> Endpoints = new()
    {
        ["GetMachineModels"] = async (c, ct) => await c.GetMachineModelsAsync("Voron", "Voron 2.4", ct),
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

    // Endpoints that read through CachedOrcaProfilesService's indexed queries when it is the registered service.
    private static readonly string[] CachedServiceEndpoints =
    [
        "GetPrinterModels",
        "GetMachineProfilesByPrinterModel",
        "GetProcessProfilesByPrinterModel",
        "GetFilamentProfilesByPrinterModel",
        "GetAllProfilesForModel",
        "GetManufacturers",
    ];

    public static TheoryData<string> EndpointNames => [.. Endpoints.Keys];

    public static TheoryData<string> CachedServiceEndpointNames => [.. CachedServiceEndpoints];

    [Theory]
    [MemberData(nameof(EndpointNames))]
    public async Task CancelledRequest_PropagatesCancellationInsteadOf500Async(string endpoint)
    {
        using var requestAborted = new CancellationTokenSource();
        await requestAborted.CancelAsync();
        var service = new ThrowingProfilesService(new OperationCanceledException(requestAborted.Token));
        var controller = new ProfilesController(service, NullLogger<ProfilesController>.Instance);

        Func<Task> act = async () => await Endpoints[endpoint](controller, requestAborted.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        service.ReceivedTokens.Should().NotBeEmpty().And.OnlyContain(token => token == requestAborted.Token);
    }

    [Theory]
    [MemberData(nameof(CachedServiceEndpointNames))]
    public async Task CancelledRequest_CachedService_PropagatesCancellationAsync(string endpoint)
    {
        // Pre-cancelled, so initialization stops before touching these paths; a dropped token would
        // instead initialize an empty cache and answer 200.
        string root = Path.Join(AppContext.BaseDirectory, "test-artifacts", $"profiles-cancel-{Guid.NewGuid():N}");
        await using var service = new CachedOrcaProfilesService(
            NullLogger<CachedOrcaProfilesService>.Instance,
            Path.Join(root, "profiles"),
            Path.Join(root, "cache", "profiles.db"),
            Path.Join(root, "custom"));
        var controller = new ProfilesController(service, NullLogger<ProfilesController>.Instance);
        using var requestAborted = new CancellationTokenSource();
        await requestAborted.CancelAsync();

        Func<Task> act = async () => await Endpoints[endpoint](controller, requestAborted.Token);

        (await act.Should().ThrowAsync<OperationCanceledException>())
            .Which.CancellationToken.Should().Be(requestAborted.Token);
        service.IsCacheReady.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(EndpointNames))]
    public async Task ServiceFailure_Returns500WithoutExceptionDetailAsync(string endpoint)
    {
        var logger = new RecordingLogger();
        var controller = new ProfilesController(
            new ThrowingProfilesService(new InvalidOperationException(SecretDetail)),
            logger);

        IConvertToActionResult response = await Endpoints[endpoint](controller, CancellationToken.None);

        AssertGeneric500(response);
        AssertSanitizedErrorLog(logger);
    }

    [Theory]
    [MemberData(nameof(EndpointNames))]
    public async Task CancellationNotRequestedByCaller_StillReturns500Async(string endpoint)
    {
        // An internal timeout must not be mistaken for a client disconnect.
        using var internalTimeout = new CancellationTokenSource();
        await internalTimeout.CancelAsync();
        var logger = new RecordingLogger();
        var controller = new ProfilesController(
            new ThrowingProfilesService(new OperationCanceledException(SecretDetail, internalTimeout.Token)),
            logger);
        using var liveRequest = new CancellationTokenSource();

        IConvertToActionResult response = await Endpoints[endpoint](controller, liveRequest.Token);

        AssertGeneric500(response);
        AssertSanitizedErrorLog(logger);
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

    private static void AssertSanitizedErrorLog(RecordingLogger logger)
    {
        string error = logger.Errors.Should().ContainSingle().Subject;
        error.Should().Contain("secret.json is unreadable\\r\\nFORGED log line");
        error.Should().NotContain("\r").And.NotContain("\n");
    }

    private sealed class ThrowingProfilesService(Exception failure) : ISlicerProfilesService
    {
        public List<CancellationToken> ReceivedTokens { get; } = [];

        public Task<IList<MachineModelProfileDto>> ListAvailableMachineModelProfilesAsync(CancellationToken ct = default) =>
            FailAsync<MachineModelProfileDto>(ct);

        public Task<IList<MachineProfileDto>> ListAvailableMachineProfilesAsync(CancellationToken ct = default) =>
            FailAsync<MachineProfileDto>(ct);

        public Task<IList<FilamentProfileDto>> ListAvailableFilamentProfilesAsync(CancellationToken ct = default) =>
            FailAsync<FilamentProfileDto>(ct);

        public Task<IList<ProcessProfileDto>> ListAvailableProcessProfilesAsync(CancellationToken ct = default) =>
            FailAsync<ProcessProfileDto>(ct);

        private Task<IList<T>> FailAsync<T>(CancellationToken ct)
        {
            ReceivedTokens.Add(ct);
            return Task.FromException<IList<T>>(failure);
        }
    }

    private sealed class RecordingLogger : ILogger<ProfilesController>
    {
        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
            {
                Errors.Add(formatter(state, exception));
            }
        }
    }
}
