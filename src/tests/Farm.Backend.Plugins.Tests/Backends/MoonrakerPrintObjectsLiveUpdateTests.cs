using System.Text.Json;
using Farm.Backend.Plugin.Moonraker;
using Farm.Infrastructure;
using Farm.Infrastructure.Contracts.Printers.Moonraker;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Backend.Plugins.Tests.Backends;

/// <summary>
/// Issue #4070: Klipper <c>exclude_object</c> deltas from <c>notify_status_update</c> are merged and pushed as
/// <c>printobjectsupdated</c> only when the current or skipped objects change.
/// </summary>
public sealed class MoonrakerPrintObjectsLiveUpdateTests
{
    [Fact]
    public async Task ProcessStatusUpdateAsync_MergesExcludeObjectDeltasAndSendsOnlyChanges()
    {
        var printerId = Guid.NewGuid();
        List<(string Method, string Group, object? Payload)> sent = [];
        string? lastGroup = null;
        var proxy = new Mock<IClientProxy>();
        proxy
            .Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((method, args, _) => sent.Add((method, lastGroup!, args.Single())))
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.Group(It.IsAny<string>()))
            .Callback<string>(group => lastGroup = group)
            .Returns(proxy.Object);
        var hub = new Mock<IHubContext<PrinterHub>>();
        hub.Setup(h => h.Clients).Returns(clients.Object);

        var services = new ServiceCollection();
        services.AddScoped(_ => new Mock<IMoonrakerClient>().Object);
        var runId = Guid.NewGuid();
        var printers = new Mock<IPrintersService>();
        printers.Setup(s => s.GetActivePrintRunIdAsync(printerId, It.IsAny<CancellationToken>())).ReturnsAsync(() => runId);
        services.AddScoped(_ => printers.Object);
        await using ServiceProvider provider = services.BuildServiceProvider();

        using var service = new MoonrakerSubscriptionService(
            hub.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MoonrakerSubscriptionService>.Instance,
            new Mock<IHttpClientFactory>().Object,
            new Mock<IPrinterStatusCacheWriter>().Object);

        async Task SendFrameAsync(string json)
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            await service.ProcessStatusUpdateAsync(
                doc.RootElement,
                printerId,
                "http://klipper.invalid",
                credential: null,
                cameraStreamUrl: null,
                thumbnailUrl: null,
                originWatermark: null,
                CancellationToken.None);
        }

        await SendFrameAsync("""{ "exclude_object": { "objects": [{ "name": "a" }, { "name": "b" }], "excluded_objects": [], "current_object": "a" } }""");
        await SendFrameAsync("""{ "exclude_object": { "current_object": "a" } }""");
        await SendFrameAsync("""{ "fan": { "speed": 0.5 } }""");
        await SendFrameAsync("""{ "exclude_object": { "current_object": "b" } }""");
        await SendFrameAsync("""{ "exclude_object": { "excluded_objects": ["a"] } }""");
        await SendFrameAsync("""{ "exclude_object": { "current_object": null } }""");

        List<PrintJobObjectsUpdate> updates = sent
            .Where(s => s.Method == "printobjectsupdated")
            .Select(s => s.Payload.Should().BeOfType<PrintJobObjectsUpdate>().Subject)
            .ToList();
        updates.Select(u => (u.CurrentObject, string.Join(",", u.ExcludedObjects))).Should().Equal(
            ("a", string.Empty),
            ("b", string.Empty),
            ("b", "a"),
            ((string?)null, "a"));
        updates.Should().OnlyContain(u => u.PrinterId == printerId);
        sent.Where(s => s.Method == "printobjectsupdated").Should().OnlyContain(
            s => s.Group == Farm.Infrastructure.Security.AuthorizedHubGroups.Printer(printerId));

        await SendFrameAsync("""{"print_stats":{"state":"printing","filename":"next.gcode","start_time":100},"exclude_object":{"current_object":"a"}}""");
        var nextJob = sent.Last(s => s.Method == "printobjectsupdated").Payload.Should().BeOfType<PrintJobObjectsUpdate>().Subject;
        nextJob.JobName.Should().Be("next.gcode");
        nextJob.CurrentObject.Should().Be("a");
        nextJob.ExcludedObjects.Should().BeEmpty();
        nextJob.JobStartTime.Should().Be(100);
        nextJob.RunId.Should().Be(runId);

        runId = Guid.NewGuid();
        await SendFrameAsync("""{"exclude_object":{"current_object":"a"}}""");
        sent.Last(s => s.Method == "printobjectsupdated").Payload.Should().BeOfType<PrintJobObjectsUpdate>().Subject.RunId.Should().Be(runId);

        await SendFrameAsync("""{"exclude_object":{"excluded_objects":["a"]}}""");
        await SendFrameAsync("""{"print_stats":{"start_time":200}}""");
        var restarted = sent.Last(s => s.Method == "printobjectsupdated").Payload.Should().BeOfType<PrintJobObjectsUpdate>().Subject;
        restarted.JobName.Should().Be("next.gcode");
        restarted.JobStartTime.Should().Be(200);
        restarted.CurrentObject.Should().BeNull();
        restarted.ExcludedObjects.Should().BeEmpty();
    }
}
