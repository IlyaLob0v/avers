using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;

namespace Avers.Server.Tests;

public class SubscriberCardConcurrencyTests
{
    [Fact]
    public async Task SecondEditorCannotReplaceFirstEditorsNote()
    {
        await using var app = new AversApp();
        var first = await app.LoginAsync("orlov");
        var second = await app.LoginAsync("admin");
        const string url = "/api/subscribers/1/contract";
        var initial = new { contractNumber = "123", notes = "Примечание первой смены", cardRevision = 0 };
        Assert.Equal(HttpStatusCode.NoContent, (await first.PutAsJsonAsync(url, initial)).StatusCode);
        var stale = await second.PutAsJsonAsync(url, initial with { notes = "Прежний текст" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(initial.notes, await app.WithDbAsync(db => db.Subscribers.Where(s => s.Id == 1).Select(s => s.Notes).SingleAsync()));
    }
}
