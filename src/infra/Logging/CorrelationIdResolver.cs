using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Farm.Infrastructure.Logging;

/// <summary>
/// Resolves the request correlation ID using the same precedence as TelemetryMiddleware:
/// X-Correlation-Id, then X-Request-Id, then the middleware item, then the trace identifier.
/// </summary>
internal static class CorrelationIdResolver
{
    /// <summary>Log scope key that carries a correlation ID into work detached from the request.</summary>
    public const string ScopeKey = "CorrelationId";

    public static string? Resolve(HttpContext? httpContext)
    {
        try
        {
            if (httpContext is null)
            {
                return null;
            }

            if (httpContext.Request.Headers.TryGetValue("X-Correlation-Id", out StringValues correlationIds))
            {
                string? correlationId = correlationIds.Count > 0 ? correlationIds[0] : null;
                if (!string.IsNullOrWhiteSpace(correlationId))
                {
                    return correlationId;
                }
            }

            if (httpContext.Request.Headers.TryGetValue("X-Request-Id", out StringValues requestIds))
            {
                string? requestId = requestIds.Count > 0 ? requestIds[0] : null;
                if (!string.IsNullOrWhiteSpace(requestId))
                {
                    return requestId;
                }
            }

            if (httpContext.Items.TryGetValue(ScopeKey, out object? itemCorrelationId) &&
                !string.IsNullOrWhiteSpace(itemCorrelationId?.ToString()))
            {
                return itemCorrelationId!.ToString();
            }

            return httpContext.TraceIdentifier;
        }
        catch
        {
            // Correlation ID is nice to have but not critical
            return null;
        }
    }
}
