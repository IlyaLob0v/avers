using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avers.Data;
using Avers.Data.Finance;
using Avers.Domain;
using Avers.Server.Hosting;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;

namespace Avers.Server.Tests;

public class FinanceTests
{
    private const string Month = "/api/finance/periods/2026/9?organization=Test";
    private const string Upload = "/api/finance/batches/preview?organization=Test&year=2026&month=9&revision=";

    private static async Task<HttpClient> Login(AversApp app, string login, UserRole role)
    {
        var id = await app.WithDbAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.Login == login);
            user.Role = role;
            user.CanEditAccount = false;
            await db.SaveChangesAsync();
            return user.Id;
        });
        app.GrantFinance(id, "Test");
        return await app.LoginAsync(login);
    }

    private static ByteArrayContent Book(string amount = "150.00", string ls = "001")
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("01");
        string[] fields = ["ACCOUNT", "LS", "PERIOD", "DATE_PAY", "SUMMA_AN", "SUM_P_AN", "SUMMA_DMF", "SUM_P_DMF", "KVIT_ID", "TYPE_PL"];
        string[] values = ["0001", ls, "0826", "01.09.2026", amount, "0", "0", "0", "09", "Касса"];
        for (var index = 0; index < fields.Length; index++)
        {
            sheet.Cell(1, index + 1).Value = fields[index];
            sheet.Cell(2, index + 1).Value = values[index];
        }
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return new ByteArrayContent(stream.ToArray());
    }

    private static async Task<FinancePeriod> Period(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<FinancePeriod>())!;
    }

    [Fact]
    public async Task Reconciliation_IsScopedVersionedAndDoesNotPostPayments()
    {
        await using var app = new AversApp();
        using var accountant = await Login(app, "engineer", UserRole.Accountant);
        using var chief = await Login(app, "lawyer", UserRole.ChiefAccountant);
        using var admin = await app.LoginAsync("admin");
        using var ads = await app.LoginAsync("orlov");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(Month)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ads.PostAsync(Upload + 0, Book())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await chief.GetAsync(Month + "2")).StatusCode);
        var before = await app.WithDbAsync(db => db.Payments.CountAsync(p => p.Amount != null));
        var review = await Period(await accountant.PostAsync(Upload + 0, Book()));
        Assert.Equal(1, review.Revision);
        var path = $"/api/finance/snapshots/{review.Id}";
        var file = $"/api/finance/exports/{review.Id}";
        Assert.Equal(review.Id, (await Period(await chief.PostAsync(Upload + 1, Book()))).Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await chief.GetAsync(file)).StatusCode);
        var accept = new FinanceCommand(1, Guid.NewGuid(), "");
        var results = await Task.WhenAll(accountant.PostAsJsonAsync(path + "/accept", accept),
            chief.PostAsJsonAsync(path + "/accept", accept with { RequestId = Guid.NewGuid() }));
        Assert.Single(results, x => x.IsSuccessStatusCode);
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.Conflict);
        if (results[0].IsSuccessStatusCode)
            Assert.Equal(2, (await Period(await accountant.PostAsJsonAsync(path + "/accept", accept))).Revision);
        var close = new FinanceCommand(2, Guid.NewGuid(), "");
        Assert.Equal(HttpStatusCode.Forbidden, (await accountant.PostAsJsonAsync(path + "/close", close)).StatusCode);
        Assert.True((await Period(await chief.PostAsJsonAsync(path + "/close", close))).Closed);
        Assert.True((await Period(await chief.PostAsJsonAsync(path + "/release", new FinanceCommand(3, Guid.NewGuid(), "")))).Released);
        Assert.Equal(HttpStatusCode.Forbidden, (await accountant.GetAsync(file)).StatusCode);
        var data = await chief.GetByteArrayAsync(file);
        using var package = JsonDocument.Parse(data);
        Assert.Equal(150m, package.RootElement.GetProperty("total").GetDecimal());
        Assert.False(package.RootElement.GetProperty("postingAllowed").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await accountant.PostAsync(Upload + 4, Book("120"))).StatusCode);
        await Period(await chief.PostAsJsonAsync(path + "/reopen", new FinanceCommand(4, Guid.NewGuid(), "Уточнение")));
        var next = await Period(await accountant.PostAsync(Upload + 5, Book("120")));
        Assert.NotEqual(review.Id, next.Id);
        Assert.Equal(review.Id, next.Changes!.PreviousId);
        Assert.Equal(150m, Assert.Single(next.Changes.Removed).Total);
        Assert.Equal(120m, Assert.Single(next.Changes.Added).Total);
        Assert.False(next.Released);
        Assert.Equal(review.Hash, (await Period(await chief.GetAsync(path))).Hash);
        Assert.Equal(data, await chief.GetByteArrayAsync(file));
        Assert.Equal(before, await app.WithDbAsync(db => db.Payments.CountAsync(p => p.Amount != null)));
        await app.WithDbAsync(db => db.Users.Where(u => u.Login == "lawyer").ExecuteUpdateAsync(s => s.SetProperty(u => u.Role, UserRole.Reader)));
        Assert.Equal(HttpStatusCode.Forbidden, (await chief.GetAsync(file)).StatusCode);
    }

    [Fact]
    public async Task ErrorsBlockAcceptanceAndUnmatchedPaymentsRequireReason()
    {
        await using var app = new AversApp();
        using var client = await Login(app, "engineer", UserRole.Accountant);
        var bad = await Period(await client.PostAsync(Upload + 0, Book("x")));
        Assert.NotNull(bad.Rows.Single().Error);
        var response = await client.PostAsJsonAsync($"/api/finance/snapshots/{bad.Id}/accept", new FinanceCommand(1, Guid.NewGuid(), "тест"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var unmatched = await Period(await client.PostAsync(Upload + 1, Book(ls: "")));
        var url = $"/api/finance/snapshots/{unmatched.Id}/accept";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url, new FinanceCommand(2, Guid.NewGuid(), ""))).StatusCode);
        var check = new AgentCheck(10, 5, 2, -1, 136, "Проверка по отчёту");
        var wrong = new FinanceCommand(2, Guid.NewGuid(), "Без разнесения", check with { Reported = 136.01m });
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url, wrong)).StatusCode);
        var accepted = await Period(await client.PostAsJsonAsync(url, new FinanceCommand(2, Guid.NewGuid(), "Без разнесения", check)));
        Assert.Equal(check, accepted.Agent);
        Assert.Equal("Accepted", accepted.Status);
        Assert.Equal("", accepted.Rows.Single().Ls);
        Assert.Equal(150m, accepted.Rows.Single().Total);
    }

    [Fact]
    public async Task ProvisioningIsSeparateAndDisablingImmediatelyRevokesAccess()
    {
        await using var app = new AversApp();
        const string login = "finance-test";
        const string password = "test-only-accountant";
        Assert.Equal(0, await AdminCommands.CreateFinanceUserAsync(app.Services, login, "Accountant",
            "Бухгалтер", new StringReader(password)));
        var id = await app.WithDbAsync(async db =>
        {
            var user = await db.Users.AsNoTracking().SingleAsync(u => u.Login == login);
            Assert.False(user.CanEditAccount);
            user.Role = UserRole.Administrator;
            Assert.NotNull(UserAccounts.Save(db, user, password, -1, DateTimeOffset.UtcNow));
            return user.Id;
        });
        using var client = app.CreateClient();
        var auth = await client.PostAsJsonAsync("/api/auth/login", new { login, password });
        var token = (await auth.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        client.DefaultRequestHeaders.Add(Avers.Contracts.DesktopClient.Header, Avers.Contracts.DesktopClient.Version.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Month)).StatusCode);
        app.GrantFinance(id, "Test");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Month)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/desktop/snapshot")).StatusCode);
        Assert.Equal(0, await AdminCommands.DisableFinanceUserAsync(app.Services, login));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Month)).StatusCode);
    }

    [PostgresFact]
    public async Task FiftySessions_OneAcceptance_ImmutableRegister()
    {
        await using var app = new AversApp();
        using var author = await Login(app, "engineer", UserRole.Accountant);
        var view = await Period(await author.PostAsync(Upload + 0, Book()));
        var sessions = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => app.LoginAsync("engineer")));
        try
        {
            var results = await Task.WhenAll(sessions.Select(async client =>
            {
                var before = await Period(await client.GetAsync(Month));
                Assert.Equal(view.Hash, before.Hash);
                using var result = await client.PostAsJsonAsync($"/api/finance/snapshots/{view.Id}/accept",
                    new FinanceCommand(view.Revision, Guid.NewGuid(), ""));
                return result.StatusCode;
            }));
            Assert.Single(results, x => x == HttpStatusCode.OK);
            Assert.Equal(49, results.Count(x => x == HttpStatusCode.Conflict));
            var final = await Period(await author.GetAsync(Month));
            Assert.Equal(2, final.Revision);
            Assert.Equal("Accepted", final.Status);
            await app.WithDbAsync(async db =>
            {
                foreach (var table in new[] { "finance_inbox.\"Snapshots\"", "finance.\"Decisions\"" })
                {
                    foreach (var sql in new[] { $"DELETE FROM {table}", $"TRUNCATE {table} CASCADE" })
                    {
                        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql));
                        Assert.Equal("42501", error.SqlState);
                    }
                }
                var update = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                    db.Database.ExecuteSqlRawAsync("""UPDATE finance_inbox."Snapshots" SET "Hash" = 'changed'"""));
                Assert.Equal("42501", update.SqlState);
                return 0;
            });
        }
        finally { foreach (var session in sessions) session.Dispose(); }
    }

    [Fact]
    public async Task LocalSeptemberBooks_RoundTrip()
    {
        if (Environment.GetEnvironmentVariable("AVERS_OEK_TEST_DIR") is not { Length: > 0 } dir) return;
        await using var app = new AversApp();
        using var client = await Login(app, "engineer", UserRole.Accountant);
        var files = Directory.GetFiles(dir, "ОЭК 092026 моя*.xlsx");
        Assert.Equal(2, files.Length);
        foreach (var file in files)
        {
            using var book = new StreamContent(File.OpenRead(file));
            var result = await Period(await client.PostAsync(Upload + 0, book));
            Assert.Equal(1, result.Revision);
            var sep = result.Rows.Where(r => r.PaidAt is { Year: 2026, Month: 9 }).ToList();
            Assert.Equal(33442, sep.Count);
            Assert.Equal(5275941.19m, sep.Sum(x => x.Total));
            Assert.Equal(237194.97m, sep.Where(x => x.Ls == "").Sum(x => x.Total));
            Assert.Equal(809.18m, sep.Where(x => x.ServicePeriod == "").Sum(x => x.Total));
            var check = new AgentCheck(493481m, 44674.18m, 130047.81m, 656.60m, 4868490.42m, "Сентябрь 2026. Сводка ОЭК");
            Assert.Null(check.Validate(sep.Sum(x => x.Total)));
        }
    }
}
