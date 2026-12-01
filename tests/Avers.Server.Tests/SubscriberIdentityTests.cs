using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;

namespace Avers.Server.Tests;

public class SubscriberIdentityTests
{
    private static object Request(string account = "NEW-1932068", string lastName = "Смирнова") => new
    {
        contractNumber = "ТО-2014/1932068",
        identity = new
        {
            lastName,
            firstName = "Анна",
            patronymic = "Олеговна",
            phone = "+7 900 123-45-67",
            account,
            pzhreuIndex = "0402",
            pzhreuAccount = "0402-900001",
            oekAccount = "83072480001"
        }
    };

    [Fact]
    public async Task UpdateIdentity_PersistsAndAudits_WithoutChangingHistory()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("orlov");
        var before = await app.WithDbAsync(db => db.Payments.CountAsync(p => p.SubscriberId == 1));

        var response = await client.PutAsJsonAsync("/api/subscribers/1/contract", Request());

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var saved = await app.WithDbAsync(db => db.Subscribers.SingleAsync(s => s.Id == 1));
        Assert.Equal(("Смирнова", "Анна", "Олеговна", "+7 900 123-45-67", "NEW-1932068", "0402", "0402-900001", "83072480001"),
            (saved.LastName, saved.FirstName, saved.Patronymic, saved.Phone, saved.Account, saved.PzhreuIndex, saved.PzhreuAccount, saved.OekAccount));
        Assert.Equal(before, await app.WithDbAsync(db => db.Payments.CountAsync(p => p.SubscriberId == 1)));
        Assert.True(await app.WithDbAsync(db => db.ChangeLog.AnyAsync(e => e.Changes.Contains("Смирнова") && e.Changes.Contains("NEW-1932068"))));
    }

    [Theory]
    [InlineData("180090", "Смирнова")]
    [InlineData("NEW-1932068", "")]
    public async Task UpdateIdentity_InvalidDataDoesNotPartiallySave(string account, string lastName)
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("admin");
        var response = await client.PutAsJsonAsync("/api/subscribers/1/contract", Request(account, lastName));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("1932068", await app.WithDbAsync(db => db.Subscribers.Where(s => s.Id == 1).Select(s => s.Account).SingleAsync()));
    }

    [Fact]
    public async Task UpdateIdentity_LawyerCannotChangeSubscriber()
    {
        await using var app = new AversApp();
        var client = await app.LoginAsync("lawyer");
        var response = await client.PutAsJsonAsync("/api/subscribers/1/contract", Request());
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
