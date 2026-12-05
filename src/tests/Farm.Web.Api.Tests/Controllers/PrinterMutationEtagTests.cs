// <copyright file="PrinterMutationEtagTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Net;
using System.Net.Http.Json;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Farm.Web.Api.Tests.Controllers;

public sealed class PrinterMutationEtagTests : IAsyncLifetime, IDisposable
{
    private readonly CustomWebApplicationFactory _factory = new();
    private HttpClient _client = null!;
    private Guid _printerId;

    public async Task InitializeAsync()
    {
        _client = await _factory.CreateAdminClientAsync();
        using IServiceScope scope = _factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "ETag maker" };
        var model = new PrinterModel
        {
            Id = Guid.NewGuid(),
            ManufacturerId = manufacturer.Id,
            Name = "ETag model",
        };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "ETag printer",
            ServerUrl = $"http://etag-{Guid.NewGuid():N}",
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            IsEnabled = true,
            IsAvailable = true,
            Backend = (int)PrinterBackend.OctoPrint,
        };
        db.Manufacturers.Add(manufacturer);
        db.PrinterModels.Add(model);
        db.Printers.Add(printer);
        db.PrinterDispatchStates.Add(new PrinterDispatchState { PrinterId = printer.Id });
        await db.SaveChangesAsync();
        _printerId = printer.Id;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task LegacyActiveSpoolClear_ClearsToolheadSpoolAndReturnsRevisionUsableByNextWrite()
    {
        using (IServiceScope scope = _factory.Services.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Toolheads.Add(new Toolhead
            {
                Id = Guid.NewGuid(),
                PrinterId = _printerId,
                Name = "Extruder 1",
                Index = 0,
                IsPrimary = true,
                ToolheadType = ToolheadType.Physical,
                CurrentSpoolId = 42,
            });
            await db.SaveChangesAsync();
        }

        HttpResponseMessage before = await _client.GetAsync($"/api/printers/{_printerId}");
        before.EnsureSuccessStatusCode();
        string reviewedEtag = before.Headers.ETag?.Tag
            ?? throw new InvalidOperationException("Printer GET omitted ETag.");

        using var clear = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/printers/{_printerId}/active-spool")
        {
            Content = JsonContent.Create(new { spoolId = (int?)null }),
        };
        clear.Headers.TryAddWithoutValidation("If-Match", reviewedEtag);
        HttpResponseMessage cleared = await _client.SendAsync(clear);

        string clearBody = await cleared.Content.ReadAsStringAsync();
        cleared.StatusCode.Should().Be(HttpStatusCode.OK, clearBody);
        string clearEtag = cleared.Headers.ETag?.Tag
            ?? throw new InvalidOperationException($"Successful active-spool clear omitted ETag. Body: {clearBody}");
        // Spool bind/clear is operational state and must not bump ConfigurationRevision
        // (which fences bed-clear acknowledgements), so the revision token is unchanged.
        clearEtag.Should().Be(reviewedEtag);

        using (IServiceScope scope = _factory.Services.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Toolheads.SingleAsync(toolhead => toolhead.PrinterId == _printerId))
                .CurrentSpoolId.Should().BeNull();
        }

        // A subsequent revision-checked mutation proves the clear response token
        // is fresh, rather than merely present on a mocked success response.
        using var nextWrite = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/printers/{_printerId}/maintenance")
        {
            Content = JsonContent.Create(true),
        };
        nextWrite.Headers.TryAddWithoutValidation("If-Match", clearEtag);
        HttpResponseMessage next = await _client.SendAsync(nextWrite);
        next.StatusCode.Should().Be(HttpStatusCode.OK, await next.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task MaintenanceMutation_MissingIfMatch_Returns428()
    {
        HttpResponseMessage response = await _client.PutAsJsonAsync(
            $"/api/printers/{_printerId}/maintenance",
            true);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
    }

    [Fact]
    public async Task MaintenanceMutation_TwoWritersSameEtag_SecondReturns412()
    {
        HttpResponseMessage current = await _client.GetAsync(
            $"/api/printers/{_printerId}");
        current.EnsureSuccessStatusCode();
        string currentBody = await current.Content.ReadAsStringAsync();
        string etag = current.Headers.ETag?.Tag
            ?? throw new InvalidOperationException(
                $"Printer GET did not return an ETag. Body: {currentBody}");

        HttpResponseMessage first = await PutMaintenanceAsync(true, etag);
        HttpResponseMessage second = await PutMaintenanceAsync(false, etag);

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        using IServiceScope scope = _factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Printers.FindAsync(_printerId))!.InMaintenance.Should().BeTrue();
    }

    [Theory]
    [InlineData("active-spool", "POST")]
    [InlineData("toolheads/0/spool", "PUT")]
    [InlineData("z-offset", "POST")]
    public async Task PhysicalMetadataMutation_MissingIfMatch_Returns428(
        string suffix,
        string method)
    {
        using HttpRequestMessage request = CreatePhysicalMetadataRequest(
            suffix,
            method,
            etag: null);

        HttpResponseMessage response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
    }

    [Theory]
    [InlineData("active-spool", "POST")]
    [InlineData("toolheads/0/spool", "PUT")]
    [InlineData("z-offset", "POST")]
    public async Task PhysicalMetadataMutation_StaleIfMatch_Returns412WithZeroEffects(
        string suffix,
        string method)
    {
        HttpResponseMessage current = await _client.GetAsync(
            $"/api/printers/{_printerId}");
        string staleEtag = current.Headers.ETag?.Tag
            ?? throw new InvalidOperationException("Printer GET omitted ETag.");
        (await PutMaintenanceAsync(true, staleEtag)).EnsureSuccessStatusCode();
        using HttpRequestMessage request = CreatePhysicalMetadataRequest(
            suffix,
            method,
            staleEtag);

        HttpResponseMessage response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        using IServiceScope scope = _factory.Services.CreateScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Printer printer = (await db.Printers.FindAsync(_printerId))!;
        printer.ZOffsetMm.Should().BeNull();
        (await db.Toolheads.CountAsync(toolhead =>
            toolhead.PrinterId == _printerId &&
            toolhead.CurrentSpoolId == 42)).Should().Be(0);
    }

    private async Task<HttpResponseMessage> PutMaintenanceAsync(
        bool enabled,
        string etag)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/printers/{_printerId}/maintenance")
        {
            Content = JsonContent.Create(enabled),
        };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await _client.SendAsync(request);
    }

    private HttpRequestMessage CreatePhysicalMetadataRequest(
        string suffix,
        string method,
        string? etag)
    {
        object body = suffix switch
        {
            "z-offset" => new { offsetMm = 0.1m, saveToFirmware = false },
            _ => new { spoolId = 42 },
        };
        var request = new HttpRequestMessage(
            new HttpMethod(method),
            $"/api/printers/{_printerId}/{suffix}")
        {
            Content = JsonContent.Create(body),
        };
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return request;
    }
}
