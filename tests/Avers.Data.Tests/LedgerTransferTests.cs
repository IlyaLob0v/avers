using Avers.Data.Ledger;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Avers.Data.Tests;

public sealed class LedgerTransferTests
{
    private sealed class LedgerPostgresFactAttribute : FactAttribute
    {
        public LedgerPostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AVERS_TEST_POSTGRES")))
                Skip = "Нужен изолированный AVERS_TEST_POSTGRES с правом создания тестовой БД.";
        }
    }

    [LedgerPostgresFact]
    public async Task CopiesJackDetailOnce_SeparatesOpeningAndLocksCompetingAllocation()
    {
        var name = $"avers_ledger_{Guid.NewGuid():N}";
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("AVERS_TEST_POSTGRES"))
        { Database = name, Pooling = false };
        var connection = settings.ConnectionString;
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "Avers.sln"))) root = root.Parent;
        async Task Sql(string sql)
        {
            await using var cn = new NpgsqlConnection(connection);
            await cn.OpenAsync();
            await using var command = new NpgsqlCommand(sql, cn);
            await command.ExecuteNonQueryAsync();
        }
        Task Script(string file) => Sql(File.ReadAllText(Path.Combine(root.FullName, "db", "migration", file)));
        LedgerDbContext Ledger() => new(new DbContextOptionsBuilder<LedgerDbContext>().UseNpgsql(connection).Options);
        try
        {
            await using var source = new AversDbContext(new DbContextOptionsBuilder<AversDbContext>().UseNpgsql(connection).Options);
            await source.Database.MigrateAsync();
            await Script("transfer/test/legacy-sample.sql");
            await Sql("""
                insert into legacy.abn_pay (payid,paytypeid,physicalpersonid,payfordate,paydate,summpay,username,conntypeid)
                values (999,1,1001,'1993-03-01','1993-03-11',27000,'test',1),
                       (1000,1,1002,'2026-01-01','2026-02-02',25.25,'test',1);
                """);
            await Script("transfer/transfer.sql");
            await Script("ledger/01-schema.sql");
            await Script("ledger/02-scope.sql");
            await Sql("""
                insert into ledger.scope values
                (1001,'a','O','1','TV','source',null,null,null),
                (1002,'b','O','2','TV','approved','2026-02-01',15,4),
                (1003,'c','O','3','TV','source',null,null,null);
                update public."Payments" set "Amount"=151 where "SubscriberId"=1001 and "Month"=1;
                """);
            var error = await Assert.ThrowsAsync<PostgresException>(() => Script("ledger/03-shadow.sql"));
            Assert.Contains("ledger.exceptions", error.MessageText);
            await Sql("""update public."Payments" set "Amount"=150 where "SubscriberId"=1001 and "Month"=1""");
            Assert.Equal(2L, await source.Database.SqlQueryRaw<long>("""select operations as "Value" from ledger.historical_review where subscriber_id=1001""").SingleAsync());
            Assert.Equal(42000m, await source.Database.SqlQueryRaw<decimal>("""select original_total as "Value" from ledger.historical_review where subscriber_id=1001""").SingleAsync());
            await Assert.ThrowsAsync<PostgresException>(() => Script("ledger/03-shadow.sql"));
            await Sql("""
                update ledger.scope set cutover='1998-01-01', debt=7, advance=3, basis='Акт 1' where subscriber_id=1001;
                insert into ledger.historical_approval values (1001,2,42000.01,'1998-01-01',7,3,'Акт 1','Бухгалтер');
                """);
            await Assert.ThrowsAsync<PostgresException>(() => Script("ledger/03-shadow.sql"));
            await Sql("""
                update ledger.historical_approval set original_total=42000;
                insert into public."Payments" ("SubscriberId","Year","Month","Tariff","Amount","ImportedFromJack")
                values (1002,2025,12,100,1.01,false);
                """);
            // Оплата старого месяца могла поступить как до среза, так и после.
            var undated = await Assert.ThrowsAsync<PostgresException>(() => Script("ledger/03-shadow.sql"));
            Assert.Contains("ledger.exceptions", undated.MessageText);
            await Sql("""
                update public."Payments" set "PaidAt"='2026-02-01' where "SubscriberId"=1002 and "Year"=2025;
                """);
            await Script("ledger/03-shadow.sql");
            await Assert.ThrowsAsync<PostgresException>(() => Sql("delete from ledger.historical_approval"));
            await Assert.ThrowsAsync<PostgresException>(() => Script("ledger/03-shadow.sql"));
            await Assert.ThrowsAsync<PostgresException>(() => Sql("""delete from ledger."Events" """));
            await using var db = Ledger();
            var book = new LedgerBook(db);
            Assert.Equal(new Balance(1507, 3, 300, 0, 0, 0), book.Read("a"));
            // Из январских платежей зачисление до среза уже в остатках. Второе и оплата в день среза идут отдельно.
            Assert.Equal(new Balance(90, 30.26m, 26.26m, 0, 0, 0), book.Read("b"));
            Assert.Equal(new Balance(150, 20, 20, 0, 0, 0), book.Read("c"));
            Assert.Equal(4, db.Set<LedgerEvent>().Count(e => e.AccountId == "a" && e.Kind == LedgerKind.Payment));
            var charge = db.Set<LedgerEvent>().Single(e => e.AccountId == "c" && e.Kind == LedgerKind.Charge && e.Amount > 0);
            var results = await Task.WhenAll(Enumerable.Range(1, 2).Select(i => Task.Run(() =>
            {
                using var session = Ledger();
                try
                {
                    new LedgerBook(session).Record(1, new LedgerEvent("c", "try:" + i, LedgerKind.Allocate,
                        new DateOnly(2026, 4, 1), 20, "staff", "decision", Payment: "jack:pay:7", Charge: charge.Key));
                    return true;
                }
                catch (DbUpdateConcurrencyException) { return false; }
            })));
            Assert.Single(results, x => x);
            Assert.Equal(new Balance(130, 0, 20, 0, 0, 0), book.Read("c"));
        }
        finally
        {
            settings.Database = "postgres";
            await using var admin = new NpgsqlConnection(settings.ConnectionString);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"drop database if exists {name} with (force)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
