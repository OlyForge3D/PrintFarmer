using System.Diagnostics;
using Farm.Backend.Plugin.Core;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Data.Interceptors;
using Farm.Infrastructure.Network;
using Farm.Infrastructure.Security;
using Farm.Infrastructure.Services;
using Farm.Infrastructure.Services.Authentication;
using Farm.Infrastructure.Services.DataManagement;
using Farm.Infrastructure.Services.Discovery;
using Farm.Infrastructure.Services.Email;
using Farm.Infrastructure.Services.FileManagement;
using Farm.Infrastructure.Services.FolderManagement;
using Farm.Infrastructure.Services.Gcode;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Models;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Quota;
using Farm.Infrastructure.Services.RateLimiting;
using Farm.Infrastructure.Services.Thumbnails;
using Farm.Infrastructure.Settings;
using Farm.Infrastructure.Telemetry;
using Farm.Modules.Printers.Services.Discovery;
using Farm.Web.Api.Extensions;
using Farm.Web.Api.Services.SlicerHost;
using Farm.Web.Api.Services.Startup;
using Farm.Web.Api.Services.StorageManagement;
using Fido2NetLib;
using Microsoft.EntityFrameworkCore;

namespace Farm.Web.Api.Infrastructure;

/// <summary>
/// Consolidated service registration extensions for the PrintFarmer API.
/// All service registrations are organized by functional area.
/// </summary>
public static class ServiceCollectionExtensions
{
    #region Database

    public static IServiceCollection AddPrintFarmerDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        DatabaseProviderConfiguration dbConfig = DatabaseProviderConfiguration.FromConfiguration(configuration);

        // Repository loads decrypt printer credentials in place on tracked entities, so any save
        // that bypasses AppUnitOfWork would otherwise persist plaintext. The interceptor encrypts
        // modified printer secrets on every SaveChanges, whatever the caller.
        _ = services.AddSingleton<SensitiveDataEncryptionInterceptor>();

        // Register telemetry interceptor for automatic database operation metrics
        _ = services.AddSingleton<TelemetrySaveChangesInterceptor>();

        // Register DbContext with scoped lifetime (default)
        _ = services.AddDbContext<AppDbContext>((sp, options) =>
        {
            ConfigureAppDbProvider(options, dbConfig);
            options.AddInterceptors(
                sp.GetRequiredService<SensitiveDataEncryptionInterceptor>(),
                sp.GetRequiredService<TelemetrySaveChangesInterceptor>());
        });

        // Register a factory that shares the same configuration as AddDbContext.
        // Use Scoped lifetime to match the scoped DbContextOptions registered by AddDbContext.
        _ = services.AddDbContextFactory<AppDbContext>(
            (sp, options) =>
            {
                ConfigureAppDbProvider(options, dbConfig);
                options.AddInterceptors(
                    sp.GetRequiredService<SensitiveDataEncryptionInterceptor>(),
                    sp.GetRequiredService<TelemetrySaveChangesInterceptor>());
            },
            ServiceLifetime.Scoped);

        return services;
    }

    /// <summary>
    /// Configures the EF Core provider for <see cref="AppDbContext"/> using the resolved
    /// <paramref name="dbConfig"/>. Uses API-specific migration assembly names.
    /// </summary>
    private static void ConfigureAppDbProvider(DbContextOptionsBuilder options, DatabaseProviderConfiguration dbConfig)
    {
        if (dbConfig.IsSqlServer)
        {
            _ = options.UseSqlServer(dbConfig.ConnectionString, x => x.MigrationsAssembly("Farm.Migrations.SqlServer"));
        }
        else if (dbConfig.IsPostgres)
        {
            _ = options.UseNpgsql(dbConfig.ConnectionString, x => x.MigrationsAssembly("Farm.Migrations.PostgreSQL"));
        }
        else
        {
            _ = options.UseSqlite(
                dbConfig.ConnectionString,
                x => x.MigrationsAssembly("Farm.Migrations.Sqlite"));
        }
    }

    #endregion

    #region Settings

    public static IServiceCollection AddPrintFarmerSettings(this IServiceCollection services)
    {
        // Register configuration-bound system settings (no DB access required)
        // Bind DatabaseSettings from configuration section name defined on the type
        try
        {
            // Use the SectionName constant if present
            _ = services.Configure<DatabaseSettings>(s => { });
        }
        catch
        {
        }

        // Register a lightweight provider for system settings that reads from IConfiguration
        _ = services.AddSingleton<ISystemSettingsProvider, ConfigurationSystemSettingsProvider>();

        // SettingsService registration moved to after repositories (requires IAppSettingsRepository)
        // See Repositories section below

        // Settings initialization from environment variables (scoped to match ISettingsService)
        // Register settings initialization via its interface
        _ = services.AddScoped<ISettingsInitializationService, SettingsInitializationService>();

        return services;
    }

    #endregion

    #region Main Services Entry Point

    /// <summary>
    /// Registers all PrintFarmer services. This is the main entry point for service registration.
    /// </summary>
    /// <param name="services">The service collection to add services to.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <param name="environment">The host environment.</param>
    public static IServiceCollection AddPrintFarmerServices(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        _ = environment;

        // Check if background services should be disabled (for testing)
        bool disableBackgroundServices = ShouldDisableBackgroundServices(configuration);

        // Register services by category
        RegisterCoreInfrastructure(services);
        RegisterRepositories(services);
        RegisterSettingsService(services);  // Must be after RegisterRepositories (depends on IAppSettingsRepository)
        RegisterTelemetryAndLogging(services);
        RegisterCachingServices(services);
        RegisterAuthenticationServices(services);
        RegisterPasskeyServices(services, configuration);
        RegisterEmailServices(services);
        RegisterRateLimitingServices(services);
        RegisterCatalogServices(services);

        // Cost tracking
        _ = services.AddScoped<Farm.Infrastructure.Services.Cost.IFilamentCostProvider, Farm.Infrastructure.Services.Cost.SpoolmanFilamentCostProvider>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Cost.IJobCostCalculationService, Farm.Infrastructure.Services.Cost.JobCostCalculationService>();

        // Statistics services (depends on database)
        _ = services.AddScoped<Farm.Infrastructure.Services.Statistics.IStatisticsService, Farm.Infrastructure.Services.Statistics.StatisticsService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Statistics.IReportExportService, Farm.Infrastructure.Services.Statistics.ReportExportService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Statistics.ICorrelationAnalyticsService, Farm.Infrastructure.Services.Statistics.CorrelationAnalyticsService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Statistics.IPredictiveAnalyticsService, Farm.Infrastructure.Services.Statistics.PredictiveAnalyticsService>();

        // Print job queue services (API-owned, not slicer-module)
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.IQueueDataService, Farm.Infrastructure.Services.Queue.QueueDataService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.IJobQueueService, Farm.Infrastructure.Services.Queue.JobQueueService>();

        // Dispatch scoring engine and service
        _ = services.AddSingleton<Farm.Infrastructure.Services.Queue.Dispatch.DispatchConcurrencyCoordinator>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.Dispatch.IDispatchScorer, Farm.Infrastructure.Services.Queue.Dispatch.DispatchScorer>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.Dispatch.IJobCompatibilitySummarizer, Farm.Infrastructure.Services.Queue.Dispatch.DispatchScorer>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.Dispatch.IBedClearConfirmedDispatchScorer, Farm.Infrastructure.Services.Queue.Dispatch.DispatchScorer>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.Dispatch.IJobDispatchService, Farm.Infrastructure.Services.Queue.Dispatch.JobDispatchService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.Dispatch.IBatchDispatchService, Farm.Infrastructure.Services.Queue.Dispatch.BatchDispatchService>();

        // Issue #900: Durable dispatch claim and bed-clear acknowledgement services.
        // IDispatchClaimService is the single shared atomic claim path used by every start path.
        // IDbOutboxSequenceAllocator is a scoped DB-backed cross-process monotonic allocator:
        // it increments the OutboxSequenceState counter row in the same transaction as each
        // outbox event write, ensuring no two API instances can produce the same sequence value.
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.IDbOutboxSequenceAllocator, Farm.Infrastructure.Services.Queue.DbOutboxSequenceAllocator>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.IQueuePositionAllocator, Farm.Infrastructure.Services.Queue.QueuePositionAllocator>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.IStoredGcodeIntegrityVerifier, Farm.Infrastructure.Services.Queue.StoredGcodeIntegrityVerifier>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.IQueueResourceAuthorizationService, Farm.Infrastructure.Services.Queue.QueueResourceAuthorizationService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.IPrinterPhysicalActuationService, Farm.Infrastructure.Services.Queue.PrinterPhysicalActuationService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.OperatorPrintControlService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.Dispatch.IDispatchClaimService, Farm.Infrastructure.Services.Queue.Dispatch.DispatchClaimService>();

        // Issue #2859: operator escape hatch for indeterminate pre-start claims and its
        // versioned, validated escalation policy (escalation never releases a claim).
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.Dispatch.IDispatchRecoveryService, Farm.Infrastructure.Services.Queue.Dispatch.DispatchRecoveryService>();
        _ = services.AddOptions<Farm.Infrastructure.Services.Queue.Dispatch.DispatchEscalationOptions>()
            .Bind(configuration.GetSection(Farm.Infrastructure.Services.Queue.Dispatch.DispatchEscalationOptions.SectionName))
            .ValidateOnStart();
        _ = services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<Farm.Infrastructure.Services.Queue.Dispatch.DispatchEscalationOptions>, Farm.Infrastructure.Services.Queue.Dispatch.DispatchEscalationOptionsValidator>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Queue.IBedClearAcknowledgementService, Farm.Infrastructure.Services.Queue.BedClearAcknowledgementService>();

        // #1731: direct membership-change SignalR hint, wired into printer-group/printer/user mutations.
        // Singleton: its only dependencies are IHubContext<PrinterHub> and ILogger, both
        // singleton-safe, and QueueOutboxPublisherService (a singleton-lifetime
        // BackgroundService) also needs to inject it directly without opening its own scope.
        _ = services.AddSingleton<Farm.Infrastructure.Services.Queue.IQueueSubscriptionMembershipNotifier, Farm.Infrastructure.Services.Queue.QueueSubscriptionMembershipNotifier>();

        // Material equivalence clusters
        _ = services.AddScoped<Farm.Infrastructure.Services.MaterialClusters.IMaterialClusterService, Farm.Infrastructure.Services.MaterialClusters.MaterialClusterService>();

        // Printer group service
        _ = services.AddScoped<Farm.Infrastructure.Services.PrinterGroups.IPrinterGroupService, Farm.Infrastructure.Services.PrinterGroups.PrinterGroupService>();

        // Bed type service
        _ = services.AddScoped<Farm.Infrastructure.Services.BedTypes.IBedTypeService, Farm.Infrastructure.Services.BedTypes.BedTypeService>();

        // Custom field service
        _ = services.AddScoped<Farm.Infrastructure.Services.CustomFields.ICustomFieldService, Farm.Infrastructure.Services.CustomFields.CustomFieldService>();

        // Farm settings service (consolidates farm-wide config access)
        _ = services.AddScoped<Farm.Infrastructure.Services.IFarmSettingsService, Farm.Infrastructure.Services.FarmSettingsService>();

        // Optional barcode scan diagnostics
        _ = services.AddScoped<IBarcodeScanLogService, Farm.Infrastructure.Services.Spoolman.BarcodeScanLogService>();
        _ = services.AddScoped<IScanCodeAliasService, Farm.Infrastructure.Services.Spoolman.ScanCodeAliasService>();

        // Auto-dispatch trigger (singleton event bus between scoped services and background service)
        var autoDispatchTrigger = new Farm.Infrastructure.Services.Queue.Dispatch.AutoDispatchTrigger();
        _ = services.AddSingleton(autoDispatchTrigger);
        _ = services.AddSingleton<Farm.Infrastructure.Services.Queue.Dispatch.IAutoDispatchTrigger>(autoDispatchTrigger);

        _ = services.Configure<Farm.Infrastructure.Settings.BackendTimeoutSettings>(configuration.GetSection(Farm.Infrastructure.Settings.BackendTimeoutSettings.SectionName));
        _ = services.Configure<Farm.Infrastructure.Settings.ObicoSettings>(configuration.GetSection(Farm.Infrastructure.Settings.ObicoSettings.SectionName));
        _ = services.Configure<Farm.Infrastructure.Settings.PrintGuardShadowSettings>(configuration.GetSection(Farm.Infrastructure.Settings.PrintGuardShadowSettings.SectionName));
        _ = services.AddScoped<PrintGuardConfiguration>();
        _ = services.AddScoped(sp => sp.GetRequiredService<PrintGuardConfiguration>().Effective());
        RegisterBackendClientPlugins(services, configuration);  // Register backend client plugins FIRST - they register HTTP clients
        RegisterHttpClients(services);
        RegisterPrinterServices(services);  // Then register printer services that depend on HTTP clients
        RegisterModelAndGcodeServices(services);
        RegisterSetupAndSchemaServices(services);
        RegisterBackgroundServices(services, disableBackgroundServices);

        // SmartPlug providers are now registered by Farm.Modules.SmartPlug's
        // SmartPlugApiModule (issue #2036, epic #2019).
        return services;
    }

    #endregion

    #region Core Infrastructure

    private static void RegisterCoreInfrastructure(IServiceCollection services)
    {
        // Database initialization
        _ = services.AddScoped<DatabaseInitializer>();
        _ = services.AddScoped<IDatabaseInitializer, DatabaseInitializer>();

        // YAML seed data services
        _ = services.AddScoped<IYamlSeedDataReader, YamlSeedDataReader>();
        _ = services.AddScoped<IDataSeedService, DataSeedService>();
        _ = services.AddScoped<IDataExportService, DataExportService>();
        _ = services.AddScoped<IDataImportService, DataImportService>();

        // Catalog update detection service
        _ = services.AddScoped<ICatalogUpdateService, CatalogUpdateService>();
        _ = services.AddHttpClient("CatalogUpdate", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("PrintFarmer/1.0");
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        // Network URL rewriting (stateless, safe as Singleton)
        _ = services.AddSingleton<INetworkUrlRewriteService, NetworkUrlRewriteService>();

        // Circuit breaker for resilient external calls
        _ = services.AddSingleton<ICircuitBreakerService, CircuitBreakerService>();

        // Application path provider abstraction (bridges ASP.NET Core to Infrastructure layer)
        _ = services.AddSingleton<Farm.Infrastructure.Services.StorageManagement.IApplicationPathProvider, AspNetCorePathProvider>();

        // Storage path service for multi-deployment support (Docker and Kubernetes)
        // Now registered from Infrastructure layer with abstracted path provider
        _ = services.AddSingleton<Farm.Infrastructure.Services.StorageManagement.IStoragePathService, Farm.Infrastructure.Services.StorageManagement.StoragePathService>();

        // File Management Services
        _ = services.AddScoped<IFileManagementService, FileManagementService>();
        _ = services.AddScoped<IFileIntegrityService, FileIntegrityService>();
        _ = services.AddScoped<IChunkedUploadService, ChunkedUploadService>();
        _ = services.AddSingleton<Farm.Infrastructure.Services.Gcode.IGcodeThumbnailExtractorService, GcodeThumbnailExtractorService>();

        // File system abstraction (pure wrapper around static File/Directory APIs)
        _ = services.AddSingleton<Farm.Infrastructure.IO.IFileSystem, Farm.Infrastructure.IO.SystemFileSystem>();

        // Startup status tracking
        _ = services.AddSingleton<Farm.Infrastructure.Services.Startup.IStartupStatus, Farm.Infrastructure.Services.Startup.StartupStatus>();

        // Discovery progress cache for real-time updates
        _ = services.AddSingleton<IDiscoveryProgressCache, DiscoveryProgressCache>();
        _ = services.AddSingleton<IDiscoverySessionRegistry, DiscoverySessionRegistry>();
        _ = services.AddSingleton<DiscoveryServiceAuthenticator>();
        _ = services.AddSingleton<SlicerHostServiceAuthenticator>();

        // Discovery proxy service for streaming discovery with SignalR progress updates
        _ = services.AddScoped<Farm.Infrastructure.Services.Discovery.IDiscoveryProxyService, DiscoveryProxyService>();
    }

    #endregion

    #region Repositories

    private static void RegisterRepositories(IServiceCollection services)
    {
        // Core repositories (non-coordinated)
        _ = services.AddScoped<Farm.Infrastructure.Repositories.Catalog.ICatalogRepository, Farm.Infrastructure.Repositories.Catalog.EfCatalogRepository>();
        _ = services.AddScoped<Farm.Infrastructure.Repositories.Users.IUsersRepository, Farm.Infrastructure.Repositories.Users.EfUsersRepository>();
        _ = services.AddScoped<Farm.Infrastructure.Repositories.SystemLogs.ISystemLogRepository, Farm.Infrastructure.Repositories.SystemLogs.EfSystemLogRepository>();
        _ = services.AddScoped<Farm.Infrastructure.Repositories.Roles.IRolesRepository, Farm.Infrastructure.Repositories.Roles.EfRolesRepository>();

        // Unit of Work pattern: coordinates access to the gcode, folder, printer and location repositories
        // with a shared DbContext. This prevents FK constraint violations and ensures atomic transactions
        // across coordinated operations:
        // - Gcode + Folders: Gcode files organized in folder hierarchy
        // - Model3dFiles + Folders: 3D models organized in folder hierarchy
        // - Locations + Printers: Printers located at specific facilities
        _ = services.AddScoped<Farm.Infrastructure.Repositories.UnitOfWork.IUnitOfWork, Farm.Infrastructure.Repositories.UnitOfWork.AppUnitOfWork>();

        // Individual repository registrations (for backward compatibility with existing code)
        // These are resolved through IUnitOfWork for coordinated operations
        _ = services.AddScoped(sp => sp.GetRequiredService<Farm.Infrastructure.Repositories.UnitOfWork.IUnitOfWork>().GcodeFiles);
        _ = services.AddScoped(sp => sp.GetRequiredService<Farm.Infrastructure.Repositories.UnitOfWork.IUnitOfWork>().Printers);
        _ = services.AddScoped(sp => sp.GetRequiredService<Farm.Infrastructure.Repositories.UnitOfWork.IUnitOfWork>().Folders);
        _ = services.AddScoped(sp => sp.GetRequiredService<Farm.Infrastructure.Repositories.UnitOfWork.IUnitOfWork>().Locations);

        // Tag repositories
        _ = services.AddScoped<Farm.Infrastructure.Repositories.Tags.ITagRepository, Farm.Infrastructure.Repositories.Tags.EfTagRepository>();

        // Model collection repository
        _ = services.AddScoped<Farm.Infrastructure.Repositories.Collections.IModelCollectionRepository, Farm.Infrastructure.Repositories.Collections.EfModelCollectionRepository>();

        // Library sync journal (change journal + tombstones, issue #844)
        _ = services.AddScoped<Farm.Infrastructure.Services.Sync.ILibrarySyncJournal, Farm.Infrastructure.Services.Sync.LibrarySyncJournal>();

        // Queue repositories
        _ = services.AddScoped<Farm.Infrastructure.Repositories.Queue.IQueueRepository, Farm.Infrastructure.Repositories.Queue.EfQueueRepository>();

        // Print approval repository
        _ = services.AddScoped<Farm.Infrastructure.Repositories.PrintJobs.IPrintApprovalRepository, Farm.Infrastructure.Repositories.PrintJobs.EfPrintApprovalRepository>();

        // Filament repository
        _ = services.AddScoped<Farm.Infrastructure.Repositories.Filament.IFilamentTypeRepository, Farm.Infrastructure.Repositories.Filament.FilamentTypeRepository>();

        // Password policy repository
        _ = services.AddScoped<Farm.Infrastructure.Repositories.PasswordPolicy.IPasswordPolicyRepository, Farm.Infrastructure.Repositories.PasswordPolicy.PasswordPolicyRepository>();

        // Schema health repository
        _ = services.AddScoped<Farm.Infrastructure.Repositories.SchemaHealth.ISchemaHealthRepository, Farm.Infrastructure.Repositories.SchemaHealth.SchemaHealthRepository>();

        // Slicer repositories are registered by AddSlicerModule() in Farm.Slicer.Module

        // Task repository
        _ = services.AddScoped<Farm.Infrastructure.Repositories.Tasks.IUserTaskRepository, Farm.Infrastructure.Repositories.Tasks.EfUserTaskRepository>();
        _ = services.AddSingleton<Farm.Infrastructure.Services.Mutations.IMutationWatermarkReader,
            Farm.Infrastructure.Services.Mutations.MutationWatermarkReader>();

        // Settings repository
        _ = services.AddScoped<Farm.Infrastructure.Repositories.Settings.IAppSettingsRepository, Farm.Infrastructure.Repositories.Settings.EfAppSettingsRepository>();

        // Gcode repository
        _ = services.AddScoped<Farm.Infrastructure.Repositories.Gcode.IGcodeRepository, Farm.Infrastructure.Repositories.Gcode.EfGcodeRepository>();

        // Authentication audit repository
        _ = services.AddScoped<Farm.Infrastructure.Repositories.Authentication.IAuthAuditLogRepository, Farm.Infrastructure.Repositories.Authentication.EfAuthAuditLogRepository>();

        // Webhook repository
        _ = services.AddScoped<Farm.Infrastructure.Repositories.Webhooks.IWebhookRepository, Farm.Infrastructure.Repositories.Webhooks.EfWebhookRepository>();

        // Printer group repository
        _ = services.AddScoped<Farm.Infrastructure.Repositories.PrinterGroups.IPrinterGroupRepository, Farm.Infrastructure.Repositories.PrinterGroups.EfPrinterGroupRepository>();
    }

    #endregion

    #region Settings Service (Depends on Repositories)

    private static void RegisterSettingsService(IServiceCollection services)
    {
        // Register SettingsService AFTER repositories - requires IAppSettingsRepository
        _ = services.AddScoped<ISettingsService, SettingsService>();

        // Operator feature gate (#725) - scoped so it observes DB updates on the next request.
        // Depends on IAppSettingsRepository (NOT ISettingsService) so that
        // (a) OperatorFeatures configuration/env values are never bound as the base value
        //     — only explicit-false can hard-disable — and
        // (b) DI activation is DB-independent: capability lookups never fail because the
        //     wider SettingsService constructor performs eager DB I/O.
        _ = services.AddScoped<Farm.Infrastructure.Services.OperatorFeatures.IOperatorFeatureGate,
            Farm.Infrastructure.Services.OperatorFeatures.OperatorFeatureGate>();
    }

    #endregion

    #region Telemetry and Logging

    private static void RegisterTelemetryAndLogging(IServiceCollection services)
    {
        ActivitySource activitySource = new("PrintFarmer.API");

        // Registered via factory delegate (not the instance overload) so the DI container
        // takes ownership and disposes this singleton at application shutdown.
        _ = services.AddSingleton(_ => activitySource);

        // Telemetry service (thread-safe, manages Meter/ActivitySource lifetimes)
        _ = services.AddSingleton<IPrintFarmerTelemetryService, PrintFarmerTelemetryService>();

        // Normalization event logger
        _ = services.AddScoped<Farm.Infrastructure.Normalization.INormalizationEventLogger, Farm.Infrastructure.Normalization.NormalizationEventLogger>();
    }

    #endregion

    #region Caching

    private static void RegisterCachingServices(IServiceCollection services)
    {
        _ = services.AddMemoryCache();
        _ = services.AddDistributedMemoryCache();
        _ = services.AddOptions<Farm.Infrastructure.Services.Catalog.Caching.CatalogCacheOptions>();
        _ = services.AddOptions<Farm.Infrastructure.Services.Printers.PrinterVersionCacheOptions>();

        // CatalogCache resolves scoped AppDbContext per-call, so it can be a Singleton
        _ = services.AddSingleton<Farm.Infrastructure.Services.Catalog.Caching.ICatalogCacheProvider, Farm.Infrastructure.Services.Catalog.Caching.CatalogCache>();
        _ = services.AddSingleton<Farm.Infrastructure.Services.Spoolman.ISpoolmanStatusCache, Farm.Infrastructure.Services.Spoolman.SpoolmanStatusCache>();

        _ = services.AddScoped<Farm.Infrastructure.Services.Printers.IPrinterVersionCache, Farm.Infrastructure.Services.Printers.PrinterVersionCache>();

        // Migration status for health checks
        _ = services.AddScoped<Farm.Infrastructure.Data.IMigrationStatusProvider, Farm.Infrastructure.Data.MigrationStatusProvider>();
    }

    #endregion

    #region Authentication and Security

    private static void RegisterAuthenticationServices(IServiceCollection services)
    {
        _ = services.AddScoped<Farm.Infrastructure.Services.Authentication.IPasswordHashingService, Farm.Infrastructure.Services.Authentication.PasswordHashingService>();
        _ = services.AddScoped<IAuthenticationService, Farm.Infrastructure.Services.Authentication.AuthenticationService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.PasswordPolicy.IPasswordPolicyService, Farm.Infrastructure.Services.PasswordPolicy.PasswordPolicyService>();
        _ = services.AddScoped<IAccountLockoutService, Farm.Infrastructure.Services.Authentication.AccountLockoutService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Authentication.IAuthAuditService, Farm.Infrastructure.Services.Authentication.AuthAuditService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Authentication.ILoginAuditService, Farm.Infrastructure.Services.Authentication.LoginAuditService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Authentication.ITokenRevocationService, Farm.Infrastructure.Services.Authentication.TokenRevocationService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Authentication.IRefreshTokenService, Farm.Infrastructure.Services.Authentication.RefreshTokenService>();

        // Shared fan-out for "a set of users' effective permissions just changed, kill their
        // live tokens" (#1454) -- used by both the role-permissions-changed path (#1471) and
        // the role-assignment-changed path so there is exactly one revocation code path.
        _ = services.AddScoped<Farm.Infrastructure.Services.Authentication.IEffectivePermissionsRevocationService, Farm.Infrastructure.Services.Authentication.EffectivePermissionsRevocationService>();

        // TokenRevocationCleanupService hosted service moved to Farm.Modules.Identity's
        // IApiModule registration (issue #2041).
        _ = services.AddScoped<Farm.Infrastructure.Services.Users.IUsersService, Farm.Infrastructure.Services.Users.UsersService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Authentication.IPasskeyService, Farm.Infrastructure.Services.Authentication.PasskeyService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Roles.IRoleManagementService, Farm.Infrastructure.Services.Roles.RoleManagementService>();
    }

    private static void RegisterPasskeyServices(IServiceCollection services, IConfiguration configuration)
    {
        _ = services.AddSingleton(new Fido2(CreateFido2Configuration(configuration)));
    }

    internal static Fido2Configuration CreateFido2Configuration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        string relyingPartyId = GetConfigurationValueOrDefault(configuration, "WebAuthn:RelyingPartyId", "localhost");
        string origin = GetConfigurationValueOrDefault(configuration, "WebAuthn:Origin", "http://localhost:3000");
        ValidateWebAuthnConfiguration(relyingPartyId, origin);

        return new Fido2Configuration
        {
            RPID = relyingPartyId,
            RPName = GetConfigurationValueOrDefault(configuration, "WebAuthn:RelyingPartyName", "PrintFarmer"),
            Origins = new HashSet<string>
            {
                origin,
            },
            TimestampDriftTolerance = 300_000,
        };
    }

    private static void ValidateWebAuthnConfiguration(string relyingPartyId, string origin)
    {
        if (Uri.CheckHostName(relyingPartyId) != UriHostNameType.Dns)
        {
            throw new InvalidOperationException("WebAuthn:RelyingPartyId must be a bare DNS hostname.");
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? originUri) ||
            !string.IsNullOrEmpty(originUri.UserInfo) ||
            originUri.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(originUri.Query) ||
            !string.IsNullOrEmpty(originUri.Fragment))
        {
            throw new InvalidOperationException("WebAuthn:Origin must be an absolute origin without user info, path, query, or fragment.");
        }

        bool isLoopbackOrigin = string.Equals(originUri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                                (System.Net.IPAddress.TryParse(originUri.Host, out System.Net.IPAddress? address) &&
                                 System.Net.IPAddress.IsLoopback(address));
        if (!string.Equals(originUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && !isLoopbackOrigin)
        {
            throw new InvalidOperationException("WebAuthn:Origin must use HTTPS unless it targets a loopback host.");
        }

        string originHost = originUri.Host;
        if (!string.Equals(originHost, relyingPartyId, StringComparison.OrdinalIgnoreCase) &&
            !originHost.EndsWith($".{relyingPartyId}", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("WebAuthn:Origin host must equal or be a subdomain of WebAuthn:RelyingPartyId.");
        }
    }

    private static string GetConfigurationValueOrDefault(
        IConfiguration configuration,
        string key,
        string defaultValue)
    {
        string? configuredValue = configuration[key];
        return string.IsNullOrWhiteSpace(configuredValue) ? defaultValue : configuredValue;
    }

    #endregion

    #region Email

    private static void RegisterEmailServices(IServiceCollection services)
    {
        _ = services.AddSingleton<IEmailTemplateRenderer, EmailTemplateRenderer>();
        _ = services.AddSingleton(sp =>
        {
            IConfiguration cfg = sp.GetRequiredService<IConfiguration>();
            EmailOptions opts = new EmailOptions();
            cfg.GetSection("Email").Bind(opts);
            return opts;
        });

        // Register HttpClient for Mailjet
        _ = services.AddHttpClient("Mailjet", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        });

        _ = services.AddScoped<IEmailService>(sp =>
        {
            ILoggerFactory loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            EmailOptions opts = sp.GetRequiredService<EmailOptions>();
            IEmailTemplateRenderer renderer = sp.GetRequiredService<IEmailTemplateRenderer>();
            IHttpClientFactory httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();

            bool useMailjet = opts.Enabled
                && string.Equals(opts.Provider, "mailjet", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(opts.Mailjet?.ApiKey);

            return useMailjet
                ? new MailjetEmailService(loggerFactory.CreateLogger<MailjetEmailService>(), opts, renderer, httpClientFactory)
                : new ConsoleEmailService(loggerFactory.CreateLogger<ConsoleEmailService>());
        });
    }

    #endregion

    #region Rate Limiting

    private static void RegisterRateLimitingServices(IServiceCollection services)
    {
        _ = services.AddSingleton(sp =>
        {
            IConfiguration cfg = sp.GetRequiredService<IConfiguration>();
            RateLimitOptions opts = new RateLimitOptions();
            cfg.GetSection("RateLimiting").Bind(opts);
            return opts;
        });
        _ = services.AddSingleton<Farm.Infrastructure.Services.RateLimiting.IRateLimitService, Farm.Infrastructure.Services.RateLimiting.InMemoryRateLimitService>();
    }

    #endregion

    #region Catalog

    private static void RegisterCatalogServices(IServiceCollection services)
    {
        // CatalogCache now directly implements ICatalogCacheProvider — no adapter needed

        // Register Infrastructure catalog service with cache abstraction
        _ = services.AddScoped<Farm.Infrastructure.Services.Catalog.ICatalogService, Farm.Infrastructure.Services.Catalog.CatalogService>();

        // Register API adapter that wraps Infrastructure service to work with request DTOs
        _ = services.AddScoped<Farm.Modules.Printers.Services.Catalog.ICatalogService, Farm.Modules.Printers.Services.Catalog.CatalogServiceAdapter>();

        _ = services.AddScoped<Farm.Infrastructure.Services.Filament.IFilamentTypeService, Farm.Infrastructure.Services.Filament.FilamentTypeService>();

        // SpoolmanDB community database service (GitHub Pages primary for temp ranges, Spoolman external fallback)
        _ = services.AddHttpClient<Farm.Infrastructure.Services.Spoolman.ISpoolmanDbService, Farm.Infrastructure.Services.Spoolman.SpoolmanDbService>();

        // Open Filament Database community service (static JSON on GitHub Pages)
        _ = services.AddHttpClient<Farm.Infrastructure.Services.OpenFilamentDb.IOpenFilamentDbService, Farm.Infrastructure.Services.OpenFilamentDb.OpenFilamentDbService>();
    }

    #endregion

    #region Printer Services

    private static void RegisterPrinterServices(IServiceCollection services)
    {
        // Register the backend client factory for unified access to all backend clients
        // The factory dynamically discovers clients from plugins via IBackendPluginRegistry
        // This eliminates the need to pass individual backend clients (Moon, Prusa, SDCP, OctoPrint)
        // to PrintersService, making it easier to add new backends without modifying the constructor
        // IMPORTANT: Must be SCOPED because backend clients (e.g., IMoonrakerClient) are scoped services
        _ = services.AddScoped<Farm.Infrastructure.Services.Printers.IBackendClientFactory>(provider =>
        {
            IServiceProvider serviceProvider = provider;
            IBackendPluginRegistry pluginRegistry = provider.GetRequiredService<Farm.Backend.Plugin.Core.IBackendPluginRegistry>();
            ILoggerFactory loggerFactory = provider.GetRequiredService<ILoggerFactory>();

            return new Farm.Infrastructure.Services.Printers.BackendClientFactory(serviceProvider, pluginRegistry, loggerFactory.CreateLogger<Farm.Infrastructure.Services.Printers.BackendClientFactory>());
        });

        // Register the backend capability factory for capability-aware client retrieval
        // This factory now integrates with the plugin registry for backend metadata
        // while maintaining backward compatibility with reflection-based detection
        // IMPORTANT: Must be SCOPED because it depends on IBackendClientFactory which is scoped
        _ = services.AddScoped<Farm.Infrastructure.Services.Printers.IBackendCapabilityFactory>(provider =>
        {
            IBackendClientFactory clientFactory = provider.GetRequiredService<Farm.Infrastructure.Services.Printers.IBackendClientFactory>();
            ILoggerFactory loggerFactory = provider.GetRequiredService<ILoggerFactory>();
            IBackendPluginRegistry? pluginRegistry = provider.GetService<Farm.Backend.Plugin.Core.IBackendPluginRegistry>();

            return new Farm.Infrastructure.Services.Printers.BackendCapabilityFactory(clientFactory, loggerFactory.CreateLogger<Farm.Infrastructure.Services.Printers.BackendCapabilityFactory>(), pluginRegistry);
        });

        // Register the factory for getting printer status clients from plugins
        _ = services.AddSingleton<Farm.Infrastructure.Services.Printers.IPrinterStatusClientFactory>(provider =>
        {
            IServiceProvider serviceProvider = provider;
            IBackendPluginRegistry pluginRegistry = provider.GetRequiredService<Farm.Backend.Plugin.Core.IBackendPluginRegistry>();
            ILoggerFactory loggerFactory = provider.GetRequiredService<ILoggerFactory>();

            return new Farm.Infrastructure.Services.Printers.PrinterStatusClientFactory(serviceProvider, pluginRegistry, loggerFactory.CreateLogger<Farm.Infrastructure.Services.Printers.PrinterStatusClientFactory>());
        });

        // Register the managed spool provider helper for non-Moonraker backends
        _ = services.AddScoped<Farm.Infrastructure.Services.Printers.ManagedSpoolProviderHelper>();

        // Register the printer status cache (singleton in Infrastructure - shared across all layers)
        _ = services.AddSingleton<Farm.Infrastructure.Services.Printers.PrinterStateEpochResetLogger>();
        _ = services.AddSingleton<Farm.Infrastructure.Services.Printers.IPrinterStateEpochResetSink>(
            sp => sp.GetRequiredService<Farm.Infrastructure.Services.Printers.PrinterStateEpochResetLogger>());
        _ = services.AddHostedService(
            sp => sp.GetRequiredService<Farm.Infrastructure.Services.Printers.PrinterStateEpochResetLogger>());
        _ = services.AddSingleton<Farm.Infrastructure.Services.Printers.PrinterStatusCache>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Printers.PrinterMonitoringService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Printers.IPrinterMonitoringReader>(
            sp => sp.GetRequiredService<Farm.Infrastructure.Services.Printers.PrinterMonitoringService>());
        _ = services.AddSingleton<Farm.Infrastructure.Services.Printers.IPrinterStatusCacheReader>(sp => sp.GetRequiredService<Farm.Infrastructure.Services.Printers.PrinterStatusCache>());
        _ = services.AddSingleton<Farm.Infrastructure.Services.Printers.IPrinterStatusSnapshotReader>(sp => sp.GetRequiredService<Farm.Infrastructure.Services.Printers.PrinterStatusCache>());
        _ = services.AddSingleton<Farm.Infrastructure.Services.Printers.IPrinterStatusCacheWriter>(sp => sp.GetRequiredService<Farm.Infrastructure.Services.Printers.PrinterStatusCache>());

        // Register the printer cache invalidator (issue #1763): singleton pub/sub letting
        // PrintersController.UpdateAsync tell backend polling services to drop a cached Printer
        // row immediately after an edit, instead of waiting for the next 30s reconciliation tick.
        _ = services.AddSingleton<Farm.Infrastructure.Services.Printers.IPrinterCacheInvalidator, Farm.Infrastructure.Services.Printers.PrinterCacheInvalidator>();
        _ = services.AddSingleton(TimeProvider.System);

        // Register the per-tool activity accumulator (issue #711, round-14). Singleton so the
        // backend plugin that samples active-tool telemetry and the statistics sync service that
        // drains it share one in-memory rolling window.
        _ = services.AddSingleton<Farm.Infrastructure.Services.Maintenance.IToolheadActivityAccumulator, Farm.Infrastructure.Services.Maintenance.ToolheadActivityAccumulator>();

        // Register runtime diagnostic channel service (singleton - toggleable verbose logging per subsystem)
        _ = services.AddSingleton<Farm.Infrastructure.Services.Diagnostics.IDiagnosticChannelService, Farm.Infrastructure.Services.Diagnostics.DiagnosticChannelService>();

        // Register the printer status update receiver (scoped - one per request)
        _ = services.AddScoped<Farm.Infrastructure.Services.Printers.IPrinterStatusUpdateReceiver, Farm.Infrastructure.Services.Printers.PrinterStatusUpdateReceiver>();

        // Register the printer status fallback service for timeout and circuit breaker management
        _ = services.AddScoped<Farm.Infrastructure.Services.Printers.IPrinterStatusFallbackService, Farm.Infrastructure.Services.Printers.PrinterStatusFallbackService>();

        // Register the backend capabilities service for exposing plugin capabilities to the UI
        _ = services.AddSingleton<Farm.Infrastructure.Services.Printers.IPrinterVerifiedSafetyCache, Farm.Infrastructure.Services.Printers.PrinterVerifiedSafetyCache>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Printers.IPrinterBackendCapabilitiesService, Farm.Infrastructure.Services.Printers.PrinterBackendCapabilitiesService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Printers.IPrinterSafetyGuard, Farm.Infrastructure.Services.Printers.PrinterSafetyGuard>();

        // Register the multi-printer status coordinator for parallel operation orchestration
        _ = services.AddScoped<Farm.Infrastructure.Services.Printers.IMultiPrinterStatusCoordinator, Farm.Infrastructure.Services.Printers.MultiPrinterStatusCoordinator>();

        // Register SignalR printer status broadcaster - abstracts real-time broadcasting for any UI implementation
        _ = services.AddScoped<Farm.Infrastructure.Services.Printers.IPrinterStatusBroadcaster, Farm.Modules.Printers.Services.Printers.SignalRPrinterStatusBroadcaster>();

        // Register LocationService from Infrastructure layer - location management service
        _ = services.AddScoped<Farm.Infrastructure.Services.Locations.ILocationService, Farm.Infrastructure.Services.Locations.LocationService>();

        // Register CameraService from Infrastructure layer - standalone camera management service
        _ = services.AddScoped<Farm.Infrastructure.Repositories.Cameras.ICameraRepository, Farm.Infrastructure.Repositories.Cameras.EfCameraRepository>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Cameras.ICameraService, Farm.Infrastructure.Services.Cameras.CameraService>();
        _ = services.AddScoped<Farm.Infrastructure.Discovery.IPrinterCameraEndpointDetectionService, Farm.Infrastructure.Discovery.PrinterCameraEndpointDetectionService>();
        _ = services.AddSingleton<Farm.Infrastructure.Services.Cameras.PrinterCameraSyncGate>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Cameras.IPrinterCameraSynchronizer, Farm.Infrastructure.Services.Cameras.PrinterCameraSynchronizer>();

        // Register go2rtc service - RTSP-to-WebRTC/HLS/MSE transcoding integration.
        // Stream registration puts the camera source URL (credentials included) in the request
        // query, so the default request logger is removed and TelemetryStartup redacts the span.
        _ = services.AddHttpClient("go2rtc", client => client.Timeout = TimeSpan.FromSeconds(10))
            .RemoveAllLoggers();
        _ = services.AddScoped<Farm.Infrastructure.Services.Cameras.IGo2RtcService, Farm.Infrastructure.Services.Cameras.Go2RtcService>();

        // Register camera snapshot service - captures snapshots on print events
        _ = services.AddScoped<Farm.Infrastructure.Services.Cameras.ICameraSnapshotService, Farm.Infrastructure.Services.Cameras.CameraSnapshotService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Cameras.BedClearEvaluationProcessor>();
        _ = services.AddSingleton<
            Farm.Infrastructure.Services.Cameras.IBedClearImageHashService,
            Farm.Web.Api.Services.Cameras.ImageSharpBedClearImageHashService>();
        _ = services.AddHttpClient("BedClearSnapshot", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
        });
        _ = services.AddHttpClient("CameraSnapshot", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
        });

        // Register Obico failure detection service - AI-powered print failure detection
        _ = services.AddScoped<Farm.Infrastructure.Services.Cameras.ICameraSnapshotCaptureService, Farm.Infrastructure.Services.Cameras.CameraSnapshotCaptureService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.FailureDetection.IObicoConnectivityProbe, Farm.Infrastructure.Services.FailureDetection.ObicoConnectivityProbe>();
        _ = services.AddScoped<Farm.Infrastructure.Services.FailureDetection.ObicoFailureDetectionService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.FailureDetection.IObicoFailureDetectionService>(sp => sp.GetRequiredService<Farm.Infrastructure.Services.FailureDetection.ObicoFailureDetectionService>());
        _ = services.AddKeyedScoped<Farm.Infrastructure.Services.FailureDetection.IFailureDetectionProvider>(
            "Obico",
            (sp, _) => sp.GetRequiredService<Farm.Infrastructure.Services.FailureDetection.ObicoFailureDetectionService>());
        _ = services.AddTransient<Farm.Infrastructure.Services.FailureDetection.PrintGuardEgressHandler>();
        _ = services.AddHttpClient("PrintGuard", client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler<Farm.Infrastructure.Services.FailureDetection.PrintGuardEgressHandler>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        _ = services.AddScoped<Farm.Infrastructure.Services.FailureDetection.PrintGuardFailureDetectionProvider>();
        _ = services.AddScoped<Farm.Infrastructure.Services.FailureDetection.IPrintGuardFailureDetectionProvider>(sp => sp.GetRequiredService<Farm.Infrastructure.Services.FailureDetection.PrintGuardFailureDetectionProvider>());
        _ = services.AddKeyedScoped<Farm.Infrastructure.Services.FailureDetection.IFailureDetectionProvider>(
            "PrintGuard",
            (sp, _) => sp.GetRequiredService<Farm.Infrastructure.Services.FailureDetection.PrintGuardFailureDetectionProvider>());
        _ = services.AddScoped<Farm.Infrastructure.Services.FailureDetection.IFailureDetectionIncidentHistoryService, Farm.Infrastructure.Services.FailureDetection.FailureDetectionIncidentHistoryService>();
        _ = services.AddSingleton<Farm.Infrastructure.Services.FailureDetection.IFailureDetectionMonitorStatus, Farm.Infrastructure.Services.FailureDetection.FailureDetectionMonitorStatusStore>();
        _ = services.AddSingleton<Farm.Infrastructure.Services.FailureDetection.FailureDetectionMetrics>();

        // Register Obico server assignment service - auto-assigns printers to healthy servers
        _ = services.AddScoped<Farm.Infrastructure.Services.FailureDetection.IObicoServerAssignmentService, Farm.Infrastructure.Services.FailureDetection.ObicoServerAssignmentService>();

        // Register NfcDeviceService from Infrastructure layer - NFC reader device management
        _ = services.AddScoped<Farm.Infrastructure.Services.NfcDevices.INfcDeviceService, Farm.Infrastructure.Services.NfcDevices.NfcDeviceService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.NfcDevices.NfcManagementAuthorization>();

        // Register NfcTagService as singleton so per-device in-memory offline queues persist across requests
        _ = services.AddSingleton<Farm.Infrastructure.Services.NfcDevices.INfcTagService, Farm.Infrastructure.Services.NfcDevices.NfcTagService>();

        // Register PrintersService from Infrastructure layer - core business logic for any UI implementation
        _ = services.AddScoped<Farm.Infrastructure.Services.Printers.IPrintersService, Farm.Infrastructure.Services.Printers.PrintersService>();

        // Prusa Connect Local server registry, enrolment ledger and sync (issue #4242). The device
        // directory and periodic discovery are registered by the Prusa Connect Local plugin.
        _ = services.AddScoped<Farm.Infrastructure.Services.PrusaConnectLocal.IPrusaConnectLocalServerService, Farm.Infrastructure.Services.PrusaConnectLocal.PrusaConnectLocalServerService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.PrusaConnectLocal.IPrusaConnectLocalServerSyncService, Farm.Infrastructure.Services.PrusaConnectLocal.PrusaConnectLocalServerSyncService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.PrusaConnectLocal.IPrusaConnectLocalSyncCoordinator, Farm.Infrastructure.Services.PrusaConnectLocal.PrusaConnectLocalSyncCoordinator>();
        _ = services.AddScoped<Farm.Infrastructure.Services.PrusaConnectLocal.IPrinterSerialReader, Farm.Infrastructure.Services.PrusaConnectLocal.BackendPrinterSerialReader>();
        _ = services.AddScoped<Farm.Infrastructure.Services.PrusaConnectLocal.IPrusaConnectLocalPrinterEnroller, Farm.Infrastructure.Services.PrusaConnectLocal.PrusaConnectLocalPrinterEnroller>();
        _ = services.AddScoped<Farm.Infrastructure.Services.PrusaConnectLocal.IPrusaConnectLocalDeviceResolutionService, Farm.Infrastructure.Services.PrusaConnectLocal.PrusaConnectLocalDeviceResolutionService>();

        // Guided filament swap validation (per-tool material requirement check against a scanned spool).
        _ = services.AddScoped<
            Farm.Infrastructure.Services.Printers.IPrinterToolheadSwapValidator,
            Farm.Infrastructure.Services.Printers.PrinterToolheadSwapValidator>();
    }

    #endregion

    #region Model and Gcode Services

    private static void RegisterModelAndGcodeServices(IServiceCollection services)
    {
        // Tag services
        _ = services.AddScoped<Farm.Infrastructure.Services.Tags.ITagService, Farm.Infrastructure.Services.Tags.TagService>();

        // Model collection services
        _ = services.AddScoped<Farm.Infrastructure.Services.Collections.IModelCollectionService, Farm.Infrastructure.Services.Collections.ModelCollectionService>();

        // Library sync service (cursor-based pull + transactional apply, issue #845)
        _ = services.AddScoped<Farm.Infrastructure.Services.Sync.ILibrarySyncService, Farm.Infrastructure.Services.Sync.LibrarySyncService>();

        // Task services (user task management)
        _ = services.AddScoped<Farm.Infrastructure.Services.Tasks.ITaskBroadcaster, Farm.Modules.Observability.Services.Tasks.SignalRTaskBroadcaster>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Tasks.IUserTaskService, Farm.Infrastructure.Services.Tasks.UserTaskService>();

        // Shift-plan compiler (issue #713): materializes attention, maintenance,
        // coverage, spool restock, and printed-part reorder signals into anchored UserTask rows.
        // Sources are additive: register additional IShiftPlanTaskSource impls to extend coverage.
        _ = services.AddScoped<Farm.Infrastructure.Services.ShiftPlan.IIdleWindowService, Farm.Infrastructure.Services.ShiftPlan.IdleWindowService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.ShiftPlan.IShiftPlanTaskSource, Farm.Infrastructure.Services.ShiftPlan.Sources.AttentionShiftPlanTaskSource>();
        _ = services.AddScoped<Farm.Infrastructure.Services.ShiftPlan.IShiftPlanTaskSource, Farm.Infrastructure.Services.ShiftPlan.Sources.MaintenanceIdleWindowShiftPlanTaskSource>();
        _ = services.AddScoped<Farm.Infrastructure.Services.ShiftPlan.IShiftPlanTaskSource, Farm.Infrastructure.Services.ShiftPlan.Sources.PrintedPartReorderShiftPlanTaskSource>();
        _ = services.AddScoped<Farm.Infrastructure.Services.ShiftPlan.IShiftPlanTaskSource, Farm.Infrastructure.Services.ShiftPlan.Sources.SpoolRestockShiftPlanTaskSource>();
        _ = services.AddScoped<Farm.Infrastructure.Services.ShiftPlan.IShiftPlanCompiler, Farm.Infrastructure.Services.ShiftPlan.ShiftPlanCompiler>();

        // SystemLogs service
        _ = services.AddScoped<Farm.Infrastructure.Services.SystemLogs.ISystemLogService, Farm.Infrastructure.Services.SystemLogs.SystemLogService>();

        // Folder management service (shared by model and gcode file services)
        _ = services.AddScoped<IFolderManagementService, FolderManagementService>();

        // Stored file operations service (consolidated file and thumbnail operations)
        _ = services.AddScoped<IStoredFileOperationsService, StoredFileOperationsService>();

        // Model services
        _ = services.AddSingleton<IModelAnalysisService, ModelAnalysisService>();
        _ = services.AddSingleton<IVirusScanner, ClamAVVirusScanner>();
        _ = services.AddSingleton<IThumbnailGenerationService, Farm.Slicer.Module.Services.Rendering.ThumbnailGenerationService>();

        _ = services.AddSingleton<IGcodeMetadataExtractorService, GcodeMetadataExtractorService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Gcode.IPrinterModelAliasService, Farm.Infrastructure.Services.Gcode.PrinterModelAliasService>();

        // IGcodeFilesService, IGcodeSafetyValidator, the IGcodeFileProcessingService and
        // IGcodeFileDeleter bridges are now registered by
        // Farm.Modules.Gcode's GcodeApiModule (issue #2039, epic #2019) since their concrete
        // implementations moved into that module.
        _ = services.AddScoped<Farm.Infrastructure.Services.Gcode.ISliceGcodeImportService, Farm.Infrastructure.Services.Gcode.SliceGcodeImportService>();

        // Gcode upload quota - IGcodeUploadSettings is now registered by Farm.Modules.Gcode's
        // GcodeApiModule (issue #2039, epic #2019) since PersistedGcodeUploadSettingsAdapter moved.
        _ = services.AddScoped<IGcodeUploadQuotaService, InMemoryGcodeUploadQuotaService>();

        // Print quotas and user balances
        _ = services.AddScoped<Farm.Infrastructure.Services.PrintQuotas.IPrintQuotaService, Farm.Infrastructure.Services.PrintQuotas.PrintQuotaService>();
    }

    #endregion

    #region Setup and Schema

    private static void RegisterSetupAndSchemaServices(IServiceCollection services)
    {
        _ = services.AddScoped<Farm.Infrastructure.Services.Setup.ISetupService, Farm.Infrastructure.Services.Setup.SetupService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.SchemaHealth.ISchemaHealthService, Farm.Infrastructure.Services.SchemaHealth.SchemaHealthService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.SignalR.ISignalRTestService, Farm.Modules.Observability.Services.SignalR.SignalRTestService>();
    }

    private static void RegisterBackendClientPlugins(IServiceCollection services, IConfiguration configuration)
    {
        // Discover and register all backend client plugins.
        // BackendPlugins:PluginsPath (appsettings.json) is scanned for runtime-loaded plugin DLLs
        // in addition to the main app output directory.
        services.AddBackendClientPlugins(configuration);
    }

    #endregion

    #region HTTP Clients

    private static void RegisterHttpClients(IServiceCollection services)
    {
        // Backend-specific HTTP clients are now registered by their respective plugins
        // via the IExtendedBackendPlugin.RegisterAdditionalServices() method:
        // - Moonraker HTTP client (10s timeout)
        // - PrusaLink HTTP client (10s timeout)
        // - OctoPrint HTTP client (10s timeout)
        // - SDCP HTTP client (10s timeout)
        // This keeps backend-specific HTTP client configuration encapsulated in plugins

        // Spoolman Integration (not backend-specific, registered centrally). The primary
        // handler disables auto-redirect so a redirect response from a caller-supplied
        // probe target (POST /api/spoolman/test) cannot be used to bounce the connection
        // to an internal address the egress guard already denied for the original URI.
        _ = services.AddHttpClient<ISpoolmanService, Farm.Infrastructure.Services.Spoolman.SpoolmanService>("SpoolmanService", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false
        });
        _ = services.AddSingleton<Farm.Infrastructure.Services.Spoolman.IDeletedSpoolReferenceCleaner, Farm.Infrastructure.Services.Spoolman.DeletedSpoolReferenceCleaner>();
        _ = services.AddSingleton<Farm.Infrastructure.Services.Spoolman.SpoolBindingMutationGate>();
        _ = services.AddSingleton<Farm.Infrastructure.Services.Spoolman.DeletedSpoolCleanupRecovery>();
        _ = services.AddHostedService(sp => sp.GetRequiredService<Farm.Infrastructure.Services.Spoolman.DeletedSpoolCleanupRecovery>());

        // Source-aware spool resolution plus filament coverage / runout prediction (issue #709).
        // The scoped resolver is also shared by #710 guided validation and commit-time binding.
        // Registered as
        // both IFilamentCoverageService (per-printer + fleet endpoints) and
        // IFilamentCoverageAttentionSource (narrow input to the #707 adapter). The
        // broadcaster is a singleton so services that emit invalidations
        // (spool binding changes, job progress ticks) can inject it without
        // a scope hop.
        _ = services.AddScoped<Farm.Infrastructure.Services.Spoolman.FilamentCoverageService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageSpoolResolver, Farm.Infrastructure.Services.Spoolman.FilamentCoverageSpoolResolver>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Spoolman.ISpoolBurnRateProjectionService, Farm.Infrastructure.Services.Spoolman.SpoolBurnRateProjectionService>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageService>(sp =>
            sp.GetRequiredService<Farm.Infrastructure.Services.Spoolman.FilamentCoverageService>());
        _ = services.AddScoped<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageAttentionSource>(sp =>
            sp.GetRequiredService<Farm.Infrastructure.Services.Spoolman.FilamentCoverageService>());
        _ = services.AddScoped<Farm.Infrastructure.Services.Attention.Sources.IFilamentRunoutSwitchEvaluator,
            Farm.Infrastructure.Services.Attention.Sources.FilamentRunoutSwitchEvaluator>();
        _ = services.AddScoped<Farm.Infrastructure.Services.Attention.IAttentionSource,
            Farm.Infrastructure.Services.Attention.Sources.FilamentRunoutAttentionSource>();
        _ = services.AddSingleton<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageBroadcaster, Farm.Infrastructure.Services.Spoolman.FilamentCoverageBroadcaster>();

        // Obico ML API HTTP client (15s timeout for image analysis)
        _ = services.AddHttpClient("ObicoML", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
        });

        // Vetted egress HTTP client: outbound calls to user-influenced destinations
        // (Obico connectivity probes, camera proxying, printer connection tests) must not
        // auto-follow redirects, since a redirect to an internal address would otherwise
        // bypass egress vetting. Cookies are disabled because this handler is shared across
        // printers and users, and a shared jar could replay one host's cookies to another.
        _ = services.AddHttpClient("VettedEgress")
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            });
        _ = services.AddSingleton<Farm.Infrastructure.Network.IEgressGuard, Farm.Infrastructure.Network.EgressGuard>();

        // Smart plug HTTP client ("SmartPlug") is now registered by Farm.Modules.SmartPlug's
        // SmartPlugApiModule (issue #2036, epic #2019).
    }

    #endregion

    #region Background Services

    private static void RegisterBackgroundServices(IServiceCollection services, bool disableBackgroundServices)
    {
        // Background service monitor - always register as it's used for status reporting
        _ = services.AddSingleton<Farm.Infrastructure.Services.Background.IBackgroundServiceMonitor, Farm.Infrastructure.Services.Background.BackgroundServiceMonitor>();

        if (!disableBackgroundServices)
        {
            // System log cleanup (common service, not plugin-specific)
            _ = services.AddHostedService<Farm.Infrastructure.Services.SystemLogs.SystemLogCleanupService>();

            // Discovery heartbeat monitor moved to Farm.Modules.Administration's IApiModule
            // registration (issue #2042).

            // Auto-dispatch background service (event-driven, reacts to printer-idle triggers)
            _ = services.AddHostedService<Farm.Infrastructure.Services.Queue.Dispatch.AutoDispatchBackgroundService>();

            // Shift-plan compiler (issue #713): periodic materialization of operational tasks.
            _ = services.AddHostedService<Farm.Infrastructure.Services.ShiftPlan.ShiftPlanCompilerHostedService>();

            // Durable queue outbox publisher for calibration queue-dispatch events (SignalR hints only).
            _ = services.AddHostedService<Farm.Infrastructure.Services.Queue.QueueOutboxPublisherService>();

            // Dedicated durable consumer for BackendStartCommand.v1 outbox events.
            // Drives atomic claim, awaited backend execution, crash recovery, and retry.
            _ = services.AddHostedService<Farm.Infrastructure.Services.Queue.BackendStartCommandConsumerService>();

            _ = services.AddSingleton<Farm.Infrastructure.Services.Queue.BedClearAcknowledgementExpiryMetrics>();
            _ = services.AddHostedService<Farm.Infrastructure.Services.Queue.BedClearAcknowledgementExpiryService>();

            // Shadow bed-clear analysis is durable and never part of the dispatch path.
            _ = services.AddHostedService<Farm.Infrastructure.Services.Cameras.BedClearEvaluationBackgroundService>();

            // Durable attempt-fenced cancel/abort hardware command consumer.
            _ = services.AddHostedService<Farm.Infrastructure.Services.Queue.BackendControlCommandConsumerService>();

            // Queue reconciliation service for unknown dispatch outcomes (orphaned Starting jobs).
            _ = services.AddHostedService<Farm.Infrastructure.Services.Queue.QueueReconciliationService>();

            // Durable once-only escalation notifications for indeterminate claims (#2859).
            _ = services.AddHostedService<Farm.Infrastructure.Services.Queue.Dispatch.DispatchEscalationService>();

            // Camera health monitor - periodic HTTP probes of camera snapshot URLs
            _ = services.AddHostedService<Farm.Infrastructure.Services.Cameras.CameraHealthMonitorService>();

            // Printer camera sync (#3328) - discovers plugin-reported cameras on connect, create, and interval
            _ = services.AddSingleton<Farm.Infrastructure.Services.Cameras.PrinterCameraSyncService>();
            _ = services.AddSingleton<Farm.Infrastructure.Services.Cameras.IPrinterCameraSyncTrigger>(sp => sp.GetRequiredService<Farm.Infrastructure.Services.Cameras.PrinterCameraSyncService>());
            _ = services.AddHostedService(sp => sp.GetRequiredService<Farm.Infrastructure.Services.Cameras.PrinterCameraSyncService>());

            // Print failure monitor evaluates each configured provider independently.
            _ = services.AddHostedService<Farm.Infrastructure.Services.FailureDetection.PrintFailureMonitorService>();

            // Slicer hosted services (WorkerHealthMonitor, JobDispatching,
            // JobTimeoutScanner, StaleWorkerCleanup) are now registered by
            // AddSlicerModule() in Farm.Slicer.Module.

            // Backend-specific background services are now registered by their respective plugins
            // via the IExtendedBackendPlugin.RegisterAdditionalServices() method:
            // - MoonrakerSubscriptionService (real-time WebSocket subscriptions)
            // - PrusaLinkPollingService (HTTP polling every 5 seconds)
            // - OctoPrintPollingService (HTTP polling every 10 seconds)
            // This keeps backend-specific logic encapsulated in plugins
        }
    }

    #endregion

    #region Helpers

    private static bool ShouldDisableBackgroundServices(IConfiguration configuration)
    {
        string? value = configuration["TEST_DISABLE_BACKGROUND_SERVICES"];
        return !string.IsNullOrEmpty(value)
            && (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) || value == "1");
    }

    #endregion
}
