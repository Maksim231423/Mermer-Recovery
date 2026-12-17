using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Mermer.Data.Postgres;

namespace Mermer.Api.Services;

public interface ILicenseModuleValidator
{
    Task<bool> IsModuleActiveAsync(string moduleName);
}

public interface IServerLicenseValidationService : ILicenseModuleValidator
{
    Task<bool> IsServerLicenseValidAsync();
    void InvalidateCache();
}

public class ServerLicenseValidationService : IServerLicenseValidationService
{
    private readonly MermerDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly ILicenseCryptoService _crypto;

    private const string ServerCacheKey = "Mermer_Server_License_Status";
    private const string ServerModuleId = LicenseCryptoService.ServerModuleId;
    private const string SyncModuleId = LicenseCryptoService.SyncModuleId;

    public ServerLicenseValidationService(
        MermerDbContext db,
        IMemoryCache cache,
        ILicenseCryptoService crypto)
    {
        _db = db;
        _cache = cache;
        _crypto = crypto;
    }

    public async Task<bool> IsServerLicenseValidAsync()
    {
        if (_cache.TryGetValue(ServerCacheKey, out bool isValid))
            return isValid;

        var verifiedModules = await GetVerifiedActiveModulesAsync();
        isValid = verifiedModules.Contains(ServerModuleId);

        _cache.Set(ServerCacheKey, isValid, TimeSpan.FromSeconds(60));
        return isValid;
    }

    public async Task<bool> IsModuleActiveAsync(string moduleName)
    {
        var normalized = moduleName.Trim().ToLowerInvariant();
        string cacheKey = $"Mermer_Module_{normalized}_Status";

        if (_cache.TryGetValue(cacheKey, out bool isActive))
            return isActive;

        var verifiedModules = await GetVerifiedActiveModulesAsync();
        string targetId = normalized switch
        {
            "sync" => SyncModuleId,
            "server" => ServerModuleId,
            "client" => LicenseCryptoService.ClientModuleId,
            "mobile" => LicenseCryptoService.MobileModuleId,
            _ => normalized
        };

        isActive = verifiedModules.Contains(targetId);

        _cache.Set(cacheKey, isActive, TimeSpan.FromSeconds(60));
        return isActive;
    }

    public void InvalidateCache()
    {
        _cache.Remove(ServerCacheKey);
        _cache.Remove("Mermer_Module_sync_Status");
        _cache.Remove("Mermer_Module_server_Status");
        _cache.Remove("Mermer_Module_client_Status");
        _cache.Remove("Mermer_Module_mobile_Status");
    }

    /// <summary>
    /// Возвращает пересечение модулей из ECDSA-подписи и колонки module_id в БД.
    /// Защищает от подделки колонки в БД и сохраняет работу точечной деактивации.
    /// </summary>
    public static HashSet<string> GetEffectiveModules(string? dbModuleId, SignedLicenseData signedData)
    {
        var signedSet = new HashSet<string>(
            signedData.Modules.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(dbModuleId))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var dbParts = dbModuleId.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (dbParts.Contains("all", StringComparer.OrdinalIgnoreCase))
            return signedSet;

        var effective = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in dbParts)
        {
            var mapped = part.ToLowerInvariant() switch
            {
                "server" => ServerModuleId,
                "sync" => SyncModuleId,
                "client" => LicenseCryptoService.ClientModuleId,
                "mobile" => LicenseCryptoService.MobileModuleId,
                _ => part
            };

            if (signedSet.Contains(mapped))
                effective.Add(mapped);
        }

        return effective;
    }

    private async Task<HashSet<string>> GetVerifiedActiveModulesAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var activeRows = await _db.Licenses
            .AsNoTracking()
            .Where(l => l.IsActive && (!l.ValidTill.HasValue || l.ValidTill.Value >= now))
            .Select(l => new { l.Key, l.ModuleId })
            .ToListAsync();

        var modules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in activeRows)
        {
            if (!_crypto.TryValidateKey(row.Key, out var signedData, out _) || signedData == null)
                continue;

            foreach (var mod in GetEffectiveModules(row.ModuleId, signedData))
                modules.Add(mod);
        }

        return modules;
    }
}