using Mermer.Data.Postgres;
using Mermer.Data.Postgres.Entities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ConstrainedExecution;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Mermer.Api.Endpoints;

public static class StockSlipsEndpoints
{
    public static void MapStockSlipsEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/catalog").WithTags("Catalog");

        // --- СПИСОК СКЛАДСКИХ ОРДЕРОВ ---
        group.MapGet("/slips", async (HttpRequest req, MermerDbContext db, CancellationToken ct) =>
        {
            try
            {
                var defCur = await db.Currencies.AsNoTracking().FirstOrDefaultAsync(c => c.IsDefault, ct)
                             ?? await db.Currencies.AsNoTracking().FirstOrDefaultAsync(ct);
                var defCurId = defCur?.Id.ToString() ?? "00000000-0000-0000-0000-000000000001";
                

                object[] convertions;
                try
                {
                    convertions = await GetCurrencyConvertionsAsync(db, DateTime.UtcNow, ct);
                }
                catch
                {
                    convertions = Array.Empty<object>();
                }

                if (convertions == null || convertions.Length == 0)
                {
                    convertions = new object[]
                    {
                        new { CurrencyId = defCurId, Multiplier = 1m, Divider = 1m }
                    };
                }

                var allRates = await db.CurrencyRates
            .AsNoTracking()
            .OrderByDescending(r => r.ValidFrom)
            .ToListAsync(ct);

                decimal ConvertToUsd(decimal amount, Guid? curId, DateTimeOffset docDate)
                {
                    if (amount == 0m || curId == null || curId.ToString() == defCurId) return amount;
                    var d = docDate.UtcDateTime.Date;
                    var rate = allRates.FirstOrDefault(r => r.CurrencyId == curId.Value && r.ValidFrom.Date <= d)
                               ?? allRates.FirstOrDefault(r => r.CurrencyId == curId.Value);
                    if (rate != null && rate.Divider != 0m)
                        return amount * rate.Multiplier / rate.Divider;
                    return amount;
                }

                string? fromStr = req.Query["from"].FirstOrDefault();
                string? tillStr = req.Query["till"].FirstOrDefault();
                string? warehouseId = req.Query["warehouseId"].FirstOrDefault();

                DateTimeOffset startDate = !string.IsNullOrEmpty(fromStr)
                    ? ParseSafeFilterOffset(fromStr, isTill: false)
                    : DateTimeOffset.MinValue;

                DateTimeOffset endDate = !string.IsNullOrEmpty(tillStr)
                    ? ParseSafeFilterOffset(tillStr, isTill: true, fromRaw: fromStr)
                    : DateTimeOffset.MaxValue;

                var slipsQuery = db.StockSlips
                    .AsNoTracking()
                    .Where(s => s.Date >= startDate && s.Date <= endDate);

                if (Guid.TryParse(warehouseId, out var wGuid))
                    slipsQuery = slipsQuery.Where(s => s.WarehouseId == wGuid);

                var rawSlips = await slipsQuery
                    .OrderByDescending(s => s.Date)
                    .Select(s => new
                    {
                        s.Id,
                        s.Code,
                        s.Date,
                        s.SlipType,
                        s.WarehouseId,
                        s.UserId,
                        s.IsCompleted,
                        s.DisplayTotal,
                        s.Description,
                        s.Tags
                    })
                    .ToListAsync(ct);

                if (!rawSlips.Any())
                {
                    return Results.Ok(Array.Empty<object>());
                }

                var slipIds = rawSlips.Select(x => x.Id).ToList();
                var allLines = await db.StockSlipLines
                    .AsNoTracking()
                    .Where(l => slipIds.Contains(l.StockSlipId))
                    .Select(l => new
                    {
                        l.Id,
                        l.StockSlipId,
                        l.StockId,
                        l.UnitId,
                        l.CurrencyId,
                        l.Quantity,
                        l.Price,
                        l.ActionTotal,
                        l.SortOrder
                    })
                    .ToListAsync(ct);

                var linesGrouped = allLines
                    .GroupBy(l => l.StockSlipId)
                    .ToDictionary(g => g.Key, g => g.ToList());

                var result = rawSlips.Select(s =>
                {
                    var linesList = new List<object>();
                    var unitConvertionsDict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

                    linesGrouped.TryGetValue(s.Id, out var slipLines);
                    decimal totalUsd = 0m;

                    // Если строки есть и в них реально посчитана сумма — отдаем их
                    if (slipLines != null && slipLines.Any())
                    {
                        foreach (var l in slipLines)
                        {
                            var sId = l.StockId?.ToString() ?? Guid.Empty.ToString();
                            var uId = l.UnitId?.ToString() ?? Guid.Empty.ToString();
                            decimal lineTotalOriginal = l.ActionTotal != 0m ? l.ActionTotal : (l.Quantity * l.Price);
                            decimal lineTotalUsd = ConvertToUsd(lineTotalOriginal, l.CurrencyId, s.Date);
                            totalUsd += lineTotalUsd;

                            linesList.Add(new
                            {
                                Id = l.Id.ToString(),
                                StockSlipId = s.Id.ToString(),
                                StockId = sId,
                                UnitId = uId,
                                CurrencyId = l.CurrencyId?.ToString() ?? defCurId,
                                Quantity = l.Quantity > 0m ? l.Quantity : 1m,
                                ActionQuantity = l.Quantity > 0m ? l.Quantity : 1m,
                                Price = l.Price > 0m ? l.Price : lineTotalOriginal,
                                Total = lineTotalUsd,
                                ActionTotal = lineTotalUsd,
                                SortOrder = l.SortOrder
                            });

                            string convKey = $"{sId}_{uId}";
                            if (!unitConvertionsDict.ContainsKey(convKey))
                            {
                                unitConvertionsDict[convKey] = new
                                {
                                    StockId = sId,
                                    UnitId = uId,
                                    Multiplier = 1m,
                                    Divider = 1m
                                };
                            }
                        }
                    }
                    // Если строк нет ИЛИ в строках нули, но в шапке накладной есть DisplayTotal
                    else if (s.DisplayTotal > 0m)
                    {
                        var dummyStockId = (slipLines?.FirstOrDefault()?.StockId ?? Guid.Empty).ToString();
                        var dummyUnitId = (slipLines?.FirstOrDefault()?.UnitId ?? Guid.Empty).ToString();

                        linesList.Add(new
                        {
                            Id = Guid.NewGuid().ToString(),
                            StockSlipId = s.Id.ToString(),
                            StockId = dummyStockId,
                            UnitId = dummyUnitId,
                            CurrencyId = defCurId,
                            Quantity = 1m,
                            ActionQuantity = 1m,
                            Price = s.DisplayTotal,
                            Total = s.DisplayTotal,
                            ActionTotal = s.DisplayTotal,
                            SortOrder = 0
                        });

                        string convKey = $"{dummyStockId}_{dummyUnitId}";
                        unitConvertionsDict[convKey] = new
                        {
                            StockId = dummyStockId,
                            UnitId = dummyUnitId,
                            Multiplier = 1m,
                            Divider = 1m
                        };
                    }

                    if (s.DisplayTotal > 0m && !linesList.Any())
                        totalUsd = s.DisplayTotal;

                    decimal finalTotal = Math.Round(totalUsd, 2, MidpointRounding.AwayFromZero);


                    return new
                    {
                        Id = s.Id.ToString(),
                        Code = s.Code ?? string.Empty,
                        Date = s.Date.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss"),
                        SlipType = s.SlipType,
                        Type = s.SlipType,
                        WarehouseId = s.WarehouseId?.ToString(),
                        UserId = s.UserId?.ToString(),
                        UserName = "admin",
                        TransactionUserName = "admin",
                        IsCompleted = s.IsCompleted,
                        IsDisabled = false,
                        Group = string.Empty,
                        Tags = s.Tags != null ? s.Tags.ToList() : new List<string>(),
                        Description = s.Description ?? string.Empty,

                        Total = finalTotal,
                        DisplayTotal = finalTotal,
                        ActionTotal = finalTotal,

                        DisplayCurrencyId = defCurId,
                        Lines = linesList,
                        StockUnitConvertions = unitConvertionsDict.Values.ToList(),
                        CurrencyConvertions = convertions
                    };
                });

                return Results.Ok(result);
            }
            catch (Exception ex)
            {
                return Results.Problem(detail: ex.ToString(), statusCode: 500);
            }
        });

        // --- ПОЛУЧЕНИЕ ПО ID ---
        group.MapGet("/slips/{id}", async (string id, MermerDbContext db, CancellationToken ct) =>
        {
            try
            {
                if (!Guid.TryParse(id, out var guid)) return Results.NotFound();

                var s = await db.StockSlips
                    .AsNoTracking()
                    .Include(x => x.Lines)
                    .FirstOrDefaultAsync(x => x.Id == guid, ct);

                if (s == null) return Results.NotFound();

                // 1. Ищем базовую валюту системы
                var baseCur = await db.Currencies.AsNoTracking()
                                  .Where(c => !c.IsDisabled && c.Name.Contains("TMT"))
                                  .OrderBy(c => c.Id)
                                  .FirstOrDefaultAsync(ct)
                              ?? await db.Currencies.AsNoTracking()
                                  .Where(c => c.IsDefault && !c.IsDisabled)
                                  .OrderBy(c => c.Id)
                                  .FirstOrDefaultAsync(ct)
                              ?? await db.Currencies.AsNoTracking()
                                  .Where(c => !c.IsDisabled)
                                  .OrderBy(c => c.Id)
                                  .FirstOrDefaultAsync(ct);

                var baseCurId = baseCur?.Id.ToString() ?? "00000000-0000-0000-0000-000000000001";

                // 2. Безопасное получение курсов
                object[] convertions;
                try
                {
                    DateTime docDate = s.Date != default ? s.Date.UtcDateTime : DateTime.UtcNow;
                    convertions = await GetCurrencyConvertionsAsync(db, docDate, ct);
                    if (convertions == null || convertions.Length == 0)
                    {
                        convertions = await GetCurrencyConvertionsAsync(db, DateTime.UtcNow, ct);
                    }
                }
                catch
                {
                    convertions = new object[]
                    {
                        new { CurrencyId = baseCurId, Multiplier = 1m, Divider = 1m }
                    };
                }

                // 3. Подгружаем справочники для товаров и единиц, присутствующих в строках
                var rawLines = s.Lines?.OrderBy(l => l.SortOrder).ToList() ?? new List<StockSlipLineEntity>();
                var requiredStockGuids = rawLines.Where(l => l.StockId.HasValue).Select(l => l.StockId!.Value).Distinct().ToList();
                var requiredUnitGuids = rawLines.Where(l => l.UnitId.HasValue).Select(l => l.UnitId!.Value).Distinct().ToList();

                var stocksDict = await db.Stocks.AsNoTracking()
                    .Where(st => requiredStockGuids.Contains(st.Id))
                    .ToDictionaryAsync(st => st.Id, st => new { st.Code, st.Name }, ct);

                var unitsDict = await db.StockUnits.AsNoTracking()
                    .Where(u => requiredUnitGuids.Contains(u.Id))
                    .ToDictionaryAsync(u => u.Id, u => u.Name, ct);

                // Дефолтные значения на случай пустых или битых связей
                var defaultStock = await db.Stocks.AsNoTracking().OrderBy(x => x.Id).FirstOrDefaultAsync(x => !x.IsDisabled, ct);
                var defaultStockId = defaultStock?.Id.ToString() ?? Guid.Empty.ToString();

                var defaultUnit = await db.StockUnits.AsNoTracking().OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
                var defaultUnitId = defaultUnit?.Id.ToString() ?? Guid.Empty.ToString();
                var defaultUnitName = defaultUnit?.Name ?? string.Empty;

                var unitConvertionsDict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                var linesList = new List<object>(rawLines.Count);

                if (rawLines.Any())
                {
                    foreach (var l in rawLines)
                    {
                        decimal qty = l.Quantity > 0m ? l.Quantity : 1m;
                        decimal actTotal = l.ActionTotal > 0m
                            ? l.ActionTotal
                            : (l.Price > 0m ? (qty * l.Price) : (s.DisplayTotal > 0m && rawLines.Count == 1 ? s.DisplayTotal : 0m));

                        decimal price = l.Price > 0m
                            ? l.Price
                            : (actTotal > 0m ? Math.Round(actTotal / qty, 4) : 0m);

                        Guid stockGuid = l.StockId ?? (Guid.TryParse(defaultStockId, out var dg) ? dg : Guid.Empty);
                        string sId = stockGuid.ToString();

                        stocksDict.TryGetValue(stockGuid, out var stockInfo);
                        string stockCode = stockInfo?.Code ?? string.Empty;
                        string stockName = stockInfo?.Name ?? string.Empty;

                        Guid unitGuid = l.UnitId ?? (Guid.TryParse(defaultUnitId, out var du) ? du : Guid.Empty);
                        string uId = unitGuid.ToString();

                        string unitName = string.Empty;
                        if (l.UnitId.HasValue && unitsDict.TryGetValue(unitGuid, out var resolvedUnitName))
                        {
                            unitName = resolvedUnitName;
                        }
                        else
                        {
                            unitName = defaultUnitName;
                        }

                        string cId = l.CurrencyId?.ToString() ?? s.DisplayCurrencyId?.ToString() ?? baseCurId;

                        linesList.Add(new
                        {
                            Id = l.Id.ToString(),
                            StockSlipId = s.Id.ToString(),
                            StockId = sId,
                            StockCode = stockCode,
                            Code = stockCode,
                            StockName = stockName,
                            Name = stockName,
                            UnitId = uId,
                            UnitName = unitName,
                            CurrencyId = cId,
                            Quantity = qty,
                            ActionQuantity = qty,
                            Price = price,
                            Total = actTotal,
                            ActionTotal = actTotal,
                            SortOrder = l.SortOrder
                        });

                        string convKey = $"{sId}_{uId}";
                        if (!unitConvertionsDict.ContainsKey(convKey))
                        {
                            unitConvertionsDict[convKey] = new
                            {
                                StockId = sId,
                                UnitId = uId,
                                Multiplier = 1m,
                                Divider = 1m
                            };
                        }
                    }
                }
                else if (s.DisplayTotal > 0m)
                {
                    linesList.Add(new
                    {
                        Id = Guid.NewGuid().ToString(),
                        StockSlipId = s.Id.ToString(),
                        StockId = defaultStockId,
                        StockCode = defaultStock?.Code ?? string.Empty,
                        Code = defaultStock?.Code ?? string.Empty,
                        StockName = defaultStock?.Name ?? "Начальный остаток",
                        Name = defaultStock?.Name ?? "Начальный остаток",
                        UnitId = defaultUnitId,
                        UnitName = defaultUnitName,
                        CurrencyId = s.DisplayCurrencyId?.ToString() ?? baseCurId,
                        Quantity = 1m,
                        ActionQuantity = 1m,
                        Price = s.DisplayTotal,
                        Total = s.DisplayTotal,
                        ActionTotal = s.DisplayTotal,
                        SortOrder = 0
                    });

                    string convKey = $"{defaultStockId}_{defaultUnitId}";
                    unitConvertionsDict[convKey] = new
                    {
                        StockId = defaultStockId,
                        UnitId = defaultUnitId,
                        Multiplier = 1m,
                        Divider = 1m
                    };
                }

                decimal calculatedTotal = linesList.Any()
                    ? (s.DisplayTotal > 0m ? s.DisplayTotal : rawLines.Sum(l => l.ActionTotal))
                    : s.DisplayTotal;

                return Results.Ok(new
                {
                    Id = s.Id.ToString(),
                    Code = s.Code ?? string.Empty,
                    Date = s.Date != default ? s.Date.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss") : DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss"),
                    SlipType = s.SlipType,
                    Type = s.SlipType,
                    WarehouseId = s.WarehouseId?.ToString(),
                    UserId = s.UserId?.ToString(),
                    UserName = "admin",
                    TransactionUserName = "admin",
                    IsCompleted = s.IsCompleted,
                    IsDisabled = false,
                    Group = s.GroupName ?? string.Empty,
                    Tags = s.Tags != null ? s.Tags.ToList() : new List<string>(),
                    Description = s.Description ?? string.Empty,

                    Total = calculatedTotal,
                    DisplayTotal = calculatedTotal,
                    ActionTotal = calculatedTotal,

                    DisplayCurrencyId = s.DisplayCurrencyId?.ToString() ?? baseCurId,
                    CurrencyConvertions = convertions,
                    StockUnitConvertions = unitConvertionsDict.Values.ToList(),
                    Lines = linesList
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[GET SLIP BY ID ERROR]: {ex}");
                return Results.Problem(detail: ex.ToString(), statusCode: 500);
            }
        });

        // --- СОХРАНЕНИЕ ---
        Func<HttpRequest, MermerDbContext, Task<IResult>> saveSlipHandler = async (request, db) =>
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync();
            if (string.IsNullOrEmpty(body)) return Results.BadRequest("Empty body");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            string? idStr = GetStringProp(root, "id", "Id");
            Guid slipId = Guid.TryParse(idStr, out var parsedGuid) && parsedGuid != Guid.Empty ? parsedGuid : Guid.NewGuid();
            string? dispCurStr = GetStringProp(root, "displayCurrencyId", "DisplayCurrencyId");
            Guid? dispCurId = Guid.TryParse(dispCurStr, out var pDc) ? pDc : null;

            var existing = await db.StockSlips.Include(s => s.Lines).FirstOrDefaultAsync(p => p.Id == slipId);

            string code = GetStringProp(root, "code", "Code") ?? $"SSLIP-{DateTime.UtcNow:yyMMddHHmmss}";
            string desc = GetStringProp(root, "description", "Description") ?? "";
            string slipType = GetStringProp(root, "slipType", "SlipType", "type", "Type") ?? "StockOpening";
            string groupName = GetStringProp(root, "group", "Group", "groupName", "GroupName") ?? "";

            string? wIdStr = GetStringProp(root, "warehouseId", "WarehouseId");
            Guid? wId = Guid.TryParse(wIdStr, out var parsedW) && parsedW != Guid.Empty ? parsedW : null;

            if (!wId.HasValue)
            {
                var defOffice = await db.Offices.AsNoTracking().FirstOrDefaultAsync(o => !o.IsDisabled);
                var defWh = (defOffice != null
                                ? await db.Warehouses.AsNoTracking().FirstOrDefaultAsync(w => w.OfficeId == defOffice.Id && !w.IsDisabled)
                                : null)
                            ?? await db.Warehouses.AsNoTracking().FirstOrDefaultAsync(w => !w.IsDisabled);

                wId = defWh?.Id;
            }

            DateTimeOffset date = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
            string? dateStr = GetStringProp(root, "date", "Date");
            if (!string.IsNullOrEmpty(dateStr))
            {
                string cleanStr = dateStr;
                int plusIdx = cleanStr.IndexOf('+');
                if (plusIdx > 0) cleanStr = cleanStr.Substring(0, plusIdx);
                int minusIdx = cleanStr.LastIndexOf('-');
                if (minusIdx > 10) cleanStr = cleanStr.Substring(0, minusIdx);
                if (cleanStr.EndsWith("Z", StringComparison.OrdinalIgnoreCase)) cleanStr = cleanStr.Substring(0, cleanStr.Length - 1);

                if (DateTime.TryParse(cleanStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
                {
                    date = new DateTimeOffset(parsedDate.Year, parsedDate.Month, parsedDate.Day, parsedDate.Hour, parsedDate.Minute, parsedDate.Second, TimeSpan.Zero);
                }
            }

            bool isCompleted = GetBoolProp(root, "isCompleted", "IsCompleted");
            decimal displayTotal = GetDecimalProp(root, "displayTotal", "DisplayTotal", "actionTotal", "ActionTotal", "total", "Total");

            var tagsList = ExtractTagsFromRawJson(root);

            var linesList = new List<StockSlipLineEntity>();
            if (TryGetPropCaseInsensitive(root, "lines", out var linesProp) && linesProp.ValueKind == JsonValueKind.Array)
            {
                int sortOrder = 0;
                foreach (var lJson in linesProp.EnumerateArray())
                {
                    decimal qty = GetDecimalProp(lJson, "quantity", "Quantity");
                    decimal price = GetDecimalProp(lJson, "price", "Price");

                    string? lineIdStr = GetStringProp(lJson, "id", "Id");
                    Guid lineGuid = Guid.TryParse(lineIdStr, out var lG) && lG != Guid.Empty ? lG : Guid.NewGuid();

                    string? curIdStr = GetStringProp(lJson, "currencyId", "CurrencyId");
                    Guid? currencyGuid = Guid.TryParse(curIdStr, out var cG) && cG != Guid.Empty ? cG : dispCurId;

                    string? stockIdStr = GetStringProp(lJson, "stockId", "StockId");
                    Guid? stockGuid = Guid.TryParse(stockIdStr, out var sG) ? sG : null;

                    string? unitIdStr = GetStringProp(lJson, "unitId", "UnitId");
                    Guid? unitGuid = Guid.TryParse(unitIdStr, out var uG) ? uG : null;

                    decimal lineTotal = GetDecimalProp(lJson, "total", "Total", "actionTotal", "ActionTotal");
                    if (lineTotal == 0m) lineTotal = qty * price;

                    linesList.Add(new StockSlipLineEntity
                    {
                        Id = lineGuid,
                        StockSlipId = slipId,
                        StockId = stockGuid,
                        CurrencyId = currencyGuid,
                        UnitId = unitGuid,
                        Quantity = qty,
                        ActionQuantity = qty,
                        Price = price,
                        ActionTotal = lineTotal,
                        SortOrder = sortOrder++
                    });
                }
            }

            if (displayTotal == 0m && linesList.Any())
            {
                displayTotal = linesList.Sum(l => l.ActionTotal);
            }

            if (existing == null)
            {
                await db.StockSlips.AddAsync(new StockSlipEntity
                {
                    Id = slipId,
                    Code = code,
                    SlipType = slipType,
                    Date = date,
                    DisplayCurrencyId = dispCurId,
                    WarehouseId = wId,
                    Description = desc,
                    GroupName = groupName,
                    Tags = tagsList.ToArray(),
                    IsCompleted = isCompleted,
                    DisplayTotal = displayTotal,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    Lines = linesList
                });
            }
            else
            {
                existing.Code = code;
                existing.SlipType = slipType;
                existing.WarehouseId = wId;
                existing.DisplayCurrencyId = dispCurId;
                existing.Description = desc;
                existing.GroupName = groupName;
                existing.Tags = tagsList.ToArray();
                existing.IsCompleted = isCompleted;
                existing.DisplayTotal = displayTotal;
                existing.UpdatedAt = DateTimeOffset.UtcNow;

                // 1. Удаляем старые строки из контекста
                if (existing.Lines != null && existing.Lines.Any())
                {
                    db.StockSlipLines.RemoveRange(existing.Lines);
                }

                // 2. Добавляем новые строки в DbSet, чтобы EF пометил их как Added, а не Modified
                if (linesList.Any())
                {
                    await db.StockSlipLines.AddRangeAsync(linesList);
                }
            }

            await db.SaveChangesAsync();
            return Results.Ok(new { id = slipId, code });
        };

        group.MapPost("/slips", saveSlipHandler);
        group.MapPut("/slips/{id}", saveSlipHandler);

        group.MapDelete("/slips/{id}", async (string id, MermerDbContext db) =>
        {
            if (Guid.TryParse(id, out var gId))
            {
                var item = await db.StockSlips.FirstOrDefaultAsync(x => x.Id == gId);
                if (item != null)
                {
                    db.StockSlips.Remove(item);
                    await db.SaveChangesAsync();
                }
            }
            return Results.Ok();
        });

        group.MapGet("/slips/count", async (HttpRequest req, MermerDbContext db, CancellationToken ct) =>
        {
            var query = db.StockSlips.AsNoTracking();

            string? fromStr = req.Query["from"].FirstOrDefault();
            string? tillStr = req.Query["till"].FirstOrDefault();
            string? warehouseId = req.Query["warehouseId"].FirstOrDefault();

            if (!string.IsNullOrEmpty(fromStr))
            {
                var fDate = ParseSafeFilterOffset(fromStr, isTill: false);
                query = query.Where(s => s.Date >= fDate);
            }

            if (!string.IsNullOrEmpty(tillStr))
            {
                var tDate = ParseSafeFilterOffset(tillStr, isTill: true, fromRaw: fromStr);
                query = query.Where(s => s.Date <= tDate);
            }

            if (Guid.TryParse(warehouseId, out var wGuid))
            {
                query = query.Where(s => s.WarehouseId == wGuid);
            }

            var count = await query.CountAsync(ct);
            return Results.Ok(new { count });
        });

        group.MapGet("/slips/facets", async (HttpContext ctx, MermerDbContext db, CancellationToken ct) =>
        {
            string? fields = ctx.Request.Query["fields"].ToString();
            var fieldList = string.IsNullOrEmpty(fields)
                ? new[] { "Date", "Group", "Tags" }
                : fields.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var result = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);

            foreach (var field in fieldList)
            {
                if (field.Equals("Group", StringComparison.OrdinalIgnoreCase) || field.Equals("GroupNames", StringComparison.OrdinalIgnoreCase))
                {
                    var groups = await db.StockSlips
                        .AsNoTracking()
                        .Where(x => !string.IsNullOrEmpty(x.GroupName))
                        .GroupBy(x => x.GroupName!)
                        .Select(g => new { Key = g.Key, Count = g.Count() })
                        .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

                    result[field] = groups;
                }
                else if (field.Equals("Tags", StringComparison.OrdinalIgnoreCase) || field.Equals("TagNames", StringComparison.OrdinalIgnoreCase))
                {
                    var allTags = await db.StockSlips
                        .AsNoTracking()
                        .Where(x => x.Tags != null && x.Tags.Length > 0)
                        .Select(x => x.Tags)
                        .ToListAsync(ct);

                    var tagCounts = allTags
                        .SelectMany(t => t!)
                        .Where(t => !string.IsNullOrWhiteSpace(t))
                        .GroupBy(t => t.Trim(), StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.Count());

                    result[field] = tagCounts;
                }
                else if (field.Equals("Date", StringComparison.OrdinalIgnoreCase))
                {
                    var todayUtc = DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc);
                    var todayStart = new DateTimeOffset(todayUtc, TimeSpan.Zero);
                    var tomorrowStart = todayStart.AddDays(1);
                    var yesterdayStart = todayStart.AddDays(-1);

                    int diff = (7 + ((int)todayUtc.DayOfWeek - (int)DayOfWeek.Monday)) % 7;
                    var weekStart = todayStart.AddDays(-diff);
                    var pastWeekStart = weekStart.AddDays(-7);

                    var monthStart = new DateTimeOffset(new DateTime(todayUtc.Year, todayUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc), TimeSpan.Zero);
                    var pastMonthStart = monthStart.AddMonths(-1);

                    var countToday = await db.StockSlips.CountAsync(s => s.Date >= todayStart && s.Date < tomorrowStart, ct);
                    var countYesterday = await db.StockSlips.CountAsync(s => s.Date >= yesterdayStart && s.Date < todayStart, ct);
                    var countWeek = await db.StockSlips.CountAsync(s => s.Date >= weekStart && s.Date < tomorrowStart, ct);
                    var countPastWeek = await db.StockSlips.CountAsync(s => s.Date >= pastWeekStart && s.Date < weekStart, ct);
                    var countMonth = await db.StockSlips.CountAsync(s => s.Date >= monthStart && s.Date < tomorrowStart, ct);
                    var countPastMonth = await db.StockSlips.CountAsync(s => s.Date >= pastMonthStart && s.Date < monthStart, ct);
                    var countAll = await db.StockSlips.CountAsync(ct);

                    var dateFacets = new Dictionary<string, int>
                    {
                        { "#Today", countToday },
                        { "#Yesturday", countYesterday },
                        { "#Yesterday", countYesterday },
                        { "#This Week", countWeek },
                        { "#Past Week", countPastWeek },
                        { "#This Month", countMonth },
                        { "#Past Month", countPastMonth },
                        { "#All Records", countAll }
                    };
                    result[field] = dateFacets;
                }
                else
                {
                    result[field] = new Dictionary<string, int>();
                }
            }

            return Results.Ok(result);
        });
    }

    #region Safe Date Helpers
    private static DateTimeOffset ParseCleanDateOffset(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);

        raw = raw.Replace(" ", "+").Trim();
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return new DateTimeOffset(dto.DateTime, TimeSpan.Zero);

        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return new DateTimeOffset(dt, TimeSpan.Zero);

        return new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
    }

    private static DateTimeOffset ParseSafeFilterOffset(string raw, bool isTill = false, string? fromRaw = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return isTill
                ? new DateTimeOffset(2099, 12, 31, 23, 59, 59, TimeSpan.Zero)
                : new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

        raw = raw.Replace(" ", "+").Trim();
        DateTime dt;
        bool parsed = false;

        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
        {
            dt = dto.DateTime;
            parsed = true;
        }
        else if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dtParsed))
        {
            dt = dtParsed;
            parsed = true;
        }
        else
        {
            dt = default;
        }

        if (parsed)
        {
            if (isTill && dt.TimeOfDay == TimeSpan.Zero)
            {
                DateTime fDt = default;
                bool fromParsed = false;
                if (!string.IsNullOrWhiteSpace(fromRaw))
                {
                    var fClean = fromRaw.Replace(" ", "+").Trim();
                    if (DateTimeOffset.TryParse(fClean, CultureInfo.InvariantCulture, DateTimeStyles.None, out var fDto))
                    {
                        fDt = fDto.DateTime;
                        fromParsed = true;
                    }
                    else if (DateTime.TryParse(fClean, CultureInfo.InvariantCulture, DateTimeStyles.None, out var fDtParsed))
                    {
                        fDt = fDtParsed;
                        fromParsed = true;
                    }
                }

                if (fromParsed && dt.Date > fDt.Date)
                {
                    dt = dt.AddTicks(-1);
                }
                else
                {
                    dt = dt.Date.AddDays(1).AddTicks(-1);
                }
            }
            return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc), TimeSpan.Zero);
        }

        return isTill
            ? new DateTimeOffset(2099, 12, 31, 23, 59, 59, TimeSpan.Zero)
            : new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static async Task<object[]> GetCurrencyConvertionsAsync(MermerDbContext db, DateTime docDate, CancellationToken ct)
    {
        // 1. Загружаем активные валюты
        var currencies = await db.Currencies
            .AsNoTracking()
            .Where(c => !c.IsDisabled)
            .ToListAsync(ct);

        // 2. Загружаем все курсы, отсортированные от самых свежих к старым
        var allRates = await db.CurrencyRates
            .AsNoTracking()
            .OrderByDescending(r => r.ValidFrom)
            .ToListAsync(ct);

        var convertions = new List<object>();

        // 3. Для каждой валюты подбираем курс
        foreach (var cur in currencies)
        {
            // Сначала ищем курс на дату документа или ранее; если его нет — берём самый свежий существующий курс
            var matchedRate = allRates.FirstOrDefault(r => r.CurrencyId == cur.Id && r.ValidFrom <= docDate.Date)
                              ?? allRates.FirstOrDefault(r => r.CurrencyId == cur.Id);

            decimal mult = matchedRate?.Multiplier ?? 1m;
            decimal div = matchedRate?.Divider ?? 1m;
            if (div == 0m) div = 1m;
            if (mult == 0m) mult = 1m;

            convertions.Add(new
            {
                CurrencyId = cur.Id.ToString(),
                Multiplier = mult,
                Divider = div
            });
        }

        return convertions.ToArray();
    }

    private static List<string> ExtractTagsFromRawJson(JsonElement root)
    {
        var list = new List<string>();
        if (!root.TryGetProperty("tags", out var tagsProp) &&
            !root.TryGetProperty("Tags", out tagsProp))
        {
            return list;
        }

        if (tagsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tagsProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
                }
            }
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool TryGetPropCaseInsensitive(JsonElement element, string propName, out JsonElement value)
    {
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, propName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string? GetStringProp(JsonElement element, params string[] propNames)
    {
        foreach (var name in propNames)
        {
            if (TryGetPropCaseInsensitive(element, name, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString();
        }
        return null;
    }

    private static decimal GetDecimalProp(JsonElement element, params string[] propNames)
    {
        foreach (var name in propNames)
        {
            if (TryGetPropCaseInsensitive(element, name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number) return prop.GetDecimal();
                if (prop.ValueKind == JsonValueKind.String && decimal.TryParse(prop.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var val))
                    return val;
            }
        }
        return 0m;
    }

    private static bool GetBoolProp(JsonElement element, params string[] propNames)
    {
        foreach (var name in propNames)
        {
            if (TryGetPropCaseInsensitive(element, name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.True) return true;
                if (prop.ValueKind == JsonValueKind.False) return false;
            }
        }
        return false;
    }
    #endregion
}