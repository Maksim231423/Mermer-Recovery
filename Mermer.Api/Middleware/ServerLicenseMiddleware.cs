using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Mermer.Api.Services;
using Mermer.Data.Postgres;

namespace Mermer.Api.Middleware;

public class ServerLicenseMiddleware
{
    private readonly RequestDelegate _next;

    public ServerLicenseMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(
        HttpContext context,
        IServerLicenseValidationService licenseService,
        ILicenseCryptoService cryptoService,
        IOptionsMonitor<SyncOptions> syncOptionsMonitor,
        MermerDbContext dbContext)
    {
        var path = context.Request.Path.Value?.ToLowerInvariant() ?? string.Empty;
        var syncOptions = syncOptionsMonitor.CurrentValue;

        // Автопривязка глобального CurrentClientId допустима ТОЛЬКО в Edge-режиме (локальная касса).
        if (syncOptions.IsEdge &&
            (string.IsNullOrWhiteSpace(MermerDbContext.CurrentClientId) || MermerDbContext.CurrentClientId == "default"))
        {
            var activeKeys = await dbContext.Licenses
                .AsNoTracking()
                .Where(l => l.IsActive)
                .OrderByDescending(l => l.CreatedAt)
                .Select(l => l.Key)
                .ToListAsync();

            foreach (var key in activeKeys)
            {
                if (cryptoService.TryValidateKey(key, out var signed, out _) &&
                    !string.IsNullOrWhiteSpace(signed?.ClientId) &&
                    !signed.ClientId.Equals("default", System.StringComparison.OrdinalIgnoreCase))
                {
                    MermerDbContext.CurrentClientId = signed.ClientId.Trim();
                    break;
                }
            }
        }

        // Разрешаем без лицензии: активацию, проверку связи, Swagger и статику
        if (path.StartsWith("/api/licensing") ||
            path.StartsWith("/api/health") ||
            path.StartsWith("/health") ||
            path.StartsWith("/swagger") ||
            path.StartsWith("/favicon.ico") ||
            path == "/")
        {
            await _next(context);
            return;
        }

        // 1. Проверка серверной лицензии (обязательна всегда)
        bool isServerValid = await licenseService.IsServerLicenseValidAsync();
        if (!isServerValid)
        {
            await ReturnForbiddenAsync(context,
                "SERVER_LICENSE_REQUIRED",
                "The server database module is not activated or the license has expired.");
            return;
        }

        // 2. В Edge-режиме при включённом Sync проверяем модуль Sync,
        // но пропускаем /api/sync/config, чтобы можно было отключить VDS в настройках
        if (syncOptions.IsEdge && syncOptions.Enabled && !path.StartsWith("/api/sync/config"))
        {
            bool isSyncValid = await licenseService.IsModuleActiveAsync("Sync");
            if (!isSyncValid)
            {
                await ReturnForbiddenAsync(context,
                    "CLOUD_SYNC_LICENSE_REQUIRED",
                    "Cloud Synchronization (VDS) is enabled, but the required Sync module license is not activated.");
                return;
            }
        }

        await _next(context);
    }

    private static async Task ReturnForbiddenAsync(HttpContext context, string errorCode, string message)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "application/json";

        var errorResponse = new
        {
            statusCode = StatusCodes.Status403Forbidden,
            errorCode,
            message,
            details = "Please check and activate the required licenses in application settings or disable Cloud Sync."
        };

        await context.Response.WriteAsync(JsonSerializer.Serialize(errorResponse));
    }
}