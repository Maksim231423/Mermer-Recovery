using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Mermer.Data.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mermer.Api.Tests;

public class BugReproductionTests : IClassFixture<TestApiFactory>
{
    private readonly HttpClient _client;
    private readonly TestApiFactory _factory;
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    public BugReproductionTests(TestApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static decimal GetDecimalProp(JsonElement el, string camelName, string pascalName)
    {
        if (el.TryGetProperty(camelName, out var p1)) return p1.GetDecimal();
        if (el.TryGetProperty(pascalName, out var p2)) return p2.GetDecimal();
        throw new KeyNotFoundException($"Свойство {camelName}/{pascalName} не найдено в JSON.");
    }

    private static string GetStringProp(JsonElement el, string camelName, string pascalName)
    {
        if (el.TryGetProperty(camelName, out var p1)) return p1.GetString()!;
        if (el.TryGetProperty(pascalName, out var p2)) return p2.GetString()!;
        throw new KeyNotFoundException($"Свойство {camelName}/{pascalName} не найдено в JSON.");
    }

    [Fact(DisplayName = "Баг 1: Сдвиг на 5 часов назад в ордере Collection")]
    public async Task Bug1_Collection_TimezoneShift_Reproduction()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();
        var dep = await db.Depositories.FirstOrDefaultAsync(d => !d.IsDisabled);

        string inputDateWithTz = "2026-12-07T13:30:00Z";
        string expectedWallTime = "2026-12-07T18:30:00";

        var slipPayload = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"COL-TEST-{DateTime.UtcNow.Ticks}",
            FundsSlipType = "Collection",
            Date = inputDateWithTz,
            DepositoryId = dep?.Id.ToString(),
            IsCompleted = true,
            Lines = new[] { new { Amount = 100.00m } }
        };

        var postRes = await _client.PostAsJsonAsync("/api/bills", slipPayload);
        postRes.EnsureSuccessStatusCode();

        var getRes = await _client.GetFromJsonAsync<JsonElement>($"/api/bills/{slipPayload.Id}", _jsonOptions);
        string actualDate = GetStringProp(getRes, "date", "Date");

        actualDate.Should().Be(expectedWallTime, "настенное время не должно съезжать на 5 часов назад");
    }

    [Fact(DisplayName = "Баг 2: PartnerTransfer с OfficeId в корне отображается в PartnerBalances при фильтре по офису")]
    public async Task Bug2_PartnerTransfer_RootOfficeId_InBalances()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();
        var office = await db.Offices.FirstOrDefaultAsync(o => !o.IsDisabled);
        office.Should().NotBeNull("в базе должен быть хотя бы один активный офис");

        var partnerId = Guid.NewGuid();
        await db.Database.ExecuteSqlRawAsync(
            @"INSERT INTO partners (id, code, name, is_disabled, created_at, updated_at) 
              VALUES ({0}, {1}, {2}, false, NOW(), NOW())",
            partnerId, $"P-{DateTime.UtcNow.Ticks}", "Тест Трансфер Офис");

        string todayStr = DateTime.UtcNow.ToString("yyyy-MM-dd");

        var transferPayload = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"PTR-{DateTime.UtcNow.Ticks}",
            Date = $"{todayStr}T15:00:00",
            OfficeId = office!.Id.ToString(),
            IsCompleted = true,
            Lines = new[]
            {
                new
                {
                    Id = Guid.NewGuid().ToString(),
                    PartnerId = partnerId.ToString(),
                    DebitAmount = 500.00m,
                    CreditAmount = 0m
                }
            }
        };

        var trRes = await _client.PostAsJsonAsync("/api/partners/transfers", transferPayload);
        trRes.EnsureSuccessStatusCode();

        var balances = await _client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/partners/balances/by-type?partnerId={partnerId}&officeId={office.Id}&from={todayStr}&till={todayStr}",
            _jsonOptions);

        balances.Should().NotBeNullOrEmpty("перевод с OfficeId в корне должен попасть в выборку по офису");

        var pBal = balances!.First();
        decimal transferVal = GetDecimalProp(pBal, "partnerTransfer", "PartnerTransfer");

        transferVal.Should().Be(500.00m);
    }

    [Fact(DisplayName = "Баг 3 и 4: Сегодняшние продажи в долг плюсуются в баланс и увеличивают долг (не уменьшают)")]
    public async Task Bug3_Bug4_TodaysCreditSale_IncreasesDebt_InBothEndpoints()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();
        var office = await db.Offices.FirstOrDefaultAsync(o => !o.IsDisabled);
        var warehouse = await db.Warehouses.FirstOrDefaultAsync(w => !w.IsDisabled);
        var depository = await db.Depositories.FirstOrDefaultAsync(d => !d.IsDisabled);
        var defCur = await db.Currencies.FirstOrDefaultAsync(c => c.IsDefault && !c.IsDisabled)
                     ?? await db.Currencies.FirstOrDefaultAsync(c => !c.IsDisabled);
        var stock = await db.Stocks.FirstOrDefaultAsync(s => !s.IsDisabled);

        var partnerId = Guid.NewGuid();
        await db.Database.ExecuteSqlRawAsync(
            @"INSERT INTO partners (id, code, name, is_disabled, created_at, updated_at) 
              VALUES ({0}, {1}, {2}, false, NOW(), NOW())",
            partnerId, $"P-{DateTime.UtcNow.Ticks}", "Тест Долг Партнер");

        string todayStr = DateTime.UtcNow.ToString("yyyy-MM-dd");

        var inv1 = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"INV-1-{DateTime.UtcNow.Ticks}",
            InvoiceType = "Sales",
            Date = $"{todayStr}T10:00:00",
            OfficeId = office?.Id.ToString(),
            WarehouseId = warehouse?.Id.ToString(),
            DepositoryId = depository?.Id.ToString(),
            PartnerId = partnerId.ToString(),
            DisplayCurrencyId = defCur?.Id.ToString(),
            DebitCreditLeftAmount = true,
            IsCompleted = true,
            Lines = new[]
            {
                new { Id = Guid.NewGuid().ToString(), StockId = stock?.Id.ToString(), Quantity = 1m, Price = 100.00m }
            }
        };

        var inv2 = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"INV-2-{DateTime.UtcNow.Ticks}",
            InvoiceType = "Sales",
            Date = $"{todayStr}T14:30:00",
            OfficeId = office?.Id.ToString(),
            WarehouseId = warehouse?.Id.ToString(),
            DepositoryId = depository?.Id.ToString(),
            PartnerId = partnerId.ToString(),
            DisplayCurrencyId = defCur?.Id.ToString(),
            DebitCreditLeftAmount = true,
            IsCompleted = true,
            Lines = new[]
            {
                new { Id = Guid.NewGuid().ToString(), StockId = stock?.Id.ToString(), Quantity = 1m, Price = 50.00m }
            }
        };

        (await _client.PostAsJsonAsync("/api/invoices", inv1)).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync("/api/invoices", inv2)).EnsureSuccessStatusCode();

        var toDateRes = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/partners/balance-to-date?officeId={office?.Id}&partnerId={partnerId}&date={todayStr}",
            _jsonOptions);

        decimal balanceToDate = GetDecimalProp(toDateRes, "balance", "Balance");
        balanceToDate.Should().Be(150.00m, "долг 100 + продажа в долг 50 за сегодня должны давать 150 в balance-to-date");

        var byTypeRes = await _client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/partners/balances/by-type?partnerId={partnerId}&officeId={office?.Id}&from={todayStr}&till={todayStr}",
            _jsonOptions);

        byTypeRes.Should().NotBeNullOrEmpty();
        decimal resulting = GetDecimalProp(byTypeRes!.First(), "resultingBalanceInCustomCurrency", "ResultingBalanceInCustomCurrency");
        resulting.Should().Be(150.00m, "долг в PartnerBalances также должен увеличиться до 150.00");
    }

    [Fact(DisplayName = "Смежный тест 1: Полностью оплаченная продажа НЕ увеличивает долг в balance-to-date")]
    public async Task Smoke1_FullyPaidSale_DoesNotIncreaseDebt()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();
        var office = await db.Offices.FirstOrDefaultAsync(o => !o.IsDisabled);
        var warehouse = await db.Warehouses.FirstOrDefaultAsync(w => !w.IsDisabled);
        var depository = await db.Depositories.FirstOrDefaultAsync(d => !d.IsDisabled);
        var defCur = await db.Currencies.FirstOrDefaultAsync(c => c.IsDefault && !c.IsDisabled)
                     ?? await db.Currencies.FirstOrDefaultAsync(c => !c.IsDisabled);
        var stock = await db.Stocks.FirstOrDefaultAsync(s => !s.IsDisabled);

        var partnerId = Guid.NewGuid();
        await db.Database.ExecuteSqlRawAsync(
            @"INSERT INTO partners (id, code, name, is_disabled, created_at, updated_at) 
              VALUES ({0}, {1}, {2}, false, NOW(), NOW())",
            partnerId, $"P-{DateTime.UtcNow.Ticks}", "Тест Оплаченный Чек");

        string todayStr = DateTime.UtcNow.ToString("yyyy-MM-dd");

        var paidInvoice = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"TEST-PAID-{DateTime.UtcNow.Ticks}",
            InvoiceType = "Sales",
            Date = $"{todayStr}T12:00:00",
            OfficeId = office?.Id.ToString(),
            WarehouseId = warehouse?.Id.ToString(),
            DepositoryId = depository?.Id.ToString(),
            PartnerId = partnerId.ToString(),
            DisplayCurrencyId = defCur?.Id.ToString(),
            DebitCreditLeftAmount = false,
            IsCompleted = true,
            Lines = new[]
            {
                new { Id = Guid.NewGuid().ToString(), StockId = stock?.Id.ToString(), Quantity = 1m, Price = 200.00m }
            },
            Payments = new[]
            {
                new { Id = Guid.NewGuid().ToString(), PaymentType = "Payment", CurrencyId = defCur?.Id.ToString(), Amount = 200.00m }
            }
        };

        (await _client.PostAsJsonAsync("/api/invoices", paidInvoice)).EnsureSuccessStatusCode();

        var toDateRes = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/partners/balance-to-date?officeId={office?.Id}&partnerId={partnerId}&date={todayStr}",
            _jsonOptions);

        decimal balanceToDate = GetDecimalProp(toDateRes, "balance", "Balance");
        balanceToDate.Should().Be(0m, "полностью оплаченный чек не должен висеть как долг контрагента");
    }

    [Fact(DisplayName = "Смежный тест 2: Расходный ордер Payment сохраняет настенное время и попадает в баланс")]
    public async Task Smoke2_PaymentSlip_PreservesWallTime_AndUpdatesBalance()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();
        var office = await db.Offices.FirstOrDefaultAsync(o => !o.IsDisabled);
        var dep = await db.Depositories.FirstOrDefaultAsync(d => !d.IsDisabled);
        var defCur = await db.Currencies.FirstOrDefaultAsync(c => c.IsDefault && !c.IsDisabled)
                     ?? await db.Currencies.FirstOrDefaultAsync(c => !c.IsDisabled);

        var partnerId = Guid.NewGuid();
        await db.Database.ExecuteSqlRawAsync(
            @"INSERT INTO partners (id, code, name, is_disabled, created_at, updated_at) 
              VALUES ({0}, {1}, {2}, false, NOW(), NOW())",
            partnerId, $"P-{DateTime.UtcNow.Ticks}", "Тест Расходный Ордер");

        string todayStr = DateTime.UtcNow.ToString("yyyy-MM-dd");
        string inputDateWithTz = $"{todayStr}T11:15:00Z";
        string expectedWallTime = $"{todayStr}T16:15:00";

        var paymentSlip = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"TEST-PAY-{DateTime.UtcNow.Ticks}",
            FundsSlipType = "Payment",
            Date = inputDateWithTz,
            OfficeId = office?.Id.ToString(),
            DepositoryId = dep?.Id.ToString(),
            PartnerId = partnerId.ToString(),
            IsCompleted = true,
            Lines = new[]
            {
                new { Amount = 75.00m, CurrencyId = defCur?.Id.ToString() }
            }
        };

        (await _client.PostAsJsonAsync("/api/bills", paymentSlip)).EnsureSuccessStatusCode();

        var getRes = await _client.GetFromJsonAsync<JsonElement>($"/api/bills/{paymentSlip.Id}", _jsonOptions);
        GetStringProp(getRes, "date", "Date").Should().Be(expectedWallTime);

        var byTypeRes = await _client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/partners/balances/by-type?partnerId={partnerId}&officeId={office?.Id}&from={todayStr}&till={todayStr}",
            _jsonOptions);

        byTypeRes.Should().NotBeNullOrEmpty();
        var row = byTypeRes!.First();
        GetDecimalProp(row, "payment", "Payment").Should().Be(75.00m);
        GetDecimalProp(row, "resultingBalanceInCustomCurrency", "ResultingBalanceInCustomCurrency").Should().Be(75.00m);
    }

    [Fact(DisplayName = "Смежный тест 3: Возврат от покупателя (SalesReturn) уменьшает задолженность")]
    public async Task Smoke3_SalesReturn_DecreasesPartnerDebt()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();
        var office = await db.Offices.FirstOrDefaultAsync(o => !o.IsDisabled);
        var warehouse = await db.Warehouses.FirstOrDefaultAsync(w => !w.IsDisabled);
        var depository = await db.Depositories.FirstOrDefaultAsync(d => !d.IsDisabled);
        var defCur = await db.Currencies.FirstOrDefaultAsync(c => c.IsDefault && !c.IsDisabled)
                     ?? await db.Currencies.FirstOrDefaultAsync(c => !c.IsDisabled);
        var stock = await db.Stocks.FirstOrDefaultAsync(s => !s.IsDisabled);

        var partnerId = Guid.NewGuid();
        await db.Database.ExecuteSqlRawAsync(
            @"INSERT INTO partners (id, code, name, is_disabled, created_at, updated_at) 
              VALUES ({0}, {1}, {2}, false, NOW(), NOW())",
            partnerId, $"P-{DateTime.UtcNow.Ticks}", "Тест Возврат Партнер");

        string todayStr = DateTime.UtcNow.ToString("yyyy-MM-dd");

        // Продажа в долг на 100
        var sale = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"TEST-RET-S-{DateTime.UtcNow.Ticks}",
            InvoiceType = "Sales",
            Date = $"{todayStr}T10:00:00",
            OfficeId = office?.Id.ToString(),
            WarehouseId = warehouse?.Id.ToString(),
            DepositoryId = depository?.Id.ToString(),
            PartnerId = partnerId.ToString(),
            DisplayCurrencyId = defCur?.Id.ToString(),
            DebitCreditLeftAmount = true,
            IsCompleted = true,
            Lines = new[] { new { Id = Guid.NewGuid().ToString(), StockId = stock?.Id.ToString(), Quantity = 1m, Price = 100.00m } }
        };

        // Возврат от покупателя без выдачи денег на 30 -> долг должен стать 70
        var salesReturn = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"TEST-RET-R-{DateTime.UtcNow.Ticks}",
            InvoiceType = "SalesReturn",
            Date = $"{todayStr}T11:00:00",
            OfficeId = office?.Id.ToString(),
            WarehouseId = warehouse?.Id.ToString(),
            DepositoryId = depository?.Id.ToString(),
            PartnerId = partnerId.ToString(),
            DisplayCurrencyId = defCur?.Id.ToString(),
            DebitCreditLeftAmount = true,
            IsCompleted = true,
            Lines = new[] { new { Id = Guid.NewGuid().ToString(), StockId = stock?.Id.ToString(), Quantity = 1m, Price = 30.00m } }
        };

        (await _client.PostAsJsonAsync("/api/invoices", sale)).EnsureSuccessStatusCode();
        (await _client.PostAsJsonAsync("/api/invoices", salesReturn)).EnsureSuccessStatusCode();

        var toDateRes = await _client.GetFromJsonAsync<JsonElement>(
            $"/api/partners/balance-to-date?officeId={office?.Id}&partnerId={partnerId}&date={todayStr}",
            _jsonOptions);
        GetDecimalProp(toDateRes, "balance", "Balance").Should().Be(70.00m);

        var byTypeRes = await _client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/partners/balances/by-type?partnerId={partnerId}&officeId={office?.Id}&from={todayStr}&till={todayStr}",
            _jsonOptions);

        byTypeRes.Should().NotBeNullOrEmpty();
        var row = byTypeRes!.First();
        GetDecimalProp(row, "salesReturn", "SalesReturn").Should().Be(30.00m);
        GetDecimalProp(row, "resultingBalanceInCustomCurrency", "ResultingBalanceInCustomCurrency").Should().Be(70.00m);
    }

    [Fact(DisplayName = "Смежный тест 4: Перевод между двумя контрагентами корректно меняет баланс обоих")]
    public async Task Smoke4_MultiPartnerTransfer_UpdatesBothPartners()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();
        var office = await db.Offices.FirstOrDefaultAsync(o => !o.IsDisabled);
        office.Should().NotBeNull();

        var partnerA = Guid.NewGuid();
        var partnerB = Guid.NewGuid();
        await db.Database.ExecuteSqlRawAsync(
            @"INSERT INTO partners (id, code, name, is_disabled, created_at, updated_at) 
              VALUES ({0}, {1}, {2}, false, NOW(), NOW()), ({3}, {4}, {5}, false, NOW(), NOW())",
            partnerA, $"PA-{DateTime.UtcNow.Ticks}", "Тест МультиТрансфер А",
            partnerB, $"PB-{DateTime.UtcNow.Ticks}", "Тест МультиТрансфер Б");

        string todayStr = DateTime.UtcNow.ToString("yyyy-MM-dd");

        var transferPayload = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"TEST-MTR-{DateTime.UtcNow.Ticks}",
            Date = $"{todayStr}T13:00:00",
            OfficeId = office!.Id.ToString(),
            IsCompleted = true,
            Lines = new[]
            {
                new { Id = Guid.NewGuid().ToString(), PartnerId = partnerA.ToString(), DebitAmount = 0m, CreditAmount = 120.00m },
                new { Id = Guid.NewGuid().ToString(), PartnerId = partnerB.ToString(), DebitAmount = 120.00m, CreditAmount = 0m }
            }
        };

        (await _client.PostAsJsonAsync("/api/partners/transfers", transferPayload)).EnsureSuccessStatusCode();

        var balA = await _client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/partners/balances/by-type?partnerId={partnerA}&officeId={office.Id}&from={todayStr}&till={todayStr}",
            _jsonOptions);
        var balB = await _client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/partners/balances/by-type?partnerId={partnerB}&officeId={office.Id}&from={todayStr}&till={todayStr}",
            _jsonOptions);

        balA.Should().NotBeNullOrEmpty();
        balB.Should().NotBeNullOrEmpty();

        GetDecimalProp(balA!.First(), "partnerTransfer", "PartnerTransfer").Should().Be(-120.00m);
        GetDecimalProp(balB!.First(), "partnerTransfer", "PartnerTransfer").Should().Be(120.00m);
    }

    [Fact(DisplayName = "Смежный тест 5: Фильтр #Yesterday не захватывает сегодняшние операции")]
    public async Task Smoke5_YesterdayFilter_ExcludesTodaysOperations()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();
        var office = await db.Offices.FirstOrDefaultAsync(o => !o.IsDisabled);
        var warehouse = await db.Warehouses.FirstOrDefaultAsync(w => !w.IsDisabled);
        var depository = await db.Depositories.FirstOrDefaultAsync(d => !d.IsDisabled);
        var defCur = await db.Currencies.FirstOrDefaultAsync(c => c.IsDefault && !c.IsDisabled)
                     ?? await db.Currencies.FirstOrDefaultAsync(c => !c.IsDisabled);
        var stock = await db.Stocks.FirstOrDefaultAsync(s => !s.IsDisabled);

        var partnerId = Guid.NewGuid();
        await db.Database.ExecuteSqlRawAsync(
            @"INSERT INTO partners (id, code, name, is_disabled, created_at, updated_at) 
              VALUES ({0}, {1}, {2}, false, NOW(), NOW())",
            partnerId, $"P-{DateTime.UtcNow.Ticks}", "Тест Фильтр Вчера");

        string todayStr = DateTime.UtcNow.ToString("yyyy-MM-dd");
        string yesterdayStr = DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd");

        var todaysSale = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"TEST-YST-{DateTime.UtcNow.Ticks}",
            InvoiceType = "Sales",
            Date = $"{todayStr}T00:05:00",
            OfficeId = office?.Id.ToString(),
            WarehouseId = warehouse?.Id.ToString(),
            DepositoryId = depository?.Id.ToString(),
            PartnerId = partnerId.ToString(),
            DisplayCurrencyId = defCur?.Id.ToString(),
            DebitCreditLeftAmount = true,
            IsCompleted = true,
            Lines = new[] { new { Id = Guid.NewGuid().ToString(), StockId = stock?.Id.ToString(), Quantity = 1m, Price = 400.00m } }
        };

        (await _client.PostAsJsonAsync("/api/invoices", todaysSale)).EnsureSuccessStatusCode();

        // Запрашиваем период строго за вчерашний день
        var yesterdayBalances = await _client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/partners/balances/by-type?partnerId={partnerId}&officeId={office?.Id}&from={yesterdayStr}&till={yesterdayStr}",
            _jsonOptions);

        // У нового контрагента за вчера не было движений — список должен быть пустым (или Sales = 0)
        if (yesterdayBalances is { Count: > 0 })
        {
            GetDecimalProp(yesterdayBalances.First(), "sales", "Sales").Should().Be(0m);
            GetDecimalProp(yesterdayBalances.First(), "resultingBalanceInCustomCurrency", "ResultingBalanceInCustomCurrency").Should().Be(0m);
        }
    }
}