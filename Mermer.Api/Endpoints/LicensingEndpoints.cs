using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Mermer.Api.Services;
using Mermer.Data.Postgres;

namespace Mermer.Api.Endpoints;

public static class LicensingEndpoints
{
    public const string ServerModuleId = LicenseCryptoService.ServerModuleId;
    public const string ClientModuleId = LicenseCryptoService.ClientModuleId;
    public const string SyncModuleId = LicenseCryptoService.SyncModuleId;
    private const string AppId = "55ddc105-8f48-4f78-b214-aea448d2a370";

    public static IEndpointRouteBuilder MapLicensingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/licensing").WithTags("Licensing");

        // 1. АКТИВАЦИЯ
        group.MapPost("/activate", async (
            HttpContext context,
            MermerDbContext db,
            IServerLicenseValidationService licenseValidator,
            ILicenseCryptoService cryptoService) =>
        {
            var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            using var reader = new StreamReader(context.Request.Body);
            var rawBody = await reader.ReadToEndAsync();

            if (string.IsNullOrWhiteSpace(rawBody))
                return Results.BadRequest("Request body cannot be empty.");

            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;

            string? licenseId = GetPropString(root, "licenseId", "LicenseId");
            string? machineId = GetPropString(root, "machineId", "MachineId");
            string? note = GetPropString(root, "note", "Note");
            string requestedModule = NormalizeModuleId(GetRequestedModule(root));

            if (string.IsNullOrWhiteSpace(licenseId))
                return Results.BadRequest("License key identifier was not provided.");

            if (!cryptoService.TryValidateKey(licenseId, out var signedData, out string cryptoError) || signedData == null)
            {
                await LogAction(db, licenseId, machineId, "ACTIVATE", "FAILED", $"Cryptographic failure: {cryptoError}", ip);
                return Results.BadRequest($"Invalid license signature: {cryptoError}");
            }

            if (!IsMachineAllowed(signedData.MachineId, machineId))
            {
                await LogAction(db, licenseId, machineId, "ACTIVATE", "FAILED", "Key is bound to different hardware ID", ip);
                return Results.BadRequest("This license key is cryptographically bound to a different machine ID.");
            }

            var allowedModules = signedData.Modules
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            bool isAllowed = string.IsNullOrEmpty(requestedModule)
                             || allowedModules.Contains(requestedModule, StringComparer.OrdinalIgnoreCase);

            if (!isAllowed)
            {
                await LogAction(db, licenseId, machineId, "ACTIVATE", "FAILED", $"Module '{requestedModule}' not permitted by signature", ip);
                return Results.BadRequest("This license key does not authorize the requested module.");
            }

            var cleanKey = licenseId.Trim();
            var now = DateTimeOffset.UtcNow;
            var license = await db.Licenses.FirstOrDefaultAsync(l => l.Key == cleanKey);

            if (license == null)
            {
                license = new Mermer.Data.Postgres.Entities.LicenseEntity
                {
                    Key = cleanKey,
                    ApplicationId = AppId,
                    ModuleId = signedData.Modules,
                    MachineId = machineId,
                    Note = string.IsNullOrWhiteSpace(note) ? signedData.ClientId : note,
                    ValidFrom = now,
                    ValidTill = new DateTimeOffset(signedData.ValidTill, TimeSpan.Zero),
                    IsActive = true,
                    CreatedAt = now
                };
                db.Licenses.Add(license);
            }
            else
            {
                // Не перезатираем реальный HWID значением "local-server-node"
                bool incomingIsRealHwid = !string.IsNullOrWhiteSpace(machineId) &&
                                          !string.Equals(machineId, "local-server-node", StringComparison.OrdinalIgnoreCase);
                bool existingIsEmptyOrServer = string.IsNullOrWhiteSpace(license.MachineId) ||
                                               string.Equals(license.MachineId, "local-server-node", StringComparison.OrdinalIgnoreCase);

                if (incomingIsRealHwid || existingIsEmptyOrServer)
                {
                    license.MachineId = machineId;
                }

                // Восстанавливаем запрошенный модуль (если ранее был точечно деактивирован)
                if (!license.IsActive || string.IsNullOrWhiteSpace(requestedModule))
                {
                    license.ModuleId = signedData.Modules;
                }
                else
                {
                    var currentModules = ServerLicenseValidationService.GetEffectiveModules(license.ModuleId, signedData);
                    currentModules.Add(requestedModule);
                    license.ModuleId = string.Join(",", currentModules);
                }

                license.ValidTill = new DateTimeOffset(signedData.ValidTill, TimeSpan.Zero);
                license.IsActive = true;
                if (!string.IsNullOrWhiteSpace(note))
                {
                    license.Note = note;
                }
            }

            await db.SaveChangesAsync();
            licenseValidator.InvalidateCache();

            await LogAction(db, licenseId, machineId, "ACTIVATE", "SUCCESS", $"Activated signed module '{requestedModule}'", ip);

            var activeModules = ServerLicenseValidationService.GetEffectiveModules(license.ModuleId, signedData).ToArray();

            return Results.Ok(new
            {
                MachineId = machineId ?? string.Empty,
                ApplicationId = AppId,
                ApplicationModuleIds = activeModules,
                DateValidFrom = license.ValidFrom.UtcDateTime,
                DateValidTill = (DateTime?)signedData.ValidTill,
                Signature = "verified"
            });
        });

        // 2. РЕАКТИВАЦИЯ (проверка подписи и обновление кэша)
        group.MapPost("/reactivate", async (
            HttpContext context,
            MermerDbContext db,
            IServerLicenseValidationService licenseValidator,
            ILicenseCryptoService cryptoService) =>
        {
            var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            using var reader = new StreamReader(context.Request.Body);
            var rawBody = await reader.ReadToEndAsync();

            if (string.IsNullOrWhiteSpace(rawBody))
                return Results.BadRequest("Reactivation request body is empty.");

            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;

            string? machineId = GetPropString(root, "machineId", "MachineId");
            string requestedModule = NormalizeModuleId(GetRequestedModule(root));

            if (string.IsNullOrWhiteSpace(machineId))
                return Results.BadRequest("Machine identifier parameter is required.");

            var activeRows = await db.Licenses
                .Where(l => l.IsActive)
                .OrderByDescending(l => l.ValidTill)
                .ToListAsync();

            Mermer.Data.Postgres.Entities.LicenseEntity? matchedLicense = null;
            SignedLicenseData? matchedSigned = null;

            foreach (var row in activeRows)
            {
                if (!cryptoService.TryValidateKey(row.Key, out var signed, out _) || signed == null)
                    continue;

                if (string.Equals(requestedModule, ClientModuleId, StringComparison.OrdinalIgnoreCase) &&
                    !IsMachineAllowed(signed.MachineId, machineId))
                    continue;

                var eff = ServerLicenseValidationService.GetEffectiveModules(row.ModuleId, signed);
                if (string.IsNullOrEmpty(requestedModule) || eff.Contains(requestedModule))
                {
                    matchedLicense = row;
                    matchedSigned = signed;
                    break;
                }
            }

            if (matchedLicense == null || matchedSigned == null)
            {
                await LogAction(db, null, machineId, "REACTIVATE", "FAILED", "Valid active license not found for device/module.", ip);
                return Results.BadRequest("Active license for this device was not found or has expired. Please perform initial activation.");
            }

            matchedLicense.ValidTill = new DateTimeOffset(matchedSigned.ValidTill, TimeSpan.Zero);
            await db.SaveChangesAsync();

            await LogAction(db, matchedLicense.Key, machineId, "REACTIVATE", "SUCCESS", "License signature verified and refreshed.", ip);
            licenseValidator.InvalidateCache();

            return Results.Ok(new
            {
                MachineId = machineId,
                ApplicationId = matchedLicense.ApplicationId,
                ApplicationModuleIds = string.IsNullOrEmpty(requestedModule)
                    ? ServerLicenseValidationService.GetEffectiveModules(matchedLicense.ModuleId, matchedSigned).ToArray()
                    : new[] { requestedModule },
                DateValidFrom = matchedLicense.ValidFrom.UtcDateTime,
                DateValidTill = (DateTime?)matchedSigned.ValidTill,
                Signature = "verified"
            });
        });

        // 3. ТОЧЕЧНАЯ ДЕАКТИВАЦИЯ (Client / Server / Sync)
        group.MapPost("/deactivate", async (
            HttpContext context,
            MermerDbContext db,
            IServerLicenseValidationService licenseValidator,
            ILicenseCryptoService cryptoService) =>
        {
            var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            using var reader = new StreamReader(context.Request.Body);
            var rawBody = await reader.ReadToEndAsync();

            if (string.IsNullOrWhiteSpace(rawBody))
                return Results.Ok();

            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            string? machineId = GetPropString(root, "machineId", "MachineId");
            string requestedModule = NormalizeModuleId(GetRequestedModule(root));

            if (string.IsNullOrWhiteSpace(machineId) && string.IsNullOrWhiteSpace(requestedModule))
                return Results.Ok();

            var activeLicenses = await db.Licenses
                .Where(l => l.IsActive)
                .ToListAsync();

            foreach (var lic in activeLicenses)
            {
                if (string.IsNullOrWhiteSpace(lic.ModuleId))
                    continue;

                // Если moduleId не передан (совместимость со старой DLL) — отключаем только совпавшие по machineId
                if (string.IsNullOrWhiteSpace(requestedModule))
                {
                    if (string.Equals(lic.MachineId, machineId, StringComparison.OrdinalIgnoreCase))
                    {
                        lic.IsActive = false;
                        lic.MachineId = null;
                        await LogAction(db, lic.Key, machineId, "DEACTIVATE", "SUCCESS", "License deactivated by machineId", ip);
                    }
                    continue;
                }

                // Для Client фильтруем по machineId (или разрешаем для ANY-ключа)
                if (string.Equals(requestedModule, ClientModuleId, StringComparison.OrdinalIgnoreCase))
                {
                    bool machineMatches = string.Equals(lic.MachineId, machineId, StringComparison.OrdinalIgnoreCase)
                                          || string.IsNullOrWhiteSpace(lic.MachineId)
                                          || string.Equals(lic.MachineId, "local-server-node", StringComparison.OrdinalIgnoreCase);

                    if (!machineMatches &&
                        cryptoService.TryValidateKey(lic.Key, out var signed, out _) &&
                        signed != null)
                    {
                        machineMatches = IsMachineAllowed(signed.MachineId, machineId);
                    }

                    if (!machineMatches)
                        continue;
                }

                // Раскрываем "all" в явный список, если нужно вырезать один модуль
                List<string> modules;
                if (lic.ModuleId.Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    modules = new List<string> { ClientModuleId, ServerModuleId, SyncModuleId, LicenseCryptoService.MobileModuleId };
                }
                else
                {
                    modules = lic.ModuleId
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(NormalizeModuleId)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }

                int removed = modules.RemoveAll(m => string.Equals(m, requestedModule, StringComparison.OrdinalIgnoreCase));
                if (removed == 0)
                    continue;

                if (modules.Count > 0)
                {
                    lic.ModuleId = string.Join(",", modules);
                }
                else
                {
                    lic.IsActive = false;
                    lic.MachineId = null;
                }

                await LogAction(db, lic.Key, machineId, "DEACTIVATE", "SUCCESS", $"Module '{requestedModule}' detached. Remaining: {(lic.IsActive ? lic.ModuleId : "NONE")}", ip);
            }

            await db.SaveChangesAsync();
            licenseValidator.InvalidateCache();

            return Results.Ok();
        });

        // 4. СТАТУС ЛИЦЕНЗИЙ (единый источник правды с ECDSA-проверкой и датами для UI)
        group.MapGet("/status", async (
            string? machineId,
            MermerDbContext db,
            ILicenseCryptoService cryptoService,
            IOptionsMonitor<SyncOptions> syncOptionsMonitor) =>
        {
            var now = DateTimeOffset.UtcNow;
            bool isCloudSyncEnabled = syncOptionsMonitor.CurrentValue.Enabled;

            var activeRows = await db.Licenses
                .AsNoTracking()
                .Where(l => l.IsActive && (!l.ValidTill.HasValue || l.ValidTill.Value >= now))
                .ToListAsync();

            var clientDates = new List<object>();
            var serverDates = new List<object>();
            var syncDates = new List<object>();
            var verifiedModuleStrings = new List<string>();
            DateTime? maxValidTill = null;
            string? lastMachineId = null;

            foreach (var row in activeRows)
            {
                if (!cryptoService.TryValidateKey(row.Key, out var signed, out _) || signed == null)
                    continue;

                var eff = ServerLicenseValidationService.GetEffectiveModules(row.ModuleId, signed);
                if (eff.Count == 0)
                    continue;

                verifiedModuleStrings.Add(string.Join(",", eff));

                var dateEntry = new
                {
                    dateValidFrom = row.ValidFrom.UtcDateTime,
                    dateValidTill = (DateTime?)signed.ValidTill
                };

                if (eff.Contains(ClientModuleId) &&
                    (string.IsNullOrWhiteSpace(machineId) || IsMachineAllowed(signed.MachineId, machineId)))
                {
                    clientDates.Add(dateEntry);
                }

                if (eff.Contains(ServerModuleId))
                {
                    serverDates.Add(dateEntry);
                }

                if (eff.Contains(SyncModuleId))
                {
                    syncDates.Add(dateEntry);
                }

                if (!maxValidTill.HasValue || signed.ValidTill > maxValidTill.Value)
                {
                    maxValidTill = signed.ValidTill;
                    lastMachineId = row.MachineId;
                }
            }

            bool isClientActive = clientDates.Count > 0;
            bool isServerActive = serverDates.Count > 0;
            bool isSyncActive = syncDates.Count > 0;

            bool overallActive = isCloudSyncEnabled
                ? (isServerActive && isSyncActive)
                : isServerActive;

            string message = overallActive
                ? (isCloudSyncEnabled
                    ? "All required licenses (Server & Cloud Sync) are active."
                    : "Server License is active. Cloud synchronization is disabled.")
                : (!isServerActive
                    ? "Server License is missing or expired."
                    : "Cloud Synchronization License is missing or expired. Please activate it or disable Cloud Sync in settings.");

            return Results.Ok(new
            {
                isServerLicensed = isServerActive,
                isServerActive = isServerActive,
                isSyncLicensed = isSyncActive,
                isSyncActive = isSyncActive,
                isClientLicensed = isClientActive,
                isClientActive = isClientActive,
                isCloudSyncEnabled = isCloudSyncEnabled,
                hasActiveLicense = overallActive,
                isActive = overallActive,
                clientActiveDates = clientDates,
                serverActiveDates = serverDates,
                syncActiveDates = syncDates,
                modules = verifiedModuleStrings.Distinct().ToList(),
                validTill = maxValidTill,
                machineId = lastMachineId,
                message = message
            });
        });

        return app;
    }

    private static bool IsMachineAllowed(string? signedMachineId, string? requestMachineId)
    {
        if (string.IsNullOrWhiteSpace(signedMachineId) ||
            string.Equals(signedMachineId, "ANY", StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.Equals(requestMachineId, "local-server-node", StringComparison.OrdinalIgnoreCase))
            return true;

        return string.Equals(signedMachineId.Trim(), requestMachineId?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeModuleId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        return raw.Trim().ToLowerInvariant() switch
        {
            "sync" or "vdssync" => SyncModuleId,
            "server" => ServerModuleId,
            "client" => ClientModuleId,
            "mobile" => LicenseCryptoService.MobileModuleId,
            _ => raw.Trim()
        };
    }

    private static async Task LogAction(MermerDbContext db, string? key, string? machineId, string action, string status, string details, string ip)
    {
        try
        {
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO license_logs (license_key, machine_id, action, status, details, ip_address) VALUES ({0}, {1}, {2}, {3}, {4}, {5})",
                key ?? (object)DBNull.Value,
                machineId ?? (object)DBNull.Value,
                action,
                status,
                details,
                ip
            );
        }
        catch { }
    }

    private static string GetRequestedModule(JsonElement root)
    {
        string[] candidateProps =
        {
            "applicationModuleIds", "ApplicationModuleIds",
            "applicationModuleId", "ApplicationModuleId",
            "moduleId", "ModuleId",
            "module", "Module"
        };

        foreach (var prop in candidateProps)
        {
            if (TryGetProp(root, prop, out var modProp))
            {
                if (modProp.ValueKind == JsonValueKind.Array && modProp.GetArrayLength() > 0)
                    return modProp.EnumerateArray().First().GetString() ?? string.Empty;

                if (modProp.ValueKind == JsonValueKind.String)
                    return modProp.GetString() ?? string.Empty;
            }
        }
        return string.Empty;
    }

    private static bool TryGetProp(JsonElement el, string name, out JsonElement val)
    {
        foreach (var p in el.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                val = p.Value;
                return true;
            }
        }
        val = default;
        return false;
    }

    private static string? GetPropString(JsonElement el, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetProp(el, name, out var p) && p.ValueKind == JsonValueKind.String)
                return p.GetString();
        }
        return null;
    }
}