using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Services.Printers;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>
/// Maps the device state to backend-neutral sensors. Only the chamber is exposed (CORE One): its
/// reading and target, and a writable target when the device and caller accept
/// <c>core.command.set_chamber_target_temp</c> with its <c>chamber.target_temp</c> argument.
/// </summary>
internal static class PrusaConnectLocalSensors
{
    internal const string ChamberSensorId = "chamber";
    internal const string ChamberPath = "/temperature/chamber";
    internal const string ChamberTargetPath = "/temperature/chamber_target";
    internal const string ChamberTargetArgument = "chamber.target_temp";

    /// <summary>Lowest accepted chamber target (°C); zero turns chamber heating off.</summary>
    internal const int MinChamberTarget = 0;

    /// <summary>Highest accepted chamber target (°C), per the PCL v0.1.0-beta.4 argument schema.</summary>
    internal const int MaxChamberTarget = 80;

    /// <summary>
    /// Builds the device's complete sensor snapshot; empty when the device reports no chamber.
    /// </summary>
    /// <param name="state">The flat state map; null when offline.</param>
    /// <param name="capabilities">The device's resolved capability set.</param>
    /// <param name="callerVerbs">Verbs the caller may send; null when the server omits them.</param>
    /// <param name="observedAtUtc">When the state read was issued, dating the measured temperature.</param>
    /// <returns>The normalized sensor list.</returns>
    internal static IReadOnlyList<PrinterSensorDto> Build(
        IReadOnlyDictionary<string, JsonElement>? state,
        IEnumerable<string?>? capabilities,
        IEnumerable<string?>? callerVerbs,
        DateTime? observedAtUtc)
    {
        if (state is null)
        {
            return PrinterSensorNormalizer.Normalize([]);
        }

        double? temperature = PrusaConnectLocalStateMapper.GetDouble(state, ChamberPath);
        double? target = PrusaConnectLocalStateMapper.GetDouble(state, ChamberTargetPath);
        if (temperature is null && target is null)
        {
            return PrinterSensorNormalizer.Normalize([]);
        }

        List<PrinterSensorReadingDto> readings = [];
        if (temperature is { } t)
        {
            readings.Add(new(PrinterSensorQuantity.Temperature, PrinterSensorValue.FromNumber(t), PrinterSensorUnit.Celsius));
        }

        if (target is { } tt)
        {
            readings.Add(new(PrinterSensorQuantity.TargetTemperature, PrinterSensorValue.FromNumber(tt), PrinterSensorUnit.Celsius));
        }

        PrinterSensorDto chamber = new(ChamberSensorId, "Chamber", PrinterSensorKind.Chamber)
        {
            Readings = readings,
            Writable = CanSetChamberTarget(capabilities, callerVerbs)
                ? [new PrinterSensorWritableDto(
                    PrinterSensorQuantity.TargetTemperature,
                    MinChamberTarget,
                    MaxChamberTarget,
                    1,
                    PrinterSensorUnit.Celsius)]
                : [],
        };

        return PrinterSensorNormalizer.Normalize(PrinterSensorNormalizer.ObserveTemperatures([chamber], observedAtUtc));
    }

    /// <summary>Whether the chamber target may be set for this device and caller.</summary>
    internal static bool CanSetChamberTarget(IEnumerable<string?>? capabilities, IEnumerable<string?>? callerVerbs) =>
        capabilities is not null &&
        PrusaConnectLocalClient.IsControlOffered(
            PrusaConnectLocalClient.ToCapabilitySet(capabilities),
            callerVerbs is null ? null : PrusaConnectLocalClient.ToCapabilitySet(callerVerbs),
            PrusaConnectLocalControlVerb.SetChamberTargetTemperature,
            ChamberTargetArgument);
}
