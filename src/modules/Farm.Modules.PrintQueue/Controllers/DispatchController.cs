using System.ComponentModel.DataAnnotations;
using Farm.Infrastructure.Authorization;
using Farm.Infrastructure.Security;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Farm.Modules.PrintQueue.Controllers;

/// <summary>
/// Dispatch dashboard endpoints: queue status and dispatch history.
/// </summary>
[ApiController]
[Route("api/dispatch")]
[Tags("Dispatch Dashboard")]
[Authorize]
[RequirePermission(PrintFarmerPermissions.Queue.Read)]
public class DispatchController(
    IBatchDispatchService batchDispatchService) : ControllerBase
{
    /// <summary>
    /// Returns current queue status: pending unassigned jobs, per-printer queue depth,
    /// idle/busy printer counts, and 24-hour dispatch statistics.
    /// </summary>
    [HttpGet("queue-status")]
    [ProducesResponseType(typeof(DispatchQueueStatusDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetQueueStatusAsync(CancellationToken ct)
    {
        DispatchQueueStatusDto status = await batchDispatchService.GetQueueStatusAsync(ct);
        return Ok(status);
    }

    /// <summary>
    /// Returns paginated dispatch history, most recent first by default.
    /// </summary>
    /// <param name="page">1-based page number (default: 1).</param>
    /// <param name="pageSize">Items per page (default: 20, max: 100).</param>
    /// <param name="dateFrom">Optional inclusive lower bound for log entries (UTC).</param>
    /// <param name="dateTo">Optional inclusive upper bound for log entries (UTC).</param>
    /// <param name="sortBy">Sort column: time, job, printer, action, or score.</param>
    /// <param name="sortDirection">Sort direction: asc or desc (default).</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("history")]
    [ProducesResponseType(typeof(DispatchHistoryPageDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetDispatchHistoryAsync(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] DateTime? dateFrom = null,
        [FromQuery] DateTime? dateTo = null,
        [FromQuery, RegularExpression("^(time|job|printer|action|score)$")] string sortBy = "time",
        [FromQuery, RegularExpression("^(asc|desc)$")] string sortDirection = "desc",
        CancellationToken ct = default)
    {
        (List<DispatchHistoryDto> items, int totalCount) = await batchDispatchService.GetDispatchHistoryAsync(page, pageSize, dateFrom, dateTo, sortBy, sortDirection, ct);

        return Ok(new DispatchHistoryPageDto
        {
            Items = items,
            TotalCount = totalCount,
            Page = Math.Max(1, page),
            PageSize = Math.Clamp(pageSize, 1, 100),
        });
    }
}

/// <summary>
/// Paginated dispatch history response.
/// </summary>
public class DispatchHistoryPageDto
{
    public List<DispatchHistoryDto> Items { get; set; } = [];

    public int TotalCount { get; set; }

    public int Page { get; set; }

    public int PageSize { get; set; }
}
