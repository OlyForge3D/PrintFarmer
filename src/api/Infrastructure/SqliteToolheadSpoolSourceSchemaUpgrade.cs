using System.Data;
using System.Data.Common;
using Farm.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Farm.Web.Api.Infrastructure;

/// <summary>
/// Adds the toolhead spool-binding provenance column (issue #3952) to legacy SQLite databases
/// managed with EnsureCreated. Existing rows keep a NULL source and are never backfilled.
/// </summary>
internal static class SqliteToolheadSpoolSourceSchemaUpgrade
{
    /// <summary>Applies the idempotent SQLite-only upgrade in one transaction.</summary>
    internal static async Task ApplyAsync(AppDbContext db, ILogger logger, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(logger);

        if (!string.Equals(
                db.Database.ProviderName,
                "Microsoft.EntityFrameworkCore.Sqlite",
                StringComparison.Ordinal))
        {
            return;
        }

        DbConnection connection = db.Database.GetDbConnection();
        bool closeConnection = connection.State != ConnectionState.Open;
        if (closeConnection)
        {
            await connection.OpenAsync(ct);
        }

        await using DbTransaction transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            if (await TableExistsAsync(connection, transaction, ct)
                && !await ColumnExistsAsync(connection, transaction, ct))
            {
                await using DbCommand command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    "ALTER TABLE \"Toolheads\" ADD COLUMN \"CurrentSpoolSource\" TEXT NULL;";
                _ = await command.ExecuteNonQueryAsync(ct);
            }

            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
        finally
        {
            if (closeConnection)
            {
                await connection.CloseAsync();
            }
        }

        logger.LogInformation(
            "[Startup]   ✓ Applied idempotent SQLite toolhead spool-source schema upgrades");
    }

    private static async Task<bool> TableExistsAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken ct)
    {
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'Toolheads' LIMIT 1;";
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<bool> ColumnExistsAsync(
        DbConnection connection,
        DbTransaction transaction,
        CancellationToken ct)
    {
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT 1 FROM pragma_table_info('Toolheads') WHERE name = 'CurrentSpoolSource' LIMIT 1;";
        return await command.ExecuteScalarAsync(ct) is not null;
    }
}
