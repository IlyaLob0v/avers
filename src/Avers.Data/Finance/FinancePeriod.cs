using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Avers.Data.Finance;

public sealed record FinanceRow(string Sheet, int Line, string Account, string Ls, string ServicePeriod,
    DateOnly? PaidAt, decimal Antenna, decimal Intercom, decimal Extra, string Receipt, string Channel,
    string? Error = null, bool PossibleDuplicate = false)
{
    [JsonIgnore] public decimal Total => Antenna + Intercom + Extra;
}

public sealed record FinancePeriod(string Organization, int Year, int Month, int Revision, Guid? Id,
    string Status, bool Closed, bool Released, string Hash, List<FinanceRow> Rows, List<FinanceEvent> History,
    AgentCheck? Agent = null, FinanceChanges? Changes = null, MonthControl? Control = null)
{
    [JsonIgnore]
    public FinanceIssue[] OpenIssues => History.Where(e => e.Issue != null).GroupBy(e => e.Issue!.Id)
        .Select(g => g.Last()).Where(e => e.Action == "issue").Select(e => e.Issue!).ToArray();
}

public sealed record FinanceChanges(Guid PreviousId, List<FinanceRow> Added, List<FinanceRow> Removed)
{
    public static FinanceChanges Compare(Guid previousId, IEnumerable<FinanceRow> before, IEnumerable<FinanceRow> after)
    {
        // Повторы считаем поштучно. Перестановка строк и переименование листа не меняют платёж.
        static FinanceRow Key(FinanceRow row) => row with { Sheet = "", Line = 0, PossibleDuplicate = false };
        var unmatched = before.GroupBy(Key).ToDictionary(g => g.Key, g => new Queue<FinanceRow>(g));
        var added = new List<FinanceRow>();
        foreach (var row in after)
            if (!unmatched.TryGetValue(Key(row), out var matches) || !matches.TryDequeue(out _))
                added.Add(row);
        return new(previousId, added, unmatched.Values.SelectMany(q => q).ToList());
    }
}

public sealed record FinanceIssue(Guid Id, string Assignee, DateOnly Due);
public sealed record FinanceEvent(DateTimeOffset At, string Actor, string Action, string Reason, Guid SnapshotId,
    FinanceIssue? Issue = null);
public sealed record FinanceCommand(int Revision, Guid RequestId, string Reason, AgentCheck? Agent = null,
    MonthControl? Control = null, FinanceIssue? Issue = null);

// Только действующая версия каждого месяца. Отсутствующий реестр не равен нулю.
public sealed record QuarterMonth(int Month, int Revision, int? Count, decimal? Received,
    int? Unmatched, decimal? UnmatchedTotal, decimal? Realization, string Status, bool Confirmed)
{
    public static QuarterMonth From(FinancePeriod period)
    {
        if (period.Id == null)
            return new(period.Month, period.Revision, null, null, null, null, null, "Нет реестра", false);
        var rows = period.Rows.Where(r => r.Error == null && r.PaidAt is { } date &&
            date.Year == period.Year && date.Month == period.Month).ToArray();
        var unmatched = rows.Where(r => string.IsNullOrWhiteSpace(r.Ls)).ToArray();
        var received = rows.Sum(r => r.Total);
        var agent = period.Agent?.Validate(received) == null ? period.Agent?.Reported : null;
        var problem = period.Rows.Any(r => r.Error != null) ? "Ошибки реестра"
            : period.OpenIssues.Length != 0 ? "Есть расхождения"
            : period.Status == "Rejected" ? "Отклонён"
            : period.Status != "Accepted" ? "На проверке"
            : period.Control == null || period.Control.Validate(period.Year, period.Month, rows) != null ? "Проверить сводку"
            : agent == null ? "Проверить отчёт ОЭК"
            : !period.Closed ? "Не закрыт" : null;
        return new(period.Month, period.Revision, rows.Length, received, unmatched.Length, unmatched.Sum(r => r.Total),
            agent, problem ?? "Закрыт", problem == null);
    }
}

// Контрольные значения вводятся из отдельной сводки. Отсутствие строки не означает нулевой оборот.
public sealed record MonthControl(int Year, int Month, int Count, decimal Total, string Document, string EmptyDays)
{
    public static int[] MissingDays(int year, int month, IEnumerable<FinanceRow> rows) =>
        Enumerable.Range(1, DateTime.DaysInMonth(year, month))
            .Except(rows.Where(r => r.Error == null && r.PaidAt is { } d && d.Year == year && d.Month == month)
                .Select(r => r.PaidAt!.Value.Day)).ToArray();

    public string? Validate(int year, int month, IEnumerable<FinanceRow> rows)
    {
        if (Year != year || Month != month || string.IsNullOrWhiteSpace(Document) || Document.Length > 300)
            return "Укажите документ сверки за выбранный месяц.";
        var payments = rows.Where(r => r.Error == null && r.PaidAt is { } d && d.Year == year && d.Month == month).ToList();
        if (Count <= 0 || Count != payments.Count || Total != payments.Sum(r => r.Total))
            return "Число платежей или сумма не совпадают с контрольным документом.";
        if (EmptyDays == null || EmptyDays.Length > 150) return "Проверьте дни без поступлений.";
        var days = new HashSet<int>();
        foreach (var value in EmptyDays.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
            if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out var day) || !days.Add(day))
                return "Укажите номера дней без поступлений через запятую, без повторов.";
        var missing = MissingDays(year, month, payments);
        if (!days.SetEquals(missing))
            return missing.Length == 0 ? "В книге есть платежи за каждый день." :
                $"Нет данных за дни {string.Join(", ", missing)}. Проверьте полноту реестра и подтвердите дни без оплат по документу.";
        return null;
    }
}

// Корректировки вводятся по документам конкретного месяца. Они не изменяют платежи.
public sealed record AgentCheck(decimal Direct, decimal Deferred, decimal BroughtForward,
    decimal Adjustment, decimal Reported, string Basis)
{
    public decimal Calculate(decimal received) => received - Direct - Deferred + BroughtForward + Adjustment;

    public string? Validate(decimal received)
    {
        if (string.IsNullOrWhiteSpace(Basis) || Basis.Length > 300)
            return "Укажите документ-основание сверки ОЭК.";
        if (Direct < 0 || Deferred < 0 || BroughtForward < 0 || Reported < 0 ||
            new[] { Direct, Deferred, BroughtForward, Adjustment, Reported }
                .Any(v => v is < -999999999999.99m or > 999999999999.99m || decimal.Round(v, 2) != v))
            return "Проверьте знак и точность сумм в отчёте ОЭК.";
        var difference = Calculate(received) - Reported;
        return difference == 0 ? null : $"Расхождение с отчётом ОЭК {difference:N2} ₽. Уточните суммы перед приёмкой.";
    }
}

// Одна версия — полный реестр ОЭК одной организации за месяц. Строки разных версий не суммируются.
public sealed class FinanceSnapshot
{
    public Guid Id { get; set; }
    public required string Organization { get; set; }
    public int Period { get; set; }
    public required string Fingerprint { get; set; }
    public required string Hash { get; set; }
    public required byte[] Data { get; set; }
    public required byte[] Workbook { get; set; }
    public required string SourceHash { get; set; }
}

// Состояние восстанавливается из журнала. Уникальный номер события сериализует конкурирующие команды.
public sealed class FinanceDecision
{
    public Guid RequestId { get; set; }
    public Guid SnapshotId { get; set; }
    public required string Organization { get; set; }
    public int Period { get; set; }
    public int Sequence { get; set; }
    public int UserId { get; set; }
    public required string Actor { get; set; }
    public required string Action { get; set; }
    public required string Reason { get; set; }
    public string? AgentData { get; set; }
    public string? ControlData { get; set; }
    public string? IssueData { get; set; }
    public DateTimeOffset At { get; set; }

    internal static void Configure(ModelBuilder model)
    {
        model.Entity<FinanceSnapshot>(e =>
        {
            e.ToTable("Snapshots", "finance_inbox");
            e.Property(x => x.Organization).HasMaxLength(160);
            e.Property(x => x.Fingerprint).HasMaxLength(64);
            e.HasIndex(x => new { x.Organization, x.Period, x.Fingerprint }).IsUnique();
        });
        model.Entity<FinanceDecision>(e =>
        {
            e.ToTable("Decisions", "finance");
            e.HasKey(x => x.RequestId);
            e.Property(x => x.Organization).HasMaxLength(160);
            e.HasIndex(x => new { x.Organization, x.Period, x.Sequence }).IsUnique();
            e.HasOne<FinanceSnapshot>().WithMany().HasForeignKey(x => x.SnapshotId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
