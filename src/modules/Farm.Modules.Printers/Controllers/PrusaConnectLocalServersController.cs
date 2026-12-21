using Farm.Infrastructure.Authorization;
using Farm.Infrastructure.Services.PrusaConnectLocal;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Farm.Modules.Printers.Controllers;

/// <summary>
/// Administers Prusa Connect Local servers. PrintFarmer enumerates each server's devices
/// read-only and enrols each physical printer once (issue #4242). API keys are write-only.
/// </summary>
[ApiController]
[Route("api/prusa-connect-local/servers")]
[Authorize]
[RequirePermission("printers", "admin")]
[Produces("application/json")]
[Tags("Prusa Connect Local Servers")]
public sealed class PrusaConnectLocalServersController(
    IPrusaConnectLocalServerService serverService,
    IPrusaConnectLocalServerSyncService syncService) : ControllerBase
{
    /// <summary>Lists registered servers.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<PrusaConnectLocalServerDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<PrusaConnectLocalServerDto>>> ListAsync(CancellationToken ct) =>
        Ok(await serverService.ListAsync(ct));

    /// <summary>Gets a server.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(PrusaConnectLocalServerDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PrusaConnectLocalServerDto>> GetAsync(Guid id, CancellationToken ct)
    {
        PrusaConnectLocalServerDto? server = await serverService.GetAsync(id, ct);
        return server is null ? NotFound(new { error = "Server not found" }) : Ok(server);
    }

    /// <summary>Registers a server. It is synchronized on the next discovery pass or by <c>POST .../sync</c>.</summary>
    [HttpPost]
    [ProducesResponseType(typeof(PrusaConnectLocalServerDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PrusaConnectLocalServerDto>> CreateAsync(
        [FromBody] CreatePrusaConnectLocalServerRequest request,
        CancellationToken ct)
    {
        try
        {
            PrusaConnectLocalServerDto created = await serverService.CreateAsync(request, ct);
            return Created($"/api/prusa-connect-local/servers/{created.Id}", created);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    /// <summary>Updates a server. Linked printers follow the new address and key on the next sync.</summary>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(PrusaConnectLocalServerDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PrusaConnectLocalServerDto>> UpdateAsync(
        Guid id,
        [FromBody] UpdatePrusaConnectLocalServerRequest request,
        CancellationToken ct)
    {
        try
        {
            PrusaConnectLocalServerDto? updated = await serverService.UpdateAsync(id, request, ct);
            return updated is null ? NotFound(new { error = "Server not found" }) : Ok(updated);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    /// <summary>Removes a server and its device ledger. Enrolled printers are not deleted.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteAsync(Guid id, CancellationToken ct)
    {
        try
        {
            return await serverService.DeleteAsync(id, ct) ? NoContent() : NotFound(new { error = "Server not found" });
        }
        catch (PrusaConnectLocalSyncBusyException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }

    /// <summary>Enumerates the server now and enrols new devices.</summary>
    [HttpPost("{id:guid}/sync")]
    [ProducesResponseType(typeof(PrusaConnectLocalSyncResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PrusaConnectLocalSyncResult>> SyncAsync(Guid id, CancellationToken ct)
    {
        PrusaConnectLocalSyncResult? result = await syncService.SyncAsync(id, ct);
        return result is null ? NotFound(new { error = "Server not found" }) : Ok(result);
    }

    /// <summary>
    /// Checks that a server can be enumerated with the entered settings. Nothing is saved. A blank key
    /// uses an existing server's stored key only for its saved URL.
    /// </summary>
    [HttpPost("test-connection")]
    [ProducesResponseType(typeof(PrusaConnectLocalConnectionTestResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PrusaConnectLocalConnectionTestResult>> TestConnectionAsync(
        [FromBody] PrusaConnectLocalConnectionTestRequest request,
        CancellationToken ct)
    {
        try
        {
            PrusaConnectLocalConnectionTestResult? result = await syncService.TestConnectionAsync(request, ct);
            return result is null ? NotFound(new { error = "Server not found" }) : Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>Lists the server's device ledger.</summary>
    [HttpGet("{id:guid}/devices")]
    [ProducesResponseType(typeof(IReadOnlyList<PrusaConnectLocalDeviceDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<PrusaConnectLocalDeviceDto>>> ListDevicesAsync(Guid id, CancellationToken ct)
    {
        IReadOnlyList<PrusaConnectLocalDeviceDto>? devices = await serverService.ListDevicesAsync(id, ct);
        return devices is null ? NotFound(new { error = "Server not found" }) : Ok(devices);
    }

    /// <summary>Clears a device's conflict or removed state so the next sync re-evaluates it.</summary>
    [HttpPost("{id:guid}/devices/{deviceId:guid}/retry")]
    [ProducesResponseType(typeof(PrusaConnectLocalDeviceDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<PrusaConnectLocalDeviceDto>> RetryDeviceAsync(Guid id, Guid deviceId, CancellationToken ct)
    {
        try
        {
            PrusaConnectLocalDeviceDto? device = await serverService.RetryDeviceAsync(id, deviceId, ct);
            return device is null ? NotFound(new { error = "Device not found" }) : Ok(device);
        }
        catch (PrusaConnectLocalSyncBusyException ex)
        {
            return Conflict(new { error = ex.Message });
        }
    }
}
