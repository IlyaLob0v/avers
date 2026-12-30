using Avers.Domain;
using Microsoft.EntityFrameworkCore;

namespace Avers.Data;

/// <summary>Приём заявки АДС: одно правило для сервера и учебной базы.</summary>
public static class Tickets
{
    // Отметка относится только к напечатанной версии. Она не должна менять Revision заявки.
    public static string? ConfirmPrint(AversDbContext db, Dictionary<int, long> versions, string who, DateTimeOffset now)
    {
        if (versions.Count is 0 or > TicketQueries.MaxResults)
            return "Выберите заявки для печати.";
        using var tx = db.Database.BeginTransaction();
        foreach (var group in versions.GroupBy(pair => pair.Value).OrderBy(g => g.Key))
        {
            var ids = group.Select(pair => pair.Key).ToArray();
            var revision = group.Key;
            var count = db.Tickets.Where(t => ids.Contains(t.Id) && t.Revision == revision)
                .ExecuteUpdate(set => set.SetProperty(t => t.PrintedRevision, revision));
            if (count != ids.Length)
                return "Заявки изменились. Обновите журнал и распечатайте актуальные наряды. Отметки не сохранены.";
        }
        ChangeLog.Add(db, now, who, "Печать нарядов", $"Заявок: {versions.Count}",
            versions.Select(pair => $"Заявка ID {pair.Key}, версия {pair.Value}").ToList());
        db.SaveChanges();
        tx.Commit();
        return null;
    }

    /// <summary>Исправление адреса не должно оставлять связь с абонентом другой квартиры.</summary>
    public static string? CorrectContact(AversDbContext db, WorkTicket ticket, int? houseId, string? section, string? apartment, string? phone)
    {
        if (section?.Trim().Length > 8) return "Подъезд — до 8 символов.";
        if (apartment?.Trim().Length > 16) return "Квартира — до 16 символов.";
        if (phone?.Trim().Length > 40) return "Телефон — до 40 символов.";
        if (houseId is { } id && !db.Houses.Any(h => h.Id == id)) return "Дом не найден.";
        var targetHouse = houseId ?? ticket.HouseId;
        var targetSection = section?.Trim() ?? ticket.Section;
        var targetApartment = apartment?.Trim() ?? ticket.Apartment;
        if (targetHouse != ticket.HouseId || targetSection != ticket.Section || targetApartment != ticket.Apartment)
        {
            // Неоднозначный адрес и общедомовая заявка остаются без лицевого счёта.
            var matches = targetApartment.Length == 0 ? [] : db.Subscribers.AsNoTracking()
                .Where(s => s.HouseId == targetHouse && s.Section == targetSection && s.Apartment == targetApartment)
                .OrderBy(s => s.Id).Select(s => s.Id).Take(2).ToList();
            ticket.SubscriberId = matches.Count == 1 ? matches[0] : null;
        }
        ticket.HouseId = targetHouse;
        ticket.Section = targetSection;
        ticket.Apartment = targetApartment;
        if (phone is not null) ticket.Phone = phone.Trim();
        return null;
    }

    /// <summary>
    /// Сохраняет заявку со следующим номером. Пустые подъезд, квартира и телефон берутся из карточки абонента.
    /// </summary>
    public static WorkTicket Accept(AversDbContext db, WorkTicket draft) => TryAccept(db, draft, null)!;

    public const string RepeatChanged = "По адресу появилась или изменилась заявка. Проверьте открытые заявки ещё раз.";

    public static WorkTicket? TryAccept(AversDbContext db, WorkTicket draft, int? checkedOpenTicketId)
    {
        // SQLite начинает IMMEDIATE-транзакцию; PostgreSQL блокирует остальных писателей до выдачи номера.
        using var transaction = db.Database.BeginTransaction();
        if (db.Database.IsNpgsql())
            db.Database.ExecuteSqlRaw("LOCK TABLE \"Tickets\" IN SHARE ROW EXCLUSIVE MODE");
        var subscriber = draft.SubscriberId is { } id ? db.Subscribers.AsNoTracking().FirstOrDefault(s => s.Id == id) : null;
        var ticket = new WorkTicket
        {
            Date = draft.Date,
            Time = draft.Time,
            HouseId = draft.HouseId,
            SubscriberId = draft.SubscriberId,
            Section = Clean(draft.Section) ?? subscriber?.Section ?? "",
            Apartment = Clean(draft.Apartment) ?? subscriber?.Apartment ?? "",
            Phone = Clean(draft.Phone) ?? subscriber?.Phone ?? "",
            Kind = draft.Kind,
            Fault = draft.Fault.Trim(),
            Mechanic = draft.Mechanic.Trim(),
            RisersNote = draft.RisersNote.Trim(),
            Status = TicketStatus.Accepted,
            AcceptedBy = draft.AcceptedBy,
            AcceptedByUserId = draft.AcceptedByUserId
        };

        // Повторная проверка под той же блокировкой, что и выдача номера двум диспетчерам.
        if (checkedOpenTicketId is { } expected)
        {
            var latest = db.Tickets.Where(t => t.HouseId == ticket.HouseId && t.Kind == ticket.Kind &&
                t.Status != TicketStatus.Done && t.Apartment.Trim() == ticket.Apartment &&
                (ticket.Section == "" || t.Section.Trim() == "" || t.Section.Trim() == ticket.Section))
                .Max(t => (int?)t.Id) ?? 0;
            if (latest != expected) return null;
        }
        ticket.Number = checked((db.Tickets.Max(t => (int?)t.Number) ?? 0) + 1);
        db.Tickets.Add(ticket);
        db.SaveChanges();
        transaction.Commit();
        return ticket;
    }

    private static string? Clean(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
