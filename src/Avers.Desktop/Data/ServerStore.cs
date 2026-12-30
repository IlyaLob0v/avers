using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avers.Contracts;
using Avers.Data;
using Avers.Data.Finance;
using Avers.Domain;

namespace Avers.Desktop.Data;

/// <summary>Общая база через сервер Аверса. Права проверяет сервер; рабочая дата — сегодняшняя.</summary>
public sealed class ServerStore(HttpClient http, string? pendingDirectory = null) : IAversStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public bool IsShared => true;
    public PaymentJournal? PaymentJournal { get; private set; }

    private readonly HttpClient http = WithVersion(http);

    private static HttpClient WithVersion(HttpClient http)
    {
        http.DefaultRequestHeaders.Add(DesktopClient.Header, DesktopClient.Version.ToString());
        return http;
    }

    public string Title => $"сервер {http.BaseAddress?.Authority}";

    public async Task<string?> GetServerBuildAsync(CancellationToken ct)
    {
        using var response = await Send(() => http.GetAsync("api/desktop/build", ct)).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccess(response).ConfigureAwait(false);
        try
        {
            return await response.Content.ReadFromJsonAsync<string>(Json, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            throw new StoreException("Не удалось прочитать версию сервера.");
        }
    }

    public DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    public IReadOnlyList<AppUser> LoginUsers() => [];

    // Токен в адрес не кладём: на терминальном сервере строку запуска браузера видят другие сеансы. Страница просит вход сама.
    public Uri? MapAddress(int? houseId)
    {
        var version = typeof(ServerStore).Assembly.GetName().Version?.ToString(3);
        return new(http.BaseAddress!, $"m/?v={version}#map" + (houseId is { } id ? $"={id}" : ""));
    }

    public async Task<AppUser> SignInAsync(string login, string password)
    {
        SignOut();
        var response = await Send(() => http.PostAsJsonAsync("api/auth/login", new LoginRequest(login, password), Json));
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new StoreException("Неверный логин или пароль.");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new StoreException("Слишком много попыток входа. Подождите минуту.");
        await EnsureSuccess(response);
        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(Json);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token!.AccessToken);

        var me = await Read<CurrentUserDto>(() => http.GetAsync("api/auth/me"));
        PaymentJournal = new(pendingDirectory ?? Path.Combine(AversPaths.DataDirectory, "PendingPayments"),
            http.BaseAddress!, me.Id, ResolvePaymentAsync);
        return new AppUser
        {
            Id = me.Id,
            Login = me.Login,
            DisplayName = me.DisplayName,
            Role = Enum.Parse<UserRole>(me.Role),
            Department = me.Department,
            CanEditAccount = me.CanEditAccount
        };
    }

    public void SignOut()
    {
        PaymentJournal = null;
        http.DefaultRequestHeaders.Authorization = null;
    }

    private async Task<PaymentResolution> ResolvePaymentAsync(int subscriberId, Guid id)
    {
        try
        {
            var result = await Read<PaymentResolution>(() => http.PostAsync($"api/subscribers/{subscriberId}/payments/{id}/resolve", null));
            if (result?.OperationId == id) return result;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or JsonException or NotSupportedException) { }
        throw new StoreException("Сервер не подтвердил результат. Повторите проверку.");
    }

    public async Task<AversSnapshot> LoadAsync(AppUser user) =>
        (await Read<AversSnapshot>(() => http.GetAsync("api/desktop/snapshot?compact=true")).ConfigureAwait(false)).Link();

    public Task<HouseSubscribers> LoadHouseDataAsync(int houseId, int? subscriberId, bool afterPayment)
    {
        var url = $"api/houses/{houseId}/subscribers";
        if (subscriberId is { } id) url += $"?subscriberId={id}";
        if (afterPayment && subscriberId != null) url += "&includeSettings=true&selectedOnly=true";
        return Read<HouseSubscribers>(() => http.GetAsync(url));
    }

    public async Task<List<SubscriberMatch>> FindSubscribersAsync(SearchMode mode, string query, string street, string house, string apartment, string section)
    {
        var url = $"api/subscribers?mode={mode}&q={Uri.EscapeDataString(query)}&street={Uri.EscapeDataString(street)}" +
                  $"&house={Uri.EscapeDataString(house)}&apartment={Uri.EscapeDataString(apartment)}&section={Uri.EscapeDataString(section)}";
        var found = await Read<List<SubscriberListItem>>(() => http.GetAsync(url));
        return found.Select(s => new SubscriberMatch(s.Id, s.HouseId, s.Account, s.FullName, s.Address, s.Apartment, s.Section)).ToList();
    }

    public Task<Debts> LoadDebtsAsync(DebtorFilter? filter = null, int offset = 0, bool all = false, CancellationToken cancellationToken = default)
    {
        filter ??= new();
        var url = $"api/debts?offset={offset}&all={all}&debtFrom={filter.DebtFrom.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            + $"&unpaidFrom={filter.UnpaidFrom}&address={Uri.EscapeDataString(filter.Address)}"
            + (filter.HasCase is { } hasCase ? $"&hasCase={hasCase}" : "")
            + (filter.IsLegalEntity is { } legal ? $"&isLegalEntity={legal}" : "")
            + $"&courtHistory={filter.CourtHistory}";
        return Read<Debts>(() => http.GetAsync(url, cancellationToken));
    }

    public Task<Dictionary<int, decimal>> LoadDebtTotalsAsync() =>
        Read<Dictionary<int, decimal>>(() => http.GetAsync("api/reports/debts-by-house"));

    public Task<SubscriberArchive> LoadArchiveAsync(int subscriberId, int? year = null, int offset = 0) =>
        Read<SubscriberArchive>(() => http.GetAsync($"api/subscribers/{subscriberId}/jack-payments?offset={offset}"
            + (year is { } y ? $"&year={y}" : "")));

    public Task<AccountingReport> LoadAccountingAsync(int year, int month) =>
        Read<AccountingReport>(() => http.GetAsync($"api/reports/accounting?year={year}&month={month}"));

    public Task<string[]> FinanceOrganizationsAsync() =>
        Read<string[]>(() => http.GetAsync("api/finance/organizations"));

    public Task<FinancePeriod> FinancePeriodAsync(string organization, int year, int month) =>
        Read<FinancePeriod>(() => http.GetAsync($"api/finance/periods/{year}/{month}?organization={Uri.EscapeDataString(organization)}"));

    public Task<QuarterMonth[]> FinanceQuarterAsync(string organization, int year, int quarter) =>
        Read<QuarterMonth[]>(() => http.GetAsync($"api/finance/quarters/{year}/{quarter}?organization={Uri.EscapeDataString(organization)}"));

    public Task<FinancePeriod> FinanceSnapshotAsync(Guid id) =>
        Read<FinancePeriod>(() => http.GetAsync($"api/finance/snapshots/{id}"));

    public async Task<FinancePeriod> PreviewFinanceAsync(FinancePeriod period, Stream workbook)
    {
        using var content = new StreamContent(workbook);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var path = $"api/finance/batches/preview?organization={Uri.EscapeDataString(period.Organization)}" +
                   $"&year={period.Year}&month={period.Month}&revision={period.Revision}";
        return await Read<FinancePeriod>(() => http.PostAsync(path, content));
    }

    public Task<FinancePeriod> DecideFinanceAsync(Guid id, string action, FinanceCommand command) =>
        Read<FinancePeriod>(() => http.PostAsJsonAsync($"api/finance/snapshots/{id}/{action}", command, Json));

    public async Task<byte[]> DownloadFinanceAsync(Guid id)
    {
        using var response = await Send(() => http.GetAsync($"api/finance/exports/{id}"));
        await EnsureSuccess(response);
        return await response.Content.ReadAsByteArrayAsync();
    }

    public async Task<PaymentDto> RecordPaymentAsync(int subscriberId, RecordPaymentRequest request, AppUser user)
    {
        try
        {
            var paid = await Read<PaymentDto>(() => http.PostAsJsonAsync($"api/subscribers/{subscriberId}/payments", request, Json));
            if (paid is not { IsPaid: true, Amount: not null, Month: >= 1 and <= 12 } || paid.Year != request.Year ||
                request.Month is { } month && paid.Month != month || request.Amount is { } amount && paid.Amount != amount)
                throw new StoreException("Сервер не подтвердил месяц и сумму оплаты.", outcomeUnknown: true);
            return paid;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or JsonException or NotSupportedException)
        {
            throw new StoreException("Подтверждение оплаты от сервера не получено.", outcomeUnknown: true);
        }
    }

    public Task SaveCourtCaseAsync(int subscriberId, CourtCase draft)
    {
        var request = new CourtCaseRequest(draft.OrderNumber, draft.OrderDate, draft.Court, draft.Amount, draft.Status,
            draft.StateDuty, draft.WritSentTo, draft.WritSentDate, draft.Receipts, draft.Notes, draft.Revision);
        return Write(() => draft.Id == 0
            ? http.PostAsJsonAsync($"api/subscribers/{subscriberId}/court-cases", request, Json)
            : http.PutAsJsonAsync($"api/subscribers/{subscriberId}/court-cases/{draft.Id}", request, Json));
    }

    public Task<List<CourtCase>> LoadCourtCasesAsync(int subscriberId) =>
        Read<List<CourtCase>>(() => http.GetAsync($"api/subscribers/{subscriberId}/court-cases"));

    public Task CancelPaymentAsync(int subscriberId, int paymentId, long revision) =>
        Write(() => http.DeleteAsync($"api/subscribers/{subscriberId}/payments/{paymentId}?revision={revision}"));

    public Task<OekImportResult> ImportOekAsync(OekImportRequest request) =>
        Read<OekImportResult>(() => http.PostAsJsonAsync("api/oek/import", request, Json));

    public Task SaveContractAsync(int subscriberId, UpdateContractRequest request) =>
        Write(() => http.PutAsJsonAsync($"api/subscribers/{subscriberId}/contract", request, Json));

    public Task AddApartmentAsync(Subscriber draft, decimal tariff) =>
        Write(() => http.PostAsJsonAsync("api/subscribers", new NewApartmentRequest(draft.HouseId, draft.Section, draft.Apartment,
            draft.Account, draft.LastName, draft.FirstName, draft.Patronymic, draft.Phone, draft.ContractNumber, draft.ContractDate, tariff), Json));

    public Task SetPaymentWarningMonthsAsync(int months) =>
        Write(() => http.PutAsJsonAsync("api/settings/payment-warning", new PaymentWarningSettings(months), Json));

    public Task SetPaymentConfirmFromAsync(decimal amount) =>
        Write(() => http.PutAsJsonAsync("api/settings/payment-confirm", new PaymentConfirmSettings(amount), Json));

    public async Task<int> ChangeTariffAsync(TariffChangeRequest request) =>
        (await Read<TariffChangeResult>(() => http.PutAsJsonAsync("api/tariff", request, Json))).Months;

    public async Task<int> OpenYearAsync(int year) =>
        (await Read<OpenYearResult>(() => http.PostAsync($"api/accruals/{year}", null))).Subscribers;

    public Task SaveHousePassportAsync(int houseId, HousePassportRequest request) =>
        Write(() => http.PutAsJsonAsync($"api/houses/{houseId}/passport", request, Json));

    public async Task<byte[]?> LoadSchemeFileAsync(int schemeId)
    {
        using var response = await Send(() => http.GetAsync($"api/schemes/{schemeId}/file"));
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSuccess(response);
        return await response.Content.ReadAsByteArrayAsync();
    }

    public Task AddSchemeAsync(int houseId, AddSchemeRequest request) =>
        Write(() => http.PostAsJsonAsync($"api/houses/{houseId}/schemes", request, Json));

    public Task ReplaceSchemeFileAsync(int schemeId, byte[] content) =>
        Write(() => http.PutAsJsonAsync($"api/schemes/{schemeId}/file", new SchemeFileRequest(content), Json));

    public Task RenameSchemeAsync(int schemeId, string name) =>
        Write(() => http.PutAsJsonAsync($"api/schemes/{schemeId}/name", new RenameSchemeRequest(name), Json));

    public Task DeleteSchemeAsync(int schemeId) =>
        Write(() => http.DeleteAsync($"api/schemes/{schemeId}"));

    public Task<List<DocumentInfo>> LoadDocumentsAsync(int subscriberId) =>
        Read<List<DocumentInfo>>(() => http.GetAsync($"api/subscribers/{subscriberId}/documents"));

    public async Task<byte[]?> LoadDocumentFileAsync(int documentId)
    {
        using var response = await Send(() => http.GetAsync($"api/documents/{documentId}/file"));
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSuccess(response);
        return await response.Content.ReadAsByteArrayAsync();
    }

    public Task AddDocumentAsync(int subscriberId, AddDocumentRequest request) =>
        Write(() => http.PostAsJsonAsync($"api/subscribers/{subscriberId}/documents", request, Json));

    public Task DeleteDocumentAsync(int documentId) =>
        Write(() => http.DeleteAsync($"api/documents/{documentId}"));

    public Task<List<DocumentInfo>> LoadContractDocumentsAsync(int subscriberId) =>
        Read<List<DocumentInfo>>(() => http.GetAsync($"api/subscribers/{subscriberId}/contract-documents"));

    public async Task<byte[]?> LoadContractDocumentFileAsync(int documentId)
    {
        using var response = await Send(() => http.GetAsync($"api/contract-documents/{documentId}/file"));
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccess(response);
        return await response.Content.ReadAsByteArrayAsync();
    }

    public Task AddContractDocumentAsync(int subscriberId, AddDocumentRequest request) =>
        Write(() => http.PostAsJsonAsync($"api/subscribers/{subscriberId}/contract-documents", request, Json));

    public Task DeleteContractDocumentAsync(int documentId) =>
        Write(() => http.DeleteAsync($"api/contract-documents/{documentId}"));

    public Task SaveIntercomPanelAsync(int houseId, IntercomPanel draft)
    {
        var request = new IntercomPanelRequest(draft.Entrance, draft.PanelType, draft.SwitchBlock, draft.Keys, draft.Power);
        return Write(() => draft.Id == 0
            ? http.PostAsJsonAsync($"api/houses/{houseId}/intercoms", request, Json)
            : http.PutAsJsonAsync($"api/houses/{houseId}/intercoms/{draft.Id}", request, Json));
    }

    public async Task<List<IntercomTicket>> LoadIntercomTicketsAsync(int houseId) =>
        (await Read<List<IntercomTicketDto>>(() => http.GetAsync($"api/houses/{houseId}/intercom-tickets")))
            .Select(t => new IntercomTicket
            {
                Id = t.Id,
                HouseId = t.HouseId,
                Date = t.Date,
                Entrance = t.Entrance,
                Fault = t.Fault,
                Mechanic = t.Mechanic,
                Done = t.Done
            }).ToList();

    public Task AddIntercomTicketAsync(int houseId, IntercomTicket draft) =>
        Write(() => http.PostAsJsonAsync($"api/houses/{houseId}/intercom-tickets",
            new IntercomTicketRequest(draft.Entrance, draft.Fault, draft.Mechanic), Json));

    public Task CloseIntercomTicketAsync(int ticketId) =>
        Write(() => http.PutAsync($"api/intercom-tickets/{ticketId}/done", null));

    public Task SaveStreetAsync(Street draft) =>
        Upsert("streets", draft.Id, new StreetRequest(draft.Name));

    public Task DeleteStreetAsync(int id) => Write(() => http.DeleteAsync($"api/streets/{id}"));

    public Task SaveHouseAsync(House draft) =>
        Upsert("houses", draft.Id, new HouseRequest(draft.StreetId, draft.Number, draft.PzhreuIndex, draft.PzhreuAccount,
            draft.Floors, draft.Entrances, draft.Risers, draft.Apartments, draft.Zone, draft.OrganizationId, draft.Serviced, draft.Revision));

    public Task DeleteHouseAsync(int id, long revision) => Write(() => http.DeleteAsync($"api/houses/{id}?revision={revision}"));

    public Task SaveOrganizationAsync(Organization draft) =>
        Upsert("organizations", draft.Id, new OrganizationRequest(draft.Name, draft.Branch, draft.Address, draft.Phones,
            draft.HeadName, draft.HeadPhone, draft.EngineerName, draft.EngineerPhone, draft.Revision));

    public Task DeleteOrganizationAsync(int id, long revision) => Write(() => http.DeleteAsync($"api/organizations/{id}?revision={revision}"));

    public Task SaveMaterialAsync(Material draft) =>
        Upsert("materials", draft.Id, new MaterialRequest(draft.Name, draft.Unit));

    public Task DeleteMaterialAsync(int id) => Write(() => http.DeleteAsync($"api/materials/{id}"));

    public Task SaveMechanicAsync(Mechanic draft) =>
        Upsert("mechanics", draft.Id, new MechanicRequest(draft.FullName, draft.Position, draft.Phone, draft.Address));

    public Task DeleteMechanicAsync(int id) => Write(() => http.DeleteAsync($"api/mechanics/{id}"));

    /// <summary>Id = 0 — новая запись (POST), иначе правка (PUT).</summary>
    private Task Upsert<T>(string path, int id, T request) => Write(() => id == 0
        ? http.PostAsJsonAsync($"api/{path}", request, Json)
        : http.PutAsJsonAsync($"api/{path}/{id}", request, Json));

    public Task ConfirmTicketPrintAsync(Dictionary<int, long> versions) =>
        Write(() => http.PostAsJsonAsync("api/tickets/printed", versions, Json));

    public async Task<int> AcceptTicketAsync(CreateTicketRequest request, AppUser user) =>
        (await Read<TicketDto>(() => http.PostAsJsonAsync("api/tickets", request, Json))).Number;

    public async Task<WorkTicket> LoadTicketAsync(int ticketId) =>
        ToTicket(await Read<TicketDto>(() => http.GetAsync($"api/tickets/{ticketId}")));

    public async Task<WorkTicket> SaveTicketAsync(int ticketId, long revision, string fault, string mechanic, string workDone, TicketStatus status, DateOnly? doneDate, TicketContactRequest? contact = null) =>
        ToTicket(await Read<TicketDto>(() => http.PutAsJsonAsync($"api/tickets/{ticketId}",
            new UpdateTicketRequest(fault, workDone, mechanic, Status: status.ToString(), DoneDate: doneDate,
                HouseId: contact?.HouseId, Section: contact?.Section, Apartment: contact?.Apartment, Phone: contact?.Phone, Revision: revision), Json)));

    public async Task<List<WorkTicket>> LoadTicketsAsync(TicketFilter f)
    {
        var query = new Dictionary<string, string?>
        {
            ["from"] = f.From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["to"] = f.To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["houseId"] = f.HouseId?.ToString(CultureInfo.InvariantCulture),
            ["apartment"] = f.Apartment,
            ["subscriberId"] = f.SubscriberId?.ToString(CultureInfo.InvariantCulture),
            ["kind"] = f.Kind?.ToString(),
            ["status"] = f.Status?.ToString(),
            ["open"] = f.OnlyOpen ? "true" : null,
            ["overdueOn"] = f.OverdueOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["q"] = f.Text
        };
        return (await Read<List<TicketDto>>(() => http.GetAsync("api/tickets" + Query(query)))).Select(ToTicket).ToList();
    }

    public async Task<List<WorkTicket>> LoadApartmentTicketsAsync(int subscriberId) =>
        (await Read<List<TicketDto>>(() => http.GetAsync($"api/subscribers/{subscriberId}/tickets"))).Select(ToTicket).ToList();

    public async Task<IReadOnlyList<TicketMonthStat>> LoadTicketMonthsAsync(int year, TicketFilter f)
    {
        var query = new Dictionary<string, string?>
        {
            ["year"] = year.ToString(CultureInfo.InvariantCulture),
            ["houseId"] = f.HouseId?.ToString(CultureInfo.InvariantCulture),
            ["apartment"] = f.Apartment,
            ["kind"] = f.Kind?.ToString()
        };
        return (await Read<List<TicketMonthDto>>(() => http.GetAsync("api/tickets/by-month" + Query(query))))
            .Select(m => new TicketMonthStat(m.Month, m.Accepted, m.Done, m.Open)).ToList();
    }

    public async Task<IReadOnlyList<int>> LoadTicketYearsAsync() =>
        await Read<List<int>>(() => http.GetAsync("api/tickets/years"));

    public async Task<List<TicketHouseStat>> LoadTicketsByHouseAsync(DateOnly from, DateOnly to) =>
        (await Read<List<TicketHouseCountDto>>(() => http.GetAsync("api/tickets/by-house" + Query(new Dictionary<string, string?>
        {
            ["from"] = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["to"] = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        }))))
        .Select(s => new TicketHouseStat(s.HouseId, s.Accepted, s.Done)).ToList();

    public async Task<Subscriber?> LoadTicketApartmentAsync(int ticketId)
    {
        using var response = await Send(() => http.GetAsync($"api/tickets/{ticketId}/apartment"));
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSuccess(response);
        var a = (await response.Content.ReadFromJsonAsync<TicketApartmentDto>(Json))!;
        return new Subscriber
        {
            Id = a.SubscriberId,
            HouseId = a.HouseId,
            LastName = a.LastName,
            FirstName = a.FirstName,
            Patronymic = a.Patronymic,
            Account = a.Account,
            Section = a.Section,
            Apartment = a.Apartment,
            ContractNumber = a.ContractNumber,
            ContractDate = a.ContractDate,
            ContractTerminated = a.ContractTerminated,
            ContractHolder = a.ContractHolder,
            LastPaymentDate = a.LastPaymentDate,
            Notes = a.Notes,
            PzhreuIndex = a.PzhreuIndex
        };
    }

    /// <summary>Строка журнала с сервера. Дом — заглушка с адресом, пока его не свяжут со снимком.</summary>
    private static WorkTicket ToTicket(TicketDto t) => new()
    {
        Id = t.Id,
        Revision = t.Revision,
        PrintedRevision = t.PrintedRevision,
        Number = t.Number,
        Date = t.Date,
        Time = t.Time,
        HouseId = t.HouseId,
        House = new House { Id = t.HouseId, Street = new Street { Name = t.Address } },
        SubscriberId = t.SubscriberId,
        Subscriber = t.SubscriberId is { } id
            ? new Subscriber
            {
                Id = id,
                HouseId = t.HouseId,
                LastName = t.SubscriberLastName,
                FirstName = t.SubscriberFirstName,
                Patronymic = t.SubscriberPatronymic,
                Account = t.Account
            }
            : null,
        Section = t.Section,
        Apartment = t.Apartment,
        Phone = t.Phone,
        Kind = Enum.Parse<TicketKind>(t.Kind),
        Fault = t.Fault,
        WorkDone = t.WorkDone,
        Mechanic = t.Mechanic,
        Status = Enum.Parse<TicketStatus>(t.Status),
        AcceptedBy = t.AcceptedBy,
        AcceptedByUserId = t.AcceptedByUserId,
        DoneDate = t.DoneDate,
        RisersNote = t.RisersNote
    };

    /// <summary>Строка запроса из непустых значений: «?year=2026&amp;houseId=5».</summary>
    private static string Query(Dictionary<string, string?> values)
    {
        var set = values.Where(v => !string.IsNullOrWhiteSpace(v.Value))
            .Select(v => $"{v.Key}={Uri.EscapeDataString(v.Value!)}").ToList();
        return set.Count == 0 ? "" : "?" + string.Join("&", set);
    }

    public Task MarkPprAsync(int houseId, int year, int month, PprStatus status) =>
        Write(() => http.PutAsJsonAsync($"api/ppr/{houseId}/{year}/{month}", new PprMarkRequest(status.ToString()), Json));

    public async Task<int> CopyPprAsync(int year) =>
        (await Read<PprCopyResult>(() => http.PostAsync($"api/ppr/{year}/copy", null))).Copied;

    public async Task<IReadOnlyList<AppUser>> LoadUsersAsync() =>
        (await Read<List<UserDto>>(() => http.GetAsync("api/users"))).Select(u => new AppUser
        {
            Id = u.Id,
            Login = u.Login,
            DisplayName = u.DisplayName,
            Role = Enum.Parse<UserRole>(u.Role),
            Department = u.Department,
            CanEditAccount = u.CanEditAccount,
            IsDisabled = u.IsDisabled
        }).ToList();

    public Task SaveUserAsync(AppUser draft, string password, AppUser admin)
    {
        var request = new SaveUserRequest(draft.Login, draft.DisplayName, draft.Role.ToString(), draft.Department,
            draft.CanEditAccount, draft.IsDisabled, password);
        return Write(() => draft.Id == 0
            ? http.PostAsJsonAsync("api/users", request, Json)
            : http.PutAsJsonAsync($"api/users/{draft.Id}", request, Json));
    }

    public async Task<IReadOnlyList<ChangeLogEntry>> LoadChangeLogAsync() =>
        await Read<List<ChangeLogEntry>>(() => http.GetAsync("api/change-log"));

    public async Task<IReadOnlyList<AccessLogEntry>> LoadAccessLogAsync() =>
        await Read<List<AccessLogEntry>>(() => http.GetAsync("api/access-log"));

    private async Task<T> Read<T>(Func<Task<HttpResponseMessage>> request)
    {
        using var response = await Send(request).ConfigureAwait(false);
        await EnsureSuccess(response).ConfigureAwait(false);
        return (await response.Content.ReadFromJsonAsync<T>(Json).ConfigureAwait(false))!;
    }

    private async Task Write(Func<Task<HttpResponseMessage>> request)
    {
        using var response = await Send(request);
        await EnsureSuccess(response);
    }

    private async Task<HttpResponseMessage> Send(Func<Task<HttpResponseMessage>> request)
    {
        try
        {
            return await request().ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw new StoreException($"Нет связи с сервером {http.BaseAddress}. Проверьте сеть или спросите администратора.", outcomeUnknown: true);
        }
    }

    /// <summary>Ответ сервера с ошибкой — в текст для сотрудника: подробность, первая ошибка поля или заголовок.</summary>
    private static async Task EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
            return;
        switch (response.StatusCode)
        {
            case HttpStatusCode.Unauthorized:
                throw new StoreException("Сеанс истёк. Выйдите и войдите заново.");
            case HttpStatusCode.Forbidden:
                throw new StoreException("Нет прав на это действие.");
        }

        Problem? problem = null;
        try
        {
            problem = await response.Content.ReadFromJsonAsync<Problem>(Json);
        }
        catch (JsonException)
        {
        }
        var message = problem?.Errors?.Values.SelectMany(x => x).FirstOrDefault()
                      ?? problem?.Detail ?? problem?.Title ?? $"Сервер ответил {(int)response.StatusCode}.";
        throw new StoreException(message, outcomeUnknown: response.StatusCode == HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500,
            concurrentEdit: response.StatusCode == HttpStatusCode.Conflict && problem?.Type == "urn:avers:concurrent-edit");
    }

    public Task<MobileTicketListDto> LoadMobileTicketsAsync(int houseId) =>
        Read<MobileTicketListDto>(() => http.GetAsync($"api/mobile/houses/{houseId}/tickets"));

    private sealed record TokenResponse(string AccessToken);

    private sealed record Problem(string? Title, string? Detail, Dictionary<string, string[]>? Errors, string? Type);
}
