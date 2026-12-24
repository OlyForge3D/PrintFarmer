using System.Security.Cryptography;
using Farm.Infrastructure.Dtos.DataManagement;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Farm.Infrastructure.Tests.DataManagement;

/// <summary>
/// CatalogUpdateService detects remote catalog changes only by comparing manifest sha256 strings, so a
/// hash that drifts from its file silently stops that file from ever being delivered (issue #4044).
/// Current app versions read the v2 manifest; older versions hard-code the legacy manifest, so anything
/// it points at must stay seedable by pre-#1834 code.
/// </summary>
public class CatalogManifestIntegrityTests
{
    private const string SeedDirectory = "Data/seed";
    private const string LegacyManifest = "catalog-manifest.yaml";
    private const string CurrentManifest = "catalog-manifest.v2.yaml";
    private const string FrozenLegacyDirectory = "legacy/v1/";

    // NozzleType names understood by app versions that read the legacy manifest. Their seeder silently
    // maps any other value to Brass, which misclassifies hardened nozzles (issue #4044).
    private static readonly HashSet<string> LegacyNozzleTypes = new(StringComparer.Ordinal)
    {
        "Brass", "HardenedSteel", "StainlessSteel", "TungstenCarbide", "Abrasive", "Unknown",
    };

    // MotionType and PrinterBackend names understood by those versions. Their seeder skips unknown values
    // instead of misclassifying them, but a skipped value still leaves older deployments with stale data.
    private static readonly HashSet<string> LegacyMotionTypes = new(StringComparer.Ordinal)
    {
        "Cartesian", "CoreXY", "Delta", "Unknown",
    };

    private static readonly HashSet<string> LegacyPrinterBackends = new(StringComparer.Ordinal)
    {
        "Unknown", "Moonraker", "PrusaLink", "SDCP", "OctoPrint", "FlashForge",
    };

    public static TheoryData<string, string> ManifestEntries()
    {
        TheoryData<string, string> entries = [];
        foreach (string manifest in new[] { LegacyManifest, CurrentManifest })
        {
            foreach (string key in ReadManifest(manifest).Files.Keys)
            {
                entries.Add(manifest, key);
            }
        }

        return entries;
    }

    [Theory]
    [MemberData(nameof(ManifestEntries))]
    public void ManifestEntry_Sha256_MatchesLfNormalizedFileContent(string manifest, string key)
    {
        CatalogFileEntry entry = ReadManifest(manifest).Files[key];
        string actual = ComputeLfNormalizedSha256(Path.Join(SeedDirectory, entry.Path));

        entry.Sha256.Should().Be(actual, $"the {manifest} hash for '{key}' ({entry.Path}) must match its LF-normalized content");
    }

    [Fact]
    public void Manifests_ListTheSameEntries()
    {
        ReadManifest(LegacyManifest).Files.Keys.Should().BeEquivalentTo(ReadManifest(CurrentManifest).Files.Keys);
    }

    [Fact]
    public void CurrentManifest_NeverPointsAtFrozenLegacyCopies()
    {
        ReadManifest(CurrentManifest).Files.Values
            .Should().AllSatisfy(entry => entry.Path.Should().NotStartWith(FrozenLegacyDirectory));
    }

    [Fact]
    public void LegacyManifest_PointsAtCurrentFileOrFrozenCopy()
    {
        Dictionary<string, CatalogFileEntry> current = ReadManifest(CurrentManifest).Files;

        foreach ((string key, CatalogFileEntry entry) in ReadManifest(LegacyManifest).Files)
        {
            string[] allowed = [current[key].Path, FrozenLegacyDirectory + current[key].Path];
            entry.Path.Should().BeOneOf(allowed, $"legacy entry '{key}' must use the live file or its frozen copy");
        }
    }

    [Fact]
    public void LegacyManifest_NozzlesUseOnlyNozzleTypesOlderVersionsUnderstand()
    {
        CatalogFileEntry entry = ReadManifest(LegacyManifest).Files["nozzles"];
        List<NozzleModelSeedDto> nozzles = CreateDeserializer()
            .Deserialize<List<NozzleModelSeedDto>>(File.ReadAllText(Path.Join(SeedDirectory, entry.Path)));

        nozzles.Should().NotBeEmpty();
        nozzles.Select(nozzle => nozzle.NozzleType).Should().AllSatisfy(type => LegacyNozzleTypes.Should().Contain(type));
    }

    [Fact]
    public void LegacyManifest_PrinterModelsUseOnlyEnumValuesOlderVersionsUnderstand()
    {
        CatalogFileEntry entry = ReadManifest(LegacyManifest).Files["printer-models"];
        List<PrinterModelSeedDto> models = CreateDeserializer()
            .Deserialize<List<PrinterModelSeedDto>>(File.ReadAllText(Path.Join(SeedDirectory, entry.Path)));

        models.Should().NotBeEmpty();
        models.Select(model => model.MotionType).OfType<string>()
            .Should().AllSatisfy(type => LegacyMotionTypes.Should().Contain(type));
        models.Select(model => model.DefaultBackend).OfType<string>()
            .Should().AllSatisfy(backend => LegacyPrinterBackends.Should().Contain(backend));
    }

    private static CatalogManifest ReadManifest(string fileName) =>
        CreateDeserializer().Deserialize<CatalogManifest>(File.ReadAllText(Path.Join(SeedDirectory, fileName)));

    private static IDeserializer CreateDeserializer() => new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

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
