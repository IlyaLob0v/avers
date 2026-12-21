using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Avers.Data.Ledger;

// Единственная изменяемая строка — ревизия договора. События добавляются, но не переписываются.
public sealed class LedgerAccount
{
    public required string Id { get; init; }
    public required string Organization { get; init; }
    public required int SubscriberId { get; init; }
    public required string Agreement { get; init; }
    public required string Service { get; init; }
    public string Currency { get; init; } = "RUB";
    public long Revision { get; set; }
}

public enum LedgerKind
{
    Charge, Payment, Allocate, Unallocate, Refund, Tariff, Settlement, OpeningDebt, OpeningAdvance
}

public sealed record LedgerEvent(
    string AccountId, string Key, LedgerKind Kind, DateOnly Date, decimal Amount,
    string Actor, string Basis, DateOnly? Period = null, string? Channel = null,
    string? Payment = null, string? Charge = null, string? Receipt = null,
    string? Bank = null, decimal? Fee = null, decimal? Net = null);

public sealed class LedgerDbContext(DbContextOptions<LedgerDbContext> options) : DbContext(options)
{
    internal DbSet<LedgerAccount> Accounts => Set<LedgerAccount>();
    internal DbSet<LedgerEvent> Events => Set<LedgerEvent>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema("ledger");
        model.Entity<LedgerAccount>(b =>
        {
            b.ToTable("Accounts");
            b.HasIndex(x => new { x.Organization, x.SubscriberId, x.Agreement, x.Service }).IsUnique();
            b.Property(x => x.Revision).IsConcurrencyToken();
        });
        model.Entity<LedgerEvent>(b =>
        {
            b.ToTable("Events", t =>
            {
                t.HasCheckConstraint("positive_amount", @"""Amount"" >= 0");
                t.HasCheckConstraint("settlement_sum", """
                    "Kind" <> 'Settlement' OR ("Fee" IS NOT NULL AND "Net" IS NOT NULL
                      AND "Fee" >= 0 AND "Net" >= 0 AND "Amount" = "Fee" + "Net")
                    """);
            });
            b.HasKey(x => new { x.AccountId, x.Key });
            b.HasIndex(x => x.Key).IsUnique();
            b.HasOne<LedgerAccount>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
            b.Property(x => x.Kind).HasConversion<string>();
            b.Property(x => x.Amount).HasPrecision(20, 6);
            b.Property(x => x.Fee).HasPrecision(18, 2);
            b.Property(x => x.Net).HasPrecision(18, 2);
            b.HasIndex(x => new { x.AccountId, x.Kind, x.Period });
            b.HasIndex(x => x.Bank).HasFilter("\"Bank\" IS NOT NULL");
            b.HasIndex(x => x.Receipt).HasFilter("\"Receipt\" IS NOT NULL");
            b.HasIndex(x => new { x.AccountId, x.Payment });
            b.HasIndex(x => new { x.AccountId, x.Charge });
            b.HasIndex(x => new { x.AccountId, x.Date }).IsUnique().HasFilter("\"Kind\" = 'Tariff'");
            b.HasIndex(x => new { x.AccountId, x.Period }).IsUnique().HasFilter("\"Kind\" = 'Charge'");
        });
    }
}

// Только генерация DDL. База рабочего Аверса не участвует в создании схемы.
public sealed class LedgerDesignFactory : IDesignTimeDbContextFactory<LedgerDbContext>
{
    public LedgerDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<LedgerDbContext>().UseNpgsql("Host=localhost;Database=avers_shadow").Options);
}
