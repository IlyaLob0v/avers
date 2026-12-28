using System.Data.Common;
using Avers.Domain;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Avers.Data.Tests;

public class OekImportTests
{
    [Fact]
    public void MissingIdentifiers_AreAMismatchInsteadOfAnException()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        var result = OekImport.Apply(db, new(2026, 9, [new(null!, null!, "", "", 150, 150, null)]), "Тест", DateTimeOffset.UtcNow);
        Assert.Equal(0, result.Payments);
        Assert.Single(result.Mismatches);
    }

    [Fact]
    public void DuplicateOekAccount_IsReportedInsteadOfPayingAnArbitrarySubscriber()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        var house = new House { Street = new Street { Name = "Учебная" }, Number = "1" };
        foreach (var account in new[] { "a", "b" })
        {
            var s = new Subscriber { House = house, Account = account, OekAccount = "shared" };
            s.Payments.Add(new YearPayment { Year = 2026, Month = 9, Tariff = 150 });
            db.Subscribers.Add(s);
        }
        db.SaveChanges();
        var result = OekImport.Apply(db, new(2026, 9, [new("shared", "", "", "", 150, 150, null)]), "Тест", DateTimeOffset.UtcNow);
        Assert.Equal(0, result.Payments);
        Assert.Contains("нескольких", Assert.Single(result.Mismatches).Problem);
        var negative = OekImport.Apply(db, new(2026, 9, [new("shared", "a", "", "", 150, -10, null)]), "Тест", DateTimeOffset.UtcNow);
        Assert.Equal(0, negative.Payments);
        Assert.Contains("отрицательная", Assert.Single(negative.Mismatches).Problem);
        var fractional = OekImport.Apply(db, new(2026, 9, [new("shared", "a", "", "", 150, 150.001m, null)]), "Тест", DateTimeOffset.UtcNow);
        Assert.Equal(0, fractional.Payments);
        Assert.Single(fractional.Mismatches);
        var valid = OekImport.Apply(db, new(2026, 9, [new("shared", "a", "", "", 150, 150, new DateOnly(2026, 9, 7))]), "Тест", DateTimeOffset.UtcNow);
        Assert.Equal(1, valid.Payments);
    }

    private static readonly DateTimeOffset At = new(2026, 9, 20, 10, 0, 0, TimeSpan.Zero);

    /// <summary>Три квартиры с августом 2026 по 150 ₽; у второй август уже оплачен в кассе.</summary>
    private static void Seed(AversDbContext db)
    {
        var house = new House { Street = new Street { Name = "Мира" }, Number = "100Б" };
        foreach (var account in new[] { "1", "2", "3" })
        {
            var s = new Subscriber { House = house, Account = account, InnerCode = account, LastName = "Абонент" + account };
            s.Payments.Add(new YearPayment { Year = 2026, Month = 8, Tariff = 150, Amount = account == "2" ? 150 : null, Source = account == "2" ? "Касса" : null });
            db.Subscribers.Add(s);
        }
        db.SaveChanges();
    }

    private static OekImportRequest August(params OekRow[] rows) => new(2026, 8, [.. rows]);

    [Fact]
    public void RejectedRows_CannotCreateOrReplaceALink()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        Seed(db);
        db.Subscribers.Single(s => s.Account == "1").OekAccount = "known";
        db.SaveChanges();
        foreach (var row in new OekRow[]
        {
            new("known", "3", "", "", 150, 150, null),
            new("known", "unknown", "", "", 150, 150, null),
            new("other", "1", "", "", 150, 150, null),
            new("other", "3", "", "", 150, -10, null),
            new("other", "3", "", "", 130, 150, null),
            new("other", "2", "", "", 150, 150, null)
        })
        {
            var result = OekImport.Apply(db, August(row), "Тест", At);
            Assert.Equal(0, result.Payments);
            Assert.Single(result.Mismatches);
        }
        var collision = OekImport.Apply(db, August(new OekRow("new", "2", "", "", 150, 150, null),
            new OekRow("new", "3", "", "", 150, 150, null)), "Тест", At);
        Assert.Equal(2, collision.Mismatches.Count);
        using var check = database.CreateContext();
        Assert.Equal(["known", "", ""], check.Subscribers.OrderBy(s => s.Account).Select(s => s.OekAccount).ToArray());
        Assert.DoesNotContain(check.Payments, p => p.Source == OekImport.Source);
    }

    [Fact]
    public void MissingDate_DoesNotInventPaymentOrBindAccount()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        Seed(db);
        var date = new DateOnly(2026, 9, 7);
        var batch = August(new OekRow("x", "1", "", "", 150, 150, null),
            new OekRow("y", "3", "", "", 150, 150, date));
        var result = OekImport.Apply(db, batch, "Тест", At);
        Assert.Equal(1, result.Payments);
        Assert.Contains("DATE_PAY", Assert.Single(result.Mismatches).Problem);
        Assert.Equal(0, OekImport.Apply(db, batch, "Тест", At).Payments);
        using var check = database.CreateContext();
        Assert.Equal("", check.Subscribers.Single(s => s.Account == "1").OekAccount);
        Assert.Equal(date, check.Payments.Single(p => p.Source == OekImport.Source).PaidAt);
    }

    [Fact]
    public void ConcurrentBindingChange_DoesNotRedirectAPayment()
    {
        using var database = new SqliteDatabase();
        using (var seed = database.CreateContext()) Seed(seed);
        using var db = database.CreateContext(new BeforeWrite(() =>
        {
            using var other = database.CreateContext();
            other.Subscribers.Single(s => s.Account == "1").OekAccount = "confirmed";
            other.SaveChanges();
        }));
        var result = OekImport.Apply(db, August(new OekRow("old", "1", "", "", 150, 150, new DateOnly(2026, 8, 7))), "Тест", At);
        Assert.Equal(0, result.Payments);
        Assert.Single(result.Mismatches);
        using var check = database.CreateContext();
        Assert.Equal("confirmed", check.Subscribers.Single(s => s.Account == "1").OekAccount);
        Assert.DoesNotContain(check.Payments, p => p.Source == OekImport.Source);
    }

    [Fact]
    public void Payment_GoesToFileMonth_AndOekAccountIsRemembered()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        Seed(db);

        var result = OekImport.Apply(db, August(new OekRow("83072480817", "1", "МИРА 100Б", "40", 150, 150, new DateOnly(2026, 8, 14))), "Орлов", At);

        Assert.Equal((1, 1, 150m), (result.Matched, result.Payments, result.PaidTotal));
        Assert.Empty(result.Mismatches);
        var s = db.Subscribers.Single(x => x.Account == "1");
        Assert.Equal("83072480817", s.OekAccount);
        Assert.Equal(new DateOnly(2026, 8, 14), s.LastPaymentDate);
        var august = db.Payments.Single(p => p.SubscriberId == s.Id);
        Assert.Equal((150m, "ОЭК", new DateOnly(2026, 8, 14)), (august.Amount!.Value, august.Source!, august.PaidAt!.Value));
    }

    [Fact]
    public void SameFileTwice_LoadsOnce()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        Seed(db);
        var file = August(new OekRow("83072480817", "1", "", "", 150, 150, new DateOnly(2026, 8, 14)));

        OekImport.Apply(db, file, "Орлов", At);
        var again = OekImport.Apply(db, file, "Орлов", At);

        Assert.Equal((0, 1), (again.Payments, again.AlreadyLoaded));
        Assert.Equal(150m, db.Payments.Single(p => p.Subscriber.Account == "1").Amount);
    }

    [Fact]
    public void RepeatFile_DoesNotWriteOrLockSubscribers()
    {
        using var database = new SqliteDatabase();
        var file = August(new OekRow("83072480817", "1", "", "", 150, 150, new DateOnly(2026, 8, 14)));
        using (var initial = database.CreateContext())
        {
            Seed(initial);
            Assert.Equal(1, OekImport.Apply(initial, file, "Орлов", At).Payments);
        }
        var writes = new SubscriberWrites();
        using var repeat = database.CreateContext(writes);

        var result = OekImport.Apply(repeat, file, "Орлов", At);

        Assert.Equal((0, 1), (result.Payments, result.AlreadyLoaded));
        Assert.Equal(0, writes.Count);
    }

    private sealed class SubscriberWrites : DbCommandInterceptor
    {
        public int Count { get; private set; }

        private void Observe(DbCommand command)
        {
            if (command.CommandText.TrimStart().StartsWith("UPDATE \"Subscribers\"", StringComparison.Ordinal)) Count++;
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Observe(command);
            return result;
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Observe(command);
            return result;
        }
    }

    [Fact]
    public void WithoutOurAccount_FoundByOekAccount()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        Seed(db);
        OekImport.Apply(db, August(new OekRow("84132427744", "3", "", "", 150, 0, null)), "Орлов", At);

        var result = OekImport.Apply(db, August(new OekRow("84132427744", "", "", "", 150, 150, new DateOnly(2026, 8, 10))), "Орлов", At);

        Assert.Equal(1, result.Payments);
        Assert.Equal(150m, db.Payments.Single(p => p.Subscriber.Account == "3").Amount);
    }

    [Fact]
    public void Mismatches_AreListed_AndPaidMonthIsNotTouched()
    {
        using var database = new SqliteDatabase();
        using var db = database.CreateContext();
        Seed(db);

        var result = OekImport.Apply(db, August(
            new OekRow("1", "2", "", "", 150, 150, new DateOnly(2026, 8, 3)),
            new OekRow("2", "3", "", "", 300, 0, null),
            new OekRow("3", "999", "", "", 150, 150, null)), "Орлов", At);

        Assert.Equal(0, result.Payments);
        Assert.Collection(result.Mismatches,
            m => Assert.StartsWith("месяц уже оплачен в Аверсе", m.Problem),
            m => Assert.Equal(("начисление расходится", 150m), (m.Problem, m.AversTariff!.Value)),
            m => Assert.Equal("нет в Аверсе", m.Problem));
        var paid = db.Payments.Single(p => p.Subscriber.Account == "2");
        Assert.Equal("Касса", paid.Source);
        Assert.Single(db.ChangeLog);
    }

    [Fact]
    public void CashierPaysDuringImport_CashierPaymentIsKept()
    {
        using var database = new SqliteDatabase();
        using (var seed = database.CreateContext())
            Seed(seed);
        // Кассир вносит август квартиры 1 после того, как загрузка прочитала месяцы, но до её сохранения.
        var cashier = new BeforeWrite(() =>
        {
            using var other = database.CreateContext();
            var s = other.Subscribers.Single(x => x.Account == "1");
            var (_, error) = Payments.RecordAsync(other, s, 2026, 8, 150, new DateOnly(2026, 9, 20), "Касса", null, "Кассир", "Кассир", At).GetAwaiter().GetResult();
            Assert.Null(error);
        });
        using var db = database.CreateContext(cashier);

        var result = OekImport.Apply(db, August(new OekRow("83072480817", "1", "", "", 150, 150, new DateOnly(2026, 8, 14))), "Орлов", At);

        Assert.Equal(0, result.Payments);
        Assert.StartsWith("месяц уже оплачен в Аверсе", Assert.Single(result.Mismatches).Problem);
        using var check = database.CreateContext();
        var august = check.Payments.Single(p => p.Subscriber.Account == "1");
        Assert.Equal(("Касса", "Кассир", new DateOnly(2026, 9, 20)), (august.Source!, august.RecordedBy!, august.PaidAt!.Value));
    }

    /// <summary>Один раз выполняет действие перед первой транзакцией контекста — между чтением и записью.</summary>
    private sealed class BeforeWrite(Action action) : DbTransactionInterceptor
    {
        private Action? _action = action;

        public override InterceptionResult<DbTransaction> TransactionStarting(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
        {
            var run = _action;
            _action = null;
            run?.Invoke();
            return result;
        }
    }
}
