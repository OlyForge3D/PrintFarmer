using Farm.Infrastructure.Services.Cameras;

namespace Farm.Infrastructure.Tests.Services.Cameras;

/// <summary>
/// Overlapping camera syncs for the same printer must serialize so they cannot both create the same
/// discovered camera (#3329 review R-V-05); different printers stay concurrent.
/// </summary>
public sealed class PrinterCameraSyncGateTests
{
    [Fact]
    public async Task AcquireAsync_SamePrinter_WaitsUntilPreviousHolderReleases()
    {
        var gate = new PrinterCameraSyncGate();
        Guid printerId = Guid.NewGuid();
        Task<IDisposable> second;
        using (await gate.AcquireAsync(printerId, CancellationToken.None))
        {
            second = gate.AcquireAsync(printerId, CancellationToken.None);
            await Task.Delay(50);
            second.IsCompleted.Should().BeFalse();
        }

        using IDisposable acquired = await second.WaitAsync(TimeSpan.FromSeconds(5));
        acquired.Should().NotBeNull();
    }

    [Fact]
    public async Task AcquireAsync_DifferentPrinters_DoNotBlockEachOther()
    {
        var gate = new PrinterCameraSyncGate();
        using IDisposable first = await gate.AcquireAsync(Guid.NewGuid(), CancellationToken.None);

        Task<IDisposable> other = gate.AcquireAsync(Guid.NewGuid(), CancellationToken.None);

        other.IsCompleted.Should().BeTrue();
        (await other).Dispose();
    }

    [Fact]
    public async Task AcquireAsync_DoubleDispose_ReleasesOnlyOnce()
    {
        var gate = new PrinterCameraSyncGate();
        Guid printerId = Guid.NewGuid();
        IDisposable first = await gate.AcquireAsync(printerId, CancellationToken.None);
#pragma warning disable IDISP016, IDISP017 // Deliberate double dispose: the releaser must be idempotent.
        first.Dispose();
        first.Dispose();
#pragma warning restore IDISP016, IDISP017

        Task<IDisposable> third;
        using (await gate.AcquireAsync(printerId, CancellationToken.None))
        {
            third = gate.AcquireAsync(printerId, CancellationToken.None);
            third.IsCompleted.Should().BeFalse();
            gate.ReferenceCount(printerId).Should().Be(2);
        }

        (await third.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        gate.Count.Should().Be(0);
    }

    [Fact]
    public async Task AcquireAsync_AfterEveryHolderReleases_ForgetsTheKeys()
    {
        var gate = new PrinterCameraSyncGate();

        for (int i = 0; i < 100; i++)
        {
            using IDisposable held = await gate.AcquireAsync(Guid.NewGuid(), CancellationToken.None);
            gate.Count.Should().Be(1);
        }

        gate.Count.Should().Be(0);
    }

    [Fact]
    public async Task AcquireAsync_CancelledWaiter_LeavesTheHolderExclusiveAndIsForgotten()
    {
        var gate = new PrinterCameraSyncGate();
        Guid key = Guid.NewGuid();
        Task<IDisposable> next;
        using (await gate.AcquireAsync(key, CancellationToken.None))
        {
            using var cancel = new CancellationTokenSource();
            Task cancellation = Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                using IDisposable unexpected = await gate.AcquireAsync(key, cancel.Token);
            });
            gate.ReferenceCount(key).Should().Be(2);
            await cancel.CancelAsync();
            await cancellation.WaitAsync(TimeSpan.FromSeconds(5));
            gate.ReferenceCount(key).Should().Be(1);

            next = gate.AcquireAsync(key, CancellationToken.None);
            next.IsCompleted.Should().BeFalse();
        }

        (await next.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        gate.Count.Should().Be(0);
    }

    [Fact]
    public async Task AcquireAsync_KeyRemovedAndAddedAgain_StillAdmitsOneHolderAtATime()
    {
        var gate = new PrinterCameraSyncGate();
        Guid key = Guid.NewGuid();
        int inside = 0;
        int overlaps = 0;

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < 200; i++)
            {
                using IDisposable held = await gate.AcquireAsync(key, CancellationToken.None);
                if (Interlocked.Increment(ref inside) != 1)
                {
                    Interlocked.Increment(ref overlaps);
                }

                await Task.Yield();
                Interlocked.Decrement(ref inside);
            }
        })));

        overlaps.Should().Be(0);
        gate.Count.Should().Be(0);
    }
}
