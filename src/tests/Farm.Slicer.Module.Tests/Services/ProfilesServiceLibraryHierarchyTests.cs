using System.Net;
using System.Text;
using System.Text.Json;
using Farm.Infrastructure.PrinterCalibration;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Catalog;
using Farm.Infrastructure.Services.Gcode;
using Farm.Slicer.Module.Api.Hubs;
using Farm.Slicer.Module.Api.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Slicer.Module.Tests.Services;

public sealed class ProfilesServiceLibraryHierarchyTests
{
    [Fact]
    public async Task ListHierarchyAsync_UnboundProcess_AppearsOnlyForUnboundMachine()
    {
        Guid modelId = Guid.NewGuid();
        MachineProfile linkedMachine = new()
        {
            Id = Guid.NewGuid(),
            Name = "Linked",
            Manufacturer = "Test",
            PrinterModelId = modelId,
            Hash = "linked"
        };
        MachineProfile unboundMachine = new()
        {
            Id = Guid.NewGuid(),
            Name = "Unbound",
            Manufacturer = "Test",
            Hash = "unbound"
        };
        ProcessProfile unboundProcess = new()
        {
            Id = Guid.NewGuid(),
            Name = "Universal",
            Hash = "process"
        };
        Mock<IMachineProfileRepository> machines = new(MockBehavior.Strict);
        _ = machines.Setup(repository => repository.GetByEngineAsync(
                SlicerType.OrcaSlicer,
                true,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([linkedMachine, unboundMachine]);
        Mock<IProcessProfileRepository> processes = new(MockBehavior.Strict);
        _ = processes.Setup(repository => repository.GetByEngineAsync(
                SlicerType.OrcaSlicer,
                true,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([unboundProcess]);
        Mock<IFilamentProfileRepository> filaments = new(MockBehavior.Strict);
        _ = filaments.Setup(repository => repository.GetByEngineAsync(
                SlicerType.OrcaSlicer,
                true,
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        Mock<ICatalogService> catalog = new(MockBehavior.Loose);
        _ = catalog.Setup(service => service.GetManufacturersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<ManufacturerDto>)[], null));
        _ = catalog.Setup(service => service.GetModelByIdAsync(
                modelId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((PrinterModelDto?)null);
        ProfilesService service = new(
            Mock.Of<IProfilesRepository>(),
            NullLogger<ProfilesService>.Instance,
            processes.Object,
            machines.Object,
            filaments.Object,
            Mock.Of<IUnitOfWork>(),
            catalog.Object,
            Mock.Of<IProfileParsingService>(),
            Mock.Of<IHubContext<SlicerHub>>(),
            Mock.Of<ISlicersService>(),
            Mock.Of<IPrinterModelAliasService>());

        HierarchicalProfilesResponseDto result =
            await service.ListHierarchyAsync(null, null, ProfileViewer.Administrator, CancellationToken.None);

        result.ByHierarchy["Test"].Models[modelId.ToString()].ProcessProfiles.Should().BeEmpty();
        result.ByHierarchy["Test"].Models[unboundMachine.Id.ToString()].ProcessProfiles
            .Should().ContainSingle(profile => profile.Name == "Universal");
    }

    [Fact]
    public async Task GetCatalogAttributedWorkerHierarchyAsync_AliasedFamily_RekeysAndRewritesManufacturer()
    {
        Guid manufacturerId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();
        const string workerManufacturer = "PrintFarmer-1234567890abcdef";
        const string secondWorkerManufacturer = "PrintFarmer-fedcba0987654321";
        const string alias = "Micron Farm";
        const string secondAlias = "Micron Farm Two";
        AllProfilesResponseDto workerResponse = new()
        {
            ByHierarchy =
            {
                [workerManufacturer] = new ManufacturerProfilesDto
                {
                    Name = workerManufacturer,
                    Models =
                    {
                        [alias] = new PrinterModelProfilesDto
                        {
                            Name = alias,
                            ModelId = alias,
                            MachineProfiles =
                            [
                                new MachineProfileDto
                                {
                                    Name = "Micron Farm 0.4 nozzle",
                                    PrinterModel = alias,
                                    Manufacturer = workerManufacturer
                                }
                            ]
                        }
                    }
                },
                [secondWorkerManufacturer] = new ManufacturerProfilesDto
                {
                    Name = secondWorkerManufacturer,
                    Models =
                    {
                        [secondAlias] = new PrinterModelProfilesDto
                        {
                            Name = secondAlias,
                            ModelId = secondAlias,
                            MachineProfiles =
                            [
                                new MachineProfileDto
                                {
                                    Name = "Micron Farm Two 0.6 nozzle",
                                    PrinterModel = secondAlias,
                                    Manufacturer = secondWorkerManufacturer
                                }
                            ]
                        }
                    }
                }
            },
            MachineProfiles =
            {
                [workerManufacturer] =
                [
                    new MachineProfileDto
                    {
                        Name = "Micron Farm 0.4 nozzle",
                        PrinterModel = alias,
                        Manufacturer = workerManufacturer
                    }
                ]
            }
        };
        Mock<IPrinterModelAliasService> aliases = new(MockBehavior.Strict);
        _ = aliases.Setup(service => service.ListAliasesAsync(
                "OrcaSlicer",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new SlicerModelAliasEntry(alias, "OrcaSlicer", modelId),
                new SlicerModelAliasEntry(secondAlias, "OrcaSlicer", modelId)
            ]);
        Mock<ICatalogService> catalog = new(MockBehavior.Strict);
        _ = catalog.Setup(service => service.GetModelsAsync(
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((
                (IReadOnlyList<PrinterModelDto>)[new PrinterModelDto(modelId, "Micron 180", manufacturerId)],
                null));
        _ = catalog.Setup(service => service.GetManufacturersAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((
                (IReadOnlyList<ManufacturerDto>)[new ManufacturerDto(manufacturerId, "PrintersForAnts")],
                null));
        ProfilesService service = CreateService(aliases.Object, catalog.Object);
        using HttpClient httpClient = new(new JsonHandler(workerResponse));

        AllProfilesResponseDto? attributed =
            await service.GetCatalogAttributedWorkerHierarchyAsync(
                httpClient,
                "all",
                CancellationToken.None);
        AllProfilesResponseDto? raw =
            await service.GetWorkerProfilesHierarchyAsync(httpClient, CancellationToken.None);

        attributed.Should().NotBeNull();
        attributed!.ByHierarchy.Should().ContainKey("PrintersForAnts");
        ReferenceEquals(attributed.ByHierarchy.Comparer, StringComparer.OrdinalIgnoreCase)
            .Should().BeTrue();
        attributed.ByHierarchy.Should().NotContainKey(workerManufacturer);
        attributed.ByHierarchy["PrintersForAnts"].Models.Should().ContainKey(alias);
        attributed.ByHierarchy["PrintersForAnts"].Models.Should().ContainKey(secondAlias);
        attributed.ByHierarchy["PrintersForAnts"].Models.Should().HaveCount(2);
        attributed.ByHierarchy["PrintersForAnts"].Models[alias].MachineProfiles
            .Should().OnlyContain(profile => profile.Manufacturer == "PrintersForAnts");
        attributed.MachineProfiles.Should().ContainKey("PrintersForAnts");
        raw!.ByHierarchy.Should().ContainKey(workerManufacturer);
        raw.ByHierarchy.Should().NotContainKey("PrintersForAnts");
    }

    [Fact]
    public async Task GetCatalogAttributedWorkerHierarchyAsync_UnaliasedFamily_KeepsWorkerManufacturerAndWarns()
    {
        const string workerManufacturer = "PrintFarmer-1234567890abcdef";
        const string alias = "Unmapped Family";
        AllProfilesResponseDto workerResponse = new()
        {
            ByHierarchy =
            {
                [workerManufacturer] = new ManufacturerProfilesDto
                {
                    Name = workerManufacturer,
                    Models =
                    {
                        [alias] = new PrinterModelProfilesDto
                        {
                            Name = alias,
                            ModelId = alias
                        }
                    }
                }
            }
        };
        Mock<IPrinterModelAliasService> aliases = new(MockBehavior.Strict);
        _ = aliases.Setup(service => service.ListAliasesAsync(
                "OrcaSlicer",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        Mock<ICatalogService> catalog = new(MockBehavior.Strict);
        _ = catalog.Setup(service => service.GetModelsAsync(
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<PrinterModelDto>)[], null));
        _ = catalog.Setup(service => service.GetManufacturersAsync(
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<ManufacturerDto>)[], null));
        var logger = new RecordingLogger<ProfilesService>();
        ProfilesService service = CreateService(aliases.Object, catalog.Object, logger);
        using HttpClient httpClient = new(new JsonHandler(workerResponse));

        AllProfilesResponseDto? attributed =
            await service.GetCatalogAttributedWorkerHierarchyAsync(
                httpClient,
                "all",
                CancellationToken.None);

        attributed!.ByHierarchy.Should().ContainKey(workerManufacturer);
        logger.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains(alias, StringComparison.Ordinal)
            && entry.Message.Contains(workerManufacturer, StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetWorkerMachineModelsAsync_UsesRequestedVersionAndEscapedQuery()
    {
        ProfilesService service = CreateService(Mock.Of<IPrinterModelAliasService>(), Mock.Of<ICatalogService>());
        var handler = new MachineModelsHandler();
        using HttpClient client = new(handler);

        IReadOnlyList<MachineModelProfileDto> profiles = await service.GetWorkerMachineModelsAsync(
            client, "Qidi & Co", "X Plus", "2.4.2", CancellationToken.None);

        profiles.Should().ContainSingle().Which.Settings.Should().ContainKey("model_id");
        handler.RequestUri.Should().NotBeNull();
        handler.RequestUri!.Host.Should().Be("worker");
        handler.RequestUri.AbsolutePath.Should().Be("/api/profiles/machine-models");
        handler.RequestUri.Query.Should().Be("?manufacturer=Qidi%20%26%20Co&model=X%20Plus");
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.GetWorkerMachineModelsAsync(client, "Qidi", "X Plus", "2.4.1", CancellationToken.None));
    }

    [Theory]
    [InlineData("catalog")]
    [InlineData("all")]
    public async Task GetCatalogAttributedMachineSummaryAsync_MatchesFullAttributionMachineRows(string scope)
    {
        Guid manufacturerId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();
        const string workerManufacturer = "PrintFarmer-1234567890abcdef";
        const string alias = "Micron Farm";
        AllProfilesResponseDto workerResponse = new()
        {
            ByHierarchy =
            {
                [workerManufacturer] = new ManufacturerProfilesDto
                {
                    Name = workerManufacturer,
                    Models =
                    {
                        [alias] = new PrinterModelProfilesDto
                        {
                            Name = alias,
                            ModelId = alias,
                            MachineProfiles =
                            [
                                new MachineProfileDto { Name = "Micron Farm 0.4 nozzle", Manufacturer = workerManufacturer, NozzleDiameter = 0.4 },
                                new MachineProfileDto { Name = "Micron Farm 0.6 nozzle", Manufacturer = workerManufacturer, NozzleDiameter = 0.6 }
                            ],
                            FilamentProfiles = [new FilamentProfileDto { Name = "Generic PLA" }]
                        }
                    }
                },
                ["Uncatalogued"] = new ManufacturerProfilesDto
                {
                    Name = "Uncatalogued",
                    Models =
                    {
                        ["Mystery"] = new PrinterModelProfilesDto
                        {
                            Name = "Mystery",
                            ModelId = "Mystery",
                            MachineProfiles = [new MachineProfileDto { Name = "Mystery 0.4 nozzle", Manufacturer = "Uncatalogued" }]
                        }
                    }
                }
            }
        };
        ProfilesService service = CreateAttributionService(alias, modelId, manufacturerId, "PrintersForAnts");
        var handler = new ViewAwareHandler(workerResponse, honourView: true);
        using HttpClient httpClient = new(handler);

        AllProfilesResponseDto? full =
            await service.GetCatalogAttributedWorkerHierarchyAsync(httpClient, scope, CancellationToken.None);
        MachineSummaryHierarchyDto? summary =
            await service.GetCatalogAttributedMachineSummaryAsync(httpClient, scope, CancellationToken.None);

        handler.Queries.Should().Equal(string.Empty, "?view=machine-summary");
        summary.Should().NotBeNull();
        ReferenceEquals(summary!.ByHierarchy.Comparer, StringComparer.OrdinalIgnoreCase).Should().BeTrue();
        Rows(summary).Should().Equal(Rows(Project(full!)));
        summary.ByHierarchy.Should().ContainKey("PrintersForAnts");
        summary.ByHierarchy["PrintersForAnts"].Models[alias].MachineProfiles
            .Should().OnlyContain(machine => machine.Manufacturer == "PrintersForAnts");
        summary.ByHierarchy.ContainsKey("Uncatalogued").Should().Be(scope == "all");

        // A worker that predates the view parameter returns the full hierarchy; the summary must still match.
        using HttpClient legacyClient = new(new ViewAwareHandler(workerResponse, honourView: false));
        MachineSummaryHierarchyDto? legacySummary =
            await service.GetCatalogAttributedMachineSummaryAsync(legacyClient, scope, CancellationToken.None);
        Rows(legacySummary!).Should().Equal(Rows(summary));
    }

    [Fact]
    public async Task GetCatalogAttributedMachineSummaryAsync_WorkerError_ThrowsHttpRequestExceptionWithStatus()
    {
        ProfilesService service = CreateService(Mock.Of<IPrinterModelAliasService>(), Mock.Of<ICatalogService>());
        using HttpClient httpClient = new(new StatusHandler(HttpStatusCode.BadGateway));

        HttpRequestException exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.GetCatalogAttributedMachineSummaryAsync(httpClient, "all", CancellationToken.None));

        exception.StatusCode.Should().Be(HttpStatusCode.BadGateway);
    }

    private static ProfilesService CreateAttributionService(
        string alias,
        Guid modelId,
        Guid manufacturerId,
        string manufacturerName)
    {
        Mock<IPrinterModelAliasService> aliases = new(MockBehavior.Strict);
        _ = aliases.Setup(service => service.ListAliasesAsync("OrcaSlicer", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SlicerModelAliasEntry(alias, "OrcaSlicer", modelId)]);
        Mock<ICatalogService> catalog = new(MockBehavior.Strict);
        _ = catalog.Setup(service => service.GetModelsAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<PrinterModelDto>)[new PrinterModelDto(modelId, "Micron 180", manufacturerId)], null));
        _ = catalog.Setup(service => service.GetManufacturersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(((IReadOnlyList<ManufacturerDto>)[new ManufacturerDto(manufacturerId, manufacturerName)], null));
        return CreateService(aliases.Object, catalog.Object);
    }

    private static MachineSummaryHierarchyDto Project(AllProfilesResponseDto full)
    {
        MachineSummaryHierarchyDto summary = new();
        foreach ((string manufacturerKey, ManufacturerProfilesDto manufacturer) in full.ByHierarchy)
        {
            ManufacturerMachineSummaryDto projected = new() { Name = manufacturer.Name };
            foreach ((string modelKey, PrinterModelProfilesDto model) in manufacturer.Models)
            {
                projected.Models[modelKey] = new PrinterModelMachineSummaryDto
                {
                    Name = model.Name,
                    ModelId = model.ModelId,
                    MachineProfiles = model.MachineProfiles.Select(MachineProfileSummaryDto.From).ToList()
                };
            }

            summary.ByHierarchy[manufacturerKey] = projected;
        }

        return summary;
    }

    private static IEnumerable<string> Rows(MachineSummaryHierarchyDto summary) =>
        summary.ByHierarchy.SelectMany(manufacturer => manufacturer.Value.Models.SelectMany(model =>
            model.Value.MachineProfiles.Select(machine =>
                $"{manufacturer.Key}|{manufacturer.Value.Name}|{model.Key}|{model.Value.Name}|{model.Value.ModelId}|{machine.Name}|{machine.Manufacturer}|{machine.NozzleDiameter}")));

    private sealed class ViewAwareHandler(AllProfilesResponseDto full, bool honourView) : HttpMessageHandler
    {
        public List<string> Queries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string query = request.RequestUri!.Query;
            Queries.Add(query);
            string json = honourView && query.Contains("view=machine-summary", StringComparison.Ordinal)
                ? JsonSerializer.Serialize(Project(full))
                : JsonSerializer.Serialize(full);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class StatusHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("bad gateway") });
    }

    private static ProfilesService CreateService(
        IPrinterModelAliasService aliasService,
        ICatalogService catalogService,
        ILogger<ProfilesService>? logger = null)
    {
        Mock<ISlicersService> slicers = new(MockBehavior.Strict);
        _ = slicers.Setup(service => service.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new SlicerService
                {
                    Id = Guid.NewGuid(),
                    Name = "worker",
                    SlicerType = (int)SlicerType.OrcaSlicer,
                    Version = "2.4.2",
                    Host = "http://worker",
                    Status = "Online",
                    LastSeen = DateTime.UtcNow,
                    CapabilitiesJson =
                        $"[\"{CalibrationContractConstants.UpstreamSlicerCapability}\"]"
                }
            ]);

        return new ProfilesService(
            Mock.Of<IProfilesRepository>(),
            logger ?? NullLogger<ProfilesService>.Instance,
            Mock.Of<IProcessProfileRepository>(),
            Mock.Of<IMachineProfileRepository>(),
            Mock.Of<IFilamentProfileRepository>(),
            Mock.Of<IUnitOfWork>(),
            catalogService,
            Mock.Of<IProfileParsingService>(),
            Mock.Of<IHubContext<SlicerHub>>(),
            slicers.Object,
            aliasService);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull =>
            null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class JsonHandler(AllProfilesResponseDto response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(response),
                    Encoding.UTF8,
                    "application/json")
            });
    }

    private sealed class MachineModelsHandler : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """[{"name":"X Plus","manufacturer":"Qidi","settings":{"model_id":"QIDI_X"}}]""",
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }
}
