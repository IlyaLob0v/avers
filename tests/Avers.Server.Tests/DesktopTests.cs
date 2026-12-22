using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avers.Contracts;
using Avers.Data;
using Avers.Domain;
using Microsoft.EntityFrameworkCore;

namespace Avers.Server.Tests;

public class DesktopTests
{
    [Theory]
    [InlineData("orlov")]
    [InlineData("sokolova")]
    [InlineData("novikov")]
    public async Task Snapshot_CompactRestoresSameFieldsIncludingUnservicedHouses(string login)
    {
        await using var app = new AversApp();
        using var client = await app.LoginAsync(login);
        await app.WithDbAsync(async db =>
        {
            var house = await db.Houses.FirstAsync(h => h.Id == 1);
            house.Serviced = false;
            house.Latitude = 54.99;
            house.OpenFault = "Неисправность";
            return await db.SaveChangesAsync();
        });
        var full = await client.GetByteArrayAsync("/api/desktop/snapshot");
        var compact = await client.GetByteArrayAsync("/api/desktop/snapshot?compact=true");
        Assert.True(compact.Length < full.Length, $"Обычный ответ {full.Length} байт, компактный {compact.Length} байт.");
        var expected = JsonSerializer.Deserialize<AversSnapshot>(full, Json)!;
        var actual = JsonSerializer.Deserialize<AversSnapshot>(compact, Json)!;
        Assert.False(actual.Houses.Single(h => h.Id == 1).Serviced);
        Assert.Equal(JsonSerializer.Serialize(expected, Json), JsonSerializer.Serialize(actual, Json));
    }

    [Fact]
    public async Task IntercomHistory_IsLoadedOnlyForChosenHouse()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("sokolova");
        using var snapshot = JsonDocument.Parse(await client.GetStringAsync("/api/desktop/snapshot"));
        Assert.False(snapshot.RootElement.TryGetProperty("intercomTickets", out _));
        var houseId = await app.WithDbAsync(db => db.IntercomTickets.Select(t => t.HouseId).FirstAsync());
        var rows = (await client.GetFromJsonAsync<List<IntercomTicketDto>>($"/api/houses/{houseId}/intercom-tickets", Json))!;
        Assert.NotEmpty(rows);
        Assert.All(rows, t => Assert.Equal(houseId, t.HouseId));
        Assert.Equal(await app.WithDbAsync(db => db.IntercomTickets.CountAsync(t => t.HouseId == houseId)), rows.Count);
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [Theory]
    [InlineData("sokolova")]
    [InlineData("lawyer")]
    [InlineData("novikov")]
    public async Task Snapshot_GivesHousesToEveryRole(string login)
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync(login);

        var snapshot = (await client.GetFromJsonAsync<AversSnapshot>("/api/desktop/snapshot", Json))!.Link();

        Assert.NotEmpty(snapshot.Houses);
        Assert.All(snapshot.Houses, h => Assert.NotNull(h.Street));
    }

    /// <summary>Замер на учебной базе: заявки и абоненты заявок грузятся частями, в снимок не попадают.</summary>
    [Fact]
    public async Task Snapshot_ForReader_HasHousesAndSchemesWithoutPersonalData()
    {
        // Читателю по матрице — дома и схемы. Радиомеханики с телефонами и адресами, заявки, материалы — нет.
        await using var app = new AversApp();
        var client = await app.LoginAsync("novikov");

        var snapshot = (await client.GetFromJsonAsync<AversSnapshot>("/api/desktop/snapshot", Json))!.Link();

        Assert.NotEmpty(snapshot.Houses);
        Assert.NotEmpty(snapshot.Schemes);
        Assert.Empty(snapshot.Mechanics);
        Assert.Empty(snapshot.Materials);
    }

    [Fact]
    public async Task Snapshot_HasNoTicketsOrSubscribers()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("sokolova");
        var tickets = await app.WithDbAsync(db => db.Tickets.CountAsync());

        using var snapshot = JsonDocument.Parse(await client.GetStringAsync("/api/desktop/snapshot"));

        Assert.True(tickets > 0);
        var fields = snapshot.RootElement.EnumerateObject().Select(p => p.Name).ToList();
        Assert.Contains("houses", fields);
        Assert.DoesNotContain("tickets", fields);
        Assert.DoesNotContain("subscribers", fields);
    }

    [Fact]
    public async Task HouseSubscribers_ComeWithHistoryOfChosenAccountOnly()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("orlov");
        var houseId = await app.WithDbAsync(db => db.Subscribers.Select(s => s.HouseId).FirstAsync());

        var house = await client.GetFromJsonAsync<HouseSubscribers>($"/api/houses/{houseId}/subscribers", Json);

        Assert.NotEmpty(house!.Subscribers);
        Assert.All(house.Subscribers, s => Assert.Equal(houseId, s.HouseId));
        var ids = house.Subscribers.Select(s => s.Id).ToHashSet();
        Assert.NotEmpty(house.Payments);
        Assert.All(house.Payments, p => Assert.Contains(p.SubscriberId, ids));
        var subscriberId = house.Payments[0].SubscriberId;
        Assert.All(house.Payments, p => Assert.Equal(subscriberId, p.SubscriberId));
        var expected = await app.WithDbAsync(db => db.Payments.CountAsync(p => p.SubscriberId == subscriberId));
        Assert.Equal(expected, house.Payments.Count);
        foreach (var otherId in ids)
        {
            var other = (await client.GetFromJsonAsync<HouseSubscribers>($"/api/houses/{houseId}/subscribers?subscriberId={otherId}", Json))!;
            Assert.All(other.Payments, p => Assert.Equal(otherId, p.SubscriberId));
            Assert.Equal(await app.WithDbAsync(db => db.Payments.CountAsync(p => p.SubscriberId == otherId)), other.Payments.Count);
        }
    }

    [Theory]
    [InlineData("/api/houses/1/subscribers")]
    [InlineData("/api/debts")]
    [InlineData("/api/reports/debts-by-house")]
    [InlineData("/api/subscribers/1/jack-payments")]
    [InlineData("/api/reports/accounting?year=2026&month=8")]
    public async Task SubscriberData_IsClosedToReader(string url)
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("novikov");

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(url)).StatusCode);
    }

    [Theory]
    [InlineData("admin", HttpStatusCode.OK)]
    [InlineData("orlov", HttpStatusCode.OK)]
    [InlineData("lawyer", HttpStatusCode.Forbidden)]
    [InlineData("sokolova", HttpStatusCode.Forbidden)]
    public async Task Accounting_OnlyForAdministratorAndAdsHead(string login, HttpStatusCode expected)
    {
        // Q-21: до ответа бухгалтерии итоги месяца для 1С видят только администратор и начальник АДС.
        await using var app = new AversApp();
        var client = await app.LoginAsync(login);

        Assert.Equal(expected, (await client.GetAsync("/api/reports/accounting?year=2026&month=8")).StatusCode);
    }

    [Fact]
    public async Task Debts_MatchBillingOfEachSubscriber()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("lawyer");

        var debts = (await client.GetFromJsonAsync<Debts>("/api/debts", Json))!;
        var totals = (await client.GetFromJsonAsync<Dictionary<int, decimal>>("/api/reports/debts-by-house", Json))!;

        var subscribers = await app.WithDbAsync(db => db.Subscribers.Include(s => s.Payments).ToListAsync());
        var debtOf = subscribers.ToDictionary(s => s.Id, s => Billing.Debt(Billing.Due(s.Payments, AversApp.Today)));
        var expected = subscribers.Where(s => debtOf[s.Id] >= Billing.DebtHighlight || Billing.IsOldPayer(s.LastPaymentDate, AversApp.Today));
        Assert.NotEmpty(debts.Debtors);
        Assert.Equal(expected.Select(s => s.Id), debts.Debtors.Select(d => d.SubscriberId));
        Assert.All(debts.Debtors, d => Assert.Equal(debtOf[d.SubscriberId], d.Debt));
        foreach (var house in subscribers.GroupBy(s => s.HouseId))
            Assert.Equal(house.Sum(s => debtOf[s.Id]), totals[house.Key]);
    }

    [Fact]
    public async Task Accounting_SameAsOverAllPayments()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("admin");

        var report = (await client.GetFromJsonAsync<AccountingReport>("/api/reports/accounting?year=2026&month=8", Json))!;

        var all = await app.WithDbAsync(db => db.Payments.ToListAsync());
        Assert.NotEmpty(report.Shipment);
        Assert.NotEmpty(report.Receipts);
        Assert.Equal(AccountingMonth.Shipment(all, 2026, 8), report.Shipment);
        Assert.Equal(AccountingMonth.Receipts(all, 2026, 8), report.Receipts);
    }

    [Fact]
    public async Task Snapshot_DoesNotLeakUsers()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("admin");

        var body = await client.GetStringAsync("/api/desktop/snapshot");

        Assert.DoesNotContain("passwordHash", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pbkdf2", body);
    }

    [Fact]
    public async Task Passport_SavedByChiefEngineerOnly()
    {
        await using var app = new AversApp();
        var request = new HousePassportRequest("Антенна ДМВ", "РК-75", "Terra HA-126", "БП 12 В", "у старшего по дому", "");

        var dispatcher = await (await app.LoginAsync("sokolova")).PutAsJsonAsync("/api/houses/1/passport", request);
        var engineer = await (await app.LoginAsync("engineer")).PutAsJsonAsync("/api/houses/1/passport", request);

        Assert.Equal(HttpStatusCode.Forbidden, dispatcher.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, engineer.StatusCode);
        var amplifiers = await app.WithDbAsync(db => db.Houses.Where(h => h.Id == 1).Select(h => h.Amplifiers).SingleAsync());
        Assert.Equal("Terra HA-126", amplifiers);
    }

    [Fact]
    public async Task Passport_SavesOpenFaultAndOrganization()
    {
        await using var app = new AversApp();
        var engineer = await app.LoginAsync("engineer");
        var request = new HousePassportRequest("Антенна ДМВ", "", "", "", "", "",
            "Нет сигнала на стояке 3", "нет ключа от техэтажа", new DateOnly(2026, 9, 5),
            new HouseOrganizationRequest("ООО «Жилсервис-Центр»", "Филиал Советский", "ул. Дианова, 7", "40-55-52", "Кузнецов А.В.", "Сидорова Е.Н."));

        var saved = await engineer.PutAsJsonAsync("/api/houses/1/passport", request);
        var noName = await engineer.PutAsJsonAsync("/api/houses/1/passport", request with { Organization = request.Organization! with { Name = " " } });

        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, noName.StatusCode);
        var house = await app.WithDbAsync(db => db.Houses.Include(h => h.Organization).SingleAsync(h => h.Id == 1));
        Assert.Equal(("Нет сигнала на стояке 3", "нет ключа от техэтажа", new DateOnly(2026, 9, 5)), (house.OpenFault, house.OpenFaultReason, house.OpenFaultPlannedFix));
        Assert.Equal("40-55-52", house.Organization!.Phones);
    }
}
