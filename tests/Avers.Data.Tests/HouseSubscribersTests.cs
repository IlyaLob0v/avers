using Avers.Domain;

namespace Avers.Data.Tests;

public class HouseSubscribersTests
{
    [Fact]
    public async Task Load_ReadsHistoryOnlyForSelectedAccount()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        var house = new House { Street = new Street { Name = "Учебная" }, Number = "1" };
        foreach (var account in new[] { DemoSeeder.StartAccount, "other" })
        {
            var subscriber = new Subscriber { House = house, Account = account };
            for (var year = 1998; year <= 2026; year++)
                subscriber.Payments.Add(new YearPayment { Year = year, Month = 1, Tariff = 150 });
            subscriber.Receipts.Add(new UnifiedReceipt { Moment = new DateOnly(2026, 1, 1), Paid = 150 });
            db.Subscribers.Add(subscriber);
        }
        db.SaveChanges();

        var loaded = await HouseSubscribers.LoadAsync(db, house.Id);

        Assert.Equal(2, loaded.Subscribers.Count);
        var one = await HouseSubscribers.LoadAsync(db, house.Id, loaded.Subscribers[0].Id, includeSettings: true, selectedOnly: true);
        Assert.True(one.SelectedOnly);
        Assert.Equal(loaded.Subscribers[0].Id, Assert.Single(one.Subscribers).Id);
        Assert.NotNull(one.PaymentConfirmFrom);
        Assert.Equal(loaded.Payments.Count, one.Payments.Count);
        var wrongHouse = await HouseSubscribers.LoadAsync(db, -1, loaded.Subscribers[0].Id, selectedOnly: true);
        Assert.Empty(wrongHouse.Subscribers);
        Assert.Empty(wrongHouse.Payments);
        Assert.Empty((await HouseSubscribers.LoadAsync(db, house.Id, selectedOnly: true)).Subscribers);
        Assert.Equal(29, loaded.Payments.Count);
        var selected = loaded.Subscribers.Single(s => s.Account == DemoSeeder.StartAccount);
        Assert.All(loaded.Payments, p => Assert.Equal(selected.Id, p.SubscriberId));
        Assert.Equal(selected.Id, Assert.Single(loaded.Receipts).SubscriberId);
        var other = loaded.Subscribers.Single(s => s.Account == "other");
        var changed = await HouseSubscribers.LoadAsync(db, house.Id, other.Id);
        Assert.All(changed.Payments, p => Assert.Equal(other.Id, p.SubscriberId));
        Assert.Empty((await HouseSubscribers.LoadAsync(db, house.Id, int.MaxValue)).Payments);
    }
}
