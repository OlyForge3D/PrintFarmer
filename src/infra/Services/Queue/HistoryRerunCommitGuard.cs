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
    /// Lock before allocating a queue position or outbox sequence, as in Abort and completion.
    /// </summary>
    public static Task LockPrinterAsync(AppDbContext db, Guid printerId, CancellationToken cancellationToken = default) =>
        BackendControlCommandConsumerService.LockPrinterAsync(db, printerId, cancellationToken);

    /// <summary>
    /// After sequence allocation, hold the remaining reviewed rows through the final recheck.
    /// Read committed alone does not hold rows that were only read.
    /// </summary>
    public static async Task LockSourceAsync(
        AppDbContext db,
        Guid jobId,
        Guid gcodeFileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        _ = await db.PrintJobs.Where(job => job.Id == jobId)
            .ExecuteUpdateAsync(job => job.SetProperty(row => row.Revision, row => row.Revision), cancellationToken);
        _ = await db.GcodeFiles.Where(gcode => gcode.Id == gcodeFileId)
            .ExecuteUpdateAsync(gcode => gcode.SetProperty(row => row.Revision, row => row.Revision), cancellationToken);
    }
}
