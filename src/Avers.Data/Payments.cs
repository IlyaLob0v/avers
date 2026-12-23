using Avers.Domain;
using Microsoft.EntityFrameworkCore;

namespace Avers.Data;

/// <summary>Внесение оплаты, как кнопка «Внести оплату»: одно правило для сервера и учебной базы.</summary>
public static class Payments
{
    public const string DefaultSource = "Касса";
    // Соответствует numeric(12,2) рабочего счёта в PostgreSQL.
    public const decimal MaxAmount = 9_999_999_999.99m;

    // Вызывается внутри транзакции: касса, отмена, договор и ОЭК блокируют абонента в одном порядке.
    internal static void LockSubscriber(AversDbContext db, int subscriberId) => db.Subscribers.Where(s => s.Id == subscriberId)
        .ExecuteUpdate(u => u.SetProperty(s => s.LastPaymentDate, s => s.LastPaymentDate));

    /// <summary>
    /// Оплата месяца <paramref name="month"/>, а без него — первого неоплаченного месяца года; сумма null — по тарифу.
    /// Оплаченным месяц считается, когда сумма заполнена, в том числе 0 ₽ — так в текущем коде
    /// (вопрос к бухгалтерии открыт, docs/07-open-questions.md). Возвращает месяц или текст ошибки.
    /// </summary>
    public static async Task<(YearPayment? Payment, string? Error)> RecordAsync(AversDbContext db, Subscriber subscriber, int year, int? month,
        decimal? amount, DateOnly paidAt, string? source, string? payerName, string recordedBy, string who, DateTimeOffset at,
        Action<YearPayment>? recordReceipt = null, CancellationToken ct = default)
    {
        var months = db.Payments.Where(p => p.SubscriberId == subscriber.Id && p.Year == year);
        var target = month is { } m
            ? await months.FirstOrDefaultAsync(p => p.Month == m, ct)
            : await months.Where(p => p.Amount == null).OrderBy(p => p.Month).FirstOrDefaultAsync(ct);
        if (target is null)
            return (null, month is null ? $"Все месяцы {year} уже оплачены." : $"За {month:00}.{year} у абонента нет начисления.");
        if (target.Amount is not null)
            return (null, $"Месяц {target.Month:00}.{target.Year} уже оплачен.");

        var paid = amount ?? target.Tariff;
        if (paid < 0 || paid > MaxAmount || decimal.Round(paid, 2) != paid)
            return (null, "Сумма — от 0 до 9 999 999 999,99 ₽, не больше двух знаков после запятой.");
        source = string.IsNullOrWhiteSpace(source) ? DefaultSource : source.Trim();
        payerName = string.IsNullOrWhiteSpace(payerName) ? null : payerName.Trim();

        // Условие Amount == null в самом UPDATE: если два кассира внесут один месяц одновременно,
        // пройдёт только первый.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Та же блокировка, что в LockSubscriber. Дату обновляем сразу, при конфликте транзакция откатится.
        await db.Subscribers.Where(s => s.Id == subscriber.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.LastPaymentDate,
                s => s.LastPaymentDate == null || s.LastPaymentDate < paidAt ? paidAt : s.LastPaymentDate), ct);
        var updated = await db.Payments
            .Where(p => p.Id == target.Id && p.Amount == null && p.Revision == target.Revision)
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.Revision, p => p.Revision + 1)
                .SetProperty(p => p.Amount, paid)
                .SetProperty(p => p.PaidAt, paidAt)
                .SetProperty(p => p.ImportedFromJack, false)
                .SetProperty(p => p.Source, source)
                .SetProperty(p => p.RecordedBy, recordedBy)
                .SetProperty(p => p.PayerName, payerName), ct);
        if (updated == 0)
            return (null, $"Месяц {target.Month:00}.{target.Year} уже оплачен.");

        ChangeLog.Add(db, at, who, $"Оплата за {target.Month:00}.{target.Year}", ChangeLog.Account(subscriber), ChangeLog.Diff(
            ("Сумма", target.Amount, paid),
            ("Дата оплаты", target.PaidAt, paidAt),
            ("Источник", target.Source, source),
            ("Плательщик", target.PayerName, payerName)));
        // ExecuteUpdate идёт мимо отслеживаемых объектов. Чек строим из записанных значений.
        await db.Entry(target).ReloadAsync(ct);
        await db.Entry(subscriber).ReloadAsync(ct);
        recordReceipt?.Invoke(target);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (target, null);
    }
}
