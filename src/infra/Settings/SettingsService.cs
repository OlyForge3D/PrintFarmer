using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Services.Mutations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Settings;

/// <summary>
/// Discovers, loads, and validates all settings classes marked with [AppSetting].
/// </summary>
public class SettingsService : ISettingsService
{
    /// <summary>
    /// Returns the current settings object for a given settings class name (e.g., "DatabaseSettings").
    /// </summary>
    /// <param name="className">The name of the settings class to retrieve.</param>
    /// <returns>The settings object if found; otherwise, null.</returns>
    public object? GetSettingsClassValues(string className)
    {
        Type? type = _settingTypes.Find(t => t.Name.Equals(className, StringComparison.OrdinalIgnoreCase));
        if (type == null)
        {
            return null;
        }

        AppSettingAttribute? appAttr = type.GetCustomAttribute<AppSettingAttribute>();
        SystemSettingAttribute? sysAttr = type.GetCustomAttribute<SystemSettingAttribute>();
        string? key = appAttr?.Key ?? sysAttr?.Key;
        return key == null ? null : _settings.TryGetValue(key, out object? value) ? value : null;
    }

    private readonly ILogger<SettingsService> _logger;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IMutationWatermarkReader? _watermarkReader;
    private Dictionary<string, long?> _settingsOriginWatermarks = [];
    private Dictionary<string, string> _settingsRowVersions = [];

    // Heartbeats are stamped with server UtcNow; allow modest skew between API instances.
    private static readonly TimeSpan HeartbeatClockSkewTolerance = TimeSpan.FromMinutes(5);

    /// <inheritdoc />
    public SettingsSectionSnapshot GetSectionSnapshot(string key) =>
        new(GetByKey(key), _settingsRowVersions[key]);

    /// <inheritdoc />
    public async Task<SettingsSectionSnapshot> SaveWithConcurrencyCheckAsync(
        IAppSetting settings, string expectedRowVersion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Type type = settings.GetType();
        AppSettingAttribute appAttr = type.GetCustomAttribute<AppSettingAttribute>()
            ?? throw new InvalidOperationException($"Type {type.FullName} is not marked with [AppSetting].");
        if (settings is IValidatableSetting validatable)
        {
            validatable.Validate();
        }

        long? originWatermark = CaptureOriginWatermark();
        await using AppDbContext db = await _dbContextFactory.CreateDbContextAsync(ct);
        AppSettingsEntity? entity = await db.AppSettingsEntities
            .FirstOrDefaultAsync(e => e.Key == appAttr.Key, ct);
        bool creating = expectedRowVersion == SettingsSectionSnapshot.AbsentRowVersion;
        if (creating)
        {
            if (entity is not null)
            {
                throw new DbUpdateConcurrencyException("Settings were created by another request.");
            }

            entity = new AppSettingsEntity { Key = appAttr.Key };
            db.AppSettingsEntities.Add(entity);
        }
        else
        {
            long expectedRevision = RevisionETag.Decode(Convert.FromBase64String(expectedRowVersion));
            if (entity is null || expectedRevision < 1)
            {
                throw new DbUpdateConcurrencyException("Settings no longer match the supplied revision.");
            }

            db.Entry(entity).Property(e => e.Revision).OriginalValue = expectedRevision;
        }

        string? heartbeatJson = null;
        NetworkDiscoverySettings? discovery = settings as NetworkDiscoverySettings;
        if (discovery is not null)
        {
            ClearHeartbeatForPersistence(discovery);
            heartbeatJson = await db.AppSettingsEntities.AsNoTracking()
                .Where(e => e.Key == NetworkDiscoverySettings.HeartbeatStorageKey)
                .Select(e => e.SettingsJson).FirstOrDefaultAsync(ct);
        }

        entity.SettingsJson = JsonSerializer.Serialize(settings, type);
        if (discovery is not null && heartbeatJson is not null)
        {
            ApplyHeartbeatTelemetry(discovery, heartbeatJson);
        }

        entity.UpdatedAt = DateTime.UtcNow;

        // Even an identical payload must check and advance the revision.
        if (!creating)
        {
            db.Entry(entity).Property(e => e.SettingsJson).IsModified = true;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (creating
            && Farm.Infrastructure.Repositories.Settings.EfAppSettingsRepository.IsDuplicateKey(ex))
        {
            throw new DbUpdateConcurrencyException("Settings were created by another request.", ex);
        }

        string rowVersion = RevisionETag.Encode(entity.Revision);
        _settings = new Dictionary<string, object>(_settings) { [appAttr.Key] = settings };
        _settingsOriginWatermarks[appAttr.Key] = originWatermark;
        _settingsRowVersions[appAttr.Key] = rowVersion;
        return new SettingsSectionSnapshot(settings, rowVersion);
    }

    public void Save<T>(T settings)
        where T : class, IAppSetting
    {
        ArgumentNullException.ThrowIfNull(settings);
        Type type = typeof(T);
        AppSettingAttribute? appAttr = type.GetCustomAttribute<AppSettingAttribute>() ?? throw new InvalidOperationException($"Type {type.FullName} is not marked with [AppSetting]. Only AppSettings can be persisted to DB.");
        long? originWatermark = CaptureOriginWatermark();
        string? heartbeatJson = null;
        NetworkDiscoverySettings? discovery = settings as NetworkDiscoverySettings;
        if (discovery is not null)
        {
            ClearHeartbeatForPersistence(discovery);
            heartbeatJson = ReadHeartbeatTelemetry();
        }

        // Persist to DB (AppSettings only)
        string json = JsonSerializer.Serialize(settings);
        if (discovery is not null && heartbeatJson is not null)
        {
            ApplyHeartbeatTelemetry(discovery, heartbeatJson);
        }

        // Use repository to persist settings
        // Note: This is called from non-async context, so we use sync over async as a workaround
        // Ideally this method should be async
#pragma warning disable VSTHRD002
        Task setTask = _settingsRepo.SetAsync(appAttr.Key, json);
        setTask.Wait();
        Task saveTask = _settingsRepo.SaveChangesAsync();
        saveTask.Wait();

        // Read the tracked entity that was committed, not a fresh revision from another writer.
        AppSettingsEntity entity = _settingsRepo.GetAsync(appAttr.Key).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException($"Saved settings '{appAttr.Key}' could not be read.");
#pragma warning restore VSTHRD002
        _settings = new Dictionary<string, object>(_settings) { [appAttr.Key] = settings };
        _settingsOriginWatermarks[appAttr.Key] = originWatermark;
        _settingsRowVersions[appAttr.Key] = RevisionETag.Encode(entity.Revision);
    }

    private Dictionary<string, object> _settings = new();
    private readonly List<Type> _settingTypes;

    // The set of loaded assemblies (and therefore the [AppSetting]/[SystemSetting]-decorated
    // types they contain) is fixed once the host finishes ConfigureServices — plugin backends
    // (see BackendPluginExtensions.AddBackendClientPlugins) load their assemblies via
    // Assembly.LoadFrom synchronously during service registration, before the host starts
    // accepting requests. SettingsService is only ever constructed while handling a request
    // (or a health probe), i.e. strictly after that point, so a Lazy<T> evaluated on first
    // construction is safe: it never runs before plugin discovery completes. This turns the
    // full-AppDomain reflection scan from a per-request cost into a once-per-process cost.
    private static readonly Lazy<List<Type>> CachedSettingTypes = new(DiscoverSettingTypes, LazyThreadSafetyMode.ExecutionAndPublication);

    private static List<Type> DiscoverSettingTypes()
    {
        return AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(a =>
            {
                try
                {
                    return a.GetTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    return ex.Types.Where(t => t != null).Cast<Type>();
                }
            })
            .Where(t => t.GetCustomAttribute<AppSettingAttribute>() != null || t.GetCustomAttribute<SystemSettingAttribute>() != null)
            .ToList();
    }

    public SettingsService(IConfiguration config)
    {
        // For DI: IConfiguration and IDbContextFactory
        throw new InvalidOperationException("Use the constructor with IConfiguration and IDbContextFactory<AppDbContext>");
    }

    private readonly Farm.Infrastructure.Repositories.Settings.IAppSettingsRepository _settingsRepo;

    public SettingsService(
        IConfiguration config,
        IDbContextFactory<AppDbContext> dbContextFactory,
        ILogger<SettingsService> logger,
        Farm.Infrastructure.Repositories.Settings.IAppSettingsRepository settingsRepo,
        IMutationWatermarkReader? watermarkReader = null)
    {
        _settingTypes = CachedSettingTypes.Value;
        _dbContextFactory = dbContextFactory ?? throw new ArgumentNullException(nameof(dbContextFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _settingsRepo = settingsRepo ?? throw new ArgumentNullException(nameof(settingsRepo));
        _watermarkReader = watermarkReader;
        LoadSettings(config);
    }

    private void LoadSettings(IConfiguration config)
    {
        long? originWatermark = CaptureOriginWatermark();
        Dictionary<string, object> newSettings = new Dictionary<string, object>();
        Dictionary<string, long?> newOriginWatermarks = [];
        Dictionary<string, string> newRowVersions = [];

        // Collect the DB-backed [AppSetting] keys up front so the DB read below can be a
        // single query filtered to just those keys, rather than one FirstOrDefault query per
        // settings class. AppSettingsEntities also stores distributed lock records (see
        // TryAcquireLockAsync/CompleteLockAsync/ClearLockAsync), so an unfiltered load would
        // pull rows this service has no use for.
        List<string> appSettingKeys = _settingTypes
            .Select(t => t.GetCustomAttribute<AppSettingAttribute>()?.Key)
            .Where(key => key != null)
            .Select(key => key!)
            .ToList();

        using AppDbContext dbContext = _dbContextFactory.CreateDbContext();
        appSettingKeys.Add(NetworkDiscoverySettings.HeartbeatStorageKey);
        Dictionary<string, AppSettingsEntity> settingsByKey = new();
        if (appSettingKeys.Count > 0)
        {
            settingsByKey = dbContext.AppSettingsEntities.AsNoTracking()
                .Where(e => appSettingKeys.Contains(e.Key))
                .ToDictionary(e => e.Key);
        }

        foreach (Type type in _settingTypes)
        {
            AppSettingAttribute? appAttr = type.GetCustomAttribute<AppSettingAttribute>();
            SystemSettingAttribute? sysAttr = type.GetCustomAttribute<SystemSettingAttribute>();
            string? key = appAttr?.Key ?? sysAttr?.Key;
            if (key == null)
            {
                continue;
            }

            object? instance = null;
            if (appAttr != null)
            {
                // AppSettings: try DB first, fallback to config
                settingsByKey.TryGetValue(appAttr.Key, out AppSettingsEntity? entity);
                string? settingsJson = entity?.SettingsJson;
                newRowVersions[key] = entity is null
                    ? SettingsSectionSnapshot.AbsentRowVersion
                    : RevisionETag.Encode(entity.Revision);
                if (type == typeof(PrintGuardShadowSettings) && entity is not null)
                {
                    instance = PrintGuardShadowSettings.ReadStored(settingsJson);
                }
                else if (!string.IsNullOrWhiteSpace(settingsJson))
                {
                    try
                    {
                        instance = JsonSerializer.Deserialize(settingsJson, type);
                    }
                    catch
                    {
                        instance = config.GetSection(appAttr.Key).Get(type) ?? Activator.CreateInstance(type);
                    }
                }
                else
                {
                    instance = config.GetSection(appAttr.Key).Get(type) ?? Activator.CreateInstance(type);
                }
            }
            else
            {
                // SystemSettings: config only
                instance = config.GetSection(sysAttr!.Key).Get(type) ?? Activator.CreateInstance(type);
            }

            if (instance == null)
            {
                throw new InvalidOperationException($"Could not create instance of settings type {type.FullName}");
            }

            if (instance is IValidatableSetting validatable)
            {
                validatable.Validate();
            }

            // Runtime telemetry has its own row so heartbeats cannot invalidate an editor's token.
            if (instance is NetworkDiscoverySettings discovery)
            {
                if (settingsByKey.TryGetValue(NetworkDiscoverySettings.HeartbeatStorageKey, out AppSettingsEntity? heartbeat))
                {
                    ApplyHeartbeatTelemetry(discovery, heartbeat.SettingsJson);
                }
                else if (discovery.LastHeartbeat is DateTime legacyHeartbeat)
                {
                    // A pre-#2973 mirror is only a fallback, and it gets the same plausibility check.
                    AcceptHeartbeat(discovery, legacyHeartbeat, NetworkDiscoverySettings.SectionName);
                }
            }

            newSettings[key] = instance;
            newOriginWatermarks[key] = originWatermark;
        }

        _settings = newSettings;
        _settingsOriginWatermarks = newOriginWatermarks;
        _settingsRowVersions = newRowVersions;
    }

    /// <summary>
    /// Applies the separately stored discovery heartbeat. Unreadable or implausible telemetry
    /// is logged and reported as unknown liveness; it never yields a heartbeat timestamp or
    /// falls back to the legacy value embedded in the editable section.
    /// </summary>
    private void ApplyHeartbeatTelemetry(NetworkDiscoverySettings discovery, string heartbeatJson)
    {
        DateTime heartbeat;
        try
        {
            heartbeat = JsonSerializer.Deserialize<DateTime>(heartbeatJson);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(
                ex,
                "Discovery heartbeat telemetry '{TelemetryKey}' is not a valid timestamp; discovery liveness is unknown until the next heartbeat",
                NetworkDiscoverySettings.HeartbeatStorageKey);
            MarkHeartbeatUnreadable(discovery);
            return;
        }

        AcceptHeartbeat(discovery, heartbeat, NetworkDiscoverySettings.HeartbeatStorageKey);
    }

    private void AcceptHeartbeat(NetworkDiscoverySettings discovery, DateTime heartbeat, string sourceKey)
    {
        heartbeat = heartbeat.Kind switch
        {
            DateTimeKind.Local => heartbeat.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(heartbeat, DateTimeKind.Utc),
            _ => heartbeat,
        };

        // Heartbeats are written with the server's UtcNow, so a far-future value can only come
        // from corruption or client input and would otherwise suppress staleness detection.
        if (heartbeat > DateTime.UtcNow + HeartbeatClockSkewTolerance)
        {
            _logger.LogWarning(
                "Discovery heartbeat from '{TelemetryKey}' is {AheadSeconds:F0}s in the future; discovery liveness is unknown until the next heartbeat",
                sourceKey,
                (heartbeat - DateTime.UtcNow).TotalSeconds);
            MarkHeartbeatUnreadable(discovery);
            return;
        }

        discovery.LastHeartbeat = heartbeat;
        discovery.HeartbeatTelemetryUnreadable = false;
    }

    /// <summary>
    /// Liveness is server telemetry, never client input: no save path may persist a
    /// client-supplied timestamp, and every save retires the legacy in-section mirror.
    /// </summary>
    private static void ClearHeartbeatForPersistence(NetworkDiscoverySettings discovery)
    {
        discovery.LastHeartbeat = null;
        discovery.HeartbeatTelemetryUnreadable = false;
    }

    private string? ReadHeartbeatTelemetry()
    {
        using AppDbContext db = _dbContextFactory.CreateDbContext();
        return db.AppSettingsEntities.AsNoTracking()
            .Where(e => e.Key == NetworkDiscoverySettings.HeartbeatStorageKey)
            .Select(e => e.SettingsJson).FirstOrDefault();
    }

    private static void MarkHeartbeatUnreadable(NetworkDiscoverySettings discovery)
    {
        discovery.LastHeartbeat = null;
        discovery.HeartbeatTelemetryUnreadable = true;
    }

    /// <summary>
    /// Reloads all settings from the provided configuration at runtime.
    /// </summary>
    /// <param name="config">The configuration source to reload settings from.</param>
    public void Reload(IConfiguration config)
    {
        LoadSettings(config);
    }

    public T Get<T>()
        where T : class
    {
        T? result = _settings.Values.OfType<T>().FirstOrDefault();
        return result == null ? throw new InvalidOperationException($"No settings instance found for type {typeof(T).Name}") : result;
    }

    public SettingsSnapshot<T> GetSnapshot<T>()
        where T : class
    {
        T value = Get<T>();
        string? key = _settings.FirstOrDefault(pair => ReferenceEquals(pair.Value, value)).Key;
        long? originWatermark = key is not null
            && _settingsOriginWatermarks.TryGetValue(key, out long? captured)
                ? captured
                : null;
        return new SettingsSnapshot<T>(value, originWatermark);
    }

    private long? CaptureOriginWatermark()
    {
        if (_watermarkReader is null)
        {
            return null;
        }

        try
        {
#pragma warning disable VSTHRD002 // Settings loading is synchronous by design.
            return _watermarkReader.GetCurrentAsync().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to capture mutation watermark before loading settings; provenance is unavailable");
            return null;
        }
    }

    public object GetByKey(string key)
    {
        return _settings[key];
    }

    public IEnumerable<object> All
    {
        get { return _settings.Values; }
    }

    /// <summary>
    /// Attempts to acquire a distributed lock for a given key.
    /// Returns true if the lock was acquired (key did not exist or was in a completion state).
    /// </summary>
    /// <param name="lockKey">The unique key identifying the lock.</param>
    /// <param name="ct">Cancellation token for async operation.</param>
    /// <returns>True if the lock was acquired; otherwise, false.</returns>
    public async Task<bool> TryAcquireLockAsync(string lockKey, CancellationToken ct = default)
    {
        AppSettingsEntity? existingLock = await _settingsRepo.GetAsync(lockKey, ct);
        if (existingLock?.SettingsJson is "completed" or "in-progress")
        {
            return false; // Lock already held
        }

        // Acquire lock
        await _settingsRepo.SetAsync(lockKey, "in-progress", ct);
        await _settingsRepo.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Marks a distributed lock as completed.
    /// </summary>
    /// <param name="lockKey">The unique key identifying the lock to complete.</param>
    /// <param name="ct">Cancellation token for async operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task CompleteLockAsync(string lockKey, CancellationToken ct = default)
    {
        await _settingsRepo.SetAsync(lockKey, "completed", ct);
        await _settingsRepo.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Clears a distributed lock to allow retry.
    /// </summary>
    /// <param name="lockKey">The unique key identifying the lock to clear.</param>
    /// <param name="ct">Cancellation token for async operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task ClearLockAsync(string lockKey, CancellationToken ct = default)
    {
        await _settingsRepo.DeleteAsync(lockKey, ct);
        await _settingsRepo.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Returns metadata for all discovered settings classes for dynamic UI generation.
    /// Only returns AppSettings (IAppSetting), not SystemSettings (ISystemSetting).
    /// SystemSettings are configuration-only and cannot be modified through the UI.
    /// </summary>
    public IEnumerable<SettingMetadata> GetAllMetadata()
    {
        foreach (Type type in _settingTypes)
        {
            AppSettingAttribute? appAttr = type.GetCustomAttribute<AppSettingAttribute>();
            SystemSettingAttribute? sysAttr = type.GetCustomAttribute<SystemSettingAttribute>();

            // Skip SystemSettings - they should not appear in the UI
            if (sysAttr != null && appAttr == null)
            {
                continue;
            }

            string? key = appAttr?.Key;
            if (key == null)
            {
                continue;
            }

            SettingDisplayAttribute? classDisplayAttr = type.GetCustomAttribute<SettingDisplayAttribute>();
            string? displayName = classDisplayAttr?.Name;
            string? description = classDisplayAttr?.Description;
            string? icon = classDisplayAttr?.Icon;
            string? group = classDisplayAttr?.Group;

            // Order now represents order within the group, not absolute order
            int? order = classDisplayAttr?.Order;

            List<SettingPropertyMetadata> props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() == null)
                .Select(p =>
                {
                    JsonPropertyNameAttribute? jsonAttr = p.GetCustomAttribute<JsonPropertyNameAttribute>() ?? throw new InvalidOperationException($"Property '{p.Name}' in settings class '{type.Name}' is missing [JsonPropertyName] attribute.");
                    SettingPropertyMetadata meta = new()
                    {
                        Name = jsonAttr.Name,
                        Type = p.PropertyType.Name,
                        Attributes = new System.Collections.ObjectModel.ReadOnlyCollection<string>(p.GetCustomAttributes().Select(a => a.GetType().Name).ToList())
                    };
                    SettingDisplayAttribute? displayAttr = p.GetCustomAttribute<SettingDisplayAttribute>();
                    if (displayAttr != null)
                    {
#pragma warning disable S1244 // Floating point numbers should not be tested for equality
                        meta.Display = new SettingPropertyDisplayMetadata
                        {
                            Name = displayAttr.Name,
                            Description = displayAttr.Description,
                            Icon = displayAttr.Icon,
                            Group = displayAttr.Group,
                            Order = displayAttr.Order,
                            InputType = displayAttr.InputType,
                            IsMulti = displayAttr.IsMulti,

                            // Both of these were declared on the attribute and on this
                            // DTO but never copied across, so every consumer saw
                            // `required: false` regardless of what the settings class
                            // declared. The client cannot flag an unconfigured section
                            // without them.
                            Required = displayAttr.Required,
                            RequiredWhen = displayAttr.RequiredWhen,
                            Unit = displayAttr.Unit,
                            AllowedValues = displayAttr.AllowedValues,
                            MinValue = (displayAttr.MinValue == -1) ? null : displayAttr.MinValue,
                            MaxValue = (displayAttr.MaxValue == -1) ? null : displayAttr.MaxValue
                        };
#pragma warning restore S1244 // Floating point numbers should not be tested for equality
                    }

                    return meta;
                }).ToList();
            yield return new SettingMetadata
            {
                Key = key,
                ClassName = type.Name,
                DisplayName = displayName,
                Description = description,
                Icon = icon,
                Group = group,
                Order = order,
                Properties = new System.Collections.ObjectModel.ReadOnlyCollection<SettingPropertyMetadata>(props)
            };
        }
    }

    /// <summary>
    /// Returns metadata for all discovered settings groups for UI organization.
    /// Groups are derived from [SettingGroup] attributes on settings classes.
    /// If a group has no explicit attribute, it uses default ordering (100).
    /// </summary>
    public IEnumerable<SettingGroupMetadata> GetAllGroupMetadata()
    {
        // Collect all group definitions from SettingGroupAttribute
        Dictionary<string, SettingGroupMetadata> groups = new(StringComparer.OrdinalIgnoreCase);

        foreach (Type type in _settingTypes)
        {
            // Skip SystemSettings
            AppSettingAttribute? appAttr = type.GetCustomAttribute<AppSettingAttribute>();
            SystemSettingAttribute? sysAttr = type.GetCustomAttribute<SystemSettingAttribute>();
            if (sysAttr != null && appAttr == null)
            {
                continue;
            }

            // Check for SettingGroupAttribute
            SettingGroupAttribute? groupAttr = type.GetCustomAttribute<SettingGroupAttribute>();
            if (groupAttr != null)
            {
                string groupKey = groupAttr.GroupKey;

                // If we already have this group, keep the one with lower order
                if (groups.TryGetValue(groupKey, out SettingGroupMetadata? existing))
                {
                    if (groupAttr.Order < existing.Order)
                    {
                        groups[groupKey] = new SettingGroupMetadata
                        {
                            Key = groupKey,
                            DisplayName = groupAttr.DisplayName ?? groupKey,
                            Description = groupAttr.Description,
                            Icon = groupAttr.Icon,
                            Order = groupAttr.Order
                        };
                    }
                }
                else
                {
                    groups[groupKey] = new SettingGroupMetadata
                    {
                        Key = groupKey,
                        DisplayName = groupAttr.DisplayName ?? groupKey,
                        Description = groupAttr.Description,
                        Icon = groupAttr.Icon,
                        Order = groupAttr.Order
                    };
                }
            }

            // Also collect groups from SettingDisplay.Group that don't have explicit SettingGroupAttribute
            SettingDisplayAttribute? displayAttr = type.GetCustomAttribute<SettingDisplayAttribute>();
            if (displayAttr?.Group != null && !groups.ContainsKey(displayAttr.Group))
            {
                groups[displayAttr.Group] = new SettingGroupMetadata
                {
                    Key = displayAttr.Group,
                    DisplayName = displayAttr.Group,
                    Description = null,
                    Icon = null,
                    Order = 100 // Default order for undefined groups
                };
            }
        }

        return groups.Values.OrderBy(g => g.Order).ThenBy(g => g.DisplayName);
    }
}
