using System;
using System.Linq;
using System.Threading.Tasks;
using Mermer.Api.Services;
using Mermer.Data.Postgres;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;


namespace Mermer.Api.Middleware;

public class TenantContextMiddleware
{
    private readonly RequestDelegate _next;

    public TenantContextMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(
        HttpContext context,
        MermerDbContext db,
        IOptionsMonitor<SyncOptions> syncOptions)
    {
        var isCloud = syncOptions.CurrentValue.IsCloud;

        if (!isCloud)
        {
            db.EnforceTenantFilter = false;
            db.ScopedClientId = MermerDbContext.CurrentClientId;
            await _next(context);
            return;
        }

        db.EnforceTenantFilter = true;

        var clientId =
            context.User?.FindFirst("client_id")?.Value
            ?? context.Request.Headers["X-Client-Id"].FirstOrDefault()
            ?? context.Request.Query["clientId"].FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(clientId) &&
            !clientId.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            db.ScopedClientId = clientId.Trim();
        }
        else if (!context.Request.Path.StartsWithSegments("/api/sync/push", StringComparison.OrdinalIgnoreCase))
        {
            db.ScopedClientId = "default";
        }

        await _next(context);
    }
}