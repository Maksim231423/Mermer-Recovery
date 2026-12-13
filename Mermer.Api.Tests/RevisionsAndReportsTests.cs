using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Mermer.Data.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mermer.Api.Tests;

public class RevenueReportItemDto
{
    public string Date { get; set; } = string.Empty;
    public string WarehouseId { get; set; } = string.Empty;
    public string StockId { get; set; } = string.Empty;
    public decimal Quantity { get; set; }
    public decimal InitialCosts { get; set; }
    public decimal ActualPrice { get; set; }
}

public class AggregatedReportSectionDto
{
    public decimal StartingBalance { get; set; }
    public decimal Income { get; set; }
    public decimal Expense { get; set; }
    public List<AggregatedLineDto> Lines { get; set; } = new();
}

public class AggregatedLineDto
{
    public string Type { get; set; } = string.Empty;
    public decimal Income { get; set; }
    public decimal Expense { get; set; }
    public decimal Effect { get; set; }
}

public class AggregatedReportResponseDto
{
    public AggregatedReportSectionDto? StocksReport { get; set; }
    public AggregatedReportSectionDto? FundsReport { get; set; }
}

public class RevisionsAndReportsTests : IClassFixture<TestApiFactory>
{
    private readonly HttpClient _client;
    private readonly TestApiFactory _factory;
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    public RevisionsAndReportsTests(TestApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact(DisplayName = "Итоговые отчеты: Ревизия склада, отчет о прибылях (Revenue) и сводный баланс (Aggregated)")]
    public async Task Revisions_Revenue_And_AggregatedReports_ShouldCalculateCorrectly()
    {
        // 1. Arrange: Создаем склад и тестовый товар
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();

        var office = await db.Offices.FirstOrDefaultAsync(o => !o.IsDisabled);
        var officeId = office?.Id;

        var warehouseId = Guid.NewGuid();
        var stockId = Guid.NewGuid();
        long ticks = DateTime.UtcNow.Ticks;

        await db.Database.ExecuteSqlRawAsync(
            @"INSERT INTO warehouses (id, name, office_id, is_disabled, created_at, updated_at) 
              VALUES ({0}, {1}, {2}, false, NOW(), NOW())",
            warehouseId, $"Склад для отчетов ({ticks})", officeId);

        var stockPayload = new
        {
            Id = stockId.ToString(),
            Code = $"STK-REP-{ticks}",
            Name = "Товар для отчетов",
            Type = "Product",
            Unit = "шт",
            Price = 50.00m
        };
        var stockRes = await _client.PostAsJsonAsync("/api/stocks", stockPayload);
        stockRes.EnsureSuccessStatusCode();

        var wallTimeNow = DateTime.Now;
        string wallTimeStr = wallTimeNow.ToString("yyyy-MM-ddTHH:mm:ss");
        string todayStr = wallTimeNow.ToString("yyyy-MM-dd");

        // 2. Act: ШАГ 1 - Оприходование по инвентаризации / ревизии (RevisionExceed) на 50 шт по 15.00$
        var revisionSlip = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"REV-EX-{ticks}",
            SlipType = "RevisionExceed",
            Date = wallTimeStr,
            WarehouseId = warehouseId.ToString(),
            IsCompleted = true,
            Lines = new[]
            {
                new
                {
                    Id = Guid.NewGuid().ToString(),
                    StockId = stockId.ToString(),
                    Quantity = 50.00m,
                    Price = 15.00m
                }
            }
        };

        var revRes = await _client.PostAsJsonAsync("/api/catalog/slips", revisionSlip);
        if (!revRes.IsSuccessStatusCode)
        {
            var err = await revRes.Content.ReadAsStringAsync();
            throw new Exception($"Revision Slip error {revRes.StatusCode}: {err}");
        }

        // Проверяем складской остаток: должно быть ровно +50 шт.
        var balancesAfterRev = await _client.GetFromJsonAsync<List<StockBalanceItemDto>>(
            $"/api/stock-balances?warehouseId={warehouseId}&stockId={stockId}", _jsonOptions);

        balancesAfterRev.Should().NotBeNullOrEmpty();
        balancesAfterRev![0].Income.Should().Be(50.00m);
        balancesAfterRev[0].Balance.Should().Be(50.00m);

        // 3. Act: ШАГ 2 - Закупка (Purchase) 30 шт. по цене 20.00$
        var purchaseInvoice = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"INV-PUR-{ticks}",
            InvoiceType = "Purchase",
            Date = wallTimeStr,
            WarehouseId = warehouseId.ToString(),
            IsCompleted = true,
            DebitCreditLeftAmount = true,
            Lines = new[]
            {
                new
                {
                    Id = Guid.NewGuid().ToString(),
                    StockId = stockId.ToString(),
                    Quantity = 30.00m,
                    Price = 20.00m
                }
            }
        };
        var purRes = await _client.PostAsJsonAsync("/api/invoices", purchaseInvoice);
        purRes.EnsureSuccessStatusCode();

        // 4. Act: ШАГ 3 - Продажа (Sales) 10 шт. по цене 50.00$
        var salesInvoice = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"INV-SAL-{ticks}",
            InvoiceType = "Sales",
            Date = wallTimeStr,
            WarehouseId = warehouseId.ToString(),
            IsCompleted = true,
            DebitCreditLeftAmount = true,
            Lines = new[]
            {
                new
                {
                    Id = Guid.NewGuid().ToString(),
                    StockId = stockId.ToString(),
                    Quantity = 10.00m,
                    Price = 50.00m
                }
            }
        };
        var salRes = await _client.PostAsJsonAsync("/api/invoices", salesInvoice);
        salRes.EnsureSuccessStatusCode();

        // 5. Assert: Проверка отчета по валовой прибыли (/api/revenue-reports)
        var revenueReports = await _client.GetFromJsonAsync<List<RevenueReportItemDto>>(
            $"/api/revenue-reports?warehouseId={warehouseId}&from={todayStr}&till={todayStr}", _jsonOptions);

        revenueReports.Should().NotBeNullOrEmpty();
        var item = revenueReports!.FirstOrDefault(x => x.StockId.Equals(stockId.ToString(), StringComparison.OrdinalIgnoreCase));
        item.Should().NotBeNull("проданный товар должен присутствовать в отчете о прибылях");

        // 10 шт. продано по 50.00 $
        item!.Quantity.Should().Be(10.00m);
        item.ActualPrice.Should().Be(50.00m);

        // Себестоимость единицы из последней закупки (20.00$) * 10 шт = 200.00$
        item.InitialCosts.Should().Be(200.00m, "потому что себестоимость должна браться из партии/закупки (20.00 * 10)");

        // 6. Assert: Проверка сводного отчета (/api/aggregated-reports)
        var aggReport = await _client.GetFromJsonAsync<AggregatedReportResponseDto>(
            $"/api/aggregated-reports?officeId={officeId}&from={todayStr}&till={todayStr}", _jsonOptions);

        aggReport.Should().NotBeNull();
        aggReport!.StocksReport.Should().NotBeNull();

        var stockLines = aggReport.StocksReport!.Lines;

        // В строках отчета по складу должна присутствовать закупка и оприходование ревизии
        var revLine = stockLines.FirstOrDefault(l => l.Type.Equals("RevisionExceed", StringComparison.OrdinalIgnoreCase));
        revLine.Should().NotBeNull();
        revLine!.Income.Should().BeGreaterThan(0, "излишек ревизии должен числиться как приход в сводном отчете");

        var purLine = stockLines.FirstOrDefault(l => l.Type.Equals("Purchase", StringComparison.OrdinalIgnoreCase));
        purLine.Should().NotBeNull();
        purLine!.Income.Should().BeGreaterThan(0, "закупка товара должна отражаться в сводном отчете склада");
    }

    [Fact(DisplayName = "Прибыль: Повторная продажа после возврата (SalesReturn) не должна давать 100% прибыль")]
    public async Task Resold_After_Return_Should_Keep_Original_Cost()
    {
        // 1. Arrange: Создаем склад и товар
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();

        var office = await db.Offices.FirstOrDefaultAsync(o => !o.IsDisabled);
        var officeId = office?.Id;

        var warehouseId = Guid.NewGuid();
        var stockId = Guid.NewGuid();
        long ticks = DateTime.UtcNow.Ticks;

        await db.Database.ExecuteSqlRawAsync(
            @"INSERT INTO warehouses (id, name, office_id, is_disabled, created_at, updated_at) 
              VALUES ({0}, {1}, {2}, false, NOW(), NOW())",
            warehouseId, $"Склад возвратов ({ticks})", officeId);

        var stockPayload = new
        {
            Id = stockId.ToString(),
            Code = $"STK-RET-{ticks}",
            Name = "Товар для теста возврата",
            Type = "Product",
            Unit = "шт",
            Price = 15.00m
        };
        (await _client.PostAsJsonAsync("/api/stocks", stockPayload)).EnsureSuccessStatusCode();

        var baseTime = DateTime.Now;
        string todayStr = baseTime.ToString("yyyy-MM-dd");

        // 2. Act:
        // Шаг 1: Закупка 1 шт. по цене 7.50$
        var purInvoice = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"PUR-{ticks}",
            InvoiceType = "Purchase",
            Date = baseTime.ToString("yyyy-MM-ddTHH:mm:ss"),
            WarehouseId = warehouseId.ToString(),
            IsCompleted = true,
            Lines = new[] { new { StockId = stockId.ToString(), Quantity = 1.00m, Price = 7.50m } }
        };
        (await _client.PostAsJsonAsync("/api/invoices", purInvoice)).EnsureSuccessStatusCode();

        // Шаг 2: Первая продажа 1 шт. по 15.00$ (+1 сек)
        var firstSaleLineId = Guid.NewGuid().ToString();
        var sale1Invoice = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"SAL1-{ticks}",
            InvoiceType = "Sales",
            Date = baseTime.AddSeconds(1).ToString("yyyy-MM-ddTHH:mm:ss"),
            WarehouseId = warehouseId.ToString(),
            IsCompleted = true,
            Lines = new[] { new { Id = firstSaleLineId, StockId = stockId.ToString(), Quantity = 1.00m, Price = 15.00m } }
        };
        (await _client.PostAsJsonAsync("/api/invoices", sale1Invoice)).EnsureSuccessStatusCode();

        // Шаг 3: Возврат покупателя (SalesReturn) 1 шт. по 15.00$ (+2 сек)
        var returnInvoice = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"RET-{ticks}",
            InvoiceType = "SalesReturn",
            Date = baseTime.AddSeconds(2).ToString("yyyy-MM-ddTHH:mm:ss"),
            WarehouseId = warehouseId.ToString(),
            IsCompleted = true,
            Lines = new[] { new { SourceId = firstSaleLineId, StockId = stockId.ToString(), Quantity = 1.00m, Price = 15.00m } }
        };
        (await _client.PostAsJsonAsync("/api/invoices", returnInvoice)).EnsureSuccessStatusCode();

        // Шаг 4: Вторая продажа 1 шт. по 15.00$ (+3 сек)
        var sale2Invoice = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"SAL2-{ticks}",
            InvoiceType = "Sales",
            Date = baseTime.AddSeconds(3).ToString("yyyy-MM-ddTHH:mm:ss"),
            WarehouseId = warehouseId.ToString(),
            IsCompleted = true,
            Lines = new[] { new { StockId = stockId.ToString(), Quantity = 1.00m, Price = 15.00m } }
        };
        (await _client.PostAsJsonAsync("/api/invoices", sale2Invoice)).EnsureSuccessStatusCode();

        // 3. Assert: Проверяем отчет прибылей (/api/revenue-reports)
        var reports = await _client.GetFromJsonAsync<List<RevenueReportItemDto>>(
            $"/api/revenue-reports?warehouseId={warehouseId}&from={todayStr}&till={todayStr}", _jsonOptions);

        reports.Should().NotBeNull();
        var stockItems = reports!.Where(r => r.StockId.Equals(stockId.ToString(), StringComparison.OrdinalIgnoreCase))
                                .OrderBy(r => r.Date)
                                .ToList();

        // В отчете 3 строки: Sales (+1), SalesReturn (-1), Sales (+1)
        stockItems.Count.Should().Be(3);

        // Фильтруем именно продажи с положительным количеством
        var salesList = stockItems.Where(x => x.Quantity > 0).ToList();
        salesList.Count.Should().Be(2, "обе продажи должны иметь положительное количество");

        var firstSale = salesList[0];
        firstSale.Quantity.Should().Be(1.00m);
        firstSale.ActualPrice.Should().Be(15.00m);
        firstSale.InitialCosts.Should().Be(7.50m, "себестоимость первой продажи = 7.50$");

        var secondSale = salesList[1];
        secondSale.Quantity.Should().Be(1.00m);
        secondSale.ActualPrice.Should().Be(15.00m);
        secondSale.InitialCosts.Should().Be(7.50m,
            "себестоимость второй продажи после возврата обязана оставаться 7.50$, а не 0");
    }
}