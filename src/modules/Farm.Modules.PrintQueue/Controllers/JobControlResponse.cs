using Farm.Infrastructure.Services.Queue;
using Microsoft.AspNetCore.Mvc;

namespace Farm.Modules.PrintQueue.Controllers;

internal static class JobControlResponse
{
    internal static ObjectResult ToJobResponse(this OperatorControlResult result, Guid jobId)
    {
        string status = result.StatusCode switch
        {
            200 => "accepted",
            403 => "permission_denied",
            404 => "printer_not_found",
            409 => "no_active_print",
            502 => "rejected",
            _ => "unknown",
        };
        return new ObjectResult(new
        {
            jobId,
            status,
            success = result.Accepted,
            message = result.Message,
            warningCode = result.WarningCode,
            printerName = result.PrinterName,
            completion = result.Completion,
            code = status,
        })
        {
            StatusCode = result.StatusCode,
        };
    }
}
