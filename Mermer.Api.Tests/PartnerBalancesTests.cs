using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Mermer.Api.Tests;

public class PartnerBalanceDto
{
    public string PartnerId { get; set; } = string.Empty;
    public string OfficeId { get; set; } = string.Empty;
    public decimal StartingBalance { get; set; }
    public decimal PartnerOpeningBalance { get; set; }
    public decimal PartnerBalanceRevision { get; set; }
    public decimal PartnerTransfer { get; set; }
    public decimal Sales { get; set; }
    public decimal SalesReturn { get; set; }
    public decimal Purchase { get; set; }
    public decimal PurchaseReturn { get; set; }
    public decimal Payment { get; set; }
    public decimal Collection { get; set; }
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
    public decimal ResultingBalanceInCustomCurrency { get; set; }
}

public class PartnerBalancesTests : IClassFixture<TestApiFactory>
{
    private readonly HttpClient _client;
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };

    public PartnerBalancesTests(TestApiFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact(DisplayName = "Баг 1: Операция PartnerTransfers обязана изменять баланс обоих контрагентов в PartnerBalances")]
    public async Task PartnerTransfer_ShouldBeIncludedIn_PartnerBalances()
    {
        var senderId = Guid.NewGuid();
        var receiverId = Guid.NewGuid();
        decimal amount = 150.00m;

        // 1. Создаем двух контрагентов
        await _client.PostAsJsonAsync("/api/partners", new { Id = senderId.ToString(), Code = $"P-{DateTime.UtcNow.Ticks}", Name = "Sender Partner" });
        await _client.PostAsJsonAsync("/api/partners", new { Id = receiverId.ToString(), Code = $"P-{DateTime.UtcNow.Ticks + 1}", Name = "Receiver Partner" });

        // 2. Создаем перевод долга (Transfer)
        var transferPayload = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"TR-{DateTime.UtcNow.Ticks}",
            Date = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss"),
            IsCompleted = true,
            Lines = new[]
            {
                new { Id = Guid.NewGuid().ToString(), PartnerId = senderId.ToString(), DebitAmount = 0m, CreditAmount = amount },
                new { Id = Guid.NewGuid().ToString(), PartnerId = receiverId.ToString(), DebitAmount = amount, CreditAmount = 0m }
            }
        };

        var postRes = await _client.PostAsJsonAsync("/api/partners/transfers", transferPayload);
        postRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // 3. Запрашиваем балансы
        var resSender = await _client.GetFromJsonAsync<List<PartnerBalanceDto>>($"/api/partners/balances/by-type?partnerId={senderId}", _jsonOptions);
        var resReceiver = await _client.GetFromJsonAsync<List<PartnerBalanceDto>>($"/api/partners/balances/by-type?partnerId={receiverId}", _jsonOptions);

        resSender.Should().NotBeNullOrEmpty();
        resSender![0].PartnerTransfer.Should().Be(-amount);
        resSender[0].Credit.Should().Be(amount);

        resReceiver.Should().NotBeNullOrEmpty();
        resReceiver![0].PartnerTransfer.Should().Be(amount);
        resReceiver[0].Debit.Should().Be(amount);
    }

    [Fact(DisplayName = "Баг 2: Сегодняшняя операция обязана попадать в фильтр за #Today")]
    public async Task TodayAction_ShouldBeIncludedIn_TodayFilter()
    {
        var partnerId = Guid.NewGuid();
        decimal amount = 88.00m;
        var now = DateTime.UtcNow;

        // 1. Создаем партнера
        await _client.PostAsJsonAsync("/api/partners", new { Id = partnerId.ToString(), Code = $"P-{now.Ticks}", Name = "Today Test Partner" });

        // 2. Проводим операцию
        var transferPayload = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"TODAY-{now.Ticks}",
            Date = now.ToString("yyyy-MM-ddTHH:mm:ss"),
            IsCompleted = true,
            Lines = new[]
            {
                new { Id = Guid.NewGuid().ToString(), PartnerId = partnerId.ToString(), DebitAmount = amount, CreditAmount = 0m }
            }
        };

        var postRes = await _client.PostAsJsonAsync("/api/partners/transfers", transferPayload);
        postRes.StatusCode.Should().Be(HttpStatusCode.OK);

        // 3. Запрашиваем баланс с фильтром за сегодняшний день
        string todayStr = now.ToString("yyyy-MM-dd");
        var res = await _client.GetFromJsonAsync<List<PartnerBalanceDto>>($"/api/partners/balances/by-type?partnerId={partnerId}&from={todayStr}&till={todayStr}", _jsonOptions);

        res.Should().NotBeNullOrEmpty();
        res![0].PartnerTransfer.Should().Be(amount);
        res[0].Debit.Should().Be(amount);
    }

    [Fact(DisplayName = "Баг 3: Операция PartnerTransfers обязана отображаться в выписке движений /api/partners/actions")]
    public async Task PartnerTransfer_ShouldAppearIn_PartnerActions()
    {
        var partnerId = Guid.NewGuid();
        decimal amount = 220.00m;
        var now = DateTime.UtcNow;

        await _client.PostAsJsonAsync("/api/partners", new { Id = partnerId.ToString(), Code = $"P-{now.Ticks}", Name = "Actions Test Partner" });

        var transferPayload = new
        {
            Id = Guid.NewGuid().ToString(),
            Code = $"ACT-{now.Ticks}",
            Date = now.ToString("yyyy-MM-ddTHH:mm:ss"),
            IsCompleted = true,
            Lines = new[]
            {
                new { Id = Guid.NewGuid().ToString(), PartnerId = partnerId.ToString(), DebitAmount = amount, CreditAmount = 0m }
            }
        };

        await _client.PostAsJsonAsync("/api/partners/transfers", transferPayload);

        var res = await _client.GetAsync($"/api/partners/actions?partnerId={partnerId}");
        var content = await res.Content.ReadAsStringAsync();

        content.Should().Contain("PartnerTransfer", "потому что в выписке движений должна быть строка типа PartnerTransfer");
    }
}