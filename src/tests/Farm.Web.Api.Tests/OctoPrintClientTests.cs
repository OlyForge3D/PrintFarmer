using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Farm.Backend.Plugin.OctoPrint;
using Farm.Infrastructure;
using Farm.Infrastructure.Contracts.Printers.OctoPrint;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;

namespace Farm.Web.Api.Tests;

public class OctoPrintClientTests
{
    private static (OctoPrintClient client, Mock<HttpMessageHandler> handler, List<HttpRequestMessage> recorded) CreateClient(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        List<HttpRequestMessage> recorded = new List<HttpRequestMessage>();
        Mock<HttpMessageHandler> handler = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        _ = handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken _) =>
            {
                recorded.Add(req);
                return responder(req);
            });
#pragma warning disable CA2000 // Dispose objects before losing scope - HttpClient is owned by the test client for test lifetime
        HttpClient http = new HttpClient(handler.Object);
#pragma warning restore CA2000
        OctoPrintClient client = new OctoPrintClient(http, null, new Farm.Infrastructure.Settings.BackendTimeoutSettings());
        return (client, handler, recorded);
    }

    private static HttpResponseMessage Json(object obj, HttpStatusCode code = HttpStatusCode.OK)
    {
        string json = JsonSerializer.Serialize(obj);
        return new HttpResponseMessage(code)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    [Fact]
    public async Task GetPrinterStatusAsync_BreakerTimeout_CountsAsPrinterFailure()
    {
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "OctoPrint",
            ServerUrl = "http://octo",
            Backend = (int)PrinterBackend.OctoPrint,
        };
        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        CircuitBreaker breaker = breakers.GetCircuitBreaker($"octoprint-{printer.Id}", timeout: TimeSpan.FromMilliseconds(100));
        var client = new Mock<IOctoPrintClient>();
        client.Setup(c => c.GetPrinterStateAsync(printer.BackendUrl, printer.Credential, It.IsAny<CancellationToken>()))
            .Returns(async Task<OctoPrintPrinterState?> (string _, PrinterCredential? _, CancellationToken token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new OctoPrintPrinterState();
            });
        var status = new OctoPrintStatusClient(client.Object, breakers,
            new ManagedSpoolProviderHelper(Mock.Of<Farm.Infrastructure.Services.Spoolman.ISpoolmanStatusCache>(),
                NullLogger<ManagedSpoolProviderHelper>.Instance), NullLogger<OctoPrintStatusClient>.Instance);

        PrinterStatusDto result = await status.GetPrinterStatusAsync(printer, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        result.IsOnline.Should().BeFalse();
        breaker.FailureCount.Should().Be(1);
    }

    public enum StatusStall
    {
        BreakerOnly,
        BreakerThenCaller,
        CallerFirst,
        CallerBeforeCall,
        ClientDeadlineOnly,
        ClientDeadlineThenCaller,
    }

    // Issue #4161: the first cancellation source decides breaker accounting at either status GET, through the real
    // adapter, OctoPrintClient and HttpClient. Gates fix the order; no sleeps infer it. The breaker deadline and
    // OctoPrint's 1 s command deadline for the held request both run on a manual clock advanced only once the stalled
    // request is held, so no read races a wall-clock deadline. One prior failure is recorded while
    // the stalled request is held (after any earlier stage's successful reset), so a reset (0), a neutral outcome (1)
    // and a counted timeout (2) are distinguishable.
    [Theory]
    [InlineData("/api/printer", StatusStall.BreakerOnly, 2)]
    [InlineData("/api/job", StatusStall.BreakerOnly, 2)]
    [InlineData("/api/printer", StatusStall.BreakerThenCaller, 2)]
    [InlineData("/api/job", StatusStall.BreakerThenCaller, 2)]
    [InlineData("/api/printer", StatusStall.CallerFirst, 1)]
    [InlineData("/api/job", StatusStall.CallerFirst, 1)]
    [InlineData("/api/printer", StatusStall.CallerBeforeCall, 1)]
    // Existing policy, pinned rather than changed: OctoPrint's own command deadline makes the client return null, which
    // the breaker records as a success (at the printer stage the job read then also succeeds).
    [InlineData("/api/printer", StatusStall.ClientDeadlineOnly, 0)]
    [InlineData("/api/job", StatusStall.ClientDeadlineOnly, 0)]
    // When the caller cancels after the client deadline fired but before the cancellation is handled, the client
    // classifies it by caller state at catch time and rethrows; the read ends as a neutral caller cancellation.
    [InlineData("/api/printer", StatusStall.ClientDeadlineThenCaller, 1)]
    [InlineData("/api/job", StatusStall.ClientDeadlineThenCaller, 1)]
    public async Task GetPrinterStatusAsync_CancellationOrder_CountsOnlyBreakerFirstTimeouts_AndRecovers(
        string stalledPath,
        StatusStall stall,
        int expectedFailures)
    {
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = "OctoPrint",
            ServerUrl = "http://octo",
            Backend = (int)PrinterBackend.OctoPrint,
        };
        using var caller = new CancellationTokenSource();
        bool clientDeadline = stall is StatusStall.ClientDeadlineOnly or StatusStall.ClientDeadlineThenCaller;
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var breaker = new CircuitBreaker(5, TimeSpan.FromMinutes(1), null, NullLogger<CircuitBreaker>.Instance, clock);
        var breakers = new Mock<ICircuitBreakerService>(MockBehavior.Strict);
        breakers.Setup(b => b.GetCircuitBreaker(
                $"octoprint-{printer.Id}", It.IsAny<int?>(), It.IsAny<TimeSpan?>(), It.IsAny<TimeSpan?>()))
            .Returns(breaker);

        using var handler = new GatedOctoPrintHandler(stalledPath, () => caller.IsCancellationRequested);
        using var http = new HttpClient(handler);
        var normal = new OctoPrintClient(http, null, new Farm.Infrastructure.Settings.BackendTimeoutSettings());
        var shortDeadline = new OctoPrintClient(
            http, null, new Farm.Infrastructure.Settings.BackendTimeoutSettings { CommandTimeoutSeconds = 1 }, clock);
        IOctoPrintClient For(string path) => clientDeadline && !handler.Healthy && path == stalledPath ? shortDeadline : normal;
        var client = new Mock<IOctoPrintClient>(MockBehavior.Strict);
        client.Setup(c => c.GetPrinterStateAsync(printer.BackendUrl, printer.Credential, It.IsAny<CancellationToken>()))
            .Returns(async (string url, PrinterCredential? credential, CancellationToken token) =>
                await For("/api/printer").GetPrinterStateAsync(url, credential, token));
        client.Setup(c => c.GetJobStatusAsync(printer.BackendUrl, printer.Credential, It.IsAny<CancellationToken>()))
            .Returns(async (string url, PrinterCredential? credential, CancellationToken token) =>
                await For("/api/job").GetJobStatusAsync(url, credential, token));
        var status = new OctoPrintStatusClient(
            client.Object,
            breakers.Object,
            new ManagedSpoolProviderHelper(Mock.Of<Farm.Infrastructure.Services.Spoolman.ISpoolmanStatusCache>(),
                NullLogger<ManagedSpoolProviderHelper>.Instance),
            NullLogger<OctoPrintStatusClient>.Instance);

        async Task SeedPriorFailureAsync()
        {
            await breaker.Invoking(b => b.ExecuteAsync<int>(_ => Task.FromException<int>(new TimeoutException("prior"))))
                .Should().ThrowAsync<TimeoutException>();
            breaker.FailureCount.Should().Be(1);
        }

        // The caller is cancelled synchronously throughout: CancelAsync runs the in-flight read's linked-token callbacks
        // on the thread pool, so under CI load the test could stall past StatusTestWait waiting for a pool thread.
        if (stall == StatusStall.CallerBeforeCall)
        {
            await SeedPriorFailureAsync();
            caller.Cancel();
        }

        // Started inline, rather than through Task.Run, and without the test's SynchronizationContext: xUnit's context
        // posts every continuation to the thread pool, so the read would wait for a pool thread at each await. Without it
        // the read runs here until the gated handler holds the stalled request.
        Task<PrinterStatusDto> read = WithoutSynchronizationContext(() => status.GetPrinterStatusAsync(printer, caller.Token));
        if (stall != StatusStall.CallerBeforeCall)
        {
            await handler.Entered.Task.WaitAsync(StatusTestWait);
            await SeedPriorFailureAsync();
            if (stall == StatusStall.CallerFirst)
            {
                caller.Cancel();
            }
            else if (clientDeadline)
            {
                // Both of the held read's deadlines run on the manual clock, so only advancing it can fire them.
                clock.ActiveTimerCount.Should().Be(2, "the 1 s client deadline and the 1 min breaker deadline are pending");
                // Fires only the held read's 1 s client deadline; its 1 min breaker deadline stays pending.
                clock.Advance(TimeSpan.FromSeconds(1));
            }
            else
            {
                // Fires the held read's breaker deadline; only that read's deadline timer is active.
                clock.Advance(TimeSpan.FromMinutes(1));
            }

            bool callerCancelledWhenFired = await handler.Fired.Task.WaitAsync(StatusTestWait);
            callerCancelledWhenFired.Should().Be(stall == StatusStall.CallerFirst);
            if (stall is StatusStall.BreakerThenCaller or StatusStall.ClientDeadlineThenCaller)
            {
                // The caller gives up after the first source fired but before anything handles the exception.
                caller.Cancel();
            }

            // Also without the context, which would otherwise stop the held read's continuations running inline: the
            // release finishes the read on this thread before the wait below.
            WithoutSynchronizationContext(handler.Release.TrySetResult).Should().BeTrue();
        }

        PrinterStatusDto result = await read.WaitAsync(StatusTestWait);
        // A null job read still reports the operational printer; every other failed read reports offline.
        result.IsOnline.Should().Be(stall == StatusStall.ClientDeadlineOnly && stalledPath == "/api/job");
        breaker.FailureCount.Should().Be(expectedFailures);
        breaker.State.Should().Be(CircuitState.Closed);
        string[] expectedRequests = stall switch
        {
            StatusStall.CallerBeforeCall => [],
            _ when stalledPath == "/api/job" => ["/api/printer", "/api/job"],
            // A null printer read does not stop the job read.
            StatusStall.ClientDeadlineOnly => ["/api/printer", "/api/job"],
            _ => ["/api/printer"],
        };
        handler.Snapshot().Should().Equal(expectedRequests, "a failed status read is not replayed");

        handler.Healthy = true;
        PrinterStatusDto healthy = await status.GetPrinterStatusAsync(printer, CancellationToken.None)
            .WaitAsync(StatusTestWait);

        healthy.IsOnline.Should().BeTrue();
        healthy.JobName.Should().Be("healthy.gcode");
        breaker.FailureCount.Should().Be(0);
        breaker.State.Should().Be(CircuitState.Closed);
        string[] afterRecovery = [.. expectedRequests, "/api/printer", "/api/job"];
        handler.Snapshot().Should().Equal(afterRecovery);
    }

    // Marked timeouts count once at either stage even when the caller has also cancelled.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GetPrinterStatusAsync_MarkedTimeoutAfterCallerCancellation_CountsOnce(bool jobStage, bool wrapped)
    {
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = "OctoPrint",
            ServerUrl = "http://octo",
            Backend = (int)PrinterBackend.OctoPrint,
        };
        using var caller = new CancellationTokenSource();
        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        CircuitBreaker breaker = breakers.GetCircuitBreaker($"octoprint-{printer.Id}");
        int calls = 0;

        async Task<T> TimeoutAsync<T>()
        {
            calls++;
            // Synchronous on purpose: CancelAsync runs the breaker's linked-token callbacks on the thread pool, so
            // under CI load the read could stall past StatusTestWait. Inline callbacks keep the read pool-independent.
            caller.Cancel();
            await Task.CompletedTask;
            var timeout = new TimeoutException("OctoPrint request timed out");
            throw wrapped ? new TaskCanceledException("timed out", timeout) : timeout;
        }

        var client = new Mock<IOctoPrintClient>(MockBehavior.Strict);
        client.Setup(c => c.GetPrinterStateAsync(printer.BackendUrl, printer.Credential, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (jobStage)
                {
                    calls++;
                    return new OctoPrintPrinterState { State = "Operational", Operational = true };
                }

                return await TimeoutAsync<OctoPrintPrinterState?>();
            });
        client.Setup(c => c.GetJobStatusAsync(printer.BackendUrl, printer.Credential, It.IsAny<CancellationToken>()))
            .Returns(async () => await TimeoutAsync<OctoPrintJobStatus?>());
        var status = new OctoPrintStatusClient(client.Object, breakers,
            new ManagedSpoolProviderHelper(Mock.Of<Farm.Infrastructure.Services.Spoolman.ISpoolmanStatusCache>(),
                NullLogger<ManagedSpoolProviderHelper>.Instance), NullLogger<OctoPrintStatusClient>.Instance);

        PrinterStatusDto result = await status.GetPrinterStatusAsync(printer, caller.Token).WaitAsync(StatusTestWait);

        result.IsOnline.Should().BeFalse();
        caller.IsCancellationRequested.Should().BeTrue();
        calls.Should().Be(jobStage ? 2 : 1);
        breaker.FailureCount.Should().Be(1);
    }

    private static readonly TimeSpan StatusTestWait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task EmergencyStopAsync_CommandDeadline_FollowsInjectedTimeProvider()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        using var handler = new UntilCancelledHandler();
        using var http = new HttpClient(handler);
        var client = new OctoPrintClient(
            http, null, new Farm.Infrastructure.Settings.BackendTimeoutSettings { CommandTimeoutSeconds = 5 }, clock);

        Task<bool> stop = client.EmergencyStopAsync("http://octo", null);
        await handler.Entered.Task.WaitAsync(StatusTestWait);

        clock.ActiveTimerCount.Should().Be(1, "the command deadline is scheduled on the injected clock");
        clock.Advance(TimeSpan.FromSeconds(4));
        stop.IsCompleted.Should().BeFalse("the 5 s deadline has not elapsed on the injected clock");
        clock.Advance(TimeSpan.FromSeconds(1));
        await stop.Invoking(s => s.WaitAsync(StatusTestWait)).Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class UntilCancelledHandler : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private static T WithoutSynchronizationContext<T>(Func<T> action)
    {
        SynchronizationContext? context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return action();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    private sealed class GatedOctoPrintHandler(string stalledPath, Func<bool> callerCancelled) : HttpMessageHandler
    {
        private readonly List<string> _requests = [];

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Fired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Continuations run synchronously: releasing the held request finishes the read on the releasing thread.
        public TaskCompletionSource Release { get; } = new();

        public bool Healthy { get; set; }

        public string[] Snapshot()
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            lock (_requests)
            {
                _requests.Add(path);
            }

            if (!Healthy && path == stalledPath)
            {
                Entered.TrySetResult();
                // Sampled when the first source cancels the request, before the test may cancel the caller.
                using (cancellationToken.Register(() => Fired.TrySetResult(callerCancelled())))
                {
                    // Hold the original unmarked cancellation until the test, having seen it fire, releases it. Awaited
                    // directly (the test bounds the read) so the release resumes this handler inline, not on the pool.
#pragma warning disable VSTHRD003 // Release is a TaskCompletionSource this test controls to hold the request open; not a foreign/UI-thread task.
                    await Release.Task;
#pragma warning restore VSTHRD003
                }

                throw new TaskCanceledException("unmarked request cancellation", null, cancellationToken);
            }

            return path == "/api/printer"
                ? Json(new { state = new { text = "Operational", flags = new { operational = true, printing = false } } })
                : Json(new { job = new { file = new { name = Healthy ? "healthy.gcode" : "stalled-before.gcode" } }, progress = new { completion = 10.0 } });
        }

        protected override void Dispose(bool disposing)
        {
            // A test that fails before releasing the held request still ends it instead of leaving the read pending.
            if (disposing)
            {
                Release.TrySetCanceled();
            }

            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task GetPrinterStateAsync_ParsesStateAndTemps()
    {
        (OctoPrintClient? client, _, List<HttpRequestMessage>? _) = CreateClient(req =>
        {
            _ = req.RequestUri!.AbsolutePath.Should().Be("/api/printer");
            return Json(new
            {
                state = new
                {
                    text = "Operational",
                    flags = new { operational = true, printing = false }
                },
                temperature = new
                {
                    tool0 = new { actual = 210.5, target = 215.0 },
                    bed = new { actual = 60.0, target = 65.0 }
                }
            });
        });
        OctoPrintPrinterState? state = await client.GetPrinterStateAsync("http://octo", new PrinterCredential { ApiKey = "key" });
        _ = state.Should().NotBeNull();
        _ = state!.State.Should().Be("Operational");
        _ = state.Operational.Should().BeTrue();
    }

    [Fact]
    public async Task GetJobStatusAsync_ParsesJobName()
    {
        (OctoPrintClient? client, _, List<HttpRequestMessage>? _) = CreateClient(req =>
        {
            _ = req.RequestUri!.AbsolutePath.Should().Be("/api/job");
            return Json(new
            {
                job = new { file = new { name = "test.gcode" } },
                progress = new { completion = 42.0 }
            });
        });
        OctoPrintJobStatus? status = await client.GetJobStatusAsync("http://octo", new PrinterCredential { ApiKey = "key" });
        _ = status.Should().NotBeNull();
        _ = status!.Filename.Should().Be("test.gcode");
        _ = status.Progress.Should().Be(42.0);
    }

    [Fact]
    public async Task PluginDetection_ParsesPluginsList()
    {
        (OctoPrintClient? client, _, List<HttpRequestMessage>? _) = CreateClient(req =>
        {
            _ = req.RequestUri!.AbsolutePath.Should().Be("/api/plugins");
            return Json(new
            {
                plugins = new[] {
                    new { key = "display_current_position" },
                    new { key = "spoolmanager" },
                    new { key = "spoolman" }
                }
            });
        });
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, "http://octo/api/plugins");
        request.Headers.Add("X-Api-Key", "key");
        // Use reflection to access internal HttpClient property
        PropertyInfo? httpClientProp = typeof(OctoPrintClient).GetProperty("HttpClient", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(httpClientProp);
        object? httpClientObj = httpClientProp.GetValue(client);
        Assert.NotNull(httpClientObj);
        HttpClient httpClient = (HttpClient)httpClientObj!;
        using HttpResponseMessage response = await httpClient.SendAsync(request);
        string pluginsJson = await response.Content.ReadAsStringAsync();
        JsonDocument doc = JsonDocument.Parse(pluginsJson);
        List<string?> keys = doc.RootElement.GetProperty("plugins").EnumerateArray().Select(p => p.GetProperty("key").GetString()).ToList();
        _ = keys.Should().Contain(new[] { "display_current_position", "spoolmanager", "spoolman" });
    }

    [Fact]
    public async Task GetHistoryJobAsync_Explicit404_ThrowsKeyNotFound()
    {
        (OctoPrintClient client, _, _) = CreateClient(_ =>
            new HttpResponseMessage(HttpStatusCode.NotFound));

        Func<Task> action = async () => await client.GetHistoryJobAsync(
            "http://octo",
            "missing",
            new PrinterCredential { ApiKey = "key" });

        await action.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Theory]
    [InlineData("""{"success":false}""")]
    [InlineData("""{"success":true}""")]
    [InlineData("""not-json""")]
    public async Task GetHistoryJobAsync_InvalidApplicationOrPayload_ThrowsInvalidData(
        string payload)
    {
        (OctoPrintClient client, _, _) = CreateClient(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            });

        Func<Task> action = async () => await client.GetHistoryJobAsync(
            "http://octo",
            "provider-job",
            new PrinterCredential { ApiKey = "key" });

        await action.Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData("""{"success":true,"count":0}""")]
    [InlineData("""{"success":true,"results":[]}""")]
    [InlineData("""{"success":true,"count":"one","results":[]}""")]
    public async Task GetHistoryListAsync_IncompleteEnvelope_IsUnavailable(
        string payload)
    {
        (OctoPrintClient client, _, _) = CreateClient(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    payload,
                    Encoding.UTF8,
                    "application/json"),
            });

        HistoryListResponse? history = await client.GetHistoryListAsync(
            "http://octo",
            credential: new PrinterCredential { ApiKey = "key" });

        history.Should().BeNull();
    }

    [Fact]
    public async Task GetHistoryListAsync_CompleteEntries_AreAuthoritative()
    {
        (OctoPrintClient client, _, _) = CreateClient(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {"success":true,"count":1,"results":[{"name":"a.gcode","success":true,"timestamp":1700000000}]}
                    """,
                    Encoding.UTF8,
                    "application/json"),
            });

        HistoryListResponse? history = await client.GetHistoryListAsync(
            "http://octo",
            credential: new PrinterCredential { ApiKey = "key" });

        history.Should().NotBeNull();
        history!.Jobs.Should().ContainSingle();
        history.Jobs[0].JobId.Should().Be("a.gcode");
        history.AuthorityEvidence!.ProvesCompleteSource.Should().BeTrue();
    }

    [Fact]
    public async Task GetHistoryListAsync_MalformedEntry_DoesNotShiftRequestedValidRange()
    {
        (OctoPrintClient client, _, _) = CreateClient(request =>
            Json(ReadQueryInt(request, "start") == 0
                ? new
                {
                    success = true,
                    count = 3,
                    results = new[]
                    {
                        new { name = "bad.gcode", success = true, timestamp = (int?)null },
                        new { name = "first.gcode", success = true, timestamp = (int?)1700000000 },
                    },
                }
                : new
                {
                    success = true,
                    count = 3,
                    results = new[]
                    {
                        new { name = "second.gcode", success = true, timestamp = (int?)1700000001 },
                    },
                }));

        HistoryListResponse? history = await client.GetHistoryListAsync(
            "http://octo",
            limit: 1,
            start: 1,
            credential: new PrinterCredential { ApiKey = "key" });

        history.Should().NotBeNull();
        history!.Jobs.Should().ContainSingle()
            .Which.JobId.Should().Be("second.gcode");
        history.ExaminedSourceEntries.Should().Be(3);
        history.AuthorityEvidence!.ProvesCompleteSource.Should().BeTrue();
        history.AuthorityEvidence.ProvesRequestedRange.Should().BeTrue();
        history.AuthorityEvidence.ExcludedEntryCount.Should().Be(1);
        history.ExcludedEntries.Should().ContainSingle().Which.Should().Be(
            new HistoryExcludedEntryEvidence(
                "bad.gcode",
                "bad.gcode",
                StartTime: null,
                Reason: "malformed_history_entry"));
    }

    [Fact]
    public async Task GetHistoryListAsync_ScalarEntries_AreExcludedWithoutShiftingValidRange()
    {
        (OctoPrintClient client, _, _) = CreateClient(request =>
        {
            int start = ReadQueryInt(request, "start");
            string payload = start switch
            {
                0 => """{"success":true,"count":5,"results":[null,"malformed"]}""",
                2 => """{"success":true,"count":5,"results":[42,{"name":"first.gcode","success":true,"timestamp":1700000000}]}""",
                _ => """{"success":true,"count":5,"results":[{"name":"second.gcode","success":true,"timestamp":1700000001}]}""",
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    payload,
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        HistoryListResponse? history = await client.GetHistoryListAsync(
            "http://octo",
            limit: 1,
            start: 1,
            credential: new PrinterCredential { ApiKey = "key" });

        history.Should().NotBeNull();
        history!.Jobs.Should().ContainSingle()
            .Which.JobId.Should().Be("second.gcode");
        history.ExaminedSourceEntries.Should().Be(5);
        history.AuthorityEvidence!.ProvesCompleteSource.Should().BeTrue();
        history.AuthorityEvidence.ProvesRequestedRange.Should().BeTrue();
        history.AuthorityEvidence.ExcludedEntryCount.Should().Be(3);
        history.ExcludedEntries.Should().HaveCount(3)
            .And.OnlyContain(entry =>
                entry.BackendJobId == null &&
                entry.Filename == null &&
                entry.StartTime == null);
    }

    [Fact]
    public async Task GetHistoryListAsync_Total250Limit100_ProvesRequestedRange()
    {
        var entries = Enumerable.Range(0, 250)
            .Select(index => new
            {
                name = $"job-{index:D3}.gcode",
                success = true,
                timestamp = 1700000000 + index,
            })
            .ToArray();
        (OctoPrintClient client, _, List<HttpRequestMessage> recorded) =
            CreateClient(request =>
            {
                int start = ReadQueryInt(request, "start");
                int limit = ReadQueryInt(request, "limit");
                return Json(new
                {
                    success = true,
                    count = entries.Length,
                    results = entries.Skip(start).Take(Math.Min(limit, 100)),
                });
            });

        HistoryListResponse? history = await client.GetHistoryListAsync(
            "http://octo",
            limit: 100,
            start: 0,
            credential: new PrinterCredential { ApiKey = "key" });

        history.Should().NotBeNull();
        history!.Count.Should().Be(250);
        history.Jobs.Should().HaveCount(100);
        history.AuthorityEvidence!.ProvesCompleteSource.Should().BeFalse();
        history.AuthorityEvidence.ProvesRequestedRange.Should().BeTrue();
        recorded.Should().ContainSingle();
    }

    [Fact]
    public async Task GetHistoryListAsync_ExactNonOrderedRange_UsesTwoRequests()
    {
        var entries = Enumerable.Range(0, 250)
            .Select(index => new
            {
                name = $"job-{index:D3}.gcode",
                success = true,
                timestamp = 1700000000 + index,
            })
            .ToArray();
        (OctoPrintClient client, _, List<HttpRequestMessage> recorded) =
            CreateClient(request =>
            {
                int start = ReadQueryInt(request, "start");
                int limit = ReadQueryInt(request, "limit");
                return Json(new
                {
                    success = true,
                    count = entries.Length,
                    results = entries.Skip(start).Take(limit),
                });
            });

        HistoryListResponse? history = await client.GetHistoryListAsync(
            "http://octo",
            limit: 50,
            start: 100,
            credential: new PrinterCredential { ApiKey = "key" });

        recorded.Select(request => request.RequestUri!.PathAndQuery).Should().Equal(
            "/api/history?limit=100&start=0",
            "/api/history?limit=50&start=100");
        history.Should().NotBeNull();
        history!.Jobs.Select(job => job.JobId).Should().Equal(
            Enumerable.Range(100, 50)
                .Select(index => $"job-{index:D3}.gcode"));
        history.AuthorityEvidence!.ProvesRequestedRange.Should().BeTrue();
    }

    [Fact]
    public async Task GetHistoryListAsync_ExactNonOrderedRangeAtAuthorityBoundary_UsesTwentyRequests()
    {
        var entries = Enumerable.Range(0, 2500)
            .Select(index => new
            {
                name = $"job-{index:D4}.gcode",
                success = true,
                timestamp = 1700000000 + index,
            })
            .ToArray();
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(request =>
        {
            requestCount++;
            int start = ReadQueryInt(request, "start");
            int limit = ReadQueryInt(request, "limit");
            return Json(new
            {
                success = true,
                count = entries.Length,
                results = entries.Skip(start).Take(limit),
            });
        });

        HistoryListResponse? history = await client.GetHistoryListAsync(
            "http://octo",
            limit: 2000,
            start: 0,
            credential: new PrinterCredential { ApiKey = "key" });

        requestCount.Should().Be(20);
        history.Should().NotBeNull();
        history!.Jobs.Should().HaveCount(2000);
        history.Jobs[0].JobId.Should().Be("job-0000.gcode");
        history.Jobs[^1].JobId.Should().Be("job-1999.gcode");
        history.AuthorityEvidence!.ProvesRequestedRange.Should().BeTrue();
    }

    [Fact]
    public async Task GetHistoryListAsync_ExactNonOrderedRangeNeedsEntryBeyondAuthorityBoundary_FailsAfterTwentyRequests()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(request =>
        {
            requestCount++;
            int start = ReadQueryInt(request, "start");
            int limit = ReadQueryInt(request, "limit");
            IEnumerable<object> results = Enumerable.Range(start, limit)
                .Select(index => index == 0
                    ? (object)new { name = "malformed.gcode", success = true }
                    : new
                    {
                        name = $"job-{index:D4}.gcode",
                        success = true,
                        timestamp = 1700000000 + index,
                    });
            return Json(new
            {
                success = true,
                count = 2500,
                results,
            });
        });

        Func<Task> action = async () => await client.GetHistoryListAsync(
            "http://octo",
            limit: 2000,
            start: 0,
            credential: new PrinterCredential { ApiKey = "key" });

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*20 pages and 2000 source entries*");
        requestCount.Should().Be(20);
    }

    [Fact]
    public async Task GetHistoryListAsync_ExactNonOrderedRangeCountDrift_FailsAfterTwoRequests()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(request =>
        {
            requestCount++;
            int start = ReadQueryInt(request, "start");
            int limit = ReadQueryInt(request, "limit");
            return Json(new
            {
                success = true,
                count = start == 0 ? 250 : 249,
                results = Enumerable.Range(start, limit)
                    .Select(index => new
                    {
                        name = $"job-{index:D3}.gcode",
                        success = true,
                        timestamp = 1700000000 + index,
                    }),
            });
        });

        Func<Task> action = async () => await client.GetHistoryListAsync(
            "http://octo",
            limit: 50,
            start: 100,
            credential: new PrinterCredential { ApiKey = "key" });

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*count changed during an authoritative list scan*");
        requestCount.Should().Be(2);
    }

    [Fact]
    public async Task GetHistoryListAsync_ProviderCap100_Request10000_ReturnsAll1000()
    {
        var entries = Enumerable.Range(0, 1000)
            .Select(index => new
            {
                name = $"seed-{index:D4}.gcode",
                success = true,
                timestamp = 1700000000 + index,
            })
            .ToArray();
        (OctoPrintClient client, _, List<HttpRequestMessage> recorded) =
            CreateClient(request =>
            {
                int start = ReadQueryInt(request, "start");
                int limit = ReadQueryInt(request, "limit");
                return Json(new
                {
                    success = true,
                    count = entries.Length,
                    results = entries.Skip(start).Take(Math.Min(limit, 100)),
                });
            });

        HistoryListResponse? history = await client.GetHistoryListAsync(
            "http://octo",
            limit: 10000,
            start: 0,
            credential: new PrinterCredential { ApiKey = "key" });

        history.Should().NotBeNull();
        history!.Jobs.Should().HaveCount(1000);
        history.AuthorityEvidence!.ProvesCompleteSource.Should().BeTrue();
        history.AuthorityEvidence.ProvesRequestedRange.Should().BeTrue();
        recorded.Should().HaveCount(10);
    }

    [Fact]
    public async Task GetHistoryListAsync_ModalDescendingRequest_ReturnsNewest50AfterThreeRequests()
    {
        var entries = Enumerable.Range(0, 205)
            .Select(index => new
            {
                name = $"job-{index:D3}.gcode",
                success = true,
                timestamp = 1700000000 + index,
            })
            .ToArray();
        (OctoPrintClient client, _, List<HttpRequestMessage> recorded) =
            CreateClient(request =>
            {
                int start = ReadQueryInt(request, "start");
                int limit = ReadQueryInt(request, "limit");
                return Json(new
                {
                    success = true,
                    count = entries.Length,
                    results = entries.Skip(start).Take(limit),
                });
            });

        HistoryListResponse? history = await client.GetHistoryListAsync(
            "http://octo",
            limit: 50,
            order: "desc",
            credential: new PrinterCredential { ApiKey = "key" });

        recorded.Select(request => request.RequestUri!.PathAndQuery).Should().Equal(
            "/api/history?limit=100&start=0",
            "/api/history?limit=100&start=100",
            "/api/history?limit=100&start=200");
        history.Should().NotBeNull();
        history!.Count.Should().Be(205);
        history.Jobs.Select(job => job.JobId).Should().Equal(
            Enumerable.Range(155, 50)
                .Reverse()
                .Select(index => $"job-{index:D3}.gcode"));
        history.AuthorityEvidence!.ProvesCompleteSource.Should().BeTrue();
        history.AuthorityEvidence.ProvesRequestedRange.Should().BeTrue();
    }

    [Fact]
    public async Task GetHistoryListAsync_ModalDescendingRequest_AtFullScanBoundUsesTwentyRequests()
    {
        var entries = Enumerable.Range(0, 2000)
            .Select(index => new
            {
                name = $"job-{index:D4}.gcode",
                success = true,
                timestamp = 1700000000 + index,
            })
            .ToArray();
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(request =>
        {
            requestCount++;
            int start = ReadQueryInt(request, "start");
            int limit = ReadQueryInt(request, "limit");
            return Json(new
            {
                success = true,
                count = entries.Length,
                results = entries.Skip(start).Take(limit),
            });
        });

        HistoryListResponse? history = await client.GetHistoryListAsync(
            "http://octo",
            limit: 50,
            order: "desc",
            credential: new PrinterCredential { ApiKey = "key" });

        requestCount.Should().Be(20);
        history.Should().NotBeNull();
        history!.Jobs.Should().HaveCount(50);
        history.Jobs[0].JobId.Should().Be("job-1999.gcode");
        history.Jobs[^1].JobId.Should().Be("job-1950.gcode");
        history.AuthorityEvidence!.ProvesCompleteSource.Should().BeTrue();
    }

    [Fact]
    public async Task GetHistoryListAsync_ModalDescendingRequest_AboveFullScanBoundFailsAfterOneRequest()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(_ =>
        {
            requestCount++;
            return Json(new
            {
                success = true,
                count = 2001,
                results = new[]
                {
                    new
                    {
                        name = "job-1.gcode",
                        success = true,
                        timestamp = 1700000000,
                    },
                },
            });
        });

        Func<Task> action = async () => await client.GetHistoryListAsync(
            "http://octo",
            limit: 50,
            order: "desc",
            credential: new PrinterCredential { ApiKey = "key" });

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*authoritative list scan limit of 2000*");
        requestCount.Should().Be(1);
    }

    [Fact]
    public async Task GetHistoryListAsync_ModalDescendingRequest_DriftingCountFailsAfterTwoRequests()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(request =>
        {
            requestCount++;
            int start = ReadQueryInt(request, "start");
            int count = start == 0 ? 150 : 149;
            int resultCount = Math.Min(100, Math.Max(0, count - start));
            return Json(new
            {
                success = true,
                count,
                results = Enumerable.Range(start, resultCount)
                    .Select(index => new
                    {
                        name = $"job-{index:D3}.gcode",
                        success = true,
                        timestamp = 1700000000 + index,
                    }),
            });
        });

        Func<Task> action = async () => await client.GetHistoryListAsync(
            "http://octo",
            limit: 50,
            order: "desc",
            credential: new PrinterCredential { ApiKey = "key" });

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*count changed during an authoritative list scan*");
        requestCount.Should().Be(2);
    }

    [Fact]
    public async Task GetHistoryListAsync_ModalDescendingRequest_NonProgressFailsAfterTwoRequests()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(request =>
        {
            requestCount++;
            int start = ReadQueryInt(request, "start");
            return Json(new
            {
                success = true,
                count = 101,
                results = start == 0
                    ? Enumerable.Range(0, 100).Select(index => new
                    {
                        name = $"job-{index:D3}.gcode",
                        success = true,
                        timestamp = 1700000000 + index,
                    }).ToArray()
                    : [],
            });
        });

        Func<Task> action = async () => await client.GetHistoryListAsync(
            "http://octo",
            limit: 50,
            order: "desc",
            credential: new PrinterCredential { ApiKey = "key" });

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*ended before the advertised source count*");
        requestCount.Should().Be(2);
    }

    [Fact]
    public async Task GetHistoryListAsync_ModalDescendingRequest_PageOverrunFailsAfterTwoRequests()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(request =>
        {
            requestCount++;
            int start = ReadQueryInt(request, "start");
            return Json(new
            {
                success = true,
                count = 150,
                results = Enumerable.Range(start, 100).Select(index => new
                {
                    name = $"job-{index:D3}.gcode",
                    success = true,
                    timestamp = 1700000000 + index,
                }),
            });
        });

        Func<Task> action = async () => await client.GetHistoryListAsync(
            "http://octo",
            limit: 50,
            order: "desc",
            credential: new PrinterCredential { ApiKey = "key" });

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*count did not cover the returned source page*");
        requestCount.Should().Be(2);
    }

    [Fact]
    public async Task GetHistoryListAsync_ModalDescendingRequest_PageLimitExhaustionFailsAfterTwentyRequests()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(request =>
        {
            requestCount++;
            int start = ReadQueryInt(request, "start");
            return Json(new
            {
                success = true,
                count = 2000,
                results = Enumerable.Range(start, 99).Select(index => new
                {
                    name = $"job-{index:D4}.gcode",
                    success = true,
                    timestamp = 1700000000 + index,
                }),
            });
        });

        Func<Task> action = async () => await client.GetHistoryListAsync(
            "http://octo",
            limit: 50,
            order: "desc",
            credential: new PrinterCredential { ApiKey = "key" });

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*20 pages and 2000 source entries*");
        requestCount.Should().Be(20);
    }

    [Fact]
    public async Task GetHistoryListAsync_ModalDescendingRequest_ResponseExceedsBodyBound()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(_ =>
        {
            requestCount++;
            HttpResponseMessage response = Json(new
            {
                success = true,
                count = 0,
                results = Array.Empty<object>(),
            });
            response.Content.Headers.ContentLength = (2 * 1024 * 1024) + 1;
            return response;
        });

        Func<Task> action = async () => await client.GetHistoryListAsync(
            "http://octo",
            limit: 50,
            order: "desc",
            credential: new PrinterCredential { ApiKey = "key" });

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*history response exceeded the size limit*");
        requestCount.Should().Be(1);
    }

    [Fact]
    public async Task GetHistoryTotalsAsync_CompletedJobs_ReturnsBoundedTotals()
    {
        (OctoPrintClient client, _, List<HttpRequestMessage> recorded) =
            CreateClient(_ => Json(new
            {
                success = true,
                count = 2,
                results = new[]
                {
                    new
                    {
                        name = "first.gcode",
                        success = true,
                        timestamp = 1700000000,
                        printTime = 120,
                        filament = new { length = 5000 },
                    },
                    new
                    {
                        name = "second.gcode",
                        success = true,
                        timestamp = 1700000100,
                        printTime = 180,
                        filament = new { length = 7000 },
                    },
                },
            }));

        HistoryTotals? totals = await client.GetHistoryTotalsAsync(
            "http://octo",
            new PrinterCredential { ApiKey = "key" });

        recorded.Should().ContainSingle();
        recorded[0].RequestUri!.PathAndQuery.Should().Be(
            "/api/history?limit=100&start=0");
        totals.Should().NotBeNull();
        totals!.JobTotals.TotalJobs.Should().Be(2);
        totals.JobTotals.TotalPrintTime.Should().Be(300);
        totals.JobTotals.TotalFilamentUsed.Should().Be(12);
    }

    [Fact]
    public async Task GetHistoryTotalsAsync_MixedStatuses_CountsAllJobsAndAggregatesCompletedJobs()
    {
        (OctoPrintClient client, _, _) = CreateClient(_ => Json(new
        {
            success = true,
            count = 3,
            results = new[]
            {
                new
                {
                    name = "completed-a.gcode",
                    success = true,
                    timestamp = 1700000000,
                    printTime = 120,
                    filament = new { length = 3000 },
                },
                new
                {
                    name = "failed.gcode",
                    success = false,
                    timestamp = 1700000100,
                    printTime = 30,
                    filament = new { length = 500 },
                },
                new
                {
                    name = "completed-b.gcode",
                    success = true,
                    timestamp = 1700000200,
                    printTime = 180,
                    filament = new { length = 7000 },
                },
            },
        }));

        HistoryTotals? totals = await client.GetHistoryTotalsAsync(
            "http://octo");

        totals.Should().NotBeNull();
        totals!.JobTotals.TotalJobs.Should().Be(3);
        totals.JobTotals.TotalPrintTime.Should().Be(300);
        totals.JobTotals.TotalFilamentUsed.Should().Be(10);
    }

    [Fact]
    public async Task GetHistoryTotalsAsync_AtAuthorityBound_UsesTwentyRequests()
    {
        var entries = Enumerable.Range(0, 2000)
            .Select(index => new
            {
                name = $"job-{index:D4}.gcode",
                success = index % 2 == 0,
                timestamp = 1700000000 + index,
                printTime = 1,
                filament = new { length = 1000 },
            })
            .ToArray();
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(request =>
        {
            requestCount++;
            int start = ReadQueryInt(request, "start");
            int limit = ReadQueryInt(request, "limit");
            return Json(new
            {
                success = true,
                count = entries.Length,
                results = entries.Skip(start).Take(limit),
            });
        });

        HistoryTotals? totals = await client.GetHistoryTotalsAsync(
            "http://octo");

        requestCount.Should().Be(20);
        totals.Should().NotBeNull();
        totals!.JobTotals.TotalJobs.Should().Be(2000);
        totals.JobTotals.TotalPrintTime.Should().Be(1000);
        totals.JobTotals.TotalFilamentUsed.Should().Be(1000);
    }

    [Fact]
    public async Task GetHistoryTotalsAsync_AboveAuthorityBound_FailsAfterOneRequest()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(_ =>
        {
            requestCount++;
            return Json(new
            {
                success = true,
                count = 2001,
                results = Array.Empty<object>(),
            });
        });

        Func<Task> action = async () =>
            await client.GetHistoryTotalsAsync("http://octo");

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*authoritative totals limit of 2000*");
        requestCount.Should().Be(1);
    }

    [Fact]
    public async Task GetHistoryTotalsAsync_CountDrift_FailsAfterTwoRequests()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(request =>
        {
            requestCount++;
            int start = ReadQueryInt(request, "start");
            return Json(new
            {
                success = true,
                count = start == 0 ? 101 : 100,
                results = start == 0
                    ? Enumerable.Range(0, 100).Select(index => new
                    {
                        name = $"job-{index:D3}.gcode",
                        success = true,
                        timestamp = 1700000000 + index,
                    }).ToArray()
                    :
                    [
                        new
                        {
                            name = "job-100.gcode",
                            success = true,
                            timestamp = 1700000100,
                        },
                    ],
            });
        });

        Func<Task> action = async () =>
            await client.GetHistoryTotalsAsync("http://octo");

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*count changed while calculating totals*");
        requestCount.Should().Be(2);
    }

    [Fact]
    public async Task GetHistoryTotalsAsync_NonProgress_FailsAfterTwoRequests()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(request =>
        {
            requestCount++;
            int start = ReadQueryInt(request, "start");
            return Json(new
            {
                success = true,
                count = 101,
                results = start == 0
                    ? Enumerable.Range(0, 100).Select(index => new
                    {
                        name = $"job-{index:D3}.gcode",
                        success = true,
                        timestamp = 1700000000 + index,
                    }).ToArray()
                    : [],
            });
        });

        Func<Task> action = async () =>
            await client.GetHistoryTotalsAsync("http://octo");

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*ended before the advertised source count*");
        requestCount.Should().Be(2);
    }

    [Fact]
    public async Task GetHistoryTotalsAsync_PageLimitExhaustion_FailsAfterTwentyRequests()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(request =>
        {
            requestCount++;
            int start = ReadQueryInt(request, "start");
            return Json(new
            {
                success = true,
                count = 2000,
                results = Enumerable.Range(start, 99).Select(index => new
                {
                    name = $"job-{index:D4}.gcode",
                    success = true,
                    timestamp = 1700000000 + index,
                }),
            });
        });

        Func<Task> action = async () =>
            await client.GetHistoryTotalsAsync("http://octo");

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*paging limit of 20 pages*");
        requestCount.Should().Be(20);
    }

    [Fact]
    public async Task GetHistoryTotalsAsync_MalformedEntry_ThrowsInvalidData()
    {
        (OctoPrintClient client, _, _) = CreateClient(_ => Json(new
        {
            success = true,
            count = 1,
            results = new[]
            {
                new
                {
                    name = "missing-timestamp.gcode",
                    success = true,
                },
            },
        }));

        Func<Task> action = async () =>
            await client.GetHistoryTotalsAsync("http://octo");

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*contained malformed entries*");
    }

    [Fact]
    public async Task GetHistoryTotalsAsync_ResponseExceedsBodyBound_FailsAfterOneRequest()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(_ =>
        {
            requestCount++;
            HttpResponseMessage response = Json(new
            {
                success = true,
                count = 0,
                results = Array.Empty<object>(),
            });
            response.Content.Headers.ContentLength = (2 * 1024 * 1024) + 1;
            return response;
        });

        Func<Task> action = async () =>
            await client.GetHistoryTotalsAsync("http://octo");

        await action.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*history response exceeded the size limit*");
        requestCount.Should().Be(1);
    }

    [Fact]
    public async Task GetHistoryTotalsAsync_HttpError_PropagatesAfterOneRequest()
    {
        int requestCount = 0;
        (OctoPrintClient client, _, _) = CreateClient(_ =>
        {
            requestCount++;
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        });

        Func<Task> action = async () =>
            await client.GetHistoryTotalsAsync("http://octo");

        (await action.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        requestCount.Should().Be(1);
    }

    [Fact]
    public async Task GetHistoryTotalsAsync_TransportFailure_PropagatesAfterOneRequest()
    {
        int requestCount = 0;
        // IDISP013 false positive: this handler delegate is not invoked here — it runs later
        // when HttpClient dispatches the request, synchronously within this method's scope.
#pragma warning disable IDISP013 // Await in using
        using var handler = new AsyncMessageHandler((_, _) =>
        {
            requestCount++;
            return Task.FromException<HttpResponseMessage>(
                new HttpRequestException("backend offline"));
        });
#pragma warning restore IDISP013
        using var http = new HttpClient(handler);
        var client = new OctoPrintClient(
            http,
            NullLogger<OctoPrintClient>.Instance,
            new Farm.Infrastructure.Settings.BackendTimeoutSettings());

        Func<Task> action = async () =>
            await client.GetHistoryTotalsAsync("http://octo");

        await action.Should().ThrowAsync<HttpRequestException>();
        requestCount.Should().Be(1);
    }

    [Fact]
    public async Task GetHistoryTotalsAsync_InternalTimeout_PropagatesAsTimeout()
    {
        using var handler = new AsyncMessageHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var http = new HttpClient(handler);
        var client = new OctoPrintClient(
            http,
            NullLogger<OctoPrintClient>.Instance,
            new Farm.Infrastructure.Settings.BackendTimeoutSettings
            {
                CommandTimeoutSeconds = 1,
            });

        Func<Task> action = async () =>
            await client.GetHistoryTotalsAsync("http://octo");

        await action.Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task GetHistoryTotalsAsync_CallerCancellation_StaysCancellation()
    {
        using var cts = new CancellationTokenSource();
        // IDISP013 false positive: this handler delegate is not invoked here — it runs later
        // when HttpClient dispatches the request, synchronously within this method's scope.
#pragma warning disable IDISP013 // Await in using
        using var handler = new AsyncMessageHandler((_, _) =>
        {
            cts.Cancel();
            return Task.FromException<HttpResponseMessage>(
                new OperationCanceledException(cts.Token));
        });
#pragma warning restore IDISP013
        using var http = new HttpClient(handler);
        var client = new OctoPrintClient(
            http,
            NullLogger<OctoPrintClient>.Instance,
            new Farm.Infrastructure.Settings.BackendTimeoutSettings());

        Func<Task> action = async () =>
            await client.GetHistoryTotalsAsync(
                "http://octo",
                credential: null,
                cts.Token);

        (await action.Should().ThrowAsync<OperationCanceledException>())
            .Which.Should().NotBeOfType<TimeoutException>();
    }

    [Fact]
    public async Task UploadAndStartPrintAsync_PostSendIOException_SendsOnceAndReturnsUnknown()
    {
        int requestCount = 0;
        using var handler = new AsyncMessageHandler(async (request, ct) =>
        {
            requestCount++;
            _ = await request.Content!.ReadAsByteArrayAsync(ct);
            throw new HttpRequestException(
                "Connection reset after request body was sent.",
                new IOException("response lost"));
        });
        using var http = new HttpClient(handler);
        var client = new OctoPrintClient(
            http,
            NullLogger<OctoPrintClient>.Instance,
            new Farm.Infrastructure.Settings.BackendTimeoutSettings());
        await using var content = new MemoryStream([1, 2, 3, 4]);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(
            "http://octo",
            "one-shot.gcode",
            content,
            new PrinterCredential { ApiKey = "key" });

        result.Outcome.Should().Be(UploadAndPrintOutcome.Unknown);
        requestCount.Should().Be(1);
    }

    [Fact]
    public async Task StartJobAsync_PostSendIOException_SendsExactlyOnce()
    {
        int requestCount = 0;
        using var handler = new AsyncMessageHandler(async (request, ct) =>
        {
            requestCount++;
            _ = await request.Content!.ReadAsByteArrayAsync(ct);
            throw new HttpRequestException(
                "Connection reset after start body was sent.",
                new IOException("response lost"));
        });
        using var http = new HttpClient(handler);
        var client = new OctoPrintClient(
            http,
            NullLogger<OctoPrintClient>.Instance,
            new Farm.Infrastructure.Settings.BackendTimeoutSettings());

        Func<Task> action = async () => await client.StartJobAsync(
            "http://octo",
            new PrinterCredential { ApiKey = "key" },
            "one-shot.gcode");

        await action.Should().ThrowAsync<HttpRequestException>();
        requestCount.Should().Be(1);
    }

    [Fact]
    public async Task UploadFileAsync_TransientRetry_PreservesExactBodyAndContentType()
    {
        var requestBodies = new List<byte[]>();
        var contentTypes = new List<string>();
        using var handler = new AsyncMessageHandler(async (request, ct) =>
        {
            requestBodies.Add(await request.Content!.ReadAsByteArrayAsync(ct));
            contentTypes.Add(request.Content.Headers.ContentType!.ToString());
            if (requestBodies.Count == 1)
            {
                throw new HttpRequestException(
                    "Connection reset.",
                    new IOException("transient transport failure"));
            }

            return new HttpResponseMessage(HttpStatusCode.Created);
        });
        using var http = new HttpClient(handler);
        var client = new OctoPrintClient(
            http,
            NullLogger<OctoPrintClient>.Instance,
            new Farm.Infrastructure.Settings.BackendTimeoutSettings());
        byte[] fileBytes = [0, 1, 2, 127, 128, 254, 255];

        bool uploaded = await client.UploadFileAsync(
            "http://octo",
            new PrinterCredential { ApiKey = "key" },
            fileBytes,
            "retry.gcode",
            startPrint: false);

        uploaded.Should().BeTrue();
        requestBodies.Should().HaveCount(2);
        requestBodies[1].Should().Equal(requestBodies[0]);
        contentTypes.Should().HaveCount(2);
        contentTypes[1].Should().Be(contentTypes[0]);
        contentTypes[0].Should().StartWith("multipart/form-data; boundary=");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task UploadAndStartPrintAsync_Explicit4xx_IsFailedBeforeStart(
        HttpStatusCode statusCode)
    {
        using var handler = new AsyncMessageHandler(
            (_, _) => Task.FromResult(new HttpResponseMessage(statusCode)));
        using var http = new HttpClient(handler);
        var client = new OctoPrintClient(
            http,
            NullLogger<OctoPrintClient>.Instance,
            new Farm.Infrastructure.Settings.BackendTimeoutSettings());
        await using var content = new MemoryStream([1, 2, 3]);

        UploadAndPrintResult result = await client.UploadAndStartPrintAsync(
            "http://octo",
            "rejected.gcode",
            content,
            new PrinterCredential { ApiKey = "key" });

        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
    }

    [Theory]
    [InlineData("home")]
    [InlineData("send-home")]
    [InlineData("home-xy")]
    [InlineData("home-z")]
    [InlineData("move")]
    public async Task ManualMotionAsync_CallerCancelsPendingSend_CancelsHandlerWithoutRetry(string operation)
    {
        int requests = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken handlerToken = default;
        using var handler = new AsyncMessageHandler(async (request, ct) =>
        {
            requests++;
            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri!.AbsolutePath.Should().Be("/api/printer/printhead");
            _ = await request.Content!.ReadAsByteArrayAsync(ct);
            handlerToken = ct;
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var http = new HttpClient(handler);
        var client = new OctoPrintClient(http, NullLogger<OctoPrintClient>.Instance,
            new Farm.Infrastructure.Settings.BackendTimeoutSettings());
        using var cancellation = new CancellationTokenSource();
        Task<bool> sending = InvokeManualMotionAsync(client, operation, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(sending.IsCompleted);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(10)));
        handlerToken.IsCancellationRequested.Should().BeTrue();
        requests.Should().Be(1);
    }

    [Theory]
    [InlineData("home", false)]
    [InlineData("send-home", false)]
    [InlineData("home-xy", false)]
    [InlineData("home-z", false)]
    [InlineData("move", false)]
    [InlineData("jog", false)]
    [InlineData("home", true)]
    [InlineData("send-home", true)]
    [InlineData("home-xy", true)]
    [InlineData("home-z", true)]
    [InlineData("move", true)]
    [InlineData("jog", true)]
    public async Task ManualMotionAsync_TransportFailsAfterBodySent_DoesNotReplay(string operation, bool connectionFailure)
    {
        int requests = 0;
        using var handler = new AsyncMessageHandler(async (request, ct) =>
        {
            requests++;
            _ = await request.Content!.ReadAsByteArrayAsync(ct);
            if (connectionFailure)
            {
                throw new HttpRequestException("Connection reset", new IOException("Response lost"));
            }
            throw new IOException("Response lost");
        });
        using var http = new HttpClient(handler);
        var client = new OctoPrintClient(http, NullLogger<OctoPrintClient>.Instance,
            new Farm.Infrastructure.Settings.BackendTimeoutSettings());
        if (connectionFailure)
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => InvokeManualMotionAsync(client, operation, default));
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => InvokeManualMotionAsync(client, operation, default));
        }
        requests.Should().Be(1);
    }

    private static Task<bool> InvokeManualMotionAsync(OctoPrintClient client, string operation, CancellationToken ct) =>
        operation switch
        {
            "home" => client.HomeAsync("http://octo", ct: ct),
            "send-home" => client.SendHomeAsync("http://octo", ct),
            "home-xy" => client.HomeXYAsync("http://octo", ct: ct),
            "home-z" => client.HomeZAsync("http://octo", ct: ct),
            "move" => client.MoveAsync("http://octo", x: 1, ct: ct),
            "jog" => client.JogAsync("http://octo", null, x: 1),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };

    private static int ReadQueryInt(HttpRequestMessage request, string name)
    {
        string value = request.RequestUri!.Query
            .TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Single(parts => string.Equals(parts[0], name, StringComparison.Ordinal))[1];
        return int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class AsyncMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        private readonly List<HttpResponseMessage> _responses = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            HttpResponseMessage response = await send(request, cancellationToken);
            _responses.Add(response);
            return response;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (HttpResponseMessage response in _responses)
                {
                    response.Dispose();
                }
            }

            base.Dispose(disposing);
        }
    }
}
