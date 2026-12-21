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
    AgentCheck? Agent = null, FinanceChanges? Changes = null);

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

public sealed record FinanceEvent(DateTimeOffset At, string Actor, string Action, string Reason, Guid SnapshotId);
public sealed record FinanceCommand(int Revision, Guid RequestId, string Reason, AgentCheck? Agent = null);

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
