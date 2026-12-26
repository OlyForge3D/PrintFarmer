using Farm.Infrastructure.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Farm.Modules.Printers.Controllers;

public partial class PrintersController
{
    /// <summary>
    /// Gets recent nozzle, bed and chamber temperature history from the backend's native store or
    /// its recent observations, where supported, so Focus can show readings from before it opened.
    /// </summary>
    /// <param name="id">The unique identifier of the printer.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <response code="200">Stored history; empty when none is available.</response>
    /// <response code="404">The printer was not found or is not accessible.</response>
    [HttpGet("{id:guid}/temperature-history")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(PrinterTemperatureHistoryDto), 200)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<PrinterTemperatureHistoryDto>> GetTemperatureHistoryAsync(Guid id, CancellationToken ct)
    {
        if (!await CanAccessPrinterAsync(id, PrinterGroupAccessLevel.View, ct))
        {
            return NotFound();
        }

        PrinterTemperatureHistoryDto? history = await _printersService.GetTemperatureHistoryAsync(id, ct);
        return history is null ? NotFound() : Ok(history);
    }
}
