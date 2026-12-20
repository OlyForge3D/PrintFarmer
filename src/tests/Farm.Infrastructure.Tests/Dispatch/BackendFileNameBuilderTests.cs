using System.Text;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Queue.Dispatch;

namespace Farm.Infrastructure.Tests.Dispatch;

public sealed class BackendFileNameBuilderTests
{
    // Name shape from the production HTTP 414: the decoded "/usb/<name>" path was 123 bytes.
    private const string LongSlicedName =
        "Benchy_Calibration_Cube_Tolerance_Test-0-PLA_0.4n_0.2mm_MK4S_2h14m.gcode";

    [Fact]
    public void Build_PrusaLinkProductionName_UsesExactOriginalNameWithoutPrefix()
    {
        // Production 414: "/usb/pf-<32hex>-" + this name was 123 bytes; without a prefix it fits.
        string name = BackendFileNameBuilder.Build(LongSlicedName, PrinterBackend.PrusaLink);

        name.Should().Be(LongSlicedName);
        Encoding.UTF8.GetByteCount("/usb/" + name).Should().BeLessThanOrEqualTo(103);
    }

    [Fact]
    public void Build_PrusaLinkSameNameForDifferentAttempts_IsIdentical()
    {
        string first = BackendFileNameBuilder.Build("cube.gcode", PrinterBackend.PrusaLink);
        string second = BackendFileNameBuilder.Build("cube.gcode", PrinterBackend.PrusaLink);

        first.Should().Be("cube.gcode");
        second.Should().Be(first);
    }

    [Fact]
    public void Build_PrusaLinkOverlongName_FitsFirmwareBuffersAndKeepsStemStartAndExtension()
    {
        string requested = "Extra_" + LongSlicedName.Replace(".gcode", "_Variant_With_Much_More_Detail_Added.gcode");
        Encoding.UTF8.GetByteCount("/usb/" + requested).Should().BeGreaterThan(103);

        string name = BackendFileNameBuilder.Build(requested, PrinterBackend.PrusaLink);

        name.Should().StartWith("Extra_Benchy_Calibration").And.EndWith(".gcode");
        name.Should().NotStartWith("pf-");
        Encoding.UTF8.GetByteCount("/usb/" + name).Should().BeLessThanOrEqualTo(103);
        ("/api/v1/files/usb/" + Uri.EscapeDataString(name)).Length.Should().BeLessThan(168);
    }

    [Fact]
    public void Build_PrusaLinkMultibyteName_TruncatesOnRuneBoundariesWithinByteBudget()
    {
        string requested = string.Concat(Enumerable.Repeat("零件🙂", 30)) + ".bgcode";

        string name = BackendFileNameBuilder.Build(requested, PrinterBackend.PrusaLink);

        name.Should().StartWith("零件🙂").And.EndWith(".bgcode");
        BackendFileNameBuilder.FitsPrusaLink(name).Should().BeTrue();
        name.EnumerateRunes().Should().NotContain(Rune.ReplacementChar);
        Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(name)).Should().Be(name);
    }

    [Fact]
    public void Build_PrusaLinkUnsafeCharacters_AreReplaced()
    {
        string name = BackendFileNameBuilder.Build(
                        "a?b#c%d:e*f\"g<h>i|j\tl.gcode",
            PrinterBackend.PrusaLink);

        name.Should().Be("a_b_c_d_e_f_g_h_i_j_l.gcode");
        new Uri(new Uri("http://printer/"), "api/v1/files/usb/" + name).Query.Should().BeEmpty();
    }

    [Fact]
    public void Build_PrusaLinkPercentEncodingDominatedName_FitsRequestTargetIndependently()
    {
        string requested = string.Concat(Enumerable.Repeat("é ", 60)) + ".gcode";

        string name = BackendFileNameBuilder.Build(requested, PrinterBackend.PrusaLink);

        name.Should().StartWith("é").And.EndWith(".gcode");
        ("/api/v1/files/usb/" + Uri.EscapeDataString(name)).Length.Should().BeLessThan(168);
        new Uri(new Uri("http://printer/"), "api/v1/files/usb/" + name)
            .GetComponents(UriComponents.PathAndQuery, UriFormat.UriEscaped)
            .Length.Should().BeLessThan(168);
        Encoding.UTF8.GetByteCount("/usb/" + name).Should().BeLessThanOrEqualTo(103);
    }

    [Fact]
    public void Build_PrusaLinkUnpairedSurrogate_IsReplacedWithoutThrowing()
    {
        string name = BackendFileNameBuilder.Build("\uD800abc.gcode", PrinterBackend.PrusaLink);

        name.Should().Be("_abc.gcode");
    }

    [Fact]
    public void Build_PrusaLinkTrailingDots_AreTrimmedFromExtensionlessStem()
    {
        string name = BackendFileNameBuilder.Build("model..", PrinterBackend.PrusaLink);

        name.Should().Be("model");
    }

    [Fact]
    public void Build_PrusaLinkOversizedExtension_DropsExtensionRatherThanStem()
    {
        string name = BackendFileNameBuilder.Build(
                        "model." + new string('x', 120),
            PrinterBackend.PrusaLink);

        name.Should().Be("model");
        BackendFileNameBuilder.FitsPrusaLink(name).Should().BeTrue();
    }

    [Fact]
    public void Build_PrusaLinkLeadingSpaces_AreTrimmed()
    {
        string name = BackendFileNameBuilder.Build("  cube.gcode", PrinterBackend.PrusaLink);

        name.Should().Be("cube.gcode");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Build_PrusaLinkMissingName_FallsBackToDefaultName(string? requested)
    {
        string name = BackendFileNameBuilder.Build(requested, PrinterBackend.PrusaLink);

        name.Should().Be("print.gcode");
    }
    [Theory]
    [InlineData(PrinterBackend.Moonraker)]
    [InlineData(PrinterBackend.OctoPrint)]
    [InlineData(PrinterBackend.SDCP)]
    [InlineData(PrinterBackend.FlashForge)]
    [InlineData(PrinterBackend.Unknown)]
    public void Build_NonPrusaLinkBackends_UseSanitizedOriginalNameWithoutAttemptPrefix(PrinterBackend backend)
    {
        string name = BackendFileNameBuilder.Build(LongSlicedName, backend);

        name.Should().Be(LongSlicedName);
    }

    [Theory]
    [InlineData(PrinterBackend.Moonraker)]
    [InlineData(PrinterBackend.OctoPrint)]
    public void Build_NonPrusaLinkRepeatedDispatchOfSameFile_ReusesSameBackendName(PrinterBackend backend)
    {
        string first = BackendFileNameBuilder.Build("folder/cube.gcode", backend);
        string second = BackendFileNameBuilder.Build("folder/cube.gcode", backend);

        first.Should().Be("cube.gcode");
        second.Should().Be(first);
    }

    [Fact]
    public void Build_NonPrusaLinkVeryLongName_IsCappedAtDefaultLengthKeepingExtension()
    {
        string name = BackendFileNameBuilder.Build(new string('a', 400) + ".gcode", PrinterBackend.Moonraker);

        name.Should().Be(new string('a', BackendFileNameBuilder.DefaultMaxLength - ".gcode".Length) + ".gcode");
    }

    [Fact]
    public void Build_NonPrusaLinkNameAtDefaultLength_IsNotTruncated()
    {
        string requested = new string('b', BackendFileNameBuilder.DefaultMaxLength - ".gcode".Length) + ".gcode";

        BackendFileNameBuilder.Build(requested, PrinterBackend.OctoPrint).Should().Be(requested);
    }

    [Fact]
    public void Build_NonPrusaLinkOversizedExtension_IsCappedAtDefaultLength()
    {
        string requested = "a." + new string('x', 300);

        string name = BackendFileNameBuilder.Build(requested, PrinterBackend.Moonraker);

        name.Should().Be(requested[..BackendFileNameBuilder.DefaultMaxLength]);
    }

    [Theory]
    [InlineData("  part.bgcode  ", "part.bgcode")]
    [InlineData("part.", "part")]
    [InlineData("bad\tname\u0001.gcode", "bad_name_.gcode")]
    [InlineData("b*c?d|e<f>.gcode", "b_c_d_e_f_.gcode")]
    [InlineData(" .gcode", "print.gcode")]
    [InlineData("plain.gcode", "plain.gcode")]
    public void Build_PrusaConnectLocal_ProducesAPathTheServerAcceptsUnchanged(string requested, string expected)
    {
        string name = BackendFileNameBuilder.Build(requested, PrinterBackend.PrusaConnectLocal);

        name.Should().Be(expected);
        name.Should().Be(name.Trim()).And.NotEndWith(".");
        name.Any(char.IsControl).Should().BeFalse();
    }
}
