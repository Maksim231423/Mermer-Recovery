using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Mermer.Data.Postgres;
using Mermer.Data.Postgres.Abstractions;
using Mermer.Data.Postgres.Entities;

namespace Mermer.Api.Endpoints;

public static class StocksEndpoints
{
    public static IEndpointRouteBuilder MapStocksEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/stocks").WithTags("Stocks");
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = null };

        // 1. СПИСОК ТОВАРОВ
        group.MapGet("/", async (int? limit, int? offset, string? search, bool? includeDisabled, MermerDbContext db, CancellationToken ct) =>
        {
            int take = limit.HasValue ? Math.Clamp(limit.Value, 1, 50000) : 50000;
            int skip = offset.GetValueOrDefault(0);

            var query = db.Stocks.AsNoTracking();

            if (includeDisabled.HasValue && !includeDisabled.Value)
            {
                query = query.Where(s => !s.IsDisabled);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                string term = search.Trim();
                query = query.Where(s => EF.Functions.ILike(s.Name, $"%{term}%") ||
                                         (s.Code != null && EF.Functions.ILike(s.Code, $"%{term}%")));
            }

            var defaultCurrency = await db.Currencies.AsNoTracking().FirstOrDefaultAsync(c => c.IsDefault && !c.IsDisabled, ct);
            string? defaultCurrencyId = defaultCurrency?.Id.ToString();

            var list = await query
                .OrderBy(s => s.Name)
                .Skip(skip)
                .Take(take)
                .Include(s => s.Prices)
                .Include(s => s.Units)
                .AsSplitQuery()
                .ToListAsync(ct);

            var result = list.Select(s =>
            {
                var currentPrice = s.Prices?
                    .OrderByDescending(p => p.ValidFrom)
                    .FirstOrDefault();

                var defaultUnit = s.Units?.FirstOrDefault(u => u.IsDefault) ?? s.Units?.FirstOrDefault();
                string? currencyId = currentPrice?.CurrencyId?.ToString() ?? defaultCurrencyId;

                return new
                {
                    Id = s.Id.ToString(),
                    Code = s.Code ?? string.Empty,
                    Name = s.Name ?? string.Empty,
                    ShortName = s.ShortName ?? string.Empty,
                    IsDisabled = s.IsDisabled,
                    Type = s.Type ?? string.Empty,
                    Group = s.Group ?? string.Empty,
                    Barcodes = s.Barcodes != null ? s.Barcodes.ToList() : new List<string>(),
                    Tags = s.Tags != null ? s.Tags.ToList() : new List<string>(),
                    Price = currentPrice?.Price ?? 0m,
                    CurrencyId = currencyId,
                    Unit = defaultUnit?.Name ?? string.Empty,
                    UnitId = defaultUnit?.Id.ToString(),
                    Prices = s.Prices != null && s.Prices.Any()
                        ? s.Prices.Select(p => (object)new
                        {
                            Id = p.Id.ToString(),
                            Price = p.Price,
                            CurrencyId = p.CurrencyId?.ToString() ?? defaultCurrencyId,
                            PriceGroup = p.PriceGroup,
                            ValidFrom = p.ValidFrom
                        }).ToList()
                        : new List<object>(),
                    Units = s.Units != null && s.Units.Any()
                        ? s.Units.Select(u => (object)new
                        {
                            Id = u.Id.ToString(),
                            Name = u.Name,
                            Multiplier = u.Multiplier,
                            Divider = u.Divider,
                            IsDefault = u.IsDefault
                        }).ToList()
                        : new List<object>()
                };
            });

            return Results.Json(result, jsonOptions);
        })
        .WithName("StocksList");

        // 2. БЫСТРЫЙ ПОИСК ТОВАРОВ
        group.MapGet("/search", async (string q, string? warehouseId, string? priceGroup, int? limit, double? minSimilarity, IStockSearchService search, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q)) return Results.Json(Array.Empty<object>(), jsonOptions);

            int maxResults = limit.HasValue ? Math.Clamp(limit.Value, 1, 100) : 30;
            var result = await search.SearchAsync(q.Trim(), warehouseId, priceGroup, maxResults, minSimilarity ?? 0.1, ct);
            return Results.Json(result, jsonOptions);
        })
        .WithName("StocksSearch");

        // 3. СЛЕДУЮЩИЙ КОД ТОВАРА
        group.MapGet("/next-code", async (MermerDbContext db) =>
        {
            var count = await db.Stocks.CountAsync();
            return Results.Ok(new { code = $"ST-{(count + 1):D6}" });
        })
        .WithName("StocksGetNextCode");

        // 4. ПОЛУЧЕНИЕ ПО ID
        group.MapGet("/{id}", async (string id, MermerDbContext db, CancellationToken ct) =>
        {
            if (!Guid.TryParse(id, out var stockGuid)) return Results.NotFound();

            var s = await db.Stocks
                .Include(x => x.Prices)
                .Include(x => x.Units)
                .AsSplitQuery()
                .FirstOrDefaultAsync(x => x.Id == stockGuid, ct);

            if (s == null) return Results.NotFound();

            var currentPrice = s.Prices?.OrderByDescending(p => p.ValidFrom).FirstOrDefault();
            var defaultUnit = s.Units?.FirstOrDefault(u => u.IsDefault) ?? s.Units?.FirstOrDefault();

            return Results.Json(new
            {
                Id = s.Id.ToString(),
                Code = s.Code ?? string.Empty,
                Name = s.Name ?? string.Empty,
                ShortName = s.ShortName ?? string.Empty,
                Type = s.Type ?? string.Empty,
                Group = s.Group ?? string.Empty,
                Description = s.Description ?? string.Empty,
                Barcodes = s.Barcodes != null ? s.Barcodes.ToList() : new List<string>(),
                Tags = s.Tags != null ? s.Tags.ToList() : new List<string>(),
                Price = currentPrice?.Price ?? 0m,
                CurrencyId = currentPrice?.CurrencyId?.ToString(),
                Unit = defaultUnit?.Name ?? string.Empty,
                UnitId = defaultUnit?.Id.ToString(),
                IsDisabled = s.IsDisabled,
                Prices = s.Prices?.Select(p => new
                {
                    Id = p.Id.ToString(),
                    Price = p.Price,
                    CurrencyId = p.CurrencyId?.ToString(),
                    PriceGroup = p.PriceGroup,
                    ValidFrom = p.ValidFrom
                }),
                Units = s.Units?.Select(u => new
                {
                    Id = u.Id.ToString(),
                    Name = u.Name,
                    Multiplier = u.Multiplier,
                    Divider = u.Divider,
                    IsDefault = u.IsDefault
                })
            }, jsonOptions);
        })
        .WithName("StocksGetById");

        // 5. ФАСЕТЫ
        group.MapGet("/facets", async (HttpContext context, MermerDbContext db, CancellationToken ct) =>
        {
            var result = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);

            var priceGroups = await db.StockPrices
                .AsNoTracking()
                .Where(x => !string.IsNullOrEmpty(x.PriceGroup))
                .GroupBy(x => x.PriceGroup!)
                .Select(g => new { Key = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

            result["PriceGroupNames"] = priceGroups;

            var groups = await db.Stocks
                .AsNoTracking()
                .Where(x => !string.IsNullOrEmpty(x.Group) && !x.IsDisabled)
                .GroupBy(x => x.Group!)
                .Select(g => new { Key = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

            result["Group"] = groups;
            result["GroupNames"] = groups;

            var allTags = await db.Stocks
                .AsNoTracking()
                .Where(x => x.Tags != null && x.Tags.Length > 0 && !x.IsDisabled)
                .Select(x => x.Tags)
                .ToListAsync(ct);

            var tagCounts = allTags
                .SelectMany(t => t!)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .GroupBy(t => t.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count());

            result["Tags"] = tagCounts;
            result["TagNames"] = tagCounts;

            var typeCounts = await db.Stocks
                .AsNoTracking()
                .Where(x => !string.IsNullOrEmpty(x.Type) && !x.IsDisabled)
                .GroupBy(x => x.Type!)
                .Select(g => new { Key = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

            result["TypeNames"] = typeCounts;
            result["Types"] = typeCounts;

            var unitCounts = await db.StockUnits
                .AsNoTracking()
                .Where(u => !string.IsNullOrEmpty(u.Name))
                .GroupBy(u => u.Name)
                .Select(g => new { Key = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

            var defaultCommonUnits = new[] { "шт", "кг", "г", "м", "см", "л", "мл", "уп", "пачка", "ящик", "рулон", "компл" };
            foreach (var du in defaultCommonUnits)
            {
                if (!unitCounts.ContainsKey(du))
                    unitCounts[du] = 1;
            }

            result["UnitNames"] = unitCounts;
            result["Units"] = unitCounts;
            result["Unit"] = unitCounts;

            return Results.Ok(result);
        })
        .WithName("StocksFacets");

        // 6. ЖУРНАЛ ДВИЖЕНИЯ ТОВАРОВ (ПОДСЧЕТ КОЛИЧЕСТВА)
        group.MapGet("/actions/count", async (HttpRequest req, MermerDbContext db, CancellationToken ct) =>
        {
            string? fromStr = req.Query["from"].FirstOrDefault();
            string? tillStr = req.Query["till"].FirstOrDefault();
            string? stockId = req.Query["stockId"].FirstOrDefault();
            bool? completed = bool.TryParse(req.Query["completed"], out var compVal) ? compVal : null;

            DateTimeOffset startDate = !string.IsNullOrEmpty(fromStr) ? ParseSafeFilterOffset(fromStr, isTill: false) : DateTimeOffset.MinValue;
            DateTimeOffset endDate = !string.IsNullOrEmpty(tillStr) ? ParseSafeFilterOffset(tillStr, isTill: true, fromRaw: fromStr) : DateTimeOffset.MaxValue;

            var whIds = req.Query["warehouseId"]
                .Select(x => Guid.TryParse(x, out var g) ? (Guid?)g : null)
                .Where(x => x.HasValue)
                .Select(x => x!.Value)
                .ToList();

            Guid? filterStockGuid = Guid.TryParse(stockId, out var sG) ? sG : null;

            var slipsQuery = db.StockSlipLines.AsNoTracking()
                .Where(l => l.StockSlip != null && l.StockSlip.Date >= startDate && l.StockSlip.Date <= endDate);
            if (completed.HasValue) slipsQuery = slipsQuery.Where(l => l.StockSlip!.IsCompleted == completed.Value);
            if (filterStockGuid.HasValue) slipsQuery = slipsQuery.Where(l => l.StockId == filterStockGuid);
            if (whIds.Any()) slipsQuery = slipsQuery.Where(l => l.StockSlip!.WarehouseId.HasValue && whIds.Contains(l.StockSlip.WarehouseId.Value));
            int countSlips = await slipsQuery.CountAsync(ct);

            var invQuery = db.InvoiceLines.AsNoTracking()
                .Where(l => l.Invoice != null && l.Invoice.Date >= startDate && l.Invoice.Date <= endDate);
            if (completed.HasValue) invQuery = invQuery.Where(l => l.Invoice!.IsCompleted == completed.Value);
            if (filterStockGuid.HasValue) invQuery = invQuery.Where(l => l.StockId == filterStockGuid);
            if (whIds.Any()) invQuery = invQuery.Where(l => l.Invoice!.WarehouseId.HasValue && whIds.Contains(l.Invoice.WarehouseId.Value));
            int countInvoices = await invQuery.CountAsync(ct);

            var trBaseQuery = db.StockTransferLines.AsNoTracking()
                .Where(l => l.StockTransfer != null && !l.StockTransfer.IsDisabled && l.StockTransfer.Date >= startDate && l.StockTransfer.Date <= endDate);
            if (completed.HasValue) trBaseQuery = trBaseQuery.Where(l => l.StockTransfer!.IsCompleted == completed.Value);
            if (filterStockGuid.HasValue) trBaseQuery = trBaseQuery.Where(l => l.StockId == filterStockGuid);

            int countTransfers = 0;
            if (!whIds.Any())
            {
                countTransfers = (await trBaseQuery.CountAsync(ct)) * 2;
            }
            else
            {
                int sourceCount = await trBaseQuery.Where(l => l.StockTransfer!.WarehouseId.HasValue && whIds.Contains(l.StockTransfer.WarehouseId.Value)).CountAsync(ct);
                int destCount = await trBaseQuery.Where(l => l.StockTransfer!.DestinationWarehouseId.HasValue && whIds.Contains(l.StockTransfer.DestinationWarehouseId.Value)).CountAsync(ct);
                countTransfers = sourceCount + destCount;
            }

            return Results.Ok(new { count = countSlips + countTransfers + countInvoices });
        })
        .WithName("StockActionsCount");

        // ЖУРНАЛ ДВИЖЕНИЯ ТОВАРОВ (СПИСОК)
        group.MapGet("/actions", async (HttpRequest req, MermerDbContext db, CancellationToken ct) =>
        {
            int take = int.TryParse(req.Query["limit"], out var lVal) ? Math.Clamp(lVal, 1, 100000) : 100000;
            int skip = int.TryParse(req.Query["offset"], out var oVal) ? Math.Max(0, oVal) : 0;

            string? fromStr = req.Query["from"].FirstOrDefault();
            string? tillStr = req.Query["till"].FirstOrDefault();
            string? stockId = req.Query["stockId"].FirstOrDefault();
            bool? completed = bool.TryParse(req.Query["completed"], out var compVal) ? compVal : null;

            DateTimeOffset startDate = !string.IsNullOrEmpty(fromStr) ? ParseSafeFilterOffset(fromStr, isTill: false) : DateTimeOffset.MinValue;
            DateTimeOffset endDate = !string.IsNullOrEmpty(tillStr) ? ParseSafeFilterOffset(tillStr, isTill: true, fromRaw: fromStr) : DateTimeOffset.MaxValue;

            var whIds = req.Query["warehouseId"]
                .Select(x => Guid.TryParse(x, out var g) ? (Guid?)g : null)
                .Where(x => x.HasValue)
                .Select(x => x!.Value)
                .ToArray();

            Guid? filterStockGuid = Guid.TryParse(stockId, out var sG) ? sG : null;

            var defCur = await db.Currencies.AsNoTracking().FirstOrDefaultAsync(c => c.IsDefault && !c.IsDisabled, ct)
                         ?? await db.Currencies.AsNoTracking().FirstOrDefaultAsync(ct);
            Guid defaultCurrencyId = defCur?.Id ?? Guid.Empty;

            const string sql = """
WITH def_cur AS (
    SELECT @defCurId::uuid AS id
),
raw_actions AS (
   -- 1. Складские ордера (с конвертацией в базовую валюту USD)
SELECT 
    s.id AS "TransactionId",
    s.code AS "TransactionCode",
    s.date AS "TransactionDate",
    COALESCE(s.slip_type, 'StockSlip') AS "TransactionType",
    COALESCE(s.user_id::text, '00000000-0000-0000-0000-000000000000') AS "TransactionUserId",
    'admin' AS "TransactionUserName",
    'admin' AS "Author",
    'admin' AS "UserName",
    s.is_completed AS "TransactionIsCompleted",
    false AS "TransactionIsDisabled",
    false AS "TransactionIsCash",
    COALESCE(s.tags, ARRAY[]::text[]) AS "TransactionTags",
    COALESCE(s.group_name, '') AS "TransactionGroup",
    l.id::text AS "ActionId",
    s.warehouse_id::text AS "ActionWarehouseId",
    '' AS "ActionRelatedObjectName",
    l.stock_id::text AS "ActionStockId",
    l.stock_id::text AS "StockId",
    COALESCE(stk.code, '') AS "StockCode",
    COALESCE(stk.name, '') AS "StockName",
    COALESCE(stk.type, '') AS "StockType",
    COALESCE(stk.group_name, '') AS "StockGroup",
    COALESCE(stk.tags, ARRAY[]::text[]) AS "StockTags",
    ROUND(COALESCE(lp.price_usd, calc.unit_price_usd), 2)::numeric(18,4) AS "RecommendedPrice",
    ROUND(calc.unit_price_usd, 2)::numeric(18,4) AS "ActionPrice",
    CASE WHEN s.slip_type IN ('StockOpening', 'RevisionExceed') THEN l.quantity ELSE 0 END AS "ActionIncome",
    CASE WHEN s.slip_type NOT IN ('StockOpening', 'RevisionExceed') THEN l.quantity ELSE 0 END AS "ActionExpense",
    CASE WHEN s.slip_type IN ('StockOpening', 'RevisionExceed') THEN l.quantity ELSE -l.quantity END AS "ActionEffect",
    ROUND(CASE WHEN s.slip_type IN ('StockOpening', 'RevisionExceed') THEN (l.quantity * calc.unit_price_usd) ELSE -(l.quantity * calc.unit_price_usd) END, 2)::numeric(18,4) AS "GrandTotal",
    ROUND(CASE WHEN s.slip_type IN ('StockOpening', 'RevisionExceed') THEN (l.quantity * COALESCE(lp.price_usd, calc.unit_price_usd)) ELSE -(l.quantity * COALESCE(lp.price_usd, calc.unit_price_usd)) END, 2)::numeric(18,4) AS "RecommendedTotal",
    ROUND(CASE WHEN s.slip_type IN ('StockOpening', 'RevisionExceed') THEN (l.quantity * calc.unit_price_usd) ELSE -(l.quantity * calc.unit_price_usd) END, 2)::numeric(18,4) AS "GrandTotalInCustomCurrency",
    0::numeric(18,4) AS "ActionDiscount",
    0::numeric(18,4) AS "ActionOverhead"
FROM stock_slip_lines l
JOIN stock_slips s ON s.id = l.stock_slip_id
LEFT JOIN stocks stk ON stk.id = l.stock_id
LEFT JOIN LATERAL (
    SELECT r.multiplier, r.divider 
    FROM currency_rates r 
    WHERE r.currency_id = COALESCE(l.currency_id, s.display_currency_id)
    ORDER BY (r.valid_from <= s.date) DESC, r.valid_from DESC 
    LIMIT 1
) cr_line ON true
CROSS JOIN LATERAL (
    SELECT 
        (l.price * CASE 
            WHEN COALESCE(l.currency_id, s.display_currency_id) IS NULL 
                 OR COALESCE(l.currency_id, s.display_currency_id) = (SELECT id FROM def_cur) THEN 1.0
            ELSE COALESCE(cr_line.multiplier / NULLIF(cr_line.divider, 0), 1.0)
        END) AS unit_price_usd
) calc
LEFT JOIN LATERAL (
    SELECT 
        sp.price * CASE
            WHEN sp.currency_id IS NULL OR sp.currency_id = (SELECT id FROM def_cur) THEN 1.0
            ELSE COALESCE(
                (SELECT r2.multiplier / NULLIF(r2.divider, 0)
                 FROM currency_rates r2
                 WHERE r2.currency_id = sp.currency_id
                 ORDER BY (r2.valid_from <= s.date) DESC, r2.valid_from DESC
                 LIMIT 1), 1.0)
        END AS price_usd
    FROM stock_prices sp 
    WHERE sp.stock_id = l.stock_id 
    ORDER BY (sp.valid_from <= s.date) DESC, sp.valid_from DESC 
    LIMIT 1
) lp ON true
WHERE s.date >= @start AND s.date <= @end
  AND (@stockGuid IS NULL OR l.stock_id = @stockGuid)
  AND (@comp IS NULL OR s.is_completed = @comp)
  AND (cardinality(@whs) = 0 OR s.warehouse_id = ANY(@whs))

    UNION ALL

    -- 2. Перемещения: Источник
    SELECT 
        t.id AS "TransactionId",
        t.code AS "TransactionCode",
        t.date AS "TransactionDate",
        'StockTransferSource' AS "TransactionType",
        '00000000-0000-0000-0000-000000000000' AS "TransactionUserId",
        COALESCE(t.user_name, 'admin') AS "TransactionUserName",
        COALESCE(t.user_name, 'admin') AS "Author",
        COALESCE(t.user_name, 'admin') AS "UserName",
        t.is_completed AS "TransactionIsCompleted",
        t.is_disabled AS "TransactionIsDisabled",
        false AS "TransactionIsCash",
        COALESCE(t.tags, ARRAY[]::text[]) AS "TransactionTags",
        COALESCE(t.group_name, '') AS "TransactionGroup",
        l.id::text AS "ActionId",
        t.warehouse_id::text AS "ActionWarehouseId",
        COALESCE(t.destination_warehouse_id::text, '') AS "ActionRelatedObjectName",
        l.stock_id::text AS "ActionStockId",
        l.stock_id::text AS "StockId",
        COALESCE(stk.code, '') AS "StockCode",
        COALESCE(stk.name, '') AS "StockName",
        COALESCE(stk.type, '') AS "StockType",
        COALESCE(stk.group_name, '') AS "StockGroup",
        COALESCE(stk.tags, ARRAY[]::text[]) AS "StockTags",
        l.price::numeric(18,4) AS "RecommendedPrice",
        l.price::numeric(18,4) AS "ActionPrice",
        0 AS "ActionIncome",
        l.quantity AS "ActionExpense",
        -l.quantity AS "ActionEffect",
        (l.quantity * l.price)::numeric(18,4) AS "GrandTotal",
        (l.quantity * l.price)::numeric(18,4) AS "RecommendedTotal",
        (l.quantity * l.price)::numeric(18,4) AS "GrandTotalInCustomCurrency",
        0::numeric(18,4) AS "ActionDiscount",
        0::numeric(18,4) AS "ActionOverhead"
    FROM stock_transfer_lines l
    JOIN stock_transfers t ON t.id = l.stock_transfer_id
    LEFT JOIN stocks stk ON stk.id = l.stock_id
    WHERE t.date >= @start AND t.date <= @end
      AND (@stockGuid IS NULL OR l.stock_id = @stockGuid)
      AND (@comp IS NULL OR t.is_completed = @comp)
      AND (cardinality(@whs) = 0 OR t.warehouse_id = ANY(@whs))

    UNION ALL

    -- 3. Перемещения: Получатель
    SELECT 
        t.id AS "TransactionId",
        t.code AS "TransactionCode",
        t.date AS "TransactionDate",
        'StockTransferDestination' AS "TransactionType",
        '00000000-0000-0000-0000-000000000000' AS "TransactionUserId",
        COALESCE(t.user_name, 'admin') AS "TransactionUserName",
        COALESCE(t.user_name, 'admin') AS "Author",
        COALESCE(t.user_name, 'admin') AS "UserName",
        t.is_completed AS "TransactionIsCompleted",
        t.is_disabled AS "TransactionIsDisabled",
        false AS "TransactionIsCash",
        COALESCE(t.tags, ARRAY[]::text[]) AS "TransactionTags",
        COALESCE(t.group_name, '') AS "TransactionGroup",
        l.id::text AS "ActionId",
        t.destination_warehouse_id::text AS "ActionWarehouseId",
        COALESCE(t.warehouse_id::text, '') AS "ActionRelatedObjectName",
        l.stock_id::text AS "ActionStockId",
        l.stock_id::text AS "StockId",
        COALESCE(stk.code, '') AS "StockCode",
        COALESCE(stk.name, '') AS "StockName",
        COALESCE(stk.type, '') AS "StockType",
        COALESCE(stk.group_name, '') AS "StockGroup",
        COALESCE(stk.tags, ARRAY[]::text[]) AS "StockTags",
        l.price::numeric(18,4) AS "RecommendedPrice",
        l.price::numeric(18,4) AS "ActionPrice",
        COALESCE(NULLIF(l.received_quantity, 0), l.quantity) AS "ActionIncome",
        0 AS "ActionExpense",
        COALESCE(NULLIF(l.received_quantity, 0), l.quantity) AS "ActionEffect",
        (COALESCE(NULLIF(l.received_quantity, 0), l.quantity) * l.price)::numeric(18,4) AS "GrandTotal",
        (COALESCE(NULLIF(l.received_quantity, 0), l.quantity) * l.price)::numeric(18,4) AS "RecommendedTotal",
        (COALESCE(NULLIF(l.received_quantity, 0), l.quantity) * l.price)::numeric(18,4) AS "GrandTotalInCustomCurrency",
        0::numeric(18,4) AS "ActionDiscount",
        0::numeric(18,4) AS "ActionOverhead"
    FROM stock_transfer_lines l
    JOIN stock_transfers t ON t.id = l.stock_transfer_id
    LEFT JOIN stocks stk ON stk.id = l.stock_id
    WHERE t.date >= @start AND t.date <= @end
      AND (@stockGuid IS NULL OR l.stock_id = @stockGuid)
      AND (@comp IS NULL OR t.is_completed = @comp)
      AND (cardinality(@whs) = 0 OR t.destination_warehouse_id = ANY(@whs))

    UNION ALL

    -- 4. Накладные
    SELECT 
        i.id AS "TransactionId",
        i.code AS "TransactionCode",
        i.date AS "TransactionDate",
        COALESCE(i.invoice_type, 'Invoice') AS "TransactionType",
        '00000000-0000-0000-0000-000000000000' AS "TransactionUserId",
        COALESCE(i.user_name, 'admin') AS "TransactionUserName",
        COALESCE(i.user_name, 'admin') AS "Author",
        COALESCE(i.user_name, 'admin') AS "UserName",
        i.is_completed AS "TransactionIsCompleted",
        i.is_disabled AS "TransactionIsDisabled",
        (i.depository_id IS NOT NULL) AS "TransactionIsCash",
        COALESCE(i.tags, ARRAY[]::text[]) AS "TransactionTags",
        COALESCE(i.group_name, '') AS "TransactionGroup",
        l.id::text AS "ActionId",
        i.warehouse_id::text AS "ActionWarehouseId",
        COALESCE(p.name, '') AS "ActionRelatedObjectName",
        l.stock_id::text AS "ActionStockId",
        l.stock_id::text AS "StockId",
        COALESCE(stk.code, '') AS "StockCode",
        COALESCE(stk.name, '') AS "StockName",
        COALESCE(stk.type, '') AS "StockType",
        COALESCE(stk.group_name, '') AS "StockGroup",
        COALESCE(stk.tags, ARRAY[]::text[]) AS "StockTags",
        ROUND(COALESCE(lp.price_usd, calc.unit_price_usd), 2)::numeric(18,4) AS "RecommendedPrice",
        ROUND(GREATEST(0, calc.unit_price_usd - COALESCE(disc.discount_usd / NULLIF(l.quantity, 0), 0)), 2)::numeric(18,4) AS "ActionPrice",
        CASE WHEN i.invoice_type IN ('Purchase', 'SalesReturn') THEN l.quantity ELSE 0 END AS "ActionIncome",
        CASE WHEN i.invoice_type NOT IN ('Purchase', 'SalesReturn') THEN l.quantity ELSE 0 END AS "ActionExpense",
        CASE WHEN i.invoice_type IN ('Purchase', 'SalesReturn') THEN l.quantity ELSE -l.quantity END AS "ActionEffect",
        ROUND(GREATEST(0, (l.quantity * calc.unit_price_usd) - COALESCE(disc.discount_usd, 0)), 2)::numeric(18,4) AS "GrandTotal",
        ROUND(l.quantity * COALESCE(lp.price_usd, calc.unit_price_usd), 2)::numeric(18,4) AS "RecommendedTotal",
        ROUND(GREATEST(0, (l.quantity * calc.unit_price_usd) - COALESCE(disc.discount_usd, 0)), 2)::numeric(18,4) AS "GrandTotalInCustomCurrency",
        ROUND(COALESCE(disc.discount_usd, 0), 2)::numeric(18,4) AS "ActionDiscount",
        ROUND(COALESCE(ovh.overhead_amount, 0), 2)::numeric(18,4) AS "ActionOverhead"
    FROM invoice_lines l
    JOIN invoices i ON i.id = l.invoice_id
    LEFT JOIN partners p ON p.id = i.partner_id
    LEFT JOIN stocks stk ON stk.id = l.stock_id
    LEFT JOIN LATERAL (
        SELECT r.multiplier, r.divider 
        FROM currency_rates r 
        WHERE r.currency_id = COALESCE(l.currency_id, i.display_currency_id)
        ORDER BY (r.valid_from <= i.date) DESC, r.valid_from DESC 
        LIMIT 1
    ) cr_line ON true
    LEFT JOIN LATERAL (
        SELECT r.multiplier, r.divider 
        FROM currency_rates r 
        WHERE r.currency_id = COALESCE(i.display_currency_id, l.currency_id)
        ORDER BY (r.valid_from <= i.date) DESC, r.valid_from DESC 
        LIMIT 1
    ) cr_doc ON true
    CROSS JOIN LATERAL (
        SELECT 
            (l.price * CASE 
                WHEN COALESCE(l.currency_id, i.display_currency_id) IS NULL 
                     OR COALESCE(l.currency_id, i.display_currency_id) = (SELECT id FROM def_cur) THEN 1.0
                ELSE COALESCE(cr_line.multiplier / NULLIF(cr_line.divider, 0), 1.0)
            END) AS unit_price_usd,
            CASE 
                WHEN COALESCE(i.display_currency_id, l.currency_id) IS NULL 
                     OR COALESCE(i.display_currency_id, l.currency_id) = (SELECT id FROM def_cur) THEN 1.0
                ELSE COALESCE(cr_doc.multiplier / NULLIF(cr_doc.divider, 0), 1.0)
            END AS doc_rate
    ) calc
    LEFT JOIN LATERAL (
        SELECT 
            sp.price * CASE
                WHEN sp.currency_id IS NULL OR sp.currency_id = (SELECT id FROM def_cur) THEN 1.0
                ELSE COALESCE(
                    (SELECT r2.multiplier / NULLIF(r2.divider, 0)
                     FROM currency_rates r2
                     WHERE r2.currency_id = sp.currency_id
                     ORDER BY (r2.valid_from <= i.date) DESC, r2.valid_from DESC
                     LIMIT 1), 1.0)
            END AS price_usd
        FROM stock_prices sp 
        WHERE sp.stock_id = l.stock_id 
        ORDER BY (sp.valid_from <= i.date) DESC, sp.valid_from DESC 
        LIMIT 1
    ) lp ON true
    LEFT JOIN LATERAL (
        SELECT 
            SUM(il2.quantity * il2.price) AS inv_subtotal,
            COUNT(*) AS inv_lines_count
        FROM invoice_lines il2
        WHERE il2.invoice_id = i.id
    ) inv_agg ON true
    LEFT JOIN LATERAL (
        SELECT COALESCE(SUM(
            CASE id2.discount_type
                WHEN 'Percentage' THEN 
                    (l.quantity * calc.unit_price_usd) * id2.amount / 100.0
                ELSE 
                    (id2.amount * calc.doc_rate) * CASE
                        WHEN COALESCE(inv_agg.inv_subtotal, 0) > 0 THEN (l.quantity * l.price) / inv_agg.inv_subtotal
                        ELSE 1.0 / NULLIF(inv_agg.inv_lines_count, 0)
                    END
            END
        ), 0) AS discount_usd
        FROM invoice_discounts id2
        WHERE id2.invoice_id = i.id
    ) disc ON true
    LEFT JOIN LATERAL (
        SELECT SUM(
            (io.amount * CASE 
                WHEN io.currency_id IS NULL OR io.currency_id = (SELECT id FROM def_cur) THEN 1.0
                ELSE COALESCE(
                    (SELECT r3.multiplier / NULLIF(r3.divider, 0)
                     FROM currency_rates r3
                     WHERE r3.currency_id = io.currency_id
                     ORDER BY (r3.valid_from <= i.date) DESC, r3.valid_from DESC
                     LIMIT 1), 1.0)
            END) / NULLIF(inv_agg.inv_lines_count, 0)
        ) AS overhead_amount
        FROM invoice_overheads io
        WHERE io.invoice_id = i.id
    ) ovh ON true
    WHERE i.date >= @start AND i.date <= @end
      AND (@stockGuid IS NULL OR l.stock_id = @stockGuid)
      AND (@comp IS NULL OR i.is_completed = @comp)
      AND (cardinality(@whs) = 0 OR i.warehouse_id = ANY(@whs))
)
SELECT * 
FROM raw_actions
ORDER BY "TransactionDate" ASC
LIMIT @take OFFSET @skip;
""";

            var connStr = db.Database.GetConnectionString();
            await using var conn = new Npgsql.NpgsqlConnection(connStr);
            var rawResults = await Dapper.SqlMapper.QueryAsync(conn, new Dapper.CommandDefinition(
                sql,
                new { start = startDate, end = endDate, stockGuid = filterStockGuid, comp = completed, whs = whIds, defCurId = defaultCurrencyId, take, skip },
                cancellationToken: ct));

            var results = rawResults.Select(r =>
            {
                DateTime dtUtc;
                if (r.TransactionDate is DateTimeOffset dto)
                {
                    dtUtc = dto.UtcDateTime;
                }
                else if (r.TransactionDate is DateTime dt)
                {
                    dtUtc = dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt;
                }
                else
                {
                    dtUtc = Convert.ToDateTime(r.TransactionDate).ToUniversalTime();
                }

                string dateStr = dtUtc.ToString("yyyy-MM-ddTHH:mm:ss");

                return new
                {
                    TransactionId = (Guid)r.TransactionId,
                    TransactionCode = (string)r.TransactionCode,
                    TransactionDate = dateStr,
                    TransactionType = (string)r.TransactionType,
                    TransactionUserId = (string)r.TransactionUserId,
                    TransactionUserName = (string)r.TransactionUserName,
                    Author = (string)r.Author,
                    UserName = (string)r.UserName,
                    TransactionIsCompleted = (bool)r.TransactionIsCompleted,
                    TransactionIsDisabled = (bool)r.TransactionIsDisabled,
                    TransactionIsCash = (bool)r.TransactionIsCash,
                    TransactionTags = (string[])r.TransactionTags,
                    TransactionGroup = (string)r.TransactionGroup,
                    ActionId = (string)r.ActionId,
                    ActionWarehouseId = (string)r.ActionWarehouseId,
                    ActionRelatedObjectName = (string)r.ActionRelatedObjectName,
                    ActionStockId = (string)r.ActionStockId,
                    StockId = (string)r.StockId,
                    StockCode = (string)r.StockCode,
                    StockName = (string)r.StockName,
                    StockType = (string)r.StockType,
                    StockGroup = (string)r.StockGroup,
                    StockTags = (string[])r.StockTags,
                    RecommendedPrice = (decimal)r.RecommendedPrice,
                    ActionPrice = (decimal)r.ActionPrice,
                    ActionIncome = (decimal)r.ActionIncome,
                    ActionExpense = (decimal)r.ActionExpense,
                    ActionEffect = (decimal)r.ActionEffect,
                    GrandTotal = (decimal)r.GrandTotal,
                    RecommendedTotal = (decimal)r.RecommendedTotal,
                    GrandTotalInCustomCurrency = (decimal)r.GrandTotalInCustomCurrency,
                    ActionDiscount = (decimal)(r.ActionDiscount ?? 0m),
                    ActionOverhead = (decimal)(r.ActionOverhead ?? 0m)
                };
            }).ToList();

            return Results.Json(results, jsonOptions);
        })
.WithName("StockActionsGet");

        // 7. СОХРАНЕНИЕ ТОВАРА
        Func<HttpRequest, MermerDbContext, Task<IResult>> saveStockHandler = async (request, db) =>
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync();
            if (string.IsNullOrEmpty(body)) return Results.BadRequest("Empty body");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            string? idStr = GetStringProp(root, "id", "Id");
            Guid parsedStockId = Guid.TryParse(idStr, out var g) ? g : Guid.Empty;

            string code = (GetStringProp(root, "code", "Code") ?? string.Empty).Trim();
            string name = GetStringProp(root, "name", "Name") ?? "Новый товар";
            string shortName = GetStringProp(root, "shortName", "ShortName") ?? string.Empty;
            string type = (GetStringProp(root, "type", "Type") ?? string.Empty).Trim();
            string groupName = (GetStringProp(root, "group", "Group", "groupName", "GroupName") ?? string.Empty).Trim();
            string description = GetStringProp(root, "description", "Description") ?? string.Empty;
            bool isDisabled = GetBoolProp(root, "isDisabled", "IsDisabled");

            // Получаем активный client_id тенанта
            string tenantId = !string.IsNullOrWhiteSpace(MermerDbContext.CurrentClientId) && MermerDbContext.CurrentClientId != "default"
                ? MermerDbContext.CurrentClientId
                : "default";

            decimal? limitMin = null;
            if (TryGetPropCaseInsensitive(root, "limitMin", out var lmProp) || TryGetPropCaseInsensitive(root, "LimitMin", out lmProp))
            {
                if (lmProp.ValueKind == JsonValueKind.Number) limitMin = lmProp.GetDecimal();
            }

            decimal? limitMax = null;
            if (TryGetPropCaseInsensitive(root, "limitMax", out var lxProp) || TryGetPropCaseInsensitive(root, "LimitMax", out lxProp))
            {
                if (lxProp.ValueKind == JsonValueKind.Number) limitMax = lxProp.GetDecimal();
            }

            var tagsList = ExtractArrayProp(root, "tags", "Tags");
            var barcodesList = ExtractArrayProp(root, "barcodes", "Barcodes");

            StockEntity? existing = null;
            if (parsedStockId != Guid.Empty)
            {
                existing = await db.Stocks.FirstOrDefaultAsync(p => p.Id == parsedStockId, request.HttpContext.RequestAborted);
            }

            if (existing == null && !string.IsNullOrWhiteSpace(code))
            {
                existing = await db.Stocks.FirstOrDefaultAsync(p => p.Code == code, request.HttpContext.RequestAborted);
            }

            Guid stockId = existing?.Id ?? (parsedStockId != Guid.Empty ? parsedStockId : Guid.NewGuid());

            if (existing == null && string.IsNullOrWhiteSpace(code))
            {
                var count = await db.Stocks.CountAsync(request.HttpContext.RequestAborted);
                code = $"ST-{(count + 1):D6}";
            }

            var incomingPrices = new List<(Guid Id, decimal Price, Guid? CurrencyId, string Group, DateTime ValidFrom)>();
            if (TryGetPropCaseInsensitive(root, "prices", out var pricesProp) && pricesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var pJson in pricesProp.EnumerateArray())
                {
                    decimal priceVal = 0m;
                    if (TryGetPropCaseInsensitive(pJson, "price", out var pValProp) || TryGetPropCaseInsensitive(pJson, "Price", out pValProp))
                        priceVal = pValProp.GetDecimal();

                    string? curStr = GetStringProp(pJson, "currencyId", "CurrencyId");
                    Guid? curGuid = Guid.TryParse(curStr, out var cG) ? cG : null;

                    DateTime validFrom = DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc);
                    string? vfStr = GetStringProp(pJson, "validFrom", "ValidFrom");
                    if (!string.IsNullOrEmpty(vfStr))
                    {
                        if (DateTimeOffset.TryParse(vfStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var vfDto))
                            validFrom = DateTime.SpecifyKind(vfDto.DateTime.Date, DateTimeKind.Utc);
                        else if (DateTime.TryParse(vfStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedVf))
                            validFrom = DateTime.SpecifyKind(parsedVf.Date, DateTimeKind.Utc);
                    }

                    string? pIdStr = GetStringProp(pJson, "id", "Id");
                    Guid pId = Guid.TryParse(pIdStr, out var parsedPId) && parsedPId != Guid.Empty ? parsedPId : Guid.NewGuid();

                    incomingPrices.Add((pId, priceVal, curGuid, GetStringProp(pJson, "priceGroup", "PriceGroup", "group", "Group") ?? string.Empty, validFrom));
                }
            }

            decimal rootPrice = 0m;
            if (TryGetPropCaseInsensitive(root, "price", out var rPriceProp) || TryGetPropCaseInsensitive(root, "Price", out rPriceProp))
                rootPrice = rPriceProp.GetDecimal();

            string? rootCurStr = GetStringProp(root, "currencyId", "CurrencyId");
            Guid? rootCurGuid = Guid.TryParse(rootCurStr, out var rcG) ? rcG : null;

            if (!incomingPrices.Any() && rootPrice > 0)
            {
                incomingPrices.Add((Guid.NewGuid(), rootPrice, rootCurGuid, string.Empty, DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc)));
            }

            var incomingUnits = new List<(Guid Id, string Name, decimal Multiplier, decimal Divider, bool IsDefault)>();
            if (TryGetPropCaseInsensitive(root, "units", out var unitsProp) && unitsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var uJson in unitsProp.EnumerateArray())
                {
                    string uName = GetStringProp(uJson, "name", "Name") ?? "шт";
                    decimal mult = 1m;
                    if (TryGetPropCaseInsensitive(uJson, "multiplier", out var mProp) || TryGetPropCaseInsensitive(uJson, "Multiplier", out mProp))
                        mult = mProp.GetDecimal();

                    decimal div = 1m;
                    if (TryGetPropCaseInsensitive(uJson, "divider", out var dProp) || TryGetPropCaseInsensitive(uJson, "Divider", out dProp))
                        div = dProp.GetDecimal();

                    bool isDef = GetBoolProp(uJson, "isDefault", "IsDefault");

                    string? uIdStr = GetStringProp(uJson, "id", "Id");
                    Guid uId = Guid.TryParse(uIdStr, out var parsedUId) && parsedUId != Guid.Empty ? parsedUId : Guid.NewGuid();

                    incomingUnits.Add((uId, uName, mult, div, isDef));
                }
            }

            string? rootUnit = GetStringProp(root, "unit", "Unit");
            if (!incomingUnits.Any() && !string.IsNullOrEmpty(rootUnit))
            {
                incomingUnits.Add((Guid.NewGuid(), rootUnit, 1m, 1m, true));
            }

            if (existing == null)
            {
                existing = new StockEntity
                {
                    Id = stockId,
                    Code = code,
                    Name = name,
                    ShortName = shortName,
                    Type = type,
                    Group = groupName,
                    Description = description,
                    LimitMin = limitMin,
                    LimitMax = limitMax,
                    Tags = tagsList.ToArray(),
                    Barcodes = barcodesList.ToArray(),
                    IsDisabled = isDisabled,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                await db.Stocks.AddAsync(existing, request.HttpContext.RequestAborted);
            }
            else
            {
                existing.Code = code;
                existing.Name = name;
                existing.ShortName = shortName;
                existing.Type = type;
                existing.Group = groupName;
                existing.Description = description;
                existing.LimitMin = limitMin;
                existing.LimitMax = limitMax;
                existing.Tags = tagsList.ToArray();
                existing.Barcodes = barcodesList.ToArray();
                existing.IsDisabled = isDisabled;
                existing.UpdatedAt = DateTime.UtcNow;
            }

            await db.SaveChangesAsync(request.HttpContext.RequestAborted);

            var connStr = db.Database.GetConnectionString();
            await using var conn = new Npgsql.NpgsqlConnection(connStr);
            await conn.OpenAsync(request.HttpContext.RequestAborted);

            var currentDbUnits = (await Dapper.SqlMapper.QueryAsync<StockUnitEntity>(conn,
                "SELECT * FROM stock_units WHERE stock_id = @stockId",
                new { stockId })).ToList();

            foreach (var inUnit in incomingUnits)
            {
                var match = currentDbUnits.FirstOrDefault(u => u.Id == inUnit.Id)
                            ?? currentDbUnits.FirstOrDefault(u => string.Equals(u.Name, inUnit.Name, StringComparison.OrdinalIgnoreCase));

                if (match != null)
                {
                    await Dapper.SqlMapper.ExecuteAsync(conn,
                        @"UPDATE stock_units 
                          SET name = @Name, multiplier = @Multiplier, divider = @Divider, is_default = @IsDefault, client_id = @ClientId 
                          WHERE id = @Id",
                        new { inUnit.Name, inUnit.Multiplier, inUnit.Divider, inUnit.IsDefault, ClientId = tenantId, match.Id });
                }
                else
                {
                    await Dapper.SqlMapper.ExecuteAsync(conn,
                        @"INSERT INTO stock_units (id, stock_id, name, multiplier, divider, is_default, client_id)
                          VALUES (@Id, @stockId, @Name, @Multiplier, @Divider, @IsDefault, @ClientId)",
                        new { inUnit.Id, stockId, inUnit.Name, inUnit.Multiplier, inUnit.Divider, inUnit.IsDefault, ClientId = tenantId });
                }
            }

            var currentDbPrices = (await Dapper.SqlMapper.QueryAsync<StockPriceEntity>(conn,
                "SELECT * FROM stock_prices WHERE stock_id = @stockId",
                new { stockId })).ToList();

            foreach (var inPrice in incomingPrices)
            {
                var match = currentDbPrices.FirstOrDefault(p => p.Id == inPrice.Id)
                            ?? currentDbPrices.FirstOrDefault(p => p.PriceGroup == inPrice.Group && p.CurrencyId == inPrice.CurrencyId);

                if (match != null)
                {
                    await Dapper.SqlMapper.ExecuteAsync(conn,
                        @"UPDATE stock_prices 
                          SET price = @Price, currency_id = @CurrencyId, price_group = @Group, valid_from = @ValidFrom, client_id = @ClientId 
                          WHERE id = @Id",
                        new { inPrice.Price, inPrice.CurrencyId, inPrice.Group, inPrice.ValidFrom, ClientId = tenantId, match.Id });
                }
                else
                {
                    await Dapper.SqlMapper.ExecuteAsync(conn,
                        @"INSERT INTO stock_prices (id, stock_id, price, currency_id, price_group, valid_from, client_id, created_at)
                          VALUES (@Id, @stockId, @Price, @CurrencyId, @Group, @ValidFrom, @ClientId, NOW())",
                        new { inPrice.Id, stockId, inPrice.Price, inPrice.CurrencyId, inPrice.Group, inPrice.ValidFrom, ClientId = tenantId });
                }
            }

            return Results.Json(new { id = stockId, code }, jsonOptions);
        };

        group.MapPost("/", saveStockHandler);
        group.MapPut("/{id}", saveStockHandler);

        // 8. УДАЛЕНИЕ
        group.MapDelete("/{id}", async (string id, MermerDbContext db, CancellationToken ct) =>
        {
            if (Guid.TryParse(id, out var guid))
            {
                var stock = await db.Stocks.FirstOrDefaultAsync(x => x.Id == guid, ct);
                if (stock != null)
                {
                    stock.IsDisabled = true;
                    stock.UpdatedAt = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                }
            }
            return Results.NoContent();
        })
        .WithName("StocksDelete");

        // 9. СЛИЯНИЕ ТОВАРОВ
        group.MapPost("/merge", async (HttpRequest request, MermerDbContext db, CancellationToken ct) =>
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync();
            if (string.IsNullOrEmpty(body)) return Results.BadRequest("Empty body");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            string? mainIdStr = GetStringProp(root, "MainStockId", "mainStockId");
            if (!Guid.TryParse(mainIdStr, out var mainStockId))
                return Results.BadRequest("Invalid MainStockId");

            var mergeStockIds = new List<Guid>();
            if (TryGetPropCaseInsensitive(root, "MergeStockIds", out var idsProp) && idsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in idsProp.EnumerateArray())
                {
                    if (Guid.TryParse(el.GetString(), out var g) && g != mainStockId)
                        mergeStockIds.Add(g);
                }
            }

            if (!mergeStockIds.Any()) return Results.Json(new { success = true, count = 0 }, jsonOptions);

            bool disableMerged = true;
            if (TryGetPropCaseInsensitive(root, "DisableMergedItems", out var disProp) ||
                TryGetPropCaseInsensitive(root, "disableMergedItems", out disProp))
            {
                if (disProp.ValueKind == JsonValueKind.False) disableMerged = false;
            }

            var mainStock = await db.Stocks.FirstOrDefaultAsync(s => s.Id == mainStockId, ct);
            if (mainStock == null) return Results.NotFound("Main stock not found");

            var duplicateStocks = await db.Stocks.Where(s => mergeStockIds.Contains(s.Id)).ToListAsync(ct);

            var allBarcodes = (mainStock.Barcodes ?? Array.Empty<string>()).ToList();
            var allTags = (mainStock.Tags ?? Array.Empty<string>()).ToList();

            foreach (var d in duplicateStocks)
            {
                if (d.Barcodes != null) allBarcodes.AddRange(d.Barcodes);
                if (d.Tags != null) allTags.AddRange(d.Tags);

                if (disableMerged)
                {
                    d.IsDisabled = true;
                    d.UpdatedAt = DateTime.UtcNow;
                }
            }

            mainStock.Barcodes = allBarcodes.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            mainStock.Tags = allTags.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            mainStock.UpdatedAt = DateTime.UtcNow;

            await db.SaveChangesAsync(ct);

            var mergeArray = mergeStockIds.ToArray();

            await db.Database.ExecuteSqlRawAsync(
                @"UPDATE stock_slip_lines SET stock_id = {0} WHERE stock_id = ANY({1})",
                mainStockId, mergeArray);

            await db.Database.ExecuteSqlRawAsync(
                @"UPDATE stock_transfer_lines SET stock_id = {0} WHERE stock_id = ANY({1})",
                mainStockId, mergeArray);

            await db.Database.ExecuteSqlRawAsync(
                @"UPDATE invoice_lines SET stock_id = {0} WHERE stock_id = ANY({1})",
                mainStockId, mergeArray);

            try
            {
                await db.Database.ExecuteSqlRawAsync(
                    @"UPDATE stock_order_lines SET stock_id = {0} WHERE stock_id = ANY({1})",
                    mainStockId, mergeArray);
            }
            catch { }

            return Results.Json(new { success = true, mergedCount = mergeStockIds.Count }, jsonOptions);
        })
        .WithName("StocksMerge");

        // ПОЛУЧЕНИЕ ПОСЛЕДНИХ ЦЕН ЗАКУПКИ
        group.MapPost("/last-purchase-prices", async (HttpRequest request, MermerDbContext db, CancellationToken ct) =>
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync(ct);
            if (string.IsNullOrEmpty(body)) return Results.Ok(Array.Empty<object>());

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            string? warehouseIdStr = null;
            if (root.TryGetProperty("warehouseId", out var whProp) || root.TryGetProperty("WarehouseId", out whProp))
                warehouseIdStr = whProp.GetString();

            var stockGuids = new List<Guid>();
            if ((root.TryGetProperty("stockIds", out var idsProp) || root.TryGetProperty("StockIds", out idsProp))
                && idsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in idsProp.EnumerateArray())
                {
                    if (Guid.TryParse(item.GetString(), out var g))
                        stockGuids.Add(g);
                }
            }

            if (!stockGuids.Any()) return Results.Ok(Array.Empty<object>());

            Guid? warehouseGuid = Guid.TryParse(warehouseIdStr, out var wG) ? wG : null;

            var connStr = db.Database.GetConnectionString();
            await using var conn = new Npgsql.NpgsqlConnection(connStr);

            const string sql = """
        SELECT DISTINCT ON (il.stock_id)
            il.stock_id::text AS "StockId",
            il.price AS "Price",
            COALESCE(il.currency_id, i.display_currency_id)::text AS "CurrencyId"
        FROM invoice_lines il
        JOIN invoices i ON i.id = il.invoice_id
        WHERE il.stock_id = ANY(@stockGuids)
          AND i.is_completed = true
          AND i.is_disabled = false
          AND i.invoice_type = 'Purchase'
          AND (@warehouseGuid::uuid IS NULL OR i.warehouse_id = @warehouseGuid)
        ORDER BY il.stock_id, i.date DESC, il.sort_order DESC;
    """;

            var results = await Dapper.SqlMapper.QueryAsync(conn, new Dapper.CommandDefinition(
                sql,
                new { stockGuids = stockGuids.ToArray(), warehouseGuid },
                cancellationToken: ct));

            return Results.Json(results, jsonOptions);
        });

        // ПОЛУЧЕНИЕ ПОСЛЕДНИХ ЦЕН ЗАКУПКИ (GET из Query String)
        group.MapGet("/last-purchase-prices", async (HttpRequest req, MermerDbContext db, CancellationToken ct) =>
        {
            string? warehouseIdStr = req.Query["warehouseId"].FirstOrDefault();
            Guid? warehouseGuid = Guid.TryParse(warehouseIdStr, out var wG) ? wG : null;

            var stockGuids = new List<Guid>();

            // Разбираем stockIds (могут приходить как множественные параметры, так и через запятую: id1,id2,id3)
            foreach (var rawVal in req.Query["stockIds"])
            {
                if (string.IsNullOrWhiteSpace(rawVal)) continue;
                var parts = rawVal.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var p in parts)
                {
                    if (Guid.TryParse(p, out var g))
                        stockGuids.Add(g);
                }
            }

            if (!stockGuids.Any()) return Results.Ok(Array.Empty<object>());

            var connStr = db.Database.GetConnectionString();
            await using var conn = new Npgsql.NpgsqlConnection(connStr);

            const string sql = """
        SELECT DISTINCT ON (il.stock_id)
            il.stock_id::text AS "StockId",
            il.price AS "Price",
            COALESCE(il.currency_id, i.display_currency_id)::text AS "CurrencyId"
        FROM invoice_lines il
        JOIN invoices i ON i.id = il.invoice_id
        WHERE il.stock_id = ANY(@stockGuids)
          AND i.is_completed = true
          AND i.is_disabled = false
          AND i.invoice_type = 'Purchase'
          AND (@warehouseGuid::uuid IS NULL OR i.warehouse_id = @warehouseGuid)
        ORDER BY il.stock_id, i.date DESC, il.sort_order DESC;
    """;

            var results = await Dapper.SqlMapper.QueryAsync(conn, new Dapper.CommandDefinition(
                sql,
                new { stockGuids = stockGuids.Distinct().ToArray(), warehouseGuid },
                cancellationToken: ct));

            return Results.Json(results, jsonOptions);
        })
        .WithName("StocksGetLastPurchasePrices");

        return app;
    }

    #region Helpers

    private static DateTimeOffset ParseSafeFilterOffset(string raw, bool isTill = false, string? fromRaw = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return isTill ? new DateTimeOffset(2099, 12, 31, 23, 59, 59, TimeSpan.Zero)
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

        return isTill ? new DateTimeOffset(2099, 12, 31, 23, 59, 59, TimeSpan.Zero)
                      : new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private static List<string> ExtractArrayProp(JsonElement root, params string[] propNames)
    {
        var list = new List<string>();
        foreach (var name in propNames)
        {
            if (TryGetPropCaseInsensitive(root, name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in prop.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            var s = item.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
                        }
                    }
                }
                break;
            }
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool TryGetPropCaseInsensitive(JsonElement el, string name, out JsonElement val)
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

    private static string? GetStringProp(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (TryGetPropCaseInsensitive(el, n, out var p) && p.ValueKind == JsonValueKind.String)
                return p.GetString();
        }
        return null;
    }

    private static bool GetBoolProp(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (TryGetPropCaseInsensitive(el, n, out var p))
            {
                if (p.ValueKind == JsonValueKind.True) return true;
                if (p.ValueKind == JsonValueKind.False) return false;
            }
        }
        return false;
    }
    #endregion
}