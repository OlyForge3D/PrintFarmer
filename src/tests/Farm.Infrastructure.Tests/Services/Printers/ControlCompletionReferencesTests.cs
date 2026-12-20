using Farm.Infrastructure.Services.Printers;
using Microsoft.AspNetCore.DataProtection;

namespace Farm.Infrastructure.Tests.Services.Printers;

public sealed class ControlCompletionReferencesTests
{
    private const string Endpoint = "ENDPOINT-A";
    private readonly TestClock _clock = new();
    private readonly ControlCompletionReferences _references;

    public ControlCompletionReferencesTests() =>
        _references = new ControlCompletionReferences(new EphemeralDataProtectionProvider(), _clock);

    [Fact]
    public void Reference_ResolvesOnlyForTheIssuingPrinter_AndCarriesItsEndpoint()
    {
        Guid printerId = Guid.NewGuid();
        string reference = _references.Protect(printerId, Endpoint, "cmd|1");

        _references.TryUnprotect(reference, printerId, out ControlCompletionTarget? target).Should().BeTrue();
        target.Should().Be(new ControlCompletionTarget("cmd|1", Endpoint));
        _references.TryUnprotect(reference, Guid.NewGuid(), out _).Should().BeFalse();
        reference.Should().NotContain("cmd").And.NotContain(Endpoint);
    }

    [Fact]
    public void Reference_ExpiresAfterItsLifetime()
    {
        Guid printerId = Guid.NewGuid();
        string reference = _references.Protect(printerId, Endpoint, "cmd-1");

        _clock.Advance(ControlCompletionReferences.Lifetime - TimeSpan.FromMinutes(1));
        _references.TryUnprotect(reference, printerId, out _).Should().BeTrue();
        _clock.Advance(TimeSpan.FromMinutes(2));
        _references.TryUnprotect(reference, printerId, out _).Should().BeFalse();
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
        string reference = _references.Protect(printerId, Endpoint, "cmd-1");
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
        string foreign = provider.CreateProtector("other").Protect($"v1|{printerId:N}|{Endpoint}|0|cmd-1");

        new ControlCompletionReferences(provider).TryUnprotect(foreign, printerId, out _).Should().BeFalse();
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
