using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Mermer.Api.Endpoints;
using Mermer.Data.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mermer.Api.Tests;

public class CashActionItemDto
{
    public string TransactionId { get; set; } = string.Empty;
    public string TransactionCode { get; set; } = string.Empty;
    public string TransactionDate { get; set; } = string.Empty;
    public string TransactionType { get; set; } = string.Empty;
    public string ActionDepositoryId { get; set; } = string.Empty;
    public decimal ActionIncome { get; set; }
    public decimal ActionExpense { get; set; }
    public decimal ActionEffect { get; set; }
}

public class CashBalancesTests : IClassFixture<TestApiFactory>
{
    private readonly HttpClient _client;
    private readonly TestApiFactory _factory;
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    public CashBalancesTests(TestApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact(DisplayName = "Финансы: Полный цикл (Приход -> Расход -> Перевод между кассами) со сверкой баланса и времени")]
    public async Task CashFlow_Collection_Payment_Transfer_ShouldCalculateBalancesAndPreserveWallTime()
    {
        // 1. Arrange: Создаем 2 изолированные тестовые кассы с уникальными ID
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MermerDbContext>();

        var office = await db.Offices.FirstOrDefaultAsync(o => !o.IsDisabled);
        var officeId = office?.Id;

        var depository1Id = Guid.NewGuid();
        var depository2Id = Guid.NewGuid();
        long ticks = DateTime.UtcNow.Ticks;

        await db.Database.ExecuteSqlRawAsync(
            @"INSERT INTO depositories (id, name, office_id, is_disabled, created_at, updated_at) 
              VALUES ({0}, {1}, {2}, false, NOW(), NOW())",
            depository1Id, $"Тестовая касса 1 ({ticks})", officeId);

        await db.Database.ExecuteSqlRawAsync(
            @"INSERT INTO depositories (id, name, office_id, is_disabled, created_at, updated_at) 
              VALUES ({0}, {1}, {2}, false, NOW(), NOW())",
            depository2Id, $"Тестовая касса 2 ({ticks})", officeId);

        // Фиксируем настенное время
        var wallTimeNow = DateTime.Now;
        string wallTimeStr = wallTimeNow.ToString("yyyy-MM-ddTHH:mm:ss");

        // 2. Act: ШАГ 1 - Приход в Кассу 1 (Collection) на сумму 1000.00
        var collectionSlip = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"COL-{DateTime.UtcNow.Ticks}",
            FundsSlipType = "Collection",
            Date = wallTimeStr,
            DepositoryId = depository1Id.ToString(),
            IsCompleted = true,
            Lines = new[]
            {
                new { Id = Guid.NewGuid().ToString(), Amount = 1000.00m }
            }
        };

        var colRes = await _client.PostAsJsonAsync("/api/bills", collectionSlip);
        if (!colRes.IsSuccessStatusCode)
        {
            var err = await colRes.Content.ReadAsStringAsync();
            throw new Exception($"Collection API error {colRes.StatusCode}: {err}");
        }

        // 3. Act: ШАГ 2 - Расход из Кассы 1 (Payment) на сумму 300.00
        var paymentSlip = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"PAY-{DateTime.UtcNow.Ticks}",
            FundsSlipType = "Payment",
            Date = wallTimeStr,
            DepositoryId = depository1Id.ToString(),
            IsCompleted = true,
            Lines = new[]
            {
                new { Id = Guid.NewGuid().ToString(), Amount = 300.00m }
            }
        };

        var payRes = await _client.PostAsJsonAsync("/api/bills", paymentSlip);
        if (!payRes.IsSuccessStatusCode)
        {
            var err = await payRes.Content.ReadAsStringAsync();
            throw new Exception($"Payment API error {payRes.StatusCode}: {err}");
        }

        // 4. Act: ШАГ 3 - Перевод из Кассы 1 в Кассу 2 (FundsTransfer) на сумму 250.00
        var transferPayload = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"FTR-{DateTime.UtcNow.Ticks}",
            Date = wallTimeStr,
            FromDepositoryId = depository1Id.ToString(),
            ToDepositoryId = depository2Id.ToString(),
            IsCompleted = true,
            Lines = new[]
            {
                new
                {
                    Id = Guid.NewGuid().ToString(),
                    Amount = 250.00m,
                    ReceivedAmount = 250.00m
                }
            }
        };

        var trRes = await _client.PostAsJsonAsync("/api/finance/transfers", transferPayload);
        if (!trRes.IsSuccessStatusCode)
        {
            var err = await trRes.Content.ReadAsStringAsync();
            throw new Exception($"FundsTransfer API error {trRes.StatusCode}: {err}");
        }

        // 5. Assert: Проверка сводного отчета по типам /api/finance/balances/bytype
        string todayStr = wallTimeNow.ToString("yyyy-MM-dd");
        var resBalances1 = await _client.GetFromJsonAsync<List<FinanceEndpoints.FundsBalanceByTypeWithBalanceDto>>(
            $"/api/finance/balances/bytype?depositoryId={depository1Id}&from={todayStr}&till={todayStr}", _jsonOptions);

        resBalances1.Should().NotBeNullOrEmpty();
        var bal1 = resBalances1![0];
        bal1.Collection.Should().Be(1000.00m);
        bal1.Payment.Should().Be(300.00m);
        bal1.FundsTransferSource.Should().Be(250.00m);
        // Доходы (1000) - Расходы (300 + 250 = 550) => Итоговый остаток 450
        bal1.Income.Should().Be(1000.00m);
        bal1.Expense.Should().Be(550.00m);
        bal1.Balance.Should().Be(450.00m);

        // Проверяем Кассу 2: только поступление перевода 250.00
        var resBalances2 = await _client.GetFromJsonAsync<List<FinanceEndpoints.FundsBalanceByTypeWithBalanceDto>>(
            $"/api/finance/balances/bytype?depositoryId={depository2Id}&from={todayStr}&till={todayStr}", _jsonOptions);

        resBalances2.Should().NotBeNullOrEmpty();
        var bal2 = resBalances2![0];
        bal2.FundsTransferDestination.Should().Be(250.00m);
        bal2.Income.Should().Be(250.00m);
        bal2.Expense.Should().Be(0.00m);
        bal2.Balance.Should().Be(250.00m);

        // 6. Assert: Проверка реестра движений денег /api/finance/actions и настенного времени
        var actions = await _client.GetFromJsonAsync<List<CashActionItemDto>>(
            $"/api/finance/actions?from={todayStr}&till={todayStr}", _jsonOptions);

        actions.Should().NotBeNullOrEmpty();

        var ourActions = actions!.Where(a =>
            a.TransactionCode == collectionSlip.Code ||
            a.TransactionCode == paymentSlip.Code ||
            a.TransactionCode == transferPayload.Code).ToList();

        ourActions.Count.Should().BeGreaterOrEqualTo(3);

        foreach (var act in ourActions)
        {
            act.TransactionDate.Should().Be(wallTimeStr,
                "потому что настенное время ордеров и переводов должно совпадать с переданным без смещений таймзоны");
        }
    }
}