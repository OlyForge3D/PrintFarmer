using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.StorageManagement;
using Moq;

namespace Farm.Modules.Gcode.Tests.Services.Gcode;

public sealed class StoredGcodePathTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "stored-gcode-path", Guid.NewGuid().ToString("N"));

    public StoredGcodePathTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void VirtualFolderSpellingTheStorageRoot_ResolvesWhereTheCopyWroteTheBytes()
    {
        // Virtual folders are only fully qualified paths on Unix, where '/data/gcode' can equal the root.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string nested = _root + "/inner";
        string written = Path.Join(_root, nested.TrimStart('/'), "copy.gcode");
        Directory.CreateDirectory(Path.GetDirectoryName(written)!);
        File.WriteAllText(written, "G28");

        Assert.Equal(written, StoredGcodePath.Resolve(Storage(), Asset(nested, "copy.gcode")));
    }

    [Fact]
    public void LegacyPhysicalDirectoryInsideTheRoot_StillResolvesPhysically()
    {
        string physical = Path.Join(_root, "uploads");
        Directory.CreateDirectory(physical);
        string written = Path.Join(physical, "upload.gcode");
        File.WriteAllText(written, "G28");

        Assert.Equal(written, StoredGcodePath.Resolve(Storage(), Asset(physical, "upload.gcode")));
    }

    [Fact]
    public void VirtualFolder_ResolvesUnderTheStorageRoot()
    {
        Assert.Equal(
            Path.GetFullPath(Path.Join(_root, "prints", "copy.gcode")),
            StoredGcodePath.Resolve(Storage(), Asset("/prints", "copy.gcode")));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private IStoragePathService Storage() =>
        Mock.Of<IStoragePathService>(x => x.GetGcodeStorageDirectory() == _root);

    private static GcodeFile Asset(string directory, string name) =>
        new() { Id = Guid.NewGuid(), FileName = name, Name = name, FilePath = directory };
}
