using Avers.Domain;
using Microsoft.EntityFrameworkCore;

namespace Avers.Data;

/// <summary>
/// Всё, что настольная программа держит в памяти после входа. Таблицы читаются плоско, по сети
/// уходят без связей, а связываются по ключам в <see cref="Link"/> уже на месте.
/// Абонентов со счетами здесь нет: их грузят по дому (<see cref="HouseSubscribers"/>).
/// Заявок тоже нет: журнал, сводки и квартиру заявки программа запрашивает частями (<see cref="TicketQueries"/>).
/// </summary>
public sealed class AversSnapshot
{
    public int PaymentWarningMonths { get; set; } = PaymentAge.DefaultWarningMonths;
    public decimal PaymentConfirmFrom { get; set; } = AppSetting.DefaultPaymentConfirmFrom;
    public List<Organization> Organizations { get; set; } = [];
    public List<Street> Streets { get; set; } = [];
    public List<House> Houses { get; set; } = [];
    public List<HouseScheme> Schemes { get; set; } = [];
    public List<PprEntry> Ppr { get; set; } = [];
    public List<IntercomPanel> Intercoms { get; set; } = [];
    public List<Mechanic> Mechanics { get; set; } = [];
    public List<Material> Materials { get; set; } = [];

    public static async Task<AversSnapshot> LoadAsync(AversDbContext db, UserRole role, CancellationToken ct = default)
    {
        var canSeeTechnical = RoleCatalog.Can(role, AppModule.Anten, out _);
        var limits = await Settings.PaymentThresholdsAsync(db, ct);
        var snapshot = new AversSnapshot
        {
            PaymentWarningMonths = limits.WarningMonths,
            PaymentConfirmFrom = limits.ConfirmFrom,
            Organizations = canSeeTechnical ? await db.Organizations.AsNoTracking().ToListAsync(ct) : [],
            Streets = await db.Streets.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct),
            Houses = canSeeTechnical ? await db.Houses.AsNoTracking().ToListAsync(ct) : await db.Houses.AsNoTracking()
                .Select(h => new House
                {
                    Id = h.Id,
                    StreetId = h.StreetId,
                    Number = h.Number,
                    Serviced = h.Serviced,
                    PzhreuIndex = h.PzhreuIndex,
                    PzhreuAccount = h.PzhreuAccount,
                    Apartments = h.Apartments,
                    Entrances = h.Entrances
                }).ToListAsync(ct),
            Schemes = RoleCatalog.Can(role, AppModule.Scheme, out _) ? await db.HouseSchemes.AsNoTracking().ToListAsync(ct) : [],
            Ppr = canSeeTechnical ? await db.PprEntries.AsNoTracking().ToListAsync(ct) : [],
            Intercoms = canSeeTechnical ? await db.IntercomPanels.AsNoTracking().ToListAsync(ct) : []
        };
        // Радиомеханики (телефоны, адреса) и материалы нужны заявкам и словарю; Читателю и юристу — нет.
        if (RoleCatalog.Can(role, AppModule.Disp, out _) || RoleCatalog.Can(role, AppModule.Phonebook, out _))
        {
            snapshot.Mechanics = await db.Mechanics.AsNoTracking().OrderBy(x => x.FullName).ToListAsync(ct);
            snapshot.Materials = await db.Materials.AsNoTracking().ToListAsync(ct);
        }
        return snapshot;
    }

    /// <summary>Расставляет навигационные свойства по ключам.</summary>
    public AversSnapshot Link()
    {
        var streets = Streets.ToDictionary(x => x.Id);
        var organizations = Organizations.ToDictionary(x => x.Id);

        var schemes = Schemes.ToLookup(x => x.HouseId);
        var ppr = Ppr.ToLookup(x => x.HouseId);
        var intercoms = Intercoms.ToLookup(x => x.HouseId);
        foreach (var h in Houses)
        {
            h.Street = streets[h.StreetId];
            h.Organization = h.OrganizationId is { } org ? organizations.GetValueOrDefault(org) : null;
            h.Schemes = schemes[h.Id].ToList();
            h.Ppr = ppr[h.Id].OrderBy(x => x.Year).ThenBy(x => x.Month).ToList();
            h.Intercoms = intercoms[h.Id].OrderBy(x => x.Entrance).ToList();
        }
        return this;
    }
}
