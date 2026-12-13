using Mermer.Data.Postgres;
using Mermer.Data.Postgres.Entities;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Mermer.Data.Patcher.Services;

public class EnterpriseImportService
{
    private readonly MermerDbContext _dbContext;

    public EnterpriseImportService(MermerDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task MigratePartnersAsync(string jsonFilePath)
    {
        Console.WriteLine("Начинаем импорт справочника Partner...");

        var existingIds = (await _dbContext.Partners.Select(x => x.Id).ToListAsync()).ToHashSet();

        using var stream = File.OpenRead(jsonFilePath);
        using var reader = new StreamReader(stream);

        var batch = new List<PartnerEntity>();
        var processedIds = new HashSet<Guid>();
        string? line;
        int totalImported = 0;
        int skipped = 0;

        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (IsTargetDocType(root, "Partner"))
            {
                var targetContainer = GetTargetContainer(root);
                if (!TryGetGuidProperty(root, targetContainer, "id", out var partnerId)) continue;
                if (existingIds.Contains(partnerId) || !processedIds.Add(partnerId))
                {
                    skipped++;
                    continue;
                }

                var pgPartner = new PartnerEntity
                {
                    Id = partnerId,
                    Code = GetStringProperty(targetContainer, "code") ?? string.Empty,
                    Name = GetStringProperty(targetContainer, "name") ?? "Без названия",
                    Phone = GetStringProperty(targetContainer, "phone"),
                    Address = GetStringProperty(targetContainer, "address"),
                    Group = GetStringProperty(targetContainer, "group") ?? GetStringProperty(targetContainer, "groupName") ?? string.Empty,
                    Tags = GetStringArrayProperty(targetContainer, "tags") ?? Array.Empty<string>(),
                    IsDisabled = GetBoolProperty(targetContainer, "isDisabled"),
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };

                batch.Add(pgPartner);

                if (batch.Count >= 500)
                {
                    await _dbContext.Partners.AddRangeAsync(batch);
                    await _dbContext.SaveChangesAsync();
                    _dbContext.ChangeTracker.Clear();

                    totalImported += batch.Count;
                    Console.WriteLine($"Сохранено контрагентов: {totalImported}...");
                    batch.Clear();
                }
            }
        }

        if (batch.Any())
        {
            await _dbContext.Partners.AddRangeAsync(batch);
            await _dbContext.SaveChangesAsync();
            _dbContext.ChangeTracker.Clear();
            totalImported += batch.Count;
        }

        Console.WriteLine($"Готово! Всего импортировано Partner: {totalImported} (пропущено существующих: {skipped})");
    }

    public async Task MigrateOfficesAsync(string jsonFilePath)
    {
        Console.WriteLine("Начинаем импорт справочника Офисов (Office)...");

        var existingIds = (await _dbContext.Offices.Select(x => x.Id).ToListAsync()).ToHashSet();

        using var stream = File.OpenRead(jsonFilePath);
        using var reader = new StreamReader(stream);

        var batch = new List<OfficeEntity>();
        var processedIds = new HashSet<Guid>();
        string? line;
        int totalImported = 0;
        int skipped = 0;

        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (IsTargetDocType(root, "Office"))
            {
                var entity = ExtractOfficeEntity(root);
                if (entity != null)
                {
                    if (existingIds.Contains(entity.Id) || !processedIds.Add(entity.Id))
                    {
                        skipped++;
                        continue;
                    }

                    batch.Add(entity);

                    if (batch.Count >= 500)
                    {
                        await _dbContext.AddRangeAsync(batch);
                        await _dbContext.SaveChangesAsync();
                        _dbContext.ChangeTracker.Clear();

                        totalImported += batch.Count;
                        Console.WriteLine($"Сохранено офисов: {totalImported}...");
                        batch.Clear();
                    }
                }
            }
        }

        if (batch.Any())
        {
            await _dbContext.AddRangeAsync(batch);
            await _dbContext.SaveChangesAsync();
            _dbContext.ChangeTracker.Clear();
            totalImported += batch.Count;
        }

        Console.WriteLine($"Готово! Всего импортировано уникальных Офисов: {totalImported} (пропущено существующих: {skipped})");
    }

    public async Task MigrateWarehousesAsync(string jsonFilePath)
    {
        Console.WriteLine("Начинаем импорт справочника Складов (Warehouse)...");

        var existingOfficeIds = (await _dbContext.Offices.Select(o => o.Id).ToListAsync()).ToHashSet();
        var existingWarehouseIds = (await _dbContext.Warehouses.Select(w => w.Id).ToListAsync()).ToHashSet();

        using var stream = File.OpenRead(jsonFilePath);
        using var reader = new StreamReader(stream);

        var batch = new List<WarehouseEntity>();
        var processedIds = new HashSet<Guid>();
        string? line;
        int totalImported = 0;
        int skipped = 0;

        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (IsTargetDocType(root, "Warehouse"))
            {
                var entity = ExtractWarehouseEntity(root, existingOfficeIds);
                if (entity != null)
                {
                    if (existingWarehouseIds.Contains(entity.Id) || !processedIds.Add(entity.Id))
                    {
                        skipped++;
                        continue;
                    }

                    batch.Add(entity);

                    if (batch.Count >= 500)
                    {
                        await _dbContext.AddRangeAsync(batch);
                        await _dbContext.SaveChangesAsync();
                        _dbContext.ChangeTracker.Clear();

                        totalImported += batch.Count;
                        Console.WriteLine($"Сохранено складов: {totalImported}...");
                        batch.Clear();
                    }
                }
            }
        }

        if (batch.Any())
        {
            await _dbContext.AddRangeAsync(batch);
            await _dbContext.SaveChangesAsync();
            _dbContext.ChangeTracker.Clear();
            totalImported += batch.Count;
        }

        Console.WriteLine($"Готово! Всего импортировано уникальных Складов: {totalImported} (пропущено существующих: {skipped})");
    }

    public async Task MigrateDepositoriesAsync(string jsonFilePath)
    {
        Console.WriteLine("Начинаем импорт справочника Касс (Depository)...");

        var existingOfficeIds = (await _dbContext.Offices.Select(o => o.Id).ToListAsync()).ToHashSet();
        var existingDepositoryIds = (await _dbContext.Depositories.Select(d => d.Id).ToListAsync()).ToHashSet();

        using var stream = File.OpenRead(jsonFilePath);
        using var reader = new StreamReader(stream);

        var batch = new List<DepositoryEntity>();
        var processedIds = new HashSet<Guid>();
        string? line;
        int totalImported = 0;
        int skipped = 0;

        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (IsTargetDocType(root, "Depository"))
            {
                var entity = ExtractDepositoryEntity(root, existingOfficeIds);
                if (entity != null)
                {
                    if (existingDepositoryIds.Contains(entity.Id) || !processedIds.Add(entity.Id))
                    {
                        skipped++;
                        continue;
                    }

                    batch.Add(entity);

                    if (batch.Count >= 500)
                    {
                        await _dbContext.AddRangeAsync(batch);
                        await _dbContext.SaveChangesAsync();
                        _dbContext.ChangeTracker.Clear();

                        totalImported += batch.Count;
                        Console.WriteLine($"Сохранено касс: {totalImported}...");
                        batch.Clear();
                    }
                }
            }
        }

        if (batch.Any())
        {
            await _dbContext.AddRangeAsync(batch);
            await _dbContext.SaveChangesAsync();
            _dbContext.ChangeTracker.Clear();
            totalImported += batch.Count;
        }

        Console.WriteLine($"Готово! Всего импортировано уникальных Касс: {totalImported} (пропущено существующих: {skipped})");
    }

    public async Task MigrateCurrenciesAsync(string jsonFilePath)
    {
        Console.WriteLine("Начинаем импорт справочника Валют (Currency) и Курсов...");

        var existingCurrencyIds = (await _dbContext.Currencies.Select(c => c.Id).ToListAsync()).ToHashSet();
        var existingRateIds = (await _dbContext.CurrencyRates.Select(r => r.Id).ToListAsync()).ToHashSet();

        using var stream = File.OpenRead(jsonFilePath);
        using var reader = new StreamReader(stream);

        var currencyBatch = new List<CurrencyEntity>();
        var ratesBatch = new List<CurrencyRateEntity>();
        var processedCurrencyIds = new HashSet<Guid>();
        var processedRateIds = new HashSet<Guid>();

        string? line;
        int totalImportedCurrencies = 0;
        int totalImportedRates = 0;

        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (IsTargetDocType(root, "Currency"))
            {
                var targetContainer = GetTargetContainer(root);
                if (!TryGetGuidProperty(root, targetContainer, "id", out var currencyId)) continue;

                if (!existingCurrencyIds.Contains(currencyId) && processedCurrencyIds.Add(currencyId))
                {
                    var currency = new CurrencyEntity
                    {
                        Id = currencyId,
                        Name = GetStringProperty(targetContainer, "name") ?? "Unknown",
                        Decimals = targetContainer.TryGetProperty("decimals", out var dec) && dec.ValueKind == JsonValueKind.Number ? dec.GetInt32() : 2,
                        IsDefault = GetBoolProperty(targetContainer, "isDefault"),
                        Description = GetStringProperty(targetContainer, "description"),
                        IsDisabled = GetBoolProperty(targetContainer, "isDisabled"),
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow
                    };

                    currencyBatch.Add(currency);
                }

                ExtractCurrencyRates(root, targetContainer, currencyId, ratesBatch, processedRateIds, existingRateIds);

                if (currencyBatch.Count >= 100 || ratesBatch.Count >= 500)
                {
                    if (currencyBatch.Any())
                    {
                        await _dbContext.Currencies.AddRangeAsync(currencyBatch);
                        totalImportedCurrencies += currencyBatch.Count;
                        currencyBatch.Clear();
                    }

                    if (ratesBatch.Any())
                    {
                        await _dbContext.Set<CurrencyRateEntity>().AddRangeAsync(ratesBatch);
                        totalImportedRates += ratesBatch.Count;
                        ratesBatch.Clear();
                    }

                    await _dbContext.SaveChangesAsync();
                    _dbContext.ChangeTracker.Clear();
                }
            }
        }

        if (currencyBatch.Any())
        {
            await _dbContext.Currencies.AddRangeAsync(currencyBatch);
            totalImportedCurrencies += currencyBatch.Count;
        }

        if (ratesBatch.Any())
        {
            await _dbContext.Set<CurrencyRateEntity>().AddRangeAsync(ratesBatch);
            totalImportedRates += ratesBatch.Count;
        }

        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        Console.WriteLine($"Готово! Новых валют: {totalImportedCurrencies}, Новых курсов: {totalImportedRates}");
    }

    // =========================================================================
    // ИМПОРТ РОЛЕЙ (ROLES)
    // =========================================================================
    public async Task MigrateRolesAsync(string jsonFilePath)
    {
        Console.WriteLine("Начинаем умную агрегацию справочника Ролей (Role)...");

        using var stream = File.OpenRead(jsonFilePath);
        using var reader = new StreamReader(stream);

        var roleMap = new Dictionary<Guid, RoleEntity>();
        string? line;

        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (IsTargetDocType(root, "Role"))
            {
                var targetContainer = GetTargetContainer(root);
                if (!TryGetGuidProperty(root, targetContainer, "id", out var roleId)) continue;

                if (!roleMap.TryGetValue(roleId, out var role))
                {
                    role = new RoleEntity
                    {
                        Id = roleId,
                        Name = "Без названия",
                        AuthorizationsJson = "{}",
                        AccountPrivilegesJson = "{}",
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow
                    };
                    roleMap[roleId] = role;
                }

                var name = GetStringProperty(targetContainer, "name") ?? GetStringProperty(root, "name");
                if (!string.IsNullOrWhiteSpace(name)) role.Name = name;

                var desc = GetStringProperty(targetContainer, "description") ?? GetStringProperty(root, "description");
                if (desc != null) role.Description = desc;

                if (TryGetBoolProperty(targetContainer, "isDisabled", out var dis) || TryGetBoolProperty(root, "isDisabled", out dis))
                    role.IsDisabled = dis;

                var authJson = ExtractJsonObjectOrString(targetContainer, "authorizations")
                            ?? ExtractJsonObjectOrString(root, "authorizations");
                if (!string.IsNullOrWhiteSpace(authJson) && authJson != "{}")
                    role.AuthorizationsJson = authJson;

                var accJson = ExtractJsonObjectOrString(targetContainer, "accountPrivileges")
                           ?? ExtractJsonObjectOrString(root, "accountPrivileges");
                if (!string.IsNullOrWhiteSpace(accJson) && accJson != "{}")
                    role.AccountPrivilegesJson = accJson;
            }
        }

        int added = 0;
        int updated = 0;

        foreach (var role in roleMap.Values)
        {
            var existing = await _dbContext.Roles.FirstOrDefaultAsync(r => r.Id == role.Id);
            if (existing == null)
            {
                _dbContext.Roles.Add(role);
                added++;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(role.Name) && role.Name != "Без названия") existing.Name = role.Name;
                if (!string.IsNullOrWhiteSpace(role.Description)) existing.Description = role.Description;
                if (role.AuthorizationsJson != "{}" && !string.IsNullOrWhiteSpace(role.AuthorizationsJson)) existing.AuthorizationsJson = role.AuthorizationsJson;
                if (role.AccountPrivilegesJson != "{}" && !string.IsNullOrWhiteSpace(role.AccountPrivilegesJson)) existing.AccountPrivilegesJson = role.AccountPrivilegesJson;
                existing.IsDisabled = role.IsDisabled;
                existing.UpdatedAt = DateTimeOffset.UtcNow;
                updated++;
            }
        }

        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        Console.WriteLine($"Готово! Ролей добавлено: {added}, обновлено: {updated}");
    }

    // =========================================================================
    // ИМПОРТ ПОЛЬЗОВАТЕЛЕЙ (USERS)
    // =========================================================================
    public async Task MigrateUsersAsync(string jsonFilePath)
    {
        Console.WriteLine("Начинаем умную агрегацию справочника Пользователей (User)...");

        using var stream = File.OpenRead(jsonFilePath);
        using var reader = new StreamReader(stream);

        var userMap = new Dictionary<Guid, UserEntity>();
        string? line;

        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (IsTargetDocType(root, "User"))
            {
                var targetContainer = GetTargetContainer(root);
                if (!TryGetGuidProperty(root, targetContainer, "id", out var id)) continue;

                if (!userMap.TryGetValue(id, out var user))
                {
                    user = new UserEntity
                    {
                        Id = id,
                        Username = string.Empty,
                        Roles = new List<string>(),
                        AccountPrivilegesJson = "{}",
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow
                    };
                    userMap[id] = user;
                }

                string? username = GetStringProperty(targetContainer, "username")
                                ?? GetStringProperty(targetContainer, "userName")
                                ?? GetStringProperty(root, "username")
                                ?? GetStringProperty(root, "userName");
                if (!string.IsNullOrWhiteSpace(username)) user.Username = username;

                string? password = GetStringProperty(targetContainer, "password")
                                ?? GetStringProperty(root, "password");
                if (!string.IsNullOrWhiteSpace(password)) user.Password = password;

                if (TryGetBoolProperty(targetContainer, "isAdmin", out var isAdmin) || TryGetBoolProperty(root, "isAdmin", out isAdmin))
                    user.IsAdmin = isAdmin;

                if (TryGetBoolProperty(targetContainer, "isDisabled", out var isDisabled) || TryGetBoolProperty(root, "isDisabled", out isDisabled))
                    user.IsDisabled = isDisabled;

                var desc = GetStringProperty(targetContainer, "description") ?? GetStringProperty(root, "description");
                if (desc != null) user.Description = desc;

                // Извлечение списка ролей (roles: ["Admin", "Seller"])
                var rolesArr = GetStringArrayProperty(targetContainer, "roles") ?? GetStringArrayProperty(root, "roles");
                if (rolesArr != null && rolesArr.Length > 0)
                {
                    user.Roles = rolesArr.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                }

                // Извлечение прав (accountPrivileges)
                var accJson = ExtractJsonObjectOrString(targetContainer, "accountPrivileges")
                           ?? ExtractJsonObjectOrString(root, "accountPrivileges");
                if (!string.IsNullOrWhiteSpace(accJson) && accJson != "{}")
                {
                    user.AccountPrivilegesJson = accJson;
                }
            }
        }

        var validUsers = userMap.Values.Where(u => !string.IsNullOrWhiteSpace(u.Username)).ToList();

        int added = 0;
        int updated = 0;

        foreach (var user in validUsers)
        {
            var existing = await _dbContext.Users.FirstOrDefaultAsync(u => u.Id == user.Id || u.Username.ToLower() == user.Username.ToLower());
            if (existing == null)
            {
                _dbContext.Users.Add(user);
                added++;
            }
            else
            {
                // Дополняем существующего пользователя ролями и правами
                existing.Username = user.Username;
                if (!string.IsNullOrEmpty(user.Password)) existing.Password = user.Password;
                existing.IsAdmin = user.IsAdmin;
                existing.IsDisabled = user.IsDisabled;
                if (user.Roles != null && user.Roles.Count > 0) existing.Roles = user.Roles;
                if (user.AccountPrivilegesJson != "{}" && !string.IsNullOrWhiteSpace(user.AccountPrivilegesJson)) existing.AccountPrivilegesJson = user.AccountPrivilegesJson;
                existing.UpdatedAt = DateTimeOffset.UtcNow;
                updated++;
            }
        }

        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        Console.WriteLine($"Готово! Пользователей добавлено: {added}, обновлено: {updated}");
    }

    #region Вспомогательные методы
    private static bool IsTargetDocType(JsonElement root, string targetDocType)
    {
        if (root.ValueKind != JsonValueKind.Object) return false;

        if (root.TryGetProperty("docType", out var dt) && dt.ValueKind == JsonValueKind.String)
            return string.Equals(dt.GetString(), targetDocType, StringComparison.OrdinalIgnoreCase);

        if (root.TryGetProperty("patch", out var patch) && patch.ValueKind == JsonValueKind.Object &&
            patch.TryGetProperty("docType", out var pdt) && pdt.ValueKind == JsonValueKind.String)
            return string.Equals(pdt.GetString(), targetDocType, StringComparison.OrdinalIgnoreCase);

        return false;
    }

    private static OfficeEntity? ExtractOfficeEntity(JsonElement root)
    {
        var targetContainer = GetTargetContainer(root);
        if (!TryGetGuidProperty(root, targetContainer, "id", out var id)) return null;

        return new OfficeEntity
        {
            Id = id,
            Name = GetStringProperty(targetContainer, "name") ?? "Без названия",
            Region = GetStringProperty(targetContainer, "region"),
            Description = GetStringProperty(targetContainer, "description"),
            IsDisabled = GetBoolProperty(targetContainer, "isDisabled"),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    private static WarehouseEntity? ExtractWarehouseEntity(JsonElement root, HashSet<Guid> existingOfficeIds)
    {
        var targetContainer = GetTargetContainer(root);
        if (!TryGetGuidProperty(root, targetContainer, "id", out var id)) return null;

        Guid? officeId = null;
        if (TryGetGuidProperty(root, targetContainer, "officeId", out var rawOfficeId) && existingOfficeIds.Contains(rawOfficeId))
            officeId = rawOfficeId;

        return new WarehouseEntity
        {
            Id = id,
            OfficeId = officeId,
            Name = GetStringProperty(targetContainer, "name") ?? string.Empty,
            Description = GetStringProperty(targetContainer, "description"),
            IsDisabled = GetBoolProperty(targetContainer, "isDisabled"),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    private static DepositoryEntity? ExtractDepositoryEntity(JsonElement root, HashSet<Guid> existingOfficeIds)
    {
        var targetContainer = GetTargetContainer(root);
        if (!TryGetGuidProperty(root, targetContainer, "id", out var id)) return null;

        Guid? officeId = null;
        if (TryGetGuidProperty(root, targetContainer, "officeId", out var rawOfficeId) && existingOfficeIds.Contains(rawOfficeId))
            officeId = rawOfficeId;

        return new DepositoryEntity
        {
            Id = id,
            OfficeId = officeId,
            Name = GetStringProperty(targetContainer, "name") ?? string.Empty,
            Description = GetStringProperty(targetContainer, "description"),
            IsDisabled = GetBoolProperty(targetContainer, "isDisabled"),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
    }

    private static void ExtractCurrencyRates(
        JsonElement root,
        JsonElement targetContainer,
        Guid currencyId,
        List<CurrencyRateEntity> ratesBatch,
        HashSet<Guid> processedRateIds,
        HashSet<Guid> existingRateIds)
    {
        JsonElement subList = default;
        if (targetContainer.TryGetProperty("subListPatches", out var slP)) subList = slP;
        else if (root.TryGetProperty("patch", out var p) && p.TryGetProperty("subListPatches", out var slP2)) subList = slP2;

        if (subList.ValueKind == JsonValueKind.Object && subList.TryGetProperty("rates", out var ratesArray) && ratesArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var rateItem in ratesArray.EnumerateArray())
            {
                if (!rateItem.TryGetProperty("id", out var idProp) || !Guid.TryParse(idProp.GetString(), out var rateId))
                    continue;

                if (existingRateIds.Contains(rateId) || !processedRateIds.Add(rateId)) continue;

                JsonElement props = rateItem;
                if (rateItem.TryGetProperty("propertyPatches", out var pProps) && pProps.ValueKind == JsonValueKind.Object)
                    props = pProps;

                DateTime validFrom = DateTime.UtcNow;
                if (props.TryGetProperty("validFrom", out var vfProp) && vfProp.ValueKind == JsonValueKind.String)
                {
                    if (DateTimeOffset.TryParse(vfProp.GetString()?.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
                        validFrom = dto.DateTime;
                }

                decimal multiplier = 1m;
                if (props.TryGetProperty("multiplier", out var mProp) && mProp.ValueKind == JsonValueKind.Number)
                    multiplier = mProp.GetDecimal();

                decimal divider = 1m;
                if (props.TryGetProperty("divider", out var dProp) && dProp.ValueKind == JsonValueKind.Number)
                    divider = dProp.GetDecimal();

                ratesBatch.Add(new CurrencyRateEntity
                {
                    Id = rateId,
                    CurrencyId = currencyId,
                    ValidFrom = DateTime.SpecifyKind(validFrom, DateTimeKind.Utc),
                    Multiplier = multiplier,
                    Divider = divider,
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
        }
    }

    private static JsonElement GetTargetContainer(JsonElement root)
    {
        if (root.TryGetProperty("patch", out var patch) && patch.ValueKind == JsonValueKind.Object)
        {
            if (patch.TryGetProperty("propertyPatches", out var props) && props.ValueKind == JsonValueKind.Object)
                return props;
            return patch;
        }
        return root;
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            value = default;
            return false;
        }

        if (element.TryGetProperty(propertyName, out value)) return true;

        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryGetGuidProperty(JsonElement root, JsonElement container, string propertyName, out Guid result)
    {
        result = Guid.Empty;
        if (TryGetPropertyCaseInsensitive(container, propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
            return Guid.TryParse(prop.GetString(), out result);

        if (root.TryGetProperty("patch", out var patch) && patch.ValueKind == JsonValueKind.Object &&
            TryGetPropertyCaseInsensitive(patch, propertyName, out var patchProp) && patchProp.ValueKind == JsonValueKind.String)
            return Guid.TryParse(patchProp.GetString(), out result);

        if (TryGetPropertyCaseInsensitive(root, propertyName, out var rootProp) && rootProp.ValueKind == JsonValueKind.String)
            return Guid.TryParse(rootProp.GetString(), out result);

        return false;
    }

    private static string? GetStringProperty(JsonElement container, string propertyName)
    {
        if (TryGetPropertyCaseInsensitive(container, propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString();
        return null;
    }

    private static string[]? GetStringArrayProperty(JsonElement container, string propertyName)
    {
        if (TryGetPropertyCaseInsensitive(container, propertyName, out var prop) && prop.ValueKind == JsonValueKind.Array)
        {
            return prop.EnumerateArray()
                       .Where(x => x.ValueKind == JsonValueKind.String)
                       .Select(x => x.GetString()!)
                       .ToArray();
        }
        return null;
    }

    private static bool GetBoolProperty(JsonElement container, string propertyName)
    {
        if (TryGetBoolProperty(container, propertyName, out bool val))
            return val;
        return false;
    }

    private static bool TryGetBoolProperty(JsonElement container, string propertyName, out bool result)
    {
        result = false;
        if (TryGetPropertyCaseInsensitive(container, propertyName, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.True) { result = true; return true; }
            if (prop.ValueKind == JsonValueKind.False) { result = false; return true; }
        }
        return false;
    }

    private static string? ExtractJsonObjectOrString(JsonElement container, string propertyName)
    {
        if (TryGetPropertyCaseInsensitive(container, propertyName, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.Object)
                return prop.GetRawText();
            if (prop.ValueKind == JsonValueKind.String)
                return prop.GetString();
        }
        return null;
    }
    #endregion
}