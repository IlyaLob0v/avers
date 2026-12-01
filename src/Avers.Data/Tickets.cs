using Avers.Domain;
using Microsoft.EntityFrameworkCore;

namespace Avers.Data;

/// <summary>Приём заявки АДС: одно правило для сервера и учебной базы.</summary>
public static class Tickets
{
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
    public static WorkTicket Accept(AversDbContext db, WorkTicket draft)
    {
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

        // Номер — следующий по порядку; при одновременном приёме уникальный индекс не даст двух одинаковых.
        for (var attempt = 0; ; attempt++)
        {
            ticket.Number = (db.Tickets.Max(t => (int?)t.Number) ?? 0) + 1;
            db.Tickets.Add(ticket);
            try
            {
                db.SaveChanges();
                return ticket;
            }
            catch (DbUpdateException) when (attempt < 3)
            {
                db.Entry(ticket).State = EntityState.Detached;
                ticket.Id = 0;
            }
        }
    }

    private static string? Clean(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
