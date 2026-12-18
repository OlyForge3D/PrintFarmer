using Farm.Infrastructure.Data;
using Farm.Infrastructure.Data.Migrations;
using Farm.Infrastructure.Domain;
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
    public async Task HeadlessPreparation_AdoptsPreUpgradeSchemaAndKeepsBindingUnknown()
    {
        await using SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();
        await using AppDbContext db = new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection, sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")).Options);
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        _ = await db.Database.EnsureCreatedAsync();
        Guid toolheadId = Guid.NewGuid();
        db.Toolheads.Add(new Toolhead
        {
            Id = toolheadId,
            PrinterId = Guid.NewGuid(),
            Name = "Extruder 1",
            CurrentSpoolId = 7,
            CurrentMaterial = "PLA",
        });
        _ = await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Toolheads\" DROP COLUMN \"CurrentSpoolSource\";");

        // Same sequence as the headless CLI path (--list-users / --create-admin).
        await DatabaseInitializationExtensions.PrepareLegacySqliteSchemaAsync(db, NullLogger.Instance, CancellationToken.None);
        _ = await ProviderAwareMigrationRunner.MigrateAsync(db, DatabaseMigrationTarget.Core, NullLogger.Instance);

        Toolhead adopted = await db.Toolheads.AsNoTracking().SingleAsync(t => t.Id == toolheadId);
        adopted.CurrentSpoolId.Should().Be(7);
        adopted.CurrentMaterial.Should().Be("PLA");
        adopted.CurrentSpoolSource.Should().BeNull();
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
