using System.Globalization;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Microsoft.Extensions.Logging;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>
/// Printer controls (home, relative move, extrusion, heater targets, speed and flow). Each is a
/// single fire-and-forget submission of a registered verb with a fresh key; nothing is retried or
/// verified for physical completion. A control is advertised only when the device record lists its verb.
/// </summary>
public sealed partial class PrusaConnectLocalClient
{
    /// <summary>Feedrate used for XY jogs when the caller supplies none (mm/min).</summary>
    internal const int DefaultXyFeedrate = 3000;

    /// <summary>Feedrate used for Z jogs when the caller supplies none (mm/min).</summary>
    internal const int DefaultZFeedrate = 600;

    private const int MaxFeedrate = 65535;

    private static readonly IReadOnlyList<string> NoAxes = Array.AsReadOnly(Array.Empty<string>());

    /// <inheritdoc />
    public async Task<PrinterControlCapabilities?> DiscoverControlCapabilitiesAsync(
        string baseUrl,
        PrinterCredential? credential,
        CancellationToken ct = default)
    {
        if (!PrusaConnectLocalDeviceUrl.TryParse(baseUrl, out Uri? origin, out Guid deviceId))
        {
            return null;
        }

        PclDevice device;
        try
        {
            device = await _api.GetJsonAsync<PclDevice>(
                PrusaConnectLocalApi.DeviceUri(origin, deviceId), Bearer(credential), ct).ConfigureAwait(false);
        }
        catch (PrusaConnectLocalApiException ex)
        {
            _logger.LogDebug("Prusa Connect Local control discovery failed ({Kind})", ex.Kind);
            return null;
        }

        if (!string.Equals(device.Id, deviceId.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
            device.Capabilities is null)
        {
            return null;
        }

        return MapControlCapabilities(device.Capabilities, device.Verbs);
    }

    /// <summary>
    /// Maps the device's resolved capability set (verbs plus <c>verb#argument</c> entries) to the
    /// controls PrintFarmer can offer. A control needs its verb and every argument it sends; when
    /// the server reports the caller's <paramref name="callerVerbs"/>, a verb missing there is also
    /// withheld because the server would refuse it for this credential.
    /// </summary>
    internal static PrinterControlCapabilities MapControlCapabilities(
        IEnumerable<string?> capabilities,
        IEnumerable<string?>? callerVerbs = null)
    {
        HashSet<string> accepted = ToCapabilitySet(capabilities);
        HashSet<string>? permitted = callerVerbs is null ? null : ToCapabilitySet(callerVerbs);
        bool Has(PrusaConnectLocalControlVerb verb, params string[] arguments) =>
            IsControlOffered(accepted, permitted, verb, arguments);

        bool home = Has(PrusaConnectLocalControlVerb.Home);
        bool homeAxis = Has(PrusaConnectLocalControlVerb.Home, "axis");
        List<string> axes = [];
        if (Has(PrusaConnectLocalControlVerb.Move, "feedrate", "x"))
        {
            axes.Add("x");
        }

        if (Has(PrusaConnectLocalControlVerb.Move, "feedrate", "y"))
        {
            axes.Add("y");
        }

        if (Has(PrusaConnectLocalControlVerb.MoveZ, "distance", "feedrate"))
        {
            axes.Add("z");
        }

        return new PrinterControlCapabilities
        {
            SupportsHoming = home,
            SupportsHomingXY = homeAxis,
            SupportsHomingZ = homeAxis,
            SupportsExtrusion = Has(PrusaConnectLocalControlVerb.MoveE, "feedrate", "length"),
            SupportsHotendTemperature = Has(PrusaConnectLocalControlVerb.SetNozzleTemperature, "nozzle_temperature"),
            SupportsBedTemperature = Has(PrusaConnectLocalControlVerb.SetBedTemperature, "bed_temperature"),
            SupportsSpeedFactor = Has(PrusaConnectLocalControlVerb.SetSpeed, "speed"),
            SupportsFlowFactor = Has(PrusaConnectLocalControlVerb.SetFlow, "flow"),
            SupportedAxes = axes.Count == 0 ? NoAxes : axes.AsReadOnly(),
        };
    }

    /// <summary>
    /// Whether the device accepts <paramref name="verb"/> with every one of <paramref name="arguments"/>
    /// and, when the caller's verbs are known, the caller may send it.
    /// </summary>
    internal static bool IsControlOffered(
        IReadOnlySet<string> accepted,
        IReadOnlySet<string>? permitted,
        PrusaConnectLocalControlVerb verb,
        params string[] arguments)
    {
        string name = PrusaConnectLocalApi.ControlVerbName(verb);
        return accepted.Contains(name) &&
            (permitted is null || permitted.Contains(name)) &&
            arguments.All(argument => accepted.Contains(name + "#" + argument));
    }

    internal static HashSet<string> ToCapabilitySet(IEnumerable<string?> values) =>
        new(values.Where(v => v is not null).Select(v => v!.Trim()), StringComparer.Ordinal);

    /// <inheritdoc />
    /// <remarks>
    /// Only the chamber target is settable. The server has already checked the request against the
    /// advertised descriptor; whole degrees are re-checked here because the printer accepts integers only.
    /// </remarks>
    public Task<bool> SetSensorValueAsync(
        string baseUrl,
        string sensorId,
        PrinterSensorQuantity quantity,
        double value,
        PrinterCredential? credential,
        CancellationToken ct = default)
    {
        if (!string.Equals(sensorId, PrusaConnectLocalSensors.ChamberSensorId, StringComparison.Ordinal) ||
            quantity != PrinterSensorQuantity.TargetTemperature ||
            !double.IsInteger(value) ||
            value is < PrusaConnectLocalSensors.MinChamberTarget or > PrusaConnectLocalSensors.MaxChamberTarget)
        {
            return NotSentAsync($"Only whole-degree chamber targets from {PrusaConnectLocalSensors.MinChamberTarget} to {PrusaConnectLocalSensors.MaxChamberTarget} °C can be set.");
        }

        return SendAcceptedAsync(
            baseUrl,
            PrusaConnectLocalControlVerb.SetChamberTargetTemperature,
            Args((PrusaConnectLocalSensors.ChamberTargetArgument, Number(value))),
            credential,
            ct);
    }

    /// <inheritdoc />
    public async Task<PrusaConnectLocalCommandSubmission> SendControlCommandAsync(
        string baseUrl,
        PrusaConnectLocalControlVerb verb,
        IReadOnlyDictionary<string, string>? args,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
    {
        if (!PrusaConnectLocalDeviceUrl.TryParse(baseUrl, out Uri? origin, out Guid deviceId))
        {
            BackendControlOutcome invalid = BackendControlOutcome.Rejected(
                "invalid_device_url",
                "The printer URL is not a Prusa Connect Local device URL; the command was not sent.");
            return new(invalid, null, false);
        }

        ct.ThrowIfCancellationRequested();
        PclCommandResponse response;
        try
        {
            // A fresh key per submission; an uncertain submission is never replayed by this client.
            response = await _api.SendControlCommandAsync(
                PrusaConnectLocalApi.CommandsUri(origin, deviceId),
                verb,
                args,
                Guid.NewGuid().ToString("N"),
                Bearer(credential),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (verb == PrusaConnectLocalControlVerb.Home)
            {
                // The home may or may not have been delivered; earlier evidence no longer holds.
                HomingEvidence.Invalidate(origin, deviceId);
            }

            throw;
        }
        catch (Exception ex) when (ex is PrusaConnectLocalApiException or HttpRequestException or IOException or OperationCanceledException)
        {
            _logger.LogWarning("Prusa Connect Local {Verb} delivery is unknown ({Failure})", verb, ex.GetType().Name);
            RecordHomingEvidence(origin, deviceId, verb, args, BackendControlStatus.Unknown);
            BackendControlOutcome lost = BackendControlOutcome.Unknown(
                "Prusa Connect Local did not answer; check the printer before retrying.");
            return new(lost, null, false);
        }

        PrusaConnectLocalCommandSubmission submission = MapCommandResponse(response);
        RecordHomingEvidence(origin, deviceId, verb, args, submission.Outcome.Status);
        if (submission.Outcome.Status != BackendControlStatus.Accepted)
        {
            _logger.LogInformation(
                "Prusa Connect Local {Verb} was not accepted ({Status}, {Code})",
                verb,
                submission.Outcome.Status,
                submission.Outcome.ErrorCode);
        }

        return submission;
    }

    /// <summary>Homing evidence store; tests substitute an isolated instance.</summary>
    internal PrusaConnectLocalHomingEvidence HomingEvidence { get; init; } = PrusaConnectLocalHomingEvidence.Shared;

    private void RecordHomingEvidence(
        Uri origin,
        Guid deviceId,
        PrusaConnectLocalControlVerb verb,
        IReadOnlyDictionary<string, string>? args,
        BackendControlStatus status)
    {
        bool accepted = status == BackendControlStatus.Accepted;
        switch (verb)
        {
            case PrusaConnectLocalControlVerb.Home when accepted:
                HomingEvidence.RecordHomed(
                    origin,
                    deviceId,
                    args is not null && args.TryGetValue("axis", out string? axis) ? axis : "xyz");
                break;
            case PrusaConnectLocalControlVerb.Home:
                // A refused or lost home may have left the axes in any state.
                HomingEvidence.Invalidate(origin, deviceId);
                break;
            case PrusaConnectLocalControlVerb.Move or PrusaConnectLocalControlVerb.MoveZ or PrusaConnectLocalControlVerb.MoveE when accepted:
                HomingEvidence.RecordMotion(origin, deviceId);
                break;
        }
    }

    /// <inheritdoc />
    public Task<bool> HomeAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default) =>
        SendAcceptedAsync(baseUrl, PrusaConnectLocalControlVerb.Home, null, credential, ct);

    /// <inheritdoc />
    public Task<bool> SendHomeAsync(string baseUrl, CancellationToken ct = default) =>
        HomeAsync(baseUrl, credential: null, ct);

    /// <inheritdoc />
    public Task<bool> HomeXYAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default) =>
        SendAcceptedAsync(baseUrl, PrusaConnectLocalControlVerb.Home, Args(("axis", "XY")), credential, ct);

    /// <inheritdoc />
    public Task<bool> HomeZAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default) =>
        SendAcceptedAsync(baseUrl, PrusaConnectLocalControlVerb.Home, Args(("axis", "Z")), credential, ct);

    /// <inheritdoc />
    /// <remarks>
    /// XY and Z are separate verbs, so a combined XY+Z move is not sent: splitting it would leave
    /// the toolhead half-moved if the second submission were refused or lost.
    /// </remarks>
    public Task<bool> MoveAsync(
        string baseUrl,
        double? x = null,
        double? y = null,
        double? z = null,
        double? f = null,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
    {
        bool hasXy = x.HasValue || y.HasValue;
        if (hasXy == z.HasValue ||
            !IsFinite(x) || !IsFinite(y) || !IsFinite(z) ||
            !TryFeedrate(f, hasXy ? DefaultXyFeedrate : DefaultZFeedrate, out string? feedrate))
        {
            return NotSentAsync($"Prusa Connect Local moves either X/Y or Z in one command, with finite distances and a feedrate from 1 to {MaxFeedrate} mm/min.");
        }

        if (hasXy)
        {
            Dictionary<string, string> args = new(StringComparer.Ordinal) { ["feedrate"] = feedrate };
            if (x.HasValue)
            {
                args["x"] = Number(x.Value);
            }

            if (y.HasValue)
            {
                args["y"] = Number(y.Value);
            }

            return SendAcceptedAsync(baseUrl, PrusaConnectLocalControlVerb.Move, args, credential, ct);
        }

        return SendAcceptedAsync(
            baseUrl,
            PrusaConnectLocalControlVerb.MoveZ,
            Args(("distance", Number(z!.Value)), ("feedrate", feedrate)),
            credential,
            ct);
    }

    /// <inheritdoc />
    /// <remarks>Prusa Connect Local has no absolute-move verb; nothing is sent.</remarks>
    public Task<bool> MoveToAsync(
        string baseUrl,
        double? x = null,
        double? y = null,
        double? z = null,
        double? f = null,
        PrinterCredential? credential = null,
        CancellationToken ct = default) => NotSentAsync("Prusa Connect Local has no absolute-move command.");

    /// <inheritdoc />
    /// <remarks>The bed target is sent only after the nozzle target was accepted.</remarks>
    public async Task<bool> SetTemperaturesAsync(
        string baseUrl,
        double? hotendTemp = null,
        double? bedTemp = null,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
    {
        if ((hotendTemp is null && bedTemp is null) || !IsWhole(hotendTemp) || !IsWhole(bedTemp))
        {
            return await NotSentAsync("Prusa Connect Local accepts whole-degree nozzle and bed targets only.").ConfigureAwait(false);
        }

        if (hotendTemp is { } hotend &&
            !await SendAcceptedAsync(
                baseUrl,
                PrusaConnectLocalControlVerb.SetNozzleTemperature,
                Args(("nozzle_temperature", Number(hotend))),
                credential,
                ct).ConfigureAwait(false))
        {
            return false;
        }

        if (bedTemp is not { } bed)
        {
            return true;
        }

        try
        {
            return await SendAcceptedAsync(
                baseUrl,
                PrusaConnectLocalControlVerb.SetBedTemperature,
                Args(("bed_temperature", Number(bed))),
                credential,
                ct).ConfigureAwait(false);
        }
        catch (PrinterBackendRejectedException refused) when (hotendTemp is not null)
        {
            throw new PrinterBackendRejectedException(
                refused.Code,
                $"The nozzle target was applied, but the bed target was not. {refused.Message}")
            {
                PartiallyApplied = true,
            };
        }
    }

    /// <inheritdoc />
    public Task<bool> ExtrudeAsync(
        string baseUrl,
        double distanceMm,
        int feedrateMmPerMinute,
        PrinterCredential? credential,
        CancellationToken ct = default)
    {
        if (!double.IsFinite(distanceMm) || feedrateMmPerMinute is < 1 or > MaxFeedrate)
        {
            return NotSentAsync($"Extrusion needs a finite length and a feedrate from 1 to {MaxFeedrate} mm/min.");
        }

        return SendAcceptedAsync(
            baseUrl,
            PrusaConnectLocalControlVerb.MoveE,
            Args(
                ("length", Number(distanceMm)),
                ("feedrate", feedrateMmPerMinute.ToString(CultureInfo.InvariantCulture))),
            credential,
            ct);
    }

    /// <inheritdoc />
    /// <remarks>The printer accepts whole percentages only.</remarks>
    public double RuntimeFactorStepPercent => 1;

    /// <inheritdoc />
    /// <remarks>The printer accepts whole percentages only; fractional values are not sent.</remarks>
    public Task<bool> SetSpeedFactorAsync(string baseUrl, double percent, PrinterCredential? credential, CancellationToken ct = default) =>
        IsWhole(percent)
            ? SendAcceptedAsync(baseUrl, PrusaConnectLocalControlVerb.SetSpeed, Args(("speed", Number(percent))), credential, ct)
            : NotSentAsync("Prusa Connect Local accepts whole-percent speed overrides only.");

    /// <inheritdoc />
    /// <remarks>The printer accepts whole percentages only; fractional values are not sent.</remarks>
    public Task<bool> SetFlowFactorAsync(string baseUrl, double percent, PrinterCredential? credential, CancellationToken ct = default) =>
        IsWhole(percent)
            ? SendAcceptedAsync(baseUrl, PrusaConnectLocalControlVerb.SetFlow, Args(("flow", Number(percent))), credential, ct)
            : NotSentAsync("Prusa Connect Local accepts whole-percent flow overrides only.");

    private async Task<bool> SendAcceptedAsync(
        string baseUrl,
        PrusaConnectLocalControlVerb verb,
        IReadOnlyDictionary<string, string>? args,
        PrinterCredential? credential,
        CancellationToken ct)
    {
        BackendControlOutcome outcome =
            (await SendControlCommandAsync(baseUrl, verb, args, credential, ct).ConfigureAwait(false)).Outcome;
        return outcome.Status switch
        {
            BackendControlStatus.Accepted => true,
            BackendControlStatus.Rejected => throw new PrinterBackendRejectedException(
                outcome.ErrorCode ?? "backend_control_rejected",
                $"The printer refused the command and did not apply it: {outcome.ErrorDetail ?? "no reason was given."}"),

            // Delivery is unknown: never report it as a refusal.
            _ => false,
        };
    }

    private static Task<bool> NotSentAsync(string reason) =>
        Task.FromException<bool>(new PrinterBackendRejectedException(
            "pcl_command_not_sendable",
            $"{reason} Nothing was sent to the printer."));

    private static Dictionary<string, string> Args(params (string Name, string Value)[] values) =>
        values.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static bool IsFinite(double? value) => value is null || double.IsFinite(value.Value);

    private static bool IsWhole(double? value) =>
        value is null || (double.IsInteger(value.Value) && Math.Abs(value.Value) <= int.MaxValue);

    private static bool TryFeedrate(double? requested, int fallback, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? feedrate)
    {
        feedrate = null;
        double value = requested ?? fallback;
        if (!double.IsFinite(value))
        {
            return false;
        }

        double rounded = Math.Round(value, MidpointRounding.AwayFromZero);
        if (rounded is < 1 or > MaxFeedrate)
        {
            return false;
        }

        feedrate = ((int)rounded).ToString(CultureInfo.InvariantCulture);
        return true;
    }
}
