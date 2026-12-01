namespace SolarGuard.Services;

public sealed class AuditDeniedAdminAccessMiddleware(RequestDelegate next, ILogger<AuditDeniedAdminAccessMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        await next(context);

        if (!IsAdministrativePath(context.Request.Path)) return;
        var redirectedToAuth = context.Response.StatusCode == StatusCodes.Status302Found &&
            context.Response.Headers.Location.ToString().Contains("/Account/", StringComparison.OrdinalIgnoreCase);
        if (context.Response.StatusCode != StatusCodes.Status403Forbidden && !redirectedToAuth) return;

        try
        {
            var audit = context.RequestServices.GetRequiredService<SecurityAuditWriter>();
            await audit.RecordAsync(context, "UnauthorizedAdministrativeAccess", context.Request.Path, "Denied");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Could not persist an administrative access denial audit record");
        }
    }

    private static bool IsAdministrativePath(PathString path) =>
        path.StartsWithSegments("/Admin") ||
        path.StartsWithSegments("/Dashboard/Settings") ||
        (path.StartsWithSegments("/api/devices", StringComparison.OrdinalIgnoreCase) &&
         path.Value?.EndsWith("/configuration", StringComparison.OrdinalIgnoreCase) == true);
}
