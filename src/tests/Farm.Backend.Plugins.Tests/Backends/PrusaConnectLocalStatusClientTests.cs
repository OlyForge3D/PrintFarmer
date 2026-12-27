// <copyright file="PrusaConnectLocalStatusClientTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Net;
using System.Text;
using Farm.Backend.Plugin.PrusaConnectLocal;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Spoolman;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Backend.Plugins.Tests.Backends;

/// <summary>
/// Tests for the Prusa Connect Local printer status client (status endpoints and printer detail).
/// All fixtures are synthetic.
/// </summary>
public sealed class PrusaConnectLocalStatusClientTests
{
    private const string DeviceUrl = "http://192.0.2.10:8080/api/v1/devices/11111111-2222-4333-8444-555555555555";

    [Fact]
    public void Plugin_RegistersStatusClient_SoStatusEndpointsAreNotUnsupported()
    {
        var plugin = new PrusaConnectLocalBackendPlugin();

        plugin.StatusClientType.Should().Be<PrusaConnectLocalStatusClient>();
        plugin.StatusClientInterfaceType.Should().Be<IPrinterStatusClient>();
    }

    [Theory]
    [InlineData("PRINTING", "Printing")]
    [InlineData("IDLE", "Idle")]
    [InlineData("PAUSED", "Paused")]
    public async Task GetPrinterStatusAsync_ConnectedDevice_ReportsObservedState(string pclState, string expected)
    {
        using var handler = new Handler(_ => Json(Device(connected: true, pclState)));
        using var http = new HttpClient(handler);
        PrusaConnectLocalStatusClient statusClient = CreateStatusClient(http);

        PrinterStatusDto status = await statusClient.GetPrinterStatusAsync(CreatePrinter(), CancellationToken.None);

        status.IsOnline.Should().BeTrue();
        status.State.Should().Be(expected);
        status.BedTemp.Should().Be(60.5);
    }

    [Fact]
    public async Task GetPrinterStatusAsync_ChamberReported_RespectsCallerWriteCapability()
    {
        const string verb = "core.command.set_chamber_target_temp";
        const string capability = verb + "#chamber.target_temp";
        string verbs = $"\"{verb}\"";
        using var handler = new Handler(request => request.RequestUri!.AbsolutePath.EndsWith("/capabilities", StringComparison.Ordinal)
            ? Json(PrusaConnectLocalControlFixtures.CapabilityDescriptor(60, id: "11111111-2222-4333-8444-555555555555"))
            : Json($$$"""
            {"kind":"printer","id":"11111111-2222-4333-8444-555555555555","connected":true,"capability_epoch":1,
             "capabilities":["{{{verb}}}","{{{capability}}}"],"verbs":[{{{verbs}}}],
             "state":{"/state":"IDLE","/temperature/chamber":32.5,"/temperature/chamber_target":40}}
            """));
        using var http = new HttpClient(handler);
        PrusaConnectLocalStatusClient statusClient = CreateStatusClient(http);
        Printer printer = CreatePrinter();

        PrinterStatusDto status = await statusClient.GetPrinterStatusAsync(printer, CancellationToken.None);
        PrinterSensorDto chamber = status.Sensors.Should().ContainSingle().Subject;

        chamber.Id.Should().Be("chamber");
        chamber.Available.Should().BeTrue();
        chamber.Readings.Should().Contain(r => r.Quantity == PrinterSensorQuantity.Temperature && r.Value.Number == 32.5);
        chamber.Readings.Should().Contain(r => r.Quantity == PrinterSensorQuantity.TargetTemperature && r.Value.Number == 40);
        chamber.Writable.Should().Equal(new PrinterSensorWritableDto(PrinterSensorQuantity.TargetTemperature, 0, 60, 1, PrinterSensorUnit.Celsius));

        verbs = string.Empty;
        PrinterStatusDto readOnlyStatus = await statusClient.GetPrinterStatusAsync(printer, CancellationToken.None);
        PrinterSensorDto readOnlyChamber = readOnlyStatus.Sensors.Should().ContainSingle().Subject;
        readOnlyChamber.Readings.Should().BeEquivalentTo(chamber.Readings);
        readOnlyChamber.Writable.Should().BeEmpty();
    }

    [Fact]
    public async Task GetPrinterStatusAsync_DisconnectedDevice_IsOfflineNeverIdle()
    {
        using var handler = new Handler(_ => Json(Device(connected: false, "IDLE")));
        using var http = new HttpClient(handler);
        PrusaConnectLocalStatusClient statusClient = CreateStatusClient(http);

        PrinterStatusDto status = await statusClient.GetPrinterStatusAsync(CreatePrinter(), CancellationToken.None);

        status.IsOnline.Should().BeFalse();
        status.State.Should().BeNull();
    }

    [Fact]
    public async Task GetPrinterStatusAsync_UnreachableServer_IsOfflineNeverIdle()
    {
        using var handler = new Handler(_ => throw new HttpRequestException("synthetic"));
        using var http = new HttpClient(handler);
        PrusaConnectLocalStatusClient statusClient = CreateStatusClient(http);

        PrinterStatusDto status = await statusClient.GetPrinterStatusAsync(CreatePrinter(), CancellationToken.None);

        status.IsOnline.Should().BeFalse();
        status.State.Should().BeNull();
    }

    [Fact]
    public async Task GetPrinterStatusAsync_UnknownState_HasNoStateNeverIdle()
    {
        using var handler = new Handler(_ => Json(Device(connected: true, "SOMETHING_NEW")));
        using var http = new HttpClient(handler);
        PrusaConnectLocalStatusClient statusClient = CreateStatusClient(http);

        PrinterStatusDto status = await statusClient.GetPrinterStatusAsync(CreatePrinter(), CancellationToken.None);

        status.State.Should().NotBe("Idle");
        status.State.Should().BeNull();
    }

    [Fact]
    public async Task GetPrinterStatusAsync_SendsStoredApiKeyAsBearerToken()
    {
        using var handler = new Handler(_ => Json(Device(connected: true, "IDLE")));
        using var http = new HttpClient(handler);
        PrusaConnectLocalStatusClient statusClient = CreateStatusClient(http);
        Printer printer = CreatePrinter();
        printer.Credential = new PrinterCredential { ApiKey = "synthetic-token" };

        await statusClient.GetPrinterStatusAsync(printer, CancellationToken.None);

        handler.Authorizations.Should().NotBeEmpty().And.OnlyContain(a => a == "Bearer synthetic-token");
        handler.Methods.Should().OnlyContain(m => m == HttpMethod.Get);
    }

    [Fact]
    public async Task GetPrinterStatusAsync_ActivePrint_ReportsElapsedFromAPreReadObservation_ForQueueReconciliation()
    {
        DateTimeOffset started = DateTimeOffset.UtcNow.AddMinutes(-20);
        using var handler = new Handler(_ => Json(Device(connected: true, "PRINTING")))
        {
            JobsJson = $$"""
                {"current":{"id":"0199e3a4-5bb5-7aac-8a2c-9c3982e6373f","device_id":"11111111-2222-4333-8444-555555555555",
                 "device_job_id":"41","path":"/usb/part.gcode","display_name":"part.gcode","state":"PRINTING","progress":37,
                 "started":"{{started:O}}"},"last":null}
                """,
        };
        using var http = new HttpClient(handler);
        PrusaConnectLocalStatusClient statusClient = CreateStatusClient(http);
        DateTime beforeRead = DateTime.UtcNow;

        PrinterStatusDto status = await statusClient.GetPrinterStatusAsync(CreatePrinter(), CancellationToken.None);

        status.FileName.Should().Be("part.gcode");
        status.ObservationStartedAtUtc.Should().NotBeNull().And.BeOnOrAfter(beforeRead);
        status.ActiveJobElapsedSeconds.Should().NotBeNull("reconciliation reads this live status, not the telemetry cache");
        DateTime estimatedStart = status.ObservationStartedAtUtc!.Value.AddSeconds(-status.ActiveJobElapsedSeconds!.Value);
        estimatedStart.Should().BeOnOrBefore(started.UtcDateTime, "the estimate may only make the print look older")
            .And.BeCloseTo(started.UtcDateTime, TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task GetPrinterDtoAsync_DisconnectedDevice_IsOfflineWithBackendIdentity()
    {
        using var handler = new Handler(_ => Json(Device(connected: false, "PRINTING")));
        using var http = new HttpClient(handler);
        PrusaConnectLocalStatusClient statusClient = CreateStatusClient(http);

        PrinterDto dto = await statusClient.GetPrinterDtoAsync(CreatePrinter(), CancellationToken.None);

        dto.IsOnline.Should().BeFalse();
        dto.State.Should().BeNull();
        dto.Backend.Should().Be(PrinterBackend.PrusaConnectLocal);
        dto.CameraStreamUrl.Should().BeNull();
    }

    private static PrusaConnectLocalStatusClient CreateStatusClient(HttpClient http) =>
        new(
            new PrusaConnectLocalClient(http, NullLogger<PrusaConnectLocalClient>.Instance),
            new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance),
            new ManagedSpoolProviderHelper(new Mock<ISpoolmanStatusCache>().Object, NullLogger<ManagedSpoolProviderHelper>.Instance),
            NullLogger<PrusaConnectLocalStatusClient>.Instance);

    private static Printer CreatePrinter() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Synthetic PCL",
        ServerUrl = DeviceUrl,
        Backend = (int)PrinterBackend.PrusaConnectLocal,
    };

    private static string Device(bool connected, string state) =>
        $$$"""
        {"kind":"printer","id":"11111111-2222-4333-8444-555555555555","connected":{{{(connected ? "true" : "false")}}},
         "state":{"/state":"{{{state}}}","/temperature/bed":60.5,"/tools/0/nozzle_temp":215.0}}
        """;

    private static HttpResponseMessage Json(string json)
    {
        // Job lookups are not needed for these assertions; report no job.
        return new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string?> Authorizations { get; } = [];

        public List<HttpMethod> Methods { get; } = [];

        public string JobsJson { get; init; } = """{"last":null}""";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorizations.Add(request.Headers.Authorization?.ToString());
            Methods.Add(request.Method);
            if (request.RequestUri!.AbsolutePath.EndsWith("/jobs", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JobsJson, Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(respond(request));
        }
    }
}
