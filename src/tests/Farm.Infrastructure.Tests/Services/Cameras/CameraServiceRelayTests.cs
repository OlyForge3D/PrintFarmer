using System.Net;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Cameras;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.StorageManagement;
using Farm.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Cameras;

/// <summary>
/// RTSP streams are only playable through the go2rtc relay, so saving one must register it with the
/// relay (or be rejected) instead of storing a stream the UI can never show.
/// </summary>
public sealed class CameraServiceRelayTests : IAsyncDisposable
{
    private const string RtspUrl = "rtsp://camera.example:554/live";
    private const string RelaySnapshot = "http://go2rtc:1984/api/frame.jpeg?src=relay";

    private readonly DbContextOptions<AppDbContext> _options = new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase($"CameraServiceRelayTests_{Guid.NewGuid():N}")
        .Options;
    private readonly AppDbContext _db;

    private readonly Mock<IGo2RtcService> _relay = new();
    private bool _failSave;

    public CameraServiceRelayTests() => _db = new AppDbContext(_options);

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task CreateAsync_RtspWithRelay_RegistersStreamAndUsesRelaySnapshot()
    {
        EnableRelay();

        CameraDto created = await CreateSut().CreateAsync(new CreateCameraDto { Name = "Bench", StreamUrl = RtspUrl }, CancellationToken.None);

        _relay.Verify(r => r.AddStreamAsync(created.Id, RtspUrl, It.IsAny<CancellationToken>()), Times.Once);
        created.SnapshotUrl.Should().Be(RelaySnapshot);
        (await _db.Cameras.SingleAsync(c => c.Id == created.Id)).SnapshotUrl.Should().Be(RelaySnapshot);
    }

    [Fact]
    public async Task CreateAsync_RtspWithRelay_KeepsSnapshotTheUserProvided()
    {
        EnableRelay();

        CameraDto created = await CreateSut().CreateAsync(
            new CreateCameraDto { Name = "Bench", StreamUrl = RtspUrl, SnapshotUrl = "http://camera.example/snap.jpg" },
            CancellationToken.None);

        created.SnapshotUrl.Should().Be("http://camera.example/snap.jpg");
    }

    [Fact]
    public async Task CreateAsync_RtspWithRelayDisabled_IsRejectedAndNotSaved()
    {
        _relay.Setup(r => r.IsEnabled).Returns(false);

        Func<Task> act = () => CreateSut().CreateAsync(new CreateCameraDto { Name = "Bench", StreamUrl = RtspUrl }, CancellationToken.None);

        await act.Should().ThrowAsync<CameraRelayException>();
        (await _db.Cameras.CountAsync()).Should().Be(0);
        _relay.Verify(r => r.AddStreamAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateAsync_RtspTheRelayCannotRegister_IsRejectedAndOnlyAttemptedSourcesAreRemoved(bool attempted)
    {
        _relay.Setup(r => r.IsEnabled).Returns(true);
        _relay.Setup(r => r.AddStreamAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RelayRegistration(attempted, null));

        Func<Task> act = () => CreateSut().CreateAsync(new CreateCameraDto { Name = "Bench", StreamUrl = RtspUrl }, CancellationToken.None);

        (await act.Should().ThrowAsync<CameraRelayException>()).Which.Message.Should().NotContain("camera.example");
        (await _db.Cameras.CountAsync()).Should().Be(0);
        _relay.Verify(r => r.RemoveStreamAsync(It.IsAny<Guid>(), CancellationToken.None), attempted ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task CreateAsync_RtspWithRelay_FrameIsServedThroughTheSnapshotUrl()
    {
        // Fake relay that follows go2rtc v1.9.8: PATCH /api/streams?name=&src= registers a stream
        // (memory only) and /api/frame.jpeg?src=<name> serves a frame only for a registered name.
        var relay = new FakeGo2RtcHandler();
        var settings = new Mock<ISettingsService>();
        settings.Setup(s => s.Get<Go2RtcSettings>()).Returns(new Go2RtcSettings { Enabled = true, BaseUrl = "http://go2rtc:1984" });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(relay, disposeHandler: false));
        var realRelay = new Go2RtcService(settings.Object, factory.Object, NullLogger<Go2RtcService>.Instance);

        CameraDto created = await CreateSut(realRelay).CreateAsync(
            new CreateCameraDto { Name = "Bench", StreamUrl = "rtsp://viewer:secret@camera.example:554/live" },
            CancellationToken.None);

        relay.Registered.Should().ContainKey(created.Id.ToString()).WhoseValue.Should().Be("rtsp://viewer:secret@camera.example:554/live");
        using var httpClient = new HttpClient(relay, disposeHandler: false);
        using HttpResponseMessage frame = await httpClient.GetAsync(created.SnapshotUrl);
        frame.StatusCode.Should().Be(HttpStatusCode.OK);
        frame.Content.Headers.ContentType!.MediaType.Should().Be("image/jpeg");
        created.SnapshotUrl.Should().NotContain("secret");
    }

    [Fact]
    public async Task CreateAsync_HttpStream_NeverTouchesTheRelay()
    {
        _relay.Setup(r => r.IsEnabled).Returns(false);

        await CreateSut().CreateAsync(new CreateCameraDto { Name = "Bench", StreamUrl = "http://camera.example/stream" }, CancellationToken.None);

        _relay.Verify(r => r.AddStreamAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _relay.Verify(r => r.RemoveStreamAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAsync_UnchangedRtspWithRelayDisabled_StaysEditable()
    {
        Camera camera = await AddCameraAsync(RtspUrl);
        _relay.Setup(r => r.IsEnabled).Returns(false);

        CameraDto? updated = await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { Name = "Renamed", StreamUrl = RtspUrl }, CancellationToken.None);

        updated!.Name.Should().Be("Renamed");
    }

    [Fact]
    public async Task UpdateAsync_ChangedToRtspWithRelayDisabled_IsRejectedAndNotSaved()
    {
        Camera camera = await AddCameraAsync("http://camera.example/stream");
        _relay.Setup(r => r.IsEnabled).Returns(false);

        Func<Task> act = () => CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { StreamUrl = RtspUrl }, CancellationToken.None);

        await act.Should().ThrowAsync<CameraRelayException>();
        _db.ChangeTracker.Clear();
        (await _db.Cameras.SingleAsync(c => c.Id == camera.Id)).StreamUrl.Should().Be("http://camera.example/stream");
    }

    [Fact]
    public async Task UpdateAsync_UnchangedRtspWhenRelayIsDown_StaysEditable()
    {
        Camera camera = await AddCameraAsync(RtspUrl);
        _relay.Setup(r => r.IsEnabled).Returns(true);
        _relay.Setup(r => r.AddStreamAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RelayRegistration(true, null));

        CameraDto? updated = await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { Name = "Renamed" }, CancellationToken.None);

        updated!.Name.Should().Be("Renamed");
    }

    [Fact]
    public async Task UpdateAsync_RtspClearedWithIndependentSnapshot_KeepsTheSnapshot()
    {
        Camera camera = await AddCameraAsync(RtspUrl);
        camera.SnapshotUrl = "http://camera.example/snap.jpg";
        await _db.SaveChangesAsync();
        EnableRelay();

        CameraDto? updated = await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { StreamUrl = "" }, CancellationToken.None);

        updated!.StreamUrl.Should().BeNull();
        updated.SnapshotUrl.Should().Be("http://camera.example/snap.jpg");
        _relay.Verify(r => r.RemoveStreamAsync(camera.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateAsync_RemovingOnlyRtspSource_RejectsBeforeChangingRelay(bool roundTrip)
    {
        Camera camera = await AddCameraAsync(RtspUrl);
        string snapshot = $"http://go2rtc:1984/api/frame.jpeg?src={camera.Id}";
        camera.SnapshotUrl = snapshot;
        await _db.SaveChangesAsync();
        EnableRelay();
        var update = new UpdateCameraDto { StreamUrl = " ", SnapshotUrl = roundTrip ? snapshot : null };

        Func<Task> edit = () => CreateSut().UpdateAsync(camera.Id, update, CancellationToken.None);

        await edit.Should().ThrowAsync<CameraRelayException>().WithMessage("*snapshot*");
        _relay.Verify(r => r.RemoveStreamAsync(camera.Id, It.IsAny<CancellationToken>()), Times.Never);
        _relay.Verify(r => r.AddStreamAsync(camera.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Camera persisted = await _db.Cameras.AsNoTracking().SingleAsync();
        persisted.StreamUrl.Should().Be(RtspUrl);
        persisted.SnapshotUrl.Should().Be(snapshot);
    }

    [Fact]
    public async Task UpdateAsync_StaleRelaySnapshotAfterHttpReplacement_RejectsClear()
    {
        const string replacement = "http://camera.example/stream";
        Camera camera = await AddCameraAsync(RtspUrl);
        string snapshot = $"http://go2rtc:1984/api/frame.jpeg?src={camera.Id}";
        camera.SnapshotUrl = snapshot;
        await _db.SaveChangesAsync();
        EnableRelay();
        await using var other = new AppDbContext(_options);
        CameraService pending = CreateSut(context: other);
        await pending.FindByIdAsync(camera.Id, CancellationToken.None);
        await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { StreamUrl = replacement }, CancellationToken.None);

        await Assert.ThrowsAsync<CameraRelayException>(() => pending.UpdateAsync(
            camera.Id, new UpdateCameraDto { StreamUrl = "", SnapshotUrl = snapshot }, CancellationToken.None));

        Camera saved = await _db.Cameras.AsNoTracking().SingleAsync();
        saved.StreamUrl.Should().Be(replacement);
        saved.SnapshotUrl.Should().BeNull();
        _relay.Verify(r => r.RemoveStreamAsync(camera.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpdateAsync_RenameOverlappingDisable_DoesNotReenableCamera()
    {
        Camera camera = await AddCameraAsync(RtspUrl);
        await using var other = new AppDbContext(_options);
        CameraService pending = CreateSut(context: other);
        await pending.FindByIdAsync(camera.Id, CancellationToken.None);
        await CreateSut().ToggleEnabledAsync(camera.Id, false, CancellationToken.None);

        CameraDto? renamed = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { Name = "Renamed", IsEnabled = true }, CancellationToken.None);

        renamed!.IsEnabled.Should().BeFalse();
        Camera saved = await _db.Cameras.AsNoTracking().SingleAsync();
        saved.IsEnabled.Should().BeFalse();
        saved.Name.Should().Be("Renamed");
    }

    [Fact]
    public async Task UpdateAsync_RegistrationResponseLost_RestoresPreviousSourceBeforeRejecting()
    {
        Camera camera = await AddCameraAsync(RtspUrl);
        const string attempted = "rtsp://attempt.example:554/live";
        _relay.Setup(r => r.IsEnabled).Returns(true);
        _relay.Setup(r => r.AddStreamAsync(camera.Id, attempted, It.IsAny<CancellationToken>())).ReturnsAsync(new RelayRegistration(true, null));
        _relay.Setup(r => r.AddStreamAsync(camera.Id, RtspUrl, CancellationToken.None)).ReturnsAsync(new RelayRegistration(true, RelaySnapshot));

        await Assert.ThrowsAsync<CameraRelayException>(() =>
            CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { StreamUrl = attempted }, CancellationToken.None));

        _relay.Verify(r => r.AddStreamAsync(camera.Id, RtspUrl, CancellationToken.None), Times.Once);
        (await _db.Cameras.AsNoTracking().SingleAsync()).StreamUrl.Should().Be(RtspUrl);
    }

    [Fact]
    public async Task UpdateAsync_CompetingEditDuringFailedSave_KeepsCommittedRegistration()
    {
        const string attempted = "rtsp://attempt.example:554/live";
        const string committed = "rtsp://committed.example:554/live";
        Camera camera = await AddCameraAsync(RtspUrl);
        var registrations = new List<string>();
        _relay.Setup(r => r.IsEnabled).Returns(true);
        _relay.Setup(r => r.AddStreamAsync(camera.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, CancellationToken>((_, url, _) => registrations.Add(url))
            .ReturnsAsync(new RelayRegistration(true, $"http://go2rtc:1984/api/frame.jpeg?src={camera.Id}"));
        var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var save = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        CameraService first = CreateSut(saveChanges: ct =>
        {
            saving.SetResult();
            return save.Task.WaitAsync(ct);
        });
        await using var other = new AppDbContext(_options);
        CameraService second = CreateSut(context: other);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        Task<DbUpdateException> failed = Assert.ThrowsAsync<DbUpdateException>(() =>
            first.UpdateAsync(camera.Id, new UpdateCameraDto { StreamUrl = attempted }, timeout.Token));
        await saving.Task.WaitAsync(timeout.Token);
        registrations.Should().Equal(attempted);
        Task<CameraDto?> competing = second.UpdateAsync(camera.Id, new UpdateCameraDto { StreamUrl = committed }, timeout.Token);
        save.SetException(new DbUpdateException("simulated save failure"));

        await failed;
        await competing;
        (await other.Cameras.AsNoTracking().SingleAsync()).StreamUrl.Should().Be(committed);
        registrations.Should().Equal(attempted, RtspUrl, committed);
    }

    [Fact]
    public async Task UpdateAsync_AlreadyTrackedBeforeAnotherEdit_RollsBackToLatestCommit()
    {
        const string committed = "rtsp://committed.example:554/live";
        Camera camera = await AddCameraAsync(RtspUrl);
        EnableRelay();
        await using var other = new AppDbContext(_options);
        CameraService pending = CreateSut(context: other);
        await pending.FindByIdAsync(camera.Id, CancellationToken.None);
        await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { StreamUrl = committed }, CancellationToken.None);
        _failSave = true;

        await Assert.ThrowsAsync<DbUpdateException>(() => pending.UpdateAsync(
            camera.Id, new UpdateCameraDto { StreamUrl = "rtsp://attempt.example:554/live" }, CancellationToken.None));

        _relay.Verify(r => r.AddStreamAsync(camera.Id, committed, It.IsAny<CancellationToken>()), Times.Exactly(2));
        _relay.Verify(r => r.AddStreamAsync(camera.Id, RtspUrl, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAsync_RtspReplacedByHttp_RemovesTheRelayStream()
    {
        Camera camera = await AddCameraAsync(RtspUrl);
        _relay.Setup(r => r.IsEnabled).Returns(true);
        _relay.Setup(r => r.RemoveStreamAsync(camera.Id, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var logger = new Mock<ILogger<CameraService>>();

        CameraDto? updated = await CreateSut(logger: logger.Object).UpdateAsync(camera.Id, new UpdateCameraDto { StreamUrl = "http://camera.example/stream" }, CancellationToken.None);

        updated!.StreamUrl.Should().Be("http://camera.example/stream");
        _relay.Verify(r => r.RemoveStreamAsync(camera.Id, It.IsAny<CancellationToken>()), Times.Once);
        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((value, _) => value.ToString()!.Contains("did not confirm removal")),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task UpdateAsync_RtspReplacedByHttp_DropsTheRelaySnapshotItSupplied()
    {
        Camera camera = await AddCameraAsync(RtspUrl);
        string relaySnapshot = $"http://go2rtc:1984/api/frame.jpeg?src={camera.Id}";
        camera.SnapshotUrl = relaySnapshot;
        await _db.SaveChangesAsync();
        _relay.Setup(r => r.IsEnabled).Returns(true);

        // The editor round-trips the snapshot URL it was given, so the request still carries it.
        CameraDto? updated = await CreateSut().UpdateAsync(
            camera.Id,
            new UpdateCameraDto { StreamUrl = "http://camera.example/stream", SnapshotUrl = relaySnapshot },
            CancellationToken.None);

        updated!.SnapshotUrl.Should().BeNull();
        _db.ChangeTracker.Clear();
        (await _db.Cameras.SingleAsync(c => c.Id == camera.Id)).SnapshotUrl.Should().BeNull();
    }

    [Fact]
    public async Task UpdateAsync_RtspReplacedByHttp_KeepsASnapshotTheUserChose()
    {
        Camera camera = await AddCameraAsync(RtspUrl);
        camera.SnapshotUrl = "http://camera.example/snap.jpg";
        await _db.SaveChangesAsync();
        _relay.Setup(r => r.IsEnabled).Returns(true);

        CameraDto? updated = await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { StreamUrl = "http://camera.example/stream" }, CancellationToken.None);

        updated!.SnapshotUrl.Should().Be("http://camera.example/snap.jpg");
    }

    [Fact]
    public async Task UpdateAsync_RejectedAfterTheStreamChanged_NeverTouchesTheRelay()
    {
        Camera camera = await AddCameraAsync("http://camera.example/stream");
        EnableRelay();

        // The printer does not exist (the mocked printers service returns null), which rejects the save.
        Func<Task> act = () => CreateSut().UpdateAsync(
            camera.Id,
            new UpdateCameraDto { StreamUrl = RtspUrl, PrinterId = Guid.NewGuid() },
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _relay.Verify(r => r.AddStreamAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _relay.Verify(r => r.RemoveStreamAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAsync_SaveFailsAfterRegisteringANewSource_RestoresThePreviousSource()
    {
        const string newUrl = "rtsp://other.example:554/live";
        Camera camera = await AddCameraAsync(RtspUrl);
        EnableRelay();
        _failSave = true;

        Func<Task> act = () => CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { StreamUrl = newUrl }, CancellationToken.None);

        await act.Should().ThrowAsync<DbUpdateException>();
        _relay.Verify(r => r.AddStreamAsync(camera.Id, newUrl, It.IsAny<CancellationToken>()), Times.Once);
        _relay.Verify(r => r.AddStreamAsync(camera.Id, RtspUrl, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpdateAsync_SaveFailsAfterTheRelayStreamWasRemoved_RegistersThePreviousSourceAgain()
    {
        Camera camera = await AddCameraAsync(RtspUrl);
        EnableRelay();
        _failSave = true;

        Func<Task> act = () => CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { StreamUrl = "http://camera.example/stream" }, CancellationToken.None);

        await act.Should().ThrowAsync<DbUpdateException>();
        _relay.Verify(r => r.RemoveStreamAsync(camera.Id, It.IsAny<CancellationToken>()), Times.Once);
        _relay.Verify(r => r.AddStreamAsync(camera.Id, RtspUrl, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateAsync_SaveFails_RemovesTheStreamItRegistered()
    {
        Guid? registered = null;
        _relay.Setup(r => r.IsEnabled).Returns(true);
        _relay.Setup(r => r.AddStreamAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, CancellationToken>((id, _, _) => registered = id)
            .ReturnsAsync(new RelayRegistration(true, RelaySnapshot));
        _failSave = true;

        Func<Task> act = () => CreateSut().CreateAsync(new CreateCameraDto { Name = "Bench", StreamUrl = RtspUrl }, CancellationToken.None);

        await act.Should().ThrowAsync<DbUpdateException>();
        registered.Should().NotBeNull();
        _relay.Verify(r => r.RemoveStreamAsync(registered!.Value, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeleteAsync_WhenTheRelayCannotConfirmRemoval_StillDeletesTheCamera()
    {
        Camera camera = await AddCameraAsync(RtspUrl);
        _relay.Setup(r => r.RemoveStreamAsync(camera.Id, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var logger = new Mock<ILogger<CameraService>>();

        bool deleted = await CreateSut(logger: logger.Object).DeleteAsync(camera.Id, CancellationToken.None);

        deleted.Should().BeTrue();
        (await _db.Cameras.CountAsync()).Should().Be(0);
        _relay.Verify(r => r.RemoveStreamAsync(camera.Id, It.IsAny<CancellationToken>()), Times.Once);
        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((value, _) => value.ToString()!.Contains("did not confirm removal")),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    private void EnableRelay()
    {
        _relay.Setup(r => r.IsEnabled).Returns(true);
        _relay.Setup(r => r.AddStreamAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RelayRegistration(true, RelaySnapshot));
    }

    private CameraService CreateSut(IGo2RtcService? relay = null, ILogger<CameraService>? logger = null,
        AppDbContext? context = null, Func<CancellationToken, Task<int>>? saveChanges = null)
    {
        AppDbContext db = context ?? _db;
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.Cameras).Returns(new EfCameraRepository(db));
        unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(saveChanges ?? (ct => _failSave
                ? Task.FromException<int>(new DbUpdateException("simulated save failure"))
                : db.SaveChangesAsync(ct)));
        return new CameraService(
            unitOfWork.Object,
            db,
            logger ?? NullLogger<CameraService>.Instance,
            Mock.Of<IPrintersService>(),
            Mock.Of<IStoragePathService>(),
            go2RtcService: relay ?? _relay.Object);
    }

    private sealed class FakeGo2RtcHandler : HttpMessageHandler
    {
        public Dictionary<string, string> Registered { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            System.Collections.Specialized.NameValueCollection query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            HttpResponseMessage response;
            if (request.Method == HttpMethod.Patch && uri.AbsolutePath == "/api/streams"
                && query["name"] is { Length: > 0 } name && query["src"] is { Length: > 0 } src)
            {
                Registered[name] = src;
                response = new HttpResponseMessage(HttpStatusCode.OK);
            }
            else if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/api/frame.jpeg"
                && query["src"] is { } stream && Registered.ContainsKey(stream))
            {
                response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xD9]) };
                response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            }
            else
            {
                response = new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return Task.FromResult(response);
        }
    }

    private async Task<Camera> AddCameraAsync(string streamUrl)
    {
        var camera = new Camera
        {
            Id = Guid.NewGuid(),
            Name = "Existing camera",
            StreamUrl = streamUrl,
            Source = CameraSource.Standalone,
            IsEnabled = true,
        };
        _db.Cameras.Add(camera);
        await _db.SaveChangesAsync();
        return camera;
    }
}
