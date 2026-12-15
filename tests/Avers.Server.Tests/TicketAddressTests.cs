using System.Net;
using System.Net.Http.Json;
using Avers.Contracts;
using Avers.Domain;

namespace Avers.Server.Tests;

public class TicketAddressTests
{
    [Fact]
    public async Task OwnTicket_CorrectsAddressAndPhone_WithoutKeepingTheOldSubscriber()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("sokolova");
        var addresses = await app.WithDbAsync(db =>
        {
            var subscriber = db.Subscribers.First();
            return Task.FromResult((subscriber.Id, subscriber.HouseId, Other: db.Houses.First(h => h.Id != subscriber.HouseId).Id));
        });
        var created = (await (await client.PostAsJsonAsync("/api/tickets",
            new CreateTicketRequest(addresses.HouseId, "Нет сигнала", SubscriberId: addresses.Id)))
            .Content.ReadFromJsonAsync<TicketDto>())!;

        var response = await client.PutAsJsonAsync($"/api/tickets/{created.Id}",
            new { revision = created.Revision, houseId = addresses.Other, section = " 3 ", apartment = " 777 ", phone = " 8-900-123-45-67 " });
        response.EnsureSuccessStatusCode();
        var saved = (await response.Content.ReadFromJsonAsync<TicketDto>())!;
        Assert.Equal(addresses.Other, saved.HouseId);
        Assert.Equal(("3", "777", "8-900-123-45-67"), (saved.Section, saved.Apartment, saved.Phone));
        Assert.Null(saved.SubscriberId);
        Assert.Equal("", saved.Account);
        Assert.True(await app.WithDbAsync(db => Task.FromResult(db.ChangeLog.Any(e => e.Action == "Заявка АДС"
            && e.Changes.Contains("Телефон") && e.Changes.Contains("Дом") && e.Changes.Contains("Квартира")))));
    }

    [Fact]
    public async Task BadAddressOrPhone_DoesNotPartiallyChangeTicket()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("sokolova");
        var original = (await client.GetFromJsonAsync<List<TicketDto>>("/api/tickets"))!.First(t => t.CanEdit);
        foreach (var values in new object[] {
            new { revision = original.Revision, houseId = int.MaxValue, phone = "new" },
            new { revision = original.Revision, section = new string('a', 9), phone = "new" },
            new { revision = original.Revision, apartment = new string('a', 17), phone = "new" },
            new { revision = original.Revision, phone = new string('1', 41) } })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"/api/tickets/{original.Id}", values)).StatusCode);
            var saved = (await client.GetFromJsonAsync<TicketDto>($"/api/tickets/{original.Id}"))!;
            Assert.Equal((original.HouseId, original.Section, original.Apartment, original.Phone),
                (saved.HouseId, saved.Section, saved.Apartment, saved.Phone));
        }
    }

    [Fact]
    public async Task Dispatcher_CannotCorrectForeignTicketAddress()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("sokolova");
        var foreign = (await client.GetFromJsonAsync<List<TicketDto>>("/api/tickets"))!.First(t => !t.CanEdit);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PutAsJsonAsync($"/api/tickets/{foreign.Id}", new { revision = foreign.Revision, phone = "8-900-123-45-67", apartment = "8" })).StatusCode);
    }
}
