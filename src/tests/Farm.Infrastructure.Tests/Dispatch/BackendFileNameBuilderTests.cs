using System.Text;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Queue.Dispatch;
using FluentAssertions;

namespace Farm.Infrastructure.Tests.Dispatch;

public sealed class BackendFileNameBuilderTests
{
    // Name shape from the production HTTP 414: the decoded "/usb/<name>" path was 123 bytes.
    private const string LongSlicedName =
        "Benchy_Calibration_Cube_Tolerance_Test-0-PLA_0.4n_0.2mm_MK4S_2h14m.gcode";

    [Fact]
    public void Build_PrusaLinkLongName_FitsFirmwareBuffersAndKeepsIdentityPrefixAndExtension()
    {
        Guid attemptId = Guid.NewGuid();
        string prefix = $"pf-{attemptId:N}-";
        ("/usb/" + prefix + LongSlicedName).Length.Should().BeGreaterThan(103);

        string name = BackendFileNameBuilder.Build(attemptId, LongSlicedName, PrinterBackend.PrusaLink);

        name.Should().StartWith(prefix);
        name.Should().EndWith(".gcode");
        Encoding.UTF8.GetByteCount("/usb/" + name).Should().BeLessThanOrEqualTo(103);
        ("/api/v1/files/usb/" + Uri.EscapeDataString(name)).Length.Should().BeLessThan(168);
        name[prefix.Length..].Should().StartWith("Benchy_Calibration");
    }

    [Fact]
    public void Build_PrusaLinkShortName_IsUnchanged()
    {
        Guid attemptId = Guid.NewGuid();

        string name = BackendFileNameBuilder.Build(attemptId, "cube.gcode", PrinterBackend.PrusaLink);

        name.Should().Be($"pf-{attemptId:N}-cube.gcode");
    }

    [Fact]
    public void Build_PrusaLinkMultibyteName_TruncatesOnRuneBoundariesWithinByteBudget()
    {
        Guid attemptId = Guid.NewGuid();
        string requested = string.Concat(Enumerable.Repeat("零件🙂", 30)) + ".bgcode";

        string name = BackendFileNameBuilder.Build(attemptId, requested, PrinterBackend.PrusaLink);

        name.Should().StartWith($"pf-{attemptId:N}-").And.EndWith(".bgcode");
        BackendFileNameBuilder.FitsPrusaLink(name).Should().BeTrue();
        name.EnumerateRunes().Should().NotContain(Rune.ReplacementChar);
        Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(name)).Should().Be(name);
    }

    [Fact]
    public void Build_PrusaLinkUnsafeCharacters_AreReplaced()
    {
        Guid attemptId = Guid.NewGuid();

        string name = BackendFileNameBuilder.Build(
            attemptId,
            "a?b#c%d:e*f\"g<h>i|j\tl.gcode",
            PrinterBackend.PrusaLink);

        name[$"pf-{attemptId:N}-".Length..].Should().Be("a_b_c_d_e_f_g_h_i_j_l.gcode");
        new Uri(new Uri("http://printer/"), "api/v1/files/usb/" + name).Query.Should().BeEmpty();
    }

    [Fact]
    public void Build_PrusaLinkPercentEncodingDominatedName_FitsRequestTargetIndependently()
    {
        Guid attemptId = Guid.NewGuid();
        string requested = string.Concat(Enumerable.Repeat("é ", 60)) + ".gcode";

        string name = BackendFileNameBuilder.Build(attemptId, requested, PrinterBackend.PrusaLink);

        name.Should().StartWith($"pf-{attemptId:N}-").And.EndWith(".gcode");
        ("/api/v1/files/usb/" + Uri.EscapeDataString(name)).Length.Should().BeLessThan(168);
        new Uri(new Uri("http://printer/"), "api/v1/files/usb/" + name)
            .GetComponents(UriComponents.PathAndQuery, UriFormat.UriEscaped)
            .Length.Should().BeLessThan(168);
        Encoding.UTF8.GetByteCount("/usb/" + name).Should().BeLessThanOrEqualTo(103);
    }

    [Fact]
    public void Build_PrusaLinkUnpairedSurrogate_IsReplacedWithoutThrowing()
    {
        Guid attemptId = Guid.NewGuid();

        string name = BackendFileNameBuilder.Build(attemptId, "\uD800abc.gcode", PrinterBackend.PrusaLink);

        name.Should().Be($"pf-{attemptId:N}-_abc.gcode");
    }

    [Fact]
    public void Build_PrusaLinkTrailingDots_AreTrimmedFromExtensionlessStem()
    {
        Guid attemptId = Guid.NewGuid();

        string name = BackendFileNameBuilder.Build(attemptId, "model..", PrinterBackend.PrusaLink);

        name.Should().EndWith("-model");
    }

    [Fact]
    public void Build_PrusaLinkOversizedExtension_DropsExtensionRatherThanPrefix()
    {
        Guid attemptId = Guid.NewGuid();

        string name = BackendFileNameBuilder.Build(
            attemptId,
            "model." + new string('x', 120),
            PrinterBackend.PrusaLink);

        name.Should().Be($"pf-{attemptId:N}-model");
        BackendFileNameBuilder.FitsPrusaLink(name).Should().BeTrue();
    }

    [Fact]
    public void Build_PrusaLinkSameLongNameForDifferentAttempts_StaysUnique()
    {
        string first = BackendFileNameBuilder.Build(Guid.NewGuid(), LongSlicedName, PrinterBackend.PrusaLink);
        string second = BackendFileNameBuilder.Build(Guid.NewGuid(), LongSlicedName, PrinterBackend.PrusaLink);

        first.Should().NotBe(second);
    }

    [Theory]
    [InlineData(PrinterBackend.Moonraker)]
    [InlineData(PrinterBackend.OctoPrint)]
    [InlineData(PrinterBackend.Unknown)]
    public void Build_NonPrusaLinkBackends_KeepExistingLongNameBehavior(PrinterBackend backend)
    {
        Guid attemptId = Guid.NewGuid();

        string name = BackendFileNameBuilder.Build(attemptId, LongSlicedName, backend);

        name.Should().Be($"pf-{attemptId:N}-{LongSlicedName}");
    }

    [Fact]
    public void Build_NonPrusaLinkVeryLongName_IsCappedAtDefaultLength()
    {
        Guid attemptId = Guid.NewGuid();

        string name = BackendFileNameBuilder.Build(
            attemptId,
            new string('a', 400) + ".gcode",
            PrinterBackend.Moonraker);

        name.Length.Should().Be(BackendFileNameBuilder.DefaultMaxLength);
        name.Should().StartWith($"pf-{attemptId:N}-").And.EndWith(".gcode");
    }
}
