using Avers.Domain;
using Microsoft.EntityFrameworkCore;

namespace Avers.Data.Tests;

public class CourtCasesTests
{
    [Fact]
    public void ExistingSqlite_AddsCourtRevisionWithoutLosingHistory()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        var subscriber = new Subscriber { House = new House { Street = new Street { Name = "Тестовая" }, Number = "1" }, Account = "100" };
        db.Subscribers.Add(subscriber);
        db.SaveChanges();
        Assert.Null(CourtCases.Save(db, subscriber.Id, Draft(), "Юрист", At));
        db.ChangeTracker.Clear();
        db.Database.ExecuteSqlRaw("ALTER TABLE \"CourtCases\" DROP COLUMN \"Revision\"");

        SqliteSchema.EnsureRevisions(db);
        SqliteSchema.EnsureRevisions(db);

        Assert.Equal("2-1/2026", db.CourtCases.Single().OrderNumber);
        Assert.Equal(0, db.CourtCases.Single().Revision);
    }

    [Fact]
    public void Save_StaleCourtCase_DoesNotOverwriteColleague()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        var subscriber = new Subscriber { House = new House { Street = new Street { Name = "Тестовая" }, Number = "1" }, Account = "100" };
        db.Subscribers.Add(subscriber);
        db.SaveChanges();
        Assert.Null(CourtCases.Save(db, subscriber.Id, Draft(), "Первый", At));
        var id = db.CourtCases.Single().Id;
        var first = Draft(id);
        first.Notes = "Изменения первого";
        Assert.Null(CourtCases.Save(db, subscriber.Id, first, "Первый", At));
        using var secondDb = database.CreateContext();
        var stale = Draft(id);
        stale.Notes = "Устаревшие изменения второго";

        Assert.Throws<Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException>(() =>
            CourtCases.Save(secondDb, subscriber.Id, stale, "Второй", At));
        Assert.Equal("Изменения первого", db.CourtCases.Single().Notes);
        Assert.Equal(2, db.ChangeLog.Count());
    }

    private static readonly DateOnly Today = new(2026, 10, 21);
    private static readonly DateTimeOffset At = new(2026, 10, 21, 10, 0, 0, TimeSpan.Zero);

    private static CourtCase Draft(int id = 0, string order = "2-1/2026") =>
        new() { Id = id, OrderNumber = order, OrderDate = new DateOnly(2026, 10, 1), Court = "с/у № 47", Amount = 475, Status = "Подано" };

    [Fact]
    public void Save_AddsThenEdits_DebtorsShowLatestCase()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        var s = new Subscriber { House = new House { Street = new Street { Name = "Братская" }, Number = "10" }, Account = "1", LastName = "Смирнов" };
        s.Payments.Add(new YearPayment { Year = 2026, Month = 1, Tariff = 500 });
        db.Subscribers.Add(s);
        db.SaveChanges();

        Assert.Null(CourtCases.Save(db, s.Id, Draft(), "Юрист", At));
        Assert.Null(CourtCases.Save(db, s.Id, Draft(order: "2-2/2026"), "Юрист", At));
        var latest = db.CourtCases.OrderBy(c => c.Id).Last().Id;

        var edited = Draft(latest, "2-2/2026");
        edited.Status = "Выдан";
        Assert.Null(CourtCases.Save(db, s.Id, edited, "Юрист", At));

        Assert.Equal("Выдан", Debts.Load(db, Today).Debtors.Single().Case!.Status);
        Assert.Equal(["Новое судебное дело", "Новое судебное дело", "Судебное дело"], db.ChangeLog.OrderBy(e => e.Id).Select(e => e.Action));
    }

    [Fact]
    public void Save_KeepsDutyWritAndReceipts_InJournal()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        var s = new Subscriber { House = new House { Street = new Street { Name = "Братская" }, Number = "10" }, Account = "1", LastName = "Смирнов" };
        db.Subscribers.Add(s);
        db.SaveChanges();
        Assert.Null(CourtCases.Save(db, s.Id, Draft(), "Юрист", At));
        var draft = Draft(db.CourtCases.Single().Id);
        draft.StateDuty = 200;
        draft.WritSentTo = " ОСП ";
        draft.WritSentDate = new DateOnly(2026, 10, 15);
        draft.Receipts = "901,58-28.11.24 + 214,93-24.12.24";
        draft.Notes = "ПОЛНАЯ ОПЛАТА";

        Assert.Null(CourtCases.Save(db, s.Id, draft, "Юрист", At));

        var c = db.CourtCases.Single();
        Assert.Equal((200m, "ОСП", new DateOnly(2026, 10, 15), "901,58-28.11.24 + 214,93-24.12.24", "ПОЛНАЯ ОПЛАТА"),
            (c.StateDuty, c.WritSentTo, c.WritSentDate, c.Receipts, c.Notes));
        var journal = db.ChangeLog.OrderBy(e => e.Id).Last().Changes;
        Assert.Contains("Госпошлина", journal);
        Assert.Contains("Лист направлен", journal);
        Assert.Contains("Поступления", journal);
    }

    [Fact]
    public void Save_RejectsNegativeDuty()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        var s = new Subscriber { House = new House { Street = new Street { Name = "Братская" }, Number = "10" }, Account = "1", LastName = "Смирнов" };
        db.Subscribers.Add(s);
        db.SaveChanges();
        var draft = Draft();
        draft.StateDuty = -1;

        Assert.Equal("Сумма и госпошлина — не меньше нуля, не больше двух знаков после запятой.", CourtCases.Save(db, s.Id, draft, "Юрист", At));
    }

    [Fact]
    public void Debtors_ShowLimitationOfOldestUnpaidMonth()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        var s = new Subscriber { House = new House { Street = new Street { Name = "Братская" }, Number = "10" }, Account = "1", LastName = "Смирнов" };
        s.Payments.Add(new YearPayment { Year = 2023, Month = 9, Tariff = 150, Amount = 150 });
        s.Payments.Add(new YearPayment { Year = 2023, Month = 10, Tariff = 150 });
        s.Payments.Add(new YearPayment { Year = 2023, Month = 11, Tariff = 150 });
        db.Subscribers.Add(s);
        db.SaveChanges();

        var d = Debts.Load(db, Today).Debtors.Single();

        Assert.Equal(new DateOnly(2023, 10, 1), d.OldestUnpaid);
        Assert.Equal(new DateOnly(2026, 11, 10), d.LimitationEnds);
    }

    [Fact]
    public void Save_RejectsEmptyNumbersAndForeignCase()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        var house = new House { Street = new Street { Name = "Братская" }, Number = "10" };
        var a = new Subscriber { House = house, Account = "1", LastName = "А" };
        var b = new Subscriber { House = house, Account = "2", LastName = "Б" };
        db.Subscribers.AddRange(a, b);
        db.SaveChanges();
        Assert.Null(CourtCases.Save(db, a.Id, Draft(), "Юрист", At));
        var id = db.CourtCases.Single().Id;

        Assert.Equal("Укажите номер судебного приказа.",
            CourtCases.Save(db, a.Id, new CourtCase { OrderDate = Today }, "Юрист", At));
        Assert.Equal("Дело не найдено.", CourtCases.Save(db, b.Id, Draft(id), "Юрист", At));
    }
}
