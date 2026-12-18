// <copyright file="HistoryRerunCommitGuard.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

using Farm.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Farm.Infrastructure.Services.Queue;

/// <summary>
/// Holds the rows a History rerun reviewed until its transaction commits.
/// </summary>
public static class HistoryRerunCommitGuard
{
    /// <summary>
    /// Takes no-op row locks on the source job, its G-code file and its printer, in that order.
    /// Call after allocating the outbox sequence so the order matches accepted controls; read
    /// committed alone does not hold rows that were only read.
    /// </summary>
    public static async Task LockReviewedRowsAsync(
        AppDbContext db,
        Guid jobId,
        Guid gcodeFileId,
        Guid printerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        _ = await db.PrintJobs.Where(job => job.Id == jobId)
            .ExecuteUpdateAsync(job => job.SetProperty(row => row.Revision, row => row.Revision), cancellationToken);
        _ = await db.GcodeFiles.Where(gcode => gcode.Id == gcodeFileId)
            .ExecuteUpdateAsync(gcode => gcode.SetProperty(row => row.Revision, row => row.Revision), cancellationToken);
        _ = await db.Printers.Where(printer => printer.Id == printerId)
            .ExecuteUpdateAsync(printer => printer.SetProperty(row => row.Revision, row => row.Revision), cancellationToken);
    }
}
