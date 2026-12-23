using Avers.Domain;
using Microsoft.EntityFrameworkCore;

namespace Avers.Data;

/// <summary>
/// Загрузка файла начислений ОЭК за месяц. Квартира ищется по нашему лицевому счёту (поле LS), без него — по счёту ОЭК.
/// Оплата ОЭК ложится в этот месяц квартиры, как в JACK (PayForDate = месяц файла). Уже оплаченный месяц не трогается:
/// строка уходит в расхождения. Повторная загрузка того же файла ничего не меняет.
/// </summary>
public static class OekImport
{
    public const string Source = "ОЭК";

    public static OekImportResult Apply(AversDbContext db, OekImportRequest request, string who, DateTimeOffset at)
    {
        var rows = request.Rows.Select(r => r with
        {
            Account = (r.Account ?? "").Trim(),
            OekAccount = (r.OekAccount ?? "").Trim(),
            Address = r.Address ?? "",
            Apartment = r.Apartment ?? ""
        }).ToList();
        var accounts = rows.Select(r => r.Account).Where(a => a != "").Distinct().ToArray();
        var oekAccounts = rows.Select(r => r.OekAccount).Where(a => a != "").Distinct().ToArray();
        var repeatedOek = rows.GroupBy(r => r.OekAccount).Where(g => g.Skip(1).Any()).Select(g => g.Key).ToHashSet();
        var repeatedLs = rows.Where(r => r.Account != "").GroupBy(r => r.Account)
            .Where(g => g.Skip(1).Any()).Select(g => g.Key).ToHashSet();
        var subscribers = db.Subscribers.Where(s => accounts.Contains(s.Account) || oekAccounts.Contains(s.OekAccount)).ToList();
        var byAccount = subscribers.ToDictionary(s => s.Account);
        var oekGroups = subscribers.Where(s => s.OekAccount != "").GroupBy(s => s.OekAccount).ToList();
        var ambiguousOek = oekGroups.Where(g => g.Skip(1).Any()).Select(g => g.Key).ToHashSet();
        var byOek = oekGroups.Where(g => !ambiguousOek.Contains(g.Key)).ToDictionary(g => g.Key, g => g.First());
        var ids = subscribers.Select(s => s.Id).ToArray();
        var months = db.Payments.Where(p => p.Year == request.Year && p.Month == request.Month && ids.Contains(p.SubscriberId))
            .ToDictionary(p => p.SubscriberId);

        var mismatches = new List<OekMismatch>();
        var toPay = new List<(OekRow Row, Subscriber Subscriber, YearPayment Month)>();
        var paid = new List<(OekRow Row, Subscriber Subscriber, YearPayment Month, DateOnly PaidAt)>();
        int matched = 0, payments = 0, already = 0;
        var total = 0m;
        foreach (var row in rows)
        {
            var s = row.Account != "" ? byAccount.GetValueOrDefault(row.Account) : byOek.GetValueOrDefault(row.OekAccount);
            void Mismatch(decimal? tariff, string problem) =>
                mismatches.Add(new OekMismatch(row.OekAccount, row.Account, row.Address, row.Apartment, row.Accrued, tariff, row.Paid, problem));
            if (s is null)
            {
                Mismatch(null, ambiguousOek.Contains(row.OekAccount) ? "счёт ОЭК указан у нескольких абонентов; нужен лицевой счёт Аверса" : "нет в Аверсе");
                continue;
            }
            matched++;
            if (row.OekAccount.Length is 0 or > 20 || repeatedOek.Contains(row.OekAccount) || repeatedLs.Contains(row.Account))
            {
                Mismatch(null, "отсутствует или некорректен счёт ОЭК либо в месячном файле повторяется счёт");
                continue;
            }
            if ((s.OekAccount != "" && s.OekAccount != row.OekAccount) ||
                (s.OekAccount == "" && (byOek.ContainsKey(row.OekAccount) || ambiguousOek.Contains(row.OekAccount))))
            {
                Mismatch(null, "счёт ОЭК и лицевой счёт Аверса расходятся, привязка и оплата не изменены");
                continue;
            }

            var month = months.GetValueOrDefault(s.Id);
            if (month is null)
            {
                if (row.Accrued != 0 || row.Paid != 0)
                    Mismatch(null, row.Paid > 0 ? "в Аверсе нет начисления за месяц, оплата не загружена" : "в Аверсе нет начисления за месяц");
                continue;
            }
            if (month.Tariff != row.Accrued)
            {
                Mismatch(month.Tariff, "начисление расходится");
                continue;
            }
            if (row.Paid < 0)
            {
                Mismatch(month.Tariff, "отрицательная оплата (возврат) требует разбора бухгалтерией");
                continue;
            }
            if (decimal.Round(row.Paid, 2) != row.Paid || row.Paid > 9_999_999_999.99m)
            {
                Mismatch(month.Tariff, "сумма оплаты выходит за допустимый размер или содержит доли копейки");
                continue;
            }
            if (row.Paid == 0 && (s.OekAccount != "" || month.Amount != null))
                continue;
            if (row.Paid > 0 && (row.PaidAt == null || row.PaidAt == DateOnly.MinValue))
            {
                Mismatch(month.Tariff, "нет даты оплаты (DATE_PAY), платёж и привязка не записаны");
                continue;
            }
            if (month.Source == Source)
            {
                if (month.Amount == row.Paid && month.PaidAt == row.PaidAt)
                    already++;
                else
                    Mismatch(month.Tariff, "в месяце уже есть другая оплата ОЭК, нужна сверка");
                continue;
            }
            if (month.Amount is not null)
            {
                Mismatch(month.Tariff, $"месяц уже оплачен в Аверсе: {month.Amount:0.00} ({month.Source}), оплата ОЭК не загружена");
                continue;
            }
            toPay.Add((row, s, month));
        }

        // Месяцы прочитаны в начале, а кассир мог внести оплату, пока шла загрузка. Поэтому, как в Payments.Record,
        // условие Amount == null — в самом UPDATE: месяц, оплаченный кассиром, уходит в расхождения, а не затирается.
        var writeIds = toPay.Select(p => p.Subscriber.Id).Distinct().Order().ToArray();
        using var transaction = db.Database.BeginTransaction();
        // Одновременные загрузки могут предложить один новый номер ОЭК разным лицевым счетам.
        if (db.Database.IsNpgsql() && toPay.Any(p => p.Subscriber.OekAccount == ""))
            db.Database.ExecuteSqlRaw("SELECT pg_advisory_xact_lock(72615001)");
        foreach (var id in writeIds) Payments.LockSubscriber(db, id);
        var current = db.Subscribers.AsNoTracking().Where(s => writeIds.Contains(s.Id) || oekAccounts.Contains(s.OekAccount))
            .Select(s => new { s.Id, s.Account, s.OekAccount }).ToDictionary(s => s.Id);
        var assigned = current.Values.Where(s => s.OekAccount != "").Select(s => s.OekAccount).ToHashSet();
        foreach (var (row, s, month) in toPay)
        {
            if (!current.TryGetValue(s.Id, out var card) || card.Account != s.Account || card.OekAccount != s.OekAccount ||
                (s.OekAccount == "" && assigned.Contains(row.OekAccount)))
            {
                mismatches.Add(new OekMismatch(row.OekAccount, row.Account, row.Address, row.Apartment, row.Accrued, month.Tariff, row.Paid,
                    "привязка счёта изменилась во время загрузки, нужна повторная сверка"));
                continue;
            }
            if (row.Paid == 0)
            {
                if (db.Payments.Any(p => p.Id == month.Id && p.Revision == month.Revision && p.Amount == null))
                    s.OekAccount = row.OekAccount;
                else
                    mismatches.Add(new OekMismatch(row.OekAccount, row.Account, row.Address, row.Apartment, row.Accrued, month.Tariff, 0,
                        "начисление изменено, привязка не сохранена"));
                continue;
            }
            var paidAt = row.PaidAt!.Value;
            var updated = db.Payments
                .Where(p => p.Id == month.Id && p.Amount == null && p.Revision == month.Revision)
                .ExecuteUpdate(u => u
                    .SetProperty(p => p.Revision, p => p.Revision + 1)
                    .SetProperty(p => p.Amount, row.Paid)
                    .SetProperty(p => p.PaidAt, paidAt)
                    .SetProperty(p => p.ImportedFromJack, false)
                    .SetProperty(p => p.Source, Source)
                    .SetProperty(p => p.RecordedBy, "Файл ОЭК"));
            if (updated == 0)
            {
                var now = db.Payments.AsNoTracking().SingleOrDefault(p => p.Id == month.Id);
                mismatches.Add(new OekMismatch(row.OekAccount, row.Account, row.Address, row.Apartment, row.Accrued, month.Tariff, row.Paid,
                    now is null ? "начисление удалено при изменении договора, оплата ОЭК не загружена"
                    : now.Amount is null ? "начисление изменено, проверьте месяц перед повторной загрузкой"
                    : $"месяц уже оплачен в Аверсе: {now.Amount:0.00} ({now.Source}), оплата ОЭК не загружена"));
                continue;
            }
            s.OekAccount = row.OekAccount;
            db.Subscribers
                .Where(x => x.Id == s.Id && (x.LastPaymentDate == null || x.LastPaymentDate < paidAt))
                .ExecuteUpdate(u => u.SetProperty(x => x.LastPaymentDate, paidAt));
            paid.Add((row, s, month, paidAt));
            payments++;
            total += row.Paid;
        }

        ChangeLog.Add(db, at, who, "Загрузка файла ОЭК", $"за {request.Month:00}.{request.Year}",
            [$"Строк: {request.Rows.Count}, найдено квартир: {matched}", $"Загружено оплат: {payments} на {total:0.00}",
             $"Уже были загружены: {already}", $"Расхождений: {mismatches.Count}"]);
        var lastDates = db.Subscribers.AsNoTracking().Where(s => ids.Contains(s.Id)).ToDictionary(s => s.Id, s => s.LastPaymentDate);
        foreach (var s in subscribers)
        {
            var date = db.Entry(s).Property(x => x.LastPaymentDate);
            date.CurrentValue = date.OriginalValue = lastDates[s.Id];
        }
        db.SaveChanges();
        transaction.Commit();

        // ExecuteUpdate идёт мимо загруженных в контекст записей: приводим их к тому, что теперь в базе.
        foreach (var (row, s, month, paidAt) in paid)
        {
            month.Amount = row.Paid;
            month.PaidAt = paidAt;
            month.ImportedFromJack = false;
            month.Source = Source;
            month.RecordedBy = "Файл ОЭК";
            db.Entry(month).Reload();
            if (s.LastPaymentDate is null || s.LastPaymentDate < paidAt)
                s.LastPaymentDate = paidAt;
        }
        db.ChangeTracker.AcceptAllChanges();
        return new OekImportResult(request.Rows.Count, matched, payments, total, already, mismatches);
    }
}

/// <summary>Строка файла начислений ОЭК по услуге «Антенна» (nachMMYYYY_an): одна на лицевой счёт ОЭК.</summary>
public sealed record OekRow(
    string OekAccount,
    string Account,
    string Address,
    string Apartment,
    decimal Accrued,
    decimal Paid,
    DateOnly? PaidAt);

/// <summary>Файл ОЭК за месяц: оплаты ложатся в этот месяц лицевого счёта.</summary>
public sealed record OekImportRequest(int Year, int Month, List<OekRow> Rows);

/// <summary>Строка файла, которую надо разобрать вручную: квартиры нет, начисление расходится или оплата не загружена.</summary>
public sealed record OekMismatch(string OekAccount, string Account, string Address, string Apartment,
    decimal OekAccrued, decimal? AversTariff, decimal OekPaid, string Problem);

public sealed record OekImportResult(int Rows, int Matched, int Payments, decimal PaidTotal, int AlreadyLoaded, List<OekMismatch> Mismatches);
