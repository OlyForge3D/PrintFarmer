using System.Security.Cryptography;
using Farm.Infrastructure.Dtos.DataManagement;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Farm.Infrastructure.Tests.DataManagement;

/// <summary>
/// CatalogUpdateService detects remote catalog changes only by comparing manifest sha256 strings, so a
/// hash that drifts from its file silently stops that file from ever being delivered (issue #4044).
/// </summary>
public class CatalogManifestIntegrityTests
{
    private const string SeedDirectory = "Data/seed";

    /// <summary>
    /// Entries deliberately published at an older content hash. Each hold pins both the published hash and
    /// the current content hash, so any edit to a held file fails until someone re-reviews the hold.
    /// </summary>
    private static readonly Dictionary<string, HeldEntry> HeldHashes = new(StringComparer.Ordinal)
    {
        // #4044: the current nozzles.yaml (from #1834) uses nozzleType Diamond. Pre-#1834 app code falls back
        // to Brass for unknown types, so offering it remotely would misclassify those nozzles as not hardened.
        // Old clients ignore unknown manifest fields, so only lift this hold once #4044 provides a gate they
        // respect, or support for pre-#1834 deployments is deliberately ended.
        ["nozzles"] = new(
            Published: "4e108150d612de27df0d5ee13a79d0fd2a9920c37224395624014d350e621558",
            CurrentContent: "f6c76e69506e780dff4c311fa681934c59860df429ef4690530665728c3bc1b1"),
    };

    public static TheoryData<string> ManifestEntryKeys()
    {
        TheoryData<string> keys = [];
        foreach (string key in ReadManifest().Files.Keys)
        {
            keys.Add(key);
        }

        return keys;
    }

    [Theory]
    [MemberData(nameof(ManifestEntryKeys))]
    public void ManifestEntry_Sha256_MatchesLfNormalizedFileContent(string key)
    {
        CatalogFileEntry entry = ReadManifest().Files[key];
        string actual = ComputeLfNormalizedSha256(Path.Join(SeedDirectory, entry.Path));

        if (HeldHashes.TryGetValue(key, out HeldEntry? held))
        {
            entry.Sha256.Should().Be(held.Published, $"'{key}' is held; change its manifest hash only together with the hold");
            actual.Should().Be(held.CurrentContent, $"'{key}' ({entry.Path}) changed while held; re-review the hold before updating its pinned content hash");
            return;
        }

        entry.Sha256.Should().Be(actual, $"the manifest hash for '{key}' ({entry.Path}) must match its LF-normalized content");
    }

    [Fact]
    public void HeldHashes_ReferToManifestEntriesAndAreStillNeeded()
    {
        ReadManifest().Files.Keys.Should().Contain(HeldHashes.Keys);
        HeldHashes.Should().AllSatisfy(hold => hold.Value.CurrentContent.Should().NotBe(hold.Value.Published, $"'{hold.Key}' content matches its published hash, so remove the obsolete hold"));
    }

    private sealed record HeldEntry(string Published, string CurrentContent);

    private static CatalogManifest ReadManifest()
    {
        IDeserializer deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();

        return deserializer.Deserialize<CatalogManifest>(File.ReadAllText(Path.Join(SeedDirectory, "catalog-manifest.yaml")));
    }

    private static string ComputeLfNormalizedSha256(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        List<byte> normalized = new(bytes.Length);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\r' && i + 1 < bytes.Length && bytes[i + 1] == (byte)'\n')
            {
                continue;
            }

            normalized.Add(bytes[i]);
        }

        return Convert.ToHexStringLower(SHA256.HashData(normalized.ToArray()));
    }
}
