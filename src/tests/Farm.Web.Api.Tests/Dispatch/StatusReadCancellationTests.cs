// <copyright file="StatusReadCancellationTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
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
using Microsoft.Extensions.Logging;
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
    private static readonly BackendTimeoutSettings ShortClientDeadlines = new()
    {
        StatusPollTimeoutSeconds = 1,
        CommandTimeoutSeconds = 1,
    };
    private static readonly TimeSpan ShortClientDeadline = TimeSpan.FromSeconds(1);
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

    [Theory]
    [InlineData(PrinterBackend.Moonraker, false, CancellationSource.Breaker)]
    [InlineData(PrinterBackend.Moonraker, true, CancellationSource.Breaker)]
    [InlineData(PrinterBackend.SDCP, false, CancellationSource.Breaker)]
    [InlineData(PrinterBackend.SDCP, true, CancellationSource.Breaker)]
    [InlineData(PrinterBackend.Moonraker, false, CancellationSource.BreakerHeldPropagation)]
    [InlineData(PrinterBackend.Moonraker, true, CancellationSource.BreakerHeldPropagation)]
    [InlineData(PrinterBackend.SDCP, false, CancellationSource.BreakerHeldPropagation)]
    [InlineData(PrinterBackend.SDCP, true, CancellationSource.BreakerHeldPropagation)]
    [InlineData(PrinterBackend.Moonraker, false, CancellationSource.Caller)]
    [InlineData(PrinterBackend.Moonraker, true, CancellationSource.Caller)]
    [InlineData(PrinterBackend.SDCP, false, CancellationSource.Caller)]
    [InlineData(PrinterBackend.SDCP, true, CancellationSource.Caller)]
    [InlineData(PrinterBackend.Moonraker, false, CancellationSource.CallerInlineAbort)]
    [InlineData(PrinterBackend.Moonraker, true, CancellationSource.CallerInlineAbort)]
    [InlineData(PrinterBackend.SDCP, false, CancellationSource.CallerInlineAbort)]
    [InlineData(PrinterBackend.SDCP, true, CancellationSource.CallerInlineAbort)]
    [InlineData(PrinterBackend.Moonraker, false, CancellationSource.CallerBeforeCall)]
    [InlineData(PrinterBackend.Moonraker, true, CancellationSource.CallerBeforeCall)]
    [InlineData(PrinterBackend.SDCP, false, CancellationSource.CallerBeforeCall)]
    [InlineData(PrinterBackend.SDCP, true, CancellationSource.CallerBeforeCall)]
    public async Task UnmarkedCancellation_IsClassifiedByTheSourceThatFiredFirst(
        PrinterBackend backend,
        bool dtoRead,
        CancellationSource first)
    {
        Printer printer = BuildPrinter(backend, "http://printer.test");
        using var caller = new CancellationTokenSource();
        // Only the breaker-first case uses a short breaker; caller-first cases must not race a clock.
        bool breakerFirst = first is CancellationSource.Breaker or CancellationSource.BreakerHeldPropagation;
        TimeSpan? breakerTimeout = breakerFirst ? TimeSpan.FromMilliseconds(50) : null;
        using var releasePropagation = new ManualResetEventSlim();
        var propagationHeld = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int transportCalls = 0;
        bool? callerCancelledWhenBreakerTokenFired = null;
        bool? callerCancelledWithinHold = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Gates fix the order: the second source is only cancelled after the first has fired on the linked token.
        async Task<PrinterCompositeStatus> CancelledAsync(CancellationToken token)
        {
            transportCalls++;
            token.Should().NotBe(caller.Token, "the breaker supplies its own linked token");
            switch (first)
            {
                case CancellationSource.CallerBeforeCall:
                    throw new TaskCanceledException("unmarked cancellation", null, token);
                case CancellationSource.CallerInlineAbort:
                    // Like a real transport, abort synchronously from the client's own token callback, which the
                    // linked token runs before earlier registrations; the exception reaches the adapter inline.
                    var aborted = new TaskCompletionSource<PrinterCompositeStatus>();
                    using (token.Register(() => aborted.TrySetException(
                        new TaskCanceledException("transport aborted", null, token))))
                    {
                        entered.TrySetResult();
                        return await aborted.Task;
                    }

                case CancellationSource.Caller:
                    await caller.CancelAsync();
                    break;
                case CancellationSource.BreakerHeldPropagation:
                    // The breaker deadline has fired and is propagating; the caller cancels before anything handles it.
                    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (token.Register(() =>
                    {
                        // Sampled when the breaker token fires, before the hold lets the caller cancel.
                        bool callerAlreadyCancelled = caller.IsCancellationRequested;
                        callerCancelledWhenBreakerTokenFired = callerAlreadyCancelled;
                        propagationHeld.TrySetResult(callerAlreadyCancelled);
                        // The hold only counts if it was released on purpose after the caller cancelled, not timed out.
                        callerCancelledWithinHold = releasePropagation.Wait(TestWait) && caller.IsCancellationRequested;
                        held.TrySetResult();
                    }))
                    {
                        await held.Task.WaitAsync(TestWait);
                    }

                    throw new TaskCanceledException("unmarked cancellation", null, token);
            }

            var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => fired.TrySetResult()))
            {
                await fired.Task.WaitAsync(TestWait);
            }

            callerCancelledWhenBreakerTokenFired = caller.IsCancellationRequested;
            if (first == CancellationSource.Breaker)
            {
                // The caller gives up after the breaker deadline but before the adapter handles the exception.
                await caller.CancelAsync();
            }

            throw new TaskCanceledException("unmarked cancellation", null, token);
        }

        var breakerLog = new BreakerFailureLog();
        var breakers = new CircuitBreakerService(breakerLog);
        IPrinterStatusClient status;
        CircuitBreaker breaker;
        if (backend == PrinterBackend.Moonraker)
        {
            var client = new Mock<IMoonrakerClient>(MockBehavior.Strict);
            client.Setup(c => c.GetCompositeStatusAsync(printer.BackendUrl, printer.Credential, It.IsAny<CancellationToken>()))
                .Returns(async (string _, PrinterCredential? _, CancellationToken token) => await CancelledAsync(token));
            breaker = breakers.GetCircuitBreaker($"moonraker-{printer.Id}", timeout: breakerTimeout);
            status = new MoonrakerStatusClient(client.Object, breakers, CreateSpoolHelper(), NullLogger<MoonrakerStatusClient>.Instance);
        }
        else
        {
            var client = new Mock<ISdcpClient>(MockBehavior.Strict);
            client.Setup(c => c.GetCompositeStatusAsync(printer.BackendUrl, It.IsAny<CancellationToken>()))
                .Returns(async (string _, CancellationToken token) => await CancelledAsync(token));
            breaker = breakers.GetCircuitBreaker($"sdcp-{printer.Id}", timeout: breakerTimeout);
            status = new SdcpStatusClient(client.Object, breakers, CreateSpoolHelper(), NullLogger<SdcpStatusClient>.Instance);
        }

        if (first == CancellationSource.CallerBeforeCall)
        {
            await caller.CancelAsync();
        }

        // Run without the test synchronization context so inline continuations really stay inline.
        Task readTask = Task.Run(async () =>
        {
            if (dtoRead)
            {
                await status.GetPrinterDtoAsync(printer, caller.Token);
            }
            else
            {
                (await status.GetPrinterStatusAsync(printer, caller.Token)).IsOnline.Should().BeFalse();
            }
        });

        if (first == CancellationSource.CallerInlineAbort)
        {
            await entered.Task.WaitAsync(TestWait);
            caller.Cancel();
        }
        else if (first == CancellationSource.BreakerHeldPropagation)
        {
            (await propagationHeld.Task.WaitAsync(TestWait)).Should().BeFalse();
            await caller.CancelAsync();
            releasePropagation.Set();
        }

        Func<Task> read = async () => await readTask.WaitAsync(TestWait);
        if (!dtoRead)
        {
            await read();
        }
        else
        {
            (await read.Should().ThrowExactlyAsync<OperationCanceledException>())
                .Which.CancellationToken.Should().Be(caller.Token);
        }

        if (first is CancellationSource.Breaker or CancellationSource.BreakerHeldPropagation or CancellationSource.Caller)
        {
            callerCancelledWhenBreakerTokenFired.Should().Be(first == CancellationSource.Caller);
        }

        if (first == CancellationSource.BreakerHeldPropagation)
        {
            callerCancelledWithinHold.Should().BeTrue("the caller must cancel while the breaker's propagation is still held");
        }

        caller.IsCancellationRequested.Should().BeTrue();
        transportCalls.Should().Be(1);
        if (breakerFirst)
        {
            breaker.FailureCount.Should().Be(1, "a breaker timeout stays a printer fault when the caller cancels afterwards");
            breakerLog.Failures.Should().ContainSingle().Which.Should()
                .EndWith(": Breaker deadline of 00:00:00.0500000 elapsed")
                .And.NotContain("cancelled by caller", "the logged failure must describe the breaker timeout it counted");
        }
        else
        {
            breaker.FailureCount.Should().Be(0, "a caller abort is not a printer fault, whatever the transport does next");
            breakerLog.Failures.Should().BeEmpty();
        }

        breaker.State.Should().Be(CircuitState.Closed);
    }

    [Theory]
    [InlineData("/printer/info", false)]
    [InlineData("/printer/info", true)]
    [InlineData("/server/webcams/list", false)]
    [InlineData("/server/webcams/list", true)]
    public async Task Moonraker_ClientDeadlineBeforeCallerCancellation_CountsAsTimeout(string stalledPath, bool dtoRead)
    {
        Printer printer = BuildPrinter(PrinterBackend.Moonraker, "http://moonraker.test");
        using var caller = new CancellationTokenSource();
        int stalls = 0;
        bool? callerCancelledAtDeadline = null;
        using var handler = new MoonrakerHandler(async (path, token) =>
        {
            if (path != stalledPath)
            {
                return;
            }

            stalls++;
            var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => fired.TrySetResult()))
            {
                await fired.Task.WaitAsync(TestWait);
            }

            // Only the client's own deadline can cancel this request; the caller gives up before the client handles it.
            callerCancelledAtDeadline = caller.IsCancellationRequested;
            await caller.CancelAsync();
            token.ThrowIfCancellationRequested();
        });
        using var http = new HttpClient(handler);
        var client = new MoonrakerClient(http, NullLogger<MoonrakerClient>.Instance, ShortClientDeadlines);
        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        CircuitBreaker breaker = breakers.GetCircuitBreaker($"moonraker-{printer.Id}");
        var status = new MoonrakerStatusClient(client, breakers, CreateSpoolHelper(), NullLogger<MoonrakerStatusClient>.Instance);

        await AssertClientDeadlineCountedAsync(ReadAsync(status, printer, dtoRead, caller.Token), dtoRead, caller, breaker);
        stalls.Should().Be(1);
        callerCancelledAtDeadline.Should().BeFalse();
    }

    [Theory]
    [InlineData(SdcpStall.Connect, false)]
    [InlineData(SdcpStall.Connect, true)]
    [InlineData(SdcpStall.Receive, false)]
    [InlineData(SdcpStall.Receive, true)]
    public async Task Sdcp_ClientDeadlineBeforeCallerCancellation_CountsAsTimeout(SdcpStall stage, bool dtoRead)
    {
        var serverSawAbort = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using SdcpServer server = await SdcpServer.StartAsync(async context =>
        {
            CancellationToken aborted = context.RequestAborted;
            if (stage == SdcpStall.Connect)
            {
                serverSawAbort.TrySetResult(await ObserveAbortAsync(aborted));
                return;
            }

            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            serverSawAbort.TrySetResult(await ObserveSocketAbortAsync(socket, aborted));
        });
        Printer printer = BuildPrinter(PrinterBackend.SDCP, server.BaseUrl);
        using var http = new HttpClient();
        var client = new SdcpClient(http, NullLogger<SdcpClient>.Instance, ShortClientDeadlines);
        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        CircuitBreaker breaker = breakers.GetCircuitBreaker($"sdcp-{printer.Id}");
        var status = new SdcpStatusClient(client, breakers, CreateSpoolHelper(), NullLogger<SdcpStatusClient>.Instance);
        using var caller = new CancellationTokenSource();

        // The stalled socket operation is the first await in its client method, and the server never completes
        // it, so that method's first continuation is posted only once the client's deadline has cancelled it.
        // Holding that continuation defers the client's handling of its own deadline while the caller cancels.
        string stalledMethod = stage == SdcpStall.Connect ? "ConnectWebSocketAsync" : "ReceiveTextMessageAsync";
        using var pump = new HoldingSynchronizationContext(
            HoldingSynchronizationContext.ContinuationOf(typeof(SdcpClient), stalledMethod));
        Task read = pump.RunAsync(() => ReadAsync(status, printer, dtoRead, caller.Token));
        await pump.FirstHeld.Task.WaitAsync(TestWait);
        bool callerCancelledAtDeadline = caller.IsCancellationRequested;
        (await serverSawAbort.Task.WaitAsync(TestWait)).Should()
            .BeTrue("the held continuation resumes a socket operation the client's deadline already aborted");
        await caller.CancelAsync();
        pump.Release();

        await AssertClientDeadlineCountedAsync(read, dtoRead, caller, breaker);
        callerCancelledAtDeadline.Should().BeFalse();
        server.Calls().Should().ContainSingle();
    }

    [Fact]
    public async Task HoldingPump_TeardownIsBoundedAndKeepsTheQueueWhileThePumpIsBlocked()
    {
        using var gate = new ManualResetEventSlim();
        var blocking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pump = new HoldingSynchronizationContext((_, _) => false, joinTimeout: TimeSpan.FromMilliseconds(50));
        Task blocked = pump.RunAsync(() =>
        {
            blocking.SetResult();
            gate.Wait(TestWait);
            return Task.CompletedTask;
        });
        await blocking.Task.WaitAsync(TestWait);

        // Disposed explicitly mid-test: the behaviour after teardown is what this test observes.
#pragma warning disable IDISP017
        pump.Dispose();
#pragma warning restore IDISP017
        bool stoppedWhileBlocked = pump.Stopped;
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pump.Post(_ => late.SetResult(), null);
        await late.Task.WaitAsync(TestWait);
        gate.Set();

        stoppedWhileBlocked.Should().BeFalse("the gate still blocks the pump");
        pump.WaitForStop(TestWait).Should().BeTrue();
        await blocked.WaitAsync(TestWait);
        pump.Faults.Should().BeEmpty("teardown must not dispose a queue the blocked pump is still draining");
    }

    [Fact]
    public async Task HoldingPump_FailsLoudlyOnAMissingMethodAndSurfacesSynchronousFaults()
    {
        Action missing = () => HoldingSynchronizationContext.ContinuationOf(typeof(SdcpClient), "NoSuchStalledMethodAsync");
        missing.Should().Throw<InvalidOperationException>().WithMessage("*NoSuchStalledMethodAsync was not found*");

        using var pump = new HoldingSynchronizationContext((_, _) => false);
        Func<Task> faulted = async () =>
            await pump.RunAsync(() => throw new InvalidOperationException("synchronous fault")).WaitAsync(TestWait);

        await faulted.Should().ThrowAsync<InvalidOperationException>().WithMessage("synchronous fault");
        pump.Faults.Should().BeEmpty();
    }

    [Theory]
    [InlineData("/printer/info")]
    [InlineData("/server/webcams/list")]
    [InlineData(null)]
    public async Task Moonraker_CallerBeforeClientDeadline_LeavesCancellationUnmarked(string? stalledPath)
    {
        Printer printer = BuildPrinter(PrinterBackend.Moonraker, "http://moonraker.test");
        using var caller = new CancellationTokenSource();
        var paths = new List<string>();
        using var handler = new MoonrakerHandler(async (path, token) =>
        {
            lock (paths)
            {
                paths.Add(path);
            }

            if (path != stalledPath)
            {
                return;
            }

            // The caller gives up while the client's ten-second deadline is still pending.
            await caller.CancelAsync();
            var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => fired.TrySetResult()))
            {
                await fired.Task.WaitAsync(TestWait);
            }

            token.ThrowIfCancellationRequested();
        });
        using var http = new HttpClient(handler);
        var client = new MoonrakerClient(http, NullLogger<MoonrakerClient>.Instance, Timeouts);
        if (stalledPath is null)
        {
            // An already-cancelled caller stops in the first stage and never reaches the camera reader.
            await caller.CancelAsync();
        }

        Func<Task> read = async () => await client.GetCompositeStatusAsync(printer.BackendUrl, printer.Credential, caller.Token)
            .WaitAsync(TestWait);

        OperationCanceledException cancelled = (await read.Should().ThrowAsync<OperationCanceledException>()).Which;
        (cancelled.InnerException is TimeoutException).Should().BeFalse("a caller cancellation is not a client deadline");
        if (stalledPath is null)
        {
            Snapshot(paths).Should().Equal(["/printer/info"], "an already-cancelled caller stops in the first stage");
        }
        else
        {
            Snapshot(paths).Should().Contain(stalledPath, "the cancellation must happen in the {0} stage", stalledPath);
        }
    }

    [Theory]
    [InlineData(SdcpStall.Connect)]
    [InlineData(SdcpStall.Receive)]
    [InlineData(null)]
    public async Task Sdcp_CallerBeforeClientDeadline_LeavesCancellationUnmarked(SdcpStall? stage)
    {
        using var caller = new CancellationTokenSource();
        bool receiveReached = false;
        await using SdcpServer server = await SdcpServer.StartAsync(async context =>
        {
            CancellationToken aborted = context.RequestAborted;
            if (stage == SdcpStall.Connect)
            {
                // The caller gives up while the client's thirty-second deadline is still pending.
                await caller.CancelAsync();
                await WaitForAbortAsync(aborted);
                return;
            }

            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            // The client has sent its status request and is now waiting in the receive stage.
            await socket.ReceiveAsync(new byte[4096], aborted);
            receiveReached = true;
            await caller.CancelAsync();
            await DrainUntilClosedAsync(socket, aborted);
        });
        Printer printer = BuildPrinter(PrinterBackend.SDCP, server.BaseUrl);
        using var http = new HttpClient();
        var client = new SdcpClient(http, NullLogger<SdcpClient>.Instance, Timeouts);
        if (stage is null)
        {
            // An already-cancelled caller stops before the connection attempt, whichever stage would run first.
            await caller.CancelAsync();
        }

        Func<Task> read = async () => await client.GetCompositeStatusAsync(printer.BackendUrl, caller.Token).WaitAsync(TestWait);

        OperationCanceledException cancelled = (await read.Should().ThrowAsync<OperationCanceledException>()).Which;
        (cancelled.InnerException is TimeoutException).Should().BeFalse("a caller cancellation is not a client deadline");
        if (stage is null)
        {
            server.Calls().Should().BeEmpty();
        }
        else
        {
            server.Calls().Should().ContainSingle();
            receiveReached.Should().Be(stage == SdcpStall.Receive);
        }
    }

    [Theory]
    [InlineData("/printer/info", false)]
    [InlineData("/printer/info", true)]
    [InlineData("/server/webcams/list", false)]
    [InlineData("/server/webcams/list", true)]
    public async Task Moonraker_CallerCancelledFirst_StaysNeutralWhenPropagationIsHeldPastTheClientDeadline(
        string stalledPath,
        bool dtoRead)
    {
        Printer printer = BuildPrinter(PrinterBackend.Moonraker, "http://moonraker.test");
        using var caller = new CancellationTokenSource();
        var reached = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadlineFired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paths = new List<string>();
        using var handler = new MoonrakerHandler(async (path, token) =>
        {
            lock (paths)
            {
                paths.Add(path);
            }

            if (path != stalledPath)
            {
                return;
            }

            reached.TrySetResult(token);
            var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => fired.TrySetResult()))
            {
                await fired.Task.WaitAsync(TestWait);
            }

            deadlineFired.TrySetResult();
            token.ThrowIfCancellationRequested();
        });
        using var http = new HttpClient(handler);
        // The client deadline only fires when the hold advances this clock, so it cannot win before the hold.
        var clientClock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var client = new MoonrakerClient(
            http,
            NullLogger<MoonrakerClient>.Instance,
            ShortClientDeadlines,
            timeProvider: clientClock);
        // Captures the breaker-linked token the adapter hands the real client: it sits upstream of the client's own
        // deadline, so it is cancelled only once the caller's propagation reaches the read.
        var readToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var forwarding = new Mock<IMoonrakerClient>(MockBehavior.Strict);
        forwarding.Setup(c => c.GetCompositeStatusAsync(printer.BackendUrl, printer.Credential, It.IsAny<CancellationToken>()))
            .Returns(async (string url, PrinterCredential? credential, CancellationToken token) =>
            {
                readToken.TrySetResult(token);
                // Awaited rather than returned: the real client lives in this test's using scope (IDISP013).
                return await client.GetCompositeStatusAsync(url, credential, token);
            });
        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        CircuitBreaker breaker = breakers.GetCircuitBreaker($"moonraker-{printer.Id}");
        var status = new MoonrakerStatusClient(forwarding.Object, breakers, CreateSpoolHelper(), NullLogger<MoonrakerStatusClient>.Instance);

        Task read = Task.Run(async () => await ReadAsync(status, printer, dtoRead, caller.Token));
        _ = await reached.Task.WaitAsync(TestWait);
        CancellationToken request = await readToken.Task.WaitAsync(TestWait);
        await CancelCallerHoldingPropagationAsync(caller, deadlineFired.Task, () => clientClock.Advance(ShortClientDeadline), request);

        await AssertCallerFirstNeutralAsync(read, dtoRead, caller, breaker);
        Snapshot(paths).Should().Contain(stalledPath, "the read must reach the {0} stage", stalledPath);
    }

    [Theory]
    [InlineData(SdcpStall.Connect, false)]
    [InlineData(SdcpStall.Connect, true)]
    [InlineData(SdcpStall.Receive, false)]
    [InlineData(SdcpStall.Receive, true)]
    public async Task Sdcp_CallerCancelledFirst_StaysNeutralWhenPropagationIsHeldPastTheClientDeadline(
        SdcpStall stage,
        bool dtoRead)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverSawAbort = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using SdcpServer server = await SdcpServer.StartAsync(async context =>
        {
            CancellationToken aborted = context.RequestAborted;
            if (stage == SdcpStall.Connect)
            {
                reached.TrySetResult();
                serverSawAbort.TrySetResult(await ObserveAbortAsync(aborted));
                return;
            }

            using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync();
            // The client has sent its status request and is now waiting in the receive stage.
            await socket.ReceiveAsync(new byte[4096], aborted);
            reached.TrySetResult();
            serverSawAbort.TrySetResult(await ObserveSocketAbortAsync(socket, aborted));
        });
        Printer printer = BuildPrinter(PrinterBackend.SDCP, server.BaseUrl);
        using var http = new HttpClient();
        // The client deadline only fires when the hold advances this clock, so it cannot win before the hold.
        var clientClock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var client = new SdcpClient(http, NullLogger<SdcpClient>.Instance, ShortClientDeadlines, clientClock);
        // Forwards to the real client, capturing the breaker-linked token the adapter hands it, so the hold can
        // observe that caller propagation into the read is genuinely still pending.
        var readToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var forwarding = new Mock<ISdcpClient>(MockBehavior.Strict);
        forwarding.Setup(c => c.GetCompositeStatusAsync(printer.BackendUrl, It.IsAny<CancellationToken>()))
            .Returns(async (string url, CancellationToken token) =>
            {
                readToken.TrySetResult(token);
                // Awaited rather than returned: the real client lives in this test's using scope (IDISP013).
                return await client.GetCompositeStatusAsync(url, token);
            });
        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        CircuitBreaker breaker = breakers.GetCircuitBreaker($"sdcp-{printer.Id}");
        var status = new SdcpStatusClient(forwarding.Object, breakers, CreateSpoolHelper(), NullLogger<SdcpStatusClient>.Instance);
        using var caller = new CancellationTokenSource();

        Task read = Task.Run(async () => await ReadAsync(status, printer, dtoRead, caller.Token));
        await reached.Task.WaitAsync(TestWait);
        CancellationToken request = await readToken.Task.WaitAsync(TestWait);
        Task<bool> clientAborted = serverSawAbort.Task;
        await CancelCallerHoldingPropagationAsync(caller, clientAborted, () => clientClock.Advance(ShortClientDeadline), request);

        (await clientAborted).Should().BeTrue("only the client's own deadline can abort while caller propagation is held");
        await AssertCallerFirstNeutralAsync(read, dtoRead, caller, breaker);
        server.Calls().Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Moonraker_BestEffortFanTimeout_ThenCallerCancellation_StaysNeutral(bool dtoRead)
    {
        Printer printer = BuildPrinter(PrinterBackend.Moonraker, "http://moonraker.test");
        using var caller = new CancellationTokenSource();
        var readToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? callerCancelledBeforeFanTimeout = null;
        bool? propagatedBeforeFanTimeoutHandled = null;
        using var handler = new MoonrakerHandler(
            static (_, _) => Task.CompletedTask,
            async (uri, token) =>
            {
                if (!uri.Query.Contains("fan=speed", StringComparison.Ordinal))
                {
                    return;
                }

                await WaitForCancellationAsync(token);
                // The fan read's own best-effort deadline fired; the caller gives up before that timeout is handled.
                callerCancelledBeforeFanTimeout = caller.IsCancellationRequested;
                await caller.CancelAsync();
                propagatedBeforeFanTimeoutHandled = (await readToken.Task.WaitAsync(TestWait)).IsCancellationRequested;
                token.ThrowIfCancellationRequested();
            });
        using var http = new HttpClient(handler);
        var client = new MoonrakerClient(http, NullLogger<MoonrakerClient>.Instance, ShortClientDeadlines);
        var forwarding = new Mock<IMoonrakerClient>(MockBehavior.Strict);
        forwarding.Setup(c => c.GetCompositeStatusAsync(printer.BackendUrl, printer.Credential, It.IsAny<CancellationToken>()))
            .Returns(async (string url, PrinterCredential? credential, CancellationToken token) =>
            {
                readToken.TrySetResult(token);
                // Awaited rather than returned: the real client lives in this test's using scope (IDISP013).
                return await client.GetCompositeStatusAsync(url, credential, token);
            });
        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        CircuitBreaker breaker = breakers.GetCircuitBreaker($"moonraker-{printer.Id}");
        var status = new MoonrakerStatusClient(forwarding.Object, breakers, CreateSpoolHelper(), NullLogger<MoonrakerStatusClient>.Instance);

        Task read = Task.Run(async () => await ReadAsync(status, printer, dtoRead, caller.Token));

        await AssertCallerFirstNeutralAsync(read, dtoRead, caller, breaker);
        callerCancelledBeforeFanTimeout.Should().BeFalse("the fan read's own deadline must fire first");
        propagatedBeforeFanTimeoutHandled.Should().BeTrue("the caller's cancellation must reach the read before the fan timeout is handled");
    }

    [Fact]
    public async Task Moonraker_BestEffortFanTimeout_Alone_IsNotAPrinterFault()
    {
        Printer printer = BuildPrinter(PrinterBackend.Moonraker, "http://moonraker.test");
        int fanTimeouts = 0;
        using var handler = new MoonrakerHandler(
            static (_, _) => Task.CompletedTask,
            async (uri, token) =>
            {
                if (!uri.Query.Contains("fan=speed", StringComparison.Ordinal))
                {
                    return;
                }

                await WaitForCancellationAsync(token);
                _ = Interlocked.Increment(ref fanTimeouts);
                token.ThrowIfCancellationRequested();
            });
        using var http = new HttpClient(handler);
        var client = new MoonrakerClient(http, NullLogger<MoonrakerClient>.Instance, ShortClientDeadlines);
        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        CircuitBreaker breaker = breakers.GetCircuitBreaker($"moonraker-{printer.Id}");
        var status = new MoonrakerStatusClient(client, breakers, CreateSpoolHelper(), NullLogger<MoonrakerStatusClient>.Instance);

        PrinterStatusDto read = await status.GetPrinterStatusAsync(printer, CancellationToken.None).WaitAsync(TestWait);

        Volatile.Read(ref fanTimeouts).Should().Be(1);
        read.IsOnline.Should().BeTrue("a best-effort fan timeout does not end the status read");
        read.FanSpeedPercent.Should().BeNull();
        breaker.FailureCount.Should().Be(0);
    }

    private static async Task WaitForCancellationAsync(CancellationToken token)
    {
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (token.Register(() => fired.TrySetResult()))
        {
            await fired.Task.WaitAsync(TestWait);
        }
    }

    public enum CancellationSource
    {
        Breaker,
        BreakerHeldPropagation,
        Caller,
        CallerInlineAbort,
        CallerBeforeCall,
    }

    public enum SdcpStall
    {
        Connect,
        Receive,
    }

    private static async Task ReadAsync(IPrinterStatusClient status, Printer printer, bool dtoRead, CancellationToken ct)
    {
        if (dtoRead)
        {
            await status.GetPrinterDtoAsync(printer, ct);
        }
        else
        {
            (await status.GetPrinterStatusAsync(printer, ct)).IsOnline.Should().BeFalse();
        }
    }

    /// <summary>
    /// Cancels the caller while one of the caller's own callbacks holds propagation into the read's linked tokens,
    /// fires the client's deadline and keeps holding until that deadline has taken effect, then releases propagation.
    /// </summary>
    private static async Task CancelCallerHoldingPropagationAsync(
        CancellationTokenSource caller,
        Task clientDeadlineFired,
        Action fireClientDeadline,
        CancellationToken request)
    {
        using var release = new ManualResetEventSlim();
        var holding = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool heldThroughDeadline = false;

        // Registered after the read linked its tokens to the caller, so it runs before that propagation.
        using CancellationTokenRegistration hold = caller.Token.Register(() =>
        {
            // Neither the caller's propagation into the read nor the client's own deadline may have happened yet.
            holding.TrySetResult(request.IsCancellationRequested || clientDeadlineFired.IsCompleted);
            // On exit the hold must have been released on purpose (not timed out), with the client deadline already
            // fired and the caller's propagation into the read still pending.
            heldThroughDeadline = release.Wait(TestWait)
                && clientDeadlineFired.IsCompleted
                && !request.IsCancellationRequested;
        });
        Task cancelling = Task.Run(caller.Cancel);
        try
        {
            (await holding.Task.WaitAsync(TestWait)).Should()
                .BeFalse("caller propagation must still be held, and the client deadline not yet fired, when the hold starts");
            fireClientDeadline();
            await clientDeadlineFired.WaitAsync(TestWait);
        }
        finally
        {
            release.Set();
            await cancelling.WaitAsync(TestWait);
        }

        heldThroughDeadline.Should().BeTrue("the client deadline must fire while caller propagation is still held");
    }

    private static async Task AssertCallerFirstNeutralAsync(
        Task read,
        bool dtoRead,
        CancellationTokenSource caller,
        CircuitBreaker breaker)
    {
        Func<Task> completed = async () => await read.WaitAsync(TestWait);
        if (dtoRead)
        {
            OperationCanceledException cancelled = (await completed.Should().ThrowExactlyAsync<OperationCanceledException>()).Which;
            cancelled.CancellationToken.Should().Be(caller.Token);
            (cancelled.InnerException?.InnerException is TimeoutException).Should()
                .BeFalse("a caller-first abort must not be marked as a client timeout");
        }
        else
        {
            await completed();
        }

        breaker.FailureCount.Should().Be(0, "the caller cancelled before the client's deadline fired");
        breaker.State.Should().Be(CircuitState.Closed);
    }

    private static async Task AssertClientDeadlineCountedAsync(
        Task read,
        bool dtoRead,
        CancellationTokenSource caller,
        CircuitBreaker breaker)
    {
        Func<Task> completed = async () => await read.WaitAsync(TestWait);
        if (dtoRead)
        {
            (await completed.Should().ThrowExactlyAsync<TaskCanceledException>())
                .WithInnerExceptionExactly<TimeoutException>();
        }
        else
        {
            await completed();
        }

        caller.IsCancellationRequested.Should().BeTrue();
        breaker.FailureCount.Should().Be(1, "the client's own deadline fired before the caller cancelled");
        breaker.State.Should().Be(CircuitState.Closed);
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

    private static async Task<bool> ObserveAbortAsync(CancellationToken aborted)
    {
        try
        {
            await Task.Delay(TestWait, aborted);
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    private static async Task<bool> ObserveSocketAbortAsync(WebSocket socket, CancellationToken aborted)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        bounded.CancelAfter(TestWait);
        try
        {
            while (true)
            {
                WebSocketReceiveResult result = await socket.ReceiveAsync(new byte[4096], bounded.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // Only the test's own bound expiring without a client abort means the client never gave up.
            return aborted.IsCancellationRequested || ex is WebSocketException;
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

    private sealed class HoldingSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        private readonly List<(SendOrPostCallback Callback, object? State)> _held = [];
        private readonly ConcurrentQueue<Exception> _faults = new();
        private readonly Func<SendOrPostCallback, object?, bool> _hold;
        private readonly TimeSpan _joinTimeout;
        private readonly Thread _pump;
        private bool _released;
        private bool _closed;

        public HoldingSynchronizationContext(Func<SendOrPostCallback, object?, bool> hold, TimeSpan? joinTimeout = null)
        {
            _hold = hold;
            _joinTimeout = joinTimeout ?? TestWait;
            _pump = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach ((SendOrPostCallback callback, object? state) in _queue.GetConsumingEnumerable())
                {
                    try
                    {
                        callback(state);
                    }
                    catch (Exception ex)
                    {
                        // Recorded rather than rethrown: an exception escaping a dedicated thread ends the test host.
                        _faults.Enqueue(ex);
                    }
                }
            })
            {
                IsBackground = true,
                Name = "status-read-pump",
            };
            _pump.Start();
        }

        public TaskCompletionSource FirstHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyCollection<Exception> Faults => _faults;

        public bool Stopped { get; private set; }

        /// <summary>
        /// Matches continuations that resume <paramref name="asyncMethod"/>. The state machine type comes from the
        /// compiler's <see cref="AsyncStateMachineAttribute"/> rather than its generated name, and a missing or
        /// renamed method fails here instead of leaving <see cref="FirstHeld"/> to time out.
        /// </summary>
        public static Func<SendOrPostCallback, object?, bool> ContinuationOf(Type owner, string asyncMethod)
        {
            Type[] stateMachines = owner
                .GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(method => method.Name == asyncMethod)
                .Select(method => method.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType)
                .OfType<Type>()
                .ToArray();
            if (stateMachines.Length != 1)
            {
                throw new InvalidOperationException(
                    $"{owner.Name}.{asyncMethod} was not found as exactly one async method ({stateMachines.Length} found); update the held continuation.");
            }

            Type stateMachine = stateMachines[0];
            return (callback, state) =>
                Resumes(callback.Target, stateMachine)
                || Resumes(state, stateMachine)
                || Resumes((state as Delegate)?.Target, stateMachine);
        }

        public Task RunAsync(Func<Task> operation)
        {
            var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(
                _ =>
                {
                    try
                    {
                        started.SetResult(operation());
                    }
                    catch (Exception ex)
                    {
                        started.SetException(ex);
                    }
                },
                null);
            return started.Task.Unwrap();
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_held)
            {
                if (!_released && _hold(d, state))
                {
                    _held.Add((d, state));
                    FirstHeld.TrySetResult();
                    return;
                }

                if (!_closed)
                {
                    _queue.Add((d, state));
                    return;
                }
            }

            // A late continuation after teardown still runs, so it cannot fault the poster or be lost.
            ThreadPool.UnsafeQueueUserWorkItem(static item => item.Callback(item.State), (Callback: d, State: state), preferLocal: false);
        }

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();

        public override SynchronizationContext CreateCopy() => this;

        public void Release()
        {
            lock (_held)
            {
                _released = true;
                foreach ((SendOrPostCallback Callback, object? State) item in _held)
                {
                    _queue.Add(item);
                }

                _held.Clear();
            }
        }

        public bool WaitForStop(TimeSpan timeout) => Stopped = _pump.Join(timeout);

        public void Dispose()
        {
            Release();
            lock (_held)
            {
                _closed = true;
                _queue.CompleteAdding();
            }

            // Bounded: a pump still blocked keeps draining an undisposed queue instead of failing with an
            // ObjectDisposedException that would hide the test's own failure. It is a background thread.
            if (WaitForStop(_joinTimeout))
            {
                _queue.Dispose();
            }
        }

        private static bool Resumes(object? target, Type stateMachine)
        {
            Type? type = target?.GetType();
            return type is not null && (type == stateMachine || type.GetGenericArguments().Contains(stateMachine));
        }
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

    private sealed class MoonrakerHandler(
        Func<string, CancellationToken, Task> onRequest,
        Func<Uri, CancellationToken, Task>? onUri = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (onUri is not null)
            {
                await onUri(request.RequestUri, cancellationToken);
            }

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

    private sealed class BreakerFailureLog : ILogger<CircuitBreakerService>
    {
        private readonly ConcurrentQueue<string> _failures = new();

        public IReadOnlyList<string> Failures => [.. _failures];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string message = formatter(state, exception);
            if (logLevel == LogLevel.Warning && message.Contains("recorded failure", StringComparison.Ordinal))
            {
                _failures.Enqueue(message);
            }
        }
    }
}
