using Avers.Data.Ledger;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using static Avers.Data.Ledger.LedgerKind;

namespace Avers.Data.Tests;

public sealed class LedgerTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly LedgerDbContext _db;
    private readonly LedgerBook _book;
    private static readonly DateOnly Day = new(2026, 9, 1);

    public LedgerTests()
    {
        _connection.Open();
        _db = new LedgerDbContext(new DbContextOptionsBuilder<LedgerDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        _book = new LedgerBook(_db);
        _book.Open(new LedgerAccount { Id = "a", Organization = "O", SubscriberId = 12, Agreement = "1", Service = "TV" });
    }

    private static LedgerEvent Event(string key, LedgerKind kind, decimal amount) =>
        new("a", key, kind, Day, amount, "Оператор", "Основание", Period: Day, Channel: "Касса");

    [Fact]
    public void SplitPayments_ManualRefund_ReplayAndRollback()
    {
        var charge = Event("c", Charge, 150);
        var first = Event("p1", Payment, 100);
        var second = Event("p2", Payment, 80);
        var one = Event("a1", Allocate, 100) with { Charge = "c", Payment = "p1" };
        var two = Event("a2", Allocate, 50) with { Charge = "c", Payment = "p2" };
        Assert.Equal(1, _book.Record(0, charge, first, one));
        Assert.Equal(50, _book.Read("a").Debt);
        Assert.Equal(2, _book.Record(1, second, two));
        Assert.Equal(2, _book.Record(1, second, two));
        Assert.Equal(30, _book.Read("a").Advance);
        Assert.Throws<InvalidOperationException>(() => _book.Record(2, second with { Amount = 90 }));
        var release = Event("u", Unallocate, 20) with { Charge = "c", Payment = "p2" };
        var refund = Event("r", Refund, 50) with { Payment = "p2" };
        Assert.Throws<InvalidOperationException>(() => _book.Record(2, release, refund with { Amount = 51 }));
        Assert.Equal(30, _book.Read("a").Advance);
        Assert.Equal(3, _book.Record(2, release, refund));
        Assert.Equal(new Balance(20, 0, 180, 50, 0, 0), _book.Read("a"));
        Assert.Throws<DbUpdateConcurrencyException>(() => _book.Record(2, Event("late", Payment, 30)));
        Assert.Throws<InvalidOperationException>(() => _book.Record(3, release with { Key = "u2", Amount = 31 }));
    }

    [Fact]
    public void BankAndReceipt_AreNotNewReceipts()
    {
        var item = Event("s", Settlement, 150) with { Payment = "p", Receipt = "FN:FD:FP", Bank = "B", Fee = 6, Net = 144 };
        _book.Record(0, Event("p", Payment, 150));
        Assert.Throws<InvalidOperationException>(() => _book.Record(1, item with { Net = 145 }));
        _book.Record(1, item);
        Assert.Equal(new Balance(0, 150, 150, 0, 6, 144), _book.Read("a"));
        Assert.Empty(SettlementCheck.Compare(_db, "O", [new("FN:FD:FP", 150)], [new("B", 144)]));
        var gaps = SettlementCheck.Compare(_db, "O", [new("FN:FD:FP", 150)], [new("B", 145), new("X", 7)]);
        Assert.Equal(2, gaps.Count);
        Assert.Equal(144m, gaps.Single(x => x.Id == "B").Linked);
        Assert.Null(gaps.Single(x => x.Id == "X").Linked);
        Assert.Throws<InvalidOperationException>(() => _book.Record(2, item with { Key = "other" }));
    }

    [Fact]
    public void PricesUseHistoricalDate_CannotInsertOpeningOrSubKopeck()
    {
        _book.Record(0, Event("r24", Tariff, 110) with { Date = Day.AddYears(-2) },
            Event("r25", Tariff, 120) with { Date = Day.AddYears(-1) }, Event("r26", Tariff, 150));
        Assert.Null(_book.TariffAt("a", Day.AddYears(-3)));
        Assert.Equal(380m, Enumerable.Range(0, 3).Sum(i => _book.TariffAt("a", Day.AddYears(-i))));
        Assert.Throws<ArgumentException>(() => _book.Record(1, Event("o", OpeningDebt, 500)));
        Assert.Throws<ArgumentException>(() => _book.Record(1, Event("p", Payment, 1.005m)));
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}
