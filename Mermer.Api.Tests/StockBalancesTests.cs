using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Mermer.Data.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mermer.Api.Tests;

public class StockBalanceItemDto
{
    public string WarehouseId { get; set; } = string.Empty;
    public string StockId { get; set; } = string.Empty;
    public decimal Income { get; set; }
    public decimal Expense { get; set; }
    public decimal Balance { get; set; }
}

public class StockActionItemDto
{
    public Guid TransactionId { get; set; }
    public string TransactionCode { get; set; } = string.Empty;
    public string TransactionDate { get; set; } = string.Empty;
    public string TransactionType { get; set; } = string.Empty;
    public string ActionWarehouseId { get; set; } = string.Empty;
    public string StockId { get; set; } = string.Empty;
    public decimal ActionIncome { get; set; }
    public decimal ActionExpense { get; set; }
    public decimal ActionEffect { get; set; }
}

public class StockBalancesTests : IClassFixture<TestApiFactory>
{
    private readonly HttpClient _client;
    private readonly TestApiFactory _factory;
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    public StockBalancesTests(TestApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact(DisplayName = "Склад: Полный цикл (Закупка -> Перемещение -> Продажа) с проверкой настенного времени")]
    public async Task StockFlow_Purchase_Transfer_Sales_ShouldCalculateBalancesAndPreserveWallTime()
    {
        // 1. Arrange: Получаем 2 существующих склада из базы (или создаем их, если база пустая)
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();

        var existingWhIds = await db.Warehouses
            .Where(w => !w.IsDisabled)
            .Select(w => w.Id)
            .Take(2)
            .ToListAsync();

        Guid warehouse1Id;
        Guid warehouse2Id;

        if (existingWhIds.Count >= 2)
        {
            warehouse1Id = existingWhIds[0];
            warehouse2Id = existingWhIds[1];
        }
        else
        {
            var office = await db.Offices.FirstOrDefaultAsync(o => !o.IsDisabled);
            var officeId = office?.Id;

            while (existingWhIds.Count < 2)
            {
                var newId = Guid.NewGuid();
                var code = $"WH-T{existingWhIds.Count + 1}-{DateTime.UtcNow.Ticks}";
                var name = $"Тестовый склад {existingWhIds.Count + 1}";

                await db.Database.ExecuteSqlRawAsync(
                    @"INSERT INTO warehouses (id, code, name, office_id, is_disabled, created_at, updated_at) 
                      VALUES ({0}, {1}, {2}, {3}, false, NOW(), NOW())",
                    newId, code, name, officeId);

                existingWhIds.Add(newId);
            }

            warehouse1Id = existingWhIds[0];
            warehouse2Id = existingWhIds[1];
        }

        var stockId = Guid.NewGuid();

        // Фиксируем настенное время устройства (без часовых сдвигов)
        var wallTimeNow = DateTime.Now;
        string wallTimeStr = wallTimeNow.ToString("yyyy-MM-ddTHH:mm:ss");

        // 1.1 Создаем товар через /api/stocks
        var stockPayload = new
        {
            Id = stockId.ToString(),
            Code = $"STK-{DateTime.UtcNow.Ticks}",
            Name = "Тестовый товар для склада",
            Type = "Product",
            Unit = "шт",
            Price = 50.00m
        };
        var createStockRes = await _client.PostAsJsonAsync("/api/stocks", stockPayload);
        createStockRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. Act: ШАГ 1 - Закупка товара (Purchase) на Склад 1 в количестве 100 шт.
        var purchaseInvoice = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"INV-P-{DateTime.UtcNow.Ticks}",
            InvoiceType = "Purchase",
            Date = wallTimeStr,
            WarehouseId = warehouse1Id.ToString(),
            IsCompleted = true,
            DebitCreditLeftAmount = true,
            Lines = new[]
            {
                new
                {
                    Id = Guid.NewGuid().ToString(),
                    StockId = stockId.ToString(),
                    Quantity = 100.00m,
                    Price = 10.00m
                }
            }
        };
        var purchaseRes = await _client.PostAsJsonAsync("/api/invoices", purchaseInvoice);
        if (!purchaseRes.IsSuccessStatusCode)
        {
            var err = await purchaseRes.Content.ReadAsStringAsync();
            throw new Exception($"Purchase API error {purchaseRes.StatusCode}: {err}");
        }

        // Проверяем промежуточный баланс: на Складе 1 должно быть ровно +100 шт.
        var balancesAfterPurchase = await _client.GetFromJsonAsync<List<StockBalanceItemDto>>(
            $"/api/stock-balances?warehouseId={warehouse1Id}&stockId={stockId}", _jsonOptions);

        balancesAfterPurchase.Should().NotBeNullOrEmpty();
        balancesAfterPurchase![0].Income.Should().Be(100.00m);
        balancesAfterPurchase[0].Balance.Should().Be(100.00m);

        // 3. Act: ШАГ 2 - Перемещение (StockTransfer) со Склада 1 на Склад 2 в количестве 40 шт.
        var transferPayload = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"STR-{DateTime.UtcNow.Ticks}",
            WarehouseId = warehouse1Id.ToString(),
            DestinationWarehouseId = warehouse2Id.ToString(),
            Date = wallTimeStr,
            IsCompleted = true,
            Lines = new[]
            {
                new
                {
                    Id = Guid.NewGuid().ToString(),
                    StockId = stockId.ToString(),
                    Quantity = 40.00m,
                    ReceivedQuantity = 40.00m,
                    Price = 10.00m
                }
            }
        };
        var transferRes = await _client.PostAsJsonAsync("/api/warehousing/transfers", transferPayload);
        if (!transferRes.IsSuccessStatusCode)
        {
            var err = await transferRes.Content.ReadAsStringAsync();
            throw new Exception($"Transfer API error {transferRes.StatusCode}: {err}");
        }

        // 4. Act: ШАГ 3 - Продажа (Sales) со Склада 2 в количестве 15 шт.
        var salesInvoice = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"INV-S-{DateTime.UtcNow.Ticks}",
            InvoiceType = "Sales",
            Date = wallTimeStr,
            WarehouseId = warehouse2Id.ToString(),
            IsCompleted = true,
            DebitCreditLeftAmount = true,
            Lines = new[]
            {
                new
                {
                    Id = Guid.NewGuid().ToString(),
                    StockId = stockId.ToString(),
                    Quantity = 15.00m,
                    Price = 25.00m
                }
            }
        };
        var salesRes = await _client.PostAsJsonAsync("/api/invoices", salesInvoice);
        if (!salesRes.IsSuccessStatusCode)
        {
            var err = await salesRes.Content.ReadAsStringAsync();
            throw new Exception($"Sales API error {salesRes.StatusCode}: {err}");
        }

        // 5. Assert: Проверка итоговых остатков на обоих складах
        // Склад 1: приход 100, расход 40 (трансфер) => остаток 60
        var balWh1 = await _client.GetFromJsonAsync<List<StockBalanceItemDto>>(
            $"/api/stock-balances?warehouseId={warehouse1Id}&stockId={stockId}", _jsonOptions);

        balWh1.Should().NotBeNullOrEmpty();
        balWh1![0].Income.Should().Be(100.00m);
        balWh1[0].Expense.Should().Be(40.00m);
        balWh1[0].Balance.Should().Be(60.00m);

        // Склад 2: приход 40 (трансфер), расход 15 (продажа) => остаток 25
        var balWh2 = await _client.GetFromJsonAsync<List<StockBalanceItemDto>>(
            $"/api/stock-balances?warehouseId={warehouse2Id}&stockId={stockId}", _jsonOptions);

        balWh2.Should().NotBeNullOrEmpty();
        balWh2![0].Income.Should().Be(40.00m);
        balWh2[0].Expense.Should().Be(15.00m);
        balWh2[0].Balance.Should().Be(25.00m);

        // 6. Assert: Проверка журнала движений /api/stocks/actions и настенного времени
        var actions = await _client.GetFromJsonAsync<List<StockActionItemDto>>(
            $"/api/stocks/actions?stockId={stockId}", _jsonOptions);

        actions.Should().NotBeNullOrEmpty();
        actions!.Count.Should().BeGreaterOrEqualTo(4);

        // Проверяем настенное время: отправленная строка wallTimeStr должна совпасть с TransactionDate
        foreach (var act in actions)
        {
            act.TransactionDate.Should().Be(wallTimeStr,
                "потому что настенное время не должно смещаться при сохранении и чтении (никаких +2/-2 часов)");
        }
    }
}