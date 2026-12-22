using System.Globalization;
using Avers.Domain;
using Microsoft.EntityFrameworkCore;

namespace Avers.Data;

/// <summary>Чтение и запись общих настроек (таблица Settings).</summary>
public static class Settings
{
    internal static async Task<(int WarningMonths, decimal ConfirmFrom)> PaymentThresholdsAsync(AversDbContext db, CancellationToken ct)
    {
        var values = await db.Settings.AsNoTracking()
            .Where(s => s.Key == AppSetting.PaymentWarningMonths || s.Key == AppSetting.PaymentConfirmFrom)
            .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
        return (ParseWarningMonths(values.GetValueOrDefault(AppSetting.PaymentWarningMonths)),
            ParseConfirmFrom(values.GetValueOrDefault(AppSetting.PaymentConfirmFrom)));
    }

    /// <summary>Через сколько месяцев без оплаты карточка подсвечивается жёлтым.</summary>
    public static int PaymentWarningMonths(AversDbContext db)
    {
        var raw = db.Settings.AsNoTracking().Where(x => x.Key == AppSetting.PaymentWarningMonths)
            .Select(x => x.Value).FirstOrDefault();
        return ParseWarningMonths(raw);
    }

    private static int ParseWarningMonths(string? raw) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var months)
               && PaymentAge.IsValidThreshold(months)
            ? months
            : PaymentAge.DefaultWarningMonths;

    /// <summary>Меняет порог для всех рабочих мест; правка попадает в журнал изменений.</summary>
    public static void SetPaymentWarningMonths(AversDbContext db, int months, string who, DateTimeOffset at)
    {
        if (!PaymentAge.IsValidThreshold(months))
            throw new ArgumentOutOfRangeException(nameof(months), months,
                $"Порог — от {PaymentAge.MinWarningMonths} до {PaymentAge.MaxWarningMonths} месяцев.");

        ChangeLog.Add(db, at, who, "Настройки", "все рабочие места",
            ChangeLog.Diff(("Жёлтая подсветка, мес. без оплаты", PaymentWarningMonths(db), months)));
        var value = months.ToString(CultureInfo.InvariantCulture);
        var row = db.Settings.FirstOrDefault(x => x.Key == AppSetting.PaymentWarningMonths);
        if (row is null)
            db.Settings.Add(new AppSetting { Key = AppSetting.PaymentWarningMonths, Value = value });
        else
            row.Value = value;
        db.SaveChanges();
    }

    /// <summary>С какой суммы оплату надо подтвердить.</summary>
    public static decimal PaymentConfirmFrom(AversDbContext db)
    {
        var raw = db.Settings.AsNoTracking().Where(x => x.Key == AppSetting.PaymentConfirmFrom)
            .Select(x => x.Value).FirstOrDefault();
        return ParseConfirmFrom(raw);
    }

    private static decimal ParseConfirmFrom(string? raw) =>
        decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) && amount > 0
            ? amount
            : AppSetting.DefaultPaymentConfirmFrom;

    public static void SetPaymentConfirmFrom(AversDbContext db, decimal amount, string who, DateTimeOffset at)
    {
        if (amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(amount), amount, "Порог подтверждения — больше 0 ₽.");

        ChangeLog.Add(db, at, who, "Настройки", "все рабочие места",
            ChangeLog.Diff(("Подтверждение оплаты от, ₽", PaymentConfirmFrom(db), amount)));
        var value = amount.ToString(CultureInfo.InvariantCulture);
        var row = db.Settings.FirstOrDefault(x => x.Key == AppSetting.PaymentConfirmFrom);
        if (row is null)
            db.Settings.Add(new AppSetting { Key = AppSetting.PaymentConfirmFrom, Value = value });
        else
            row.Value = value;
        db.SaveChanges();
    }
}
