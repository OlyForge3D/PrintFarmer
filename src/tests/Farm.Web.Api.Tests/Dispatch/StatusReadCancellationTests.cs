// <copyright file="StatusReadCancellationTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Farm.Backend.Plugin.Moonraker;
using Farm.Backend.Plugin.Sdcp;
using Farm.Infrastructure;
using Farm.Infrastructure.Contracts.Printers.Moonraker;
using Farm.Infrastructure.Contracts.Printers.Sdcp;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Services.StorageManagement;
using Farm.Infrastructure.Settings;
using Farm.Infrastructure.Tests.Dispatch;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Web.Api.Tests.Dispatch;

/// <summary>
/// Issue #4158: a caller-cancelled Moonraker or SDCP status read must not count as a printer
/// failure, while a breaker-owned timeout still does. Uses real adapters against an in-process
/// HTTP handler or loopback WebSocket server and a disposable migrated SQLite database.
/// </summary>
public sealed class StatusReadCancellationTests : IAsyncDisposable
{
    private const string AcceptedFile = "accepted.gcode";
    private static readonly BackendTimeoutSettings Timeouts = new();
    private static readonly TimeSpan TestWait = TimeSpan.FromSeconds(10);

    private readonly SqliteConnection _keepAlive;
    private readonly string _connectionString;

    public StatusReadCancellationTests()
    {
        _connectionString = $"Data Source=file:pfarm_cancel_{Guid.NewGuid():N}?mode=memory&cache=shared;Foreign Keys=False";
        _keepAlive = new SqliteConnection(_connectionString);
        _keepAlive.Open();
    }

    public async ValueTask DisposeAsync()
    {
        await _keepAlive.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconcile_RepeatedMoonrakerPrinterInfoDeadlines_KeepAcceptedLeaseAndBreakerHealthy()
    {
        (Printer printer, ManualTimeProvider clock) =
            await SeedPrinterAsync(PrinterBackend.Moonraker, "http://moonraker.test");
        var reads = new List<string>();
        bool stall = true;
        using var handler = new MoonrakerHandler(async (path, token) =>
        {
            lock (reads)
            {
                reads.Add(path);
            }

            if (stall && path == "/printer/info")
            {
                Task pending = Task.Delay(Timeout.InfiniteTimeSpan, token);
                clock.Advance(Timeouts.StatusPollTimeout);
                await pending.WaitAsync(TestWait);
            }
        });
        using var http = new HttpClient(handler);
        var client = new MoonrakerClient(http, NullLogger<MoonrakerClient>.Instance, Timeouts);
        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        CircuitBreaker breaker = breakers.GetCircuitBreaker($"moonraker-{printer.Id}");
        var status = new MoonrakerStatusClient(client, breakers, CreateSpoolHelper(),
            NullLogger<MoonrakerStatusClient>.Instance);

        var starts = new StartPrintSpy();
        await AssertSixCancelledScansKeepAcceptedAsync(
            printer, clock, status, starts, breaker, () => Snapshot(reads), ["/printer/info"]);

        stall = false;
        Clear(reads);
        PrinterStatusDto healthy = await status.GetPrinterStatusAsync(printer, CancellationToken.None)
            .WaitAsync(TestWait);
        healthy.IsOnline.Should().BeTrue();
        Snapshot(reads).Should().Contain("/printer/info");
        starts.Calls.Should().ContainSingle("only the direct start may reach the printer");
        breaker.State.Should().Be(CircuitState.Closed);
        breaker.FailureCount.Should().Be(0);
    }

    [Theory]
    [InlineData(SdcpStall.Connect)]
    [InlineData(SdcpStall.Receive)]
    [Trait("Category", "DbHeavy")]
    public async Task Reconcile_RepeatedSdcpStatusDeadlines_KeepAcceptedLeaseAndBreakerHealthy(SdcpStall stage)
    {
        ManualTimeProvider? clock = null;
        bool stall = true;
        await using SdcpServer server = await SdcpServer.StartAsync(async context =>
        {
            CancellationToken aborted = context.RequestAborted;
            if (stall && stage == SdcpStall.Connect)
            {
                clock!.Advance(Timeouts.StatusPollTimeout);
                await WaitForAbortAsync(aborted);
                return;
            }

            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            await socket.ReceiveAsync(new byte[4096], aborted);
            if (stall)
            {
                clock!.Advance(Timeouts.StatusPollTimeout);
                await DrainUntilClosedAsync(socket, aborted);
                return;
            }

            await SendIdleStatusAsync(socket, aborted);
        });
        (Printer printer, ManualTimeProvider seededClock) =
            await SeedPrinterAsync(PrinterBackend.SDCP, server.BaseUrl);
        clock = seededClock;
        using var http = new HttpClient();
        var client = new SdcpClient(http, NullLogger<SdcpClient>.Instance, Timeouts);
        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        CircuitBreaker breaker = breakers.GetCircuitBreaker($"sdcp-{printer.Id}");
        var status = new SdcpStatusClient(client, breakers, CreateSpoolHelper(),
            NullLogger<SdcpStatusClient>.Instance);

        var starts = new StartPrintSpy();
        await AssertSixCancelledScansKeepAcceptedAsync(
            printer, clock, status, starts, breaker, () => server.Calls(), ["/websocket"]);

        stall = false;
        server.Reset();
        PrinterStatusDto healthy = await status.GetPrinterStatusAsync(printer, CancellationToken.None)
            .WaitAsync(TestWait);
        healthy.IsOnline.Should().BeTrue();
        healthy.State.Should().Be("idle");
        starts.Calls.Should().ContainSingle("only the direct start may reach the printer");
        server.Calls().Should().Contain("/websocket");
        breaker.State.Should().Be(CircuitState.Closed);
        breaker.FailureCount.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Moonraker_CallerCancellation_DoesNotCount_ButBreakerTimeoutDoes(bool dtoRead)
    {
        Printer callerPrinter = BuildPrinter(PrinterBackend.Moonraker, "http://moonraker.test");
        Printer timeoutPrinter = BuildPrinter(PrinterBackend.Moonraker, "http://moonraker.test");
        using var cancelled = new CancellationTokenSource();
        int infoReads = 0;
        using var handler = new MoonrakerHandler(async (path, token) =>
        {
            if (path == "/printer/info")
            {
                infoReads++;
                Task pending = Task.Delay(Timeout.InfiniteTimeSpan, token);
                await cancelled.CancelAsync();
                await pending.WaitAsync(TestWait);
            }
        });
        using var http = new HttpClient(handler);
        var client = new MoonrakerClient(http, NullLogger<MoonrakerClient>.Instance, Timeouts);
        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        CircuitBreaker callerBreaker = breakers.GetCircuitBreaker($"moonraker-{callerPrinter.Id}");
        CircuitBreaker timeoutBreaker = breakers.GetCircuitBreaker($"moonraker-{timeoutPrinter.Id}", timeout: TimeSpan.FromMilliseconds(200));
        var status = new MoonrakerStatusClient(client, breakers, CreateSpoolHelper(),
            NullLogger<MoonrakerStatusClient>.Instance);

        await AssertCallerCancellationThenTimeoutAsync(
            dtoRead
                ? (printer, token) => status.GetPrinterDtoAsync(printer, token)
                : async (printer, token) => (await status.GetPrinterStatusAsync(printer, token)).IsOnline.Should().BeFalse(),
            dtoRead,
            (callerPrinter, callerBreaker),
            (timeoutPrinter, timeoutBreaker),
            () => infoReads,
            cancelled.Token);
    }

    [Theory]
    [InlineData(SdcpStall.Connect, false)]
    [InlineData(SdcpStall.Connect, true)]
    [InlineData(SdcpStall.Receive, false)]
    [InlineData(SdcpStall.Receive, true)]
    public async Task Sdcp_CallerCancellation_DoesNotCount_ButBreakerTimeoutDoes(SdcpStall stage, bool dtoRead)
    {
        using var cancelled = new CancellationTokenSource();
        await using SdcpServer server = await SdcpServer.StartAsync(async context =>
        {
            CancellationToken aborted = context.RequestAborted;
            if (stage == SdcpStall.Connect)
            {
                await cancelled.CancelAsync();
                await WaitForAbortAsync(aborted);
                return;
            }

            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            await socket.ReceiveAsync(new byte[4096], aborted);
            await cancelled.CancelAsync();
            await DrainUntilClosedAsync(socket, aborted);
        });
        Printer callerPrinter = BuildPrinter(PrinterBackend.SDCP, server.BaseUrl);
        Printer timeoutPrinter = BuildPrinter(PrinterBackend.SDCP, server.BaseUrl);
        using var http = new HttpClient();
        var client = new SdcpClient(http, NullLogger<SdcpClient>.Instance, Timeouts);
        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        CircuitBreaker callerBreaker = breakers.GetCircuitBreaker($"sdcp-{callerPrinter.Id}");
        CircuitBreaker timeoutBreaker = breakers.GetCircuitBreaker($"sdcp-{timeoutPrinter.Id}", timeout: TimeSpan.FromMilliseconds(200));
        var status = new SdcpStatusClient(client, breakers, CreateSpoolHelper(),
            NullLogger<SdcpStatusClient>.Instance);

        await AssertCallerCancellationThenTimeoutAsync(
            dtoRead
                ? (printer, token) => status.GetPrinterDtoAsync(printer, token)
                : async (printer, token) => (await status.GetPrinterStatusAsync(printer, token)).IsOnline.Should().BeFalse(),
            dtoRead,
            (callerPrinter, callerBreaker),
            (timeoutPrinter, timeoutBreaker),
            () => server.Calls().Count,
            cancelled.Token);
    }

    [Theory]
    [InlineData(PrinterBackend.Moonraker, false)]
    [InlineData(PrinterBackend.Moonraker, true)]
    [InlineData(PrinterBackend.SDCP, false)]
    [InlineData(PrinterBackend.SDCP, true)]
    public async Task CallerCancellationOverlappingMarkedTransportTimeout_CountsExactlyOnce(PrinterBackend backend, bool dtoRead)
    {
        Printer printer = BuildPrinter(backend, "http://printer.test");
        using var caller = new CancellationTokenSource();
        int transportCalls = 0;

        // The transport reports its own marked timeout while the caller has already given up.
        async Task<PrinterCompositeStatus> TimedOutAsync()
        {
            transportCalls++;
            await caller.CancelAsync();
            throw new TaskCanceledException("transport timeout", new TimeoutException("transport timeout"));
        }

        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        IPrinterStatusClient status;
        CircuitBreaker breaker;
        if (backend == PrinterBackend.Moonraker)
        {
            var client = new Mock<IMoonrakerClient>(MockBehavior.Strict);
            client.Setup(c => c.GetCompositeStatusAsync(printer.BackendUrl, printer.Credential, It.IsAny<CancellationToken>()))
                .Returns(TimedOutAsync);
            breaker = breakers.GetCircuitBreaker($"moonraker-{printer.Id}");
            status = new MoonrakerStatusClient(client.Object, breakers, CreateSpoolHelper(), NullLogger<MoonrakerStatusClient>.Instance);
        }
        else
        {
            var client = new Mock<ISdcpClient>(MockBehavior.Strict);
            client.Setup(c => c.GetCompositeStatusAsync(printer.BackendUrl, It.IsAny<CancellationToken>()))
                .Returns(TimedOutAsync);
            breaker = breakers.GetCircuitBreaker($"sdcp-{printer.Id}");
            status = new SdcpStatusClient(client.Object, breakers, CreateSpoolHelper(), NullLogger<SdcpStatusClient>.Instance);
        }

        if (dtoRead)
        {
            Func<Task> read = async () => await status.GetPrinterDtoAsync(printer, caller.Token);
            (await read.Should().ThrowExactlyAsync<TaskCanceledException>())
                .WithInnerExceptionExactly<TimeoutException>();
        }
        else
        {
            (await status.GetPrinterStatusAsync(printer, caller.Token)).IsOnline.Should().BeFalse();
        }

        caller.IsCancellationRequested.Should().BeTrue();
        transportCalls.Should().Be(1);
        breaker.FailureCount.Should().Be(1, "a marked transport timeout is a printer fault even when the caller also cancelled");
        breaker.State.Should().Be(CircuitState.Closed);
    }

    public enum SdcpStall
    {
        Connect,
        Receive,
    }

    private static async Task AssertCallerCancellationThenTimeoutAsync(
        Func<Printer, CancellationToken, Task> read,
        bool throwsOnFailure,
        (Printer Printer, CircuitBreaker Breaker) caller,
        (Printer Printer, CircuitBreaker Breaker) timeout,
        Func<int> transportCalls,
        CancellationToken cancelledToken)
    {
        // The caller half uses the default one-minute breaker so only the caller can cancel it.
        Func<Task> cancelled = () => read(caller.Printer, cancelledToken).WaitAsync(TestWait);
        if (throwsOnFailure)
        {
            await cancelled.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await cancelled();
        }

        transportCalls().Should().Be(1);
        caller.Breaker.FailureCount.Should().Be(0, "a caller abort is not a printer fault");
        caller.Breaker.State.Should().Be(CircuitState.Closed);

        // Without a caller abort, a breaker-owned timeout on its own key must still count.
        Func<Task> timedOut = () => read(timeout.Printer, CancellationToken.None).WaitAsync(TestWait);
        if (throwsOnFailure)
        {
            await timedOut.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await timedOut();
        }

        transportCalls().Should().Be(2);
        timeout.Breaker.FailureCount.Should().Be(1, "a breaker timeout is a printer fault");
        caller.Breaker.FailureCount.Should().Be(0);
    }

    private async Task AssertSixCancelledScansKeepAcceptedAsync(
        Printer printer,
        ManualTimeProvider clock,
        IPrinterStatusClient status,
        StartPrintSpy starts,
        CircuitBreaker breaker,
        Func<IReadOnlyList<string>> transportCalls,
        string[] expectedCalls)
    {
        await using AppDbContext db = CreateContext();
        PrintersService service = CreatePrintersService(db, printer, status, starts);
        Guid attemptId = await StartDirectPrinterFileAsync(db, service, printer);

        // The spy observes the production direct path, so a replayed start would be recorded.
        starts.Calls.Should().Equal($"{printer.BackendUrl}|{AcceptedFile}");
        transportCalls().Should().BeEmpty();
        int outboxBefore = await db.QueueDispatchOutbox.CountAsync();

        // The sixth scan proves five consecutive cancellations did not open the circuit.
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        for (int scan = 1; scan <= 6; scan++)
        {
            await RunReconciliationAsync(service, clock).WaitAsync(TestWait);

            transportCalls().Should().HaveCount(scan, "scan {0} must reach the printer", scan);
            transportCalls().Should().OnlyContain(call => expectedCalls.Contains(call));
            breaker.State.Should().Be(CircuitState.Closed, "after scan {0}", scan);
            breaker.FailureCount.Should().Be(0, "after scan {0}", scan);
            await using AppDbContext verify = CreateContext();
            QueueDispatchAttempt attempt = await verify.QueueDispatchAttempts.SingleAsync();
            attempt.Id.Should().Be(attemptId);
            attempt.ReconciliationCount.Should().Be(scan);
            attempt.Outcome.Should().Be(DispatchAttemptOutcome.Accepted);
            attempt.BackendCallPhase.Should().Be(DispatchBackendCallPhase.Accepted);
            attempt.RequiresReconciliation.Should().BeFalse();
            (await verify.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(attemptId);
            (await verify.QueueDispatchOutbox.CountAsync()).Should().Be(outboxBefore, "no start may be queued");
            starts.Calls.Should().ContainSingle("scan {0} must not replay the direct start", scan);
        }
    }

    private async Task<(Printer Printer, ManualTimeProvider Clock)> SeedPrinterAsync(
        PrinterBackend backend,
        string serverUrl)
    {
        await using AppDbContext db = CreateContext();
        await db.Database.MigrateAsync();
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = $"Mfr-{Guid.NewGuid():N}" };
        var model = new PrinterModel { Id = Guid.NewGuid(), ManufacturerId = manufacturer.Id, Name = $"Mdl-{Guid.NewGuid():N}" };
        Printer printer = BuildPrinter(backend, serverUrl);
        printer.ManufacturerId = manufacturer.Id;
        printer.ModelId = model.Id;
        db.Manufacturers.Add(manufacturer);
        db.PrinterModels.Add(model);
        db.Printers.Add(printer);
        db.PrinterDispatchStates.Add(new PrinterDispatchState { PrinterId = printer.Id });
        await db.SaveChangesAsync();

        // The accepted lease becomes eligible for the periodic scan once it is stale.
        return (printer, new ManualTimeProvider(DateTimeOffset.UtcNow.AddMinutes(11)));
    }

    /// <summary>
    /// Mirrors the PrinterFile start endpoint: claim, mark the call started, start through
    /// <see cref="PrintersService.StartPrintFromFileAsync"/>, then record acceptance.
    /// </summary>
    private static async Task<Guid> StartDirectPrinterFileAsync(AppDbContext db, PrintersService service, Printer printer)
    {
        var claims = new DispatchClaimService(
            db,
            DispatchTestDoubles.OnlineIdleReader(printer.Id),
            new DbOutboxSequenceAllocator(),
            NullLogger<DispatchClaimService>.Instance,
            DispatchTestDoubles.TelemetryFreshnessPolicy(),
            DispatchTestDoubles.ValidByteIntegrityVerifier());
        DispatchClaimResult claim = await claims.AcquireAdHocClaimAsync(
            new AdHocDispatchClaimRequest(printer.Id, "op", "PrinterFile", AcceptedFile, UseDeterministicFileName: false));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        Guid attemptId = claim.Attempt!.Id;
        string backendFileName = claim.Attempt.BackendFileName ?? AcceptedFile;
        (await claims.RecordBackendCallStartedAsync(attemptId)).Should().BeTrue();
        (await service.StartPrintFromFileAsync(printer.Id, backendFileName, CancellationToken.None)).Should().BeTrue();
        (await claims.RecordBackendAcceptedAsync(attemptId, backendJobId: null, backendFileIdentity: backendFileName)).Should().BeTrue();
        return attemptId;
    }

    private async Task RunReconciliationAsync(IPrintersService printers, TimeProvider clock)
    {
        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddSingleton(printers)
            .BuildServiceProvider();
        await using (provider)
        {
            using var reconciler = new QueueReconciliationService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<QueueReconciliationService>.Instance,
                clock);
            await reconciler.ReconcileStaleAttemptsAsync(CancellationToken.None);
        }
    }

    private AppDbContext CreateContext()
    {
        var ctx = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connectionString, sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite"))
            .Options);
        ctx.Database.ExecuteSqlRaw("PRAGMA foreign_keys = OFF;");
        return ctx;
    }

    private static PrintersService CreatePrintersService(
        AppDbContext db,
        Printer printer,
        IPrinterStatusClient status,
        ISupportsStartPrint startPrint)
    {
        var printersRepository = new Mock<IPrintersRepository>();
        printersRepository.Setup(repository => repository.FindByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken ct) => db.Printers.SingleOrDefaultAsync(p => p.Id == id, ct));
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(work => work.Printers).Returns(printersRepository.Object);
        var capabilityFactory = new Mock<IBackendCapabilityFactory>();
        ISupportsHistory? unsupported = null;
        capabilityFactory.Setup(factory => factory.TryGetHistoryClientTyped((PrinterBackend)printer.Backend, out unsupported))
            .Returns(false);
        ISupportsStartPrint? start = startPrint;
        capabilityFactory.Setup(factory => factory.TryGetStartPrintClientTyped((PrinterBackend)printer.Backend, out start))
            .Returns(true);
        var statusFactory = new Mock<IPrinterStatusClientFactory>();
        statusFactory.Setup(factory => factory.GetStatusClient(printer.Backend)).Returns(status);

        return new PrintersService(
            unitOfWork.Object,
            db,
            Mock.Of<IBackendClientFactory>(),
            capabilityFactory.Object,
            Mock.Of<Farm.Infrastructure.Services.Catalog.ICatalogService>(),
            Mock.Of<IHttpClientFactory>(),
            NullLogger<PrintersService>.Instance,
            Mock.Of<IPrinterStatusBroadcaster>(),
            Mock.Of<IMultiPrinterStatusCoordinator>(),
            statusFactory.Object,
            Mock.Of<IPrinterStatusCacheReader>(),
            Mock.Of<Farm.Infrastructure.Services.Locations.ILocationService>(),
            Mock.Of<Farm.Infrastructure.Services.Security.ISensitiveDataProtector>(),
            Mock.Of<ISpoolmanService>(),
            Mock.Of<Farm.Infrastructure.Services.Cameras.IGo2RtcService>(),
            Mock.Of<IStoragePathService>(),
            Mock.Of<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageSpoolResolver>());
    }

    private static ManagedSpoolProviderHelper CreateSpoolHelper() =>
        new(Mock.Of<Farm.Infrastructure.Services.Spoolman.ISpoolmanStatusCache>(),
            NullLogger<ManagedSpoolProviderHelper>.Instance);

    private static Printer BuildPrinter(PrinterBackend backend, string serverUrl) => new()
    {
        Id = Guid.NewGuid(),
        Name = $"{backend} printer",
        ServerUrl = serverUrl,
        BackendPort = new Uri(serverUrl).Port,
        Backend = (int)backend,
        IsEnabled = true,
        IsAvailable = true,
        ConfigurationRevision = 1,
        MaxBuildVolumeX = 200,
        MaxBuildVolumeY = 200,
        MaxBuildVolumeZ = 200,
    };

    private static List<string> Snapshot(List<string> calls)
    {
        lock (calls)
        {
            return [.. calls];
        }
    }

    private static void Clear(List<string> calls)
    {
        lock (calls)
        {
            calls.Clear();
        }
    }

    private static async Task WaitForAbortAsync(CancellationToken aborted)
    {
        try
        {
            await Task.Delay(TestWait, aborted);
        }
        catch (OperationCanceledException)
        {
            // The client abandoned the handshake.
        }
    }

    private static async Task DrainUntilClosedAsync(WebSocket socket, CancellationToken aborted)
    {
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(aborted);
            bounded.CancelAfter(TestWait);
            while (socket.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(new byte[4096], bounded.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // The client aborted the socket.
        }
    }

    private static async Task SendIdleStatusAsync(WebSocket socket, CancellationToken aborted)
    {
        string payload = JsonSerializer.Serialize(new
        {
            Status = new
            {
                CurrentStatus = new[] { 0 },
                PrintInfo = new { Status = 0, Filename = string.Empty },
            },
            MainboardID = "loopback",
            TimeStamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Topic = "sdcp/status/loopback",
        });
        await socket.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, endOfMessage: true, aborted);
        await DrainUntilClosedAsync(socket, aborted);
    }

    private sealed class StartPrintSpy : ISupportsStartPrint
    {
        private readonly List<string> _calls = [];

        public IReadOnlyList<string> Calls
        {
            get
            {
                lock (_calls)
                {
                    return [.. _calls];
                }
            }
        }

        public Task<bool> StartPrintAsync(string baseUrl, string fileName, PrinterCredential? credential = null, CancellationToken ct = default)
        {
            lock (_calls)
            {
                _calls.Add($"{baseUrl}|{fileName}");
            }

            return Task.FromResult(true);
        }
    }

    private sealed class MoonrakerHandler(Func<string, CancellationToken, Task> onRequest) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            await onRequest(path, cancellationToken);
            string? payload = path switch
            {
                "/printer/info" => """{"result":{"state":"ready"}}""",
                "/printer/objects/query" => """
                    {"result":{"status":{
                      "webhooks":{"state":"ready"},
                      "print_stats":{"state":"standby","filename":""},
                      "toolhead":{"homed_axes":"","position":[0,0,0,0]},
                      "gcode_move":{"position":[0,0,0,0],"gcode_position":[0,0,0,0],"speed_factor":1,"extrude_factor":1}
                    }}}
                    """,
                _ => null,
            };
            return payload is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                };
        }
    }

    private sealed class SdcpServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly List<string> _calls = [];

        private SdcpServer(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public string BaseUrl { get; }

        public static async Task<SdcpServer> StartAsync(
            Func<HttpContext, Task> onWebSocket)
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Development,
            });
            builder.ListenOnEphemeralLoopbackPort();
            WebApplication app = builder.Build();
            SdcpServer? server = null;
            app.UseWebSockets();
            app.Run(async context =>
            {
                lock (server!._calls)
                {
                    server._calls.Add(context.Request.Path.Value ?? string.Empty);
                }

                if (context.Request.Path != "/websocket" || !context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                await onWebSocket(context);
            });
            server = await app.StartOnLoopbackAsync(baseUrl => new SdcpServer(app, baseUrl));
            return server;
        }

        public List<string> Calls()
        {
            lock (_calls)
            {
                return _calls.Where(call => call == "/websocket").ToList();
            }
        }

        public void Reset()
        {
            lock (_calls)
            {
                _calls.Clear();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
