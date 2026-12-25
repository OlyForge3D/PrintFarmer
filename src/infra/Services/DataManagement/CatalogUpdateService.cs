using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Dtos.DataManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Farm.Infrastructure.Services.DataManagement;

/// <inheritdoc/>
public class CatalogUpdateService : ICatalogUpdateService
{
    private const string DefaultGitHubBaseUrl = "https://raw.githubusercontent.com/OlyForge3D/PrintFarmer/main/src/api/Data/seed/";

    // Older app versions hard-code catalog-manifest.yaml, so content they cannot seed correctly is only
    // published through this newer manifest (issue #4044).
    private const string ManifestFileName = "catalog-manifest.v2.yaml";

    // Seed directories persisted from an older app version only have the legacy manifest. It is still the
    // best description of the local files, so it is the comparison baseline until v2 is applied (issue #4363).
    private const string LegacyManifestFileName = "catalog-manifest.yaml";

    // Legacy manifest entries may point at frozen copies of earlier published content under this folder.
    private const string FrozenLegacyDirectory = "legacy/v1/";

    // Hashes of files this updater wrote since the local manifest was last saved. An interrupted apply leaves
    // the old manifest in place, so without this record its own writes would later look like local edits.
    private const string UpdaterWritesFileName = ".catalog-update-writes.json";

    // Held exclusively for a whole apply, so updaters in separate processes sharing one seed volume never
    // interleave their writes. The file is never deleted: unlinking a lock file lets two holders lock different
    // files with the same name.
    private const string ApplyLockFileName = ".catalog-update.lock";

    private static readonly TimeSpan DefaultApplyLockTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxApplyLockTimeout = TimeSpan.FromHours(1);
    private static readonly TimeSpan ApplyLockPollInterval = TimeSpan.FromMilliseconds(100);

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ApplyGates = new(StringComparer.Ordinal);

    private static readonly Dictionary<string, string> FileCategoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["manufacturers"] = "Manufacturers",
        ["printer-models"] = "Printer Models",
        ["filament-types"] = "Filament Types",
        ["hotends"] = "Hotends",
        ["extruders"] = "Extruders",
        ["toolheads"] = "Toolheads",
        ["nozzles"] = "Nozzles",
        ["maintenance-tasks"] = "Maintenance Tasks",
        ["maintenance-components"] = "Maintenance Components",
        ["maintenance-plans"] = "Maintenance Plans"
    };

    private readonly AppDbContext _context;
    private readonly IDataSeedService _seedService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<CatalogUpdateService> _logger;
    private readonly string _seedDataPath;
    private readonly string _gitHubBaseUrl;
    private readonly TimeSpan _applyLockTimeout;
    private readonly IDeserializer _yamlDeserializer;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatalogUpdateService"/> class.
    /// </summary>
    /// <param name="context">Database context.</param>
    /// <param name="seedService">Seed data service for applying updates.</param>
    /// <param name="httpClientFactory">HTTP client factory for remote manifest fetch.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="configuration">Application configuration for seed data path.</param>
    public CatalogUpdateService(
        AppDbContext context,
        IDataSeedService seedService,
        IHttpClientFactory httpClientFactory,
        ILogger<CatalogUpdateService> logger,
        IConfiguration configuration)
    {
        _context = context;
        _seedService = seedService;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _seedDataPath = configuration["SeedData:Path"] ?? Path.Join(AppContext.BaseDirectory, "Data", "seed");
        _gitHubBaseUrl = configuration["CatalogUpdate:GitHubBaseUrl"] ?? DefaultGitHubBaseUrl;
        _applyLockTimeout = double.TryParse(
                configuration["CatalogUpdate:ApplyLockTimeoutSeconds"],
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out double lockSeconds) && double.IsFinite(lockSeconds) && lockSeconds >= 0
            ? TimeSpan.FromSeconds(Math.Min(lockSeconds, MaxApplyLockTimeout.TotalSeconds))
            : DefaultApplyLockTimeout;
        _yamlDeserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
    }

    /// <inheritdoc/>
    public async Task<CatalogUpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        _logger.LogInformation("[CatalogUpdate] Checking for catalog updates...");

        CatalogUpdateCheckResult result = new() { CheckedAt = DateTime.UtcNow };

        try
        {
            // Get current applied version
            CatalogVersion? current = await GetLatestAppliedVersionAsync(ct);
            result.CurrentVersion = current?.Version;

            // Read local manifest
            CatalogManifest? localManifest = (await ReadLocalManifestAsync()).Manifest;

            // Fetch remote manifest from GitHub
            CatalogManifest? remoteManifest = await FetchRemoteManifestAsync(ct);
            if (remoteManifest == null)
            {
                result.Error = "Unable to fetch remote catalog manifest. Check network connectivity.";
                _logger.LogWarning("[CatalogUpdate] Failed to fetch remote manifest");
                return result;
            }

            result.AvailableVersion = remoteManifest.Version;

            // Compare manifests
            if (localManifest != null && localManifest.Version == remoteManifest.Version)
            {
                // Same version — check individual file hashes for drift
                result.ChangedFiles = CompareManifests(localManifest, remoteManifest);
                result.UpdateAvailable = result.ChangedFiles.Count > 0;
            }
            else
            {
                // Different version or no local manifest — full comparison
                result.UpdateAvailable = true;
                if (localManifest != null)
                {
                    result.ChangedFiles = CompareManifests(localManifest, remoteManifest);
                }
                else
                {
                    // No local manifest — treat all remote files as new
                    foreach (KeyValuePair<string, CatalogFileEntry> entry in remoteManifest.Files)
                    {
                        result.ChangedFiles.Add(new CatalogFileChange
                        {
                            FileName = entry.Key,
                            Category = GetCategoryName(entry.Key),
                            ChangeType = "New"
                        });
                    }
                }
            }

            await AddJournaledDivergenceAsync(result.ChangedFiles, remoteManifest, await ReadUpdaterWritesAsync());
            result.UpdateAvailable |= result.ChangedFiles.Count > 0;

            _logger.LogInformation(
                "[CatalogUpdate] Check complete. Update available: {Available}, changed files: {Count}",
                result.UpdateAvailable,
                result.ChangedFiles.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CatalogUpdate] Error checking for updates: {Message}", ex.Message);
            result.Error = $"Error checking for updates: {ex.Message}";
        }

        return result;
    }

    /// <inheritdoc/>
    public async Task<CatalogUpdateApplyResult> ApplyUpdatesAsync(CancellationToken ct = default)
    {
        // Concurrent applies to one seed directory would overwrite each other's update record.
        SemaphoreSlim gate = ApplyGates.GetOrAdd(Path.GetFullPath(_seedDataPath), static _ => new SemaphoreSlim(1, 1));
        try
        {
            await gate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return new CatalogUpdateApplyResult { Error = "Catalog update was cancelled before it started." };
        }

        try
        {
            FileStream? applyLock;
            string? lockError;
            try
            {
                (applyLock, lockError) = await AcquireApplyLockAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return new CatalogUpdateApplyResult { Error = "Catalog update was cancelled before it started." };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(ex, "[CatalogUpdate] Could not open the seed directory lock: {Message}", ex.Message);
                return new CatalogUpdateApplyResult { Error = $"Error applying updates: {ex.Message}" };
            }

            if (applyLock == null)
            {
                return new CatalogUpdateApplyResult
                {
                    Error = "Another catalog update is applying to this seed directory, or its lock file cannot be " +
                        $"opened. Try again later. Last error: {lockError}",
                };
            }

            await using (applyLock)
            {
                return await ApplyUpdatesCoreAsync(ct);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Opens the seed directory's lock file exclusively, waiting up to the configured timeout for another
    /// process's apply to finish. Returns no lock, with the last open error, when it is still held after the wait.
    /// </summary>
    private async Task<(FileStream? Lock, string? LastError)> AcquireApplyLockAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_seedDataPath);
        string lockPath = Path.Join(_seedDataPath, ApplyLockFileName);
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None), null);
            }
            catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException and not PathTooLongException)
            {
                // A sharing violation (Windows) or held flock (Unix): another apply owns the directory.
                if (Stopwatch.GetElapsedTime(started) >= _applyLockTimeout)
                {
                    _logger.LogWarning(
                        ex,
                        "[CatalogUpdate] Seed directory {Path} is locked by another catalog update; giving up after {Seconds}s",
                        _seedDataPath,
                        _applyLockTimeout.TotalSeconds);
                    return (null, ex.Message);
                }
            }

            await Task.Delay(ApplyLockPollInterval, ct);
        }
    }

    private async Task<CatalogUpdateApplyResult> ApplyUpdatesCoreAsync(CancellationToken ct)
    {
        _logger.LogInformation("[CatalogUpdate] Applying catalog updates...");

        CatalogUpdateApplyResult result = new();

        try
        {
            // Get current version
            CatalogVersion? current = await GetLatestAppliedVersionAsync(ct);
            result.PreviousVersion = current?.Version;

            // Read local manifest for comparison
            LocalManifest local = await ReadLocalManifestAsync();
            CatalogManifest? localManifest = local.Manifest;

            // Fetch remote manifest
            CatalogManifest? remoteManifest = await FetchRemoteManifestAsync(ct);
            if (remoteManifest == null)
            {
                result.Error = "Unable to fetch remote catalog manifest. Check network connectivity.";
                return result;
            }

            // Determine which files changed
            List<CatalogFileChange> changes = localManifest != null
                ? CompareManifests(localManifest, remoteManifest)
                : remoteManifest.Files.Select(e => new CatalogFileChange
                {
                    FileName = e.Key,
                    Category = GetCategoryName(e.Key),
                    ChangeType = "New"
                }).ToList();

            // A journaled file can hold an interrupted apply's bytes even when its manifest entry did not change
            // (for example, the newer manifest reverted it), so it must be rewritten before the journal is cleared.
            Dictionary<string, HashSet<string>> updaterWrites = await ReadUpdaterWritesAsync();
            await AddJournaledDivergenceAsync(changes, remoteManifest, updaterWrites);

            if (changes.Count == 0)
            {
                if (!local.IsCurrentChannel)
                {
                    // Adopt the v2 manifest so later updates compare against it instead of the legacy baseline.
                    await SaveManifestAsync(ct);
                }

                result.Success = true;
                result.AppliedVersion = remoteManifest.Version;
                result.AppliedAt = DateTime.UtcNow;
                _logger.LogInformation("[CatalogUpdate] No file changes detected, but version updated");
            }
            else
            {
                // Download changed YAML files and overwrite local copies
                List<string> keptFiles = [];
                foreach (CatalogFileChange change in changes)
                {
                    if (change.ChangeType == "Removed")
                    {
                        continue; // Don't delete local files
                    }

                    if (!remoteManifest.Files.TryGetValue(change.FileName, out CatalogFileEntry? entry))
                    {
                        continue;
                    }

                    // Never overwrite a file the local baseline manifest (v2, or legacy before v2 is applied)
                    // does not vouch for. The saved v2 manifest records the published hash, not a kept
                    // file's local bytes, so a kept edit stays protected on every later update (#4363, #4373).
                    // Bytes this updater wrote during an interrupted apply are vouched for too (VSQ-4350-10).
                    if (!await IsSafeToOverwriteAsync(change.FileName, entry, localManifest, updaterWrites))
                    {
                        _logger.LogWarning(
                            "[CatalogUpdate] Keeping {File}: it differs from the published content and the local catalog baseline does not vouch for it",
                            entry.Path);
                        keptFiles.Add(entry.Path);
                        continue;
                    }

                    byte[] content = await DownloadFileAsync(entry.Path, ct);

                    // Record the write before making it, so an interruption can never leave unvouched updater bytes.
                    // Earlier hashes stay too: if this write is interrupted, the file still holds older updater bytes.
                    if (!updaterWrites.TryGetValue(entry.Path, out HashSet<string>? writtenHashes))
                    {
                        writtenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        updaterWrites[entry.Path] = writtenHashes;
                    }

                    writtenHashes.Add(ComputeLfNormalizedSha256(content));
                    await WriteUpdaterWritesAsync(updaterWrites, ct);
                    await SaveFileAsync(entry.Path, content, ct);
                    result.UpdatedCategories.Add(change.Category);
                }

                if (keptFiles.Count > 0)
                {
                    _logger.LogWarning(
                        "[CatalogUpdate] Kept {Count} locally modified seed file(s) unchanged: {Files}",
                        keptFiles.Count,
                        string.Join(", ", keptFiles));
                }

                // Download the updated manifest itself
                await SaveManifestAsync(ct);

                // Re-seed the database with updated YAML files
                _logger.LogInformation("[CatalogUpdate] Re-seeding database with updated catalog data...");
                await _seedService.SeedAllAsync();

                result.Success = true;
                result.AppliedVersion = remoteManifest.Version;
                result.AppliedAt = DateTime.UtcNow;
            }

            // Record the applied version
            string manifestHash = await ComputeLocalManifestHashAsync();
            _context.CatalogVersions.Add(new CatalogVersion
            {
                Id = Guid.NewGuid(),
                Version = remoteManifest.Version,
                ManifestHash = manifestHash,
                AppliedAt = result.AppliedAt,
                Source = "github"
            });
            await _context.SaveChangesAsync(ct);

            _logger.LogInformation(
                "[CatalogUpdate] Update applied successfully. Version: {Version}, Categories: {Categories}",
                result.AppliedVersion,
                string.Join(", ", result.UpdatedCategories));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CatalogUpdate] Error applying updates: {Message}", ex.Message);
            result.Error = $"Error applying updates: {ex.Message}";
        }

        return result;
    }

    /// <inheritdoc/>
    public async Task<CatalogVersionDto?> GetCurrentVersionAsync(CancellationToken ct = default)
    {
        CatalogVersion? version = await GetLatestAppliedVersionAsync(ct);
        if (version == null)
        {
            return null;
        }

        return new CatalogVersionDto
        {
            Version = version.Version,
            AppliedAt = version.AppliedAt,
            Source = version.Source
        };
    }

    private async Task<CatalogVersion?> GetLatestAppliedVersionAsync(CancellationToken ct)
    {
        return await _context.CatalogVersions
            .OrderByDescending(v => v.AppliedAt)
            .FirstOrDefaultAsync(ct);
    }

    private async Task<LocalManifest> ReadLocalManifestAsync()
    {
        CatalogManifest? current = await ReadLocalManifestFileAsync(ManifestFileName);
        if (current != null)
        {
            return new LocalManifest(current, IsCurrentChannel: true);
        }

        CatalogManifest? legacy = await ReadLocalManifestFileAsync(LegacyManifestFileName);
        if (legacy != null)
        {
            _logger.LogInformation("[CatalogUpdate] Using the legacy local manifest as the comparison baseline");
        }

        return new LocalManifest(legacy, IsCurrentChannel: false);
    }

    private async Task<CatalogManifest?> ReadLocalManifestFileAsync(string fileName)
    {
        string manifestPath = Path.Join(_seedDataPath, fileName);
        if (!File.Exists(manifestPath))
        {
            _logger.LogWarning("[CatalogUpdate] Local manifest not found at {Path}", manifestPath);
            return null;
        }

        try
        {
            string yaml = await File.ReadAllTextAsync(manifestPath);
            return _yamlDeserializer.Deserialize<CatalogManifest>(yaml);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CatalogUpdate] Error reading local manifest: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// A local file may be replaced when it is absent, already matches the remote content, still matches
    /// the hash the local baseline manifest recorded for it, or still holds the bytes this updater last wrote
    /// there. The baseline entry must describe the same path, or a frozen legacy copy of it: frozen copies are
    /// byte-identical to content once published at the live path. Anything else is treated as a local edit.
    /// </summary>
    private async Task<bool> IsSafeToOverwriteAsync(
        string key, CatalogFileEntry remoteEntry, CatalogManifest? baseline, Dictionary<string, HashSet<string>> updaterWrites)
    {
        string localPath = Path.Join(_seedDataPath, remoteEntry.Path);
        if (!File.Exists(localPath))
        {
            return true;
        }

        string localHash = ComputeLfNormalizedSha256(await File.ReadAllBytesAsync(localPath));
        if (string.Equals(localHash, remoteEntry.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (updaterWrites.TryGetValue(remoteEntry.Path, out HashSet<string>? writtenHashes) && writtenHashes.Contains(localHash))
        {
            return true;
        }

        return baseline != null
            && baseline.Files.TryGetValue(key, out CatalogFileEntry? baselineEntry)
            && (string.Equals(baselineEntry.Path, remoteEntry.Path, StringComparison.Ordinal)
                || string.Equals(baselineEntry.Path, FrozenLegacyDirectory + remoteEntry.Path, StringComparison.Ordinal))
            && string.Equals(baselineEntry.Sha256, localHash, StringComparison.OrdinalIgnoreCase);
    }

    private static string ComputeLfNormalizedSha256(byte[] bytes)
    {
        using MemoryStream normalized = new(bytes.Length);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\r' && i + 1 < bytes.Length && bytes[i + 1] == (byte)'\n')
            {
                continue;
            }

            normalized.WriteByte(bytes[i]);
        }

        return Convert.ToHexStringLower(SHA256.HashData(normalized.ToArray()));
    }

    private sealed record LocalManifest(CatalogManifest? Manifest, bool IsCurrentChannel);

    private async Task<CatalogManifest?> FetchRemoteManifestAsync(CancellationToken ct)
    {
        try
        {
            using HttpClient client = _httpClientFactory.CreateClient("CatalogUpdate");
            string url = _gitHubBaseUrl + ManifestFileName;
            _logger.LogInformation("[CatalogUpdate] Fetching remote manifest from {Url}", url);

            HttpResponseMessage response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("[CatalogUpdate] Remote manifest fetch failed with status {Status}", response.StatusCode);
                return null;
            }

            string yaml = await response.Content.ReadAsStringAsync(ct);
            return _yamlDeserializer.Deserialize<CatalogManifest>(yaml);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "[CatalogUpdate] Network error fetching remote manifest: {Message}", ex.Message);
            return null;
        }
        catch (TaskCanceledException)
        {
            _logger.LogWarning("[CatalogUpdate] Remote manifest fetch timed out");
            return null;
        }
    }

    private async Task SaveManifestAsync(CancellationToken ct)
    {
        byte[] manifestBytes = await DownloadFileAsync(ManifestFileName, ct);
        await SaveFileAsync(ManifestFileName, manifestBytes, ct);
        await PruneUpdaterWritesAsync(manifestBytes, ct);
    }

    /// <summary>
    /// After a manifest is saved, every listed file has converged or is kept as a local edit, so its journal entry
    /// is dropped. An unlisted file still holding journaled bytes keeps its entry: if a later manifest lists that
    /// path again, those bytes must still be recognised as the updater's own.
    /// </summary>
    private async Task PruneUpdaterWritesAsync(byte[] savedManifestBytes, CancellationToken ct)
    {
        string journalPath = Path.Join(_seedDataPath, UpdaterWritesFileName);
        if (!File.Exists(journalPath))
        {
            return;
        }

        CatalogManifest? saved;
        try
        {
            using StreamReader reader = new(new MemoryStream(savedManifestBytes));
            saved = _yamlDeserializer.Deserialize<CatalogManifest>(await reader.ReadToEndAsync(ct));
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            // Without a readable manifest nothing can be proven converged, so keep the whole journal.
            _logger.LogWarning(ex, "[CatalogUpdate] Keeping the update journal: the saved manifest could not be parsed");
            return;
        }

        HashSet<string> listedPaths = new(
            saved?.Files.Values.Select(entry => entry.Path) ?? [], StringComparer.Ordinal);
        Dictionary<string, HashSet<string>> retained = new(StringComparer.Ordinal);
        foreach ((string path, HashSet<string> hashes) in await ReadUpdaterWritesAsync())
        {
            string localPath = Path.Join(_seedDataPath, path);
            if (listedPaths.Contains(path) || !File.Exists(localPath))
            {
                continue;
            }

            if (hashes.Contains(ComputeLfNormalizedSha256(await File.ReadAllBytesAsync(localPath, ct))))
            {
                retained[path] = hashes;
            }
        }

        if (retained.Count > 0)
        {
            await WriteUpdaterWritesAsync(retained, ct);
        }
        else
        {
            File.Delete(journalPath);
        }
    }

    private async Task<Dictionary<string, HashSet<string>>> ReadUpdaterWritesAsync()
    {
        Dictionary<string, HashSet<string>> writes = new(StringComparer.Ordinal);
        string journalPath = Path.Join(_seedDataPath, UpdaterWritesFileName);
        if (!File.Exists(journalPath))
        {
            return writes;
        }

        try
        {
            await using FileStream stream = File.OpenRead(journalPath);
            Dictionary<string, JsonElement>? entries = await JsonSerializer.DeserializeAsync<Dictionary<string, JsonElement>>(stream);
            foreach ((string path, JsonElement value) in entries ?? [])
            {
                // Journals written before hashes were accumulated hold a single hash string per path.
                IEnumerable<string?> hashes = value.ValueKind == JsonValueKind.Array
                    ? value.EnumerateArray().Select(hash => hash.GetString())
                    : [value.GetString()];
                writes[path] = new HashSet<string>(hashes.OfType<string>(), StringComparer.OrdinalIgnoreCase);
            }

            return writes;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // Without the record, interrupted-apply files are kept rather than overwritten.
            _logger.LogWarning(ex, "[CatalogUpdate] Ignoring unreadable update journal {Path}", journalPath);
            return new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        }
    }

    private async Task WriteUpdaterWritesAsync(Dictionary<string, HashSet<string>> writes, CancellationToken ct)
    {
        Directory.CreateDirectory(_seedDataPath);
        await WriteAtomicallyAsync(
            Path.Join(_seedDataPath, UpdaterWritesFileName), JsonSerializer.SerializeToUtf8Bytes(writes), ct);
    }

    /// <summary>
    /// Adds a change for every listed file that still holds bytes this updater journaled but differs from the
    /// published content, even when its manifest entry did not change. Clearing the journal without rewriting
    /// such a file would turn the updater's own bytes into an apparent local edit (VSQ-4350-11).
    /// </summary>
    private async Task AddJournaledDivergenceAsync(
        List<CatalogFileChange> changes, CatalogManifest remoteManifest, Dictionary<string, HashSet<string>> updaterWrites)
    {
        if (updaterWrites.Count == 0)
        {
            return;
        }

        HashSet<string> changedKeys = new(changes.Select(change => change.FileName), StringComparer.Ordinal);
        foreach ((string key, CatalogFileEntry entry) in remoteManifest.Files)
        {
            if (changedKeys.Contains(key) || !updaterWrites.TryGetValue(entry.Path, out HashSet<string>? writtenHashes))
            {
                continue;
            }

            string localPath = Path.Join(_seedDataPath, entry.Path);
            if (!File.Exists(localPath))
            {
                continue;
            }

            string localHash = ComputeLfNormalizedSha256(await File.ReadAllBytesAsync(localPath));
            if (writtenHashes.Contains(localHash) && !string.Equals(localHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                changes.Add(new CatalogFileChange { FileName = key, Category = GetCategoryName(key), ChangeType = "Modified" });
            }
        }
    }

    private async Task<byte[]> DownloadFileAsync(string relativePath, CancellationToken ct)
    {
        try
        {
            using HttpClient client = _httpClientFactory.CreateClient("CatalogUpdate");
            string url = _gitHubBaseUrl + relativePath;
            _logger.LogInformation("[CatalogUpdate] Downloading {File} from {Url}", relativePath, url);

            HttpResponseMessage response = await client.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();

            // Save the published bytes unchanged: manifest hashes cover them, so re-encoding (e.g. dropping a
            // BOM) would make an unedited file look locally modified to later updates (#4373).
            return await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[CatalogUpdate] Error downloading {File}: {Message}", relativePath, ex.Message);
            throw;
        }
    }

    private async Task SaveFileAsync(string relativePath, byte[] content, CancellationToken ct)
    {
        string localPath = Path.Join(_seedDataPath, relativePath);

        // Ensure directory exists
        string? directory = Path.GetDirectoryName(localPath);
        if (directory != null && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await WriteAtomicallyAsync(localPath, content, ct);
        _logger.LogInformation("[CatalogUpdate] Saved {File} to {Path}", relativePath, localPath);
    }

    /// <summary>
    /// Writes to a temporary file in the same directory, then replaces the target, so an interrupted write
    /// leaves the previous complete file in place instead of a partial one.
    /// </summary>
    private async Task WriteAtomicallyAsync(string path, byte[] content, CancellationToken ct)
    {
        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            FileStreamOptions options = new()
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough,
            };
            await using (FileStream stream = new(tempPath, options))
            {
                await stream.WriteAsync(content, ct);
                await stream.FlushAsync(ct);
            }

            await ReplaceFileAsync(tempPath, path);
        }
        finally
        {
            DeleteTempFile(tempPath);
        }
    }

    // Best effort: a failed cleanup must not mask the write's own error. Seed readers ignore *.tmp files.
    private void DeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "[CatalogUpdate] Could not delete temporary file {Path}", tempPath);
        }
    }

    /// <summary>
    /// Atomically replaces <paramref name="destinationPath"/> with a completed temporary file.
    /// </summary>
    protected virtual Task ReplaceFileAsync(string tempPath, string destinationPath)
    {
        File.Move(tempPath, destinationPath, overwrite: true);
        return Task.CompletedTask;
    }

    private async Task<string> ComputeLocalManifestHashAsync()
    {
        string manifestPath = Path.Join(_seedDataPath, ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return string.Empty;
        }

        byte[] bytes = await File.ReadAllBytesAsync(manifestPath);
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }

    private List<CatalogFileChange> CompareManifests(CatalogManifest local, CatalogManifest remote)
    {
        List<CatalogFileChange> changes = [];

        // Check for modified or new files in remote
        foreach (KeyValuePair<string, CatalogFileEntry> remoteEntry in remote.Files)
        {
            if (local.Files.TryGetValue(remoteEntry.Key, out CatalogFileEntry? localEntry))
            {
                if (!string.Equals(localEntry.Sha256, remoteEntry.Value.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    changes.Add(new CatalogFileChange
                    {
                        FileName = remoteEntry.Key,
                        Category = GetCategoryName(remoteEntry.Key),
                        ChangeType = "Modified"
                    });
                }
                else if (!File.Exists(Path.Join(_seedDataPath, remoteEntry.Value.Path)))
                {
                    // A listed file deleted locally is restored even when its published hash is unchanged (#4373).
                    changes.Add(new CatalogFileChange
                    {
                        FileName = remoteEntry.Key,
                        Category = GetCategoryName(remoteEntry.Key),
                        ChangeType = "New"
                    });
                }
            }
            else
            {
                changes.Add(new CatalogFileChange
                {
                    FileName = remoteEntry.Key,
                    Category = GetCategoryName(remoteEntry.Key),
                    ChangeType = "New"
                });
            }
        }

        // Check for removed files (in local but not in remote)
        foreach (KeyValuePair<string, CatalogFileEntry> localEntry in local.Files.Where(localEntry => !remote.Files.ContainsKey(localEntry.Key)))
        {
            changes.Add(new CatalogFileChange
            {
                FileName = localEntry.Key,
                Category = GetCategoryName(localEntry.Key),
                ChangeType = "Removed"
            });
        }

        return changes;
    }

    private static string GetCategoryName(string fileName)
    {
        return FileCategoryNames.TryGetValue(fileName, out string? name) ? name : fileName;
    }
}
