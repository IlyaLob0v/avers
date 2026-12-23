using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avers.Contracts;

namespace Avers.Server.Tests;

public class PaymentTests
{
    private static async Task<PaymentResolution> Resolve(HttpClient client, Guid id)
    {
        using var response = await client.PostAsync($"/api/subscribers/1/payments/{id}/resolve", null);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<PaymentResolution>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } });
        Assert.Equal(id, result!.OperationId);
        return result;
    }

    [Fact]
    public async Task Resolve_ClosesMissingOperationAndRejectsLateDelivery()
    {
        await using var app = new AversApp();
        using var client = await app.LoginAsync("orlov");
        using var reader = await app.LoginAsync("novikov");
        using var other = await app.LoginAsync("admin");
        const string url = "/api/subscribers/1/payments";
        var id = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsync($"{url}/{id}/resolve", null)).StatusCode);
        var result = await Resolve(client, id);
        Assert.Equal(PaymentOutcome.NotRecorded, result.Outcome);
        Assert.Null(result.Payment);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"{url}/{id}/resolve", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/subscribers/2/payments/{id}/resolve", null)).StatusCode);
        var month = (await client.GetFromJsonAsync<List<PaymentDto>>(url + "?year=2026"))!.First(p => !p.IsPaid);
        var late = new RecordPaymentRequest(2026, month.Month, month.Tariff, OperationId: id);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(url, late)).StatusCode);
        Assert.Equal(result, await Resolve(client, id));
        Assert.False((await client.GetFromJsonAsync<List<PaymentDto>>(url + "?year=2026"))!.Single(p => p.Id == month.Id).IsPaid);
    }

    [PostgresFact]
    public async Task Resolve_ConcurrentWithPayment_AgreesWithCommittedMonth()
    {
        await using var app = new AversApp();
        using var client = await app.LoginAsync("orlov");
        const string url = "/api/subscribers/1/payments";
        var months = (await client.GetFromJsonAsync<List<PaymentDto>>(url + "?year=2026"))!.Where(p => !p.IsPaid).ToArray();
        Assert.NotEmpty(months);
        foreach (var month in months)
        {
            var id = Guid.NewGuid();
            var posting = client.PostAsJsonAsync(url, new RecordPaymentRequest(2026, month.Month, month.Tariff, OperationId: id));
            var result = await Resolve(client, id);
            using var response = await posting;
            var saved = (await client.GetFromJsonAsync<List<PaymentDto>>(url + "?year=2026"))!.Single(p => p.Id == month.Id);
            Assert.Equal(saved.IsPaid ? HttpStatusCode.OK : HttpStatusCode.Conflict, response.StatusCode);
            Assert.Equal(saved.IsPaid ? PaymentOutcome.Applied : PaymentOutcome.NotRecorded, result.Outcome);
            Assert.Equal(saved.IsPaid ? saved : null, result.Payment);
            Assert.Equal(result, await Resolve(client, id));
        }
    }

    [Fact]
    public async Task Record_ReplaysCommittedOperationWithoutPayingAnotherMonth()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("admin");
        const string url = "/api/subscribers/1/payments";
        var before = (await client.GetFromJsonAsync<List<PaymentDto>>(url + "?year=2026"))!;
        var months = before.Where(p => !p.IsPaid).Take(2).ToArray();
        var request = new RecordPaymentRequest(2026, months[0].Month, months[0].Tariff, OperationId: Guid.NewGuid());

        var first = await client.PostAsJsonAsync(url, request);
        var retry = await client.PostAsJsonAsync(url, request);
        var changed = await client.PostAsJsonAsync(url, request with { Month = months[1].Month });

        first.EnsureSuccessStatusCode();
        retry.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Equal(await first.Content.ReadFromJsonAsync<PaymentDto>(), await retry.Content.ReadFromJsonAsync<PaymentDto>());
        var after = (await client.GetFromJsonAsync<List<PaymentDto>>(url + "?year=2026"))!;
        Assert.Equal(before.Count(p => p.IsPaid) + 1, after.Count(p => p.IsPaid));
        Assert.False(after.Single(p => p.Month == months[1].Month).IsPaid);
    }

    [Fact]
    public async Task RetryAfterCancellation_DoesNotConfirmOrRecreateVoidedPayment()
    {
        await using var app = new AversApp();
        using var client = await app.LoginAsync("admin");
        const string url = "/api/subscribers/1/payments";
        var before = (await client.GetFromJsonAsync<List<PaymentDto>>(url + "?year=2026"))!;
        var month = before.First(p => !p.IsPaid);
        var request = new RecordPaymentRequest(2026, month.Month, month.Tariff, OperationId: Guid.NewGuid());
        var first = await client.PostAsJsonAsync(url, request);
        first.EnsureSuccessStatusCode();
        var receipt = (await first.Content.ReadFromJsonAsync<PaymentDto>())!;
        Assert.Equal(receipt, (await Resolve(client, request.OperationId!.Value)).Payment);
        (await client.DeleteAsync($"{url}/{receipt.Id}?revision={receipt.Revision}")).EnsureSuccessStatusCode();
        Assert.Equal(PaymentOutcome.Changed, (await Resolve(client, request.OperationId.Value)).Outcome);
        var retry = await client.PostAsJsonAsync(url, request);
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.False((await client.GetFromJsonAsync<List<PaymentDto>>(url + "?year=2026"))!.Single(p => p.Id == receipt.Id).IsPaid);
        var replacement = await client.PostAsJsonAsync(url, request with { OperationId = Guid.NewGuid() });
        replacement.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(url, request)).StatusCode);
        Assert.Equal(before.Count(p => p.IsPaid) + 1,
            (await client.GetFromJsonAsync<List<PaymentDto>>(url + "?year=2026"))!.Count(p => p.IsPaid));
    }

    [Fact]
    public async Task Record_Defaults_PaysFirstUnpaidMonthByTariff()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("orlov");
        var before = await client.GetFromJsonAsync<List<PaymentDto>>("/api/subscribers/1/payments?year=2026");
        var firstUnpaid = before!.First(p => !p.IsPaid);

        var response = await client.PostAsJsonAsync("/api/subscribers/1/payments", new RecordPaymentRequest(2026));

        response.EnsureSuccessStatusCode();
        var paid = await response.Content.ReadFromJsonAsync<PaymentDto>();
        Assert.Equal(firstUnpaid.Month, paid!.Month);
        Assert.Equal(firstUnpaid.Tariff, paid.Amount);
        Assert.Equal(AversApp.Today, paid.PaidAt);
        Assert.Equal("Касса", paid.Source);

        var card = await client.GetFromJsonAsync<SubscriberCard>("/api/subscribers/1");
        Assert.Equal(AversApp.Today, card!.LastPaymentDate);
    }

    [Fact]
    public async Task Record_SameMonthTwice_Returns409()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("admin");
        var month = (await client.GetFromJsonAsync<List<PaymentDto>>("/api/subscribers/1/payments?year=2026"))!
            .First(p => !p.IsPaid).Month;

        var first = await client.PostAsJsonAsync("/api/subscribers/1/payments", new RecordPaymentRequest(2026, month));
        var second = await client.PostAsJsonAsync("/api/subscribers/1/payments", new RecordPaymentRequest(2026, month));

        first.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Record_ZeroAmount_CountsAsPaidMonth()
    {
        // Так в текущем коде; вопрос к бухгалтерии открыт (docs/07-open-questions.md).
        await using var app = new AversApp();
        var client = await app.LoginAsync("admin");
        var before = await client.GetFromJsonAsync<SubscriberCard>("/api/subscribers/3");

        var response = await client.PostAsJsonAsync("/api/subscribers/3/payments", new RecordPaymentRequest(2026, Amount: 0m));

        response.EnsureSuccessStatusCode();
        var after = await client.GetFromJsonAsync<SubscriberCard>("/api/subscribers/3");
        Assert.Equal(before!.UnpaidMonths - 1, after!.UnpaidMonths);
        Assert.Equal(before.Debt, after.Debt);
    }

    [Theory]
    [InlineData(-1.0, null)]
    [InlineData(10.555, null)]
    [InlineData(null, 13)]
    public async Task Record_InvalidRequest_Returns400(double? amount, int? month)
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("admin");

        var response = await client.PostAsJsonAsync("/api/subscribers/1/payments",
            new RecordPaymentRequest(2026, month, (decimal?)amount));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("2026-09-01")]
    [InlineData("1999-12-31")]
    public async Task Record_PaidAtOutOfRange_Returns400(string paidAt)
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("admin");

        var response = await client.PostAsJsonAsync("/api/subscribers/1/payments",
            new RecordPaymentRequest(2026, PaidAt: DateOnly.Parse(paidAt, System.Globalization.CultureInfo.InvariantCulture)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Record_YearWithoutCharges_Returns409()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("admin");

        var response = await client.PostAsJsonAsync("/api/subscribers/1/payments", new RecordPaymentRequest(2019, 5));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }
}
