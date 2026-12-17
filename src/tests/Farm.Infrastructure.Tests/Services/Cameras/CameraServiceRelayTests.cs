using System.Globalization;
using System.Net;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Cameras;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.FailureDetection;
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
    private readonly List<AppDbContext> _otherContexts = [];
    private bool _failSave;

    public CameraServiceRelayTests() => _db = new AppDbContext(_options);

    public async ValueTask DisposeAsync()
    {
        foreach (AppDbContext other in _otherContexts)
        {
            await other.DisposeAsync();
        }

        await _db.DisposeAsync();
    }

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

        await edit.Should().ThrowAsync<CameraSourceRequiredException>();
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

        await Assert.ThrowsAsync<CameraSourceRequiredException>(() => pending.UpdateAsync(
            camera.Id, new UpdateCameraDto { StreamUrl = "", SnapshotUrl = snapshot }, CancellationToken.None));

        Camera saved = await _db.Cameras.AsNoTracking().SingleAsync();
        saved.StreamUrl.Should().Be(replacement);
        saved.SnapshotUrl.Should().BeNull();
        _relay.Verify(r => r.RemoveStreamAsync(camera.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public async Task UpdateAsync_OverlappingScalarEdits_OnlyAppliesSuppliedValues(bool? enabled)
    {
        Camera camera = await AddCameraAsync(RtspUrl);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UpdateAsync(camera.Id,
            new UpdateCameraDto { Description = "Concurrent", SortOrder = 12, IsEnabled = false }, CancellationToken.None);

        CameraDto? renamed = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto
            {
                Name = "Renamed",
                IsEnabled = enabled,
                Description = enabled.HasValue ? "" : null,
                SortOrder = enabled.HasValue ? 0 : null
            }, CancellationToken.None);

        renamed!.IsEnabled.Should().Be(enabled ?? false);
        Camera saved = await _db.Cameras.AsNoTracking().SingleAsync();
        saved.IsEnabled.Should().Be(enabled ?? false);
        saved.Description.Should().Be(enabled.HasValue ? null : "Concurrent");
        saved.SortOrder.Should().Be(enabled.HasValue ? 0 : 12);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteAsync_DisconnectAfterCommit_StillAttemptsCleanupAndLogsRelayTimeout(bool removeLastLink)
    {
        Printer printer = await AddPrinterAsync("prusa");
        Camera camera = await AddCameraAsync(RtspUrl, printer);
        camera.Source = CameraSource.Moonraker;
        await _db.SaveChangesAsync();
        using var request = new CancellationTokenSource();
        _db.SavedChanges += (_, _) => request.Cancel();
        _relay.Setup(r => r.RemoveStreamAsync(camera.Id, It.IsAny<CancellationToken>()))
            .Callback<Guid, CancellationToken>((_, ct) =>
            {
                request.IsCancellationRequested.Should().BeTrue();
                ct.IsCancellationRequested.Should().BeFalse();
                ct.CanBeCanceled.Should().BeTrue();
            })
            .ThrowsAsync(new OperationCanceledException());
        var logger = new Mock<ILogger<CameraService>>();

        CameraService sut = CreateSut(logger: logger.Object);
        if (removeLastLink)
        {
            (await sut.RemoveFromPrinterAsync(printer.Id, camera.Id, request.Token)).Should().Be(CameraPrinterRemovalResult.Deleted);
        }
        else
        {
            (await sut.DeleteAsync(camera.Id, request.Token)).Should().BeTrue();
        }

        (await _db.Cameras.AnyAsync()).Should().BeFalse();
        _relay.Verify(r => r.RemoveStreamAsync(camera.Id, It.IsAny<CancellationToken>()), Times.Once);
        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
            It.IsAny<OperationCanceledException>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task RemoveFromPrinterAsync_UnknownCameras_LeaveNoWriteGateEntries()
    {
        List<Guid> unknown = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToList();

        foreach (Guid id in unknown)
        {
            (await CreateSut().RemoveFromPrinterAsync(Guid.NewGuid(), id, CancellationToken.None))
                .Should().Be(CameraPrinterRemovalResult.CameraNotFound);
        }

        unknown.Should().OnlyContain(id => CameraRelayWrites.Gate.ReferenceCount(id) == 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingALinkAnotherEditAlreadyRemoved_ReportsNotLinked(bool fromPrinter)
    {
        Printer printer = await AddPrinterAsync("voron");
        Camera camera = await AddCameraAsync(RtspUrl, printer);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UnlinkFromPrinterAsync(camera.Id, printer.Id, CancellationToken.None);

        CameraPrinterRemovalResult result = fromPrinter
            ? await pending.RemoveFromPrinterAsync(printer.Id, camera.Id, CancellationToken.None)
            : await pending.UnlinkFromPrinterAsync(camera.Id, printer.Id, CancellationToken.None);

        result.Should().Be(CameraPrinterRemovalResult.NotLinked);
        (await _db.Cameras.AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task DeleteAsync_AfterAnotherEditRemovedALink_DeletesTheCamera()
    {
        Printer printer = await AddPrinterAsync("voron");
        Camera camera = await AddCameraAsync(RtspUrl, printer);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UnlinkFromPrinterAsync(camera.Id, printer.Id, CancellationToken.None);

        (await pending.DeleteAsync(camera.Id, CancellationToken.None)).Should().BeTrue();

        (await _db.Cameras.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task LinkToPrinterAsync_AfterAnotherEditRemovedTheLink_LinksItAgain()
    {
        Printer printer = await AddPrinterAsync("voron");
        Camera camera = await AddCameraAsync(RtspUrl, printer);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UnlinkFromPrinterAsync(camera.Id, printer.Id, CancellationToken.None);

        CameraDto? linked = await pending.LinkToPrinterAsync(camera.Id, printer.Id, isPrimary: null, CancellationToken.None);

        linked!.PrinterIds.Should().Equal(printer.Id);
        (await PersistedPrinterIdsAsync(camera.Id)).Should().Equal(printer.Id);
    }

    [Fact]
    public async Task UpdateAsync_LocationAfterAnotherEditLeftOnePrinter_FollowsThatPrinter()
    {
        Printer kept = await AddPrinterAsync("voron");
        Printer unlinked = await AddPrinterAsync("prusa");
        var bench = new Location { Id = Guid.NewGuid(), Name = "Bench" };
        _db.Locations.Add(bench);
        Camera camera = await AddCameraAsync(RtspUrl, kept, unlinked);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UnlinkFromPrinterAsync(camera.Id, unlinked.Id, CancellationToken.None);

        await pending.UpdateAsync(camera.Id, new UpdateCameraDto { LocationId = bench.Id }, CancellationToken.None);

        (await PersistedPrinterIdsAsync(camera.Id)).Should().Equal(kept.Id);
        (await _db.Cameras.AsNoTracking().SingleAsync()).LocationId.Should().BeNull(
            because: "a camera linked to exactly one printer follows that printer's location");
    }

    [Fact]
    public async Task UpdateAsync_AccessLostWhileQueued_LeavesRelayAndCameraUntouched()
    {
        EnableRelay();
        Printer visible = await AddPrinterAsync("prusa");
        Printer hidden = await AddPrinterAsync("voron");
        Camera camera = await AddCameraAsync(RtspUrl, visible, hidden);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        Task<CameraDto?> update;
        using (await CameraRelayWrites.Gate.AcquireAsync(camera.Id, CancellationToken.None))
        {
            update = pending.UpdateAsync(camera.Id, new UpdateCameraDto { StreamUrl = "rtsp://other.example/live" },
                [hidden.Id], CancellationToken.None, (current, _) =>
                    Task.FromResult<IReadOnlyCollection<Guid>?>(current.IsLinkedTo(visible.Id) ? [hidden.Id] : null));
            CameraRelayWrites.Gate.ReferenceCount(camera.Id).Should().Be(2);
            _db.Remove(camera.PrinterLinks.Single(l => l.PrinterId == visible.Id));
            await _db.SaveChangesAsync();
        }

        (await update.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeNull();
        (await _db.Cameras.AsNoTracking().SingleAsync()).StreamUrl.Should().Be(RtspUrl);
        _relay.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UpdateAsync_PrinterListFromBeforeOtherLinkEdits_KeepsThoseEdits()
    {
        Printer kept = await AddPrinterAsync("voron");
        Printer unlinked = await AddPrinterAsync("prusa");
        Printer linked = await AddPrinterAsync("bambu");
        Printer added = await AddPrinterAsync("snapmaker");
        Camera camera = await AddCameraAsync(RtspUrl, kept, unlinked);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UnlinkFromPrinterAsync(camera.Id, unlinked.Id, CancellationToken.None);
        await CreateSut().LinkToPrinterAsync(camera.Id, linked.Id, isPrimary: null, CancellationToken.None);

        // The form round-trips every printer it showed, plus the one the user added.
        await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [kept.Id, unlinked.Id, added.Id] }, CancellationToken.None);

        (await PersistedPrinterIdsAsync(camera.Id)).Should().BeEquivalentTo([kept.Id, added.Id, linked.Id]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_LegacyPrinterIdAfterConcurrentUnlink_KeepsRemovalAndAllowsReassignment(bool roundTrip)
    {
        Printer unlinked = await AddPrinterAsync("prusa");
        Printer kept = await AddPrinterAsync("voron");
        Printer linked = await AddPrinterAsync("bambu");
        Printer replacement = await AddPrinterAsync("snapmaker");
        Camera camera = await AddCameraAsync(RtspUrl, unlinked, kept);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UnlinkFromPrinterAsync(camera.Id, unlinked.Id, CancellationToken.None);
        await CreateSut().LinkToPrinterAsync(camera.Id, linked.Id, isPrimary: null, CancellationToken.None);

        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            Name = "Renamed",
            PrinterId = roundTrip ? unlinked.Id : replacement.Id
        }, CancellationToken.None);

        saved!.Name.Should().Be("Renamed");
        (await PersistedPrinterIdsAsync(camera.Id)).Should().BeEquivalentTo([roundTrip ? kept.Id : replacement.Id, linked.Id]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_UnchangedPrintersAfterConcurrentReorder_KeepsNewRepresentative(bool legacy)
    {
        Printer first = await AddPrinterAsync("prusa");
        Printer second = await AddPrinterAsync("voron");
        Camera camera = await AddCameraAsync(RtspUrl, first, second);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [second.Id, first.Id] }, CancellationToken.None);

        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            legacy ? new UpdateCameraDto { PrinterId = first.Id } : new UpdateCameraDto { PrinterIds = [first.Id, second.Id] },
            CancellationToken.None);

        saved!.PrinterIds.Should().Equal(second.Id, first.Id);
        (await _db.Set<CameraPrinter>().AsNoTracking().OrderBy(l => l.SortOrder).Select(l => l.PrinterId).ToListAsync())
            .Should().Equal(second.Id, first.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_AppendingOrPromotingAfterReorder_PreservesCurrentOrder(bool append)
    {
        Printer first = await AddPrinterAsync("prusa");
        Printer second = await AddPrinterAsync("voron");
        Printer third = await AddPrinterAsync("bambu");
        Camera camera = await AddCameraAsync(RtspUrl, first, second);
        if (!append)
        {
            camera.PrinterLinks.First().IsPrimary = false;
            await _db.SaveChangesAsync();
        }

        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [second.Id, first.Id] }, CancellationToken.None);

        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            PrinterIds = append ? [first.Id, second.Id, third.Id] : [first.Id, second.Id],
            IsPrimary = !append
        }, CancellationToken.None);

        saved!.PrinterId.Should().Be(second.Id);
        Guid[] expected = append ? [second.Id, first.Id, third.Id] : [second.Id, first.Id];
        List<CameraPrinter> persisted = await _db.Set<CameraPrinter>().AsNoTracking().OrderBy(l => l.SortOrder).ToListAsync();
        persisted.Select(l => l.PrinterId).Should().Equal(expected);
        persisted.Should().OnlyContain(l => l.IsPrimary);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task UpdateAsync_AppendAfterConcurrentInsertion_KeepsPositionAndRepresentative(int position)
    {
        Printer first = await AddPrinterAsync("prusa");
        Printer second = await AddPrinterAsync("voron");
        Printer concurrent = await AddPrinterAsync("bambu");
        Printer added = await AddPrinterAsync("snapmaker");
        Camera camera = await AddCameraAsync(RtspUrl, first, second);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        List<Guid> current = [first.Id, second.Id];
        current.Insert(position, concurrent.Id);
        await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { PrinterIds = current }, CancellationToken.None);

        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [first.Id, second.Id, added.Id] }, CancellationToken.None);

        saved!.PrinterId.Should().Be(current[0]);
        current.Add(added.Id);
        saved.PrinterIds.Should().Equal(current);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(current);
    }

    [Fact]
    public async Task UpdateAsync_PrependAfterConcurrentInsertion_KeepsInsertionAfterItsSurvivingPredecessor()
    {
        Printer first = await AddPrinterAsync("prusa");
        Printer second = await AddPrinterAsync("voron");
        Printer concurrent = await AddPrinterAsync("bambu");
        Printer prepended = await AddPrinterAsync("snapmaker");
        Camera camera = await AddCameraAsync(RtspUrl, first, second);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [first.Id, concurrent.Id, second.Id] }, CancellationToken.None);

        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [prepended.Id, first.Id, second.Id] }, CancellationToken.None);

        saved!.PrinterIds.Should().Equal(prepended.Id, first.Id, concurrent.Id, second.Id);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(prepended.Id, first.Id, concurrent.Id, second.Id);
    }

    [Fact]
    public async Task UpdateAsync_PreservesRestrictedSortOrderAndRepresentative()
    {
        Printer first = await AddPrinterAsync("prusa");
        Printer second = await AddPrinterAsync("voron");
        Printer restricted = await AddPrinterAsync("bambu");
        Camera camera = await AddCameraAsync(RtspUrl, first, second);
        camera.LinkToPrinter(restricted.Id, isPrimary: true, sortOrder: 0);
        camera.PrinterLinks.Single(link => link.PrinterId == first.Id).SortOrder = 1;
        camera.PrinterLinks.Single(link => link.PrinterId == second.Id).SortOrder = 2;
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);

        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto
            {
                PrinterIds = [second.Id, first.Id],
                RepresentativePrinterId = second.Id
            },
            [],
            CancellationToken.None,
            (_, _) => Task.FromResult<IReadOnlyCollection<Guid>?>([restricted.Id]));

        saved!.PrinterId.Should().Be(restricted.Id);
        (await _db.Set<CameraPrinter>().AsNoTracking().SingleAsync(link => link.PrinterId == restricted.Id))
            .SortOrder.Should().Be(0);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(restricted.Id, second.Id, first.Id);
    }

    [Fact]
    public async Task UpdateAsync_RejectsRepresentativeOutsideSubmittedPrinterSet()
    {
        Printer printer = await AddPrinterAsync("prusa");
        Camera camera = await AddCameraAsync(RtspUrl, printer);

        Func<Task> act = () => CreateSut().UpdateAsync(camera.Id,
            new UpdateCameraDto { RepresentativePrinterId = printer.Id }, [], CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*Representative printer must be included in PrinterIds*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_LegacyPrinterMovePreservesRestrictedSortOrderAndRepresentative(bool restrictedWasPreHidden)
    {
        Printer visibleFirst = await AddPrinterAsync("prusa");
        Printer visibleSecond = await AddPrinterAsync("voron");
        Printer restricted = await AddPrinterAsync("bambu");
        Printer replacement = await AddPrinterAsync("snapmaker");
        Camera camera = await AddCameraAsync(RtspUrl, visibleFirst, visibleSecond);
        camera.LinkToPrinter(restricted.Id, isPrimary: true, sortOrder: 0);
        camera.PrinterLinks.Single(link => link.PrinterId == visibleFirst.Id).SortOrder = 1;
        camera.PrinterLinks.Single(link => link.PrinterId == visibleSecond.Id).SortOrder = 2;
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        IReadOnlyCollection<Guid> preHidden = restrictedWasPreHidden ? [restricted.Id] : [];
        CameraUpdateAccessCheck? checkAccess = restrictedWasPreHidden
            ? null
            : (_, _) => Task.FromResult<IReadOnlyCollection<Guid>?>([restricted.Id]);

        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterId = replacement.Id },
            preHidden,
            CancellationToken.None,
            checkAccess);

        saved!.PrinterId.Should().Be(restricted.Id);
        saved.PrinterIds.Should().Equal(restricted.Id, replacement.Id);
        CameraPrinter restrictedLink = await _db.Set<CameraPrinter>().AsNoTracking()
            .SingleAsync(link => link.CameraId == camera.Id && link.PrinterId == restricted.Id);
        restrictedLink.SortOrder.Should().Be(0);
        restrictedLink.IsPrimary.Should().BeTrue();
        (await _db.Set<CameraPrinter>().AsNoTracking().Where(link => link.CameraId == camera.Id)
            .OrderBy(link => link.SortOrder).Select(link => link.PrinterId).ToListAsync())
            .Should().Equal(restricted.Id, replacement.Id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task UpdateAsync_ExplicitRepresentative_DoesNotPromoteConcurrentLinks(int position)
    {
        Printer first = await AddPrinterAsync("prusa");
        Printer second = await AddPrinterAsync("voron");
        Printer concurrent = await AddPrinterAsync("bambu");
        Camera original = await AddCameraAsync(RtspUrl, concurrent);
        Camera camera = await AddCameraAsync(RtspUrl, first, second);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        List<Guid> current = [first.Id, second.Id];
        current.Insert(position, concurrent.Id);
        await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { PrinterIds = current }, CancellationToken.None);

        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [second.Id, first.Id], IsPrimary = true }, CancellationToken.None);

        // Only the moved printer changes position; the concurrent link keeps its place among the others.
        saved!.PrinterIds.Should().Equal([second.Id, .. current.Where(id => id != second.Id)]);
        (await _db.Set<CameraPrinter>().AsNoTracking().SingleAsync(l => l.PrinterId == concurrent.Id && l.IsPrimary))
            .CameraId.Should().Be(original.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateAsync_RepresentativeIntentAfterConcurrentReorder_KeepsCorrectOrder(bool explicitRepresentative)
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer b = await AddPrinterAsync("voron");
        Printer d = await AddPrinterAsync("snapmaker");
        Printer untouchedPrinter = await AddPrinterAsync("bambu");
        Camera untouched = await AddCameraAsync(RtspUrl, untouchedPrinter);
        Camera camera = await AddCameraAsync(RtspUrl, a, b, d);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { PrinterIds = [d.Id, a.Id, b.Id] }, CancellationToken.None);

        var untouchedLinksBefore = await _db.Set<CameraPrinter>().AsNoTracking()
            .Where(link => link.CameraId == untouched.Id)
            .OrderBy(link => link.SortOrder)
            .Select(link => new { link.PrinterId, link.SortOrder, link.IsPrimary })
            .ToListAsync();
        Guid[] expected = explicitRepresentative ? [b.Id, d.Id] : [d.Id, b.Id];

        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            PrinterIds = [b.Id, d.Id],
            RepresentativePrinterId = explicitRepresentative ? b.Id : null
        }, CancellationToken.None);

        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterId.Should().Be(expected[0]);
        saved.PrinterIds.Should().Equal(expected);
        (await _db.Set<CameraPrinter>().AsNoTracking().Where(link => link.CameraId == camera.Id)
            .OrderBy(link => link.SortOrder).Select(link => link.PrinterId).ToListAsync()).Should().Equal(expected);
        (await _db.Set<CameraPrinter>().AsNoTracking().Where(link => link.CameraId == untouched.Id)
            .OrderBy(link => link.SortOrder)
            .Select(link => new { link.PrinterId, link.SortOrder, link.IsPrimary })
            .ToListAsync()).Should().BeEquivalentTo(untouchedLinksBefore);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UpdateAsync_ExplicitRepresentativeKeepsConcurrentInsertionFirstOnlyWhenRequested(
        bool explicitRepresentative, bool keepOriginal)
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer b = await AddPrinterAsync("voron");
        Printer c = await AddPrinterAsync("bambu");
        Camera other = await AddCameraAsync(RtspUrl, c);
        Camera camera = await AddCameraAsync(RtspUrl, a, b);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { PrinterIds = [c.Id, a.Id, b.Id] }, CancellationToken.None);

        var otherLinksBefore = await _db.Set<CameraPrinter>().AsNoTracking()
            .Where(link => link.CameraId == other.Id)
            .OrderBy(link => link.SortOrder)
            .Select(link => new { link.PrinterId, link.SortOrder, link.IsPrimary })
            .ToListAsync();
        Guid kept = keepOriginal ? a.Id : b.Id;
        Guid[] expected = explicitRepresentative ? [kept, c.Id] : [c.Id, kept];

        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            PrinterIds = [kept],
            RepresentativePrinterId = explicitRepresentative ? kept : null
        }, CancellationToken.None);

        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterId.Should().Be(expected[0]);
        saved.PrinterIds.Should().Equal(expected);
        (await _db.Set<CameraPrinter>().AsNoTracking().Where(link => link.CameraId == camera.Id)
            .OrderBy(link => link.SortOrder).Select(link => link.PrinterId).ToListAsync()).Should().Equal(expected);
        (await _db.Set<CameraPrinter>().AsNoTracking().Where(link => link.CameraId == other.Id)
            .OrderBy(link => link.SortOrder)
            .Select(link => new { link.PrinterId, link.SortOrder, link.IsPrimary })
            .ToListAsync()).Should().BeEquivalentTo(otherLinksBefore);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UpdateAsync_RemovedOriginalLinks_DistinguishesAppendFromExplicitFirst(bool twoOriginals, bool explicitFirst)
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer b = await AddPrinterAsync("voron");
        Printer c = await AddPrinterAsync("bambu");
        Printer d = await AddPrinterAsync("snapmaker");
        Camera original = await AddCameraAsync(RtspUrl, c);
        Camera camera = await AddCameraAsync(RtspUrl, twoOriginals ? [a, b] : [a]);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        List<Guid> current = twoOriginals && explicitFirst ? [c.Id, b.Id] : [c.Id];
        await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { PrinterIds = current }, CancellationToken.None);

        List<Guid> submitted = explicitFirst ? [b.Id, a.Id] : twoOriginals ? [a.Id, b.Id, d.Id] : [a.Id, b.Id];
        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = submitted, IsPrimary = true }, CancellationToken.None);

        Guid[] expected = explicitFirst ? [b.Id, c.Id] : [c.Id, twoOriginals ? d.Id : b.Id];
        saved!.PrinterId.Should().Be(expected[0]);
        saved.PrinterIds.Should().Equal(expected);
        (await _db.Set<CameraPrinter>().AsNoTracking().Where(l => l.CameraId == camera.Id)
            .OrderBy(l => l.SortOrder).Select(l => l.PrinterId).ToListAsync()).Should().Equal(expected);
        (await _db.Set<CameraPrinter>().AsNoTracking().SingleAsync(l => l.PrinterId == c.Id && l.IsPrimary))
            .CameraId.Should().Be(original.Id);
    }

    [Fact]
    public async Task UpdateAsync_ExplicitReorderAfterConcurrentReorder_AppliesRequestedOrder()
    {
        Printer first = await AddPrinterAsync("prusa");
        Printer second = await AddPrinterAsync("voron");
        Printer third = await AddPrinterAsync("bambu");
        Camera camera = await AddCameraAsync(RtspUrl, first, second, third);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [second.Id, first.Id, third.Id] }, CancellationToken.None);

        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [third.Id, second.Id, first.Id] }, CancellationToken.None);

        saved!.PrinterId.Should().Be(third.Id);
        (await _db.Set<CameraPrinter>().AsNoTracking().OrderBy(l => l.SortOrder).Select(l => l.PrinterId).ToListAsync())
            .Should().Equal(third.Id, second.Id, first.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateAsync_MovedLinkRemovedConcurrently_KeepsConcurrentOrder(bool explicitRepresentative)
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer b = await AddPrinterAsync("voron");
        Printer c = await AddPrinterAsync("bambu");
        Camera camera = await AddCameraAsync(RtspUrl, a, b, c);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { PrinterIds = [c.Id, a.Id] }, CancellationToken.None);

        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            PrinterIds = [b.Id, a.Id, c.Id],
            RepresentativePrinterId = explicitRepresentative ? b.Id : null
        }, CancellationToken.None);

        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterId.Should().Be(c.Id);
        saved.PrinterIds.Should().Equal(c.Id, a.Id);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(c.Id, a.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateAsync_NewRepresentative_KeepsConcurrentOrderOfExistingLinks(bool concurrentReorder)
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer b = await AddPrinterAsync("voron");
        Printer c = await AddPrinterAsync("bambu");
        Printer x = await AddPrinterAsync("snapmaker");
        Camera camera = await AddCameraAsync(RtspUrl, a, b);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        List<Guid> current = concurrentReorder ? [b.Id, a.Id] : [a.Id, c.Id, b.Id];
        await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { PrinterIds = current }, CancellationToken.None);

        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            PrinterIds = [x.Id, a.Id, b.Id],
            RepresentativePrinterId = x.Id
        }, CancellationToken.None);

        Guid[] expected = [x.Id, .. current];
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterId.Should().Be(x.Id);
        saved.PrinterIds.Should().Equal(expected);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(expected);
    }

    [Theory]
    [InlineData("select")]
    [InlineData("reselect")]
    [InlineData("moveFirst")]
    [InlineData("selectAndAppend")]
    [InlineData("selectAfterInsertion")]
    [InlineData("selectLeaderOfInsertion")]
    [InlineData("selectAfterMidListInsertion")]
    [InlineData("explicitReorder")]
    public async Task UpdateAsync_LeaderFromStaleOpeningOrder_KeepsCurrentOrderOfOtherLinks(string edit)
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer b = await AddPrinterAsync("voron");
        Printer c = await AddPrinterAsync("bambu");
        Printer inserted = await AddPrinterAsync("snapmaker");
        Printer added = await AddPrinterAsync("creality");
        Camera other = await AddCameraAsync(RtspUrl, a);
        Camera camera = await AddCameraAsync(RtspUrl, a, b, c);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        if (edit != "explicitReorder")
        {
            List<Guid> current = edit switch
            {
                "selectAfterInsertion" => [c.Id, inserted.Id, a.Id, b.Id],
                "selectLeaderOfInsertion" => [a.Id, b.Id, inserted.Id, c.Id],
                "selectAfterMidListInsertion" => [a.Id, inserted.Id, b.Id, c.Id],
                _ => [c.Id, a.Id, b.Id],
            };
            await CreateSut().UpdateAsync(camera.Id, new UpdateCameraDto { PrinterIds = current }, CancellationToken.None);
        }

        Dictionary<Guid, int> ranksBefore = await RanksAsync(camera.Id);
        Dictionary<Guid, int> otherRanksBefore = await RanksAsync(other.Id);
        (Guid[] Submitted, Guid? Representative, Guid[] Expected) edited = edit switch
        {
            "select" => ([b.Id, a.Id, c.Id], b.Id, [b.Id, c.Id, a.Id]),
            "reselect" => ([a.Id, b.Id, c.Id], a.Id, [a.Id, c.Id, b.Id]),
            "moveFirst" => ([b.Id, a.Id, c.Id], null, [b.Id, c.Id, a.Id]),
            "selectAndAppend" => ([b.Id, a.Id, c.Id, added.Id], b.Id, [b.Id, c.Id, a.Id, added.Id]),
            "selectAfterInsertion" => ([b.Id, a.Id, c.Id], b.Id, [b.Id, c.Id, inserted.Id, a.Id]),
            "selectLeaderOfInsertion" => ([b.Id, a.Id, c.Id], b.Id, [b.Id, a.Id, inserted.Id, c.Id]),
            "selectAfterMidListInsertion" => ([c.Id, a.Id, b.Id], c.Id, [c.Id, a.Id, inserted.Id, b.Id]),
            _ => ([b.Id, c.Id, a.Id], b.Id, [b.Id, c.Id, a.Id]),
        };

        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            OriginalPrinterIds = [a.Id, b.Id, c.Id],
            PrinterIds = [.. edited.Submitted],
            RepresentativePrinterId = edited.Representative,
        }, CancellationToken.None);

        Dictionary<Guid, int> ranksAfter = await RanksAsync(camera.Id);
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterId.Should().Be(edited.Expected[0]);
        saved.PrinterIds.Should().Equal(edited.Expected);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(edited.Expected);
        ranksBefore.Count(rank => ranksAfter[rank.Key] != rank.Value).Should().Be(1, "only the moved printer needs a new rank");
        (await RanksAsync(other.Id)).Should().BeEquivalentTo(otherRanksBefore);
    }

    [Theory]
    [InlineData("single")]
    [InlineData("multiple")]
    [InlineData("hidden")]
    public async Task UpdateAsync_ExplicitReorderAfterConcurrentInsertion_KeepsInsertionAfterItsNeighbor(string edit)
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer b = await AddPrinterAsync("voron");
        Printer c = await AddPrinterAsync("bambu");
        Printer first = await AddPrinterAsync("snapmaker");
        Printer second = await AddPrinterAsync("creality");
        Printer hidden = await AddPrinterAsync("anker");
        Camera other = await AddCameraAsync(RtspUrl, a);
        Camera camera = await AddCameraAsync(RtspUrl);
        camera.LinkToPrinter(a.Id, isPrimary: false, sortOrder: 2);
        camera.LinkToPrinter(b.Id, isPrimary: false, sortOrder: 6);
        camera.LinkToPrinter(c.Id, isPrimary: false, sortOrder: 8);
        if (edit == "hidden")
        {
            camera.LinkToPrinter(hidden.Id, isPrimary: false, sortOrder: 10);
        }

        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        if (edit == "multiple")
        {
            camera.LinkToPrinter(first.Id, isPrimary: false, sortOrder: 4);
            camera.LinkToPrinter(second.Id, isPrimary: false, sortOrder: 7);
        }
        else
        {
            camera.PrinterLinks.Single(l => l.PrinterId == c.Id).SortOrder = -4;
            camera.LinkToPrinter(first.Id, isPrimary: false, sortOrder: -2);
        }

        await _db.SaveChangesAsync();
        Dictionary<Guid, int> ranksBefore = await RanksAsync(camera.Id);
        Dictionary<Guid, int> otherRanksBefore = await RanksAsync(other.Id);

        // single/hidden: current [C,I,A,B(,H)], choose B and keep C before A; multiple: current [A,I1,B,I2,C], reverse.
        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            OriginalPrinterIds = [a.Id, b.Id, c.Id],
            PrinterIds = edit == "multiple" ? [c.Id, b.Id, a.Id] : [b.Id, c.Id, a.Id],
            RepresentativePrinterId = edit == "multiple" ? null : b.Id,
        }, edit == "hidden" ? [hidden.Id] : [], CancellationToken.None);

        Guid[] expected = edit switch
        {
            "multiple" => [c.Id, b.Id, second.Id, a.Id, first.Id],
            "hidden" => [b.Id, c.Id, first.Id, a.Id, hidden.Id],
            _ => [b.Id, c.Id, first.Id, a.Id],
        };
        Dictionary<Guid, int> ranksAfter = await RanksAsync(camera.Id);
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterIds.Should().Equal(expected);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(expected);
        ranksAfter[first.Id].Should().Be(ranksBefore[first.Id], "the insertion keeps its place after its neighbor");
        if (edit != "multiple")
        {
            ranksBefore.Count(rank => ranksAfter[rank.Key] != rank.Value).Should().Be(1, "only the chosen printer moves");
        }

        (await RanksAsync(other.Id)).Should().BeEquivalentTo(otherRanksBefore);
    }

    [Theory]
    [InlineData("ahead")]
    [InlineData("aheadExplicit")]
    [InlineData("behind")]
    [InlineData("leadingAddition")]
    [InlineData("aheadThenAddition")]
    [InlineData("behindThenAddition")]
    public async Task UpdateAsync_ResubmittedConcurrentLink_KeepsItsPlaceAndFallbackUnlessChosen(string edit)
    {
        Printer x = await AddPrinterAsync("prusa");
        Printer a = await AddPrinterAsync("bambu");
        Printer b = await AddPrinterAsync("voron");
        Printer c = await AddPrinterAsync("snapmaker");
        Camera primary = await AddCameraAsync(RtspUrl, x);
        primary.IsEnabled = false;
        Camera peer = await AddCameraAsync(RtspUrl);
        peer.SnapshotUrl = "http://peer.example/snapshot.jpg";
        peer.LinkToPrinter(x.Id, isPrimary: false, sortOrder: 1);
        Camera camera = await AddCameraAsync(RtspUrl);
        camera.LinkToPrinter(x.Id, isPrimary: false, sortOrder: 2);
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        camera.LinkToPrinter(a.Id, isPrimary: false, sortOrder: edit.StartsWith("behind", StringComparison.Ordinal) ? 4 : 0);
        await _db.SaveChangesAsync();
        Dictionary<Guid, int> ranksBefore = await RanksAsync(camera.Id);

        // The editor sends the printer it opened with first, then checked printers in check order.
        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            OriginalPrinterIds = [x.Id],
            PrinterIds = edit switch
            {
                "leadingAddition" => [b.Id, x.Id, a.Id],
                "aheadThenAddition" or "behindThenAddition" => [x.Id, b.Id, a.Id, c.Id],
                _ => [x.Id, b.Id, a.Id],
            },
            RepresentativePrinterId = edit == "aheadExplicit" ? b.Id : null,
        }, CancellationToken.None);

        Guid[] expected = edit switch
        {
            "behind" => [x.Id, a.Id, b.Id],
            "aheadExplicit" or "leadingAddition" => [b.Id, a.Id, x.Id],
            "aheadThenAddition" => [a.Id, x.Id, b.Id, c.Id],
            "behindThenAddition" => [x.Id, a.Id, b.Id, c.Id],
            _ => [a.Id, x.Id, b.Id],
        };
        Dictionary<Guid, int> ranksAfter = await RanksAsync(camera.Id);
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterId.Should().Be(expected[0]);
        saved.PrinterIds.Should().Equal(expected);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(expected);
        ranksAfter[a.Id].Should().Be(ranksBefore[a.Id]);
        ranksAfter[x.Id].Should().Be(ranksBefore[x.Id]);
        await using var reader = new AppDbContext(_options);
        List<Camera> cameras = await new EfCameraRepository(reader).GetByPrinterIdAsync(x.Id, CancellationToken.None);
        IReadOnlyList<Camera> ordered = PrinterCameraSelector.OrderCamerasForPrinter(cameras, x.Id);
        ordered.Select(c => c.Id).Should().Equal(primary.Id, peer.Id, camera.Id);
        ordered.First(c => c.IsEnabled).Id.Should().Be(peer.Id);
    }

    [Theory]
    [InlineData("removedLeader")]
    [InlineData("removedLeaderAdditionFirst")]
    [InlineData("removedLeaderSplit")]
    [InlineData("removedLeaderTwoConcurrent")]
    [InlineData("keptBehindConcurrentLeader")]
    [InlineData("keptAfterConcurrentInsertion")]
    [InlineData("keptAfterConcurrentInsertionExplicit")]
    [InlineData("keptAdditionBeforeConcurrentInsertion")]
    public async Task UpdateAsync_ConcurrentLinkListedBeforeAddition_KeepsLeadingIt(string edit)
    {
        Printer x = await AddPrinterAsync("prusa");
        Printer a = await AddPrinterAsync("bambu");
        Printer b = await AddPrinterAsync("voron");
        Printer c = await AddPrinterAsync("snapmaker");
        Printer d = await AddPrinterAsync("creality");
        Camera primary = await AddCameraAsync(RtspUrl, b);
        primary.IsEnabled = false;
        Camera peer = await AddCameraAsync(RtspUrl);
        peer.SnapshotUrl = "http://peer.example/snapshot.jpg";
        peer.LinkToPrinter(b.Id, isPrimary: false, sortOrder: 1);
        bool kept = edit.StartsWith("kept", StringComparison.Ordinal);
        bool behind = edit == "keptBehindConcurrentLeader";
        Camera camera = await AddCameraAsync(RtspUrl);
        camera.LinkToPrinter(x.Id, isPrimary: false, sortOrder: behind ? 4 : 0);
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        camera.LinkToPrinter(a.Id, isPrimary: false, sortOrder: kept ? 1 : 2);
        bool twoConcurrent = edit == "removedLeaderTwoConcurrent";
        if (twoConcurrent)
        {
            camera.LinkToPrinter(c.Id, isPrimary: false, sortOrder: 5);
        }

        await _db.SaveChangesAsync();
        Dictionary<Guid, int> ranksBefore = await RanksAsync(camera.Id);

        // The caller saw [X]; someone else linked A. A new printer listed after A follows it.
        Guid[] submitted = edit switch
        {
            "removedLeaderAdditionFirst" => [b.Id, a.Id],
            "removedLeaderSplit" => [b.Id, a.Id, c.Id],
            "removedLeaderTwoConcurrent" => [a.Id, b.Id, c.Id, d.Id],
            "removedLeader" => [a.Id, b.Id],
            "keptAdditionBeforeConcurrentInsertion" => [b.Id, a.Id, x.Id],
            _ => [a.Id, b.Id, x.Id],
        };
        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            OriginalPrinterIds = [x.Id],
            PrinterIds = [.. submitted],
            RepresentativePrinterId = edit == "keptAfterConcurrentInsertionExplicit" ? b.Id : null,
        }, CancellationToken.None);

        Guid[] expected = edit switch
        {
            "keptAfterConcurrentInsertion" => [x.Id, a.Id, b.Id],
            "keptAfterConcurrentInsertionExplicit" or "keptAdditionBeforeConcurrentInsertion" => [b.Id, x.Id, a.Id],
            _ => submitted,
        };
        Dictionary<Guid, int> ranksAfter = await RanksAsync(camera.Id);
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterId.Should().Be(expected[0]);
        saved.PrinterIds.Should().Equal(expected);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(expected);
        ranksAfter[a.Id].Should().Be(ranksBefore[a.Id]);
        if (kept)
        {
            ranksAfter[x.Id].Should().Be(ranksBefore[x.Id]);
        }

        if (twoConcurrent)
        {
            ranksAfter[c.Id].Should().Be(ranksBefore[c.Id]);
        }

        await using var reader = new AppDbContext(_options);
        List<Camera> cameras = await new EfCameraRepository(reader).GetByPrinterIdAsync(b.Id, CancellationToken.None);
        IReadOnlyList<Camera> ordered = PrinterCameraSelector.OrderCamerasForPrinter(cameras, b.Id);
        ordered.First(cam => cam.IsEnabled).Id.Should().Be(expected[0] == b.Id ? camera.Id : peer.Id);
    }

    [Theory]
    [InlineData("concurrentLeader")]
    [InlineData("concurrentFollower")]
    [InlineData("secondKept")]
    [InlineData("reordered")]
    [InlineData("editorTwoKept")]
    [InlineData("editorTwoKeptMiddle")]
    [InlineData("concurrentBetween")]
    [InlineData("concurrentAfterSecondKept")]
    [InlineData("movedFirstAfterSecondKept")]
    [InlineData("keptReversed")]
    public async Task UpdateAsync_AdditionAfterKeptAndConcurrentLinks_StaysAfterKeptLinks(string edit)
    {
        Printer z = await AddPrinterAsync("creality");

        // A > X > B > Y in printer ID order, so a compatible rank can't absorb a needless move.
        Printer[] sorted = [.. new[]
        {
            await AddPrinterAsync("bambu"), await AddPrinterAsync("prusa"),
            await AddPrinterAsync("snapmaker"), await AddPrinterAsync("voron"),
        }.OrderByDescending(p => p.Id)];
        (Printer a, Printer x, Printer b, Printer y) = (sorted[0], sorted[1], sorted[2], sorted[3]);
        Camera primary = await AddCameraAsync(RtspUrl, b);
        primary.IsEnabled = false;
        Camera peer = await AddCameraAsync(RtspUrl);
        peer.SnapshotUrl = "http://peer.example/snapshot.jpg";
        peer.LinkToPrinter(b.Id, isPrimary: false, sortOrder: 1);
        (int xRank, int yRank, int aRank) = edit switch
        {
            "concurrentFollower" => (0, 0, 1),
            "editorTwoKeptMiddle" => (0, 2, 1),
            "concurrentBetween" => (0, 6, 2),
            "concurrentAfterSecondKept" or "movedFirstAfterSecondKept" => (0, 1, 2),
            "keptReversed" => (4, 2, -1),
            _ => (2, 6, -1),
        };
        bool withY = edit is not ("concurrentLeader" or "concurrentFollower");
        Camera camera = await AddCameraAsync(RtspUrl);
        camera.LinkToPrinter(x.Id, isPrimary: false, sortOrder: xRank);
        if (withY)
        {
            camera.LinkToPrinter(y.Id, isPrimary: false, sortOrder: yRank);
        }

        if (edit == "reordered")
        {
            camera.LinkToPrinter(z.Id, isPrimary: false, sortOrder: 8);
        }

        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        camera.LinkToPrinter(a.Id, isPrimary: false, sortOrder: aRank);
        await _db.SaveChangesAsync();
        Dictionary<Guid, int> ranksBefore = await RanksAsync(camera.Id);

        // The editor sends the printers it opened with first, then checked printers in check order.
        (Guid[] original, Guid[] submitted, Guid[] expected) = edit switch
        {
            "secondKept" => (new[] { x.Id, y.Id }, new[] { x.Id, a.Id, b.Id, y.Id }, new[] { a.Id, x.Id, b.Id, y.Id }),
            "reordered" => (new[] { x.Id, y.Id, z.Id }, new[] { x.Id, z.Id, y.Id, a.Id, b.Id }, new[] { a.Id, x.Id, z.Id, y.Id, b.Id }),
            "editorTwoKept" => (new[] { x.Id, y.Id }, new[] { x.Id, y.Id, a.Id, b.Id }, new[] { a.Id, x.Id, y.Id, b.Id }),
            "editorTwoKeptMiddle" => (new[] { x.Id, y.Id }, new[] { x.Id, y.Id, a.Id, b.Id }, new[] { x.Id, a.Id, y.Id, b.Id }),
            "concurrentBetween" => (new[] { x.Id, y.Id }, new[] { x.Id, a.Id, b.Id, y.Id }, new[] { x.Id, a.Id, b.Id, y.Id }),
            "concurrentAfterSecondKept" => (new[] { x.Id, y.Id }, new[] { x.Id, a.Id, b.Id, y.Id }, new[] { x.Id, y.Id, a.Id, b.Id }),
            "movedFirstAfterSecondKept" => (new[] { x.Id, y.Id }, new[] { y.Id, a.Id, b.Id, x.Id }, new[] { y.Id, x.Id, a.Id, b.Id }),

            // Someone else linked A first and moved Y ahead of X. B still follows X, which was listed before it.
            "keptReversed" => (new[] { x.Id, y.Id }, new[] { a.Id, x.Id, b.Id, y.Id }, new[] { a.Id, y.Id, x.Id, b.Id }),
            "concurrentFollower" => (new[] { x.Id }, new[] { x.Id, a.Id, b.Id }, new[] { x.Id, a.Id, b.Id }),
            _ => (new[] { x.Id }, new[] { x.Id, a.Id, b.Id }, new[] { a.Id, x.Id, b.Id }),
        };
        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            OriginalPrinterIds = [.. original],
            PrinterIds = [.. submitted],
        }, CancellationToken.None);

        Dictionary<Guid, int> ranksAfter = await RanksAsync(camera.Id);
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterId.Should().Be(expected[0]);
        saved.PrinterIds.Should().Equal(expected);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(expected);
        ranksAfter[a.Id].Should().Be(ranksBefore[a.Id]);
        ranksAfter[x.Id].Should().Be(ranksBefore[x.Id]);
        if (withY && edit is not ("reordered" or "movedFirstAfterSecondKept"))
        {
            ranksAfter[y.Id].Should().Be(ranksBefore[y.Id]);
        }

        await using var reader = new AppDbContext(_options);
        List<Camera> cameras = await new EfCameraRepository(reader).GetByPrinterIdAsync(b.Id, CancellationToken.None);
        IReadOnlyList<Camera> ordered = PrinterCameraSelector.OrderCamerasForPrinter(cameras, b.Id);
        ordered.First(cam => cam.IsEnabled).Id.Should().Be(peer.Id);
    }

    [Theory]
    [InlineData("adjacent")]
    [InlineData("adjacentListed")]
    [InlineData("sparse")]
    public async Task UpdateAsync_AdditionAfterConcurrentLink_StaysBehindUnlistedInsertion(string edit)
    {
        // X < Q < D < B < A in printer ID order, so a compatible rank can't absorb a needless move.
        Printer[] sorted = [.. new[]
        {
            await AddPrinterAsync("prusa"), await AddPrinterAsync("snapmaker"), await AddPrinterAsync("creality"),
            await AddPrinterAsync("voron"), await AddPrinterAsync("bambu"),
        }.OrderBy(p => p.Id)];
        (Printer x, Printer q, Printer d, Printer b, Printer a) = (sorted[0], sorted[1], sorted[2], sorted[3], sorted[4]);
        bool sparse = edit == "sparse";
        Printer fallback = sparse ? a : b;
        Camera primary = await AddCameraAsync(RtspUrl, fallback);
        primary.IsEnabled = false;
        Camera peer = await AddCameraAsync(RtspUrl);
        peer.SnapshotUrl = "http://peer.example/snapshot.jpg";
        peer.LinkToPrinter(fallback.Id, isPrimary: false, sortOrder: sparse ? 3 : 2);
        Camera camera = await AddCameraAsync(RtspUrl);
        camera.LinkToPrinter(x.Id, isPrimary: false, sortOrder: 0);
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        camera.LinkToPrinter(a.Id, isPrimary: false, sortOrder: sparse ? 4 : 1);
        camera.LinkToPrinter(q.Id, isPrimary: false, sortOrder: sparse ? 5 : 2);
        await _db.SaveChangesAsync();
        Dictionary<Guid, int> ranksBefore = await RanksAsync(camera.Id);

        // Someone else linked A, then Q. The editor sends X, then A and the new printers in check order.
        // Q stays right after A unless the caller lists it.
        (Guid[] submitted, Guid[] expected) = edit switch
        {
            "adjacentListed" => (new[] { x.Id, a.Id, b.Id, q.Id }, new[] { x.Id, a.Id, b.Id, q.Id }),
            "sparse" => (new[] { x.Id, a.Id, b.Id, d.Id }, new[] { x.Id, a.Id, q.Id, b.Id, d.Id }),
            _ => (new[] { x.Id, a.Id, b.Id }, new[] { x.Id, a.Id, q.Id, b.Id }),
        };
        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            OriginalPrinterIds = [x.Id],
            PrinterIds = [.. submitted],
        }, CancellationToken.None);

        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterIds.Should().Equal(expected);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(expected);
        if (edit != "adjacentListed")
        {
            Dictionary<Guid, int> ranksAfter = await RanksAsync(camera.Id);
            ranksAfter[x.Id].Should().Be(ranksBefore[x.Id]);
            ranksAfter[a.Id].Should().Be(ranksBefore[a.Id]);
            ranksAfter[q.Id].Should().Be(ranksBefore[q.Id]);
            await using var reader = new AppDbContext(_options);
            List<Camera> cameras = await new EfCameraRepository(reader).GetByPrinterIdAsync(fallback.Id, CancellationToken.None);
            PrinterCameraSelector.OrderCamerasForPrinter(cameras, fallback.Id).First(c => c.IsEnabled).Id.Should().Be(peer.Id);
        }
    }

    [Theory]
    [InlineData("A10 K20 H30 B40", "BAK", true, "BAKH", 'K', 25)]
    [InlineData("A10 K20 H30 B40", "BAK", false, "BAKH", 'K', 25)]
    [InlineData("A10 X20 H30 B40 Y50", "BA", false, "BAXHY", 'X', 25)]
    [InlineData("H5 A10 K20 B40", "BAK", true, "HBAK", 'K', 25)]
    [InlineData("A10 H20 B30", "AB", true, "AHB", 'A', 15)]
    public async Task UpdateAsync_ChoosingLeader_KeepsHiddenLinkAfterLinksThatPrecededIt(
        string current, string sent, bool chosen, string expected, char watched, int peerRank)
    {
        Dictionary<char, Printer> printers = [];
        foreach (char name in "ABHKXY")
        {
            printers[name] = await AddPrinterAsync($"printer-{name}");
        }

        // Nobody moves the watched printer, so its rank and its fallback camera must not change.
        Printer middle = printers[watched];
        Camera primary = await AddCameraAsync(RtspUrl, middle);
        primary.IsEnabled = false;
        Camera peer = await AddCameraAsync(RtspUrl);
        peer.SnapshotUrl = "http://peer.example/snapshot.jpg";
        peer.LinkToPrinter(middle.Id, isPrimary: false, sortOrder: peerRank);
        Camera camera = await AddCameraAsync(RtspUrl);
        (char Name, int Rank)[] links = [.. current.Split(' ').Select(l => (l[0], int.Parse(l[1..], CultureInfo.InvariantCulture)))];
        foreach ((char name, int rank) in links.Where(l => l.Name is not ('X' or 'Y')))
        {
            camera.LinkToPrinter(printers[name].Id, isPrimary: false, sortOrder: rank);
        }

        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        foreach ((char name, int rank) in links.Where(l => l.Name is 'X' or 'Y'))
        {
            camera.LinkToPrinter(printers[name].Id, isPrimary: false, sortOrder: rank);
        }

        await _db.SaveChangesAsync();

        // The caller can't see H and only chooses its first printer, or moves it to the front.
        await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            OriginalPrinterIds = [.. links.Select(l => l.Name).Where(n => n is not ('H' or 'X' or 'Y')).Select(n => printers[n].Id)],
            PrinterIds = [.. sent.Select(n => printers[n].Id)],
            RepresentativePrinterId = chosen ? printers[sent[0]].Id : null,
        }, [printers['H'].Id], CancellationToken.None);

        Dictionary<Guid, int> ranks = await RanksAsync(camera.Id);
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(expected.Select(n => printers[n].Id));
        bool unchanged = expected == string.Concat(links.Select(l => l.Name));
        foreach ((char name, int rank) in links.Where(l => unchanged || l.Name != sent[0]))
        {
            ranks[printers[name].Id].Should().Be(rank, $"nobody moved {name}");
        }

        await using var reader = new AppDbContext(_options);
        List<Camera> cameras = await new EfCameraRepository(reader).GetByPrinterIdAsync(middle.Id, CancellationToken.None);
        PrinterCameraSelector.OrderCamerasForPrinter(cameras, middle.Id).First(cam => cam.IsEnabled).Id
            .Should().Be(camera.Id);
    }

    [Theory]
    [InlineData("A10 B20 C30 H40 X50", "ACB", "ACBHX")]
    [InlineData("A10 B20 H30 X31 C50", "ACB", "ACHXB")]
    [InlineData("A10 B20 C30 H40 X41 D50 Y60", "ADBC", "ADYHXBC")]
    public async Task UpdateAsync_ExplicitReorder_KeepsConcurrentInsertionRightAfterHiddenLink(
        string current, string sent, string expected)
    {
        // H > B > X in printer ID order, so X can keep its rank right after H only in that slot.
        Printer[] sorted = [.. new[]
        {
            await AddPrinterAsync("anker"), await AddPrinterAsync("voron"), await AddPrinterAsync("snapmaker"),
        }.OrderByDescending(p => p.Id)];
        Dictionary<char, Printer> printers = new() { ['H'] = sorted[0], ['B'] = sorted[1], ['X'] = sorted[2] };
        foreach (char name in "ACDY")
        {
            printers[name] = await AddPrinterAsync($"printer-{name}");
        }

        Printer x = printers['X'];
        Camera primary = await AddCameraAsync(RtspUrl, x);
        primary.IsEnabled = false;
        Camera peer = await AddCameraAsync(RtspUrl);
        peer.SnapshotUrl = "http://peer.example/snapshot.jpg";
        peer.LinkToPrinter(x.Id, isPrimary: false, sortOrder: 45);
        Camera camera = await AddCameraAsync(RtspUrl);
        (char Name, int Rank)[] links = [.. current.Split(' ').Select(l => (l[0], int.Parse(l[1..], CultureInfo.InvariantCulture)))];
        foreach ((char name, int rank) in links.Where(l => l.Name is not ('X' or 'Y')))
        {
            camera.LinkToPrinter(printers[name].Id, isPrimary: false, sortOrder: rank);
        }

        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        foreach ((char name, int rank) in links.Where(l => l.Name is 'X' or 'Y'))
        {
            camera.LinkToPrinter(printers[name].Id, isPrimary: false, sortOrder: rank);
        }

        await _db.SaveChangesAsync();

        // The caller can't see H. X, linked right after H while the caller reordered, stays right after H.
        await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            OriginalPrinterIds = [.. links.Select(l => l.Name).Where(n => n is not ('H' or 'X' or 'Y')).Select(n => printers[n].Id)],
            PrinterIds = [.. sent.Select(n => printers[n].Id)],
        }, [printers['H'].Id], CancellationToken.None);

        Dictionary<Guid, int> ranks = await RanksAsync(camera.Id);
        int Stored(char name) => links.Single(l => l.Name == name).Rank;
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(expected.Select(n => printers[n].Id));
        ranks[printers['A'].Id].Should().Be(Stored('A'));
        ranks[printers['H'].Id].Should().Be(Stored('H'));
        ranks[x.Id].Should().Be(Stored('X'));

        await using var reader = new AppDbContext(_options);
        List<Camera> cameras = await new EfCameraRepository(reader).GetByPrinterIdAsync(x.Id, CancellationToken.None);
        PrinterCameraSelector.OrderCamerasForPrinter(cameras, x.Id).First(cam => cam.IsEnabled).Id
            .Should().Be(Stored('X') < 45 ? camera.Id : peer.Id);
    }

    [Fact]
    public void MergePrinterOrder_EveryBoundedSave_KeepsCurrentOrderAndCheckOrder()
    {
        Guid x = Guid.NewGuid(), y = Guid.NewGuid(), a = Guid.NewGuid(), c = Guid.NewGuid(), b = Guid.NewGuid(), d = Guid.NewGuid();
        string Name(Guid p) => p == x ? "X" : p == y ? "Y" : p == a ? "A" : p == c ? "C" : p == b ? "B" : "D";
        string Show(IEnumerable<Guid> ids) => $"[{string.Join(',', ids.Select(Name))}]";
        bool IsNew(Guid p) => p == b || p == d;
        List<string> failures = [];
        int cases = 0;

        // The caller opened with X or [X,Y], or unlinked, while someone else linked A and/or C anywhere and may have
        // reordered the originals. It sends the originals it kept in opening order, interleaved anywhere with checked
        // printers (A/C again, new B/D) in check order. The editor always sends the originals first. Every link here
        // is visible; the theories above cover hidden links.
        foreach (Guid[] opening in new[] { Array.Empty<Guid>(), [x], [x, y] })
        {
            foreach (Guid[] concurrent in new[] { Array.Empty<Guid>(), [a], [a, c], [c, a] })
            {
                foreach (List<Guid> current in OrderedSelections(opening).Where(o => o.Count == opening.Length)
                    .SelectMany(arranged => Interleavings([.. arranged], concurrent)))
                {
                    foreach (int mask in Enumerable.Range(0, 1 << opening.Length))
                    {
                        List<Guid> kept = [.. opening.Where((_, i) => ((mask >> i) & 1) == 1)];
                        foreach (List<Guid> checks in OrderedSelections([.. concurrent, b, d]))
                        {
                            foreach (List<Guid> payload in Interleavings([.. kept], [.. checks]))
                            {
                                foreach (Guid? representative in payload.Select(p => (Guid?)p).Prepend(null))
                                {
                                    List<Guid> submitted = representative is Guid chosen
                                        ? [chosen, .. payload.Where(p => p != chosen)]
                                        : payload;
                                    List<Guid> result = CameraService.MergePrinterOrder(
                                        submitted, submitted, [.. opening], current, [.. concurrent], representative);
                                    cases++;
                                    if (Violation(result, current, concurrent, kept, submitted, representative) is string failure)
                                    {
                                        failures.Add($"opened {Show(opening)}, current {Show(current)}, "
                                            + $"sent {Show(submitted)}, chose {(representative is Guid r ? Name(r) : "none")}: "
                                            + $"{Show(result)} {failure}");
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        cases.Should().BeGreaterThan(50_000);
        failures.Take(10).Should().BeEmpty($"{failures.Count} of {cases} saves broke the contract");

        string? Violation(List<Guid> result, List<Guid> current, Guid[] concurrent, List<Guid> kept, List<Guid> sent,
            Guid? representative)
        {
            List<Guid> surviving = [.. current.Where(p => sent.Contains(p) || concurrent.Contains(p))];
            if (result.Distinct().Count() != result.Count || !result.ToHashSet().SetEquals(surviving.Union(sent)))
            {
                return "drops or repeats a link";
            }

            if (!result.Where(p => surviving.Contains(p) && p != representative)
                .SequenceEqual(surviving.Where(p => p != representative)))
            {
                return "moves a link nobody chose";
            }

            // A link someone else made that the caller didn't list stays right after the link it follows now.
            for (int i = 1; i < surviving.Count; i++)
            {
                if (!sent.Contains(surviving[i]) && surviving[i - 1] != representative
                    && result.IndexOf(surviving[i]) != result.IndexOf(surviving[i - 1]) + 1)
                {
                    return $"separates {Name(surviving[i])} from {Name(surviving[i - 1])}";
                }
            }

            List<Guid> added = [.. sent.Where(p => IsNew(p) && p != representative)];
            if (!result.Where(added.Contains).SequenceEqual(added))
            {
                return "changes the order new printers were checked in";
            }

            foreach (Guid addition in added)
            {
                if (sent.TakeWhile(p => p != addition).Any(p => result.IndexOf(p) > result.IndexOf(addition)))
                {
                    return $"puts {Name(addition)} ahead of a printer listed before it";
                }
            }

            // Only an explicit choice, or listing it first while keeping a printer or replacing the removed leader,
            // lets an addition lead.
            bool anchored = kept.Count > 0 || (current.Count > 0 && !surviving.Contains(current[0]));
            bool leads = sent.Count > 0 && IsNew(sent[0]) && anchored;
            Guid? leader = representative ?? (leads ? sent[0] : surviving.Concat(sent).FirstOrDefault());
            return result.Count > 0 && result[0] != leader ? "changes the leader" : null;
        }
    }

    [Fact]
    public void PlanPrinterLinkOrder_EveryBoundedSaveAroundHiddenLink_KeepsItsPlaceAndFollowers()
    {
        Guid h = Guid.NewGuid(), x = Guid.NewGuid(), y = Guid.NewGuid();
        Guid[] originals = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        string Name(Guid p) => p == h ? "H" : p == x ? "X" : p == y ? "Y" : ((char)('A' + Array.IndexOf(originals, p))).ToString();
        string Show(IEnumerable<Guid> ids) => $"[{string.Join(',', ids.Select(Name))}]";
        HashSet<Guid> restricted = [h];
        List<string> failures = [];
        int cases = 0;

        // The caller opened up to four printers it can see, with H, which it can't, anywhere among them. Someone else
        // may have reordered them and linked X, then Y, anywhere. The caller keeps any of the originals in any order,
        // optionally choosing one. Each save goes through the real merge and rank planning.
        for (int count = 1; count <= originals.Length; count++)
        {
            Guid[] opening = originals[..count];
            foreach (List<Guid> arranged in OrderedSelections(opening).Where(o => o.Count == count))
            {
                for (int hiddenAt = 0; hiddenAt <= count; hiddenAt++)
                {
                    Guid[] withHidden = [.. arranged[..hiddenAt], h, .. arranged[hiddenAt..]];
                    foreach (Guid[] concurrent in new[] { Array.Empty<Guid>(), [x], [x, y] })
                    {
                        foreach (List<Guid> current in Interleavings(withHidden, concurrent))
                        {
                            Dictionary<Guid, int> before = current.Select((p, i) => (p, i)).ToDictionary(l => l.p, l => 10 * (l.i + 1));
                            foreach (List<Guid> sent in OrderedSelections(opening).Where(o => o.Count > 0))
                            {
                                // A chosen printer is always sent first, so choosing the first covers every choice.
                                foreach (Guid? representative in new Guid?[] { null, sent[0] })
                                {
                                    var camera = new Camera { Id = Guid.NewGuid(), Name = "camera", StreamUrl = RtspUrl };
                                    foreach (Guid p in current)
                                    {
                                        camera.LinkToPrinter(p, sortOrder: before[p]);
                                    }

                                    HashSet<Guid> preserved = [h, .. concurrent];
                                    List<Guid> result = CameraService.MergePrinterOrder(
                                        sent, sent, [.. opening], current, preserved, representative, restricted);
                                    Guid? leader = CameraService.ChosenLeader(sent, sent, [.. opening], representative, out _);
                                    Dictionary<Guid, int> ranks = CameraService.PlanPrinterLinkOrder(
                                            camera, [.. result.Union(current.Where(preserved.Contains))], restricted, leader)
                                        .ToDictionary(l => l.PrinterId, l => l.SortOrder);
                                    ranks[h] = before[h];
                                    List<Guid> saved = [.. ranks.OrderBy(r => r.Value).ThenBy(r => r.Key).Select(r => r.Key)];
                                    cases++;
                                    if (Violation(saved, ranks, before, current, opening, sent, representative) is string failure)
                                    {
                                        failures.Add($"opened {Show(opening)}, current {Show(current)}, sent {Show(sent)}, "
                                            + $"chose {(representative is Guid r ? Name(r) : "none")}: {Show(saved)} {failure}");
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        cases.Should().BeGreaterThan(400_000);
        failures.Take(10).Should().BeEmpty($"{failures.Count} of {cases} saves broke the contract");

        string? Violation(List<Guid> saved, Dictionary<Guid, int> ranks, Dictionary<Guid, int> before, List<Guid> current,
            Guid[] opening, List<Guid> sent, Guid? representative)
        {
            List<Guid> retained = [.. opening.Where(sent.Contains)];
            Guid? leader = representative ?? (sent[0] != retained[0] ? sent[0] : null);

            // H keeps leading only if no surviving link preceded it.
            bool hiddenLeads = !current.TakeWhile(p => p != h).Any(saved.Contains);
            if (sent.Where(p => p != leader).SequenceEqual(retained.Where(p => p != leader)))
            {
                // Choosing or moving one printer first moves only that printer, and reselecting it changes nothing.
                List<Guid> expected = [.. current.Where(p => saved.Contains(p) && p != leader)];
                if (leader is Guid first)
                {
                    expected.Insert(hiddenLeads ? 1 : 0, first);
                }

                if (!saved.SequenceEqual(expected))
                {
                    return "moves a printer nobody moved";
                }

                if (saved.SequenceEqual(current.Where(saved.Contains)) && saved.Any(p => ranks[p] != before[p]))
                {
                    return "changes a rank without changing the order";
                }
            }
            else if (!saved.Where(sent.Contains).SequenceEqual(sent))
            {
                return "ignores the order the caller chose";
            }

            Dictionary<Guid, Guid> followed = [];
            foreach (Guid unseen in current.Where(p => p == x || p == y))
            {
                Guid neighbor = current.Take(current.IndexOf(unseen)).LastOrDefault(p => saved.Contains(p) && p != leader);
                if (neighbor != Guid.Empty)
                {
                    followed[unseen] = neighbor;
                }
            }

            bool AfterHidden(Guid p) => followed.TryGetValue(p, out Guid neighbor) && (neighbor == h || AfterHidden(neighbor));
            foreach ((Guid unseen, Guid neighbor) in followed)
            {
                // A chosen printer leads ahead of H's followers even when H leads.
                List<Guid> between = saved[(saved.IndexOf(neighbor) + 1)..Math.Max(saved.IndexOf(neighbor) + 1, saved.IndexOf(unseen))];
                if (saved.IndexOf(unseen) < saved.IndexOf(neighbor)
                    || (AfterHidden(unseen) && between.Count > 0 && !(hiddenLeads && leader is Guid chosen && between.SequenceEqual([chosen])))
                    || (!AfterHidden(unseen) && between.Any(p => p != h && !AfterHidden(p))))
                {
                    return $"separates {Name(unseen)} from {Name(neighbor)}";
                }
            }

            return null;
        }
    }

    private static IEnumerable<List<Guid>> Interleavings(Guid[] first, Guid[] second)
    {
        if (first.Length == 0 || second.Length == 0)
        {
            yield return [.. first, .. second];
            yield break;
        }

        foreach (List<Guid> rest in Interleavings(first[1..], second))
        {
            yield return [first[0], .. rest];
        }

        foreach (List<Guid> rest in Interleavings(first, second[1..]))
        {
            yield return [second[0], .. rest];
        }
    }

    private static IEnumerable<List<Guid>> OrderedSelections(Guid[] items)
    {
        yield return [];
        foreach (Guid item in items)
        {
            foreach (List<Guid> rest in OrderedSelections([.. items.Where(p => p != item)]))
            {
                yield return [item, .. rest];
            }
        }
    }

    [Fact]
    public async Task UpdateAsync_ExplicitReorderAfterConcurrentInsertion_RejectsOrderThatCannotFitHiddenLink()
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer b = await AddPrinterAsync("voron");
        Printer c = await AddPrinterAsync("bambu");
        Printer inserted = await AddPrinterAsync("snapmaker");
        Printer[] sorted = [.. new[] { await AddPrinterAsync("creality"), await AddPrinterAsync("anker") }.OrderBy(p => p.Id)];
        Printer added = sorted[0];
        Printer hidden = sorted[1];
        Camera camera = await AddCameraAsync(RtspUrl);
        camera.LinkToPrinter(a.Id, isPrimary: false, sortOrder: 0);
        camera.LinkToPrinter(b.Id, isPrimary: false, sortOrder: 10);
        camera.LinkToPrinter(c.Id, isPrimary: false, sortOrder: 20);
        camera.LinkToPrinter(hidden.Id, isPrimary: false, sortOrder: int.MaxValue);
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        camera.LinkToPrinter(inserted.Id, isPrimary: false, sortOrder: 5);
        await _db.SaveChangesAsync();

        // [A,C,B] reorders the kept links, so the addition must follow the hidden link at the maximum rank.
        Func<Task> save = () => pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            OriginalPrinterIds = [a.Id, b.Id, c.Id],
            PrinterIds = [a.Id, c.Id, b.Id, added.Id],
        }, [hidden.Id], CancellationToken.None);

        await save.Should().ThrowAsync<CameraPrinterOrderConflictException>();
        _otherContexts[^1].ChangeTracker.HasChanges().Should().BeFalse();
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(a.Id, inserted.Id, b.Id, c.Id, hidden.Id);
    }

    [Theory]
    [InlineData("standalone")]
    [InlineData("standaloneLegacy")]
    [InlineData("standaloneHidden")]
    [InlineData("standaloneExplicit")]
    [InlineData("replaceAfterConcurrentLeader")]
    [InlineData("replaceLeader")]
    [InlineData("resubmitted")]
    [InlineData("resubmittedExplicit")]
    public async Task UpdateAsync_AdditionWithoutOpeningAnchor_KeepsSurvivingLeaderUnlessChosen(string edit)
    {
        Printer opening = await AddPrinterAsync("prusa");
        Printer concurrent = await AddPrinterAsync("bambu");
        Printer added = await AddPrinterAsync("voron");
        bool replaces = edit.StartsWith("replace", StringComparison.Ordinal);
        Camera camera = replaces ? await AddCameraAsync(RtspUrl, opening) : await AddCameraAsync(RtspUrl);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        if (edit == "replaceAfterConcurrentLeader")
        {
            await CreateSut().UpdateAsync(camera.Id,
                new UpdateCameraDto { PrinterIds = [concurrent.Id, opening.Id] }, CancellationToken.None);
        }
        else
        {
            await CreateSut().LinkToPrinterAsync(camera.Id, concurrent.Id, isPrimary: null, CancellationToken.None);
        }

        int concurrentRank = (await RanksAsync(camera.Id))[concurrent.Id];
        IReadOnlyCollection<Guid> hidden = edit == "standaloneHidden" ? [concurrent.Id] : [];

        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            OriginalPrinterIds = edit == "standaloneLegacy" ? null : replaces ? [opening.Id] : [],
            PrinterIds = edit.StartsWith("resubmitted", StringComparison.Ordinal) ? [added.Id, concurrent.Id] : [added.Id],
            RepresentativePrinterId = edit is "standaloneExplicit" or "resubmittedExplicit" ? added.Id : null,
        }, [], CancellationToken.None, (_, _) => Task.FromResult<IReadOnlyCollection<Guid>?>(hidden));

        // Only an explicit choice, or replacing the link that led when saving, may put the addition first.
        Guid[] expected = edit is "standaloneExplicit" or "resubmittedExplicit" or "replaceLeader"
            ? [added.Id, concurrent.Id]
            : [concurrent.Id, added.Id];
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        if (hidden.Count == 0)
        {
            saved!.PrinterId.Should().Be(expected[0]);
            saved.PrinterIds.Should().Equal(expected);
        }

        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(expected);
        (await RanksAsync(camera.Id))[concurrent.Id].Should().Be(concurrentRank);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_InsertionAfterLeadingLink_KeepsConcurrentLeaderWhenAnchorVanished(bool anchorRemoved)
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer b = await AddPrinterAsync("voron");
        Printer c = await AddPrinterAsync("bambu");
        Printer x = await AddPrinterAsync("snapmaker");
        Camera camera = await AddCameraAsync(RtspUrl, a, b);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        await CreateSut().UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = anchorRemoved ? [c.Id, b.Id] : [c.Id, a.Id, b.Id] }, CancellationToken.None);

        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [a.Id, x.Id, b.Id] }, CancellationToken.None);

        Guid[] expected = anchorRemoved ? [c.Id, x.Id, b.Id] : [c.Id, a.Id, x.Id, b.Id];
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterId.Should().Be(c.Id);
        saved.PrinterIds.Should().Equal(expected);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(expected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_RestrictedLinkBeforeSortOrderGap_KeepsRepresentativePosition(bool restrictedWasPreHidden)
    {
        Printer restricted = await AddPrinterAsync("bambu");
        Printer visible = await AddPrinterAsync("prusa");
        Printer added = await AddPrinterAsync("voron");
        Camera camera = await AddCameraAsync(RtspUrl, visible);
        camera.LinkToPrinter(restricted.Id, isPrimary: true, sortOrder: 5);
        camera.PrinterLinks.Single(link => link.PrinterId == visible.Id).SortOrder = 6;
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        IReadOnlyCollection<Guid> preHidden = restrictedWasPreHidden ? [restricted.Id] : [];
        CameraUpdateAccessCheck? checkAccess = restrictedWasPreHidden
            ? null
            : (_, _) => Task.FromResult<IReadOnlyCollection<Guid>?>([restricted.Id]);

        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [visible.Id, added.Id] },
            preHidden,
            CancellationToken.None,
            checkAccess);

        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterId.Should().Be(restricted.Id);
        saved.PrinterIds.Should().Equal(restricted.Id, visible.Id, added.Id);
        CameraPrinter restrictedLink = await _db.Set<CameraPrinter>().AsNoTracking()
            .SingleAsync(link => link.CameraId == camera.Id && link.PrinterId == restricted.Id);
        restrictedLink.SortOrder.Should().Be(5);
        restrictedLink.IsPrimary.Should().BeTrue();
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(restricted.Id, visible.Id, added.Id);
    }

    [Theory]
    [InlineData(true, -1, 0)]
    [InlineData(false, -1, 0)]
    [InlineData(true, -101, -10)]
    [InlineData(false, int.MinValue, int.MinValue + 1)]
    public async Task UpdateAsync_VisibleBeforeRestrictedRank_PreservesOrderOnAppend(
        bool restrictedWasPreHidden, int visibleRank, int restrictedRank)
    {
        Printer visible = await AddPrinterAsync("prusa");
        Printer restricted = await AddPrinterAsync("bambu");
        Printer added = await AddPrinterAsync("voron");
        Camera camera = await AddCameraAsync(RtspUrl, visible);
        camera.PrinterLinks.Single().SortOrder = visibleRank;
        camera.LinkToPrinter(restricted.Id, isPrimary: false, sortOrder: restrictedRank);
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);

        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [visible.Id, added.Id], IsPrimary = true },
            restrictedWasPreHidden ? [restricted.Id] : [],
            CancellationToken.None,
            restrictedWasPreHidden ? null : (_, _) => Task.FromResult<IReadOnlyCollection<Guid>?>([restricted.Id]));

        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterId.Should().Be(visible.Id);
        saved.PrinterIds.Should().Equal(visible.Id, restricted.Id, added.Id);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(visible.Id, restricted.Id, added.Id);
        CameraPrinter fixedLink = await _db.Set<CameraPrinter>().AsNoTracking()
            .SingleAsync(link => link.CameraId == camera.Id && link.PrinterId == restricted.Id);
        fixedLink.SortOrder.Should().Be(restrictedRank);
        fixedLink.IsPrimary.Should().BeFalse();
    }

    [Fact]
    public async Task UpdateAsync_ReselectingRepresentative_PreservesSparseRanksAndCameraOrder()
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer b = await AddPrinterAsync("voron");
        Camera other = await AddCameraAsync(RtspUrl, a);
        other.PrinterLinks.Single().SortOrder = 1;
        Camera camera = await AddCameraAsync(RtspUrl, a, b);
        CameraPrinter first = camera.PrinterLinks.Single(l => l.PrinterId == a.Id);
        first.IsPrimary = false;
        first.SortOrder = 2;
        camera.PrinterLinks.Single(l => l.PrinterId == b.Id).SortOrder = 3;
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);

        await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [a.Id, b.Id], RepresentativePrinterId = a.Id }, CancellationToken.None);

        (await _db.Set<CameraPrinter>().AsNoTracking().Where(l => l.PrinterId == a.Id)
            .OrderBy(l => l.SortOrder).Select(l => l.CameraId).ToListAsync()).Should().Equal(other.Id, camera.Id);
        (await _db.Set<CameraPrinter>().AsNoTracking().Where(l => l.CameraId == camera.Id)
            .OrderBy(l => l.SortOrder).Select(l => l.SortOrder).ToListAsync()).Should().Equal(2, 3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_AppendingPrinter_PreservesFallbackAndNextPrimary(bool hasRestrictedNeighbor)
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer b = await AddPrinterAsync("voron");
        Printer hidden = await AddPrinterAsync("bambu");
        Printer added = await AddPrinterAsync("snapmaker");
        Camera primary = await AddCameraAsync(RtspUrl, a);
        primary.IsEnabled = false;
        Camera peer = await AddCameraAsync(RtspUrl);
        peer.SnapshotUrl = "http://peer.example/snapshot.jpg";
        peer.LinkToPrinter(a.Id, isPrimary: false, sortOrder: 1);
        Camera shared = await AddCameraAsync(RtspUrl);
        shared.SnapshotUrl = "http://shared.example/snapshot.jpg";
        shared.LinkToPrinter(a.Id, isPrimary: false, sortOrder: 2);
        shared.LinkToPrinter(b.Id, isPrimary: true, sortOrder: 8);
        if (hasRestrictedNeighbor)
        {
            shared.LinkToPrinter(hidden.Id, isPrimary: false, sortOrder: 4);
        }

        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(shared.Id);
        await AssertFallbackAsync();

        CameraDto? saved = await pending.UpdateAsync(shared.Id,
            new UpdateCameraDto { OriginalPrinterIds = [a.Id, b.Id], PrinterIds = [a.Id, b.Id, added.Id] },
            hasRestrictedNeighbor ? [hidden.Id] : [], CancellationToken.None);

        using var assertions = new FluentAssertions.Execution.AssertionScope();
        Guid[] expected = hasRestrictedNeighbor ? [a.Id, hidden.Id, b.Id, added.Id] : [a.Id, b.Id, added.Id];
        saved!.PrinterIds.Should().Equal(expected);
        (await OrderedPrinterIdsAsync(shared.Id)).Should().Equal(expected);
        await AssertFallbackAsync();
        await pending.UnlinkFromPrinterAsync(primary.Id, a.Id, CancellationToken.None);
        (await _db.Set<CameraPrinter>().AsNoTracking().SingleAsync(l => l.PrinterId == a.Id && l.IsPrimary))
            .CameraId.Should().Be(peer.Id);

        async Task AssertFallbackAsync()
        {
            await using var reader = new AppDbContext(_options);
            List<Camera> cameras = await new EfCameraRepository(reader).GetByPrinterIdAsync(a.Id, CancellationToken.None);
            IReadOnlyList<Camera> ordered = PrinterCameraSelector.OrderCamerasForPrinter(cameras, a.Id);
            ordered.Select(c => c.Id).Should().Equal(primary.Id, peer.Id, shared.Id);
            ordered.First(c => c.IsEnabled).Id.Should().Be(peer.Id);
            Printer printer = await reader.Printers.Include(p => p.CameraLinks).ThenInclude(l => l.Camera)
                .SingleAsync(p => p.Id == a.Id);
            PrintFailureMonitorService.SelectDetectionCamera(printer).Camera!.Id.Should().Be(peer.Id);
            Camera persisted = cameras.Single(c => c.Id == shared.Id);
            persisted.PrinterLinks.Single(l => l.PrinterId == a.Id).SortOrder.Should().Be(2);
            persisted.PrinterLinks.Single(l => l.PrinterId == b.Id).SortOrder.Should().Be(8);
            if (hasRestrictedNeighbor)
            {
                CameraPrinter fixedLink = persisted.PrinterLinks.Single(l => l.PrinterId == hidden.Id);
                fixedLink.SortOrder.Should().Be(4);
                fixedLink.IsPrimary.Should().BeFalse();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateAsync_RemovingAndAppendingAfterConcurrentInsertion_KeepsUnmovedRanks(bool reselect)
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer b = await AddPrinterAsync("voron");
        Printer concurrent = await AddPrinterAsync("bambu");
        Printer hidden = await AddPrinterAsync("creality");
        Printer added = await AddPrinterAsync("snapmaker");
        Camera camera = await AddCameraAsync(RtspUrl);
        camera.LinkToPrinter(concurrent.Id, isPrimary: false, sortOrder: -2);
        camera.LinkToPrinter(a.Id, isPrimary: true, sortOrder: 2);
        camera.LinkToPrinter(hidden.Id, isPrimary: false, sortOrder: 4);
        camera.LinkToPrinter(b.Id, isPrimary: true, sortOrder: 8);
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);

        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            OriginalPrinterIds = [a.Id, b.Id],
            PrinterIds = [a.Id, added.Id],
            RepresentativePrinterId = reselect ? a.Id : null
        }, [hidden.Id], CancellationToken.None);

        Guid[] expected = reselect ? [a.Id, concurrent.Id, hidden.Id, added.Id] : [concurrent.Id, a.Id, hidden.Id, added.Id];
        saved!.PrinterIds.Should().Equal(expected);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(expected);
        var links = await _db.Set<CameraPrinter>().AsNoTracking().Where(l => l.CameraId == camera.Id)
            .ToDictionaryAsync(l => l.PrinterId);
        links[concurrent.Id].SortOrder.Should().Be(-2);
        links[concurrent.Id].IsPrimary.Should().BeFalse();
        links[hidden.Id].SortOrder.Should().Be(4);
        if (!reselect)
        {
            links[a.Id].SortOrder.Should().Be(2);
        }
    }

    [Fact]
    public async Task UpdateAsync_MovingOneLinkPastSeveralSparseRanks_OnlyChangesMovedLink()
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer b = await AddPrinterAsync("voron");
        Printer c = await AddPrinterAsync("bambu");
        Printer d = await AddPrinterAsync("snapmaker");
        Camera camera = await AddCameraAsync(RtspUrl);
        camera.LinkToPrinter(a.Id, isPrimary: true, sortOrder: 2);
        camera.LinkToPrinter(b.Id, isPrimary: true, sortOrder: 6);
        camera.LinkToPrinter(c.Id, isPrimary: true, sortOrder: 8);
        camera.LinkToPrinter(d.Id, isPrimary: true, sortOrder: 12);
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);

        await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [b.Id, c.Id, a.Id, d.Id] }, CancellationToken.None);

        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(b.Id, c.Id, a.Id, d.Id);
        var ranks = await _db.Set<CameraPrinter>().AsNoTracking().Where(l => l.CameraId == camera.Id)
            .ToDictionaryAsync(l => l.PrinterId, l => l.SortOrder);
        ranks[b.Id].Should().Be(6);
        ranks[c.Id].Should().Be(8);
        ranks[d.Id].Should().Be(12);
    }

    [Fact]
    public async Task UpdateAsync_InsertingIntoTightGap_KeepsGuidCompatibleTiesAndRestrictedRanks()
    {
        Printer[] printers = [await AddPrinterAsync("prusa"), await AddPrinterAsync("voron"),
            await AddPrinterAsync("bambu"), await AddPrinterAsync("snapmaker")];
        Printer[] sorted = printers.OrderBy(p => p.Id).ToArray();
        Printer a = sorted[0];
        Printer hidden = sorted[1];
        Printer b = sorted[2];
        Printer added = sorted[3];
        Camera camera = await AddCameraAsync(RtspUrl);
        camera.LinkToPrinter(a.Id, isPrimary: true, sortOrder: 0);
        camera.LinkToPrinter(hidden.Id, isPrimary: false, sortOrder: 0);
        camera.LinkToPrinter(b.Id, isPrimary: true, sortOrder: 1);
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);

        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [a.Id, added.Id, b.Id] }, [hidden.Id], CancellationToken.None);

        saved!.PrinterIds.Should().Equal(a.Id, hidden.Id, added.Id, b.Id);
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(a.Id, hidden.Id, added.Id, b.Id);
        (await _db.Set<CameraPrinter>().AsNoTracking().Where(l => l.CameraId == camera.Id)
            .OrderBy(l => l.SortOrder).Select(l => l.SortOrder).ToListAsync()).Should().Equal(0, 0, 0, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_AppendAtMaximumVisibleRank_ShiftsOnlyWhenTieCannotFit(bool legalTie)
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer first = await AddPrinterAsync("voron");
        Printer second = await AddPrinterAsync("bambu");
        Printer b = (first.Id.CompareTo(second.Id) < 0) == legalTie ? first : second;
        Printer added = b == first ? second : first;
        Camera camera = await AddCameraAsync(RtspUrl);
        camera.LinkToPrinter(a.Id, isPrimary: true, sortOrder: 7);
        camera.LinkToPrinter(b.Id, isPrimary: true, sortOrder: int.MaxValue);
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);

        await pending.UpdateAsync(camera.Id, new UpdateCameraDto { PrinterIds = [a.Id, b.Id, added.Id] }, CancellationToken.None);

        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(a.Id, b.Id, added.Id);
        var ranks = await _db.Set<CameraPrinter>().AsNoTracking().Where(l => l.CameraId == camera.Id)
            .ToDictionaryAsync(l => l.PrinterId, l => l.SortOrder);
        ranks[a.Id].Should().Be(7);
        ranks[b.Id].Should().Be(legalTie ? int.MaxValue : int.MaxValue - 1);
        ranks[added.Id].Should().Be(int.MaxValue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_PrependBeforeRestrictedLinks_CountsOnlySurvivingNeighbors(bool preHidden)
    {
        Printer a = await AddPrinterAsync("prusa");
        Printer hidden = await AddPrinterAsync("bambu");
        Printer second = await AddPrinterAsync("snapmaker");
        Printer added = await AddPrinterAsync("voron");
        Camera camera = await AddCameraAsync(RtspUrl, a);
        camera.LinkToPrinter(hidden.Id, isPrimary: false, sortOrder: 1);
        camera.LinkToPrinter(second.Id, isPrimary: true, sortOrder: 10);
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        Guid[] restricted = [hidden.Id, second.Id];

        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [added.Id, a.Id], RepresentativePrinterId = added.Id },
            preHidden ? restricted : [], CancellationToken.None,
            preHidden ? null : (_, _) => Task.FromResult<IReadOnlyCollection<Guid>?>(restricted));

        saved!.PrinterIds.Should().Equal(added.Id, a.Id, hidden.Id, second.Id);
        (await _db.Set<CameraPrinter>().AsNoTracking().Where(l => l.CameraId == camera.Id)
            .OrderBy(l => l.SortOrder).Select(l => new { l.PrinterId, l.SortOrder, l.IsPrimary }).ToListAsync())
            .Should().Equal(new { PrinterId = added.Id, SortOrder = -1, IsPrimary = true },
                new { PrinterId = a.Id, SortOrder = 0, IsPrimary = true },
                new { PrinterId = hidden.Id, SortOrder = 1, IsPrimary = false },
                new { PrinterId = second.Id, SortOrder = 10, IsPrimary = true });
    }

    [Fact]
    public async Task UpdateAsync_PrependAtMinimumRank_RejectsInvertedTieBeforeStaging()
    {
        Printer[] printers = [await AddPrinterAsync("prusa"), await AddPrinterAsync("bambu"), await AddPrinterAsync("voron")];
        Printer[] sorted = printers.OrderBy(p => p.Id).ToArray();
        Printer a = sorted[0];
        Printer added = sorted[1];
        Printer hidden = sorted[2];
        Camera camera = await AddCameraAsync(RtspUrl, a);
        camera.PrinterLinks.Single().SortOrder = int.MinValue;
        camera.LinkToPrinter(hidden.Id, isPrimary: false, sortOrder: int.MinValue);
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);

        Func<Task> save = () => pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { Name = "Changed", PrinterIds = [added.Id, a.Id], RepresentativePrinterId = added.Id },
            [hidden.Id], CancellationToken.None);

        await save.Should().ThrowAsync<CameraPrinterOrderConflictException>();
        _otherContexts[^1].ChangeTracker.HasChanges().Should().BeFalse();
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(a.Id, hidden.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_LeaderMoveThatCannotFitBetweenHiddenLinks_RejectsBeforeStaging(bool chosen)
    {
        // H1 leads and stays first; moving only L puts L and S between ranks 0 and 2. With L > S no tie fits, and
        // moving S past H2 would reorder a link the caller didn't move.
        List<Printer> created = [];
        for (int i = 0; i < 4; i++)
        {
            created.Add(await AddPrinterAsync($"printer-{i}"));
        }

        Printer[] sorted = [.. created.OrderBy(p => p.Id)];
        (Printer h2, Printer s, Printer l, Printer h1) = (sorted[0], sorted[1], sorted[2], sorted[3]);
        Camera camera = await AddCameraAsync(RtspUrl, h1, s, h2, l);
        camera.PrinterLinks.Single(link => link.PrinterId == h1.Id).IsPrimary = false;
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);

        Func<Task> save = () => pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { PrinterIds = [l.Id, s.Id], RepresentativePrinterId = chosen ? l.Id : null },
            [h1.Id, h2.Id], CancellationToken.None);

        await save.Should().ThrowAsync<CameraPrinterOrderConflictException>();
        _otherContexts[^1].ChangeTracker.HasChanges().Should().BeFalse();
        (await _db.Set<CameraPrinter>().AsNoTracking().Where(link => link.CameraId == camera.Id)
            .OrderBy(link => link.SortOrder).Select(link => new { link.PrinterId, link.SortOrder, link.IsPrimary }).ToListAsync())
            .Should().Equal(new { PrinterId = h1.Id, SortOrder = 0, IsPrimary = false },
                new { PrinterId = s.Id, SortOrder = 1, IsPrimary = true },
                new { PrinterId = h2.Id, SortOrder = 2, IsPrimary = true },
                new { PrinterId = l.Id, SortOrder = 3, IsPrimary = true });
    }

    [Theory]
    [InlineData("A-99 H-10 B1 G100", "BA", true, "BAHG", 'A', -50, false)]
    [InlineData("A-99 H-10 B1 G100", "BA", true, "BAHG", 'A', -50, true)]
    [InlineData("A-99 H-10 B1 C50 G100 D150", "DCAB", true, "DCHABG", 'B', 5, false)]
    [InlineData("A-99 H-10 B1 C50 G100 D150", "DCAB", true, "DCHABG", 'B', 5, true)]
    [InlineData("A-99 H-10 B1 C50 G100 D150", "ACDB", false, "AHCDGB", 'C', 60, false)]
    [InlineData("A-99 H-10 B1 C50 G100 D150", "ACDB", false, "AHCDGB", 'C', 60, true)]
    public async Task UpdateAsync_MoveAcrossTwoRestrictedLinks_KeepsBothFixedSlots(
        string current, string sent, bool chosen, string expected, char watched, int peerRank, bool promote)
    {
        // H and G are hidden. Choosing a representative moves only that printer; a real reorder keeps each hidden
        // link after as many of the other surviving links as preceded it.
        Dictionary<char, Printer> printers = [];
        foreach (char name in "ABCDGH")
        {
            printers[name] = await AddPrinterAsync($"printer-{name}");
        }

        Camera primary = await AddCameraAsync(RtspUrl, printers[watched]);
        primary.IsEnabled = false;
        Camera peer = await AddCameraAsync(RtspUrl);
        peer.SnapshotUrl = "http://peer.example/snapshot.jpg";
        peer.LinkToPrinter(printers[watched].Id, isPrimary: false, sortOrder: peerRank);
        Camera camera = await AddCameraAsync(RtspUrl);
        (char Name, int Rank)[] links = [.. current.Split(' ').Select(l => (l[0], int.Parse(l[1..], CultureInfo.InvariantCulture)))];
        foreach ((char name, int rank) in links)
        {
            camera.LinkToPrinter(printers[name].Id, isPrimary: name == 'G', sortOrder: rank);
        }

        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);

        // Without originalPrinterIds the server's first read is the opening order. IsPrimary doesn't order links.
        CameraDto? saved = await pending.UpdateAsync(camera.Id, new UpdateCameraDto
        {
            PrinterIds = [.. sent.Select(n => printers[n].Id)],
            RepresentativePrinterId = chosen ? printers[sent[0]].Id : null,
            IsPrimary = promote,
        }, [printers['H'].Id, printers['G'].Id], CancellationToken.None);

        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterIds.Should().Equal(expected.Select(n => printers[n].Id));
        (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(expected.Select(n => printers[n].Id));
        (await _db.Set<CameraPrinter>().AsNoTracking()
            .Where(l => l.CameraId == camera.Id && (l.PrinterId == printers['H'].Id || l.PrinterId == printers['G'].Id))
            .OrderBy(l => l.SortOrder).Select(l => new { l.PrinterId, l.SortOrder, l.IsPrimary }).ToListAsync())
            .Should().Equal(new { PrinterId = printers['H'].Id, SortOrder = -10, IsPrimary = false },
                new { PrinterId = printers['G'].Id, SortOrder = 100, IsPrimary = true });

        // The watched printer keeps its place relative to both hidden links, so its rank stays.
        (await RanksAsync(camera.Id))[printers[watched].Id].Should().Be(links.Single(l => l.Name == watched).Rank);
        await using var reader = new AppDbContext(_options);
        List<Camera> cameras = await new EfCameraRepository(reader).GetByPrinterIdAsync(printers[watched].Id, CancellationToken.None);
        cameras.Single(c => c.Id == camera.Id).PrinterLinks.Single(l => l.PrinterId == printers[watched].Id).IsPrimary
            .Should().Be(promote);
        cameras.Single(c => c.Id == primary.Id).PrinterLinks.Single().IsPrimary.Should().Be(!promote);
        IReadOnlyList<Camera> ordered = PrinterCameraSelector.OrderCamerasForPrinter(cameras, printers[watched].Id);
        if (promote)
        {
            // Promotion puts the camera first by IsPrimary, which says nothing about its rank.
            ordered[0].Id.Should().Be(camera.Id);
        }
        else
        {
            // Still non-primary behind the disabled primary, so only its kept rank puts it ahead of the peer.
            ordered.Select(c => c.Id).Should().Equal(primary.Id, camera.Id, peer.Id);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_RestrictedAtMaximumRank_OnlyAllowsOrderPreservingTie(bool canAppend)
    {
        Printer visible = await AddPrinterAsync("prusa");
        Printer removed = await AddPrinterAsync("snapmaker");
        Printer first = await AddPrinterAsync("bambu");
        Printer second = await AddPrinterAsync("voron");
        bool firstHasLowerId = first.Id.CompareTo(second.Id) < 0;
        Printer restricted = firstHasLowerId == canAppend ? first : second;
        Printer added = firstHasLowerId == canAppend ? second : first;
        Camera camera = await AddCameraAsync(RtspUrl, visible, removed);
        camera.LinkToPrinter(restricted.Id, isPrimary: true, sortOrder: int.MaxValue);
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);

        Task<CameraDto?> SaveAsync() => pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { Name = "Renamed", PrinterIds = [visible.Id, added.Id] },
            [restricted.Id], CancellationToken.None);

        if (canAppend)
        {
            CameraDto? saved = await SaveAsync();
            saved!.PrinterIds.Should().Equal(visible.Id, restricted.Id, added.Id);
            (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(visible.Id, restricted.Id, added.Id);
        }
        else
        {
            Func<Task> act = SaveAsync;
            await act.Should().ThrowAsync<CameraPrinterOrderConflictException>();
            _otherContexts[^1].ChangeTracker.HasChanges().Should().BeFalse();
            (await OrderedPrinterIdsAsync(camera.Id)).Should().Equal(visible.Id, removed.Id, restricted.Id);
        }

        CameraPrinter fixedLink = await _db.Set<CameraPrinter>().AsNoTracking()
            .SingleAsync(link => link.CameraId == camera.Id && link.PrinterId == restricted.Id);
        fixedLink.SortOrder.Should().Be(int.MaxValue);
        fixedLink.IsPrimary.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_ResultLinkedOnlyToRestrictedPrinters_RejectsWithoutStagingChanges(bool restrictedWasPreHidden)
    {
        Printer visible = await AddPrinterAsync("prusa");
        Printer restricted = await AddPrinterAsync("bambu");
        Camera replacement = await AddCameraAsync(RtspUrl, visible);
        replacement.PrinterLinks.Single().IsPrimary = false;
        Camera camera = await AddCameraAsync(RtspUrl, visible, restricted);
        camera.Source = CameraSource.Moonraker;
        await _db.SaveChangesAsync();
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        AppDbContext pendingContext = _otherContexts[^1];
        IReadOnlyCollection<Guid> preHidden = restrictedWasPreHidden ? [restricted.Id] : [];
        CameraUpdateAccessCheck? checkAccess = restrictedWasPreHidden
            ? null
            : (_, _) => Task.FromResult<IReadOnlyCollection<Guid>?>([restricted.Id]);

        Func<Task> act = () => pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { Name = "Renamed", PrinterIds = [] },
            preHidden,
            CancellationToken.None,
            checkAccess);

        await act.Should().ThrowAsync<CameraPrinterAccessRequiredException>();
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        pendingContext.ChangeTracker.HasChanges().Should().BeFalse();
        await pendingContext.SaveChangesAsync();
        (await _db.Cameras.AsNoTracking().SingleAsync(c => c.Id == camera.Id)).Name.Should().Be("Existing camera");
        (await _db.Set<CameraPrinter>().AsNoTracking().Where(link => link.CameraId == camera.Id)
            .OrderBy(link => link.SortOrder)
            .Select(link => new { link.PrinterId, link.IsPrimary }).ToListAsync())
            .Should().Equal(new { PrinterId = visible.Id, IsPrimary = true }, new { PrinterId = restricted.Id, IsPrimary = true });
        (await _db.Set<CameraPrinter>().AsNoTracking().SingleAsync(link => link.CameraId == replacement.Id))
            .IsPrimary.Should().BeFalse();
        (await _db.DismissedPrinterCameras.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateAsync_RestrictedLinkVisibleAtWriteTime_KeepsItAndAllowsResult(bool visibleAtWrite)
    {
        Printer visible = await AddPrinterAsync("prusa");
        Printer restricted = await AddPrinterAsync("bambu");
        Camera camera = await AddCameraAsync(RtspUrl, visible, restricted);
        CameraPrinter before = await _db.Set<CameraPrinter>().AsNoTracking()
            .SingleAsync(link => link.CameraId == camera.Id && link.PrinterId == restricted.Id);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        IReadOnlyCollection<Guid> hiddenAtWrite = visibleAtWrite ? [] : [restricted.Id];

        // The editor opened without the restricted printer and unlinks the only printer it showed.
        Func<Task<CameraDto?>> act = () => pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { Name = "Renamed", OriginalPrinterIds = [visible.Id], PrinterIds = [] },
            [restricted.Id],
            CancellationToken.None,
            (_, _) => Task.FromResult<IReadOnlyCollection<Guid>?>(hiddenAtWrite));

        if (!visibleAtWrite)
        {
            await act.Should().ThrowAsync<CameraPrinterAccessRequiredException>();
            (await PersistedPrinterIdsAsync(camera.Id)).Should().BeEquivalentTo([visible.Id, restricted.Id]);
            return;
        }

        CameraDto? saved = await act();
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.PrinterIds.Should().Equal(restricted.Id);
        CameraPrinter after = await _db.Set<CameraPrinter>().AsNoTracking().SingleAsync(link => link.CameraId == camera.Id);
        after.PrinterId.Should().Be(restricted.Id);
        after.SortOrder.Should().Be(before.SortOrder);
        after.IsPrimary.Should().Be(before.IsPrimary);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateAsync_RemovingLastShownLink_AllowsStandaloneOrConcurrentVisibleResult(bool concurrentVisible)
    {
        Printer visible = await AddPrinterAsync("prusa");
        Printer restricted = await AddPrinterAsync("bambu");
        Printer added = await AddPrinterAsync("voron");
        Camera camera = concurrentVisible
            ? await AddCameraAsync(RtspUrl, visible, restricted)
            : await AddCameraAsync(RtspUrl, visible);
        CameraService pending = await PreloadInOtherContextAsync(camera.Id);
        IReadOnlyCollection<Guid> preHidden = concurrentVisible ? [restricted.Id] : [];
        if (concurrentVisible)
        {
            await CreateSut().LinkToPrinterAsync(camera.Id, added.Id, isPrimary: null, CancellationToken.None);
        }

        CameraDto? saved = await pending.UpdateAsync(camera.Id,
            new UpdateCameraDto { Name = "Renamed", PrinterIds = [] },
            preHidden,
            CancellationToken.None,
            (_, _) => Task.FromResult<IReadOnlyCollection<Guid>?>(preHidden));

        using var assertions = new FluentAssertions.Execution.AssertionScope();
        saved!.Name.Should().Be("Renamed");
        Guid[] expected = concurrentVisible ? [restricted.Id, added.Id] : [];
        saved.PrinterIds.Should().BeEquivalentTo(expected);
        (await PersistedPrinterIdsAsync(camera.Id)).Should().BeEquivalentTo(expected);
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
        var printers = new Mock<IPrintersService>();
        printers.Setup(p => p.FindByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, CancellationToken>((id, ct) => db.Printers.SingleOrDefaultAsync(p => p.Id == id, ct));
        return new CameraService(
            unitOfWork.Object,
            db,
            logger ?? NullLogger<CameraService>.Instance,
            printers.Object,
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

    private async Task<Camera> AddCameraAsync(string streamUrl, params Printer[] printers)
    {
        var camera = new Camera
        {
            Id = Guid.NewGuid(),
            Name = "Existing camera",
            StreamUrl = streamUrl,
            Source = CameraSource.Standalone,
            IsEnabled = true,
        };
        for (int i = 0; i < printers.Length; i++)
        {
            camera.LinkToPrinter(printers[i].Id, isPrimary: true, sortOrder: i);
        }

        _db.Cameras.Add(camera);
        await _db.SaveChangesAsync();
        return camera;
    }

    private async Task<Printer> AddPrinterAsync(string name)
    {
        var printer = new Printer { Id = Guid.NewGuid(), Name = name, ServerUrl = $"http://{name}.local", IsEnabled = true };
        _db.Printers.Add(printer);
        await _db.SaveChangesAsync();
        return printer;
    }

    /// <summary>Loads the camera in another context, as the controller's access check does before the write gate.</summary>
    private async Task<CameraService> PreloadInOtherContextAsync(Guid cameraId)
    {
        var other = new AppDbContext(_options);
        _otherContexts.Add(other);
        CameraService pending = CreateSut(context: other);
        (await pending.FindByIdAsync(cameraId, CancellationToken.None)).Should().NotBeNull();
        return pending;
    }

    private Task<List<Guid>> PersistedPrinterIdsAsync(Guid cameraId) =>
        _db.Set<CameraPrinter>().AsNoTracking().Where(l => l.CameraId == cameraId).Select(l => l.PrinterId).ToListAsync();

    private Task<List<Guid>> OrderedPrinterIdsAsync(Guid cameraId) =>
        _db.Set<CameraPrinter>().AsNoTracking().Where(l => l.CameraId == cameraId)
            .OrderBy(l => l.SortOrder).ThenBy(l => l.PrinterId).Select(l => l.PrinterId).ToListAsync();

    private Task<Dictionary<Guid, int>> RanksAsync(Guid cameraId) =>
        _db.Set<CameraPrinter>().AsNoTracking().Where(l => l.CameraId == cameraId)
            .ToDictionaryAsync(l => l.PrinterId, l => l.SortOrder);
}
