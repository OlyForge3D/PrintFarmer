using Farm.Infrastructure.Data;
using Farm.Web.Api.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Web.Api.Tests.Infrastructure;

public sealed class SqliteToolheadSpoolSourceSchemaUpgradeTests
{
    [Fact]
    public async Task LegacySchema_AddsNullableSourceWithoutBackfillingExistingBindings()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();
        await using AppDbContext db = new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TABLE Toolheads (Id TEXT NOT NULL PRIMARY KEY, CurrentSpoolId INTEGER NULL, CurrentMaterial TEXT NULL);");
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO Toolheads (Id, CurrentSpoolId, CurrentMaterial) VALUES ('t0', 7, 'PLA');");

        await SqliteToolheadSpoolSourceSchemaUpgrade.ApplyAsync(db, NullLogger.Instance);
        await SqliteToolheadSpoolSourceSchemaUpgrade.ApplyAsync(db, NullLogger.Instance);

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM pragma_table_info('Toolheads') WHERE name = 'CurrentSpoolSource' AND \"notnull\" = 0;";
        (await command.ExecuteScalarAsync()).Should().Be(1L);
        command.CommandText =
            "SELECT CurrentSpoolId, CurrentMaterial, CurrentSpoolSource IS NULL FROM Toolheads WHERE Id = 't0';";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt64(0).Should().Be(7);
        reader.GetString(1).Should().Be("PLA");
        reader.GetInt64(2).Should().Be(1);
    }

    [Fact]
    public async Task MissingToolheadsTable_IsNoOp()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();
        await using AppDbContext db = new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);

        await SqliteToolheadSpoolSourceSchemaUpgrade.ApplyAsync(db, NullLogger.Instance);

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'Toolheads';";
        (await command.ExecuteScalarAsync()).Should().Be(0L);
    }
}
