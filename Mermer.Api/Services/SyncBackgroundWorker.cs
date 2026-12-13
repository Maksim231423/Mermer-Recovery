using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Mermer.Api.DTOs;
using Mermer.Data.Postgres;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mermer.Data.Postgres.Entities;

namespace Mermer.Api.Services;

public class SyncBackgroundWorker : BackgroundService
{
    private const string ServerModuleId = "9a953aa5-2fd9-418d-bcf7-fb5bd7d09553";
    private const string SyncModuleId = "6b1495a1-60aa-4420-9c30-94718c121c26";

    private readonly IServiceProvider _serviceProvider;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptionsMonitor<SyncOptions> _syncOptionsMonitor;

    public SyncBackgroundWorker(
        IServiceProvider serviceProvider,
        IHttpClientFactory httpClientFactory,
        IOptionsMonitor<SyncOptions> syncOptionsMonitor)
    {
        _serviceProvider = serviceProvider ?? throw new Exception("ServiceProvider cannot be null.");
        _httpClientFactory = httpClientFactory ?? throw new Exception("HttpClientFactory cannot be null.");
        _syncOptionsMonitor = syncOptionsMonitor ?? throw new Exception("SyncOptionsMonitor cannot be null.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var options = _syncOptionsMonitor.CurrentValue;

            if (!options.Enabled)
            {
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine("[SYNC WORKER] Offline mode active (Sync:Enabled = false). Background sync is disabled.");
                Console.ResetColor();
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                continue;
            }

            if (string.IsNullOrWhiteSpace(options.ServerUrl) || options.ServerUrl.Contains("vds.mermer-erp.com"))
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("[SYNC WORKER] Target VDS URL is invalid or unconfigured. Please configure a valid VDS server address in settings.");
                Console.ResetColor();
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                continue;
            }

            using (var scope = _serviceProvider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();
                var (serverOk, syncOk) = await CheckLicensesDirectlyAsync(db, stoppingToken);

                if (!serverOk || !syncOk)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine(string.Format(
                        "[SYNC WORKER] Synchronization halted: Server License [{0}] and Cloud Sync License [{1}] are required. Please activate licenses.",
                        serverOk ? "ACTIVE" : "MISSING",
                        syncOk ? "ACTIVE" : "MISSING"));
                    Console.ResetColor();

                    await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
                    continue;
                }
            }

            var interval = TimeSpan.FromSeconds(Math.Max(options.SyncIntervalSeconds, 5));

            try
            {
                await DoSyncCycleAsync(options, stoppingToken);
            }
            catch (Exception ex)
            {
                var detail = ex.InnerException != null ? ex.InnerException.Message : ex.Message;
                Console.ForegroundColor = ConsoleColor.DarkYellow;
                Console.WriteLine(string.Format("[SYNC WORKER] Background cycle skipped: {0}", detail));
                Console.ResetColor();
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static async Task<(bool serverOk, bool syncOk)> CheckLicensesDirectlyAsync(MermerDbContext db, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;

        var activeLicenses = await db.Licenses
            .AsNoTracking()
            .Where(l => l.IsActive && (!l.ValidTill.HasValue || l.ValidTill.Value > now))
            .ToListAsync(cancellationToken);

        bool HasModule(string targetId) => activeLicenses.Any(l =>
        {
            if (string.IsNullOrWhiteSpace(l.ModuleId)) return false;
            var parts = l.ModuleId.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return parts.Contains("all", StringComparer.OrdinalIgnoreCase) ||
                   parts.Contains(targetId, StringComparer.OrdinalIgnoreCase);
        });

        return (HasModule(ServerModuleId), HasModule(SyncModuleId));
    }

    public static string? ExtractClientIdFromLicenseKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;

        try
        {
            var parts = key.Trim().Split('.');
            if (parts.Length >= 2)
            {
                string payloadBase64 = parts[0].Replace('-', '+').Replace('_', '/');
                switch (payloadBase64.Length % 4)
                {
                    case 2: payloadBase64 += "=="; break;
                    case 3: payloadBase64 += "="; break;
                }

                var jsonBytes = Convert.FromBase64String(payloadBase64);
                using var doc = JsonDocument.Parse(jsonBytes);
                if (doc.RootElement.TryGetProperty("c", out var cProp))
                {
                    var val = cProp.GetString();
                    if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
                }
            }
        }
        catch { }

        return null;
    }

    private static async Task<string> ResolveRealClientIdAsync(MermerDbContext db, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;

        var activeLicenses = await db.Licenses
            .AsNoTracking()
            .Where(l => l.IsActive && (!l.ValidTill.HasValue || l.ValidTill.Value > now))
            .OrderByDescending(l => l.CreatedAt)
            .ToListAsync(cancellationToken);

        foreach (var lic in activeLicenses)
        {
            var extractedClient = ExtractClientIdFromLicenseKey(lic.Key);
            if (!string.IsNullOrWhiteSpace(extractedClient)) return extractedClient;
        }

        if (!string.IsNullOrWhiteSpace(LicenseManager.CurrentClientId) &&
            !string.Equals(LicenseManager.CurrentClientId, "default", StringComparison.OrdinalIgnoreCase))
        {
            return LicenseManager.CurrentClientId;
        }

        return "default";
    }

    private async Task DoSyncCycleAsync(SyncOptions options, CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();

        var currentClientId = await ResolveRealClientIdAsync(db, cancellationToken);
        db.ScopedClientId = currentClientId;

        var client = _httpClientFactory.CreateClient("VdsSyncClient");
        var baseUrl = options.ServerUrl.TrimEnd('/');

        // Фиксируем момент старта ДО выборки — защита от потери правок, сделанных во время HTTP POST
        var pushStartOffset = DateTimeOffset.UtcNow;
        var pushStartUtc = pushStartOffset.UtcDateTime;

        // 1. ВЫБОРКА ВСЕХ НЕОТПРАВЛЕННЫХ ТАБЛИЦ
        var unsyncedInvoices = await db.Invoices
            .AsNoTracking()
            .AsSplitQuery()
            .Include(i => i.Lines)
            .Include(i => i.Payments)
            .Include(i => i.Discounts)
            .Include(i => i.Overheads)
            .Include(i => i.CurrencyConvertions)
            .Include(i => i.StockUnitConvertions)
            .Where(i => !i.IsSynced)
            .OrderBy(i => i.CreatedAt)
            .Take(100)
            .ToListAsync(cancellationToken);

        var unsyncedStockSlips = await db.StockSlips.AsNoTracking().AsSplitQuery().Include(s => s.Lines).Where(s => !EF.Property<bool>(s, "IsSynced")).OrderBy(s => s.CreatedAt).Take(100).ToListAsync(cancellationToken);
        var unsyncedStockTransfers = await db.StockTransfers.AsNoTracking().AsSplitQuery().Include(s => s.Lines).Where(s => !EF.Property<bool>(s, "IsSynced")).OrderBy(s => s.CreatedAt).Take(100).ToListAsync(cancellationToken);
        var unsyncedStockRevisions = await db.StockRevisions.AsNoTracking().AsSplitQuery().Include(s => s.Lines).Where(s => !EF.Property<bool>(s, "IsSynced")).OrderBy(s => s.CreatedAt).Take(100).ToListAsync(cancellationToken);
        var unsyncedStockOrders = await db.StockOrders.AsNoTracking().AsSplitQuery().Include(s => s.Lines).Include(s => s.UnitConvertions).Where(s => !EF.Property<bool>(s, "IsSynced")).OrderBy(s => s.CreatedAt).Take(100).ToListAsync(cancellationToken);
        var unsyncedAggregatedOrders = await db.AggregatedStockOrders.AsNoTracking().AsSplitQuery().Include(s => s.Lines).Where(s => !EF.Property<bool>(s, "IsSynced")).OrderBy(s => s.CreatedAt).Take(100).ToListAsync(cancellationToken);

        var unsyncedFundsSlips = await db.FundsSlips.AsNoTracking().AsSplitQuery().Include(f => f.Lines).Where(f => !EF.Property<bool>(f, "IsSynced")).OrderBy(f => f.CreatedAt).Take(100).ToListAsync(cancellationToken);
        var unsyncedFundsTransfers = await db.FundsTransfers.AsNoTracking().AsSplitQuery().Include(f => f.Lines).Where(f => !EF.Property<bool>(f, "IsSynced")).OrderBy(f => f.CreatedAt).Take(100).ToListAsync(cancellationToken);
        var unsyncedDailyRegisters = await db.DailyFundsRegisteries.AsNoTracking().AsSplitQuery().Include(d => d.Lines).Where(d => !EF.Property<bool>(d, "IsSynced")).OrderBy(d => d.CreatedAt).Take(100).ToListAsync(cancellationToken);
        var unsyncedExpenseSlips = await db.ExpenseSlips.AsNoTracking().AsSplitQuery().Include(e => e.Lines).Where(e => !EF.Property<bool>(e, "IsSynced")).OrderBy(e => e.CreatedAt).Take(100).ToListAsync(cancellationToken);

        var unsyncedPartnerSlips = await db.PartnerSlips.AsNoTracking().AsSplitQuery().Include(p => p.Lines).Where(p => !EF.Property<bool>(p, "IsSynced")).OrderBy(p => p.CreatedAt).Take(100).ToListAsync(cancellationToken);
        var unsyncedPartnerTransfers = await db.PartnerTransfers.AsNoTracking().AsSplitQuery().Include(p => p.Lines).Where(p => !EF.Property<bool>(p, "IsSynced")).OrderBy(p => p.CreatedAt).Take(100).ToListAsync(cancellationToken);
        var unsyncedPartners = await db.Partners.AsNoTracking().Where(p => !EF.Property<bool>(p, "IsSynced")).OrderBy(p => p.CreatedAt).Take(100).ToListAsync(cancellationToken);

        bool hasDataToPush = unsyncedInvoices.Any() || unsyncedStockSlips.Any() || unsyncedStockTransfers.Any() ||
                             unsyncedStockRevisions.Any() || unsyncedStockOrders.Any() || unsyncedAggregatedOrders.Any() ||
                             unsyncedFundsSlips.Any() || unsyncedFundsTransfers.Any() || unsyncedDailyRegisters.Any() ||
                             unsyncedExpenseSlips.Any() || unsyncedPartnerSlips.Any() || unsyncedPartnerTransfers.Any() ||
                             unsyncedPartners.Any();

        if (hasDataToPush)
        {
            var pushDto = new SyncPushRequestDto
            {
                ClientId = currentClientId,

                Invoices = unsyncedInvoices.Select(i => new InvoiceSyncDto
                {
                    Id = i.Id,
                    InvoiceNumber = i.Code ?? string.Empty,
                    InvoiceType = i.InvoiceType ?? "Sales",
                    Date = i.Date.UtcDateTime,
                    DueDate = i.DueDate?.UtcDateTime,
                    ClientId = i.UserId,
                    UserName = i.UserName,
                    OfficeId = i.OfficeId,
                    WarehouseId = i.WarehouseId,
                    DepositoryId = i.DepositoryId,
                    PartnerId = i.PartnerId,
                    DisplayCurrencyId = i.DisplayCurrencyId,
                    StockPriceGroup = i.StockPriceGroup,
                    DebitCreditLeftAmount = i.DebitCreditLeftAmount,
                    IsCompleted = i.IsCompleted,
                    IsDisabled = i.IsDisabled,
                    Group = i.Group,
                    Tags = i.Tags,
                    Description = i.Description,
                    Lines = i.Lines.Where(l => l.StockId.HasValue && l.StockId.Value != Guid.Empty).Select(l => new InvoiceLineSyncDto
                    {
                        Id = l.Id,
                        SourceId = l.SourceId,
                        ProductId = l.StockId!.Value,
                        UnitId = l.UnitId,
                        CurrencyId = l.CurrencyId,
                        Quantity = l.Quantity,
                        UnitPrice = l.Price,
                        TotalPrice = l.Quantity * l.Price,
                        SortOrder = l.SortOrder
                    }).ToList(),
                    Payments = i.Payments.Select(p => new InvoicePaymentSyncDto
                    {
                        Id = p.Id,
                        PaymentType = p.PaymentType ?? "Payment",
                        Amount = p.Amount,
                        CurrencyId = p.CurrencyId,
                        SortOrder = p.SortOrder
                    }).ToList(),
                    Discounts = i.Discounts.Select(d => new InvoiceDiscountSyncDto
                    {
                        Id = d.Id,
                        DiscountType = d.DiscountType ?? "Flat",
                        Amount = d.Amount,
                        Description = d.Description,
                        SortOrder = d.SortOrder
                    }).ToList(),
                    Overheads = i.Overheads.Select(o => new InvoiceOverheadSyncDto
                    {
                        Id = o.Id,
                        Amount = o.Amount,
                        CurrencyId = o.CurrencyId,
                        Description = o.Description,
                        SortOrder = o.SortOrder
                    }).ToList(),
                    CurrencyConvertions = i.CurrencyConvertions.Select(c => new InvoiceCurrencyConvertionSyncDto
                    {
                        Id = c.Id,
                        CurrencyId = c.CurrencyId,
                        Multiplier = c.Multiplier,
                        Divider = c.Divider
                    }).ToList(),
                    StockUnitConvertions = i.StockUnitConvertions.Select(u => new InvoiceStockUnitConvertionSyncDto
                    {
                        Id = u.Id,
                        StockId = u.StockId,
                        UnitId = u.UnitId,
                        Multiplier = u.Multiplier,
                        Divider = u.Divider
                    }).ToList()
                }).ToList(),

                StockSlips = unsyncedStockSlips.Select(s => new StockSlipSyncDto
                {
                    Id = s.Id,
                    SlipNumber = s.Code ?? string.Empty,
                    SlipType = s.SlipType ?? "StockOpening",
                    Date = s.Date.UtcDateTime,
                    StockId = s.WarehouseId ?? Guid.Empty,
                    UserId = s.UserId,
                    DisplayCurrencyId = s.DisplayCurrencyId,
                    DisplayTotal = s.DisplayTotal,
                    IsCompleted = s.IsCompleted,
                    IsStockIncome = s.IsStockIncome,
                    GroupName = s.GroupName,
                    Tags = s.Tags,
                    Description = s.Description,
                    Lines = s.Lines.Where(l => l.StockId.HasValue && l.StockId.Value != Guid.Empty).Select(l => new StockSlipLineSyncDto
                    {
                        Id = l.Id,
                        ProductId = l.StockId!.Value,
                        UnitId = l.UnitId,
                        CurrencyId = l.CurrencyId,
                        Quantity = l.Quantity,
                        ActionQuantity = l.ActionQuantity,
                        Price = l.Price,
                        ActionTotal = l.ActionTotal,
                        SortOrder = l.SortOrder
                    }).ToList()
                }).ToList(),

                StockTransfers = unsyncedStockTransfers.Select(st => new StockTransferSyncDto
                {
                    Id = st.Id,
                    SlipNumber = st.Code ?? string.Empty,
                    Date = st.Date.UtcDateTime,
                    WarehouseId = st.WarehouseId,
                    DestinationWarehouseId = st.DestinationWarehouseId,
                    DisplayCurrencyId = st.DisplayCurrencyId,
                    UserName = st.UserName,
                    IsCompleted = st.IsCompleted,
                    IsDisabled = st.IsDisabled,
                    GroupName = st.GroupName,
                    Tags = st.Tags,
                    Description = st.Description,
                    ActionTotal = st.ActionTotal,
                    ActionReceivedTotal = st.ActionReceivedTotal,
                    Lines = st.Lines.Where(l => l.StockId.HasValue).Select(l => new StockTransferLineSyncDto
                    {
                        Id = l.Id,
                        ProductId = l.StockId!.Value,
                        UnitId = l.UnitId,
                        ReceivedUnitId = l.ReceivedUnitId,
                        Quantity = l.Quantity,
                        ReceivedQuantity = l.ReceivedQuantity,
                        UnitPrice = l.Price,
                        ActionTotal = l.ActionTotal,
                        ActionReceivedTotal = l.ActionReceivedTotal,
                        SortOrder = l.SortOrder
                    }).ToList()
                }).ToList(),

                StockRevisions = unsyncedStockRevisions.Select(sr => new StockRevisionSyncDto
                {
                    Id = sr.Id,
                    SlipNumber = sr.Code ?? string.Empty,
                    Date = sr.Date.UtcDateTime,
                    FinishDate = sr.FinishDate?.UtcDateTime,
                    WarehouseId = sr.WarehouseId,
                    ExceedSlipId = sr.ExceedSlipId,
                    DeficitSlipId = sr.DeficitSlipId,
                    UserId = sr.UserId,
                    UserName = sr.UserName,
                    IsCompleted = sr.IsCompleted,
                    IsDisabled = sr.IsDisabled,
                    GroupName = sr.GroupName,
                    Tags = sr.Tags,
                    Description = sr.Description,
                    Lines = sr.Lines.Where(l => l.StockId.HasValue).Select(l => new StockRevisionLineSyncDto
                    {
                        Id = l.Id,
                        ProductId = l.StockId!.Value,
                        Date = l.Date.UtcDateTime,
                        Quantity = l.Quantity,
                        UnitId = l.UnitId,
                        Price = l.Price,
                        CurrencyId = l.CurrencyId,
                        UserId = l.UserId,
                        UserName = l.UserName
                    }).ToList()
                }).ToList(),

                StockOrders = unsyncedStockOrders.Select(so => new StockOrderSyncDto
                {
                    Id = so.Id,
                    SlipNumber = so.Code ?? string.Empty,
                    Date = so.Date.UtcDateTime,
                    WarehouseId = so.WarehouseId,
                    PartnerId = so.PartnerId,
                    UserId = so.UserId,
                    UserName = so.UserName,
                    IsCompleted = so.IsCompleted,
                    IsDisabled = so.IsDisabled,
                    GroupName = so.GroupName,
                    Tags = so.Tags,
                    Description = so.Description,
                    Lines = so.Lines.Where(l => l.StockId.HasValue).Select(l => new StockOrderLineSyncDto
                    {
                        Id = l.Id,
                        ProductId = l.StockId!.Value,
                        Quantity = l.Quantity,
                        UnitId = l.UnitId
                    }).ToList(),
                    UnitConvertions = so.UnitConvertions.Select(c => new StockOrderUnitConvertionSyncDto
                    {
                        Id = c.Id,
                        StockId = c.StockId,
                        UnitId = c.UnitId,
                        Multiplier = c.Multiplier,
                        Divider = c.Divider
                    }).ToList()
                }).ToList(),

                AggregatedStockOrders = unsyncedAggregatedOrders.Select(ao => new AggregatedStockOrderSyncDto
                {
                    Id = ao.Id,
                    SlipNumber = ao.Code ?? string.Empty,
                    Date = ao.Date.UtcDateTime,
                    WarehouseId = ao.WarehouseId,
                    PartnerId = ao.PartnerId,
                    UserId = ao.UserId,
                    UserName = ao.UserName,
                    IsCompleted = ao.IsCompleted,
                    IsDisabled = ao.IsDisabled,
                    GroupName = ao.GroupName,
                    Tags = ao.Tags,
                    Description = ao.Description,
                    Lines = ao.Lines.Select(l => new AggregatedStockOrderLineSyncDto
                    {
                        Id = l.Id,
                        ProductId = l.StockId,
                        UnitId = l.UnitId,
                        OrdersJson = l.OrdersJson
                    }).ToList()
                }).ToList(),

                FundsSlips = unsyncedFundsSlips.Select(f => new FundsSlipSyncDto
                {
                    Id = f.Id,
                    SlipNumber = f.Code ?? string.Empty,
                    SlipType = f.FundsSlipType ?? "FundsOpening",
                    Date = f.Date.UtcDateTime,
                    UserId = f.UserId,
                    UserName = f.UserName,
                    OfficeId = f.OfficeId,
                    DepositoryId = f.DepositoryId,
                    PartnerId = f.PartnerId,
                    DisplayCurrencyId = f.DisplayCurrencyId,
                    IsCompleted = f.IsCompleted,
                    IsDisabled = f.IsDisabled,
                    Group = f.Group,
                    Tags = f.Tags,
                    Description = f.Description,
                    Lines = f.Lines.Select(l => new FundsSlipLineSyncDto
                    {
                        Id = l.Id,
                        Amount = l.Amount,
                        CurrencyId = l.CurrencyId,
                        SortOrder = l.SortOrder
                    }).ToList()
                }).ToList(),

                FundsTransfers = unsyncedFundsTransfers.Select(ft => new FundsTransferSyncDto
                {
                    Id = ft.Id,
                    SlipNumber = ft.Code ?? string.Empty,
                    Date = ft.Date.UtcDateTime,
                    UserId = ft.UserId,
                    UserName = ft.UserName,
                    FromDepositoryId = ft.FromDepositoryId,
                    ToDepositoryId = ft.ToDepositoryId,
                    DisplayCurrencyId = ft.DisplayCurrencyId,
                    IsCompleted = ft.IsCompleted,
                    IsDisabled = ft.IsDisabled,
                    Group = ft.Group,
                    Tags = ft.Tags,
                    Description = ft.Description,
                    Lines = ft.Lines.Select(l => new FundsTransferLineSyncDto
                    {
                        Id = l.Id,
                        Amount = l.Amount,
                        ReceivedAmount = l.ReceivedAmount,
                        CurrencyId = l.CurrencyId,
                        SortOrder = l.SortOrder
                    }).ToList()
                }).ToList(),

                DailyFundsRegisteries = unsyncedDailyRegisters.Select(dr => new DailyFundsRegisterySyncDto
                {
                    Id = dr.Id,
                    SlipNumber = dr.Code ?? string.Empty,
                    Date = dr.Date.UtcDateTime,
                    UserId = dr.UserId,
                    UserName = dr.UserName,
                    DepositoryId = dr.DepositoryId,
                    DisplayCurrencyId = dr.DisplayCurrencyId,
                    IsCompleted = dr.IsCompleted,
                    IsDisabled = dr.IsDisabled,
                    GroupName = dr.GroupName,
                    Tags = dr.Tags,
                    Description = dr.Description,
                    Lines = dr.Lines.Select(l => new DailyFundsRegisteryLineSyncDto
                    {
                        Id = l.Id,
                        Amount = l.Amount,
                        CurrencyId = l.CurrencyId,
                        SortOrder = l.SortOrder
                    }).ToList()
                }).ToList(),

                ExpenseSlips = unsyncedExpenseSlips.Select(es => new ExpenseSlipSyncDto
                {
                    Id = es.Id,
                    SlipNumber = es.Code ?? string.Empty,
                    Date = es.Date.UtcDateTime,
                    UserId = es.UserId,
                    UserName = es.UserName,
                    OfficeId = es.OfficeId,
                    DepositoryId = es.DepositoryId,
                    DisplayCurrencyId = es.DisplayCurrencyId,
                    IsCompleted = es.IsCompleted,
                    IsDisabled = es.IsDisabled,
                    GroupName = es.GroupName,
                    Tags = es.Tags,
                    Description = es.Description,
                    Lines = es.Lines.Select(l => new ExpenseSlipLineSyncDto
                    {
                        Id = l.Id,
                        ExpenseId = l.ExpenseId,
                        Amount = l.Amount,
                        CurrencyId = l.CurrencyId,
                        SortOrder = l.SortOrder
                    }).ToList()
                }).ToList(),

                PartnerSlips = unsyncedPartnerSlips.Select(ps => new PartnerSlipSyncDto
                {
                    Id = ps.Id,
                    SlipNumber = ps.Code ?? string.Empty,
                    SlipType = ps.SlipType ?? string.Empty,
                    Date = ps.Date.UtcDateTime,
                    OfficeId = ps.OfficeId,
                    UserId = ps.UserId,
                    UserName = ps.UserName,
                    IsCompleted = ps.IsCompleted,
                    IsDisabled = ps.IsDisabled,
                    Group = ps.Group,
                    Tags = ps.Tags,
                    Description = ps.Description,
                    Lines = ps.Lines.Select(l => new PartnerSlipLineSyncDto
                    {
                        Id = l.Id,
                        PartnerId = l.PartnerId,
                        DebitAmount = l.DebitAmount,
                        DebitCurrencyId = l.DebitCurrencyId,
                        CreditAmount = l.CreditAmount,
                        CreditCurrencyId = l.CreditCurrencyId
                    }).ToList()
                }).ToList(),

                PartnerTransfers = unsyncedPartnerTransfers.Select(pt => new PartnerTransferSyncDto
                {
                    Id = pt.Id,
                    SlipNumber = pt.Code ?? string.Empty,
                    Date = pt.Date.UtcDateTime,
                    UserId = pt.UserId,
                    UserName = pt.UserName,
                    IsCompleted = pt.IsCompleted,
                    IsDisabled = pt.IsDisabled,
                    Group = pt.Group,
                    Tags = pt.Tags,
                    Description = pt.Description,
                    Lines = pt.Lines.Select(l => new PartnerTransferLineSyncDto
                    {
                        Id = l.Id,
                        OfficeId = l.OfficeId,
                        PartnerId = l.PartnerId,
                        DebitAmount = l.DebitAmount,
                        DebitCurrencyId = l.DebitCurrencyId,
                        CreditAmount = l.CreditAmount,
                        CreditCurrencyId = l.CreditCurrencyId
                    }).ToList()
                }).ToList(),

                Partners = unsyncedPartners.Select(p => new PartnerSyncDto
                {
                    Id = p.Id,
                    Code = p.Code,
                    Name = p.Name,
                    Phone = p.Phone,
                    Address = p.Address,
                    Group = p.Group,
                    CreditLimit = p.CreditLimit,
                    Tags = p.Tags,
                    Description = p.Description,
                    Rating = p.Rating,
                    CurrencyId = p.CurrencyId,
                    IsDisabled = p.IsDisabled
                }).ToList()
            };

            var pushResponse = await client.PostAsJsonAsync($"{baseUrl}/api/sync/push", pushDto, cancellationToken);

            if (pushResponse.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("[SYNC WORKER] Push rejected: Active licenses required on server.");
                Console.ResetColor();
                return;
            }

            if (!pushResponse.IsSuccessStatusCode)
            {
                var errBody = await pushResponse.Content.ReadAsStringAsync(cancellationToken);
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"[SYNC WORKER] Push failed ({(int)pushResponse.StatusCode} {pushResponse.StatusCode}): {errBody}");
                Console.ResetColor();
                return;
            }

            var result = await pushResponse.Content.ReadFromJsonAsync<SyncPushResponseDto>(cancellationToken: cancellationToken);
            if (result != null && result.Success)
            {
                // Помечаем IsSynced = true только если запись не редактировали после pushStart
                if (unsyncedInvoices.Any())
                {
                    var ids = unsyncedInvoices.Select(x => x.Id).ToList();
                    await db.Invoices.Where(x => ids.Contains(x.Id) && x.UpdatedAt <= pushStartOffset).ExecuteUpdateAsync(s => s.SetProperty(b => b.IsSynced, true), cancellationToken);
                }

                if (unsyncedStockSlips.Any())
                {
                    var ids = unsyncedStockSlips.Select(x => x.Id).ToList();
                    await db.StockSlips.Where(x => ids.Contains(x.Id) && x.UpdatedAt <= pushStartOffset).ExecuteUpdateAsync(s => s.SetProperty(b => EF.Property<bool>(b, "IsSynced"), true), cancellationToken);
                }

                if (unsyncedStockTransfers.Any())
                {
                    var ids = unsyncedStockTransfers.Select(x => x.Id).ToList();
                    await db.StockTransfers.Where(x => ids.Contains(x.Id) && x.UpdatedAt <= pushStartOffset).ExecuteUpdateAsync(s => s.SetProperty(b => EF.Property<bool>(b, "IsSynced"), true), cancellationToken);
                }

                if (unsyncedStockRevisions.Any())
                {
                    var ids = unsyncedStockRevisions.Select(x => x.Id).ToList();
                    await db.StockRevisions.Where(x => ids.Contains(x.Id) && x.UpdatedAt <= pushStartOffset).ExecuteUpdateAsync(s => s.SetProperty(b => EF.Property<bool>(b, "IsSynced"), true), cancellationToken);
                }

                if (unsyncedStockOrders.Any())
                {
                    var ids = unsyncedStockOrders.Select(x => x.Id).ToList();
                    await db.StockOrders.Where(x => ids.Contains(x.Id) && x.UpdatedAt <= pushStartOffset).ExecuteUpdateAsync(s => s.SetProperty(b => EF.Property<bool>(b, "IsSynced"), true), cancellationToken);
                }

                if (unsyncedAggregatedOrders.Any())
                {
                    var ids = unsyncedAggregatedOrders.Select(x => x.Id).ToList();
                    await db.AggregatedStockOrders.Where(x => ids.Contains(x.Id) && x.UpdatedAt <= pushStartOffset).ExecuteUpdateAsync(s => s.SetProperty(b => EF.Property<bool>(b, "IsSynced"), true), cancellationToken);
                }

                if (unsyncedFundsSlips.Any())
                {
                    var ids = unsyncedFundsSlips.Select(x => x.Id).ToList();
                    await db.FundsSlips.Where(x => ids.Contains(x.Id) && x.UpdatedAt <= pushStartUtc).ExecuteUpdateAsync(s => s.SetProperty(b => EF.Property<bool>(b, "IsSynced"), true), cancellationToken);
                }

                if (unsyncedFundsTransfers.Any())
                {
                    var ids = unsyncedFundsTransfers.Select(x => x.Id).ToList();
                    await db.FundsTransfers.Where(x => ids.Contains(x.Id) && x.UpdatedAt <= pushStartUtc).ExecuteUpdateAsync(s => s.SetProperty(b => EF.Property<bool>(b, "IsSynced"), true), cancellationToken);
                }

                if (unsyncedDailyRegisters.Any())
                {
                    var ids = unsyncedDailyRegisters.Select(x => x.Id).ToList();
                    await db.DailyFundsRegisteries.Where(x => ids.Contains(x.Id) && x.UpdatedAt <= pushStartUtc).ExecuteUpdateAsync(s => s.SetProperty(b => EF.Property<bool>(b, "IsSynced"), true), cancellationToken);
                }

                if (unsyncedExpenseSlips.Any())
                {
                    var ids = unsyncedExpenseSlips.Select(x => x.Id).ToList();
                    await db.ExpenseSlips.Where(x => ids.Contains(x.Id) && x.UpdatedAt <= pushStartUtc).ExecuteUpdateAsync(s => s.SetProperty(b => EF.Property<bool>(b, "IsSynced"), true), cancellationToken);
                }

                if (unsyncedPartnerSlips.Any())
                {
                    var ids = unsyncedPartnerSlips.Select(x => x.Id).ToList();
                    await db.PartnerSlips.Where(x => ids.Contains(x.Id) && x.UpdatedAt <= pushStartUtc).ExecuteUpdateAsync(s => s.SetProperty(b => EF.Property<bool>(b, "IsSynced"), true), cancellationToken);
                }

                if (unsyncedPartnerTransfers.Any())
                {
                    var ids = unsyncedPartnerTransfers.Select(x => x.Id).ToList();
                    await db.PartnerTransfers.Where(x => ids.Contains(x.Id) && x.UpdatedAt <= pushStartUtc).ExecuteUpdateAsync(s => s.SetProperty(b => EF.Property<bool>(b, "IsSynced"), true), cancellationToken);
                }

                if (unsyncedPartners.Any())
                {
                    var ids = unsyncedPartners.Select(x => x.Id).ToList();
                    await db.Partners.Where(x => ids.Contains(x.Id) && x.UpdatedAt <= pushStartOffset).ExecuteUpdateAsync(s => s.SetProperty(b => EF.Property<bool>(b, "IsSynced"), true), cancellationToken);
                }

                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"[SYNC WORKER] Pushed to VDS for client '{currentClientId}': " +
                                  $"{unsyncedPartners.Count} Partners, {unsyncedInvoices.Count} Invoices, {unsyncedStockSlips.Count} StockSlips, " +
                                  $"{unsyncedFundsSlips.Count} FundsSlips, {unsyncedFundsTransfers.Count} FundsTransfers, " +
                                  $"{unsyncedStockTransfers.Count} StockTransfers, {unsyncedStockRevisions.Count} StockRevisions, " +
                                  $"{unsyncedStockOrders.Count} StockOrders, {unsyncedExpenseSlips.Count} ExpenseSlips, " +
                                  $"{unsyncedPartnerSlips.Count} PartnerSlips, {unsyncedPartnerTransfers.Count} PartnerTransfers, " +
                                  $"{unsyncedDailyRegisters.Count} DailyRegisters.");
                Console.ResetColor();
            }
        }

        // 2. PULL: Запрос справочников с сервера
        var pullUrl = $"{baseUrl}/api/sync/pull?clientId={Uri.EscapeDataString(currentClientId)}";
        var pullResponse = await client.GetAsync(pullUrl, cancellationToken);

        if (pullResponse.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("[SYNC WORKER] Pull rejected: Active licenses required on server.");
            Console.ResetColor();
            return;
        }

        if (!pullResponse.IsSuccessStatusCode)
        {
            var errBody = await pullResponse.Content.ReadAsStringAsync(cancellationToken);
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[SYNC WORKER] Pull failed ({(int)pullResponse.StatusCode} {pullResponse.StatusCode}): {errBody}");
            Console.ResetColor();
            return;
        }

        var pullData = await pullResponse.Content.ReadFromJsonAsync<SyncPullResponseDto>(cancellationToken: cancellationToken);
        if (pullData != null)
        {
            var now = DateTimeOffset.UtcNow;
            var changedCount = await ApplyPullDataAsync(db, pullData, currentClientId, now, cancellationToken);

            if (changedCount > 0)
            {
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"[SYNC WORKER] PULL applied ({changedCount} changes) at {DateTime.Now:HH:mm:ss}.");
                Console.ResetColor();
            }
        }
    }

    private static bool ArrayEquals(string[]? a, string[]? b)
    {
        if (a == null || a.Length == 0) return b == null || b.Length == 0;
        if (b == null || a.Length != b.Length) return false;
        return a.SequenceEqual(b);
    }

    private static bool ListEquals(List<string>? a, List<string>? b)
    {
        if (a == null || a.Count == 0) return b == null || b.Count == 0;
        if (b == null || a.Count != b.Count) return false;
        return a.SequenceEqual(b);
    }

    private static DateTime ToZeroUtc(DateTime dt) =>
        new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, dt.Second, dt.Millisecond, DateTimeKind.Utc);

    private static bool DateChanged(DateTime existing, DateTime incomingUtc)
    {
        var existingUtc = existing.Kind == DateTimeKind.Local ? existing.ToUniversalTime() : existing;
        return Math.Abs((existingUtc - incomingUtc).TotalSeconds) >= 1;
    }

    private static void SetTenantAndSynced(MermerDbContext db, object entity, string clientId, bool isSyncable)
    {
        var entry = db.Entry(entity);
        entry.Property("ClientId").CurrentValue = clientId;
        if (isSyncable)
        {
            var syncProp = entry.Property("IsSynced");
            syncProp.CurrentValue = true;
            syncProp.IsModified = true;
        }
    }

    private static async Task<int> SaveAndClearAsync(MermerDbContext db, CancellationToken ct)
    {
        if (!db.ChangeTracker.HasChanges())
        {
            db.ChangeTracker.Clear();
            return 0;
        }

        var written = await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return written;
    }

    private static async Task<int> ApplyPullDataAsync(
        MermerDbContext db,
        SyncPullResponseDto pullData,
        string clientId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var nowUtc = now.UtcDateTime;
        int totalChanges = 0;
        bool stocksChanged = false;

        // 1. OFFICES
        if (pullData.Offices is { Count: > 0 })
        {
            var map = await db.Offices.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.Offices)
            {
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new OfficeEntity { Id = dto.Id, Name = dto.Name, Region = dto.Region, Description = dto.Description, Tags = dto.Tags, IsDisabled = dto.IsDisabled, CreatedAt = now, UpdatedAt = now };
                    db.Offices.Add(e);
                    SetTenantAndSynced(db, e, clientId, false);
                }
                else if (e.Name != dto.Name || e.Region != dto.Region || e.Description != dto.Description || e.IsDisabled != dto.IsDisabled || !ArrayEquals(e.Tags, dto.Tags))
                {
                    e.Name = dto.Name; e.Region = dto.Region; e.Description = dto.Description; e.Tags = dto.Tags; e.IsDisabled = dto.IsDisabled; e.UpdatedAt = now;
                    SetTenantAndSynced(db, e, clientId, false);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 2. WAREHOUSES
        if (pullData.Warehouses is { Count: > 0 })
        {
            var map = await db.Warehouses.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.Warehouses)
            {
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new WarehouseEntity { Id = dto.Id, OfficeId = dto.OfficeId, Name = dto.Name, Description = dto.Description, Tags = dto.Tags, IsDisabled = dto.IsDisabled, CreatedAt = now, UpdatedAt = now };
                    db.Warehouses.Add(e);
                    SetTenantAndSynced(db, e, clientId, false);
                }
                else if (e.OfficeId != dto.OfficeId || e.Name != dto.Name || e.Description != dto.Description || e.IsDisabled != dto.IsDisabled || !ArrayEquals(e.Tags, dto.Tags))
                {
                    e.OfficeId = dto.OfficeId; e.Name = dto.Name; e.Description = dto.Description; e.Tags = dto.Tags; e.IsDisabled = dto.IsDisabled; e.UpdatedAt = now;
                    SetTenantAndSynced(db, e, clientId, false);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 3. DEPOSITORIES
        if (pullData.Depositories is { Count: > 0 })
        {
            var map = await db.Depositories.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.Depositories)
            {
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new DepositoryEntity { Id = dto.Id, OfficeId = dto.OfficeId, Name = dto.Name, Description = dto.Description, Tags = dto.Tags, IsDisabled = dto.IsDisabled, CreatedAt = now, UpdatedAt = now };
                    db.Depositories.Add(e);
                    SetTenantAndSynced(db, e, clientId, false);
                }
                else if (e.OfficeId != dto.OfficeId || e.Name != dto.Name || e.Description != dto.Description || e.IsDisabled != dto.IsDisabled || !ArrayEquals(e.Tags, dto.Tags))
                {
                    e.OfficeId = dto.OfficeId; e.Name = dto.Name; e.Description = dto.Description; e.Tags = dto.Tags; e.IsDisabled = dto.IsDisabled; e.UpdatedAt = now;
                    SetTenantAndSynced(db, e, clientId, false);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 4. CURRENCIES
        if (pullData.Currencies is { Count: > 0 })
        {
            var map = await db.Currencies.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.Currencies)
            {
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new CurrencyEntity { Id = dto.Id, Name = dto.Name, Decimals = dto.Decimals, IsDefault = dto.IsDefault, Description = dto.Description, IsDisabled = dto.IsDisabled, CreatedAt = now, UpdatedAt = now };
                    db.Currencies.Add(e);
                    SetTenantAndSynced(db, e, clientId, false);
                }
                else if (e.Name != dto.Name || e.Decimals != dto.Decimals || e.IsDefault != dto.IsDefault || e.Description != dto.Description || e.IsDisabled != dto.IsDisabled)
                {
                    e.Name = dto.Name; e.Decimals = dto.Decimals; e.IsDefault = dto.IsDefault; e.Description = dto.Description; e.IsDisabled = dto.IsDisabled; e.UpdatedAt = now;
                    SetTenantAndSynced(db, e, clientId, false);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 5. CURRENCY RATES
        if (pullData.CurrencyRates is { Count: > 0 })
        {
            var map = await db.CurrencyRates.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.CurrencyRates)
            {
                var vfUtc = ToZeroUtc(dto.ValidFrom);
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new CurrencyRateEntity { Id = dto.Id, CurrencyId = dto.CurrencyId, ValidFrom = vfUtc, Multiplier = dto.Multiplier, Divider = dto.Divider, CreatedAt = now };
                    db.CurrencyRates.Add(e);
                    SetTenantAndSynced(db, e, clientId, false);
                }
                else if (e.CurrencyId != dto.CurrencyId || DateChanged(e.ValidFrom, vfUtc) || e.Multiplier != dto.Multiplier || e.Divider != dto.Divider)
                {
                    e.CurrencyId = dto.CurrencyId; e.ValidFrom = vfUtc; e.Multiplier = dto.Multiplier; e.Divider = dto.Divider;
                    SetTenantAndSynced(db, e, clientId, false);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 6. PARTNERS (syncable: не затираем локальные неотправленные правки)
        if (pullData.Partners is { Count: > 0 })
        {
            var map = await db.Partners.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.Partners)
            {
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new PartnerEntity { Id = dto.Id, Code = dto.Code, Name = dto.Name, Phone = dto.Phone, Address = dto.Address, Group = dto.Group, CreditLimit = dto.CreditLimit, Tags = dto.Tags, Description = dto.Description, Rating = dto.Rating, CurrencyId = dto.CurrencyId, IsDisabled = dto.IsDisabled, CreatedAt = now, UpdatedAt = now };
                    db.Partners.Add(e);
                    SetTenantAndSynced(db, e, clientId, true);
                }
                else
                {
                    if (!db.Entry(e).Property<bool>("IsSynced").CurrentValue) continue;

                    if (e.Code != dto.Code || e.Name != dto.Name || e.Phone != dto.Phone || e.Address != dto.Address ||
                        e.Group != dto.Group || e.CreditLimit != dto.CreditLimit || e.Description != dto.Description ||
                        e.Rating != dto.Rating || e.CurrencyId != dto.CurrencyId || e.IsDisabled != dto.IsDisabled ||
                        !ArrayEquals(e.Tags, dto.Tags))
                    {
                        e.Code = dto.Code; e.Name = dto.Name; e.Phone = dto.Phone; e.Address = dto.Address;
                        e.Group = dto.Group; e.CreditLimit = dto.CreditLimit; e.Tags = dto.Tags; e.Description = dto.Description;
                        e.Rating = dto.Rating; e.CurrencyId = dto.CurrencyId; e.IsDisabled = dto.IsDisabled; e.UpdatedAt = now;
                        SetTenantAndSynced(db, e, clientId, true);
                    }
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 7. EXPENSES
        if (pullData.Expenses is { Count: > 0 })
        {
            var map = await db.Expenses.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.Expenses)
            {
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new ExpenseEntity { Id = dto.Id, Name = dto.Name, Description = dto.Description, Group = dto.Group, Tags = dto.Tags, IsDisabled = dto.IsDisabled, CreatedAt = nowUtc, UpdatedAt = nowUtc };
                    db.Expenses.Add(e);
                    SetTenantAndSynced(db, e, clientId, false);
                }
                else if (e.Name != dto.Name || e.Description != dto.Description || e.Group != dto.Group || e.IsDisabled != dto.IsDisabled || !ArrayEquals(e.Tags, dto.Tags))
                {
                    e.Name = dto.Name; e.Description = dto.Description; e.Group = dto.Group; e.Tags = dto.Tags; e.IsDisabled = dto.IsDisabled; e.UpdatedAt = nowUtc;
                    SetTenantAndSynced(db, e, clientId, false);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 8. ROLES (syncable)
        if (pullData.Roles is { Count: > 0 })
        {
            var map = await db.Roles.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.Roles)
            {
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new RoleEntity { Id = dto.Id, Name = dto.Name, Description = dto.Description, AuthorizationsJson = dto.AuthorizationsJson, AccountPrivilegesJson = dto.AccountPrivilegesJson, IsDisabled = dto.IsDisabled, CreatedAt = now, UpdatedAt = now };
                    db.Roles.Add(e);
                    SetTenantAndSynced(db, e, clientId, true);
                }
                else if (e.Name != dto.Name || e.Description != dto.Description || e.AuthorizationsJson != dto.AuthorizationsJson || e.AccountPrivilegesJson != dto.AccountPrivilegesJson || e.IsDisabled != dto.IsDisabled)
                {
                    e.Name = dto.Name; e.Description = dto.Description; e.AuthorizationsJson = dto.AuthorizationsJson; e.AccountPrivilegesJson = dto.AccountPrivilegesJson; e.IsDisabled = dto.IsDisabled; e.UpdatedAt = now;
                    SetTenantAndSynced(db, e, clientId, true);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 9. USERS (syncable)
        if (pullData.Users is { Count: > 0 })
        {
            var map = await db.Users.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.Users)
            {
                var roles = dto.Roles ?? new List<string>();
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new UserEntity { Id = dto.Id, Username = dto.Username, Password = dto.Password, IsAdmin = dto.IsAdmin, IsDisabled = dto.IsDisabled, Description = dto.Description, Roles = roles, CreatedAt = now, UpdatedAt = now };
                    db.Users.Add(e);
                    SetTenantAndSynced(db, e, clientId, true);
                }
                else if (e.Username != dto.Username || e.Password != dto.Password || e.IsAdmin != dto.IsAdmin || e.IsDisabled != dto.IsDisabled || e.Description != dto.Description || !ListEquals(e.Roles, roles))
                {
                    e.Username = dto.Username; e.Password = dto.Password; e.IsAdmin = dto.IsAdmin; e.IsDisabled = dto.IsDisabled; e.Description = dto.Description; e.Roles = roles; e.UpdatedAt = now;
                    SetTenantAndSynced(db, e, clientId, true);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 10. STOCKS
        if (pullData.Stocks is { Count: > 0 })
        {
            var map = await db.Stocks.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.Stocks)
            {
                var normType = dto.Type ?? "Stock";
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new StockEntity { Id = dto.Id, Code = dto.Code, Name = dto.Name, ShortName = dto.ShortName, Type = normType, Group = dto.Group, Tags = dto.Tags, Barcodes = dto.Barcodes, LimitMin = dto.LimitMin, LimitMax = dto.LimitMax, Description = dto.Description, IsDisabled = dto.IsDisabled, CreatedAt = now, UpdatedAt = now };
                    db.Stocks.Add(e);
                    SetTenantAndSynced(db, e, clientId, false);
                }
                else if (e.Code != dto.Code || e.Name != dto.Name || e.ShortName != dto.ShortName || e.Type != dto.Type ||
                         e.Group != dto.Group || e.LimitMin != dto.LimitMin || e.LimitMax != dto.LimitMax ||
                         e.Description != dto.Description || e.IsDisabled != dto.IsDisabled ||
                         !ArrayEquals(e.Tags, dto.Tags) || !ArrayEquals(e.Barcodes, dto.Barcodes))
                {
                    e.Code = dto.Code; e.Name = dto.Name; e.ShortName = dto.ShortName; e.Type = dto.Type;
                    e.Group = dto.Group; e.Tags = dto.Tags; e.Barcodes = dto.Barcodes; e.LimitMin = dto.LimitMin;
                    e.LimitMax = dto.LimitMax; e.Description = dto.Description; e.IsDisabled = dto.IsDisabled; e.UpdatedAt = now;
                    SetTenantAndSynced(db, e, clientId, false);
                }
            }
            var stockWrites = await SaveAndClearAsync(db, ct);
            if (stockWrites > 0) stocksChanged = true;
            totalChanges += stockWrites;
        }

        // 11. STOCK UNITS
        if (pullData.StockUnits is { Count: > 0 })
        {
            var map = await db.StockUnits.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.StockUnits)
            {
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new StockUnitEntity { Id = dto.Id, StockId = dto.StockId, Name = dto.Name, Multiplier = dto.Multiplier, Divider = dto.Divider, IsDefault = dto.IsDefault };
                    db.StockUnits.Add(e);
                    SetTenantAndSynced(db, e, clientId, false);
                }
                else if (e.StockId != dto.StockId || e.Name != dto.Name || e.Multiplier != dto.Multiplier || e.Divider != dto.Divider || e.IsDefault != dto.IsDefault)
                {
                    e.StockId = dto.StockId; e.Name = dto.Name; e.Multiplier = dto.Multiplier; e.Divider = dto.Divider; e.IsDefault = dto.IsDefault;
                    SetTenantAndSynced(db, e, clientId, false);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 12. STOCK PRICES
        if (pullData.StockPrices is { Count: > 0 })
        {
            var map = await db.StockPrices.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.StockPrices)
            {
                var vfUtc = ToZeroUtc(dto.ValidFrom);
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new StockPriceEntity { Id = dto.Id, StockId = dto.StockId, ValidFrom = vfUtc, Price = dto.Price, CurrencyId = dto.CurrencyId, PriceGroup = dto.PriceGroup, CreatedAt = now };
                    db.StockPrices.Add(e);
                    SetTenantAndSynced(db, e, clientId, false);
                }
                else if (e.StockId != dto.StockId || DateChanged(e.ValidFrom, vfUtc) || e.Price != dto.Price || e.CurrencyId != dto.CurrencyId || e.PriceGroup != dto.PriceGroup)
                {
                    e.StockId = dto.StockId; e.ValidFrom = vfUtc; e.Price = dto.Price; e.CurrencyId = dto.CurrencyId; e.PriceGroup = dto.PriceGroup;
                    SetTenantAndSynced(db, e, clientId, false);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 13. STOCK ADDITIONAL PRICES
        if (pullData.StockAdditionalPrices is { Count: > 0 })
        {
            var map = await db.StockAdditionalPrices.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.StockAdditionalPrices)
            {
                var vfUtc = ToZeroUtc(dto.ValidFrom);
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new StockAdditionalPriceEntity { Id = dto.Id, StockId = dto.StockId, Price = dto.Price, CurrencyId = dto.CurrencyId, PriceGroup = dto.PriceGroup, ValidFrom = vfUtc };
                    db.StockAdditionalPrices.Add(e);
                    SetTenantAndSynced(db, e, clientId, false);
                }
                else if (e.StockId != dto.StockId || e.Price != dto.Price || e.CurrencyId != dto.CurrencyId || e.PriceGroup != dto.PriceGroup || DateChanged(e.ValidFrom, vfUtc))
                {
                    e.StockId = dto.StockId; e.Price = dto.Price; e.CurrencyId = dto.CurrencyId; e.PriceGroup = dto.PriceGroup; e.ValidFrom = vfUtc;
                    SetTenantAndSynced(db, e, clientId, false);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 14. STOCK ALTERNATIVES
        if (pullData.StockAlternatives is { Count: > 0 })
        {
            var map = await db.StockAlternatives.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.StockAlternatives)
            {
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new StockAlternativeEntity { Id = dto.Id, Name = dto.Name, Description = dto.Description, IsDisabled = dto.IsDisabled, CreatedAt = now, UpdatedAt = now };
                    db.StockAlternatives.Add(e);
                    SetTenantAndSynced(db, e, clientId, false);
                }
                else if (e.Name != dto.Name || e.Description != dto.Description || e.IsDisabled != dto.IsDisabled)
                {
                    e.Name = dto.Name; e.Description = dto.Description; e.IsDisabled = dto.IsDisabled; e.UpdatedAt = now;
                    SetTenantAndSynced(db, e, clientId, false);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 15. STOCK ALTERNATIVE LINES
        if (pullData.StockAlternativeLines is { Count: > 0 })
        {
            var map = await db.StockAlternativeLines.ToDictionaryAsync(x => x.Id, ct);
            foreach (var dto in pullData.StockAlternativeLines)
            {
                Guid? stockId = dto.StockId == Guid.Empty ? null : dto.StockId;
                if (!map.TryGetValue(dto.Id, out var e))
                {
                    e = new StockAlternativeLineEntity { Id = dto.Id, StockAlternativeId = dto.StockAlternativeId, StockId = stockId };
                    db.StockAlternativeLines.Add(e);
                    SetTenantAndSynced(db, e, clientId, false);
                }
                else if (e.StockAlternativeId != dto.StockAlternativeId || e.StockId != stockId)
                {
                    e.StockAlternativeId = dto.StockAlternativeId; e.StockId = stockId;
                    SetTenantAndSynced(db, e, clientId, false);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // 16. STOCK BALANCES
        if (pullData.StockBalances is { Count: > 0 })
        {
            var map = await db.StockBalances.ToDictionaryAsync(x => (x.WarehouseId, x.StockId), ct);
            foreach (var dto in pullData.StockBalances)
            {
                var key = (dto.WarehouseId, dto.StockId);
                if (!map.TryGetValue(key, out var e))
                {
                    e = new StockBalanceEntity { WarehouseId = dto.WarehouseId, StockId = dto.StockId, Income = dto.Income, Expense = dto.Expense, UpdatedAt = now };
                    db.StockBalances.Add(e);
                    SetTenantAndSynced(db, e, clientId, false);
                }
                else if (e.Income != dto.Income || e.Expense != dto.Expense)
                {
                    e.Income = dto.Income; e.Expense = dto.Expense; e.UpdatedAt = now;
                    SetTenantAndSynced(db, e, clientId, false);
                }
            }
            totalChanges += await SaveAndClearAsync(db, ct);
        }

        // Если приехали новые/изменённые товары — обновляем материализованное представление поиска
        if (stocksChanged)
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync("REFRESH MATERIALIZED VIEW mv_stock_search;", ct);
            }
            catch { }
        }

        return totalChanges;
    }
}