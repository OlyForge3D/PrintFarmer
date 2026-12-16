using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.StorageManagement;

/// <summary>Resolves library files consistently for downloads, verification and dispatch.</summary>
public static class StoredGcodePath
{
    public static string? Resolve(IStoragePathService storagePaths, GcodeFile file, string? storedFileName = null)
    {
        ArgumentNullException.ThrowIfNull(storagePaths);
        ArgumentNullException.ThrowIfNull(file);
        string? fileName = storedFileName ?? file.FileName;
        if (string.IsNullOrWhiteSpace(fileName) ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(storagePaths.GetGcodeStorageDirectory()));
            string directory = string.IsNullOrWhiteSpace(file.FilePath) ? "/" : file.FilePath;

            // Chunked uploads store a physical directory. Virtual folders also start with '/'.
            string? absolute = Path.IsPathFullyQualified(directory) ? Path.GetFullPath(directory) : null;
            string physicalDirectory = absolute is not null && IsContained(root, absolute)
                ? absolute
                : Path.Join(root, directory.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string candidate = Path.GetFullPath(Path.Join(physicalDirectory, fileName));
            return IsContained(root, candidate) ? candidate : null;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Compares normalized absolute paths at a directory boundary.</summary>
    public static bool IsContained(string storageRoot, string candidate)
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string rootPrefix = Path.EndsInDirectorySeparator(storageRoot)
            ? storageRoot
            : storageRoot + Path.DirectorySeparatorChar;
        return string.Equals(storageRoot, candidate, comparison) || candidate.StartsWith(rootPrefix, comparison);
    }
}
