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
/// <remarks>
/// Apply keeps these invariants (VSQ-4350-13, -14, -15; see src/api/Data/seed/README.md):
/// <list type="number">
/// <item>One remote manifest snapshot is fetched per apply; planning, download verification and the commit all use it.</item>
/// <item>A seed file is replaced only if, re-read immediately before the atomic replace, it is absent or holds the
/// snapshot's bytes, the baseline manifest's bytes, or bytes the journal records this updater wrote. Only downloaded
/// bytes matching the snapshot hash are written.</item>
/// <item>Each write is journaled, with the pending-commit marker set, before it is made.</item>
/// <item>The journal shrinks only to hashes on disk: before the commit (obsolete hashes retired), and after the
/// commit and version row (listed paths dropped and the marker cleared, in one write).</item>
/// <item>The manifest is committed, with the snapshot's exact bytes, only after every listed file is converged or kept
/// and the database reseed has succeeded whenever files were written or a commit was pending.</item>
/// </list>
/// </remarks>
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

    // Hashes of files this updater wrote since the local manifest was last committed, plus a pending-commit marker.
    // An interrupted apply leaves the old manifest in place, so without this record its own writes would later look
    // like local edits, and the database could stay unseeded.
    private const string UpdaterWritesFileName = ".catalog-update-writes.json";

    private const int JournalFormatVersion = 2;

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
            CatalogVersion? current = await GetLatestAppliedVersionAsync(ct);
            result.CurrentVersion = current?.Version;

            RemoteSnapshot? snapshot = await FetchRemoteSnapshotAsync(ct);
            if (snapshot == null)
            {
                result.Error = "Unable to fetch remote catalog manifest. Check network connectivity.";
                _logger.LogWarning("[CatalogUpdate] Failed to fetch remote manifest");
                return result;
            }

            result.AvailableVersion = snapshot.Manifest.Version;

            // Check reports exactly what Apply would act on, using the same plan.
            LocalManifest local = await ReadLocalManifestAsync();
            UpdateJournal journal = await ReadJournalAsync();
            List<PlannedFile> plan = await PlanAsync(snapshot.Manifest, local.Manifest, journal);

            foreach (PlannedFile file in plan.Where(file => file.Action == PlanAction.Candidate))
            {
                result.ChangedFiles.Add(new CatalogFileChange
                {
                    FileName = file.Key,
                    Category = GetCategoryName(file.Key),
                    ChangeType = DescribeCandidate(file, local.Manifest),
                });
            }

            if (local.Manifest != null)
            {
                // A path the snapshot still lists, under any key, is not removed.
                Dictionary<string, string> remoteByPath = RemoteHashesByPath(snapshot.Manifest);
                foreach (string removedKey in local.Manifest.Files
                    .Where(entry => !remoteByPath.ContainsKey(LivePath(entry.Value.Path)))
                    .Select(entry => entry.Key))
                {
                    result.ChangedFiles.Add(new CatalogFileChange
                    {
                        FileName = removedKey,
                        Category = GetCategoryName(removedKey),
                        ChangeType = "Removed",
                    });
                }
            }

            result.UpdateAvailable = RequiresApply(plan, journal, local, snapshot, current);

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

    /// <summary>
    /// Applies one remote manifest snapshot following the invariants in the class remarks: plan, write each
    /// candidate only with fresh hash evidence, reseed, reduce the journal, commit the manifest, record the
    /// version, and only then clear the pending-commit marker.
    /// </summary>
    private async Task<CatalogUpdateApplyResult> ApplyUpdatesCoreAsync(CancellationToken ct)
    {
        _logger.LogInformation("[CatalogUpdate] Applying catalog updates...");

        CatalogUpdateApplyResult result = new();

        try
        {
            CatalogVersion? current = await GetLatestAppliedVersionAsync(ct);
            result.PreviousVersion = current?.Version;

            // One snapshot is planned, verified and committed. It is never refetched (VSQ-4350-14).
            RemoteSnapshot? snapshot = await FetchRemoteSnapshotAsync(ct);
            if (snapshot == null)
            {
                result.Error = "Unable to fetch remote catalog manifest. Check network connectivity.";
                return result;
            }

            CatalogManifest remote = snapshot.Manifest;
            LocalManifest local = await ReadLocalManifestAsync();
            UpdateJournal journal = await ReadJournalAsync();
            bool pendingAtStart = journal.PendingCommit;
            List<PlannedFile> plan = await PlanAsync(remote, local.Manifest, journal);

            if (!RequiresApply(plan, journal, local, snapshot, current))
            {
                result.Success = true;
                result.AppliedVersion = remote.Version;
                result.AppliedAt = current?.AppliedAt ?? DateTime.UtcNow;
                _logger.LogInformation("[CatalogUpdate] Catalog {Version} is already applied", remote.Version);
                return result;
            }

            List<string> keptFiles = plan.Where(file => file.Action == PlanAction.Kept).Select(file => file.Entry.Path).ToList();
            bool wroteFiles = false;
            foreach (PlannedFile file in plan.Where(file => file.Action == PlanAction.Candidate))
            {
                byte[] content = await DownloadFileAsync(file.Entry.Path, ct);
                string contentHash = ComputeLfNormalizedSha256(content);
                if (!HashEquals(contentHash, file.Entry.Sha256))
                {
                    throw new InvalidDataException(
                        $"Published content for {file.Entry.Path} does not match the catalog manifest being applied " +
                        $"(expected {file.Entry.Sha256}, downloaded {contentHash}). The catalog may have changed during " +
                        "the update; try again later.");
                }

                // I2: record the bytes before writing them, so an interruption never leaves unvouched updater bytes.
                journal.Record(file.Entry.Path, contentHash);
                await WriteJournalAsync(journal, ct);

                // I1: the file is re-read immediately before the replace (VSQ-4350-15).
                if (await SaveSeedFileIfStillTrustedAsync(file, content, local.Manifest, journal, ct))
                {
                    wroteFiles = true;
                    result.UpdatedCategories.Add(GetCategoryName(file.Key));
                }
                else
                {
                    _logger.LogWarning("[CatalogUpdate] Keeping {File}: it was edited locally during the update", file.Entry.Path);
                    keptFiles.Add(file.Entry.Path);
                }
            }

            if (keptFiles.Count > 0)
            {
                _logger.LogWarning(
                    "[CatalogUpdate] Kept {Count} locally modified seed file(s) unchanged: {Files}",
                    keptFiles.Count,
                    string.Join(", ", keptFiles));
            }

            // I4.2: seeding reads fixed paths, so it must follow every updater write, including an earlier
            // apply's that never committed (VSQ-4350-13).
            if (wroteFiles || pendingAtStart)
            {
                _logger.LogInformation("[CatalogUpdate] Re-seeding database with updated catalog data...");
                await _seedService.SeedAllAsync();
            }

            // I3(a): retire obsolete hashes before the commit (VSQ-4350-13).
            await ReduceJournalAsync(journal, remote, local.Manifest, ct);

            // I4: commit exactly the snapshot that was applied.
            if (local.CurrentChannelBytes == null || !local.CurrentChannelBytes.AsSpan().SequenceEqual(snapshot.Bytes))
            {
                await SaveFileAsync(ManifestFileName, snapshot.Bytes, ct);
            }

            DateTime appliedAt = DateTime.UtcNow;
            if (!string.Equals(current?.Version, remote.Version, StringComparison.Ordinal))
            {
                _context.CatalogVersions.Add(new CatalogVersion
                {
                    Id = Guid.NewGuid(),
                    Version = remote.Version,
                    ManifestHash = Convert.ToHexStringLower(SHA256.HashData(snapshot.Bytes)),
                    AppliedAt = appliedAt,
                    Source = "github"
                });
                await _context.SaveChangesAsync(ct);
            }

            // I3(b): the commit now vouches for every listed path.
            await FinishJournalAsync(journal, remote, ct);

            result.Success = true;
            result.AppliedVersion = remote.Version;
            result.AppliedAt = appliedAt;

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
        (CatalogManifest? current, byte[]? currentBytes) = await ReadLocalManifestFileAsync(ManifestFileName);
        if (current != null)
        {
            return new LocalManifest(current, currentBytes);
        }

        (CatalogManifest? legacy, _) = await ReadLocalManifestFileAsync(LegacyManifestFileName);
        if (legacy != null)
        {
            _logger.LogInformation("[CatalogUpdate] Using the legacy local manifest as the comparison baseline");
        }

        return new LocalManifest(legacy, CurrentChannelBytes: null);
    }

    private async Task<(CatalogManifest? Manifest, byte[]? Bytes)> ReadLocalManifestFileAsync(string fileName)
    {
        // Read directly: File.Exists reports false for paths it cannot access. Only absence means "no baseline";
        // an I/O or access error propagates, because planning without the baseline would strand files it vouches
        // for (VSQ-4350-18).
        string manifestPath = Path.Join(_seedDataPath, fileName);
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(manifestPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            _logger.LogWarning("[CatalogUpdate] Local manifest not found at {Path}", manifestPath);
            return (null, null);
        }

        try
        {
            return (ParseManifest(bytes), bytes);
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            // A corrupt manifest is treated as absent, so the next baseline (legacy, then none) is used.
            _logger.LogError(ex, "[CatalogUpdate] Ignoring unparseable local manifest {Path}: {Message}", manifestPath, ex.Message);
            return (null, null);
        }
    }

    private CatalogManifest? ParseManifest(byte[] bytes)
    {
        using StreamReader reader = new(new MemoryStream(bytes));
        return _yamlDeserializer.Deserialize<CatalogManifest>(reader.ReadToEnd());
    }

    /// <summary>
    /// Plans every entry the snapshot lists: converged files match it, candidates are absent or hold trusted
    /// bytes, and anything else is an operator edit that is kept.
    /// </summary>
    private async Task<List<PlannedFile>> PlanAsync(CatalogManifest remote, CatalogManifest? baseline, UpdateJournal journal)
    {
        List<PlannedFile> plan = [];
        foreach ((string key, CatalogFileEntry entry) in remote.Files)
        {
            string? localHash = await ReadLocalHashAsync(entry.Path);
            PlanAction action = localHash == null ? PlanAction.Candidate
                : HashEquals(localHash, entry.Sha256) ? PlanAction.Converged
                : IsTrusted(entry, localHash, baseline, journal) ? PlanAction.Candidate
                : PlanAction.Kept;
            plan.Add(new PlannedFile(key, entry, action, Exists: localHash != null));
        }

        return plan;
    }

    private static bool RequiresApply(
        List<PlannedFile> plan, UpdateJournal journal, LocalManifest local, RemoteSnapshot snapshot, CatalogVersion? current) =>
        plan.Any(file => file.Action == PlanAction.Candidate)
        || journal.PendingCommit
        || local.CurrentChannelBytes == null
        || !local.CurrentChannelBytes.AsSpan().SequenceEqual(snapshot.Bytes)
        || !string.Equals(current?.Version, snapshot.Manifest.Version, StringComparison.Ordinal);

    private static string DescribeCandidate(PlannedFile file, CatalogManifest? baseline) =>
        file.Exists || BaselineEntriesFor(baseline, file.Entry.Path).Any(entry => !HashEquals(entry.Sha256, file.Entry.Sha256))
            ? "Modified"
            : "New";

    /// <summary>
    /// Baseline entries that vouch for a live path: entries at that path, or at its frozen legacy copy, which is
    /// byte-identical to content once published at the live path. Matching is by path, never by manifest key, so a
    /// renamed key does not strand a file the baseline still vouches for (HCK-4350-01).
    /// </summary>
    private static IEnumerable<CatalogFileEntry> BaselineEntriesFor(CatalogManifest? baseline, string livePath) =>
        baseline?.Files.Values.Where(entry => string.Equals(LivePath(entry.Path), livePath, StringComparison.Ordinal))
            ?? Enumerable.Empty<CatalogFileEntry>();

    private static string LivePath(string manifestPath) =>
        manifestPath.StartsWith(FrozenLegacyDirectory, StringComparison.Ordinal)
            ? manifestPath[FrozenLegacyDirectory.Length..]
            : manifestPath;

    /// <summary>
    /// Bytes the updater may overwrite at a listed path: the snapshot's own content, a hash the local baseline
    /// recorded for that path, or bytes the journal says this updater wrote there.
    /// </summary>
    private static bool IsTrusted(CatalogFileEntry remoteEntry, string localHash, CatalogManifest? baseline, UpdateJournal journal)
    {
        if (HashEquals(localHash, remoteEntry.Sha256))
        {
            return true;
        }

        if (journal.Writes.TryGetValue(remoteEntry.Path, out HashSet<string>? writtenHashes) && writtenHashes.Contains(localHash))
        {
            return true;
        }

        return BaselineEntriesFor(baseline, remoteEntry.Path).Any(entry => HashEquals(entry.Sha256, localHash));
    }

    /// <summary>
    /// Replaces a seed file only if, re-read after the download and the temporary write, it is still absent or
    /// trusted. Returns <see langword="false"/> and keeps the file when it was edited in the meantime.
    /// </summary>
    private async Task<bool> SaveSeedFileIfStillTrustedAsync(
        PlannedFile file, byte[] content, CatalogManifest? baseline, UpdateJournal journal, CancellationToken ct)
    {
        string localPath = Path.Join(_seedDataPath, file.Entry.Path);
        string? directory = Path.GetDirectoryName(localPath);
        if (directory != null)
        {
            Directory.CreateDirectory(directory);
        }

        bool replaced = await WriteAtomicallyAsync(localPath, content, ct, async () =>
        {
            string? currentHash = await ReadLocalHashAsync(file.Entry.Path);
            return currentHash == null || IsTrusted(file.Entry, currentHash, baseline, journal);
        });

        if (replaced)
        {
            _logger.LogInformation("[CatalogUpdate] Saved {File} to {Path}", file.Entry.Path, localPath);
        }

        return replaced;
    }

    private async Task<string?> ReadLocalHashAsync(string relativePath)
    {
        try
        {
            return ComputeLfNormalizedSha256(await File.ReadAllBytesAsync(Path.Join(_seedDataPath, relativePath)));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static bool HashEquals(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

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

    private sealed record LocalManifest(CatalogManifest? Manifest, byte[]? CurrentChannelBytes);

    private sealed record RemoteSnapshot(byte[] Bytes, CatalogManifest Manifest);

    private enum PlanAction
    {
        Converged,
        Candidate,
        Kept,
    }

    private sealed record PlannedFile(string Key, CatalogFileEntry Entry, PlanAction Action, bool Exists);

    private sealed class UpdateJournal
    {
        public Dictionary<string, HashSet<string>> Writes { get; } = new(StringComparer.Ordinal);

        public bool PendingCommit { get; set; }

        public void Record(string path, string hash)
        {
            if (!Writes.TryGetValue(path, out HashSet<string>? hashes))
            {
                hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Writes[path] = hashes;
            }

            hashes.Add(hash);
            PendingCommit = true;
        }
    }

    private async Task<RemoteSnapshot?> FetchRemoteSnapshotAsync(CancellationToken ct)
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

            byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct);
            CatalogManifest? manifest = ParseManifest(bytes);
            return manifest == null ? null : new RemoteSnapshot(bytes, manifest);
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

    /// <summary>
    /// I3(a), before the commit: each journal entry shrinks to the hash now on disk if that is updater or
    /// published content, and is removed otherwise. A path the baseline listed and the snapshot drops keeps its
    /// current hash when it still holds baseline or journaled bytes, so a later reintroduction still converges.
    /// The pending-commit marker stays set until the commit and version row are recorded.
    /// </summary>
    private async Task ReduceJournalAsync(UpdateJournal journal, CatalogManifest remote, CatalogManifest? baseline, CancellationToken ct)
    {
        Dictionary<string, string> remoteByPath = RemoteHashesByPath(remote);
        foreach ((string path, HashSet<string> hashes) in journal.Writes.ToList())
        {
            string? currentHash = await ReadLocalHashAsync(path);
            bool updaterBytes = currentHash != null
                && (hashes.Contains(currentHash)
                    || (remoteByPath.TryGetValue(path, out string? remoteHash) && HashEquals(remoteHash, currentHash)));
            if (updaterBytes)
            {
                journal.Writes[path] = new HashSet<string>([currentHash!], StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                journal.Writes.Remove(path);
            }
        }

        foreach (CatalogFileEntry baselineEntry in baseline?.Files.Values ?? Enumerable.Empty<CatalogFileEntry>())
        {
            string livePath = LivePath(baselineEntry.Path);
            if (remoteByPath.ContainsKey(livePath))
            {
                continue;
            }

            string? currentHash = await ReadLocalHashAsync(livePath);
            if (currentHash != null
                && (HashEquals(currentHash, baselineEntry.Sha256)
                    || (journal.Writes.TryGetValue(livePath, out HashSet<string>? hashes) && hashes.Contains(currentHash))))
            {
                journal.Writes[livePath] = new HashSet<string>([currentHash], StringComparer.OrdinalIgnoreCase);
            }
        }

        journal.PendingCommit = true;
        await WriteJournalAsync(journal, ct);
    }

    /// <summary>
    /// I3(b), after the commit and version row: listed paths are vouched for by the committed manifest, unlisted
    /// entries keep their single current hash, and the pending-commit marker is cleared in the same write.
    /// </summary>
    private async Task FinishJournalAsync(UpdateJournal journal, CatalogManifest remote, CancellationToken ct)
    {
        Dictionary<string, string> remoteByPath = RemoteHashesByPath(remote);
        foreach (string path in journal.Writes.Keys.Where(remoteByPath.ContainsKey).ToList())
        {
            journal.Writes.Remove(path);
        }

        journal.PendingCommit = false;
        string journalPath = Path.Join(_seedDataPath, UpdaterWritesFileName);
        if (journal.Writes.Count > 0)
        {
            await WriteJournalAsync(journal, ct);
        }
        else if (File.Exists(journalPath))
        {
            File.Delete(journalPath);
        }
    }

    private static Dictionary<string, string> RemoteHashesByPath(CatalogManifest remote)
    {
        Dictionary<string, string> byPath = new(StringComparer.Ordinal);
        foreach (CatalogFileEntry entry in remote.Files.Values)
        {
            byPath.TryAdd(entry.Path, entry.Sha256);
        }

        return byPath;
    }

    private async Task<UpdateJournal> ReadJournalAsync()
    {
        UpdateJournal journal = new();
        string journalPath = Path.Join(_seedDataPath, UpdaterWritesFileName);

        // Open directly: File.Exists reports false for paths it cannot access, which would hide the journal.
        FileStream opened;
        try
        {
            opened = File.OpenRead(journalPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return journal;
        }

        await using FileStream stream = opened;
        try
        {
            using JsonDocument document = await JsonDocument.ParseAsync(stream);
            JsonElement root = document.RootElement;
            if (root.TryGetProperty("formatVersion", out JsonElement format) && format.GetInt32() == JournalFormatVersion)
            {
                foreach (JsonProperty entry in root.GetProperty("writes").EnumerateObject())
                {
                    AddHashes(journal, entry.Name, entry.Value);
                }

                journal.PendingCommit = root.GetProperty("pendingCommit").GetBoolean();
                return journal;
            }

            // Journals from before the marker existed may predate a reseed, so they are always pending.
            foreach (JsonProperty entry in root.EnumerateObject())
            {
                AddHashes(journal, entry.Name, entry.Value);
            }

            journal.PendingCommit = true;
            return journal;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            // A corrupt journal grants no trust, so interrupted-apply files are kept, but it may record writes that
            // were never seeded, so the next apply must reseed and commit. I/O and access errors are not caught: they
            // may be transient, and treating them as corruption would discard the journal for good (VSQ-4350-16).
            _logger.LogWarning(ex, "[CatalogUpdate] Ignoring unreadable update journal {Path}", journalPath);
            return new UpdateJournal { PendingCommit = true };
        }
    }

    private static void AddHashes(UpdateJournal journal, string path, JsonElement value)
    {
        IEnumerable<string?> hashes = value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(hash => hash.GetString())
            : [value.GetString()];
        foreach (string hash in hashes.OfType<string>())
        {
            journal.Record(path, hash);
        }
    }

    private async Task WriteJournalAsync(UpdateJournal journal, CancellationToken ct)
    {
        Directory.CreateDirectory(_seedDataPath);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            formatVersion = JournalFormatVersion,
            pendingCommit = journal.PendingCommit,
            writes = journal.Writes.ToDictionary(
                entry => entry.Key,
                entry => entry.Value.Order(StringComparer.Ordinal).ToArray(),
                StringComparer.Ordinal),
        });
        await WriteAtomicallyAsync(Path.Join(_seedDataPath, UpdaterWritesFileName), json, ct);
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
        string? directory = Path.GetDirectoryName(localPath);
        if (directory != null)
        {
            Directory.CreateDirectory(directory);
        }

        await WriteAtomicallyAsync(localPath, content, ct);
        _logger.LogInformation("[CatalogUpdate] Saved {File} to {Path}", relativePath, localPath);
    }

    /// <summary>
    /// Writes to a temporary file in the same directory, then replaces the target, so an interrupted write
    /// leaves the previous complete file in place instead of a partial one. When
    /// <paramref name="mayReplace"/> is given, it runs after the temporary file is complete and immediately before
    /// the replace; if it returns <see langword="false"/>, the target is left untouched.
    /// </summary>
    private async Task<bool> WriteAtomicallyAsync(string path, byte[] content, CancellationToken ct, Func<Task<bool>>? mayReplace = null)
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

            if (mayReplace != null && !await mayReplace())
            {
                return false;
            }

            await ReplaceFileAsync(tempPath, path);
            return true;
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

    private static string GetCategoryName(string fileName)
    {
        return FileCategoryNames.TryGetValue(fileName, out string? name) ? name : fileName;
    }
}
