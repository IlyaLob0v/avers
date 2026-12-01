using System.Net.Http.Json;
using Avers.Contracts;
using Avers.Domain;

namespace Avers.Server.Tests;

public class MobileIntercomTicketTests
{
    [Fact]
    public async Task Reader_IncludesOnlyOpenIntercomTicketsOfChosenHouse()
    {
        await using var app = new AversApp();
        var house = await app.WithDbAsync(db =>
        {
            var ids = db.Houses.OrderBy(h => h.Id).Take(2).Select(h => h.Id).ToList();
            db.IntercomTickets.RemoveRange(db.IntercomTickets);
            db.Tickets.RemoveRange(db.Tickets);
            db.IntercomTickets.AddRange(
                new IntercomTicket { HouseId = ids[0], Date = new(2026, 8, 31), Entrance = 4, Fault = "Не открывается дверь", Mechanic = "Петров" },
                new IntercomTicket { HouseId = ids[0], Date = new(2026, 8, 31), Entrance = 5, Fault = "Выполнено", Done = true },
                new IntercomTicket { HouseId = ids[1], Date = new(2026, 8, 31), Entrance = 6, Fault = "Другой дом" });
            db.SaveChanges();
            return Task.FromResult(ids[0]);
        });
        var reader = await app.LoginAsync("novikov");
        var list = (await reader.GetFromJsonAsync<MobileTicketListDto>($"/api/mobile/houses/{house}/tickets"))!;
        Assert.Equal(1, list.Total);
        var ticket = Assert.Single(list.Items);
        Assert.Equal(("4", "Не открывается дверь", "Петров"), (ticket.Section, ticket.Fault, ticket.Mechanic));
        Assert.Contains("Домофон", ticket.KindTitle, StringComparison.OrdinalIgnoreCase);
    }
}
