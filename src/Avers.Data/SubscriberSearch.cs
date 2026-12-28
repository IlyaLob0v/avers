using Avers.Domain;
using Microsoft.EntityFrameworkCore;

namespace Avers.Data;

/// <summary>
/// Поиск абонента как на «Рабочем столе» оболочки: по адресу (улица с начала названия, дом, квартира),
/// лицевому счёту, внутреннему коду, ПЖРЭУ, фамилии, номеру договора или телефону. Выполняется в СУБД.
/// </summary>
public static class SubscriberSearch
{
    /// <summary>Меньше цифр — слишком много совпадений.</summary>
    public const int MinPhoneDigits = 5;
    public const int MaxResults = 50;

    public sealed record Match(Subscriber Subscriber, decimal Balance);

    /// <summary>Только поля списка. Локальному клиенту при выборе не нужны даже итоги платежей.</summary>
    public static IQueryable<Match> Results(IQueryable<Subscriber> query, string account, int? dueMonth = null, bool unicode = false) =>
        query.OrderByDescending(s => account != "" && (unicode ? EF.Functions.Collate(s.Account, "pg_unicode_fast") : s.Account).ToLower() == account)
            .ThenBy(s => s.LastName).ThenBy(s => s.Id).Take(MaxResults)
            .Select(s => new Match(new Subscriber
            {
                Id = s.Id,
                Account = s.Account,
                InnerCode = s.InnerCode,
                LastName = s.LastName,
                FirstName = s.FirstName,
                Patronymic = s.Patronymic,
                HouseId = s.HouseId,
                Apartment = s.Apartment,
                Section = s.Section,
                House = new House { Number = s.House.Number, Street = new Street { Name = s.House.Street.Name } }
            }, dueMonth == null ? 0m : s.Payments.Where(p => p.Year * 12 + p.Month <= dueMonth)
                .Sum(p => p.Tariff - (p.Amount ?? 0))));

    public static string PhoneDigits(string? phone) => new((phone ?? "").Where(char.IsAsciiDigit).ToArray());

    /// <summary>Отбор абонентов; <c>Error</c> — что не так с запросом (поле и текст для сотрудника), тогда отбора нет.</summary>
    public static (IQueryable<Subscriber>? Query, string Field, string Error) Where(
        IQueryable<Subscriber> query, SearchMode mode, string? q, string? street, string? house, string? apartment, string? section = null,
        bool unicode = false)
    {
        var text = (q ?? "").Trim().ToLowerInvariant();
        switch (mode)
        {
            case SearchMode.Address:
                var streetName = (street ?? "").Trim().ToLowerInvariant();
                var houseNumber = (house ?? "").Trim().ToLowerInvariant();
                if (streetName.Length == 0 || houseNumber.Length == 0)
                    return (null, "street", "Для поиска по адресу нужны улица и дом.");
                query = query.Where(s =>
                    (unicode ? EF.Functions.Collate(s.House.Street.Name, "pg_unicode_fast") : s.House.Street.Name).ToLower().StartsWith(streetName)
                    && (unicode ? EF.Functions.Collate(s.House.Number, "pg_unicode_fast") : s.House.Number).ToLower() == houseNumber);
                if (!string.IsNullOrWhiteSpace(section))
                {
                    var sectionNumber = section.Trim();
                    query = query.Where(s => s.Section == sectionNumber);
                }
                if (!string.IsNullOrWhiteSpace(apartment))
                {
                    var apt = apartment.Trim();
                    query = query.Where(s => s.Apartment == apt);
                }
                return (query, "", "");
            case SearchMode.Surname:
                if (text.Length == 0)
                    return (null, "q", "Введите фамилию.");
                // Короткую фамилию (Ли, Ким) ищем целиком, иначе по трём буквам нашлись бы сотни.
                return (text.Length < 4
                    ? query.Where(s => (unicode ? EF.Functions.Collate(s.LastName, "pg_unicode_fast") : s.LastName).ToLower() == text)
                    : query.Where(s => (unicode ? EF.Functions.Collate(s.LastName, "pg_unicode_fast") : s.LastName).ToLower().StartsWith(text)), "", "");
            case SearchMode.Phone:
                // Номер звонящего в любой записи: «+7 (983) 623-31-22», «8-983-623-3122» или последние цифры.
                // Код страны (+7 или 8) отбрасывается: сравниваются последние десять цифр.
                var digits = new string(text.Where(char.IsAsciiDigit).ToArray());
                if (digits.Length < MinPhoneDigits)
                    return (null, "q", $"Введите не меньше {MinPhoneDigits} цифр телефона.");
                if (digits.Length > 10)
                    digits = digits[^10..];
                var pattern = $"%{digits}%";
                return (query.Where(s => EF.Functions.Like(PhoneDigits(s.Phone), pattern)), "", "");
            default:
                if (text.Length == 0)
                    return (null, "q", "Введите, что искать.");
                return (mode switch
                {
                    SearchMode.Account => query.Where(s => (unicode ? EF.Functions.Collate(s.Account, "pg_unicode_fast") : s.Account).ToLower().Contains(text)),
                    SearchMode.InnerCode => query.Where(s => (unicode ? EF.Functions.Collate(s.InnerCode, "pg_unicode_fast") : s.InnerCode).ToLower().Contains(text)),
                    SearchMode.Contract => query.Where(s => (unicode ? EF.Functions.Collate(s.ContractNumber, "pg_unicode_fast") : s.ContractNumber).ToLower().Contains(text)),
                    _ => query.Where(s => (unicode ? EF.Functions.Collate(s.PzhreuIndex, "pg_unicode_fast") : s.PzhreuIndex).ToLower().Contains(text)
                        || (unicode ? EF.Functions.Collate(s.PzhreuAccount, "pg_unicode_fast") : s.PzhreuAccount).ToLower().Contains(text))
                }, "", "");
        }
    }
}
