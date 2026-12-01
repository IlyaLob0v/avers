using Avers.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Avers.Data;

/// <summary>Правка идентичности абонента сохраняет его Id и связанные оплаты, заявки и документы.</summary>
public static class SubscriberIdentityEdits
{
    public static string? Error(AversDbContext db, int subscriberId, Subscriber draft)
    {
        if (string.IsNullOrWhiteSpace(draft.LastName) || draft.LastName.Trim().Length > 80
            || draft.FirstName.Trim().Length > 80 || draft.Patronymic.Trim().Length > 80)
            return "Фамилия или название обязательны; каждое поле ФИО — до 80 символов.";
        if (draft.Phone.Trim().Length > 40) return "Телефон — до 40 символов.";
        var account = draft.Account.Trim();
        if (account.Length is 0 or > 32) return "Лицевой счёт — от 1 до 32 символов.";
        if (draft.PzhreuIndex.Trim().Length > 16 || draft.PzhreuAccount.Trim().Length > 40 || draft.OekAccount.Trim().Length > 20)
            return "Индекс ПЖРЭУ — до 16 символов, счёт ПЖРЭУ — до 40, счёт ОЭК — до 20.";
        return db.Subscribers.Any(s => s.Id != subscriberId && s.Account == account)
            ? $"Лицевой счёт {account} уже есть у другого абонента." : null;
    }

    public static void Apply(Subscriber subscriber, Subscriber draft, List<string> changes)
    {
        changes.AddRange(ChangeLog.Diff(
            ("Фамилия / организация", subscriber.LastName, draft.LastName),
            ("Имя", subscriber.FirstName, draft.FirstName), ("Отчество", subscriber.Patronymic, draft.Patronymic),
            ("Телефон", subscriber.Phone, draft.Phone), ("Лицевой счёт", subscriber.Account, draft.Account),
            ("Индекс ПЖРЭУ", subscriber.PzhreuIndex, draft.PzhreuIndex),
            ("Счёт ПЖРЭУ", subscriber.PzhreuAccount, draft.PzhreuAccount), ("Счёт ОЭК", subscriber.OekAccount, draft.OekAccount)));
        subscriber.LastName = draft.LastName.Trim();
        subscriber.FirstName = draft.FirstName.Trim();
        subscriber.Patronymic = draft.Patronymic.Trim();
        subscriber.Phone = draft.Phone.Trim();
        subscriber.Account = draft.Account.Trim();
        subscriber.PzhreuIndex = draft.PzhreuIndex.Trim();
        subscriber.PzhreuAccount = draft.PzhreuAccount.Trim();
        subscriber.OekAccount = draft.OekAccount.Trim();
    }

    public static bool IsAccountConflict(DbUpdateException exception) => exception.InnerException is
        PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_Subscribers_Account" }
        || exception.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 } sqlite
            && sqlite.Message.Contains("Subscribers.Account", StringComparison.Ordinal);
}
