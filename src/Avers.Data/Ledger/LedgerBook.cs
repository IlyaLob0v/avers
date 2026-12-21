using Microsoft.EntityFrameworkCore;
using static Avers.Data.Ledger.LedgerKind;

namespace Avers.Data.Ledger;

public sealed record Balance(decimal Debt, decimal Advance, decimal Received, decimal Refunded, decimal Commission, decimal BankNet)
{
    public decimal Signed => Debt - Advance;
}

/// <summary>Один договор и одна услуга. Все назначения сумм задаёт сотрудник явно.</summary>
public sealed class LedgerBook(LedgerDbContext db)
{
    public void Open(LedgerAccount account)
    {
        if (account.SubscriberId <= 0 || account.Currency != "RUB" || account.Revision != 0 ||
            new[] { account.Id, account.Organization, account.Agreement, account.Service }.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Укажите организацию, абонента, договор и услугу в рублях.");
        db.Accounts.Add(account);
        db.SaveChanges();
        db.Entry(account).State = EntityState.Detached;
    }

    private IQueryable<LedgerEvent> Rows(string account) =>
        db.Events.AsNoTracking().Where(e => e.AccountId == account);

    public decimal? TariffAt(string account, DateOnly date) =>
        Rows(account).Where(e => e.Kind == Tariff && e.Date <= date)
            .OrderByDescending(e => e.Date).Select(e => (decimal?)e.Amount).FirstOrDefault();

    public Balance Read(string account)
    {
        var rows = Rows(account).Select(e => new { e.Kind, e.Amount, e.Fee, e.Net }).ToList();
        decimal Total(LedgerKind kind) => rows.Where(e => e.Kind == kind).Sum(e => e.Amount);
        var applied = Total(Allocate) - Total(Unallocate);
        return new(Total(OpeningDebt) + Total(Charge) - applied,
            Total(OpeningAdvance) + Total(Payment) - Total(Refund) - applied,
            Total(Payment), Total(Refund), rows.Sum(e => e.Fee ?? 0), rows.Sum(e => e.Net ?? 0));
    }

    // CAS до проверки остатков. Конкурирующий запрос ждёт блокировку, затем получает конфликт.
    // Снятие распределения и возврат можно передать одной атомарной командой.
    public long Record(long expectedRevision, params LedgerEvent[] events)
    {
        if (events.Length == 0 || events.Any(e => e.AccountId != events[0].AccountId)
            || events.Select(e => e.Key).Distinct().Count() != events.Length)
            throw new ArgumentException("Нужны уникальные операции по одному договору.");
        string id = events[0].AccountId;
        using var tx = db.Database.BeginTransaction();
        try
        {
            var changed = db.Accounts.Where(a => a.Id == id && a.Revision == expectedRevision)
                .ExecuteUpdate(u => u.SetProperty(a => a.Revision, a => a.Revision + 1));
            var keys = events.Select(e => e.Key).ToArray();
            var existing = db.Events.AsNoTracking().Where(e => keys.Contains(e.Key)).ToList();
            if (existing.Count != 0)
            {
                if (existing.Count == events.Length && existing.All(events.Contains))
                {
                    tx.Rollback();
                    return db.Accounts.AsNoTracking().Single(a => a.Id == id).Revision;
                }
                throw new InvalidOperationException("Ключ уже использован для другой операции.");
            }
            if (changed != 1)
                throw new DbUpdateConcurrencyException("Договор изменён. Обновите остаток.");
            foreach (var e in events)
            {
                Validate(e);
                db.Events.Add(e);
                db.SaveChanges();
            }
            tx.Commit();
            return expectedRevision + 1;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private static bool Money(decimal amount) => amount >= 0 && amount <= 99999999999999.99m && decimal.Round(amount, 2) == amount;
    private static decimal Applied(IEnumerable<LedgerEvent> events) =>
        events.Sum(e => e.Kind == Allocate ? e.Amount : e.Kind == Unallocate ? -e.Amount : 0);

    private void Validate(LedgerEvent e)
    {
        if (string.IsNullOrWhiteSpace(e.Key) || string.IsNullOrWhiteSpace(e.Actor) ||
            string.IsNullOrWhiteSpace(e.Basis) || e.Date == default || e.Period is { Day: not 1 } ||
            (e.Kind != Settlement && (e.Fee != null || e.Net != null || e.Receipt != null || e.Bank != null)) ||
            (e.Kind is not (Allocate or Unallocate) && e.Charge != null) ||
            (e.Kind is not (Allocate or Unallocate or Refund or Settlement) && e.Payment != null))
            throw new ArgumentException("Проверьте реквизиты, дату и основание операции.");

        if (e.Kind == Tariff)
        {
            if (e.Amount < 0 || e.Amount >= 100000000000000m || decimal.Round(e.Amount, 6) != e.Amount)
                throw new ArgumentException("Недопустимая цена.");
            return;
        }
        if (!Money(e.Amount) || (e.Amount == 0 && e.Kind != Charge))
            throw new ArgumentException("Требуется положительная сумма в копейках.");
        if (e.Kind == Charge && e.Period != null || e.Kind == Payment && !string.IsNullOrWhiteSpace(e.Channel))
            return;
        if (e.Kind is not (Allocate or Unallocate or Refund or Settlement))
            throw new ArgumentException("Нужны месяц начисления или канал оплаты. Ввод остатков — только при переносе.");

        var rows = Rows(e.AccountId);
        var payment = rows.SingleOrDefault(x => x.Key == e.Payment && (x.Kind == Payment || x.Kind == OpeningAdvance))
            ?? throw new InvalidOperationException("Не найден платёж по этому договору.");
        var movements = rows.Where(x => x.Payment == payment.Key).ToList();
        if (e.Date < payment.Date)
            throw new InvalidOperationException("Операция раньше поступления.");
        if (e.Kind == Settlement)
        {
            if (payment.Kind != Payment || string.IsNullOrWhiteSpace(e.Receipt) || string.IsNullOrWhiteSpace(e.Bank)
                || e.Fee is not decimal fee || e.Net is not decimal net || !Money(fee) || !Money(net) || fee + net != e.Amount
                || movements.Where(x => x.Kind == Settlement).Sum(x => x.Amount) + e.Amount > payment.Amount)
                throw new InvalidOperationException("Чек, комиссия и зачисление не согласуются с платежом.");
            return;
        }
        var available = payment.Amount - Applied(movements) - movements.Where(x => x.Kind == Refund).Sum(x => x.Amount);
        if (e.Kind != Unallocate && e.Amount > available)
            throw new InvalidOperationException("Недостаточно свободных средств. Сначала снимите нужное распределение.");
        if (e.Kind == Refund) return;

        var charge = rows.SingleOrDefault(x => x.Key == e.Charge && (x.Kind == Charge || x.Kind == OpeningDebt))
            ?? throw new InvalidOperationException("Не найдено начисление по этому договору.");
        if (e.Date < charge.Date || (e.Kind == Unallocate && e.Amount > Applied(movements.Where(x => x.Charge == charge.Key)))
            || (e.Kind == Allocate && e.Amount > charge.Amount - Applied(rows.Where(x => x.Charge == charge.Key).ToList())))
            throw new InvalidOperationException("Распределение не соответствует начислению.");
    }
}
