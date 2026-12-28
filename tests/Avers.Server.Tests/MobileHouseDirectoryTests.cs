using System.Net;
using System.Net.Http.Json;
using Avers.Contracts;
using Avers.Domain;

namespace Avers.Server.Tests;

public class MobileHouseDirectoryTests
{
    private sealed record Page(int Total, List<HouseDto> Houses);

    [Fact]
    public async Task Directory_PagesInNaturalOrderAndSearchesBeyondFirstPage()
    {
        await using var app = new AversApp();
        using var client = await app.LoginAsync("novikov");
        await app.WithDbAsync(async db =>
        {
            foreach (var name in new[] { "Тестовая Ёлка А", "Тестовая Ёлка Б" })
            {
                var street = new Street { Name = name };
                for (var n = 1; n <= 76; n++)
                    db.Houses.Add(new House { Street = street, Number = n.ToString() });
            }
            return await db.SaveChangesAsync();
        });

        const string url = "/api/mobile/house-directory?q=елка";
        var first = (await client.GetFromJsonAsync<Page>(url))!;
        var next = (await client.GetFromJsonAsync<Page>(url + "&offset=50"))!;
        Assert.Equal(152, first.Total);
        Assert.Equal(50, first.Houses.Count);
        Assert.Equal("ул. Тестовая Ёлка А, д. 2", first.Houses[1].Address);
        Assert.Equal("ул. Тестовая Ёлка А, д. 51", next.Houses[0].Address);
        Assert.Equal("ул. Тестовая Ёлка Б, д. 1", next.Houses[26].Address);
        var filtered = (await client.GetFromJsonAsync<Page>("/api/mobile/house-directory?q=76%20ЕЛКА%20б"))!;
        Assert.Equal("ул. Тестовая Ёлка Б, д. 76", Assert.Single(filtered.Houses).Address);
        using var lawyer = await app.LoginAsync("lawyer");
        Assert.Equal(HttpStatusCode.Forbidden, (await lawyer.GetAsync(url)).StatusCode);
    }
}
