using Farm.Infrastructure.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Farm.Modules.Printers.Controllers;

public partial class PrintersController
{
    /// <summary>
    /// Gets the recent nozzle, bed and chamber temperature history the printer itself keeps (for
    /// example Moonraker's temperature store, about 20 minutes at one sample per second), so the Focus
    /// chart is continuous when it opens.
    /// </summary>
    /// <param name="id">The unique identifier of the printer.</param>
    /// <param name="ct">Cancellation token for the operation.</param>
    /// <response code="200">Stored history; empty when the backend keeps none or it cannot be read right now.</response>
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
