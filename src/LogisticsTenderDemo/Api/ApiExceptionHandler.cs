using LogisticsTenderDemo.Core;
using Microsoft.AspNetCore.Diagnostics;

namespace LogisticsTenderDemo.Api;

/// <summary>Turns domain exceptions into ProblemDetails for /api. Pages fall through to /error.</summary>
public sealed class ApiExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        // The middleware has already changed Request.Path to /error, so ask for the original path.
        PathString path = context.Features.Get<IExceptionHandlerPathFeature>()?.Path;
        if (!path.StartsWithSegments("/api"))
            return false;

        var (status, detail) = exception switch
        {
            NotFoundException e => (StatusCodes.Status404NotFound, e.Message),
            ForbiddenException e => (StatusCodes.Status403Forbidden, e.Message),
            ConflictException e => (StatusCodes.Status409Conflict, e.Message),
            RuleViolationException e => (StatusCodes.Status422UnprocessableEntity, e.Message),
            BadHttpRequestException e => (e.StatusCode, "The request is not valid."),
            _ => (StatusCodes.Status500InternalServerError, "An unexpected error occurred.") // Details stay in the log.
        };

        context.Response.StatusCode = status;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = { Status = status, Detail = detail }
        });
    }
}
