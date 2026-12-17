using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;

namespace Farm.Infrastructure.Tests.Services.Printers;

/// <summary>
/// Issue #4070: the skip-object map only draws a plate edge it can trust.
/// </summary>
public class PrintJobPlateAreaResolverTests
{
    private static readonly PrintJobObjectDto[] ObjectsOnPlate =
    [
        new("left", Center: new PrintJobPointDto(20, 20), Polygon: [new(10, 10), new(30, 10), new(30, 30)]),
        new("right", Center: new PrintJobPointDto(280, 290)),
    ];

    [Fact]
    public void Resolve_PrefersValidPrintablePolygonAndKeepsItEvenWhenObjectsFallOutside()
    {
        Printer printer = CreatePrinter(origin: 0, size: 300);
        printer.PrintablePolygonJson = """[{"x":5,"y":5},{"x":100,"y":5},{"x":100,"y":100}]""";

        PrintJobPlateAreaDto? area = PrintJobPlateAreaResolver.Resolve(printer, ObjectsOnPlate);

        area.Should().NotBeNull();
        area!.Source.Should().Be(PrintJobPlateAreaSource.PrintableArea);
        area.Polygon.Should().Equal(new PrintJobPointDto(5, 5), new PrintJobPointDto(100, 5), new PrintJobPointDto(100, 100));
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("""[{"x":0,"y":0},{"x":10,"y":0}]""")]
    [InlineData("""[{"x":0,"y":0},{"x":10,"y":0},{"x":"10","y":10}]""")]
    [InlineData("""[{"x":0,"y":0},{"x":1e309,"y":0},{"x":10,"y":10}]""")]
    [InlineData("""{"x":0,"y":0}""")]
    public void Resolve_WithUnusablePrintablePolygon_FallsBackToBuildVolume(string json)
    {
        Printer printer = CreatePrinter(origin: 0, size: 300);
        printer.PrintablePolygonJson = json;

        PrintJobPlateAreaDto? area = PrintJobPlateAreaResolver.Resolve(printer, ObjectsOnPlate);

        area.Should().NotBeNull();
        area!.Source.Should().Be(PrintJobPlateAreaSource.BuildVolume);
        area.Polygon.Should().Equal(
            new PrintJobPointDto(0, 0), new PrintJobPointDto(300, 0), new PrintJobPointDto(300, 300), new PrintJobPointDto(0, 300));
    }

    [Fact]
    public void Resolve_BuildVolumeAllowsPointsWithinToleranceOfTheEdge()
    {
        Printer printer = CreatePrinter(origin: -10, size: 200);
        PrintJobObjectDto[] objects = [new("edge", Center: new PrintJobPointDto(-11.9, 191.9))];

        PrintJobPlateAreaDto? area = PrintJobPlateAreaResolver.Resolve(printer, objects);

        area.Should().NotBeNull();
        area!.Polygon[0].Should().Be(new PrintJobPointDto(-10, -10));
        area.Polygon[2].Should().Be(new PrintJobPointDto(190, 190));
    }

    [Fact]
    public void Resolve_WhenAnObjectPointIsBeyondToleranceOfTheBuildVolume_FitsToObjects()
    {
        Printer printer = CreatePrinter(origin: 0, size: 300);
        PrintJobObjectDto[] objects = [new("outside", Polygon: [new(290, 290), new(302.5, 290), new(295, 295)])];

        PrintJobPlateAreaResolver.Resolve(printer, objects).Should().BeNull();
    }

    [Fact]
    public void Resolve_WithoutExplicitBedOrigin_FitsToObjects()
    {
        Printer printer = CreatePrinter(origin: 0, size: 300);
        printer.BedOriginY = null;

        PrintJobPlateAreaResolver.Resolve(printer, ObjectsOnPlate).Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(double.NaN)]
    public void Resolve_WithUnusableBuildVolumeSize_FitsToObjects(double size)
    {
        Printer printer = CreatePrinter(origin: 0, size: 300);
        printer.MaxBuildVolumeX = size;

        PrintJobPlateAreaResolver.Resolve(printer, ObjectsOnPlate).Should().BeNull();
    }

    private static Printer CreatePrinter(double origin, double size) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Voron",
        MaxBuildVolumeX = size,
        MaxBuildVolumeY = size,
        BedOriginX = origin,
        BedOriginY = origin,
    };
}
