using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Avers.Contracts;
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

    private static MonthControl Confirm() => new(2026, 9, 1, 150m, "Сводка № 9",
        string.Join(",", Enumerable.Range(2, 29)));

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

    private static ByteArrayContent Book(string amount = "150.00", string ls = "001", string paidAt = "01.09.2026")
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("01");
        string[] fields = ["ACCOUNT", "LS", "PERIOD", "DATE_PAY", "SUMMA_AN", "SUM_P_AN", "SUMMA_DMF", "SUM_P_DMF", "KVIT_ID", "TYPE_PL"];
        string[] values = ["0001", ls, "0826", paidAt, amount, "0", "0", "0", "09", "Касса"];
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
    public async Task Quarter_RequiresAllThreeMonthsAndNeverCombinesVersions()
    {
        await using var app = new AversApp();
        using var accountant = await Login(app, "engineer", UserRole.Accountant);
        using var chief = await Login(app, "lawyer", UserRole.ChiefAccountant);
        using var admin = await app.LoginAsync("admin");
        const string url = "/api/finance/quarters/2026/3?organization=Test";
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await chief.GetAsync(url + "2")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await chief.GetAsync(url.Replace("/3?", "/5?"))).StatusCode);
        var empty = (await accountant.GetFromJsonAsync<QuarterMonth[]>(url))!;
        Assert.Equal([7, 8, 9], empty.Select(x => x.Month));
        Assert.All(empty, x => { Assert.False(x.Confirmed); Assert.Null(x.Received); });
        string path = "";
        for (var month = 7; month <= 9; month++)
        {
            var date = $"01.{month:00}.2026";
            var upload = Upload.Replace("month=9", $"month={month}");
            var v = await Period(await accountant.PostAsync(upload + 0, Book("150.00", "", date)));
            if (month == 9)
                v = await Period(await accountant.PostAsync(upload + v.Revision, Book("150.01", "", date)));
            var total = month == 9 ? 150.01m : 150m;
            var control = new MonthControl(2026, month, 1, total, "Учебная сводка",
                string.Join(",", Enumerable.Range(2, DateTime.DaysInMonth(2026, month) - 1)));
            path = $"/api/finance/snapshots/{v.Id}";
            var agent = new AgentCheck(10m, 0m, 0m, 0m, total - 10m, "Учебный отчёт");
            var accepted = await Period(await accountant.PostAsJsonAsync(path + "/accept",
                new FinanceCommand(v.Revision, Guid.NewGuid(), "Без ЛС, не разносить", agent, control)));
            Assert.False(QuarterMonth.From(accepted).Confirmed);
            await Period(await chief.PostAsJsonAsync(path + "/close", new FinanceCommand(accepted.Revision, Guid.NewGuid(), "")));
        }
        var months = (await chief.GetFromJsonAsync<QuarterMonth[]>(url))!;
        Assert.All(months, x => Assert.True(x.Confirmed));
        Assert.Equal(450.01m, months.Sum(x => x.Received));
        Assert.Equal(420.01m, months.Sum(x => x.Realization));
        Assert.Equal(450.01m, months.Sum(x => x.UnmatchedTotal));
        Assert.Equal(3, months.Sum(x => x.Count));
        await Period(await chief.PostAsJsonAsync(path + "/reopen",
            new FinanceCommand(months[2].Revision, Guid.NewGuid(), "Проверка поправки")));
        var reopened = (await accountant.GetFromJsonAsync<QuarterMonth[]>(url))!;
        Assert.False(reopened[2].Confirmed);
        Assert.Equal(2, reopened.Count(x => x.Confirmed));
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
        var accept = new FinanceCommand(1, Guid.NewGuid(), "", Control: Confirm());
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
    public async Task ControlRequired_RejectCorrectionRestoresAcceptedVersion()
    {
        await using var app = new AversApp();
        using var client = await Login(app, "engineer", UserRole.Accountant);
        using var chief = await Login(app, "lawyer", UserRole.ChiefAccountant);
        var a = await Period(await client.PostAsync(Upload + 0, Book()));
        var path = $"/api/finance/snapshots/{a.Id}";
        foreach (var control in new MonthControl?[] { null, Confirm() with { Count = 2 },
            Confirm() with { Total = 149.99m }, Confirm() with { Month = 8 }, Confirm() with { Document = " " },
            Confirm() with { EmptyDays = "" }, Confirm() with { EmptyDays = Confirm().EmptyDays + ",2" } })
        {
            var invalid = new FinanceCommand(1, Guid.NewGuid(), "Пояснение", Control: control);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path + "/accept", invalid)).StatusCode);
        }
        await Period(await client.PostAsJsonAsync(path + "/accept", new FinanceCommand(1, Guid.NewGuid(), "", Control: Confirm())));
        var b = await Period(await client.PostAsync(Upload + 2, Book("125")));
        var correction = $"/api/finance/snapshots/{b.Id}";
        var reject = new FinanceCommand(3, Guid.NewGuid(), "Неверная сумма");
        var restored = await Period(await client.PostAsJsonAsync(correction + "/reject", reject));
        Assert.Equal(a.Id, restored.Id);
        Assert.Equal(Confirm(), restored.Control);
        Assert.Equal("Accepted", restored.Status);
        Assert.Equal("Rejected", (await Period(await client.GetAsync(correction))).Status);
        Assert.Equal(a.Id, (await Period(await client.GetAsync(Month))).Id);
        Assert.Equal(4, (await Period(await client.PostAsync(Upload + 4, Book()))).Revision);
        Assert.Equal(HttpStatusCode.Conflict, (await chief.PostAsJsonAsync(path + "/close", new FinanceCommand(2, Guid.NewGuid(), ""))).StatusCode);
        Assert.True((await Period(await chief.PostAsJsonAsync(path + "/close", new FinanceCommand(4, Guid.NewGuid(), "")))).Closed);
        Assert.True((await Period(await chief.PostAsJsonAsync(path + "/release", new FinanceCommand(5, Guid.NewGuid(), "")))).Released);
    }

    [Fact]
    public async Task OpenIssueSurvivesReplacementAndBlocksAcceptanceUntilResolved()
    {
        await using var app = new AversApp();
        using var client = await Login(app, "engineer", UserRole.Accountant);
        var original = await Period(await client.PostAsync(Upload + 0, Book("149")));
        var issue = new FinanceIssue(Guid.NewGuid(), "Бухгалтер", new DateOnly(2026, 10, 5));
        var request = new FinanceCommand(1, issue.Id, "Не хватает рубля", Issue: issue);
        var url = $"/api/finance/snapshots/{original.Id}/issue";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url, request with { Reason = "" })).StatusCode);
        await Period(await client.PostAsJsonAsync(url, request));
        var updated = await Period(await client.PostAsync(Upload + 2, Book()));
        Assert.Equal(issue, Assert.Single(updated.OpenIssues));
        var path = $"/api/finance/snapshots/{updated.Id}";
        var accept = new FinanceCommand(3, Guid.NewGuid(), "Исправлено", Control: Confirm());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path + "/accept", accept)).StatusCode);
        var resolve = new FinanceCommand(3, Guid.NewGuid(), "Получен исправленный реестр", Issue: issue);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(path + "/resolve",
            resolve with { Issue = issue with { Assignee = "Другой" } })).StatusCode);
        var done = await Period(await client.PostAsJsonAsync(path + "/resolve", resolve));
        Assert.Empty(done.OpenIssues);
        Assert.Equal(4, (await Period(await client.PostAsJsonAsync(path + "/resolve", resolve))).Revision);
        Assert.Equal("Accepted", (await Period(await client.PostAsJsonAsync(path + "/accept", accept with { Revision = 4 }))).Status);
    }

    [Fact]
    public async Task ErrorsBlockAcceptanceAndUnmatchedPaymentsRequireReason()
    {
        await using var app = new AversApp();
        using var client = await Login(app, "engineer", UserRole.Accountant);
        var bad = await Period(await client.PostAsync(Upload + 0, Book("x")));
        Assert.NotNull(bad.Rows.Single().Error);
        var response = await client.PostAsJsonAsync($"/api/finance/snapshots/{bad.Id}/accept", new FinanceCommand(1, Guid.NewGuid(), "тест", Control: Confirm()));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var unmatched = await Period(await client.PostAsync(Upload + 1, Book(ls: "")));
        var url = $"/api/finance/snapshots/{unmatched.Id}/accept";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url, new FinanceCommand(2, Guid.NewGuid(), "", Control: Confirm()))).StatusCode);
        var check = new AgentCheck(10, 5, 2, -1, 136, "Проверка по отчёту");
        var wrong = new FinanceCommand(2, Guid.NewGuid(), "Без разнесения", check with { Reported = 136.01m }, Confirm());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url, wrong)).StatusCode);
        var accepted = await Period(await client.PostAsJsonAsync(url, new FinanceCommand(2, Guid.NewGuid(), "Без разнесения", check, Confirm())));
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
                    new FinanceCommand(view.Revision, Guid.NewGuid(), "", Control: Confirm()));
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

    [PostgresFact]
    public async Task FiftyMixedSessions_PaymentsTicketsReportsAndReconciliation()
    {
        await using var app = new AversApp();
        using var author = await Login(app, "engineer", UserRole.Accountant);
        var review = await Period(await author.PostAsync(Upload + 0, Book()));
        var before = await app.WithDbAsync(async db => new
        {
            Paid = await db.Payments.CountAsync(p => p.Amount != null),
            Tickets = await db.Tickets.CountAsync(),
            House = await db.Houses.Where(h => h.Number == "19Д" && h.Street.Name == "Волочаевская").Select(h => h.Id).SingleAsync(),
            Targets = await db.Payments.Where(p => p.Year == 2026 && p.Amount == null && p.Tariff > 0)
                .OrderBy(p => p.SubscriberId).ThenBy(p => p.Month).Select(p => new { p.SubscriberId, p.Month, p.Tariff }).ToListAsync()
        });
        var targets = before.Targets.Take(10).ToArray();
        Assert.Equal(10, targets.Length);
        string[] users = ["orlov", "sokolova", "orlov", "engineer", "sokolova"];
        var sessions = await Task.WhenAll(Enumerable.Range(0, 50).Select(i => app.LoginAsync(users[i % 5])));
        try
        {
            await Task.WhenAll(sessions.Select(async (client, i) =>
            {
                switch (i % 5)
                {
                    case 0:
                        var p = targets[i / 5];
                        var payment = new RecordPaymentRequest(2026, p.Month, p.Tariff, OperationId: Guid.NewGuid());
                        var url = $"/api/subscribers/{p.SubscriberId}/payments";
                        (await client.PostAsJsonAsync(url, payment)).EnsureSuccessStatusCode();
                        (await client.PostAsJsonAsync(url, payment)).EnsureSuccessStatusCode();
                        break;
                    case 1:
                        var ticket = new CreateTicketRequest(before.House, $"Нет сигнала {i}", Apartment: (i / 5 + 1).ToString(), Section: "1");
                        (await client.PostAsJsonAsync("/api/tickets", ticket)).EnsureSuccessStatusCode();
                        break;
                    case 2:
                        (await client.GetAsync("/api/reports/accounting?year=2026&month=8")).EnsureSuccessStatusCode();
                        break;
                    case 3:
                        Assert.Equal(review.Hash, (await Period(await client.GetAsync(Month))).Hash);
                        break;
                    default:
                        (await client.GetAsync("/api/tickets?open=true")).EnsureSuccessStatusCode();
                        break;
                }
            }));
            Assert.Equal(before.Paid + 10, await app.WithDbAsync(db => db.Payments.CountAsync(p => p.Amount != null)));
            Assert.Equal(before.Tickets + 10, await app.WithDbAsync(db => db.Tickets.CountAsync()));
            Assert.Equal(1, (await Period(await author.GetAsync(Month))).Revision);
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
        var september = await Period(await client.GetAsync(Month));
        var control = new MonthControl(2026, 9, 33442, 5275941.19m, "Контроль за сентябрь", "");
        var command = new FinanceCommand(1, Guid.NewGuid(), "Неопознанные без разнесения",
            new AgentCheck(493481m, 44674.18m, 130047.81m, 656.60m, 4868490.42m, "Сводка ОЭК"), control);
        var path = $"/api/finance/snapshots/{september.Id}";
        await Period(await client.PostAsJsonAsync(path + "/accept", command));
        using var chief = await Login(app, "lawyer", UserRole.ChiefAccountant);
        Assert.True((await Period(await chief.PostAsJsonAsync(path + "/close", new FinanceCommand(2, Guid.NewGuid(), "")))).Closed);
        using var sameBook = new StreamContent(File.OpenRead(files[0]));
        var august = await Period(await client.PostAsync(Upload.Replace("month=9", "month=8") + 0, sameBook));
        var aug = august.Rows.Where(r => r.PaidAt is { Year: 2026, Month: 8 }).ToArray();
        Assert.Equal(59, aug.Length);
        Assert.Equal(9312m, aug.Sum(x => x.Total));
        foreach (var value in new MonthControl?[] { null, control, new(2026, 8, 59, 9312, "Август", "") })
        {
            var result = await client.PostAsJsonAsync($"/api/finance/snapshots/{august.Id}/accept",
                new FinanceCommand(1, Guid.NewGuid(), "Сверено", Control: value));
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        }
    }
}
