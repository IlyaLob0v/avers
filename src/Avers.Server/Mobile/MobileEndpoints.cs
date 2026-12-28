using Avers.Contracts;
using Avers.Data;
using Avers.Domain;
using Avers.Server.Auth;
using Avers.Server.Desktop;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Avers.Server.Mobile;

/// <summary>
/// Веб-версия для радиомехаников (REQ-MECH-01/02): поиск дома по улице и номеру и сведения о нём, только чтение.
/// Страница — <c>wwwroot/m/index.html</c>.
/// </summary>
public static class MobileEndpoints
{
    public const int MaxResults = 30;

    public static void MapMobile(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/mobile").WithTags("Телефон механика").RequireAuthorization(Policies.HousesView);

        api.MapGet("/houses", Search);
        api.MapGet("/house-directory", DirectoryPage);
        api.MapGet("/houses/{id:int}", Get);
        api.MapGet("/houses/{id:int}/tickets", Tickets);
        api.MapGet("/schemes/{id:int}", SchemeEndpoints.Screen);
    }

    public sealed record HouseDirectoryPage(int Total, List<HouseDto> Houses);

    private static async Task<Results<Ok<HouseDirectoryPage>, BadRequest>> DirectoryPage(
        AversDbContext db, CancellationToken ct, string? q = null, int offset = 0)
    {
        const int pageSize = 50;
        if (offset < 0 || q?.Length > 200) return TypedResults.BadRequest();

        var matches = db.Houses.AsNoTracking().Select(h => new
        {
            h.Id,
            h.StreetId,
            Street = h.Street.Name,
            h.Number,
            Address = "ул. " + h.Street.Name + ", д. " + h.Number
        });
        var words = (q ?? "").ToLowerInvariant().Replace('ё', 'е').Replace('.', ' ').Replace(',', ' ')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        foreach (var word in words.Distinct())
            matches = db.Search.UseUnicodeCollation
                ? matches.Where(h => EF.Functions.Collate(h.Address, "pg_unicode_fast").ToLower().Replace("ё", "е").Contains(word))
                : matches.Where(h => h.Address.ToLower().Replace("ё", "е").Contains(word));

        // СУБД считает совпадения по улицам. Для естественной сортировки номеров нужны
        // только адреса с улиц, попавших на запрошенную страницу.
        var streets = await matches.GroupBy(h => new { h.StreetId, h.Street })
            .Select(g => new { g.Key.StreetId, g.Key.Street, Count = g.Count() })
            .OrderBy(x => x.Street).ThenBy(x => x.StreetId).ToListAsync(ct);
        var total = streets.Sum(s => s.Count);
        var streetIds = new List<int>();
        var streetStart = 0;
        var firstStreetOffset = 0;
        foreach (var street in streets)
        {
            if (streetStart >= (long)offset + pageSize) break;
            if (streetStart + street.Count > offset)
            {
                if (streetIds.Count == 0) firstStreetOffset = offset - streetStart;
                streetIds.Add(street.StreetId);
            }
            streetStart += street.Count;
        }
        if (streetIds.Count == 0) return TypedResults.Ok(new HouseDirectoryPage(total, []));
        var rows = await matches.Where(h => streetIds.Contains(h.StreetId))
            .Select(h => new HouseDto(h.Id, h.StreetId, h.Number, h.Address)).ToListAsync(ct);
        var byStreet = rows.ToLookup(h => h.StreetId);
        var page = streetIds.SelectMany(id => byStreet[id].OrderBy(h => h.Number, NaturalOrder.Instance).ThenBy(h => h.Id))
            .Skip(firstStreetOffset).Take(pageSize).ToList();
        return TypedResults.Ok(new HouseDirectoryPage(total, page));
    }

    private static async Task<Results<Ok<MobileTicketListDto>, NotFound>> Tickets(
        int id, AversDbContext db, CancellationToken ct)
    {
        if (!await db.Houses.AnyAsync(h => h.Id == id, ct)) return TypedResults.NotFound();
        var query = db.Tickets.AsNoTracking().Where(t => t.HouseId == id && t.Status != TicketStatus.Done);
        var intercoms = db.IntercomTickets.AsNoTracking().Where(t => t.HouseId == id && !t.Done);
        var total = await query.CountAsync(ct) + await intercoms.CountAsync(ct);
        var items = await query.OrderByDescending(t => t.Date).ThenByDescending(t => t.Number).ThenByDescending(t => t.Id)
            .Take(200).Select(t => new MobileTicketDto(t.Id, t.Number, t.Date, t.Section, t.Apartment,
                Billing.KindTitle(t.Kind), t.Fault, t.Mechanic, TicketJournal.StatusText(t.Status), t.Date.AddDays(TicketJournal.DueDays))).ToListAsync(ct);
        var intercomItems = await intercoms.OrderByDescending(t => t.Date).ThenByDescending(t => t.Id).Take(200)
            .Select(t => new MobileTicketDto(t.Id, t.Id, t.Date, t.Entrance.ToString(), "", "Домофон · техническая заявка",
                t.Fault, t.Mechanic, "Принята", null, "Intercom")).ToListAsync(ct);
        return TypedResults.Ok(new MobileTicketListDto(total, items.Concat(intercomItems)
            .OrderByDescending(t => t.Date).ThenByDescending(t => t.Number).ThenBy(t => t.Source).ThenByDescending(t => t.Id).Take(200).ToList()));
    }

    private static async Task<Ok<List<HouseDto>>> Search(
        AversDbContext db, CancellationToken ct, string? street = null, string? house = null)
    {
        var streetName = (street ?? "").Trim().ToLowerInvariant();
        var number = (house ?? "").Trim().ToLowerInvariant();
        if (streetName.Length == 0)
            return TypedResults.Ok(new List<HouseDto>());

        var unicode = db.Search.UseUnicodeCollation;
        var houses = await db.Houses.AsNoTracking().Include(h => h.Street)
            .Where(h => (unicode ? EF.Functions.Collate(h.Street.Name, "pg_unicode_fast") : h.Street.Name).ToLower().StartsWith(streetName)
                && (unicode ? EF.Functions.Collate(h.Number, "pg_unicode_fast") : h.Number).ToLower().StartsWith(number))
            .ToListAsync(ct);
        return TypedResults.Ok(houses
            .OrderBy(h => h.Street.Name).ThenBy(h => h.Number, NaturalOrder.Instance)
            .Take(MaxResults)
            .Select(h => new HouseDto(h.Id, h.StreetId, h.Number, h.AddressLine)).ToList());
    }

    private static async Task<Results<Ok<MobileHouseDto>, NotFound>> Get(int id, AversDbContext db, CancellationToken ct)
    {
        var h = await db.Houses.AsNoTracking().Include(x => x.Street).Include(x => x.Organization).Include(x => x.Schemes)
            .FirstOrDefaultAsync(x => x.Id == id, ct);
        if (h is null)
            return TypedResults.NotFound();

        var schemeIds = h.Schemes.Select(s => s.Id).ToList();
        var withImage = await db.HouseSchemeFiles.Where(f => schemeIds.Contains(f.HouseSchemeId)).Select(f => f.HouseSchemeId).ToListAsync(ct);
        var org = h.Organization ?? new Organization();
        return TypedResults.Ok(new MobileHouseDto(
            h.Id, h.AddressLine, h.Floors, h.Entrances, h.Apartments,
            org.Name, org.Branch, org.Address, org.Phones, org.HeadName, org.HeadPhone, org.EngineerName, org.EngineerPhone,
            h.Antennas, h.AerialCables, h.Amplifiers, h.PowerSupplies, h.TechFloorKey, h.OtherNotes,
            h.OpenFault, h.OpenFaultReason, h.OpenFaultPlannedFix,
            h.Schemes.OrderBy(s => s.Name).Select(s => new MobileSchemeDto(s.Id, s.Name, s.Format, s.UpdatedAt, withImage.Contains(s.Id))).ToList()));
    }
}
