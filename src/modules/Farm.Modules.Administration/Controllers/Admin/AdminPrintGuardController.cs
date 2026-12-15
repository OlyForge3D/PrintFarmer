using System.ComponentModel.DataAnnotations;
using Farm.Infrastructure.Authorization;
using Farm.Infrastructure.Settings;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Farm.Modules.Administration.Controllers.Admin;

[ApiController]
[RequirePermission("system_settings", "admin")]
[Route("api/settings/PrintGuard")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AdminPrintGuardController(PrintGuardConfiguration configuration) : ControllerBase
{
    [HttpGet]
    public ActionResult<PrintGuardSettingsDto> Get()
    {
        var (value, revision) = configuration.Read();
        if (value.ConfigurationError is not null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = value.ConfigurationError });
        }

        return Masked(value, revision);
    }

    [HttpPost]
    public async Task<ActionResult<PrintGuardSettingsDto>> SaveAsync(PrintGuardSettingsDto request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.RowVersion))
        {
            return StatusCode(StatusCodes.Status428PreconditionRequired, new { message = "Reload PrintGuard settings before saving." });
        }

        var next = new PrintGuardShadowSettings
        {
            Enabled = request.Enabled,
            ApiUrl = request.ApiUrl.Trim(),
            RequestTimeoutSeconds = request.RequestTimeoutSeconds,
            CaptureTimeoutSeconds = request.CaptureTimeoutSeconds,
        };
        try
        {
            SettingsSectionSnapshot saved = await configuration.SaveAsync(next, request.ApiToken, request.RowVersion, ct);
            return Masked(next, saved.RowVersion);
        }
        catch (ValidationException ex)
        {
            return BadRequest(new { message = ex.Message, errors = new { PrintGuard = ex.Message } });
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "PrintGuard settings changed elsewhere. Reload before saving." });
        }
    }

    private static PrintGuardSettingsDto Masked(PrintGuardShadowSettings value, string revision) => new()
    {
        Enabled = value.Enabled,

        // Invalid deployment URLs may themselves contain credentials; never echo those back.
        ApiUrl = PrintGuardShadowSettings.TryGetServiceRoot(value.ApiUrl, out _) ? value.ApiUrl : string.Empty,
        ApiToken = PrintGuardConfiguration.HasToken(value) ? PrintGuardConfiguration.TokenMask : string.Empty,
        RequestTimeoutSeconds = value.RequestTimeoutSeconds,
        CaptureTimeoutSeconds = value.CaptureTimeoutSeconds,
        RowVersion = revision,
    };
}

public sealed class PrintGuardSettingsDto
{
    public required bool Enabled { get; init; }

    public required string ApiUrl { get; init; }

    public string? ApiToken { get; init; }

    public required int RequestTimeoutSeconds { get; init; }

    public required int CaptureTimeoutSeconds { get; init; }

    public string? RowVersion { get; init; }
}
