using Avers.Contracts;
using Avers.Data;
using Avers.Domain;
using Microsoft.EntityFrameworkCore;

namespace Avers.Desktop.Data;

/// <summary>Учебная база SQLite на этом компьютере: у каждого сотрудника своя. Рабочая дата — сегодня, в тестах — дата учебных данных.</summary>
public sealed class LocalStore(IDbContextFactory<AversDbContext> db, DateOnly today) : IAversStore
{
    public bool IsShared => false;

    public string Title => "учебная база на этом компьютере";

    public Uri? MapAddress(int? houseId) => null;

    public DateOnly Today => today;

    /// <summary>Кто вошёл — для журнала изменений.</summary>
    private int _userId;

    public IReadOnlyList<AppUser> LoginUsers()
    {
        using var ctx = db.CreateDbContext();
        return ctx.Users.AsNoTracking().Where(x => !x.IsDisabled).OrderBy(x => x.Login).ToList();
    }

    public Task<AppUser> SignInAsync(string login, string password)
    {
        using var ctx = db.CreateDbContext();
        var user = ctx.Users.AsNoTracking().FirstOrDefault(u => u.Login == login && !u.IsDisabled)
                   ?? throw new StoreException("Выберите пользователя.");
        if (!Password.Verify(user, password))
            throw new StoreException("Неверный пароль. Для учебной базы пароль у всех: avers");
        _userId = user.Id;
        return Task.FromResult(user);
    }

    public void SignOut() { }

    public async Task<AversSnapshot> LoadAsync(AppUser user)
    {
        using var ctx = db.CreateDbContext();
        return (await AversSnapshot.LoadAsync(ctx, user.Role)).Link();
    }

    public async Task<HouseSubscribers> LoadHouseDataAsync(int houseId, int? subscriberId, bool afterPayment)
    {
        using var ctx = db.CreateDbContext();
        return await HouseSubscribers.LoadAsync(ctx, houseId, subscriberId,
            includeSettings: afterPayment, selectedOnly: afterPayment && subscriberId != null);
    }

    public Task<List<SubscriberMatch>> FindSubscribersAsync(SearchMode mode, string query, string street, string house, string apartment, string section)
    {
        using var ctx = db.CreateDbContext();
        var (found, _, error) = SubscriberSearch.Where(ctx.Subscribers.AsNoTracking(), mode, query, street, house, apartment, section);
        if (found is null)
            throw new StoreException(error);
        if (mode == SearchMode.Account)
        {
            var exact = ctx.Subscribers.AsNoTracking().Where(s => s.Account == query.Trim());
            if (exact.Any()) found = exact;
        }
        var account = mode == SearchMode.Account ? query.Trim().ToLowerInvariant() : "";
        var matches = SubscriberSearch.Results(found, account).AsEnumerable().Select(x => x.Subscriber)
            .Select(s => new SubscriberMatch(s.Id, s.HouseId, s.Account, s.FullName, s.House.AddressLine, s.Apartment, s.Section)).ToList();
        return Task.FromResult(matches);
    }

    public Task<Debts> LoadDebtsAsync(DebtorFilter? filter = null, int offset = 0, bool all = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var ctx = db.CreateDbContext();
        return Task.FromResult(Debts.Load(ctx, Today, filter, offset, all));
    }

    public Task<Dictionary<int, decimal>> LoadDebtTotalsAsync()
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(Debts.LoadHouseTotals(ctx, Today));
    }

    public Task<SubscriberArchive> LoadArchiveAsync(int subscriberId, int? year = null, int offset = 0)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(SubscriberArchive.Load(ctx, subscriberId, year, offset));
    }

    public Task<AccountingReport> LoadAccountingAsync(int year, int month)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(AccountingReport.Load(ctx, year, month));
    }

    public async Task<PaymentDto> RecordPaymentAsync(int subscriberId, RecordPaymentRequest request, AppUser user)
    {
        using var ctx = db.CreateDbContext();
        var subscriber = ctx.Subscribers.First(s => s.Id == subscriberId);
        var (p, error) = await Payments.RecordAsync(ctx, subscriber, request.Year, request.Month, request.Amount,
            request.PaidAt ?? Today, request.Source, request.PayerName, user.DisplayName,
            ChangeLog.Who(ctx, user.Id), DateTimeOffset.UtcNow);
        return p is null
            ? throw new StoreException(error!)
            : new PaymentDto(p.Id, p.Year, p.Month, p.Tariff, p.Amount, p.PaidAt, p.Source, true, p.RecordedBy, p.PayerName, p.Revision);
    }

    public Task<List<IntercomTicket>> LoadIntercomTicketsAsync(int houseId)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(Intercoms.Tickets(ctx, houseId));
    }

    public Task SaveCourtCaseAsync(int subscriberId, CourtCase draft) =>
        EditPhonebook((ctx, who) => CourtCases.Save(ctx, subscriberId, draft, who, DateTimeOffset.UtcNow));

    public Task<List<CourtCase>> LoadCourtCasesAsync(int subscriberId)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(CourtCases.Load(ctx, subscriberId));
    }

    public Task CancelPaymentAsync(int subscriberId, int paymentId, long revision) =>
        EditPhonebook((ctx, who) => PaymentCancellation.Cancel(ctx, subscriberId, paymentId, who, DateTimeOffset.UtcNow, revision));

    public Task<OekImportResult> ImportOekAsync(OekImportRequest request)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(OekImport.Apply(ctx, request, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow));
    }

    public Task SaveContractAsync(int subscriberId, UpdateContractRequest request)
    {
        using var ctx = db.CreateDbContext();
        var s = ctx.Subscribers.First(x => x.Id == subscriberId);
        var identity = request.Identity is { } details ? new Subscriber
        {
            LastName = details.LastName ?? "",
            FirstName = details.FirstName ?? "",
            Patronymic = details.Patronymic ?? "",
            Phone = details.Phone ?? "",
            Account = details.Account ?? "",
            PzhreuIndex = details.PzhreuIndex ?? "",
            PzhreuAccount = details.PzhreuAccount ?? "",
            OekAccount = details.OekAccount ?? ""
        } : null;
        if (identity is not null && SubscriberIdentityEdits.Error(ctx, subscriberId, identity) is { } error)
            throw new StoreException(error);
        var draft = new Subscriber
        {
            ContractNumber = request.ContractNumber ?? "",
            ContractDate = request.ContractDate,
            ContractTerminated = request.ContractTerminated,
            ContractHolder = request.ContractHolder ?? "",
            Notes = request.Notes ?? "",
            Benefit = request.Benefit ?? Subscriber.NoBenefit,
            IsLegalEntity = request.LegalEntity is not null,
            Inn = request.LegalEntity?.Inn ?? "",
            Kpp = request.LegalEntity?.Kpp ?? "",
            Ogrn = request.LegalEntity?.Ogrn ?? "",
            LegalAddress = request.LegalEntity?.Address ?? "",
            Director = request.LegalEntity?.Director ?? ""
        };
        try
        {
            SubscriberContracts.Save(ctx, s, draft, Today, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow, identity, request.CardRevision);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new StoreException("Карточка абонента изменилась.", concurrentEdit: true);
        }
        catch (DbUpdateException e) when (SubscriberIdentityEdits.IsAccountConflict(e))
        {
            throw new StoreException("Лицевой счёт уже есть у другого абонента. Обновите карточку.");
        }
        return Task.CompletedTask;
    }

    public Task AddApartmentAsync(Subscriber draft, decimal tariff) =>
        EditPhonebook((ctx, who) => Apartments.Add(ctx, draft, tariff, Today, who, DateTimeOffset.UtcNow));

    public Task SetPaymentWarningMonthsAsync(int months)
    {
        using var ctx = db.CreateDbContext();
        Settings.SetPaymentWarningMonths(ctx, months, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    public Task SetPaymentConfirmFromAsync(decimal amount)
    {
        using var ctx = db.CreateDbContext();
        Settings.SetPaymentConfirmFrom(ctx, amount, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    public Task<int> ChangeTariffAsync(TariffChangeRequest r)
    {
        using var ctx = db.CreateDbContext();
        var (error, months) = Tariffs.Change(ctx, r.Year, r.Month, r.Tariff, r.HouseId, r.SubscriberId,
            ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow);
        return error is null ? Task.FromResult(months) : throw new StoreException(error);
    }

    public Task<int> OpenYearAsync(int year)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(Accruals.OpenYear(ctx, year, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow));
    }

    public Task SaveHousePassportAsync(int houseId, HousePassportRequest request)
    {
        using var ctx = db.CreateDbContext();
        HousePassport.Save(ctx, houseId, new House
        {
            Antennas = request.Antennas ?? "",
            AerialCables = request.AerialCables ?? "",
            Amplifiers = request.Amplifiers ?? "",
            PowerSupplies = request.PowerSupplies ?? "",
            TechFloorKey = request.TechFloorKey ?? "",
            OtherNotes = request.OtherNotes ?? "",
            OpenFault = request.OpenFault,
            OpenFaultReason = request.OpenFaultReason,
            OpenFaultPlannedFix = request.OpenFaultPlannedFix,
            Organization = request.Organization is { } o
                ? new Organization { Name = o.Name ?? "", Branch = o.Branch ?? "", Address = o.Address ?? "", Phones = o.Phones ?? "", HeadName = o.HeadName ?? "", EngineerName = o.EngineerName ?? "" }
                : null
        }, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow, request.Revision, request.OrganizationRevision);
        return Task.CompletedTask;
    }

    public Task<byte[]?> LoadSchemeFileAsync(int schemeId)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(SchemeFiles.Content(ctx, schemeId));
    }

    public Task AddSchemeAsync(int houseId, AddSchemeRequest request)
    {
        using var ctx = db.CreateDbContext();
        var house = ctx.Houses.Include(x => x.Street).First(x => x.Id == houseId);
        SchemeFiles.Add(ctx, house, request.Name, request.Content, Today, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    public Task ReplaceSchemeFileAsync(int schemeId, byte[] content)
    {
        using var ctx = db.CreateDbContext();
        var scheme = ctx.HouseSchemes.Include(x => x.House).ThenInclude(h => h.Street).First(x => x.Id == schemeId);
        SchemeFiles.Replace(ctx, scheme, content, Today, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    public Task RenameSchemeAsync(int schemeId, string name)
    {
        using var ctx = db.CreateDbContext();
        var scheme = ctx.HouseSchemes.Include(x => x.House).ThenInclude(h => h.Street).First(x => x.Id == schemeId);
        SchemeFiles.Rename(ctx, scheme, name, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    public Task DeleteSchemeAsync(int schemeId)
    {
        using var ctx = db.CreateDbContext();
        var scheme = ctx.HouseSchemes.Include(x => x.House).ThenInclude(h => h.Street).First(x => x.Id == schemeId);
        SchemeFiles.Delete(ctx, scheme, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    public Task<List<DocumentInfo>> LoadDocumentsAsync(int subscriberId)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(SubscriberDocuments.List(ctx, subscriberId));
    }

    public Task<byte[]?> LoadDocumentFileAsync(int documentId)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(SubscriberDocuments.File(ctx, documentId)?.Content);
    }

    public Task AddDocumentAsync(int subscriberId, AddDocumentRequest request)
    {
        using var ctx = db.CreateDbContext();
        var subscriber = ctx.Subscribers.First(x => x.Id == subscriberId);
        SubscriberDocuments.Add(ctx, subscriber, request.Kind, request.Name, request.Content, Today, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    public Task DeleteDocumentAsync(int documentId)
    {
        using var ctx = db.CreateDbContext();
        SubscriberDocuments.Delete(ctx, documentId, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    public Task<List<DocumentInfo>> LoadContractDocumentsAsync(int subscriberId)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(SubscriberDocuments.List(ctx, subscriberId, SubscriberDocuments.ContractKind));
    }

    public Task<byte[]?> LoadContractDocumentFileAsync(int documentId)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(SubscriberDocuments.File(ctx, documentId, SubscriberDocuments.ContractKind)?.Content);
    }

    public Task AddContractDocumentAsync(int subscriberId, AddDocumentRequest request)
    {
        if (request.Kind != SubscriberDocuments.ContractKind)
            throw new StoreException("В этом разделе можно добавлять только сканы договора.");
        if (SubscriberDocuments.Check(request.Kind, request.Name, request.Content) is { } error)
            throw new StoreException(error);
        return AddDocumentAsync(subscriberId, request);
    }

    public Task DeleteContractDocumentAsync(int documentId)
    {
        using var ctx = db.CreateDbContext();
        SubscriberDocuments.Delete(ctx, documentId, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow, SubscriberDocuments.ContractKind);
        return Task.CompletedTask;
    }

    public Task SaveIntercomPanelAsync(int houseId, IntercomPanel draft)
    {
        using var ctx = db.CreateDbContext();
        return Check(Intercoms.SavePanel(ctx, houseId, draft, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow));
    }

    public Task AddIntercomTicketAsync(int houseId, IntercomTicket draft)
    {
        using var ctx = db.CreateDbContext();
        return Check(Intercoms.AddTicket(ctx, houseId, draft, Today, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow));
    }

    public Task CloseIntercomTicketAsync(int ticketId)
    {
        using var ctx = db.CreateDbContext();
        return Check(Intercoms.MarkDone(ctx, ticketId, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow));
    }

    private static Task Check(string? error) => error is null ? Task.CompletedTask : throw new StoreException(error);

    public Task SaveStreetAsync(Street draft) => EditPhonebook((ctx, who) => Phonebook.SaveStreet(ctx, draft, who, DateTimeOffset.UtcNow));

    public Task DeleteStreetAsync(int id) => EditPhonebook((ctx, who) => Phonebook.DeleteStreet(ctx, id, who, DateTimeOffset.UtcNow));

    public Task SaveHouseAsync(House draft) => EditPhonebook((ctx, who) => Phonebook.SaveHouse(ctx, draft, who, DateTimeOffset.UtcNow));

    public Task DeleteHouseAsync(int id, long revision) => EditPhonebook((ctx, who) => Phonebook.DeleteHouse(ctx, id, who, DateTimeOffset.UtcNow, revision));

    public Task SaveOrganizationAsync(Organization draft) => EditPhonebook((ctx, who) => Phonebook.SaveOrganization(ctx, draft, who, DateTimeOffset.UtcNow));

    public Task DeleteOrganizationAsync(int id, long revision) => EditPhonebook((ctx, who) => Phonebook.DeleteOrganization(ctx, id, who, DateTimeOffset.UtcNow, revision));

    public Task SaveMaterialAsync(Material draft) => EditPhonebook((ctx, who) => Phonebook.SaveMaterial(ctx, draft, who, DateTimeOffset.UtcNow));

    public Task DeleteMaterialAsync(int id) => EditPhonebook((ctx, who) => Phonebook.DeleteMaterial(ctx, id, who, DateTimeOffset.UtcNow));

    public Task SaveMechanicAsync(Mechanic draft) => EditPhonebook((ctx, who) => Phonebook.SaveMechanic(ctx, draft, who, DateTimeOffset.UtcNow));

    public Task DeleteMechanicAsync(int id) => EditPhonebook((ctx, who) => Phonebook.DeleteMechanic(ctx, id, who, DateTimeOffset.UtcNow));

    private Task EditPhonebook(Func<AversDbContext, string, string?> edit)
    {
        using var ctx = db.CreateDbContext();
        var error = edit(ctx, ChangeLog.Who(ctx, _userId));
        return error is null ? Task.CompletedTask : throw new StoreException(error);
    }

    public Task ConfirmTicketPrintAsync(Dictionary<int, long> versions)
    {
        using var ctx = db.CreateDbContext();
        var error = Tickets.ConfirmPrint(ctx, versions, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow);
        return error is null ? Task.CompletedTask : throw new StoreException(error);
    }

    public Task<int> AcceptTicketAsync(CreateTicketRequest request, AppUser user)
    {
        using var ctx = db.CreateDbContext();
        var now = DateTime.Now;
        var ticket = Tickets.TryAccept(ctx, new WorkTicket
        {
            Date = Today,
            Time = new TimeOnly(now.Hour, now.Minute),
            HouseId = request.HouseId,
            SubscriberId = request.SubscriberId,
            Section = request.Section ?? "",
            Apartment = request.Apartment ?? "",
            Phone = request.Phone ?? "",
            Kind = Enum.TryParse<TicketKind>(request.Kind, out var kind) ? kind : TicketKind.Antenna,
            Fault = request.Fault,
            Mechanic = request.Mechanic ?? "",
            RisersNote = request.RisersNote ?? "",
            AcceptedBy = user.DisplayName,
            AcceptedByUserId = user.Id
        }, request.CheckedOpenTicketId) ?? throw new StoreException(Tickets.RepeatChanged);
        return Task.FromResult(ticket.Number);
    }

    public Task<WorkTicket> LoadTicketAsync(int ticketId)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(TicketQueries.One(ctx, ticketId) ?? throw new StoreException("Заявка больше недоступна."));
    }

    public Task<WorkTicket> SaveTicketAsync(int ticketId, long revision, string fault, string mechanic, string workDone, TicketStatus status, DateOnly? doneDate, TicketContactRequest? contact = null)
    {
        using var ctx = db.CreateDbContext();
        var t = ctx.Tickets.First(x => x.Id == ticketId);
        if (t.Revision != revision)
            throw new StoreException("Заявка уже изменена другим сотрудником.", concurrentEdit: true);
        var before = ChangeLog.TicketState(t);
        if (contact is not null && Tickets.CorrectContact(ctx, t, contact.HouseId, contact.Section, contact.Apartment, contact.Phone) is { } error)
            throw new StoreException(error);
        t.Fault = fault;
        t.Mechanic = mechanic;
        TicketJournal.SetResult(t, workDone, status, doneDate, Today);
        ChangeLog.TicketEdit(ctx, DateTimeOffset.UtcNow, ChangeLog.Who(ctx, _userId), t, before);
        ctx.SaveChanges();
        return Task.FromResult(TicketQueries.One(ctx, ticketId)!);
    }

    public Task<List<WorkTicket>> LoadTicketsAsync(TicketFilter filter)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(TicketQueries.Page(ctx, filter));
    }

    public Task<List<WorkTicket>> LoadApartmentTicketsAsync(int subscriberId)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(TicketQueries.ForApartment(ctx, subscriberId) ?? []);
    }

    public Task<IReadOnlyList<TicketMonthStat>> LoadTicketMonthsAsync(int year, TicketFilter filter)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(TicketQueries.ByMonth(ctx, year, filter));
    }

    public Task<IReadOnlyList<int>> LoadTicketYearsAsync()
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(TicketQueries.Years(ctx, Today));
    }

    public Task<List<TicketHouseStat>> LoadTicketsByHouseAsync(DateOnly from, DateOnly to)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(TicketQueries.ByHouse(ctx, from, to));
    }

    public Task<Subscriber?> LoadTicketApartmentAsync(int ticketId)
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult(TicketQueries.Apartment(ctx, ticketId));
    }

    public Task MarkPprAsync(int houseId, int year, int month, PprStatus status)
    {
        using var ctx = db.CreateDbContext();
        PprPlan.Mark(ctx, houseId, year, month, status, Today, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow);
        return Task.CompletedTask;
    }

    public Task<int> CopyPprAsync(int year)
    {
        using var ctx = db.CreateDbContext();
        var copied = PprPlan.CopyToNextYear(ctx, year, ChangeLog.Who(ctx, _userId), DateTimeOffset.UtcNow);
        return copied > 0
            ? Task.FromResult(copied)
            : throw new StoreException($"План на {year + 1} год уже есть или план {year} года пуст.");
    }

    public Task<IReadOnlyList<AppUser>> LoadUsersAsync()
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult<IReadOnlyList<AppUser>>(UserAccounts.List(ctx));
    }

    public Task SaveUserAsync(AppUser draft, string password, AppUser admin)
    {
        using var ctx = db.CreateDbContext();
        var error = UserAccounts.Save(ctx, draft, password, admin.Id, DateTimeOffset.UtcNow);
        return error is null ? Task.CompletedTask : throw new StoreException(error);
    }

    public Task<IReadOnlyList<ChangeLogEntry>> LoadChangeLogAsync()
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult<IReadOnlyList<ChangeLogEntry>>(ChangeLog.Latest(ctx));
    }

    /// <summary>Просмотры пишет сервер; учебная база на этом компьютере их не ведёт.</summary>
    public Task<IReadOnlyList<AccessLogEntry>> LoadAccessLogAsync()
    {
        using var ctx = db.CreateDbContext();
        return Task.FromResult<IReadOnlyList<AccessLogEntry>>(AccessLog.Latest(ctx));
    }

    public Task<MobileTicketListDto> LoadMobileTicketsAsync(int houseId)
    {
        using var ctx = db.CreateDbContext();
        var query = ctx.Tickets.AsNoTracking().Where(t => t.HouseId == houseId && t.Status != TicketStatus.Done);
        var intercoms = ctx.IntercomTickets.AsNoTracking().Where(t => t.HouseId == houseId && !t.Done);
        var total = query.Count() + intercoms.Count();
        var items = query.OrderByDescending(t => t.Date).ThenByDescending(t => t.Number).ThenByDescending(t => t.Id)
            .Take(200).Select(t => new MobileTicketDto(t.Id, t.Number, t.Date, t.Section, t.Apartment,
                Billing.KindTitle(t.Kind), t.Fault, t.Mechanic, TicketJournal.StatusText(t.Status), t.Date.AddDays(TicketJournal.DueDays))).ToList();
        var intercomItems = intercoms.OrderByDescending(t => t.Date).ThenByDescending(t => t.Id).Take(200)
            .Select(t => new MobileTicketDto(t.Id, t.Id, t.Date, t.Entrance.ToString(), "", "Домофон · техническая заявка",
                t.Fault, t.Mechanic, "Принята", null, "Intercom")).ToList();
        return Task.FromResult(new MobileTicketListDto(total, items.Concat(intercomItems)
            .OrderByDescending(t => t.Date).ThenByDescending(t => t.Number).ThenBy(t => t.Source).ThenByDescending(t => t.Id).Take(200).ToList()));
    }
}
