using System.Net;
using System.Net.Http.Json;
using Avers.Contracts;
using Avers.Data;
using Avers.Domain;
using Microsoft.EntityFrameworkCore;

namespace Avers.Server.Tests;

public class CourtCaseHistoryTests
{
    [Fact]
    public async Task HouseDirectoryDoesNotIncludeCourtFiles_AndDebtsRespectLegalRole()
    {
        await using var app = new AversApp();
        using var dispatcher = await app.LoginAsync("sokolova");
        using var lawyer = await app.LoginAsync("lawyer");
        var file = await app.WithDbAsync(db => db.CourtCases.OrderBy(c => c.Id).FirstAsync());
        var houseId = await app.WithDbAsync(db => db.Subscribers.Where(s => s.Id == file.SubscriberId).Select(s => s.HouseId).SingleAsync());
        var directory = await dispatcher.GetStringAsync($"/api/houses/{houseId}/subscribers?subscriberId={file.SubscriberId}");
        Assert.DoesNotContain(file.OrderNumber, directory);
        var history = $"/api/subscribers/{file.SubscriberId}/court-cases";
        Assert.Equal(HttpStatusCode.Forbidden, (await dispatcher.GetAsync(history)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await dispatcher.GetAsync("/api/debts?courtHistory=true")).StatusCode);
        Assert.NotEmpty((await lawyer.GetFromJsonAsync<List<CourtCase>>(history))!);
        Assert.Equal(HttpStatusCode.OK, (await lawyer.GetAsync("/api/debts?courtHistory=true")).StatusCode);
    }

    [Fact]
    public async Task History_ReaderCannotReadCourtCases()
    {
        await using var app = new AversApp();
        var reader = await app.LoginAsync("novikov");
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync("/api/subscribers/3/court-cases")).StatusCode);
    }

    [Fact]
    public async Task History_KeepsPaidSubscriberAndAllCases_WithoutChangingOrdinaryDebtors()
    {
        await using var app = new AversApp();
        var lawyer = await app.LoginAsync("lawyer");
        await app.WithDbAsync(async db =>
        {
            var subscriber = await db.Subscribers.SingleAsync(s => s.Id == 3);
            subscriber.LastPaymentDate = new DateOnly(2026, 8, 1);
            foreach (var payment in await db.Payments.Where(p => p.SubscriberId == 3).ToListAsync()) payment.Amount = payment.Tariff;
            db.CourtCases.AddRange(
                new CourtCase { SubscriberId = 3, OrderNumber = "Первое", OrderDate = new(2025, 1, 1) },
                new CourtCase { SubscriberId = 3, OrderNumber = "Второе", OrderDate = new(2026, 1, 1) });
            await db.SaveChangesAsync();
            return true;
        });

        var ordinary = await lawyer.GetFromJsonAsync<Debts>("/api/debts");
        var history = await lawyer.GetFromJsonAsync<Debts>("/api/debts?courtHistory=true");
        Assert.DoesNotContain(ordinary!.Debtors, d => d.SubscriberId == 3);
        Assert.Contains(history!.Debtors, d => d.SubscriberId == 3);
        var cases = await lawyer.GetFromJsonAsync<List<CourtCase>>("/api/subscribers/3/court-cases");
        Assert.Equal(["Второе", "Первое"], cases!.Select(c => c.OrderNumber));
    }

    [Fact]
    public async Task Save_StaleRevision_ReturnsConflict_AndDoesNotWriteAuditEntry()
    {
        await using var app = new AversApp();
        var lawyer = await app.LoginAsync("lawyer");
        var request = new CourtCaseRequest("2-90", new(2026, 1, 1), "Суд", 100, "Начато", 0, "", null, "", "");
        (await lawyer.PostAsJsonAsync("/api/subscribers/3/court-cases", request)).EnsureSuccessStatusCode();
        var id = await app.WithDbAsync(db => db.CourtCases.Where(c => c.SubscriberId == 3).Select(c => c.Id).SingleAsync());
        (await lawyer.PutAsJsonAsync($"/api/subscribers/3/court-cases/{id}", request with { Notes = "Первый" })).EnsureSuccessStatusCode();
        var count = await app.WithDbAsync(db => db.ChangeLog.CountAsync());

        var stale = await lawyer.PutAsJsonAsync($"/api/subscribers/3/court-cases/{id}", request with { Notes = "Второй" });

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("Первый", await app.WithDbAsync(db => db.CourtCases.Where(c => c.Id == id).Select(c => c.Notes).SingleAsync()));
        Assert.Equal(count, await app.WithDbAsync(db => db.ChangeLog.CountAsync()));
    }
}
