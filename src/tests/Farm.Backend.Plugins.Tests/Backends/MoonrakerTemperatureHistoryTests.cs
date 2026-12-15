using System.Net;
using System.Text;
using Farm.Backend.Plugin.Moonraker;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Backend.Plugins.Tests.Backends;

/// <summary>Moonraker's temperature store becomes right-aligned stored history without inventing readings.</summary>
public sealed class MoonrakerTemperatureHistoryTests
{
    private const string BaseUrl = "http://history-fixture.invalid:7125";
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 19, 30, 0, TimeSpan.Zero);

    private const string Store = """
        {"result":{
          "extruder":{"temperatures":[24.5,25.0,26.25],"targets":[0,215,215],"powers":[0,1,1]},
          "extruder1":{"temperatures":[30,31,32],"targets":[0,0,0]},
          "heater_bed":{"temperatures":[22,23,null],"targets":[60,60,60]},
          "temperature_sensor chamber":{"temperatures":[28.1,28.2,28.3]},
          "heater_generic chamber_heater":{"temperatures":[27,27,27],"targets":[0,0,0]},
          "temperature_sensor mcu_temp":{"temperatures":[40,41,42]},
          "temperature_fan exhaust":{"temperatures":[35,35,35],"targets":[40,40,40],"speeds":[0.4,0.4,0.4]},
          "heater_generic bad name!":{"temperatures":[1,2,3]},
          "temperature_sensor lonely_chamber":{"temperatures":[null,null]}
        }}
        """;

    private static MoonrakerClient CreateClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler), NullLogger<MoonrakerClient>.Instance, new BackendTimeoutSettings(),
            timeProvider: new FixedTimeProvider(Now));

    [Fact]
    public async Task GetTemperatureHistoryAsync_PlotsOnlyNozzleBedAndChamber_RightAlignedOnRetrievalTime()
    {
        using var handler = new StoreHandler(HttpStatusCode.OK, Store);

        PrinterTemperatureHistoryDto history = await CreateClient(handler)
            .GetTemperatureHistoryAsync(BaseUrl, PrinterCredential.FromApiKey("fixture-key"));

        history.LatestSampleAtUtc.Should().Be(Now.UtcDateTime);
        history.SampleIntervalMilliseconds.Should().Be(1_000);
        history.Series.Select(series => (series.SensorId, series.Kind)).Should().Equal(
            ("extruder", PrinterSensorKind.Nozzle),
            ("extruder1", PrinterSensorKind.Nozzle),
            ("heater_bed", PrinterSensorKind.Bed),
            ("temperature_sensor chamber", PrinterSensorKind.Chamber),
            ("heater_generic chamber_heater", PrinterSensorKind.Chamber));
        handler.Requests.Should().Equal("GET /server/temperature_store");
        handler.ApiKeys.Should().Equal("fixture-key");
    }

    [Fact]
    public async Task GetTemperatureHistoryAsync_KeepsRecordedGapsAndTargets_AndDropsTargetsThatWereNeverReported()
    {
        using var handler = new StoreHandler(HttpStatusCode.OK, Store);

        PrinterTemperatureHistoryDto history = await CreateClient(handler).GetTemperatureHistoryAsync(BaseUrl, null);

        PrinterTemperatureHistorySeriesDto Series(string id) => history.Series.Single(series => series.SensorId == id);
        Series("extruder").Temperatures.Should().Equal(24.5, 25.0, 26.25);
        Series("extruder").Targets.Should().Equal(0d, 215d, 215d);
        Series("extruder").DisplayName.Should().Be("Extruder");
        Series("extruder1").DisplayName.Should().Be("Extruder 1");
        Series("heater_bed").Temperatures.Should().Equal(22d, 23d, null);
        Series("temperature_sensor chamber").Targets.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{"result":{}}""")]
    [InlineData("""{"result":{"extruder":{"temperatures":[null,null]}}}""")]
    [InlineData("""{"result":{"extruder":{"targets":[200]}}}""")]
    [InlineData("""{"result":[1,2]}""")]
    [InlineData("""{"error":"nope"}""")]
    [InlineData("[]")]
    public async Task GetTemperatureHistoryAsync_NothingUsable_IsEmptyNotInvented(string body)
    {
        using var handler = new StoreHandler(HttpStatusCode.OK, body);

        PrinterTemperatureHistoryDto history = await CreateClient(handler).GetTemperatureHistoryAsync(BaseUrl, null);

        history.Should().BeSameAs(PrinterTemperatureHistoryDto.Empty);
        history.Series.Should().BeEmpty();
    }

    [Fact]
    public async Task GetTemperatureHistoryAsync_MismatchedTargetLengthIsIgnoredRatherThanMisaligned()
    {
        using var handler = new StoreHandler(
            HttpStatusCode.OK, """{"result":{"extruder":{"temperatures":[200,201,202],"targets":[210,210]}}}""");

        PrinterTemperatureHistoryDto history = await CreateClient(handler).GetTemperatureHistoryAsync(BaseUrl, null);

        history.Series.Single().Targets.Should().BeEmpty();
    }

    [Fact]
    public async Task GetTemperatureHistoryAsync_CapsAbsurdStoreSizesToTheNewestSamples()
    {
        string temperatures = string.Join(',', Enumerable.Range(0, 5_000));
        string payload = "{\"result\":{\"heater_bed\":{\"temperatures\":[" + temperatures + "]}}}";
        using var handler = new StoreHandler(HttpStatusCode.OK, payload);

        PrinterTemperatureHistoryDto history = await CreateClient(handler).GetTemperatureHistoryAsync(BaseUrl, null);

        history.Series.Single().Temperatures.Should().HaveCount(3_600);
        history.Series.Single().Temperatures[^1].Should().Be(4_999);
    }

    [Fact]
    public async Task GetTemperatureHistoryAsync_HttpFailureThrowsSoAnOutageIsNotMistakenForNoHistory()
    {
        using var handler = new StoreHandler(HttpStatusCode.ServiceUnavailable, "{}");
        MoonrakerClient client = CreateClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetTemperatureHistoryAsync(BaseUrl, null));
    }

    [Fact]
    public void MoonrakerClient_AdvertisesTemperatureHistory() =>
        typeof(ISupportsTemperatureHistory).IsAssignableFrom(typeof(MoonrakerClient)).Should().BeTrue();

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StoreHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        public List<string?> ApiKeys { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            if (request.Headers.TryGetValues("X-Api-Key", out IEnumerable<string>? keys))
            {
                ApiKeys.Add(keys.Single());
            }

            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
