using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Mermer.Data.Postgres;
using Mermer.Data.Postgres.Entities;

namespace Mermer.Api.Endpoints;

public static class PartnersEndpoints
{
    public static void MapPartnersEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/partners").WithTags("Partners");

        // 0. СПИСОК ПАРТНЕРОВ (ГАРАНТИРОВАННАЯ СОВМЕСТИМОСТЬ С КЛИЕНТОМ)
        group.MapGet("/", async (MermerDbContext db, CancellationToken ct) =>
        {
            var partners = await db.Partners
                .AsNoTracking()
                .OrderBy(p => p.Name)
                .ToListAsync(ct);

            var jsonOptions = new JsonSerializerOptions
            {
                PropertyNamingPolicy = null, // PascalCase для WPF-клиента
                PropertyNameCaseInsensitive = true
            };

            return Results.Json(partners, jsonOptions);
        });

        // 1. БЫСТРЫЙ СЕРВЕРНЫЙ ПОИСК ПАРТНЕРОВ (БЕЗ ОГРАНИЧЕНИЙ)
        group.MapGet("/search", async (string? q, MermerDbContext db, CancellationToken ct) =>
        {
            var connStr = db.Database.GetConnectionString();
            await using var conn = new NpgsqlConnection(connStr);

            string? term = string.IsNullOrWhiteSpace(q) ? null : q.Trim();

            // SQL без LIMIT: возвращает все совпадения по коду, имени или телефону
            const string sql = """
                SELECT 
                    p.id::text AS "Id",
                    COALESCE(p.code, '') AS "Code",
                    COALESCE(p.name, '') AS "Name",
                    TRIM(COALESCE(p.code, '') || ' ' || COALESCE(p.name, '')) AS "Fullname",
                    COALESCE(p.phone, '') AS "Phone"
                FROM partners p
                WHERE (
                      @term IS NULL 
                      OR p.name ILIKE @query 
                      OR p.code ILIKE @query 
                      OR (p.phone IS NOT NULL AND p.phone ILIKE @query)
                  )
                ORDER BY 
                    CASE 
                        WHEN @exact IS NOT NULL AND p.code ILIKE @exact THEN 1
                        WHEN @startsWith IS NOT NULL AND p.name ILIKE @startsWith THEN 2
                        ELSE 3 
                    END,
                    p.name;
            """;

            var results = await conn.QueryAsync(new CommandDefinition(
                sql,
                new
                {
                    term,
                    query = term != null ? $"%{term}%" : null,
                    exact = term,
                    startsWith = term != null ? $"{term}%" : null
                },
                cancellationToken: ct));

            var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = null };
            return Results.Json(results, jsonOptions);
        })
        .WithName("PartnersSearchFast");

        // УДАЛЕНИЕ ПАРТНЕРА (Мягкое удаление)
        group.MapDelete("/{id}", async (string id, MermerDbContext db, CancellationToken ct) =>
        {
            if (Guid.TryParse(id, out var guid))
            {
                var partner = await db.Partners.FirstOrDefaultAsync(p => p.Id == guid, ct);
                if (partner != null)
                {
                    partner.IsDisabled = true;
                    partner.UpdatedAt = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                }
            }
            return Results.NoContent();
        }).WithName("PartnersDelete");

        // 2. СЛИЯНИЕ КОНТРАГЕНТОВ (MERGE)
        group.MapPost("/merge", async (PartnerMergeDto dto, MermerDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrEmpty(dto.MainItemId) || dto.MergeItemIds == null || dto.MergeItemIds.Length == 0)
            {
                return Results.BadRequest("Invalid merge parameters");
            }

            if (!Guid.TryParse(dto.MainItemId, out var mainGuid))
            {
                return Results.BadRequest("Invalid MainItemId format");
            }

            var mergeGuids = dto.MergeItemIds
                .Select(x => Guid.TryParse(x, out var g) ? (Guid?)g : null)
                .Where(x => x.HasValue && x.Value != mainGuid)
                .Select(x => x!.Value)
                .Distinct()
                .ToArray();

            if (mergeGuids.Length == 0)
            {
                return Results.Ok();
            }

            var connStr = db.Database.GetConnectionString();
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            try
            {
                var prms = new { mainId = mainGuid, mergeIds = mergeGuids, now = DateTime.UtcNow };

                await conn.ExecuteAsync("UPDATE invoices SET partner_id = @mainId WHERE partner_id = ANY(@mergeIds);", prms, tx);
                await conn.ExecuteAsync("UPDATE funds_slips SET partner_id = @mainId WHERE partner_id = ANY(@mergeIds);", prms, tx);
                await conn.ExecuteAsync("UPDATE partner_slip_lines SET partner_id = @mainId WHERE partner_id = ANY(@mergeIds);", prms, tx);
                await conn.ExecuteAsync("UPDATE partner_transfer_lines SET partner_id = @mainId WHERE partner_id = ANY(@mergeIds);", prms, tx);

                if (dto.DisableMergedItems)
                {
                    await conn.ExecuteAsync("UPDATE partners SET is_disabled = true, updated_at = @now WHERE id = ANY(@mergeIds);", prms, tx);
                }

                await tx.CommitAsync(ct);
                return Results.Ok();
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync(ct);
                Console.WriteLine($"[MERGE ERROR]: {ex}");
                return Results.Problem($"Merge failed: {ex.Message}");
            }
        });

        // 3. ФАСЕТЫ ДЛЯ ПАРТНЕРОВ
        group.MapGet("/facets", async (string? fields, MermerDbContext db, CancellationToken ct) =>
        {
            var fieldList = fields?.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                  .Select(f => f.Trim())
                                  .ToArray() ?? Array.Empty<string>();

            var result = new Dictionary<string, Dictionary<string, int>>();

            foreach (var field in fieldList)
            {
                if (field.Equals("Group", StringComparison.OrdinalIgnoreCase) || field.Equals("GroupNames", StringComparison.OrdinalIgnoreCase))
                {
                    var groups = await db.Partners
                        .AsNoTracking()
                        .Where(x => !string.IsNullOrEmpty(x.Group))
                        .GroupBy(x => x.Group!)
                        .Select(g => new { Key = g.Key, Count = g.Count() })
                        .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

                    result[field] = groups;
                }
                else if (field.Equals("Tags", StringComparison.OrdinalIgnoreCase) || field.Equals("TagNames", StringComparison.OrdinalIgnoreCase))
                {
                    var allTags = await db.Partners
                        .AsNoTracking()
                        .Where(x => x.Tags != null && x.Tags.Length > 0)
                        .Select(x => x.Tags)
                        .ToListAsync(ct);

                    var tagCounts = allTags
                        .SelectMany(t => t!)
                        .GroupBy(t => t)
                        .ToDictionary(g => g.Key, g => g.Count());

                    result[field] = tagCounts;
                }
                else
                {
                    result[field] = new Dictionary<string, int>();
                }
            }

            return Results.Ok(result);
        })
        .WithName("PartnersGetFacets");

        group.MapGet("/next-code", async (MermerDbContext db) =>
        {
            var count = await db.Partners.CountAsync();
            var nextCode = $"P-{(count + 1):D5}";
            return Results.Ok(new { code = nextCode });
        });

        // 4. РАСЧЕТ БАЛАНСОВ ПАРТНЕРОВ
        group.MapGet("/balances/by-type", async (HttpRequest req, MermerDbContext db, CancellationToken ct) =>
        {
            string? partnerId = req.Query["partnerId"].FirstOrDefault();
            string? fromStr = req.Query["from"].FirstOrDefault();
            string? tillStr = req.Query["till"].FirstOrDefault();

            var fUtc = ParseSafeDate(fromStr, isTill: false);
            var tUtc = ParseSafeDate(tillStr, isTill: true, fromStr);

            Guid? singlePartnerGuid = Guid.TryParse(partnerId, out var pG) ? pG : null;

            var officeParamValues = req.Query["officeIds"].Concat(req.Query["officeId"]);
            var targetOfficeGuids = officeParamValues
                .Select(x => Guid.TryParse(x, out var g) ? (Guid?)g : null)
                .Where(x => x.HasValue)
                .Select(x => x!.Value)
                .Distinct()
                .ToArray();

            var defCur = await db.Currencies.AsNoTracking().FirstOrDefaultAsync(c => c.IsDefault && !c.IsDisabled, ct)
                         ?? await db.Currencies.AsNoTracking().FirstOrDefaultAsync(c => !c.IsDisabled, ct);
            Guid defaultCurrencyId = defCur?.Id ?? Guid.Empty;

            var defOffice = await db.Offices.AsNoTracking().FirstOrDefaultAsync(o => !o.IsDisabled, ct);
            Guid defaultOfficeGuid = defOffice?.Id ?? Guid.Empty;

            const string sql = """
                WITH def_cur AS (
                    SELECT @defCurId::uuid AS id
                ),
                raw_moves AS (
                    SELECT 
                    i.partner_id,
                    COALESCE(i.office_id, @defOffice) AS office_id,
                    i.date,
                    CASE WHEN i.invoice_type = 'Sales' 
                         THEN GREATEST(0, (
                             COALESCE((SELECT SUM(il.quantity * (il.price * CASE 
                                 WHEN i.display_currency_id IS NULL OR i.display_currency_id = (SELECT id FROM def_cur) THEN 1.0
                                 ELSE COALESCE(cr.multiplier / NULLIF(cr.divider, 0), 1.0)
                             END)) FROM invoice_lines il WHERE il.invoice_id = i.id), 0)
                             - COALESCE((SELECT SUM(ip.amount * CASE 
                                 WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                 ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
                             END) FROM invoice_payments ip 
                             LEFT JOIN LATERAL (SELECT r.multiplier, r.divider FROM currency_rates r WHERE r.currency_id = ip.currency_id AND r.valid_from <= i.date ORDER BY r.valid_from DESC LIMIT 1) pcr ON true
                             WHERE ip.invoice_id = i.id AND ip.payment_type = 'Payment'), 0)
                             + COALESCE((SELECT SUM(ip.amount * CASE 
                                 WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                 ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
                             END) FROM invoice_payments ip 
                             LEFT JOIN LATERAL (SELECT r.multiplier, r.divider FROM currency_rates r WHERE r.currency_id = ip.currency_id AND r.valid_from <= i.date ORDER BY r.valid_from DESC LIMIT 1) pcr ON true
                             WHERE ip.invoice_id = i.id AND ip.payment_type = 'Change'), 0)
                         ))
                         ELSE 0 
                    END AS sales,
                    CASE WHEN i.invoice_type = 'SalesReturn' 
                         THEN GREATEST(0, (
                             COALESCE((SELECT SUM(il.quantity * (il.price * CASE 
                                 WHEN i.display_currency_id IS NULL OR i.display_currency_id = (SELECT id FROM def_cur) THEN 1.0
                                 ELSE COALESCE(cr.multiplier / NULLIF(cr.divider, 0), 1.0)
                             END)) FROM invoice_lines il WHERE il.invoice_id = i.id), 0)
                             - COALESCE((SELECT SUM(ip.amount * CASE 
                                 WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                 ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
                             END) FROM invoice_payments ip 
                             LEFT JOIN LATERAL (SELECT r.multiplier, r.divider FROM currency_rates r WHERE r.currency_id = ip.currency_id AND r.valid_from <= i.date ORDER BY r.valid_from DESC LIMIT 1) pcr ON true
                             WHERE ip.invoice_id = i.id AND ip.payment_type = 'Payment'), 0)
                             + COALESCE((SELECT SUM(ip.amount * CASE 
                                 WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                 ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
                             END) FROM invoice_payments ip 
                             LEFT JOIN LATERAL (SELECT r.multiplier, r.divider FROM currency_rates r WHERE r.currency_id = ip.currency_id AND r.valid_from <= i.date ORDER BY r.valid_from DESC LIMIT 1) pcr ON true
                             WHERE ip.invoice_id = i.id AND ip.payment_type = 'Change'), 0)
                         ))
                         ELSE 0 
                    END AS sales_return,
                    CASE WHEN i.invoice_type = 'Purchase' 
                         THEN GREATEST(0, (
                             COALESCE((SELECT SUM(il.quantity * (il.price * CASE 
                                 WHEN i.display_currency_id IS NULL OR i.display_currency_id = (SELECT id FROM def_cur) THEN 1.0
                                 ELSE COALESCE(cr.multiplier / NULLIF(cr.divider, 0), 1.0)
                             END)) FROM invoice_lines il WHERE il.invoice_id = i.id), 0)
                             - COALESCE((SELECT SUM(ip.amount * CASE 
                                 WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                 ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
                             END) FROM invoice_payments ip 
                             LEFT JOIN LATERAL (SELECT r.multiplier, r.divider FROM currency_rates r WHERE r.currency_id = ip.currency_id AND r.valid_from <= i.date ORDER BY r.valid_from DESC LIMIT 1) pcr ON true
                             WHERE ip.invoice_id = i.id AND ip.payment_type = 'Payment'), 0)
                             + COALESCE((SELECT SUM(ip.amount * CASE 
                                 WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                 ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
                             END) FROM invoice_payments ip 
                             LEFT JOIN LATERAL (SELECT r.multiplier, r.divider FROM currency_rates r WHERE r.currency_id = ip.currency_id AND r.valid_from <= i.date ORDER BY r.valid_from DESC LIMIT 1) pcr ON true
                             WHERE ip.invoice_id = i.id AND ip.payment_type = 'Change'), 0)
                         ))
                         ELSE 0 
                    END AS purchase,
                    CASE WHEN i.invoice_type = 'PurchaseReturn' 
                         THEN GREATEST(0, (
                             COALESCE((SELECT SUM(il.quantity * (il.price * CASE 
                                 WHEN i.display_currency_id IS NULL OR i.display_currency_id = (SELECT id FROM def_cur) THEN 1.0
                                 ELSE COALESCE(cr.multiplier / NULLIF(cr.divider, 0), 1.0)
                             END)) FROM invoice_lines il WHERE il.invoice_id = i.id), 0)
                             - COALESCE((SELECT SUM(ip.amount * CASE 
                                 WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                 ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
                             END) FROM invoice_payments ip 
                             LEFT JOIN LATERAL (SELECT r.multiplier, r.divider FROM currency_rates r WHERE r.currency_id = ip.currency_id AND r.valid_from <= i.date ORDER BY r.valid_from DESC LIMIT 1) pcr ON true
                             WHERE ip.invoice_id = i.id AND ip.payment_type = 'Payment'), 0)
                             + COALESCE((SELECT SUM(ip.amount * CASE 
                                 WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                 ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
                             END) FROM invoice_payments ip 
                             LEFT JOIN LATERAL (SELECT r.multiplier, r.divider FROM currency_rates r WHERE r.currency_id = ip.currency_id AND r.valid_from <= i.date ORDER BY r.valid_from DESC LIMIT 1) pcr ON true
                             WHERE ip.invoice_id = i.id AND ip.payment_type = 'Change'), 0)
                         ))
                         ELSE 0 
                    END AS purchase_return,
                    0::numeric AS opening,
                    0::numeric AS revision,
                    0::numeric AS transfer,
                    0::numeric AS payment,
                    0::numeric AS collection
                FROM invoices i
                LEFT JOIN LATERAL (
                    SELECT r.multiplier, r.divider 
                    FROM currency_rates r 
                    WHERE r.currency_id = i.display_currency_id AND r.valid_from <= i.date 
                    ORDER BY r.valid_from DESC LIMIT 1
                ) cr ON true
                WHERE i.partner_id IS NOT NULL 
                  AND i.is_disabled = false
                  AND i.debit_credit_left_amount = true
                  AND (@singlePartner::uuid IS NULL OR i.partner_id = @singlePartner)
                  AND (cardinality(@offices::uuid[]) = 0 OR COALESCE(i.office_id, @defOffice) = ANY(@offices))

                    UNION ALL

                    SELECT 
                        psl.partner_id,
                        COALESCE(ps.office_id, @defOffice) AS office_id,
                        ps.date,
                        0, 0, 0, 0,
                        CASE WHEN ps.slip_type = 'PartnerOpeningBalance' THEN (psl.debit_amount - psl.credit_amount) ELSE 0 END AS opening,
                        CASE WHEN ps.slip_type = 'PartnerBalanceRevision' THEN (psl.debit_amount - psl.credit_amount) ELSE 0 END AS revision,
                        0, 0, 0
                    FROM partner_slip_lines psl
                    JOIN partner_slips ps ON ps.id = psl.partner_slip_id
                    WHERE psl.partner_id IS NOT NULL 
                      AND ps.is_disabled = false
                      AND (@singlePartner::uuid IS NULL OR psl.partner_id = @singlePartner)
                      AND (cardinality(@offices::uuid[]) = 0 OR COALESCE(ps.office_id, @defOffice) = ANY(@offices))

                    UNION ALL

                    SELECT 
                        ptl.partner_id,
                        COALESCE(ptl.office_id, @defOffice) AS office_id,
                        pt.date,
                        0, 0, 0, 0, 0, 0,
                        (ptl.debit_amount - ptl.credit_amount) AS transfer,
                        0, 0
                    FROM partner_transfer_lines ptl
                    JOIN partner_transfers pt ON pt.id = ptl.partner_transfer_id
                    WHERE ptl.partner_id IS NOT NULL 
                      AND pt.is_disabled = false
                      AND (@singlePartner::uuid IS NULL OR ptl.partner_id = @singlePartner)
                      AND (cardinality(@offices::uuid[]) = 0 OR COALESCE(ptl.office_id, @defOffice) = ANY(@offices))

                    UNION ALL

                    SELECT 
                        fs.partner_id,
                        COALESCE(fs.office_id, @defOffice) AS office_id,
                        fs.date,
                        0, 0, 0, 0, 0, 0, 0,
                        CASE WHEN fs.funds_slip_type = 'Expense' OR fs.funds_slip_type = 'Payment' 
                             THEN (fsl.amount * CASE 
                                     WHEN fsl.currency_id IS NULL OR fsl.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                     ELSE COALESCE(line_cr.multiplier / NULLIF(line_cr.divider, 0), 1.0)
                                   END) 
                             ELSE 0 
                        END AS payment,
                        CASE WHEN fs.funds_slip_type = 'Income' OR fs.funds_slip_type = 'Collection' 
                             THEN (fsl.amount * CASE 
                                     WHEN fsl.currency_id IS NULL OR fsl.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                     ELSE COALESCE(line_cr.multiplier / NULLIF(line_cr.divider, 0), 1.0)
                                   END) 
                             ELSE 0 
                        END AS collection
                    FROM funds_slip_lines fsl
                    JOIN funds_slips fs ON fs.id = fsl.funds_slip_id
                    LEFT JOIN LATERAL (
                        SELECT r.multiplier, r.divider 
                        FROM currency_rates r 
                        WHERE r.currency_id = fsl.currency_id AND r.valid_from <= fs.date 
                        ORDER BY r.valid_from DESC LIMIT 1
                    ) line_cr ON true
                    WHERE fs.partner_id IS NOT NULL 
                      AND fs.is_disabled = false
                      AND (@singlePartner::uuid IS NULL OR fs.partner_id = @singlePartner)
                      AND (cardinality(@offices::uuid[]) = 0 OR COALESCE(fs.office_id, @defOffice) = ANY(@offices))
                ),
                aggregated AS (
                    SELECT 
                        rm.partner_id,
                        rm.office_id,
                        COALESCE(SUM(CASE WHEN rm.date < @from THEN 
                            (rm.opening + rm.revision + rm.transfer + rm.sales - rm.sales_return - rm.purchase + rm.purchase_return + rm.payment - rm.collection) 
                        ELSE 0 END), 0)::numeric(18,4) AS "StartingBalance",

                        COALESCE(SUM(CASE WHEN rm.date >= @from AND rm.date <= @till THEN rm.opening ELSE 0 END), 0)::numeric(18,4) AS "PartnerOpeningBalance",
                        COALESCE(SUM(CASE WHEN rm.date >= @from AND rm.date <= @till THEN rm.revision ELSE 0 END), 0)::numeric(18,4) AS "PartnerBalanceRevision",
                        COALESCE(SUM(CASE WHEN rm.date >= @from AND rm.date <= @till THEN rm.transfer ELSE 0 END), 0)::numeric(18,4) AS "PartnerTransfer",
                        COALESCE(SUM(CASE WHEN rm.date >= @from AND rm.date <= @till THEN rm.sales ELSE 0 END), 0)::numeric(18,4) AS "Sales",
                        COALESCE(SUM(CASE WHEN rm.date >= @from AND rm.date <= @till THEN rm.sales_return ELSE 0 END), 0)::numeric(18,4) AS "SalesReturn",
                        COALESCE(SUM(CASE WHEN rm.date >= @from AND rm.date <= @till THEN rm.purchase ELSE 0 END), 0)::numeric(18,4) AS "Purchase",
                        COALESCE(SUM(CASE WHEN rm.date >= @from AND rm.date <= @till THEN rm.purchase_return ELSE 0 END), 0)::numeric(18,4) AS "PurchaseReturn",
                        COALESCE(SUM(CASE WHEN rm.date >= @from AND rm.date <= @till THEN rm.payment ELSE 0 END), 0)::numeric(18,4) AS "Payment",
                        COALESCE(SUM(CASE WHEN rm.date >= @from AND rm.date <= @till THEN rm.collection ELSE 0 END), 0)::numeric(18,4) AS "Collection"
                    FROM raw_moves rm
                    GROUP BY rm.partner_id, rm.office_id
                )
                SELECT 
                    a.partner_id::text AS "PartnerId",
                    a.office_id::text AS "OfficeId",
                    a."StartingBalance",
                    a."PartnerOpeningBalance",
                    a."PartnerBalanceRevision",
                    a."PartnerTransfer",
                    a."Sales",
                    a."SalesReturn",
                    a."Purchase",
                    a."PurchaseReturn",
                    a."Payment",
                    a."Collection",
                    (a."Sales" + a."PurchaseReturn" + a."Payment" + 
                     CASE WHEN a."PartnerOpeningBalance" > 0 THEN a."PartnerOpeningBalance" ELSE 0 END + 
                     CASE WHEN a."PartnerBalanceRevision" > 0 THEN a."PartnerBalanceRevision" ELSE 0 END + 
                     CASE WHEN a."PartnerTransfer" > 0 THEN a."PartnerTransfer" ELSE 0 END
                    )::numeric(18,4) AS "Debit",
                    (a."Purchase" + a."SalesReturn" + a."Collection" + 
                     CASE WHEN a."PartnerOpeningBalance" < 0 THEN -a."PartnerOpeningBalance" ELSE 0 END + 
                     CASE WHEN a."PartnerBalanceRevision" < 0 THEN -a."PartnerBalanceRevision" ELSE 0 END + 
                     CASE WHEN a."PartnerTransfer" < 0 THEN -a."PartnerTransfer" ELSE 0 END
                    )::numeric(18,4) AS "Credit",
                    (a."StartingBalance" + 
                     (a."PartnerOpeningBalance" + a."PartnerBalanceRevision" + a."PartnerTransfer" + a."Sales" - a."SalesReturn" - a."Purchase" + a."PurchaseReturn" + a."Payment" - a."Collection")
                    )::numeric(18,4) AS "ResultingBalanceInCustomCurrency"
                FROM aggregated a
                JOIN partners p ON p.id = a.partner_id
                WHERE NOT p.is_disabled
                  AND (
                      a."StartingBalance" != 0 OR 
                      a."Sales" != 0 OR 
                      a."SalesReturn" != 0 OR 
                      a."Purchase" != 0 OR 
                      a."PurchaseReturn" != 0 OR 
                      a."Payment" != 0 OR 
                      a."Collection" != 0 OR 
                      a."PartnerOpeningBalance" != 0 OR 
                      a."PartnerBalanceRevision" != 0 OR 
                      a."PartnerTransfer" != 0
                  )
                ORDER BY a."Sales" DESC;
                """;

            var connStr = db.Database.GetConnectionString();
            await using var conn = new NpgsqlConnection(connStr);
            var result = await conn.QueryAsync(new CommandDefinition(
                sql,
                new
                {
                    singlePartner = singlePartnerGuid,
                    offices = targetOfficeGuids,
                    defOffice = defaultOfficeGuid,
                    defCurId = defaultCurrencyId,
                    from = fUtc,
                    till = tUtc
                },
                cancellationToken: ct));

            var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = null };
            return Results.Json(result, jsonOptions);
        });

        group.MapGet("/balances", () => Results.Ok(Array.Empty<object>()));

        // 5. СОХРАНЕНИЕ ПАРТНЕРА
        Func<HttpRequest, MermerDbContext, Task<IResult>> savePartnerHandler = async (request, db) =>
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync();
            if (string.IsNullOrEmpty(body)) return Results.BadRequest("Empty body");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            string idStr = GetJsonString(root, "id", "Id");
            Guid partnerId = Guid.TryParse(idStr, out var parsedGuid) ? parsedGuid : Guid.NewGuid();

            string code = GetJsonString(root, "code", "Code") ?? $"P-{DateTime.UtcNow:yyMMddHHmmss}";
            string name = GetJsonString(root, "name", "Name") ?? "Новый партнер";
            string phone = GetJsonString(root, "phone", "Phone") ?? "";
            string address = GetJsonString(root, "address", "Address") ?? "";
            string groupName = GetJsonString(root, "group", "Group") ?? "";

            bool isDisabled = false;
            if (TryGetPropertyCaseInsensitive(root, "isDisabled", out var disProp) ||
                TryGetPropertyCaseInsensitive(root, "IsDisabled", out disProp))
            {
                if (disProp.ValueKind == JsonValueKind.True) isDisabled = true;
                else if (disProp.ValueKind == JsonValueKind.False) isDisabled = false;
            }

            var tagsList = ExtractTagsFromRawJson(root);

            var existing = await db.Partners.FirstOrDefaultAsync(p => p.Id == partnerId);
            if (existing == null)
            {
                var entity = new PartnerEntity
                {
                    Id = partnerId,
                    Code = code,
                    Name = name,
                    Phone = phone,
                    Address = address,
                    Group = groupName,
                    Tags = tagsList.ToArray(),
                    IsDisabled = isDisabled,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                await db.Partners.AddAsync(entity);
            }
            else
            {
                existing.Code = code;
                existing.Name = name;
                existing.Phone = phone;
                existing.Address = address;
                existing.Group = groupName;
                existing.IsDisabled = isDisabled;
                existing.Tags = tagsList.ToArray();
                existing.UpdatedAt = DateTime.UtcNow;
            }

            await db.SaveChangesAsync();
            return Results.Content($"{{\"id\":\"{partnerId}\",\"code\":\"{code}\"}}", "application/json");
        };

        group.MapPost("/", savePartnerHandler);
        group.MapPut("/{id}", savePartnerHandler);
        routes.MapPost("/api/catalog/partners", savePartnerHandler);

        // 6. ФАСЕТЫ ДЛЯ PARTNER SLIPS
        group.MapGet("/slips/facets", async (string? fields, MermerDbContext db, CancellationToken ct) =>
        {
            var connStr = db.Database.GetConnectionString()!;

            if (!string.IsNullOrEmpty(fields))
            {
                var facets = await FacetsHelper.GetEntityFacetsAsync(connStr, "partner_slips", fields, ct);
                return Results.Ok(facets);
            }

            var todayUtc = DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc);
            var tomorrowUtc = todayUtc.AddDays(1);
            var yesterdayUtc = todayUtc.AddDays(-1);

            int diff = (7 + ((int)todayUtc.DayOfWeek - (int)DayOfWeek.Monday)) % 7;
            var weekStart = todayUtc.AddDays(-diff);
            var pastWeekStart = weekStart.AddDays(-7);

            var monthStart = new DateTime(todayUtc.Year, todayUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var pastMonthStart = monthStart.AddMonths(-1);

            var countToday = await db.PartnerSlips.CountAsync(s => s.Date >= todayUtc && s.Date < tomorrowUtc, ct);
            var countYesterday = await db.PartnerSlips.CountAsync(s => s.Date >= yesterdayUtc && s.Date < todayUtc, ct);
            var countWeek = await db.PartnerSlips.CountAsync(s => s.Date >= weekStart && s.Date < tomorrowUtc, ct);
            var countPastWeek = await db.PartnerSlips.CountAsync(s => s.Date >= pastWeekStart && s.Date < weekStart, ct);
            var countMonth = await db.PartnerSlips.CountAsync(s => s.Date >= monthStart && s.Date < tomorrowUtc, ct);
            var countPastMonth = await db.PartnerSlips.CountAsync(s => s.Date >= pastMonthStart && s.Date < monthStart, ct);
            var countAll = await db.PartnerSlips.CountAsync(ct);

            var entityFacets = await FacetsHelper.GetEntityFacetsAsync(connStr, "partner_slips", "GroupNames,TagNames,Group,Tags", ct);
            var groups = entityFacets.TryGetValue("Group", out var g) ? g : new Dictionary<string, int>();

            return Results.Ok(new Dictionary<string, object>
            {
                ["Group"] = groups,
                ["GroupNames"] = groups,
                ["Date"] = new Dictionary<string, int>
                {
                    { "#Today", countToday },
                    { "#Yesturday", countYesterday },
                    { "#Yesterday", countYesterday },
                    { "#This Week", countWeek },
                    { "#Past Week", countPastWeek },
                    { "#This Month", countMonth },
                    { "#Past Month", countPastMonth },
                    { "#All Records", countAll }
                }
            });
        })
        .WithName("PartnerSlipsGetFacets");

        group.MapGet("/slips/count", async (HttpRequest req, MermerDbContext db, CancellationToken ct) =>
        {
            string? fromStr = req.Query["from"].FirstOrDefault();
            string? tillStr = req.Query["till"].FirstOrDefault();

            var fDate = ParseSafeDate(fromStr, isTill: false);
            var tDate = ParseSafeDate(tillStr, isTill: true, fromStr);

            var count = await db.PartnerSlips
                .AsNoTracking()
                .Where(s => s.Date >= fDate && s.Date <= tDate)
                .CountAsync(ct);

            return Results.Ok(new { count });
        });

        group.MapGet("/slips/next-code", async (MermerDbContext db, CancellationToken ct) =>
        {
            var count = await db.PartnerSlips.CountAsync(ct);
            return Results.Ok(new { code = $"DOC-{DateTime.UtcNow:yyMMdd}{(count + 1):D4}" });
        });

        // 7. ПОДГРУЗКА PARTNER SLIPS
        group.MapGet("/slips", async (HttpRequest req, MermerDbContext db, CancellationToken ct) =>
        {
            var allConvertions = await GetCurrencyConvertionsAsync(db, DateTime.UtcNow, ct);
            int take = int.TryParse(req.Query["limit"], out var lVal) ? Math.Clamp(lVal, 1, 1000) : 200;
            int skip = int.TryParse(req.Query["offset"], out var oVal) ? Math.Max(0, oVal) : 0;

            string? fromStr = req.Query["from"].FirstOrDefault();
            string? tillStr = req.Query["till"].FirstOrDefault();

            var fDate = ParseSafeDate(fromStr, isTill: false);
            var tDate = ParseSafeDate(tillStr, isTill: true, fromStr);

            // Загружаем базовую валюту системы (USD)
            var defCur = await db.Currencies.AsNoTracking().FirstOrDefaultAsync(c => c.IsDefault && !c.IsDisabled, ct)
                         ?? await db.Currencies.AsNoTracking().FirstOrDefaultAsync(c => !c.IsDisabled, ct);
            var defaultCurrencyId = defCur?.Id;

            var allRates = await db.CurrencyRates.AsNoTracking().OrderByDescending(r => r.ValidFrom).ToListAsync(ct);

            // Локальная функция пересчета любой валюты в базовую валюту USD
            decimal ConvertToBase(decimal amount, Guid? currencyId, DateTime docDate)
            {
                if (amount == 0m || currencyId == null || currencyId == defaultCurrencyId)
                    return amount;

                var matchedRate = allRates
                    .Where(r => r.CurrencyId == currencyId.Value && r.ValidFrom.Date <= docDate.Date)
                    .OrderByDescending(r => r.ValidFrom)
                    .FirstOrDefault()
                    ?? allRates.Where(r => r.CurrencyId == currencyId.Value).OrderByDescending(r => r.ValidFrom).FirstOrDefault();

                if (matchedRate != null && matchedRate.Divider != 0m)
                {
                    return Math.Round(amount * matchedRate.Multiplier / matchedRate.Divider, 2, MidpointRounding.AwayFromZero);
                }

                return amount;
            }

            var slips = await db.PartnerSlips
                .AsNoTracking()
                .Where(s => s.Date >= fDate && s.Date <= tDate)
                .OrderByDescending(s => s.Date)
                .Skip(skip)
                .Take(take)
                .Include(s => s.Lines)
                .AsSplitQuery()
                .ToListAsync(ct);

            var result = slips.Select(s =>
            {
                decimal totalDebitUsd = 0m;
                decimal totalCreditUsd = 0m;

                if (s.Lines != null && s.Lines.Any())
                {
                    foreach (var l in s.Lines)
                    {
                        totalDebitUsd += ConvertToBase(l.DebitAmount, l.DebitCurrencyId ?? defaultCurrencyId, s.Date.UtcDateTime);
                        totalCreditUsd += ConvertToBase(l.CreditAmount, l.CreditCurrencyId ?? defaultCurrencyId, s.Date.UtcDateTime);
                    }
                }

                return new
                {
                    Id = s.Id.ToString(),
                    Code = s.Code,
                    Date = s.Date.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss"),
                    SlipType = s.SlipType == "PartnerOpeningBalance" ? 0 : 1,
                    Type = s.SlipType,
                    OfficeId = s.OfficeId?.ToString(),
                    UserName = s.UserName ?? "admin",
                    Group = s.Group ?? string.Empty,
                    Tags = s.Tags != null ? s.Tags.ToList() : new List<string>(),
                    Description = s.Description ?? string.Empty,
                    IsDisabled = s.IsDisabled,
                    IsCompleted = s.IsCompleted,
                    DocType = "PartnerSlip",
                    DebitTotal = totalDebitUsd,
                    CreditTotal = totalCreditUsd,
                    Lines = s.Lines != null && s.Lines.Any()
                        ? s.Lines.Select(l => (object)new
                        {
                            Id = l.Id.ToString(),
                            PartnerId = l.PartnerId?.ToString(),
                            DebitAmount = l.DebitAmount,
                            DebitCurrencyId = l.DebitCurrencyId?.ToString(),
                            CreditAmount = l.CreditAmount,
                            CreditCurrencyId = l.CreditCurrencyId?.ToString()
                        }).ToList()
                        : new List<object>(),
                    CurrencyConvertions = allConvertions
                };
            });

            var jsonOptions = new JsonSerializerOptions
            {
                PropertyNamingPolicy = null,
                ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles
            };

            return Results.Json(result, jsonOptions);
        });

        // 8. СОХРАНЕНИЕ PARTNER SLIPS
        Func<HttpRequest, MermerDbContext, Task<IResult>> saveSlipHandler = async (request, db) =>
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync();
            if (string.IsNullOrEmpty(body)) return Results.BadRequest("Empty body");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            string idStr = GetJsonString(root, "id", "Id");
            Guid slipId = Guid.TryParse(idStr, out var parsedGuid) && parsedGuid != Guid.Empty ? parsedGuid : Guid.NewGuid();

            string code = GetJsonString(root, "code", "Code") ?? $"DOC-{DateTime.UtcNow:yyMMddHHmmss}";
            string slipType = GetJsonString(root, "type", "Type", "slipType", "SlipType") ?? "PartnerOpeningBalance";

            string offStr = GetJsonString(root, "officeId", "OfficeId");
            Guid? officeGuid = Guid.TryParse(offStr, out var parsedOff) && parsedOff != Guid.Empty ? parsedOff : null;

            if (!officeGuid.HasValue)
            {
                var defOffice = await db.Offices.AsNoTracking().FirstOrDefaultAsync(o => !o.IsDisabled);
                officeGuid = defOffice?.Id;
            }

            DateTimeOffset slipDate = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
            string dateStr = GetJsonString(root, "date", "Date");
            if (!string.IsNullOrEmpty(dateStr))
            {
                if (DateTimeOffset.TryParse(dateStr.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
                    slipDate = new DateTimeOffset(dto.DateTime, TimeSpan.Zero);
                else if (DateTime.TryParse(dateStr.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
                    slipDate = new DateTimeOffset(parsedDate, TimeSpan.Zero);
            }

            string groupName = GetJsonString(root, "group", "Group") ?? string.Empty;
            string description = GetJsonString(root, "description", "Description") ?? string.Empty;
            string userName = GetJsonString(root, "userName", "UserName") ?? "admin";
            var tagsList = ExtractTagsFromRawJson(root);

            var existing = await db.PartnerSlips
                .Include(s => s.Lines)
                .FirstOrDefaultAsync(s => s.Id == slipId);

            // Создаем словарь существующих строк для сохранения их оригинальной валюты
            var existingLinesMap = existing?.Lines?
                .Where(l => l.Id != Guid.Empty)
                .ToDictionary(l => l.Id) ?? new Dictionary<Guid, PartnerSlipLineEntity>();

            var linesList = new List<PartnerSlipLineEntity>();
            if (TryGetPropertyCaseInsensitive(root, "lines", out var linesProp) && linesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var l in linesProp.EnumerateArray())
                {
                    string lineIdStr = GetJsonString(l, "id", "Id");
                    Guid lineId = Guid.TryParse(lineIdStr, out var parsedLineGuid) && parsedLineGuid != Guid.Empty
                        ? parsedLineGuid
                        : Guid.NewGuid();

                    string partnerIdStr = GetJsonString(l, "partnerId", "PartnerId");
                    Guid? pGuid = Guid.TryParse(partnerIdStr, out var parsedP) ? parsedP : null;

                    decimal debit = GetJsonDecimal(l, "debitAmount", "DebitAmount", "debit", "Debit");
                    decimal credit = GetJsonDecimal(l, "creditAmount", "CreditAmount", "credit", "Credit");

                    string debitCurStr = GetJsonString(l, "debitCurrencyId", "DebitCurrencyId", "currencyId", "CurrencyId");
                    Guid? debitCurGuid = Guid.TryParse(debitCurStr, out var pDebCur) ? pDebCur : null;

                    string creditCurStr = GetJsonString(l, "creditCurrencyId", "CreditCurrencyId", "currencyId", "CurrencyId");
                    Guid? creditCurGuid = Guid.TryParse(creditCurStr, out var pCredCur) ? pCredCur : null;

                    // Подтягиваем старую валюту из базы ТОЛЬКО если клиент не прислал новую валюту:
                    if (existingLinesMap.TryGetValue(lineId, out var oldLine))
                    {
                        if (!debitCurGuid.HasValue && oldLine.DebitCurrencyId.HasValue)
                            debitCurGuid = oldLine.DebitCurrencyId;

                        if (!creditCurGuid.HasValue && oldLine.CreditCurrencyId.HasValue)
                            creditCurGuid = oldLine.CreditCurrencyId;
                    }

                    // Если указан Кредит, но валюта не задана — берем валюту дебета или дефолтную валюту системы
                    if (credit > 0 && !creditCurGuid.HasValue)
                    {
                        creditCurGuid = debitCurGuid
                            ?? (await db.Currencies.Where(c => c.IsDefault && !c.IsDisabled).Select(c => (Guid?)c.Id).FirstOrDefaultAsync())
                            ?? (await db.Currencies.Where(c => !c.IsDisabled).Select(c => (Guid?)c.Id).FirstOrDefaultAsync());
                    }

                    // Если указан Дебет, но валюта не задана — берем валюту кредита
                    if (debit > 0 && !debitCurGuid.HasValue)
                    {
                        debitCurGuid = creditCurGuid;
                    }

                    linesList.Add(new PartnerSlipLineEntity
                    {
                        Id = lineId,
                        PartnerSlipId = slipId,
                        PartnerId = pGuid,
                        DebitAmount = debit,
                        DebitCurrencyId = debitCurGuid,
                        CreditAmount = credit,
                        CreditCurrencyId = creditCurGuid
                    });
                }
            }

            if (existing == null)
            {
                var entity = new PartnerSlipEntity
                {
                    Id = slipId,
                    Code = code,
                    Date = slipDate,
                    SlipType = slipType,
                    OfficeId = officeGuid,
                    UserName = userName,
                    Group = groupName,
                    Tags = tagsList.ToArray(),
                    Description = description,
                    IsCompleted = true,
                    IsDisabled = false,
                    Lines = linesList,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                await db.PartnerSlips.AddAsync(entity);
            }
            else
            {
                existing.Code = code;
                existing.SlipType = slipType;
                existing.OfficeId = officeGuid;
                existing.UserName = userName;
                existing.Group = groupName;
                existing.Tags = tagsList.ToArray();
                existing.Description = description;

                if (TryGetPropertyCaseInsensitive(root, "isCompleted", out var compProp) && (compProp.ValueKind == JsonValueKind.True || compProp.ValueKind == JsonValueKind.False))
                    existing.IsCompleted = compProp.GetBoolean();

                if (TryGetPropertyCaseInsensitive(root, "isDisabled", out var disProp) && (disProp.ValueKind == JsonValueKind.True || disProp.ValueKind == JsonValueKind.False))
                    existing.IsDisabled = disProp.GetBoolean();

                existing.UpdatedAt = DateTime.UtcNow;

                if (existing.Lines != null && existing.Lines.Any())
                {
                    db.PartnerSlipLines.RemoveRange(existing.Lines);
                }

                if (linesList.Any())
                {
                    await db.PartnerSlipLines.AddRangeAsync(linesList);
                }
            }

            await db.SaveChangesAsync();
            return Results.Content($"{{\"id\":\"{slipId}\",\"code\":\"{code}\"}}", "application/json");
        };

        group.MapPost("/slips", saveSlipHandler);
        group.MapPut("/slips/{id}", saveSlipHandler);

        // 9. ФАСЕТЫ ДЛЯ PARTNER TRANSFERS
        group.MapGet("/transfers/facets", async (string? fields, MermerDbContext db, CancellationToken ct) =>
        {
            var todayUtc = DateTime.SpecifyKind(DateTime.UtcNow.Date, DateTimeKind.Utc);
            var tomorrowUtc = todayUtc.AddDays(1);
            var yesterdayUtc = todayUtc.AddDays(-1);

            int diff = (7 + ((int)todayUtc.DayOfWeek - (int)DayOfWeek.Monday)) % 7;
            var weekStart = todayUtc.AddDays(-diff);
            var pastWeekStart = weekStart.AddDays(-7);

            var monthStart = new DateTime(todayUtc.Year, todayUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var pastMonthStart = monthStart.AddMonths(-1);
            var yearStart = new DateTime(todayUtc.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            var countToday = await db.PartnerTransfers.CountAsync(t => t.Date >= todayUtc && t.Date < tomorrowUtc, ct);
            var countYesterday = await db.PartnerTransfers.CountAsync(t => t.Date >= yesterdayUtc && t.Date < todayUtc, ct);
            var countWeek = await db.PartnerTransfers.CountAsync(t => t.Date >= weekStart && t.Date < tomorrowUtc, ct);
            var countPastWeek = await db.PartnerTransfers.CountAsync(t => t.Date >= pastWeekStart && t.Date < weekStart, ct);
            var countMonth = await db.PartnerTransfers.CountAsync(t => t.Date >= monthStart && t.Date < tomorrowUtc, ct);
            var countPastMonth = await db.PartnerTransfers.CountAsync(t => t.Date >= pastMonthStart && t.Date < monthStart, ct);
            var countYear = await db.PartnerTransfers.CountAsync(t => t.Date >= yearStart, ct);
            var countAll = await db.PartnerTransfers.CountAsync(ct);

            var connStr = db.Database.GetConnectionString()!;
            var entityFacets = await FacetsHelper.GetEntityFacetsAsync(connStr, "partner_transfers", fields ?? "GroupNames,TagNames,Group,Tags", ct);
            var groups = entityFacets.TryGetValue("Group", out var g) ? g : new Dictionary<string, int>();

            return Results.Ok(new Dictionary<string, object>
            {
                ["Group"] = groups,
                ["GroupNames"] = groups,
                ["Date"] = new Dictionary<string, int>
                {
                    { "#Today", countToday },
                    { "#Yesturday", countYesterday },
                    { "#Yesterday", countYesterday },
                    { "#This Week", countWeek },
                    { "#Past Week", countPastWeek },
                    { "#This Month", countMonth },
                    { "#Past Month", countPastMonth },
                    { "#This Year", countYear },
                    { "#All Records", countAll }
                }
            });
        })
        .WithName("PartnerTransfersGetFacets");

        group.MapGet("/transfers/count", async (HttpRequest req, MermerDbContext db, CancellationToken ct) =>
        {
            string? fromStr = req.Query["from"].FirstOrDefault();
            string? tillStr = req.Query["till"].FirstOrDefault();

            var fDate = ParseSafeDate(fromStr, isTill: false);
            var tDate = ParseSafeDate(tillStr, isTill: true, fromStr); // <-- передаем fromStr

            var count = await db.PartnerTransfers
             .AsNoTracking()
             .Where(t => t.Date >= fDate && t.Date <= tDate)
             .CountAsync(ct);

            return Results.Ok(new { count });
        })
        .WithName("PartnerTransfersGetCount");

        // 10. ПОДГРУЗКА ПЕРЕВОДОВ PARTNER TRANSFERS
        group.MapGet("/transfers", async (HttpRequest req, MermerDbContext db, CancellationToken ct) =>
        {
            int take = int.TryParse(req.Query["limit"], out var lVal) ? Math.Clamp(lVal, 1, 1000) : 200;
            int skip = int.TryParse(req.Query["offset"], out var oVal) ? Math.Max(0, oVal) : 0;

            string? fromStr = req.Query["from"].FirstOrDefault();
            string? tillStr = req.Query["till"].FirstOrDefault();

            var fDate = ParseSafeDate(fromStr, isTill: false);
            var tDate = ParseSafeDate(tillStr, isTill: true, fromStr);

            var transfers = await db.PartnerTransfers
                .AsNoTracking()
                .Where(t => t.Date >= fDate && t.Date <= tDate)
                .OrderBy(t => t.Group == null ? string.Empty : t.Group.Trim())
                .ThenByDescending(t => t.Date)
                .Skip(skip)
                .Take(take)
                .Include(t => t.Lines)
                .AsSplitQuery()
                .ToListAsync(ct);

            var allRates = await db.CurrencyRates.AsNoTracking().ToListAsync(ct);

            var result = transfers.Select(t =>
            {
                var usedCurrencyIds = t.Lines != null
                    ? t.Lines.Select(l => l.DebitCurrencyId)
                             .Union(t.Lines.Select(l => l.CreditCurrencyId))
                             .Where(c => c.HasValue)
                             .Select(c => c!.Value)
                             .Distinct()
                             .ToList()
                    : new List<Guid>();

                var currencyConvertions = usedCurrencyIds.Select(cId =>
                {
                    var rate = allRates
                        .Where(r => r.CurrencyId == cId && r.ValidFrom <= t.Date.UtcDateTime)
                        .OrderByDescending(r => r.ValidFrom)
                        .FirstOrDefault();

                    return (object)new
                    {
                        Id = Guid.NewGuid().ToString(),
                        CurrencyId = cId.ToString(),
                        Multiplier = rate?.Multiplier ?? 1m,
                        Divider = rate?.Divider ?? 1m
                    };
                }).ToList();

                string normalizedGroup = string.IsNullOrWhiteSpace(t.Group) ? string.Empty : t.Group.Trim();

                // Считаем суммы Дебета и Кредита строк перевода
                decimal totalDebit = t.Lines?.Sum(l => l.DebitAmount) ?? 0m;
                decimal totalCredit = t.Lines?.Sum(l => l.CreditAmount) ?? 0m;

                // Конфликт возникает при любом расхождении (больше или меньше)
                bool isConflicted = totalDebit != totalCredit;

                return new
                {
                    Id = t.Id.ToString(),
                    Code = t.Code,
                    Date = t.Date.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss"),
                    Type = "PartnerTransfer",
                    UserName = t.UserName ?? "admin",
                    Group = normalizedGroup,
                    Tags = t.Tags != null ? t.Tags.ToList() : new List<string>(),
                    Description = t.Description ?? string.Empty,
                    TotalDebit = totalDebit,
                    TotalCredit = totalCredit,
                    IsDisabled = t.IsDisabled,
                    IsCompleted = t.IsCompleted,
                    IsConflicted = isConflicted, // ДОБАВЛЕНО: передача флага конфликта в клиент
                    DocType = "PartnerTransfer",
                    Lines = t.Lines != null && t.Lines.Any()
                        ? t.Lines.Select(l => (object)new
                        {
                            Id = l.Id.ToString(),
                            OfficeId = l.OfficeId?.ToString(),
                            PartnerId = l.PartnerId?.ToString(),
                            DebitAmount = l.DebitAmount,
                            DebitCurrencyId = l.DebitCurrencyId?.ToString(),
                            CreditAmount = l.CreditAmount,
                            CreditCurrencyId = l.CreditCurrencyId?.ToString()
                        }).ToList()
                        : new List<object>(),
                    CurrencyConvertions = currencyConvertions
                };
            });

            var jsonOptions = new JsonSerializerOptions
            {
                PropertyNamingPolicy = null,
                ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles
            };

            return Results.Json(result, jsonOptions);
        });

        // 11. СОХРАНЕНИЕ ПЕРЕВОДОВ PARTNER TRANSFERS
        Func<HttpRequest, MermerDbContext, Task<IResult>> savePartnerTransferHandler = async (request, db) =>
        {
            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync();
            if (string.IsNullOrEmpty(body)) return Results.BadRequest("Empty body");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            string idStr = GetJsonString(root, "id", "Id");
            Guid transferId = Guid.TryParse(idStr, out var parsedGuid) && parsedGuid != Guid.Empty ? parsedGuid : Guid.NewGuid();

            string code = GetJsonString(root, "code", "Code") ?? $"DOC-{DateTime.UtcNow:yyMMddHHmmss}";

            DateTimeOffset transferDate = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
            string dateStr = GetJsonString(root, "date", "Date");
            if (!string.IsNullOrEmpty(dateStr))
            {
                if (DateTimeOffset.TryParse(dateStr.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
                    transferDate = new DateTimeOffset(dto.DateTime, TimeSpan.Zero);
                else if (DateTime.TryParse(dateStr.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
                    transferDate = new DateTimeOffset(parsedDate, TimeSpan.Zero);
            }

            string rawGroup = GetJsonString(root, "group", "Group");
            string groupName = string.IsNullOrWhiteSpace(rawGroup) ? string.Empty : rawGroup.Trim();

            string description = GetJsonString(root, "description", "Description") ?? string.Empty;
            string userName = GetJsonString(root, "userName", "UserName") ?? "admin";
            var tagsList = ExtractTagsFromRawJson(root);

            // ИСПРАВЛЕНИЕ: считываем флаги IsDisabled и IsCompleted из JSON
            bool isCompleted = true;
            if (TryGetPropertyCaseInsensitive(root, "isCompleted", out var compProp) || TryGetPropertyCaseInsensitive(root, "IsCompleted", out compProp))
            {
                if (compProp.ValueKind == JsonValueKind.True) isCompleted = true;
                else if (compProp.ValueKind == JsonValueKind.False) isCompleted = false;
            }

            bool isDisabled = false;
            if (TryGetPropertyCaseInsensitive(root, "isDisabled", out var disProp) || TryGetPropertyCaseInsensitive(root, "IsDisabled", out disProp))
            {
                if (disProp.ValueKind == JsonValueKind.True) isDisabled = true;
                else if (disProp.ValueKind == JsonValueKind.False) isDisabled = false;
            }

            var defOffice = await db.Offices.AsNoTracking().FirstOrDefaultAsync(o => !o.IsDisabled);
            Guid? defaultOfficeId = defOffice?.Id;

            string? rootOffStr = GetJsonString(root, "officeId", "OfficeId");
            Guid? rootOfficeId = Guid.TryParse(rootOffStr, out var parsedRootOff) && parsedRootOff != Guid.Empty
                ? parsedRootOff
                : defaultOfficeId;

            var defCur = await db.Currencies.AsNoTracking().FirstOrDefaultAsync(c => c.IsDefault && !c.IsDisabled)
                         ?? await db.Currencies.AsNoTracking().FirstOrDefaultAsync(c => !c.IsDisabled);
            Guid? defaultCurrencyId = defCur?.Id;

            var existing = await db.PartnerTransfers
                .Include(t => t.Lines)
                .FirstOrDefaultAsync(t => t.Id == transferId);

            // Сохраняем словарь существующих строк для фиксации их оригинальной валюты
            var existingLinesMap = existing?.Lines?
                .Where(l => l.Id != Guid.Empty)
                .ToDictionary(l => l.Id) ?? new Dictionary<Guid, PartnerTransferLineEntity>();

            var linesList = new List<PartnerTransferLineEntity>();
            if (TryGetPropertyCaseInsensitive(root, "lines", out var linesProp) && linesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var l in linesProp.EnumerateArray())
                {
                    string lineIdStr = GetJsonString(l, "id", "Id");
                    Guid lineId = Guid.TryParse(lineIdStr, out var parsedLineGuid) && parsedLineGuid != Guid.Empty
                        ? parsedLineGuid
                        : Guid.NewGuid();

                    string officeIdStr = GetJsonString(l, "officeId", "OfficeId");
                    Guid? oGuid = Guid.TryParse(officeIdStr, out var parsedO) && parsedO != Guid.Empty
                        ? parsedO
                        : rootOfficeId;

                    string partnerIdStr = GetJsonString(l, "partnerId", "PartnerId");
                    Guid? pGuid = Guid.TryParse(partnerIdStr, out var parsedP) ? parsedP : null;

                    string debitCurStr = GetJsonString(l, "debitCurrencyId", "DebitCurrencyId");
                    Guid? debitCurGuid = Guid.TryParse(debitCurStr, out var pDebCur) && pDebCur != Guid.Empty
                        ? pDebCur
                        : defaultCurrencyId;

                    string creditCurStr = GetJsonString(l, "creditCurrencyId", "CreditCurrencyId");
                    Guid? creditCurGuid = Guid.TryParse(creditCurStr, out var pCredCur) && pCredCur != Guid.Empty
                        ? pCredCur
                        : defaultCurrencyId;

                    decimal debit = GetJsonDecimal(l, "debitAmount", "DebitAmount");
                    decimal credit = GetJsonDecimal(l, "creditAmount", "CreditAmount");

                    // Если строка уже сохранена в базе — фиксируем её исходную валюту
                    if (existingLinesMap.TryGetValue(lineId, out var oldLine))
                    {
                        if (oldLine.DebitCurrencyId.HasValue)
                            debitCurGuid = oldLine.DebitCurrencyId;

                        if (oldLine.CreditCurrencyId.HasValue)
                            creditCurGuid = oldLine.CreditCurrencyId;
                    }

                    linesList.Add(new PartnerTransferLineEntity
                    {
                        Id = lineId,
                        PartnerTransferId = transferId,
                        OfficeId = oGuid,
                        PartnerId = pGuid,
                        DebitAmount = debit,
                        DebitCurrencyId = debitCurGuid,
                        CreditAmount = credit,
                        CreditCurrencyId = creditCurGuid
                    });
                }
            }

            if (existing == null)
            {
                var entity = new PartnerTransferEntity
                {
                    Id = transferId,
                    Code = code,
                    Date = transferDate,
                    UserName = userName,
                    Group = groupName,
                    Tags = tagsList.ToArray(),
                    Description = description,
                    IsCompleted = isCompleted,
                    IsDisabled = isDisabled,
                    Lines = linesList,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                await db.PartnerTransfers.AddAsync(entity);
            }
            else
            {
                existing.Code = code;
                existing.UserName = userName;
                existing.Group = groupName;
                existing.Tags = tagsList.ToArray();
                existing.Description = description;
                existing.IsCompleted = isCompleted; // ИСПРАВЛЕНО
                existing.IsDisabled = isDisabled;   // ИСПРАВЛЕНО
                existing.UpdatedAt = DateTime.UtcNow;

                if (existing.Lines != null && existing.Lines.Any())
                {
                    db.PartnerTransferLines.RemoveRange(existing.Lines);
                }
                if (linesList.Any())
                {
                    await db.PartnerTransferLines.AddRangeAsync(linesList);
                }
            }

            await db.SaveChangesAsync();
            return Results.Content($"{{\"id\":\"{transferId}\",\"code\":\"{code}\"}}", "application/json");
        };

        // регистрируем оба роута:
        group.MapPost("/transfers", savePartnerTransferHandler);
        group.MapPut("/transfers/{id}", savePartnerTransferHandler);

        // 12. ПОДСЧЕТ КОЛИЧЕСТВА ДВИЖЕНИЙ ДЛЯ ПЛИТОК ДАТ
        group.MapGet("/actions/count", async (HttpRequest req, MermerDbContext db, CancellationToken ct) =>
        {
            string? partnerId = req.Query["partnerId"].FirstOrDefault();
            string? fromStr = req.Query["from"].FirstOrDefault();
            string? tillStr = req.Query["till"].FirstOrDefault();

            var fUtc = ParseSafeDate(fromStr, isTill: false);
            var tUtc = ParseSafeDate(tillStr, isTill: true, fromStr);

            Guid? pGuid = Guid.TryParse(partnerId, out var g) ? g : null;

            var officeParamValues = req.Query["officeIds"].Concat(req.Query["officeId"]);
            var targetOfficeGuids = officeParamValues
                .Select(x => Guid.TryParse(x, out var og) ? (Guid?)og : null)
                .Where(x => x.HasValue)
                .Select(x => x!.Value)
                .Distinct()
                .ToArray();

            var defOffice = await db.Offices.AsNoTracking().FirstOrDefaultAsync(o => !o.IsDisabled, ct);
            Guid defaultOfficeGuid = defOffice?.Id ?? Guid.Empty;

            string? compStr = req.Query["completed"].FirstOrDefault()
                           ?? req.Query["isCompleted"].FirstOrDefault()
                           ?? req.Query["IsCompleted"].FirstOrDefault();

            bool? completed = true;
            if (!string.IsNullOrWhiteSpace(compStr))
            {
                if (compStr.Equals("all", StringComparison.OrdinalIgnoreCase))
                    completed = null;
                else if (bool.TryParse(compStr, out var bVal))
                    completed = bVal;
                else if (compStr == "0")
                    completed = false;
            }

            const string sql = """
            SELECT 
                (
                    SELECT COUNT(*)
                    FROM invoices i
                    WHERE i.partner_id IS NOT NULL 
                      AND i.debit_credit_left_amount = true
                      AND (@partner::uuid IS NULL OR i.partner_id = @partner)
                      AND (cardinality(@offices::uuid[]) = 0 OR COALESCE(i.office_id, @defOffice) = ANY(@offices))
                      AND i.date >= @from AND i.date <= @till
                      AND (@completed::bool IS NULL OR i.is_completed = @completed)
                )
                +
                (
                    SELECT COUNT(*)
                    FROM partner_slip_lines psl
                    JOIN partner_slips ps ON ps.id = psl.partner_slip_id
                    WHERE psl.partner_id IS NOT NULL
                      AND (@partner::uuid IS NULL OR psl.partner_id = @partner)
                      AND (cardinality(@offices::uuid[]) = 0 OR COALESCE(ps.office_id, @defOffice) = ANY(@offices))
                      AND ps.date >= @from AND ps.date <= @till
                      AND (@completed::bool IS NULL OR ps.is_completed = @completed)
                )
                +
                (
                    SELECT COUNT(*)
                    FROM partner_transfer_lines ptl
                    JOIN partner_transfers pt ON pt.id = ptl.partner_transfer_id
                    WHERE ptl.partner_id IS NOT NULL
                      AND (@partner::uuid IS NULL OR ptl.partner_id = @partner)
                      AND (cardinality(@offices::uuid[]) = 0 OR COALESCE(ptl.office_id, @defOffice) = ANY(@offices))
                      AND pt.date >= @from AND pt.date <= @till
                      AND (@completed::bool IS NULL OR pt.is_completed = @completed)
                )
                +
                (
                    SELECT COUNT(*)
                    FROM funds_slips fs
                    WHERE fs.partner_id IS NOT NULL
                      AND (@partner::uuid IS NULL OR fs.partner_id = @partner)
                      AND (cardinality(@offices::uuid[]) = 0 OR COALESCE(fs.office_id, @defOffice) = ANY(@offices))
                      AND fs.date >= @from AND fs.date <= @till
                      AND (@completed::bool IS NULL OR fs.is_completed = @completed)
                ) AS "Count";
            """;

            var connStr = db.Database.GetConnectionString();
            await using var conn = new NpgsqlConnection(connStr);
            var totalCount = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                sql,
                new { partner = pGuid, offices = targetOfficeGuids, defOffice = defaultOfficeGuid, from = fUtc, till = tUtc, completed },
                cancellationToken: ct));

            return Results.Ok(new { count = totalCount });
        });

        // 13. РЕЕСТР ДВИЖЕНИЙ ПО ПАРТНЕРАМ (СОРТИРОВКА ОТ РАННИХ К ПОЗДНИМ)
        group.MapGet("/actions", async (HttpRequest req, MermerDbContext db, CancellationToken ct) =>
        {
            int take = int.TryParse(req.Query["limit"], out var lVal) ? Math.Clamp(lVal, 1, 50000) : 10000;
            string? partnerId = req.Query["partnerId"].FirstOrDefault();
            string? fromStr = req.Query["from"].FirstOrDefault();
            string? tillStr = req.Query["till"].FirstOrDefault();

            var fUtc = ParseSafeDate(fromStr, isTill: false);
            var tUtc = ParseSafeDate(tillStr, isTill: true, fromStr);

            Guid? pGuid = Guid.TryParse(partnerId, out var g) ? g : null;

            var officeParamValues = req.Query["officeIds"].Concat(req.Query["officeId"]);
            var targetOfficeGuids = officeParamValues
                .Select(x => Guid.TryParse(x, out var og) ? (Guid?)og : null)
                .Where(x => x.HasValue)
                .Select(x => x!.Value)
                .Distinct()
                .ToArray();

            var defCur = await db.Currencies.AsNoTracking().FirstOrDefaultAsync(c => c.IsDefault && !c.IsDisabled, ct)
                         ?? await db.Currencies.AsNoTracking().FirstOrDefaultAsync(c => !c.IsDisabled, ct);
            Guid defaultCurrencyId = defCur?.Id ?? Guid.Empty;

            var defOffice = await db.Offices.AsNoTracking().FirstOrDefaultAsync(o => !o.IsDisabled, ct);
            Guid defaultOfficeGuid = defOffice?.Id ?? Guid.Empty;

            string? compStr = req.Query["completed"].FirstOrDefault()
                           ?? req.Query["isCompleted"].FirstOrDefault()
                           ?? req.Query["IsCompleted"].FirstOrDefault();

            bool? completed = null;
            if (!string.IsNullOrWhiteSpace(compStr))
            {
                if (bool.TryParse(compStr, out var bVal))
                    completed = bVal;
                else if (compStr == "1")
                    completed = true;
                else if (compStr == "0")
                    completed = false;
            }

            const string sql = """
WITH def_cur AS (
    SELECT @defCurId::uuid AS id
),
filtered_invoices AS (
    SELECT 
        i.id, i.code, i.invoice_type, i.date, i.office_id, i.partner_id, i.user_name, i.is_completed, i.is_disabled, i.display_currency_id
    FROM invoices i
    WHERE i.partner_id IS NOT NULL 
      AND i.debit_credit_left_amount = true
      AND (@partner::uuid IS NULL OR i.partner_id = @partner)
      AND (cardinality(@offices::uuid[]) = 0 OR COALESCE(i.office_id, @defOffice) = ANY(@offices))
      AND i.date >= @from AND i.date <= @till
      AND (@completed::bool IS NULL OR i.is_completed = @completed)
    ORDER BY i.date ASC
    LIMIT @take
),
invoice_totals AS (
    SELECT 
        fi.id,
        COALESCE((
            SELECT SUM(il.quantity * (il.price * CASE 
                WHEN fi.display_currency_id IS NULL OR fi.display_currency_id = (SELECT id FROM def_cur) THEN 1.0
                ELSE COALESCE(cr.multiplier / NULLIF(cr.divider, 0), 1.0)
            END))
            FROM invoice_lines il 
            WHERE il.invoice_id = fi.id
        ), 0) AS lines_total,
        COALESCE((
            SELECT SUM(ip.amount * CASE 
                WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
            END)
            FROM invoice_payments ip
            LEFT JOIN LATERAL (
                SELECT r.multiplier, r.divider 
                FROM currency_rates r 
                WHERE r.currency_id = ip.currency_id AND r.valid_from <= fi.date 
                ORDER BY r.valid_from DESC LIMIT 1
            ) pcr ON true
            WHERE ip.invoice_id = fi.id AND ip.payment_type = 'Payment'
        ), 0) AS pay_total,
        COALESCE((
            SELECT SUM(ip.amount * CASE 
                WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
            END)
            FROM invoice_payments ip
            LEFT JOIN LATERAL (
                SELECT r.multiplier, r.divider 
                FROM currency_rates r 
                WHERE r.currency_id = ip.currency_id AND r.valid_from <= fi.date 
                ORDER BY r.valid_from DESC LIMIT 1
            ) pcr ON true
            WHERE ip.invoice_id = fi.id AND ip.payment_type = 'Change'
        ), 0) AS change_total
    FROM filtered_invoices fi
    LEFT JOIN LATERAL (
        SELECT r.multiplier, r.divider 
        FROM currency_rates r 
        WHERE r.currency_id = fi.display_currency_id AND r.valid_from <= fi.date 
        ORDER BY r.valid_from DESC LIMIT 1
    ) cr ON true
),
raw_actions AS (
    SELECT 
        fi.id::text                               AS "TransactionId",
        fi.code                                   AS "TransactionCode",
        fi.invoice_type                           AS "TransactionType",
        (fi.date AT TIME ZONE 'UTC')              AS "TransactionDate",
        COALESCE(fi.office_id, @defOffice)::text  AS "ActionOfficeId",
        fi.partner_id::text                       AS "ActionPartnerId",
        CASE WHEN fi.invoice_type IN ('Sales', 'PurchaseReturn') 
             THEN GREATEST(0, it.lines_total - it.pay_total + it.change_total)
             ELSE 0 END AS "ActionDebit",
        CASE WHEN fi.invoice_type IN ('Purchase', 'SalesReturn') 
             THEN GREATEST(0, it.lines_total - it.pay_total + it.change_total)
             ELSE 0 END AS "ActionCredit",
        fi.user_name                              AS "TransactionUserName",
        fi.is_completed                           AS "TransactionIsCompleted",
        fi.is_disabled                            AS "TransactionIsDisabled"
    FROM filtered_invoices fi
    JOIN invoice_totals it ON it.id = fi.id

    UNION ALL

    SELECT 
        fs.id::text                               AS "TransactionId",
        fs.code                                   AS "TransactionCode",
        COALESCE(fs.funds_slip_type, 'Collection') AS "TransactionType",
        (fs.date AT TIME ZONE 'UTC')              AS "TransactionDate",
        COALESCE(fs.office_id, @defOffice)::text  AS "ActionOfficeId",
        fs.partner_id::text                       AS "ActionPartnerId",
        CASE WHEN fs.funds_slip_type IN ('Expense', 'Payment') 
             THEN COALESCE((
                 SELECT SUM(fsl.amount * CASE 
                     WHEN fsl.currency_id IS NULL OR fsl.currency_id = (SELECT id FROM def_cur) THEN 1.0
                     ELSE COALESCE(line_cr.multiplier / NULLIF(line_cr.divider, 0), 1.0)
                 END)
                 FROM funds_slip_lines fsl 
                 LEFT JOIN LATERAL (
                     SELECT r.multiplier, r.divider 
                     FROM currency_rates r 
                     WHERE r.currency_id = fsl.currency_id AND r.valid_from <= fs.date 
                     ORDER BY r.valid_from DESC LIMIT 1
                 ) line_cr ON true
                 WHERE fsl.funds_slip_id = fs.id
             ), 0) 
             ELSE 0 END AS "ActionDebit",
        CASE WHEN fs.funds_slip_type IN ('Income', 'Collection', 'FundsOpening', 'FundsRevisionExceed') 
             THEN COALESCE((
                 SELECT SUM(fsl.amount * CASE 
                     WHEN fsl.currency_id IS NULL OR fsl.currency_id = (SELECT id FROM def_cur) THEN 1.0
                     ELSE COALESCE(line_cr.multiplier / NULLIF(line_cr.divider, 0), 1.0)
                 END)
                 FROM funds_slip_lines fsl 
                 LEFT JOIN LATERAL (
                     SELECT r.multiplier, r.divider 
                     FROM currency_rates r 
                     WHERE r.currency_id = fsl.currency_id AND r.valid_from <= fs.date 
                     ORDER BY r.valid_from DESC LIMIT 1
                 ) line_cr ON true
                 WHERE fsl.funds_slip_id = fs.id
             ), 0) 
             ELSE 0 END AS "ActionCredit",
        COALESCE(fs.user_name, 'admin')           AS "TransactionUserName",
        fs.is_completed                           AS "TransactionIsCompleted",
        fs.is_disabled                            AS "TransactionIsDisabled"
    FROM funds_slips fs
    WHERE fs.partner_id IS NOT NULL 
      AND (@partner::uuid IS NULL OR fs.partner_id = @partner)
      AND (cardinality(@offices::uuid[]) = 0 OR COALESCE(fs.office_id, @defOffice) = ANY(@offices))
      AND fs.date >= @from AND fs.date <= @till
      AND (@completed::bool IS NULL OR fs.is_completed = @completed)

UNION ALL

SELECT 
    pt.id::text                               AS "TransactionId",
    pt.code                                   AS "TransactionCode",
    'PartnerTransfer'                         AS "TransactionType",
    (pt.date AT TIME ZONE 'UTC')              AS "TransactionDate",
    COALESCE(ptl.office_id, @defOffice)::text AS "ActionOfficeId",
    ptl.partner_id::text                      AS "ActionPartnerId",
    (ptl.debit_amount * CASE 
        WHEN ptl.debit_currency_id IS NULL OR ptl.debit_currency_id = (SELECT id FROM def_cur) THEN 1.0
        ELSE COALESCE(td_cr.multiplier / NULLIF(td_cr.divider, 0), 1.0)
    END)::numeric(18,4)                       AS "ActionDebit",
    (ptl.credit_amount * CASE 
        WHEN ptl.credit_currency_id IS NULL OR ptl.credit_currency_id = (SELECT id FROM def_cur) THEN 1.0
        ELSE COALESCE(tc_cr.multiplier / NULLIF(tc_cr.divider, 0), 1.0)
    END)::numeric(18,4)                       AS "ActionCredit",
    COALESCE(pt.user_name, 'admin')           AS "TransactionUserName",
    pt.is_completed                           AS "TransactionIsCompleted",
    pt.is_disabled                            AS "TransactionIsDisabled"
FROM partner_transfer_lines ptl
JOIN partner_transfers pt ON pt.id = ptl.partner_transfer_id
LEFT JOIN LATERAL (
    SELECT r.multiplier, r.divider 
    FROM currency_rates r 
    WHERE r.currency_id = ptl.debit_currency_id AND r.valid_from <= pt.date 
    ORDER BY r.valid_from DESC LIMIT 1
) td_cr ON true
LEFT JOIN LATERAL (
    SELECT r.multiplier, r.divider 
    FROM currency_rates r 
    WHERE r.currency_id = ptl.credit_currency_id AND r.valid_from <= pt.date 
    ORDER BY r.valid_from DESC LIMIT 1
) tc_cr ON true
WHERE ptl.partner_id IS NOT NULL
  AND (@partner::uuid IS NULL OR ptl.partner_id = @partner)
  AND (cardinality(@offices::uuid[]) = 0 OR COALESCE(ptl.office_id, @defOffice) = ANY(@offices))
  AND pt.date >= @from AND pt.date <= @till
  AND (@completed::bool IS NULL OR pt.is_completed = @completed)

    UNION ALL

SELECT 
    ps.id::text                               AS "TransactionId",
    ps.code                                   AS "TransactionCode",
    ps.slip_type                              AS "TransactionType",
    (ps.date AT TIME ZONE 'UTC')              AS "TransactionDate",
    COALESCE(ps.office_id, @defOffice)::text  AS "ActionOfficeId",
    psl.partner_id::text                      AS "ActionPartnerId",
    (psl.debit_amount * CASE 
        WHEN psl.debit_currency_id IS NULL OR psl.debit_currency_id = (SELECT id FROM def_cur) THEN 1.0
        ELSE COALESCE(d_cr.multiplier / NULLIF(d_cr.divider, 0), 1.0)
    END)::numeric(18,4)                       AS "ActionDebit",
    (psl.credit_amount * CASE 
        WHEN psl.credit_currency_id IS NULL OR psl.credit_currency_id = (SELECT id FROM def_cur) THEN 1.0
        ELSE COALESCE(c_cr.multiplier / NULLIF(c_cr.divider, 0), 1.0)
    END)::numeric(18,4)                       AS "ActionCredit",
    ps.user_name                              AS "TransactionUserName",
    ps.is_completed                           AS "TransactionIsCompleted",
    ps.is_disabled                            AS "TransactionIsDisabled"
FROM partner_slip_lines psl
JOIN partner_slips ps ON ps.id = psl.partner_slip_id
LEFT JOIN LATERAL (
    SELECT r.multiplier, r.divider 
    FROM currency_rates r 
    WHERE r.currency_id = psl.debit_currency_id AND r.valid_from <= ps.date 
    ORDER BY r.valid_from DESC LIMIT 1
) d_cr ON true
LEFT JOIN LATERAL (
    SELECT r.multiplier, r.divider 
    FROM currency_rates r 
    WHERE r.currency_id = psl.credit_currency_id AND r.valid_from <= ps.date 
    ORDER BY r.valid_from DESC LIMIT 1
) c_cr ON true
WHERE psl.partner_id IS NOT NULL
  AND (@partner::uuid IS NULL OR psl.partner_id = @partner)
  AND (cardinality(@offices::uuid[]) = 0 OR COALESCE(ps.office_id, @defOffice) = ANY(@offices))
  AND ps.date >= @from AND ps.date <= @till
  AND (@completed::bool IS NULL OR ps.is_completed = @completed)
  )
SELECT 
    *,
    ("ActionDebit" - "ActionCredit")::numeric(18,4) AS "ActionEffect",
    ("ActionDebit" - "ActionCredit")::numeric(18,4) AS "ActionEffectInCustomCurrency",
    '' AS "TransactionGroup",
    ARRAY[]::text[] AS "TransactionTags"
FROM raw_actions
ORDER BY "TransactionDate" ASC
LIMIT @take;
""";

            var connStr = db.Database.GetConnectionString();
            await using var conn = new NpgsqlConnection(connStr);
            var rawList = await conn.QueryAsync(new CommandDefinition(
                sql,
                new { partner = pGuid, offices = targetOfficeGuids, defOffice = defaultOfficeGuid, defCurId = defaultCurrencyId, from = fUtc, till = tUtc, completed, take },
                cancellationToken: ct));

            var result = rawList.Select(r =>
            {
                DateTime dtRaw = r.TransactionDate is DateTimeOffset dto
                    ? dto.UtcDateTime
                    : r.TransactionDate is DateTime dt
                        ? (dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt)
                        : Convert.ToDateTime(r.TransactionDate);

                return new
                {
                    TransactionId = (string)r.TransactionId,
                    TransactionCode = (string)r.TransactionCode,
                    TransactionType = (string)r.TransactionType,
                    TransactionDate = dtRaw.ToString("yyyy-MM-ddTHH:mm:ss"),
                    ActionOfficeId = (string)r.ActionOfficeId,
                    ActionPartnerId = (string)r.ActionPartnerId,
                    ActionDebit = (decimal)r.ActionDebit,
                    ActionCredit = (decimal)r.ActionCredit,
                    ActionEffect = (decimal)r.ActionEffect,
                    ActionEffectInCustomCurrency = (decimal)r.ActionEffectInCustomCurrency,
                    TransactionUserName = (string)r.TransactionUserName,
                    TransactionGroup = (string)r.TransactionGroup,
                    TransactionTags = (string[])r.TransactionTags,
                    TransactionIsCompleted = (bool)r.TransactionIsCompleted,
                    TransactionIsDisabled = (bool)r.TransactionIsDisabled
                };
            }).ToList();

            var jsonOptions = new JsonSerializerOptions
            {
                PropertyNamingPolicy = null,
                ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles
            };

            return Results.Json(result, jsonOptions);
        });

        // 14. ПОЛУЧЕНИЕ СУММАРНОГО САЛЬДО ПО ПАРТНЕРУ НА ДАТУ
        group.MapGet("/balance-to-date", async (HttpRequest req, MermerDbContext db, CancellationToken ct) =>
        {
            string? officeId = req.Query["officeId"].FirstOrDefault();
            string? partnerId = req.Query["partnerId"].FirstOrDefault();
            string? dateStr = req.Query["date"].FirstOrDefault();
            string? excludeId = req.Query["excludeId"].FirstOrDefault();

            if (string.IsNullOrWhiteSpace(officeId) || string.IsNullOrWhiteSpace(partnerId))
                return Results.Ok(new { Balance = 0m });

            Guid? pGuid = Guid.TryParse(partnerId, out var g) ? g : null;
            Guid? oGuid = Guid.TryParse(officeId, out var og) ? og : null;
            Guid? exGuid = Guid.TryParse(excludeId, out var eg) ? eg : null;

            if (!pGuid.HasValue)
                return Results.Ok(new { Balance = 0m });

            DateTimeOffset dUtc;
            if (!string.IsNullOrEmpty(dateStr))
            {
                var parsed = ParseSafeDate(dateStr, isTill: false);
                dUtc = parsed.TimeOfDay == TimeSpan.Zero
                    ? new DateTimeOffset(parsed.Date.AddDays(1).AddTicks(-1), TimeSpan.Zero)
                    : parsed;
            }
            else
            {
                dUtc = new DateTimeOffset(DateTime.UtcNow, TimeSpan.Zero);
            }

            var defCur = await db.Currencies.AsNoTracking().FirstOrDefaultAsync(c => c.IsDefault && !c.IsDisabled, ct)
                         ?? await db.Currencies.AsNoTracking().FirstOrDefaultAsync(ct);
            Guid defaultCurrencyId = defCur?.Id ?? Guid.Empty;

            var defOffice = await db.Offices.AsNoTracking().FirstOrDefaultAsync(o => !o.IsDisabled, ct);
            Guid defaultOfficeGuid = defOffice?.Id ?? Guid.Empty;

            const string sql = """
                WITH def_cur AS (
                    SELECT @defCurId::uuid AS id
                ),
                moves AS (
                    -- 1. Накладные (только неоплаченный остаток "на запись", как в /balances/by-type)
                    SELECT 
                        CASE WHEN i.invoice_type IN ('Sales', 'PurchaseReturn') 
                             THEN GREATEST(0, (
                                 COALESCE((SELECT SUM(il.quantity * (il.price * CASE 
                                     WHEN i.display_currency_id IS NULL OR i.display_currency_id = (SELECT id FROM def_cur) THEN 1.0
                                     ELSE COALESCE(cr.multiplier / NULLIF(cr.divider, 0), 1.0)
                                 END)) FROM invoice_lines il WHERE il.invoice_id = i.id), 0)
                                 - COALESCE((SELECT SUM(ip.amount * CASE 
                                     WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                     ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
                                 END) FROM invoice_payments ip 
                                 LEFT JOIN LATERAL (SELECT r.multiplier, r.divider FROM currency_rates r WHERE r.currency_id = ip.currency_id AND r.valid_from <= i.date ORDER BY r.valid_from DESC LIMIT 1) pcr ON true
                                 WHERE ip.invoice_id = i.id AND ip.payment_type = 'Payment'), 0)
                                 + COALESCE((SELECT SUM(ip.amount * CASE 
                                     WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                     ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
                                 END) FROM invoice_payments ip 
                                 LEFT JOIN LATERAL (SELECT r.multiplier, r.divider FROM currency_rates r WHERE r.currency_id = ip.currency_id AND r.valid_from <= i.date ORDER BY r.valid_from DESC LIMIT 1) pcr ON true
                                 WHERE ip.invoice_id = i.id AND ip.payment_type = 'Change'), 0)
                             ))
                             ELSE 0 
                        END AS debit,
                        CASE WHEN i.invoice_type IN ('Purchase', 'SalesReturn') 
                             THEN GREATEST(0, (
                                 COALESCE((SELECT SUM(il.quantity * (il.price * CASE 
                                     WHEN i.display_currency_id IS NULL OR i.display_currency_id = (SELECT id FROM def_cur) THEN 1.0
                                     ELSE COALESCE(cr.multiplier / NULLIF(cr.divider, 0), 1.0)
                                 END)) FROM invoice_lines il WHERE il.invoice_id = i.id), 0)
                                 - COALESCE((SELECT SUM(ip.amount * CASE 
                                     WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                     ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
                                 END) FROM invoice_payments ip 
                                 LEFT JOIN LATERAL (SELECT r.multiplier, r.divider FROM currency_rates r WHERE r.currency_id = ip.currency_id AND r.valid_from <= i.date ORDER BY r.valid_from DESC LIMIT 1) pcr ON true
                                 WHERE ip.invoice_id = i.id AND ip.payment_type = 'Payment'), 0)
                                 + COALESCE((SELECT SUM(ip.amount * CASE 
                                     WHEN ip.currency_id IS NULL OR ip.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                     ELSE COALESCE(pcr.multiplier / NULLIF(pcr.divider, 0), 1.0)
                                 END) FROM invoice_payments ip 
                                 LEFT JOIN LATERAL (SELECT r.multiplier, r.divider FROM currency_rates r WHERE r.currency_id = ip.currency_id AND r.valid_from <= i.date ORDER BY r.valid_from DESC LIMIT 1) pcr ON true
                                 WHERE ip.invoice_id = i.id AND ip.payment_type = 'Change'), 0)
                             ))
                             ELSE 0 
                        END AS credit
                    FROM invoices i
                    LEFT JOIN LATERAL (
                        SELECT r.multiplier, r.divider 
                        FROM currency_rates r 
                        WHERE r.currency_id = i.display_currency_id AND r.valid_from <= i.date 
                        ORDER BY r.valid_from DESC LIMIT 1
                    ) cr ON true
                    WHERE i.partner_id = @partner
                      AND i.is_disabled = false
                      AND i.debit_credit_left_amount = true
                      AND (@office::uuid IS NULL OR COALESCE(i.office_id, @defOffice) = @office)
                      AND i.date <= @docDate
                      AND (@excludeId::uuid IS NULL OR i.id <> @excludeId)

                    UNION ALL

                    -- 2. Кассовые ордера
                    SELECT 
                        CASE WHEN fs.funds_slip_type IN ('Expense', 'Payment') THEN
                            COALESCE(SUM(fsl.amount * CASE 
                                WHEN fsl.currency_id IS NULL OR fsl.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                ELSE COALESCE(line_cr.multiplier / NULLIF(line_cr.divider, 0), 1.0)
                            END), 0)
                        ELSE 0 END AS debit,
                        CASE WHEN fs.funds_slip_type IN ('Income', 'Collection', 'FundsOpening', 'FundsRevisionExceed') THEN
                            COALESCE(SUM(fsl.amount * CASE 
                                WHEN fsl.currency_id IS NULL OR fsl.currency_id = (SELECT id FROM def_cur) THEN 1.0
                                ELSE COALESCE(line_cr.multiplier / NULLIF(line_cr.divider, 0), 1.0)
                            END), 0)
                        ELSE 0 END AS credit
                    FROM funds_slips fs
                    JOIN funds_slip_lines fsl ON fsl.funds_slip_id = fs.id
                    LEFT JOIN LATERAL (
                        SELECT r.multiplier, r.divider 
                        FROM currency_rates r 
                        WHERE r.currency_id = fsl.currency_id AND r.valid_from <= fs.date 
                        ORDER BY r.valid_from DESC LIMIT 1
                    ) line_cr ON true
                    WHERE fs.partner_id = @partner
                      AND fs.is_disabled = false
                      AND (@office::uuid IS NULL OR COALESCE(fs.office_id, @defOffice) = @office)
                      AND fs.date <= @docDate
                      AND (@excludeId::uuid IS NULL OR fs.id <> @excludeId)
                    GROUP BY fs.funds_slip_type

                    UNION ALL

                    -- 3. Документы взаиморасчетов
                    SELECT 
                        COALESCE(SUM(psl.debit_amount), 0) AS debit,
                        COALESCE(SUM(psl.credit_amount), 0) AS credit
                    FROM partner_slip_lines psl
                    JOIN partner_slips ps ON ps.id = psl.partner_slip_id
                    WHERE psl.partner_id = @partner
                      AND ps.is_disabled = false
                      AND (@office::uuid IS NULL OR COALESCE(ps.office_id, @defOffice) = @office)
                      AND ps.date <= @docDate
                      AND (@excludeId::uuid IS NULL OR ps.id <> @excludeId)

                    UNION ALL

                    -- 4. Переводы между партнерами
                    SELECT 
                        COALESCE(SUM(ptl.debit_amount), 0) AS debit,
                        COALESCE(SUM(ptl.credit_amount), 0) AS credit
                    FROM partner_transfer_lines ptl
                    JOIN partner_transfers pt ON pt.id = ptl.partner_transfer_id
                    WHERE ptl.partner_id = @partner
                      AND pt.is_disabled = false
                      AND (@office::uuid IS NULL OR COALESCE(ptl.office_id, @defOffice) = @office)
                      AND pt.date <= @docDate
                      AND (@excludeId::uuid IS NULL OR pt.id <> @excludeId)
                )
                SELECT COALESCE(SUM(debit - credit), 0)::numeric(18,4) AS "Balance"
                FROM moves;
                """;

            var connStr = db.Database.GetConnectionString();
            await using var conn = new NpgsqlConnection(connStr);
            var balance = await conn.ExecuteScalarAsync<decimal>(new CommandDefinition(
                sql,
                new { partner = pGuid, office = oGuid, defOffice = defaultOfficeGuid, defCurId = defaultCurrencyId, docDate = dUtc, excludeId = exGuid },
                cancellationToken: ct));

            return Results.Ok(new { Balance = balance });
        });
    }

    #region Helpers

    private static async Task<object[]> GetCurrencyConvertionsAsync(MermerDbContext db, DateTime docDate, CancellationToken ct)
    {
        var currencies = await db.Currencies.AsNoTracking().Where(c => !c.IsDisabled).ToListAsync(ct);
        var rates = await db.CurrencyRates
            .AsNoTracking()
            .Where(r => r.ValidFrom <= docDate.Date)
            .OrderByDescending(r => r.ValidFrom)
            .ToListAsync(ct);

        var convertions = new List<object>();
        foreach (var cur in currencies)
        {
            var rate = rates.FirstOrDefault(r => r.CurrencyId == cur.Id);
            decimal mult = rate?.Multiplier ?? 1m;
            decimal div = rate?.Divider ?? 1m;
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
    private static DateTime ParseCleanDate(string? dateStr)
    {
        if (string.IsNullOrWhiteSpace(dateStr)) return DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);
        dateStr = dateStr.Replace(" ", "+").Trim();

        if (DateTimeOffset.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return DateTime.SpecifyKind(dto.DateTime, DateTimeKind.Utc);

        if (DateTime.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return DateTime.SpecifyKind(dt, DateTimeKind.Utc);

        return DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc);
    }

    private static DateTimeOffset ParseSafeDate(string? raw, bool isTill, string? fromRaw = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return isTill ? DateTime.SpecifyKind(new DateTime(2099, 12, 31, 23, 59, 59), DateTimeKind.Utc)
                          : DateTime.SpecifyKind(new DateTime(2000, 1, 1), DateTimeKind.Utc);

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
            return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        }

        return isTill ? DateTime.SpecifyKind(new DateTime(2099, 12, 31, 23, 59, 59), DateTimeKind.Utc)
                      : DateTime.SpecifyKind(new DateTime(2000, 1, 1), DateTimeKind.Utc);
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

    private static bool TryGetPropertyCaseInsensitive(JsonElement element, string propName, out JsonElement value)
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

    private static string GetJsonString(JsonElement element, params string[] propNames)
    {
        foreach (var name in propNames)
        {
            if (TryGetPropertyCaseInsensitive(element, name, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString();
        }
        return string.Empty;
    }

    private static decimal GetJsonDecimal(JsonElement element, params string[] propNames)
    {
        foreach (var name in propNames)
        {
            if (TryGetPropertyCaseInsensitive(element, name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number) return prop.GetDecimal();
                if (prop.ValueKind == JsonValueKind.String && decimal.TryParse(prop.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var val)) return val;
            }
        }
        return 0m;
    }
    #endregion

    public class PartnerMergeDto
    {
        public string MainItemId { get; set; } = string.Empty;
        public string[] MergeItemIds { get; set; } = Array.Empty<string>();
        public bool DisableMergedItems { get; set; }
    }
}