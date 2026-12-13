using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Mermer.Data.Postgres;
using Mermer.Data.Postgres.Entities;

namespace Mermer.Api.Services;

public interface IStockBalanceCalculator
{
    Task RecalculateAllBalancesAsync(CancellationToken cancellationToken = default);
    Task RecalculateForClientAsync(string clientId, CancellationToken cancellationToken = default);
}

public class StockBalanceCalculator : IStockBalanceCalculator
{
    private readonly MermerDbContext _dbContext;
    private readonly ILogger<StockBalanceCalculator> _logger;

    public StockBalanceCalculator(MermerDbContext dbContext, ILogger<StockBalanceCalculator> logger)
    {
        _dbContext = dbContext;
        _logger = logger;
    }

    public async Task RecalculateAllBalancesAsync(CancellationToken cancellationToken = default)
    {
        var clientIds = await _dbContext.Invoices
            .AsNoTracking()
            .Select(i => EF.Property<string>(i, "ClientId"))
            .Union(_dbContext.StockSlips.AsNoTracking().Select(s => EF.Property<string>(s, "ClientId")))
            .Union(_dbContext.StockTransfers.AsNoTracking().Select(t => EF.Property<string>(t, "ClientId")))
            .Distinct()
            .ToListAsync(cancellationToken);

        foreach (var clientId in clientIds)
        {
            await RecalculateForClientAsync(clientId, cancellationToken);
        }
    }

    public async Task RecalculateForClientAsync(string clientId, CancellationToken cancellationToken = default)
    {
        var targetClient = string.IsNullOrWhiteSpace(clientId) ? "default" : clientId.Trim();
        _dbContext.ScopedClientId = targetClient;

        // 1. Накладные конкретного клиента
        var invoiceMovements = await _dbContext.InvoiceLines
            .AsNoTracking()
            .Where(l => l.Invoice != null
                     && EF.Property<string>(l.Invoice, "ClientId") == targetClient
                     && l.Invoice.IsCompleted
                     && !l.Invoice.IsDisabled
                     && l.Invoice.WarehouseId.HasValue
                     && l.StockId.HasValue)
            .Select(l => new MovementRecord(
                l.Invoice!.WarehouseId!.Value,
                l.StockId!.Value,
                l.Quantity,
                IsIncomeInvoice(l.Invoice.InvoiceType)
            ))
            .ToListAsync(cancellationToken);

        // 2. Складские ордера конкретного клиента
        var rawSlips = await _dbContext.StockSlipLines
            .AsNoTracking()
            .Where(l => l.StockSlip != null
                     && EF.Property<string>(l.StockSlip, "ClientId") == targetClient
                     && l.StockSlip.IsCompleted
                     && l.StockSlip.WarehouseId.HasValue
                     && l.StockId.HasValue)
            .Select(l => new
            {
                WarehouseId = l.StockSlip!.WarehouseId!.Value,
                StockId = l.StockId!.Value,
                Quantity = l.Quantity,
                SlipType = l.StockSlip.SlipType ?? "StockOpening",
                IsStockIncome = l.StockSlip.IsStockIncome
            })
            .ToListAsync(cancellationToken);

        var slipMovements = rawSlips.Select(s => new MovementRecord(
            s.WarehouseId,
            s.StockId,
            s.Quantity,
            IsIncomeSlip(s.SlipType, s.IsStockIncome)
        )).ToList();

        // 3. Перемещения конкретного клиента
        var rawTransfers = await _dbContext.StockTransferLines
            .AsNoTracking()
            .Where(t => t.StockTransfer != null
                     && EF.Property<string>(t.StockTransfer, "ClientId") == targetClient
                     && t.StockTransfer.IsCompleted
                     && !t.StockTransfer.IsDisabled
                     && t.StockId.HasValue)
            .Select(t => new
            {
                SrcWh = t.StockTransfer!.WarehouseId,
                DstWh = t.StockTransfer.DestinationWarehouseId,
                StockId = t.StockId!.Value,
                t.Quantity,
                t.ReceivedQuantity
            })
            .ToListAsync(cancellationToken);

        var transferMovements = new List<MovementRecord>(rawTransfers.Count * 2);
        foreach (var t in rawTransfers)
        {
            if (t.SrcWh.HasValue)
            {
                transferMovements.Add(new MovementRecord(t.SrcWh.Value, t.StockId, t.Quantity, IsIncome: false));
            }
            if (t.DstWh.HasValue)
            {
                var recQty = t.ReceivedQuantity > 0 ? t.ReceivedQuantity : t.Quantity;
                transferMovements.Add(new MovementRecord(t.DstWh.Value, t.StockId, recQty, IsIncome: true));
            }
        }

        // 4. Агрегация по (Склад + Товар)
        var now = DateTimeOffset.UtcNow;
        var aggregatedBalances = invoiceMovements
            .Concat(slipMovements)
            .Concat(transferMovements)
            .GroupBy(m => new { m.WarehouseId, m.StockId })
            .Select(g => new StockBalanceEntity
            {
                WarehouseId = g.Key.WarehouseId,
                StockId = g.Key.StockId,
                Income = g.Where(x => x.IsIncome).Sum(x => x.Amount),
                Expense = g.Where(x => !x.IsIncome).Sum(x => x.Amount),
                UpdatedAt = now
            })
            .ToList();

        // 5. Изолированная перезапись только строк данного client_id
        _dbContext.ChangeTracker.Clear();

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await _dbContext.Database.ExecuteSqlRawAsync(
                "SELECT pg_advisory_xact_lock(hashtext({0}));",
                new object[] { $"stock_balances:{targetClient}" },
                cancellationToken);

            await _dbContext.Database.ExecuteSqlRawAsync(
                "DELETE FROM stock_balances WHERE client_id = {0};",
                new object[] { targetClient },
                cancellationToken);

            if (aggregatedBalances.Count > 0)
            {
                await _dbContext.StockBalances.AddRangeAsync(aggregatedBalances, cancellationToken);
                foreach (var item in aggregatedBalances)
                {
                    _dbContext.Entry(item).Property("ClientId").CurrentValue = targetClient;
                }
                await _dbContext.SaveChangesAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            _dbContext.ChangeTracker.Clear();

            _logger.LogInformation(
                "Пересчет остатков для клиента '{ClientId}' завершен: позиций — {Count}.",
                targetClient,
                aggregatedBalances.Count);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private static bool IsIncomeInvoice(string? invoiceType)
    {
        if (string.IsNullOrWhiteSpace(invoiceType)) return false;

        return invoiceType.Equals("Purchase", StringComparison.OrdinalIgnoreCase) ||
               invoiceType.Equals("SalesReturn", StringComparison.OrdinalIgnoreCase) ||
               invoiceType.Equals("Opening", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIncomeSlip(string? slipType, bool isStockIncome)
    {
        if (!string.IsNullOrWhiteSpace(slipType))
        {
            if (slipType.Equals("StockOpening", StringComparison.OrdinalIgnoreCase) ||
                slipType.Equals("RevisionExceed", StringComparison.OrdinalIgnoreCase) ||
                slipType.Equals("Incoming", StringComparison.OrdinalIgnoreCase))
                return true;

            if (slipType.Equals("StockSpoilage", StringComparison.OrdinalIgnoreCase) ||
                slipType.Equals("StockUsage", StringComparison.OrdinalIgnoreCase) ||
                slipType.Equals("RevisionDeficit", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return isStockIncome;
    }

    private record MovementRecord(Guid WarehouseId, Guid StockId, decimal Amount, bool IsIncome);
}