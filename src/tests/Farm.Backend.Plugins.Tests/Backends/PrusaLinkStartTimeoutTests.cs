using System.Net;
using Farm.Backend.Plugin.PrusaLink;
using Farm.Infrastructure.Contracts.Printers.PrusaLink;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Settings;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Farm.Backend.Plugins.Tests.Backends;

public sealed class PrusaLinkStartTimeoutTests
{
    private const string BaseUrl = "http://prusalink/";
    private const string FileName = "synthetic.gcode";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UploadAndStartPrintAsync_StorageDeadline_NeverSendsEvenOnLateFallback(bool lateFallback)
    {
        using var handler = new StartHandler(async (_, ct) =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
            catch (OperationCanceledException) when (lateFallback)
            {
                // Simulate a storage response racing the deadline.
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        await using var provider = CreateProvider(handler, command: 1);
        await using var content = new MemoryStream([1]);

        var result = await GetClient(provider).UploadAndStartPrintAsync(BaseUrl, FileName, content);

        handler.Starts.Should().Be(0);
        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        result.ErrorMessage.Should().Contain("timed out");
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.OK)]
    public async Task UploadAndStartPrintAsync_StorageFailedOrNotWritable_DoesNotGuessUsb(HttpStatusCode status)
    {
        using var handler = new StartHandler((_, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent("""{"storage_list":[{"path":"/usb","available":true,"read_only":true}]}"""),
        }));
        await using var provider = CreateProvider(handler);
        await using var content = new MemoryStream([1]);

        var result = await GetClient(provider).UploadAndStartPrintAsync(BaseUrl, FileName, content);

        handler.Starts.Should().Be(0);
        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartPrintAsync_TransferDeadline_CancelsOnceWithoutClaimingSuccess(bool upload)
    {
        CancellationToken observed = default;
        using var handler = new StartHandler(StorageAsync, async (request, ct) =>
        {
            observed = ct;
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            return new HttpResponseMessage(HttpStatusCode.Created);
        });
        await using var provider = CreateProvider(handler, upload: upload ? 1 : 30, control: upload ? 10 : 1);
        await using var content = new MemoryStream([1]);

        if (upload)
        {
            var result = await GetClient(provider).UploadAndStartPrintAsync(BaseUrl, FileName, content);

            // The upload never asks the printer to print, so its deadline is a clean failure.
            result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
            result.Success.Should().BeFalse();
        }
        else
        {
            bool started = await GetClient(provider).StartPrintAsync(BaseUrl, FileName);
            started.Should().BeFalse();
        }

        handler.Starts.Should().Be(1);
        observed.IsCancellationRequested.Should().BeTrue();
        handler.StartPath.Should().Be("/api/v1/files/local/" + FileName);
    }

    [Fact]
    public async Task UploadAndStartPrintAsync_UploadOutlastsShortBudgets_AcceptsOnce()
    {
        using var handler = new StartHandler(StorageAsync, async (request, ct) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(1250), ct);
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        await using var provider = CreateProvider(handler, command: 1, upload: 10, control: 1);
        await using var content = new MemoryStream([1]);

        var result = await GetClient(provider).UploadAndStartPrintAsync(BaseUrl, FileName, content);

        result.Outcome.Should().Be(UploadAndPrintOutcome.Accepted);
        handler.Starts.Should().Be(2);
        handler.StartPath.Should().Be("/api/v1/files/local/" + FileName);
    }

    [Fact]
    public async Task UploadAndStartPrintAsync_StartConfirmedAfterControlDeadline_StaysAccepted()
    {
        var api = new Mock<IPrusaLinkApiClient>();
        api.Setup(client => client.GetStorageAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorageListResponse { StorageList = [new Storage { Path = "/usb", Available = true }] });
        api.Setup(client => client.UploadFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Stream>(),
                It.IsAny<PrinterCredential?>(), false, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        api.Setup(client => client.SendStartPrintAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string _, string _, PrinterCredential? _, CancellationToken ct) =>
            {
                // The printer confirms the start just as the control deadline expires.
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(_ => { }, TaskScheduler.Default);
                return HttpStatusCode.NoContent;
            });
        var client = new PrusaLinkClient(api.Object, timeouts: new BackendTimeoutSettings { PrintControlTimeoutSeconds = 1 });
        await using var content = new MemoryStream([1]);

        var result = await client.UploadAndStartPrintAsync(BaseUrl, FileName, content);

        result.Outcome.Should().Be(UploadAndPrintOutcome.Accepted);
    }

    [Fact]
    public async Task UploadAndStartPrintAsync_StartOutlastsControlBudget_IsUnknown()
    {
        using var handler = new StartHandler(StorageAsync, async (request, ct) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                return new HttpResponseMessage(HttpStatusCode.Created);
            }

            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        await using var provider = CreateProvider(handler, upload: 10, control: 1);
        await using var content = new MemoryStream([1]);

        var result = await GetClient(provider).UploadAndStartPrintAsync(BaseUrl, FileName, content);

        result.Outcome.Should().Be(UploadAndPrintOutcome.Unknown);
        handler.Starts.Should().Be(2);
    }

    [Fact]
    public async Task UploadAndStartPrintAsync_DigestBodyRewindStalls_DeadlinePreventsRetry()
    {
        using var handler = new StartHandler(StorageAsync, (_, _) =>
        {
            var challenge = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            challenge.Headers.WwwAuthenticate.ParseAdd("""Digest realm="printer", nonce="test", qop="auth" """);
            return Task.FromResult(challenge);
        });
        await using var provider = CreateProvider(handler, upload: 1);
        await using var content = new StalledRewindStream();

        var result = await GetClient(provider).UploadAndStartPrintAsync(
            BaseUrl, FileName, content, PrinterCredential.FromApiKey("synthetic"));

        content.RewindToken.IsCancellationRequested.Should().BeTrue();
        handler.Starts.Should().Be(1);
        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UploadAndStartPrintAsync_CallerCancels_PropagatesWithoutFurtherSends(bool duringUpload)
    {
        using var caller = new CancellationTokenSource();
        Task<HttpResponseMessage> CancelAsync(HttpRequestMessage request, CancellationToken ct)
        {
            caller.Cancel();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        using var handler = new StartHandler(duringUpload ? StorageAsync : CancelAsync, CancelAsync);
        await using var provider = CreateProvider(handler);
        await using var content = new MemoryStream([1]);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GetClient(provider).UploadAndStartPrintAsync(BaseUrl, FileName, content, ct: caller.Token));

        cancelled.CancellationToken.Should().Be(caller.Token);
        handler.Starts.Should().Be(duringUpload ? 1 : 0);
    }

    [Fact]
    public async Task UploadAndStartPrintAsync_StoredFileCheckOutlastsCommandBudget_FailsBeforeStart()
    {
        using var handler = new StartHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/api/v1/files/", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }

            return await StorageAsync(request, ct);
        });
        await using var provider = CreateProvider(handler, command: 1, upload: 10, control: 10);
        await using var content = new MemoryStream([1]);

        var result = await GetClient(provider).UploadAndStartPrintAsync(BaseUrl, FileName, content);

        // Only the upload PUT was sent; the stalled check never reached the start POST.
        handler.Starts.Should().Be(1);
        result.Outcome.Should().Be(UploadAndPrintOutcome.FailedBeforeStart);
        result.FailedStage.Should().Be(UploadAndPrintStage.Processing);
        result.ErrorMessage.Should().Contain("timed out");
    }

    [Fact]
    public async Task UploadAndStartPrintAsync_CallerCancelsDuringStoredFileCheck_PropagatesWithoutStarting()
    {
        using var caller = new CancellationTokenSource();
        using var handler = new StartHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/api/v1/files/", StringComparison.Ordinal))
            {
                await caller.CancelAsync();
                throw new OperationCanceledException(caller.Token);
            }

            return await StorageAsync(request, ct);
        });
        await using var provider = CreateProvider(handler);
        await using var content = new MemoryStream([1]);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GetClient(provider).UploadAndStartPrintAsync(BaseUrl, FileName, content, ct: caller.Token));

        cancelled.CancellationToken.Should().Be(caller.Token);
        handler.Starts.Should().Be(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.OK, true)]
    public async Task StartPrintAsync_CallerCancelsDuringStorageFailure_PropagatesWithoutSending(
        HttpStatusCode status, bool upload)
    {
        using var caller = new CancellationTokenSource();
        using var handler = new StartHandler((_, _) =>
        {
            caller.Cancel();
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"storage_list":[]}"""),
            });
        });
        await using var provider = CreateProvider(handler);
        await using var content = new MemoryStream([1]);
        var client = GetClient(provider);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upload
            ? client.UploadAndStartPrintAsync(BaseUrl, FileName, content, ct: caller.Token)
            : client.StartPrintAsync(BaseUrl, FileName, ct: caller.Token));

        cancelled.CancellationToken.Should().Be(caller.Token);
        handler.Starts.Should().Be(0);
    }

    [Fact]
    public async Task StartPrintAsync_StorageTimeout_DoesNotPost()
    {
        using var handler = new StartHandler((_, _) =>
            throw new TaskCanceledException("Transport deadline", new TimeoutException()));
        await using var provider = CreateProvider(handler);

        bool started = await GetClient(provider).StartPrintAsync(BaseUrl, FileName);

        handler.Starts.Should().Be(0);
        started.Should().BeFalse();
    }

    private static Task<HttpResponseMessage> StorageAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"storage_list":[{"path":"/local/","available":true}]}"""),
        });

    private static ServiceProvider CreateProvider(StartHandler handler, int command = 5, int upload = 30, int control = 10)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<BackendTimeoutSettings>(timeouts =>
        {
            timeouts.CommandTimeoutSeconds = command;
            timeouts.FileUploadTimeoutSeconds = upload;
            timeouts.PrintControlTimeoutSeconds = control;
        });
        services.AddHttpClient("VettedEgress").ConfigurePrimaryHttpMessageHandler(() => handler);
        new PrusaLinkBackendPlugin().RegisterAdditionalServices(services);
        return services.BuildServiceProvider();
    }

    private static PrusaLinkClient GetClient(ServiceProvider provider) =>
        Assert.IsType<PrusaLinkClient>(provider.GetRequiredService<IPrusaLinkClient>());

    private sealed class StalledRewindStream() : MemoryStream([1])
    {
        public CancellationToken RewindToken { get; private set; }

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            RewindToken = cancellationToken;
            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            await base.CopyToAsync(destination, bufferSize, cancellationToken);
        }
    }

    private sealed class StartHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> storage,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? start = null) : HttpMessageHandler
    {
        public int Starts { get; private set; }
        public string? StartPath { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                return storage(request, cancellationToken);
            }

            Starts++;
            StartPath = request.RequestUri!.AbsolutePath;
            return start?.Invoke(request, cancellationToken)
                ?? Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        }
    }
}
