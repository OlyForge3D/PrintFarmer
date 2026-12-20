using Farm.Infrastructure.Services.Printers;
using Microsoft.AspNetCore.DataProtection;

namespace Farm.Infrastructure.Tests.Services.Printers;

public sealed class ControlCompletionReferencesTests
{
    private readonly ControlCompletionReferences _references = new(new EphemeralDataProtectionProvider());

    [Fact]
    public void Reference_ResolvesOnlyForTheIssuingPrinter()
    {
        Guid printerId = Guid.NewGuid();
        string reference = _references.Protect(printerId, "cmd|1");

        _references.TryUnprotect(reference, printerId, out string? commandId).Should().BeTrue();
        commandId.Should().Be("cmd|1");
        _references.TryUnprotect(reference, Guid.NewGuid(), out _).Should().BeFalse();
        reference.Should().NotContain("cmd");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("cmd-1")]
    [InlineData("not-a-protected-payload")]
    public void MalformedOrRawReferences_DoNotResolve(string? reference) =>
        _references.TryUnprotect(reference, Guid.NewGuid(), out _).Should().BeFalse();

    [Fact]
    public void TamperedOrOversizedReferences_DoNotResolve()
    {
        Guid printerId = Guid.NewGuid();
        string reference = _references.Protect(printerId, "cmd-1");
        int middle = reference.Length / 2;
        string tampered = reference[..middle] + (reference[middle] == 'A' ? 'B' : 'A') + reference[(middle + 1)..];

        _references.TryUnprotect(tampered, printerId, out _).Should().BeFalse();
        _references.TryUnprotect(new string('A', 4096), printerId, out _).Should().BeFalse();
    }

    [Fact]
    public void ReferenceFromAnotherPurpose_DoesNotResolve()
    {
        var provider = new EphemeralDataProtectionProvider();
        Guid printerId = Guid.NewGuid();
        string foreign = provider.CreateProtector("other").Protect($"v1|{printerId:N}|cmd-1");

        new ControlCompletionReferences(provider).TryUnprotect(foreign, printerId, out _).Should().BeFalse();
    }
}
