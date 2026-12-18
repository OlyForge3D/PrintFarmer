// <copyright file="HistoryRerunCommitGuard.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

using Farm.Infrastructure.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Farm.Infrastructure.Services.Queue;

/// <summary>
/// Holds the rows a History rerun reviewed until its transaction commits.
/// </summary>
public static class HistoryRerunCommitGuard
{
    /// <summary>
    /// Try after the final file hash, before taking the outbox sequence. A printer owner
    /// may need our position row: on refusal the caller must unwind the entire transaction.
    /// </summary>
    public static async Task<bool> TryLockPrinterAsync(AppDbContext db, Guid printerId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        try
        {
            // Match the terminal writer's update lock without excluding FK or assignment reads.
            switch (db.Database.ProviderName)
            {
                case "Microsoft.EntityFrameworkCore.SqlServer":
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT [Id] FROM [Printers] WITH (UPDLOCK, ROWLOCK, INDEX(1), NOWAIT) WHERE [Id] = {printerId}", cancellationToken);
                    break;
                case "Npgsql.EntityFrameworkCore.PostgreSQL":
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT \"Id\" FROM \"Printers\" WHERE \"Id\" = {printerId} FOR NO KEY UPDATE NOWAIT", cancellationToken);
                    break;
                default:
                    // SQLite already owns the database writer.
                    await BackendControlCommandConsumerService.LockPrinterAsync(db, printerId, cancellationToken);
                    break;
            }

            return true;
        }
        catch (Exception ex) when ((ex is InvalidOperationException ? ex.InnerException : ex) is
            SqlException { Number: 1222 } or PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable })
        {
            return false;
        }
    }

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
