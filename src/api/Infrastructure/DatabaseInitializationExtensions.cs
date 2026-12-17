using System.Data.Common;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Data.Migrations;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Startup;
using Farm.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;

namespace Farm.Web.Api.Infrastructure;

internal enum DatabaseInitializationOutcome
{
    Ready,
    ReferenceDataSeedingFailed,
}

public static class DatabaseInitializationExtensions
{
    /// <summary>
    /// Initializes and seeds the database during application startup.
    /// Ensures schema exists before any services query the database.
    /// Enforces timeouts to prevent hanging containers during startup.
    /// </summary>
    /// <param name="app">The web application instance.</param>
    /// <param name="logger">The unified logging service for diagnostic output.</param>
    /// <param name="db">The application database context.</param>
    /// <param name="dbInitializer">The database initializer service for seeding data.</param>
    /// <param name="startupStatus">The startup status tracker to mark application readiness.</param>
    internal static async Task<DatabaseInitializationOutcome> InitializeDatabaseAsync(
        this WebApplication app,
        ILogger logger,
        AppDbContext db,
        IDatabaseInitializer dbInitializer,
        IStartupStatus startupStatus)
    {
        // Get startup timeout from environment (default: 120 seconds)
        TimeSpan dbStartupTimeout = TimeSpan.FromSeconds(
            int.TryParse(Environment.GetEnvironmentVariable("DB_STARTUP_TIMEOUT"), out int timeoutSec) ? timeoutSec : 120);

        try
        {
            using CancellationTokenSource startupCts = new CancellationTokenSource(dbStartupTimeout);

            // STEP 1: Ensure database schema exists FIRST (before any services query it)
            logger.LogInformation("[Startup] Step 1/3: Creating/verifying database schema (timeout: {Timeout}s)...", dbStartupTimeout.TotalSeconds.ToString());

            try
            {
                await PrepareLegacySqliteSchemaAsync(db, logger, startupCts.Token);

                _ = await ProviderAwareMigrationRunner.MigrateAsync(
                    db,
                    DatabaseMigrationTarget.Core,
                    logger,
                    startupCts.Token);
                startupStatus.MarkDatabaseSchemaReady();
            }
            catch (OperationCanceledException)
            {
                logger.LogError("[Startup] FATAL: Schema operation exceeded timeout ({Timeout}s). API will not start.", dbStartupTimeout.TotalSeconds.ToString());
                throw;
            }

            // STEP 2: Optionally skip the heavy initialization/seeding for test runners
            // that pre-seed the database (see tests SharedSqliteFixture). When
            // TEST_SKIP_STARTUP_DB_INIT=true is set we assume a test fixture has
            // already provisioned schema and seed data and skip this step to avoid
            // races with migrations or provider-specific locking.
            bool skipStartupInit = string.Equals(Environment.GetEnvironmentVariable("TEST_SKIP_STARTUP_DB_INIT"), "true", StringComparison.OrdinalIgnoreCase);
            if (skipStartupInit)
            {
                logger.LogInformation("[Startup] Step 2/3: Skipping database initialization (TEST_SKIP_STARTUP_DB_INIT=true)");
            }
            else
            {
                // Determine DB provider for initialization. Avoid resolving ISettingsService here because
                // its constructor may access DB tables (AppSettings) which don't exist yet. Prefer environment
                // configuration for startup initialization. Tests and containers set DB_PROVIDER env var.
                string provider = Environment.GetEnvironmentVariable("DB_PROVIDER") ?? "sqlite";
                int retryCount = int.TryParse(Environment.GetEnvironmentVariable("DB_CONNECTION_RETRY_COUNT"), out int rc) ? rc : 3;
                int retryDelay = int.TryParse(Environment.GetEnvironmentVariable("DB_CONNECTION_RETRY_DELAY"), out int rd) ? rd : 2;

                logger.LogInformation("[Startup] Step 2/3: Seeding reference data (provider: {Provider})...", provider);

                // Small verification: for SQLite-backed test databases EnsureCreated may
                // return before other connections observe the created schema. Poll
                // sqlite_master briefly to make sure core domain tables exist before
                // invoking the initializer which will run seeding queries.
                try
                {
                    string providerName = db.Database.ProviderName ?? string.Empty;
                    if (providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase))
                    {
                        DbConnection conn = db.Database.GetDbConnection();
                        await conn.OpenAsync(startupCts.Token);
                        try
                        {
                            string[] required = new[] { "Manufacturers", "FilamentTypes", "SystemLogs" };
                            int attempts = 0;
                            const int maxAttempts = 10;
                            const int delayMs = 200;
                            bool allPresent = false;
                            while (attempts < maxAttempts)
                            {
                                using DbCommand cmd = conn.CreateCommand();
                                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name IN ('Manufacturers','FilamentTypes','SystemLogs')";
                                List<string> found = [];
                                using DbDataReader reader = await cmd.ExecuteReaderAsync();
                                while (await reader.ReadAsync())
                                {
                                    found.Add(reader.GetString(0));
                                }

                                if (Array.TrueForAll(required, r => found.Contains(r)))
                                {
                                    allPresent = true;
                                    break;
                                }

                                attempts++;
                                await Task.Delay(delayMs, startupCts.Token);
                            }

                            if (!allPresent)
                            {
                                logger.LogWarning("[Startup] Core tables did not appear within the short wait window. Seeding will proceed but may retry on missing-table errors.");
                            }
                            else
                            {
                                logger.LogInformation("[Startup]   ✓ Core tables detected before seeding");
                            }
                        }
                        finally
                        {
                            await conn.CloseAsync();
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "[Startup] Short verification of core tables failed (non-fatal)");
                }

                // STEP 2B: Run initialization and seeding with retry logic
                try
                {
                    await dbInitializer.InitializeAsync(provider, retryCount, retryDelay);
                    logger.LogInformation("[Startup]   ✓ Reference data seeded successfully");
                }
                catch (OperationCanceledException)
                {
                    logger.LogError("[Startup] FATAL: Seeding exceeded timeout ({Timeout}s). API will not start.", dbStartupTimeout.TotalSeconds.ToString());
                    throw;
                }
                catch (Exception seedingException)
                {
                    logger.LogWarning(
                        seedingException,
                        "[Startup] Database seeding failed (non-fatal)");
                    return DatabaseInitializationOutcome.ReferenceDataSeedingFailed;
                }

                // Diagnostic: ensure key domain tables exist before proceeding
                try
                {
                    // Only run SQLite-specific diagnostics when the provider is SQLite. Previously
                    // this block unconditionally executed a SELECT against sqlite_master which
                    // caused errors on other providers (for example Postgres). Use both the
                    // EF provider name and the DB_PROVIDER env var as signals to be robust
                    // in a variety of deployment/test setups.
                    string providerName = db.Database.ProviderName ?? string.Empty;
                    string envProvider = Environment.GetEnvironmentVariable("DB_PROVIDER") ?? string.Empty;
                    if (providerName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) ||
                        envProvider.Equals("sqlite", StringComparison.OrdinalIgnoreCase))
                    {
                        DbConnection conn = db.Database.GetDbConnection();
                        await conn.OpenAsync(startupCts.Token);
                        try
                        {
                            using DbCommand cmd = conn.CreateCommand();
                            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name IN ('Manufacturers','FilamentTypes','SystemLogs')";
                            List<string> tables = [];
                            using DbDataReader reader = await cmd.ExecuteReaderAsync();
                            while (await reader.ReadAsync())
                            {
                                tables.Add(reader.GetString(0));
                            }

                            if (!tables.Contains("Manufacturers") || !tables.Contains("FilamentTypes"))
                            {
                                logger.LogWarning("[Startup] Core domain tables not present yet: {Tables}. Will proceed but this may indicate a seeding issue. TablesFound={TablesFound}", string.Join(',', tables), tables.Count);
                            }
                        }
                        finally
                        {
                            await conn.CloseAsync();
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception diagEx)
                {
                    logger.LogDebug(diagEx, "[Startup] Post-seed diagnostics check for core tables failed (non-fatal)");
                }
            }

            // STEP 3: Initialize application settings from environment variables
            logger.LogInformation("[Startup] Step 3/3: Initializing application settings...");
            try
            {
                // Create a scope to resolve scoped services (SettingsService depends on AppDbContext which is scoped)
                using IServiceScope settingsScope = app.Services.CreateScope();
                ISettingsInitializationService settingsInit = settingsScope.ServiceProvider.GetRequiredService<ISettingsInitializationService>();
                settingsInit.InitializeFromEnvironment<SpoolmanSettings>();
                settingsInit.InitializeFromEnvironment<NetworkDiscoverySettings>();
                settingsInit.InitializeFromEnvironment<Go2RtcSettings>();
                logger.LogInformation("[Startup]   ✓ Settings initialized from environment");
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[Startup]   ⚠ Settings initialization failed (non-fatal)");
            }

            // STEP 4: Mark application as ready
            startupStatus.MarkReady();

            logger.LogInformation("[Startup] ✓ Database initialization complete - application ready to serve requests");
            return DatabaseInitializationOutcome.Ready;
        }
        catch (OperationCanceledException ex)
        {
            logger.LogError(ex, "[Startup] FATAL: Database startup sequence exceeded timeout ({Timeout}s). API will not start.", Environment.GetEnvironmentVariable("DB_STARTUP_TIMEOUT") ?? "120");
            await Console.Error.WriteAsync($"[Startup] FATAL: Database startup timeout. Last error: {ex.Message}\n");
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[Startup] FATAL: Database initialization failed: {Message}", ex.Message);
            await Console.Error.WriteAsync($"[Startup] FATAL: Database initialization failed: {ex.Message}\n{ex.StackTrace}");
            throw; // Fail fast for container restart
        }
    }

    /// <summary>
    /// Upgrades a legacy SQLite EnsureCreated schema so the migration runner can adopt it.
    /// Must run before every migration entry point, including headless CLI commands.
    /// </summary>
    internal static async Task PrepareLegacySqliteSchemaAsync(
        AppDbContext db,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        bool isSqlite = (db.Database.ProviderName ?? string.Empty)
            .Contains("Sqlite", StringComparison.OrdinalIgnoreCase);
        if (!isSqlite || !await HasLegacySqliteSchemaAsync(db, cancellationToken))
        {
            return;
        }

        await SqliteNativePushSchemaUpgrade.ApplyAsync(db, logger, cancellationToken);
        await SqliteMutationWatermarkSchemaUpgrade.ApplyAsync(db, logger, cancellationToken);
        await SqlitePrinterMonitoringSchemaUpgrade.ApplyAsync(db, logger, cancellationToken);
        await SqliteToolheadSpoolSourceSchemaUpgrade.ApplyAsync(db, logger, cancellationToken);
    }

    private static async Task<bool> HasLegacySqliteSchemaAsync(
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        DbConnection connection = db.Database.GetDbConnection();
        bool closeConnection = connection.State != System.Data.ConnectionState.Open;
        if (closeConnection)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            await using DbCommand command = connection.CreateCommand();
            command.CommandText =
                "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'Printers') "
                + "AND NOT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = '__EFMigrationsHistory');";
            object? result = await command.ExecuteScalarAsync(cancellationToken);
            return result is long value && value != 0;
        }
        finally
        {
            if (closeConnection)
            {
                await connection.CloseAsync();
            }
        }
    }
}
