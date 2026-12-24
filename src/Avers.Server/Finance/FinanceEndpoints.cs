using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avers.Data;
using Avers.Data.Finance;
using Avers.Domain;
using Avers.Server.Auth;
using Avers.Server.Hosting;
using Microsoft.EntityFrameworkCore;

namespace Avers.Server.Finance;

public static class FinanceEndpoints
{
    // Не держим распакованные книги нескольких сотрудников одновременно.
    private static readonly SemaphoreSlim Reader = new(1);
    private const int MaxBytes = 12 * 1024 * 1024;

    public static void MapFinance(this WebApplication app)
    {
        var api = app.MapGroup("/api/finance").WithTags("Бухгалтерия")
            .RequireAuthorization(p => p.RequireRole(nameof(UserRole.Accountant), nameof(UserRole.ChiefAccountant)));
        api.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (InvalidDataException e) { return Results.Problem(e.Message, statusCode: 400); }
            catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: "23505" }
                or Microsoft.Data.Sqlite.SqliteException { SqliteExtendedErrorCode: 1555 or 2067 })
            {
                return Conflict();
            }
        });
        api.MapGet("/organizations", (FinanceSession session) => session.Organizations);
        api.MapGet("/periods/{year:int}/{month:int}", (FinanceSession session, string organization, int year, int month) =>
            session.Read(organization, year, month));
        api.MapGet("/quarters/{year:int}/{quarter:int}", (FinanceSession session, string organization, int year, int quarter) =>
            session.Quarter(organization, year, quarter));
        api.MapGet("/snapshots/{id:guid}", (FinanceSession session, Guid id) => session.Snapshot(id));
        api.MapPost("/batches/preview", Preview);
        api.MapPost("/snapshots/{id:guid}/{action}", (FinanceSession session, Guid id, string action, FinanceCommand command) =>
            session.Decide(id, action, command));
        api.MapGet("/exports/{id:guid}", (FinanceSession session, Guid id) => session.Export(id))
            .RequireAuthorization(p => p.RequireRole(nameof(UserRole.ChiefAccountant)));
    }

    internal static IResult Conflict() =>
        Results.Problem("Версия или состояние месяца изменились. Обновите сверку.", statusCode: 409);

    private static async Task<IResult> Preview(HttpRequest request, FinanceSession session, string organization,
        int year, int month, int revision, CancellationToken ct)
    {
        if (!session.Organizations.Contains(organization)) return Results.Forbid();
        if (!FinanceSession.ValidPeriod(year, month)) return Results.BadRequest();
        if (request.ContentLength > MaxBytes) return Results.StatusCode(413);
        if (!await Reader.WaitAsync(0, ct))
            return Results.Problem("Идёт проверка другой книги. Повторите загрузку позже.", statusCode: 429);
        try
        {
            using var input = new MemoryStream();
            var buffer = new byte[81920];
            int count;
            while ((count = await request.Body.ReadAsync(buffer, ct)) != 0)
            {
                if (input.Length + count > MaxBytes) return Results.StatusCode(413);
                input.Write(buffer, 0, count);
            }
            input.Position = 0;
            var rows = OekWorkbook.Read(input);
            ct.ThrowIfCancellationRequested();
            return await session.Preview(organization, year, month, revision, rows, input.ToArray());
        }
        finally { Reader.Release(); }
    }
}

public sealed class FinanceSession : IAsyncDisposable
{
    private readonly AversDbContext db;
    private readonly ClaimsPrincipal user;
    private readonly TimeProvider clock;
    private readonly CancellationToken ct;
    public string[] Organizations { get; }

    public FinanceSession(IConfiguration config, DatabaseOptions options, IHttpContextAccessor accessor,
        TimeProvider time, IHostEnvironment environment)
    {
        var http = accessor.HttpContext!;
        user = http.User;
        ct = http.RequestAborted;
        clock = time;
        var connection = config.GetConnectionString("Finance");
        var test = environment.IsEnvironment("Testing");
        Organizations = config.GetSection($"Avers:Finance:Users:{user.AppUserId()}").Get<string[]>()?
            .Where(s => !string.IsNullOrWhiteSpace(s) && s.Length <= 160).Distinct().ToArray() ?? [];
        // Опытная SQLite и тестовые стенды не имеют отдельного владельца схем.
        if (!test && options.Provider == DatabaseProvider.Postgres)
        {
            var primary = new Npgsql.NpgsqlConnectionStringBuilder(config.GetConnectionString("Avers"));
            var finance = new Npgsql.NpgsqlConnectionStringBuilder(connection ?? "");
            if (options.Migrate || string.IsNullOrWhiteSpace(finance.Username) || primary.Username == finance.Username ||
                primary.Host != finance.Host || primary.Port != finance.Port || primary.Database != finance.Database)
                Organizations = [];
        }
        var builder = new DbContextOptionsBuilder<AversDbContext>();
        builder.UseAvers(options.Provider, connection ?? config.GetConnectionString("Avers")!);
        db = new AversDbContext(builder.Options);
    }

    public ValueTask DisposeAsync() => db.DisposeAsync();
    internal static bool ValidPeriod(int year, int month) => year is >= 1900 and <= 9999 && month is >= 1 and <= 12;
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static int Month(FinanceRow row) => row.PaidAt is { } date ? date.Year * 100 + date.Month : 0;

    private Task<List<FinanceDecision>> Events(string org, int period) => db.Set<FinanceDecision>().AsNoTracking()
        .Where(d => d.Organization == org && d.Period == period).OrderBy(d => d.Sequence).ToListAsync(ct);

    // Отклонение поправки не отменяет предыдущую приёмку. Сам отказ остаётся в журнале.
    private static Guid? ActiveId(List<FinanceDecision> events)
    {
        var last = events.LastOrDefault(e => e.IssueData == null);
        return last?.Action == "reject"
            ? events.LastOrDefault(e => e.Action == "accept")?.SnapshotId ?? last.SnapshotId
            : last?.SnapshotId;
    }

    private async Task<FinancePeriod> View(string org, int period, List<FinanceDecision> events, Guid? id = null,
        bool compareVersions = true)
    {
        id ??= ActiveId(events);
        var history = events.Select(d => new FinanceEvent(d.At, d.Actor, d.Action, d.Reason, d.SnapshotId,
            d.IssueData == null ? null : JsonSerializer.Deserialize<FinanceIssue>(d.IssueData))).ToList();
        var decisions = history.Where(d => d.SnapshotId == id).ToList();
        var status = decisions.LastOrDefault(d => d.Action is "preview" or "resubmit" or "accept" or "reject")?.Action switch
        {
            "accept" => "Accepted",
            "reject" => "Rejected",
            null => "Empty",
            _ => "Review"
        };
        var closed = history.LastOrDefault(d => d.Action is "close" or "reopen")?.Action == "close";
        async Task<(string Hash, List<FinanceRow> Rows)> Load(Guid version)
        {
            var snapshot = await db.Set<FinanceSnapshot>().AsNoTracking()
                .Where(x => x.Id == version && x.Organization == org && x.Period == period)
                .Select(x => new { x.Data, x.Hash }).SingleAsync(ct);
            if (snapshot.Hash != Hash(org, period, snapshot.Data))
                throw new InvalidDataException("Контрольная сумма версии не совпадает. Обратитесь к администратору.");
            return (snapshot.Hash, JsonSerializer.Deserialize<List<FinanceRow>>(snapshot.Data)!);
        }
        (string hash, List<FinanceRow> rows) = id == null ? ("", []) : await Load(id.Value);
        FinanceChanges? changes = null;
        var previous = events.TakeWhile(e => e.SnapshotId != id).LastOrDefault(e => e.Action == "accept");
        if (compareVersions && previous != null)
        {
            var baseline = await Load(previous.SnapshotId);
            bool Included(FinanceRow r) => Month(r) == period && r.Error == null;
            changes = FinanceChanges.Compare(previous.SnapshotId, baseline.Rows.Where(Included), rows.Where(Included));
        }
        var agent = events.LastOrDefault(e => e.SnapshotId == id && e.Action == "accept")?.AgentData;
        var control = events.LastOrDefault(e => e.SnapshotId == id && e.ControlData != null)?.ControlData;
        return new FinancePeriod(org, period / 100, period % 100, events.Count, id, status, closed,
            decisions.Any(d => d.Action == "release"), hash, rows, history,
            agent == null ? null : JsonSerializer.Deserialize<AgentCheck>(agent), changes,
            control == null ? null : JsonSerializer.Deserialize<MonthControl>(control));
    }

    private static string Hash(string org, int period, byte[] data) =>
        Digest(Encoding.UTF8.GetBytes($"oek-v1|{org}|{period}|{Digest(data)}"));

    public async Task<IResult> Quarter(string organization, int year, int quarter)
    {
        if (!Organizations.Contains(organization)) return Results.Forbid();
        if (!ValidPeriod(year, 1) || quarter is < 1 or > 4) return Results.BadRequest();
        var first = year * 100 + (quarter - 1) * 3 + 1;
        // Один снимок журнала для всех месяцев. Сами версии реестра неизменяемы.
        var events = await db.Set<FinanceDecision>().AsNoTracking()
            .Where(d => d.Organization == organization && d.Period >= first && d.Period < first + 3)
            .OrderBy(d => d.Sequence).ToListAsync(ct);
        var result = new List<QuarterMonth>(3);
        for (var period = first; period < first + 3; period++)
        {
            var view = await View(organization, period, events.Where(e => e.Period == period).ToList(), compareVersions: false);
            result.Add(QuarterMonth.From(view));
        }
        return Results.Ok(result);
    }

    public async Task<IResult> Read(string organization, int year, int month)
    {
        if (!Organizations.Contains(organization)) return Results.Forbid();
        if (!ValidPeriod(year, month)) return Results.BadRequest();
        var period = year * 100 + month;
        return Results.Ok(await View(organization, period, await Events(organization, period)));
    }

    private async Task<List<FinanceDecision>?> Locate(Guid id)
    {
        if (Organizations.Length == 0) return null;
        var scope = await db.Set<FinanceSnapshot>().Where(s => s.Id == id)
            .Select(s => new { s.Organization, s.Period }).SingleOrDefaultAsync(ct);
        return scope == null || !Organizations.Contains(scope.Organization) ? null : await Events(scope.Organization, scope.Period);
    }

    public async Task<IResult> Snapshot(Guid id)
    {
        var events = await Locate(id);
        if (events is not { Count: > 0 }) return Results.NotFound();
        return Results.Ok(await View(events[0].Organization, events[0].Period, events, id));
    }

    private async Task<IResult> Append(List<FinanceDecision> events, string org, int period, Guid id,
        Guid requestId, string action, string reason, string? agentData = null, string? controlData = null, string? issueData = null)
    {
        var entry = new FinanceDecision
        {
            RequestId = requestId,
            Organization = org,
            Period = period,
            SnapshotId = id,
            Sequence = events.Count + 1,
            Action = action,
            Reason = reason,
            At = clock.GetUtcNow(),
            Actor = user.Identity!.Name!,
            UserId = user.AppUserId(),
            AgentData = agentData,
            ControlData = controlData,
            IssueData = issueData
        };
        db.Add(entry);
        // Новая версия и решение сохраняются единой транзакцией EF.
        await db.SaveChangesAsync(ct);
        events.Add(entry);
        return Results.Ok(await View(org, period, events));
    }

    public async Task<IResult> Preview(string org, int year, int month, int revision, List<FinanceRow> rows, byte[] source)
    {
        var period = year * 100 + month;
        if (!rows.Any(r => Month(r) == period))
            throw new InvalidDataException("В книге нет платежей за выбранный месяц.");
        var events = await Events(org, period);
        var fingerprint = OekWorkbook.Fingerprint(rows);
        var existing = await db.Set<FinanceSnapshot>()
            .Where(x => x.Organization == org && x.Period == period && x.Fingerprint == fingerprint)
            .Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
        if (existing != null)
            return existing == ActiveId(events) || existing == events.LastOrDefault(e => e.IssueData == null)?.SnapshotId
                ? Results.Ok(await View(org, period, events, existing))
                : Results.Problem("Такая версия уже есть в истории. Откройте её в журнале.", statusCode: 409);
        if (revision != events.Count || events.LastOrDefault(e => e.Action is "close" or "reopen")?.Action == "close")
            return FinanceEndpoints.Conflict();
        var data = JsonSerializer.SerializeToUtf8Bytes(rows);
        var id = Guid.NewGuid();
        db.Add(new FinanceSnapshot
        {
            Id = id,
            Organization = org,
            Period = period,
            Fingerprint = fingerprint,
            Data = data,
            Hash = Hash(org, period, data),
            Workbook = source,
            SourceHash = Digest(source)
        });
        return await Append(events, org, period, id, Guid.NewGuid(), "preview", $"Строк в книге: {rows.Count}");
    }

    public async Task<IResult> Decide(Guid id, string action, FinanceCommand command)
    {
        if (action is "close" or "reopen" or "release" && user.Role() != UserRole.ChiefAccountant) return Results.Forbid();
        var reason = command.Reason?.Trim() ?? "";
        if (action != "accept" && command.Agent != null) return Results.BadRequest();
        var agentData = command.Agent == null ? null : JsonSerializer.Serialize(command.Agent);
        var controlData = command.Control == null ? null : JsonSerializer.Serialize(command.Control);
        var issueData = command.Issue == null ? null : JsonSerializer.Serialize(command.Issue);
        if ((action is "issue" or "resolve") != (command.Issue != null)) return Results.BadRequest();
        if (command.RequestId == Guid.Empty || reason.Length > 1000) return Results.BadRequest();
        var events = await Locate(id);
        if (events is not { Count: > 0 }) return Results.NotFound();
        var period = events[0].Period;
        var org = events[0].Organization;
        var previous = events.Find(e => e.RequestId == command.RequestId);
        if (previous != null)
        {
            if (previous.SnapshotId != id || previous.UserId != user.AppUserId() || previous.Action != action ||
                previous.Reason != reason || previous.AgentData != agentData || previous.ControlData != controlData || previous.IssueData != issueData ||
                previous.Sequence != command.Revision + 1) return FinanceEndpoints.Conflict();
            return Results.Ok(await View(org, period, events.Take(previous.Sequence).ToList()));
        }
        var target = action == "resubmit" ? events.Last(e => e.IssueData == null).SnapshotId : ActiveId(events);
        if (events.Count != command.Revision || target != id) return FinanceEndpoints.Conflict();
        var view = await View(org, period, events, id);
        var allowed = action switch
        {
            "issue" => !view.Closed && view.Status == "Review",
            "resolve" => !view.Closed && view.OpenIssues.Contains(command.Issue!),
            "accept" or "reject" => !view.Closed && view.Status == "Review",
            "resubmit" => !view.Closed && view.Status == "Rejected",
            "release" => view.Status == "Accepted" && !view.Released,
            "close" => view.Status == "Accepted" && !view.Closed,
            "reopen" => view.Closed,
            _ => false
        };
        if (!allowed) return FinanceEndpoints.Conflict();
        if (command.Issue is { } issue && (reason.Length == 0 || string.IsNullOrWhiteSpace(issue.Assignee) ||
            issue.Assignee.Length > 120 || issue.Due == default || action == "issue" && issue.Id != command.RequestId))
            throw new InvalidDataException("Укажите ответственного, срок и описание расхождения или результат проверки.");
        if (action is "accept" or "close" or "release")
        {
            if (view.OpenIssues.Length != 0)
                throw new InvalidDataException("Сначала зафиксируйте результат проверки открытых расхождений в журнале.");
            if (view.Rows.Any(r => r.Error != null))
                throw new InvalidDataException("Исправьте ошибки в исходном реестре и загрузите новую версию.");
            if (view.Control != null && command.Control != null)
                throw new InvalidDataException("Контроль принятой версии уже зафиксирован.");
            // У ранее принятых версий контроль мог отсутствовать. Главбух сверяет их до закрытия или выдачи.
            var control = view.Control ?? command.Control ??
                throw new InvalidDataException("Сверьте число платежей, общую сумму и дни без оплат с документом за месяц.");
            if (control.Validate(view.Year, view.Month, view.Rows) is { } problem)
                throw new InvalidDataException(problem);
        }
        else if (command.Control != null) return Results.BadRequest();
        if (reason.Length == 0 && (action is "reject" or "reopen" or "resubmit" ||
            action == "accept" && (view.Changes != null || view.Rows.Any(r => Month(r) == period &&
                (r.PossibleDuplicate || r.Ls.Length == 0 || r.ServicePeriod.Length == 0)))))
            throw new InvalidDataException("Укажите основание решения и результат проверки спорных строк.");
        if (command.Agent?.Validate(view.Rows.Where(r => Month(r) == period).Sum(r => r.Total)) is { } error)
            throw new InvalidDataException(error);
        return await Append(events, org, period, id, command.RequestId, action, reason, agentData, controlData, issueData);
    }

    public async Task<IResult> Export(Guid id)
    {
        var events = await Locate(id);
        if (events is not { Count: > 0 }) return Results.NotFound();
        var period = events[0].Period;
        var view = await View(events[0].Organization, period, events, id);
        if (!view.Released || view.Status != "Accepted" || view.Control == null ||
            view.Control.Validate(view.Year, view.Month, view.Rows) != null) return Results.Forbid();
        var lines = view.Rows.Where(r => Month(r) == period).ToList();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "avers.oek.reconciliation.v1",
            packageId = id,
            snapshotHash = view.Hash,
            organization = view.Organization,
            period,
            currency = "RUB",
            postingAllowed = false,
            replaces = view.Changes?.PreviousId,
            count = lines.Count,
            total = lines.Sum(x => x.Total),
            agent = view.Agent,
            control = view.Control,
            lines
        }, JsonSerializerOptions.Web);
        return Results.File(bytes, "application/json", $"oek-{period}-{id:N}.json");
    }
}
