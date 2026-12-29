using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using Avers.Contracts;
using Avers.Data;
using Avers.Desktop.Controls;
using Avers.Desktop.Data;
using Avers.Desktop.Printing;
using Avers.Desktop.Reports;
using Avers.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Avers.Desktop.ViewModels;

/// <summary>Чьи заявки показывает журнал АДС.</summary>
public enum TicketScope
{
    All,
    House,
    Apartment
}

public sealed record TicketOption<T>(T? Value, string Title) where T : struct
{
    public override string ToString() => Title;
}

/// <summary>Журнал заявок АДС: отбор по периоду, году, дому, квартире и виду; права начальника и пользователя АДС.</summary>
public sealed partial class TicketsViewModel(MainViewModel shell) : ObservableObject
{
    public MainViewModel Shell => shell;

    public ObservableCollection<WorkTicket> Tickets { get; } = [];
    public ObservableCollection<WorkTicket> RepeatCallTickets { get; } = [];
    [ObservableProperty] private string _repeatCallStatus = "";

    public ObservableCollection<int> TicketYears { get; } = [];
    public ObservableCollection<TicketMonthRow> TicketMonths { get; } = [];

    public IReadOnlyList<TicketOption<TicketScope>> TicketScopes { get; } =
    [
        new(TicketScope.All, "Все дома"),
        new(TicketScope.House, "Выбранный дом"),
        new(TicketScope.Apartment, "Выбранная квартира")
    ];

    public IReadOnlyList<TicketOption<TicketKind>> TicketKinds { get; } =
        [new(null, "Все виды"), .. Enum.GetValues<TicketKind>().Select(k => new TicketOption<TicketKind>(k, Billing.KindTitle(k)))];

    public IReadOnlyList<TicketOption<TicketKind>> NewTicketKinds { get; } =
        [.. Enum.GetValues<TicketKind>().Select(k => new TicketOption<TicketKind>(k, Billing.KindTitle(k)))];

    public IReadOnlyList<TicketOption<TicketStatus>> TicketStatuses { get; } =
    [
        new(null, "Любые"),
        new(TicketStatus.Accepted, "Принятые"),
        new(TicketStatus.InProgress, "В работе"),
        new(TicketStatus.Deferred, "Отложенные"),
        new(TicketStatus.Done, "Выполненные")
    ];

    [ObservableProperty] private TicketOption<TicketScope> _scopeFilter = null!;
    [ObservableProperty] private TicketOption<TicketKind> _kindFilter = null!;
    [ObservableProperty] private TicketOption<TicketKind> _newTicketKind = null!;
    [ObservableProperty] private TicketOption<TicketStatus> _statusFilter = null!;
    [ObservableProperty] private bool _onlyOpenTickets;
    [ObservableProperty] private bool _onlyOverdueTickets;
    [ObservableProperty] private DateTime? _oekDate;
    [ObservableProperty] private DateTime? _ticketFrom;
    [ObservableProperty] private DateTime? _ticketTo;
    [ObservableProperty] private int _ticketYear;
    [ObservableProperty] private string _ticketSearch = "";
    [ObservableProperty] private string _newTicketFault = "";
    private WorkTicket? _selectedTicket;
    [ObservableProperty] private string _ticketFault = "";
    [ObservableProperty] private string _ticketWork = "";
    [ObservableProperty] private string _ticketMechanic = "";
    [ObservableProperty] private TicketOption<TicketStatus>? _ticketState;
    [ObservableProperty] private string _ticketDoneDate = "";
    [ObservableProperty] private Street? _ticketEditStreet;
    [ObservableProperty] private House? _ticketEditHouse;
    [ObservableProperty] private string _ticketSection = "";
    [ObservableProperty] private string _ticketApartmentNumber = "";
    [ObservableProperty] private string _ticketPhone = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasTicketConflictNotice))]
    private string _ticketConflictNotice = "";
    public bool HasTicketConflictNotice => TicketConflictNotice.Length != 0;

    public IEnumerable<House> TicketEditHouses => shell.Houses.Where(house => house.StreetId == TicketEditStreet?.Id)
        .OrderBy(house => house.Number, NaturalOrder.Instance);

    partial void OnTicketEditStreetChanged(Street? value)
    {
        TicketEditHouse = null;
        OnPropertyChanged(nameof(TicketEditHouses));
    }
    [ObservableProperty] private string _newTicketPhone = "";
    [ObservableProperty] private bool _isNewTicketOpen;
    [ObservableProperty] private Street? _newTicketStreet;
    [ObservableProperty] private House? _newTicketHouse;
    [ObservableProperty] private string _newTicketSection = "";
    [ObservableProperty] private string _newTicketApartment = "";
    [ObservableProperty] private string _newTicketMechanic = "";

    public IEnumerable<House> NewTicketHouses => shell.Houses
        .Where(h => h.StreetId == NewTicketStreet?.Id).OrderBy(h => h.Number, NaturalOrder.Instance);
    public bool HasNewTicketHouse => NewTicketHouse is not null;
    public bool HasNewTicketHouseFault => !string.IsNullOrWhiteSpace(NewTicketHouse?.OpenFault);
    public string NewTicketHouseFaultText => NewTicketHouse is { } house && HasNewTicketHouseFault
        ? house.OpenFault + (string.IsNullOrWhiteSpace(house.OpenFaultReason) ? "" : $" Причина: {house.OpenFaultReason}.")
          + (house.OpenFaultPlannedFix is { } date ? $" План устранения: {date:dd.MM.yyyy}." : "") : "";
    public string NewTicketDueText => $"Срок выполнения — до {shell.Today.AddDays(TicketJournal.DueDays):dd.MM.yyyy}. Дата и время приёма записываются автоматически.";

    private sealed record NewTicketDraft(int? StreetId, int? HouseId, string Section, string Apartment,
        string Phone, string Fault, string Mechanic, TicketKind? Kind);
    private NewTicketDraft? _newTicketBaseline;
    private NewTicketDraft CaptureNewTicketDraft() => new(NewTicketStreet?.Id, NewTicketHouse?.Id,
        NewTicketSection, NewTicketApartment, NewTicketPhone, NewTicketFault, NewTicketMechanic, NewTicketKind?.Value);
    internal bool HasNewTicketDraft => IsNewTicketOpen && CaptureNewTicketDraft() != _newTicketBaseline;

    partial void OnNewTicketStreetChanged(Street? value)
    {
        NewTicketHouse = null;
        OnPropertyChanged(nameof(NewTicketHouses));
        ClearRepeatCallTickets();
    }

    partial void OnNewTicketHouseChanged(House? value)
    {
        NewTicketSection = NewTicketApartment = NewTicketPhone = "";
        OnPropertyChanged(nameof(HasNewTicketHouse));
        OnPropertyChanged(nameof(HasNewTicketHouseFault));
        OnPropertyChanged(nameof(NewTicketHouseFaultText));
        ClearRepeatCallTickets();
    }

    partial void OnNewTicketApartmentChanged(string value) => NewTicketAddressChanged();
    partial void OnNewTicketSectionChanged(string value) => NewTicketAddressChanged();

    private void NewTicketAddressChanged()
    {
        if (_newTicketBaseline is { } original && NewTicketPhone == original.Phone &&
            (NewTicketApartment.Trim() != original.Apartment.Trim() || NewTicketSection.Trim() != original.Section.Trim()))
            NewTicketPhone = "";
        ClearRepeatCallTickets();
    }

    [RelayCommand]
    private void ShowNewTicket()
    {
        if (!CanAcceptTickets || IsNewTicketOpen) return;
        NewTicketStreet = shell.SelectedHouse?.Street ?? shell.SelectedStreet;
        NewTicketHouse = shell.SelectedHouse;
        var subscriber = shell.SelectedSubscriber?.HouseId == NewTicketHouse?.Id ? shell.SelectedSubscriber : null;
        NewTicketSection = subscriber?.Section ?? "";
        NewTicketApartment = subscriber?.Apartment ?? "";
        NewTicketPhone = subscriber?.Phone ?? "";
        NewTicketFault = NewTicketMechanic = "";
        _newTicketBaseline = CaptureNewTicketDraft();
        IsNewTicketOpen = true;
    }

    internal void DiscardNewTicketDraft()
    {
        IsNewTicketOpen = false;
        NewTicketStreet = null;
        NewTicketHouse = null;
        NewTicketSection = NewTicketApartment = NewTicketPhone = NewTicketFault = NewTicketMechanic = "";
        ClearRepeatCallTickets();
        _newTicketBaseline = null;
    }

    [RelayCommand]
    private void CancelNewTicket()
    {
        if (!shell.TryLeaveEdits(() => { CancelNewTicket(); return Task.CompletedTask; })) return;
        DiscardNewTicketDraft();
    }

    /// <summary>Состояние на экране заявки: выполненной нужна дата работы.</summary>
    public IReadOnlyList<TicketOption<TicketStatus>> TicketStates { get; } =
    [
        new(TicketStatus.Accepted, "принята"),
        new(TicketStatus.InProgress, "в работе"),
        new(TicketStatus.Deferred, "отложена"),
        new(TicketStatus.Done, "выполнена")
    ];

    public IEnumerable<string> MechanicNames => shell.Mechanics.Select(m => m.FullName);

    public WorkTicket? SelectedTicket
    {
        get => _selectedTicket;
        set
        {
            if (ReferenceEquals(_selectedTicket, value)) return;
            if (HasTicketEdits && value?.Id == _selectedTicket?.Id) return;
            if (HasTicketEdits && !shell.TryLeaveEdits(() => { SelectedTicket = value; return Task.CompletedTask; })) return;
            if (!SetProperty(ref _selectedTicket, value)) return;
            OnPropertyChanged(nameof(JournalSelectedTicket));
            BindTicket();
        }
    }

    private sealed record TicketEdit(int Id, string Fault, string Work, string Mechanic, TicketStatus? Status, string DoneDate,
        int? HouseId, string Section, string Apartment, string Phone);
    private TicketEdit? _ticketEditBaseline;
    private TicketEdit? CaptureTicketEdit() => SelectedTicket is null ? null : new(SelectedTicket.Id,
        TicketFault, TicketWork, TicketMechanic, TicketState?.Value, TicketDoneDate,
        TicketEditHouse?.Id, TicketSection, TicketApartmentNumber, TicketPhone);
    internal bool HasTicketEdits => _ticketEditBaseline is not null && CaptureTicketEdit() != _ticketEditBaseline;
    internal void DiscardTicketEdits() => BindTicket();
    internal Task<bool> SaveTicketEditsAsync() => SaveTicketCore(false);

    public bool IsTicketDone => TicketState?.Value == TicketStatus.Done;

    partial void OnTicketStateChanged(TicketOption<TicketStatus>? value)
    {
        if (value?.Value == TicketStatus.Done && TicketDoneDate == "")
            TicketDoneDate = shell.Today.ToString("dd.MM.yyyy");
        OnPropertyChanged(nameof(IsTicketDone));
    }

    /// <summary>Как раньше: вписали, что сделано, в принятую заявку — она становится выполненной.</summary>
    partial void OnTicketWorkChanged(string? oldValue, string newValue)
    {
        if (string.IsNullOrWhiteSpace(oldValue) && !string.IsNullOrWhiteSpace(newValue)
            && TicketState?.Value is TicketStatus.Accepted or TicketStatus.InProgress)
            TicketState = TicketStates.Single(s => s.Value == TicketStatus.Done);
    }

    private bool _ticketFilterReady;
    private bool _holdTicketRefresh;

    internal sealed record JournalNavigationState(
        WorkTicket? Ticket, TicketOption<TicketScope> Scope, TicketOption<TicketKind> Kind,
        TicketOption<TicketStatus> Status, bool OnlyOpen, bool OnlyOverdue,
        DateTime? From, DateTime? To, int Year, string Search);

    internal JournalNavigationState CaptureNavigation() => new(
        SelectedTicket, ScopeFilter, KindFilter, StatusFilter, OnlyOpenTickets, OnlyOverdueTickets,
        TicketFrom, TicketTo, TicketYear, TicketSearch);

    internal async Task RestoreNavigationAsync(JournalNavigationState state)
    {
        var user = shell.User;
        var module = shell.Module;
        var houseId = shell.SelectedHouse?.Id;
        var subscriberId = shell.SelectedSubscriber?.Id;
        _holdTicketRefresh = true;
        ScopeFilter = state.Scope;
        KindFilter = state.Kind;
        StatusFilter = state.Status;
        OnlyOpenTickets = state.OnlyOpen;
        OnlyOverdueTickets = state.OnlyOverdue;
        TicketYear = state.Year;
        TicketFrom = state.From;
        TicketTo = state.To;
        TicketSearch = state.Search;
        _holdTicketRefresh = false;
        await RefreshTicketsAsync();
        if (shell.User != user || shell.Module != module || shell.SelectedHouse?.Id != houseId
            || shell.SelectedSubscriber?.Id != subscriberId) return;
        SelectedTicket = state.Ticket is { } ticket
            ? Tickets.FirstOrDefault(row => row.Id == ticket.Id) ?? (module == AppModule.Ticket ? ticket : null) : null;
    }

    private void EnsureTicketFilter()
    {
        if (_ticketFilterReady) return;
        _ticketFilterReady = true;
        _holdTicketRefresh = true;
        ScopeFilter = TicketScopes[0];
        KindFilter = TicketKinds[0];
        NewTicketKind = NewTicketKinds[0];
        StatusFilter = TicketStatuses[0];
        TicketYear = shell.Today.Year;
        OekDate = shell.Today.ToDateTime(TimeOnly.MinValue);
        TicketFrom = new DateTime(shell.Today.Year, 1, 1);
        TicketTo = new DateTime(shell.Today.Year, 12, 31);
        _holdTicketRefresh = false;
    }

    // Открытая из поиска заявка может отсутствовать в текущем отборе журнала.
    public WorkTicket? JournalSelectedTicket
    {
        get => SelectedTicket is { } ticket ? Tickets.FirstOrDefault(t => t.Id == ticket.Id) : null;
        set
        {
            if (value is not null)
                SelectedTicket = value;
        }
    }

    partial void OnScopeFilterChanged(TicketOption<TicketScope> value) => RefreshTickets();
    partial void OnKindFilterChanged(TicketOption<TicketKind> value) => RefreshTickets();
    partial void OnStatusFilterChanged(TicketOption<TicketStatus> value) => RefreshTickets();
    partial void OnOnlyOpenTicketsChanged(bool value) => RefreshTickets();
    partial void OnOnlyOverdueTicketsChanged(bool value) => RefreshTickets();
    partial void OnOekDateChanged(DateTime? value)
    {
        if (!_holdTicketRefresh) _ = LoadOekDayAsync();
    }
    partial void OnTicketFromChanged(DateTime? value) => RefreshTickets();
    partial void OnTicketToChanged(DateTime? value) => RefreshTickets();
    partial void OnTicketSearchChanged(string value) => RefreshTickets();
    partial void OnTicketYearChanged(int value)
    {
        if (!_holdTicketRefresh && value > 0)
            SetPeriod(new DateOnly(value, 1, 1), new DateOnly(value, 12, 31));
    }


    public string TicketCountText
    {
        get
        {
            var done = Tickets.Count(t => t.Status == TicketStatus.Done);
            var overdue = Tickets.Count(t => TicketJournal.IsOverdue(t, shell.Today));
            return $"Всего заявок: {Tickets.Count} · выполнено {done} · не выполнено {Tickets.Count - done}"
                   + (overdue > 0 ? $" · просрочено {overdue}" : "");
        }
    }

    public string TicketPeriodText => (TicketFrom, TicketTo) switch
    {
        (null, null) => "за всё время",
        ({ } f, null) => $"с {f:dd.MM.yyyy}",
        (null, { } t) => $"по {t:dd.MM.yyyy}",
        ({ } f, { } t) => $"с {f:dd.MM.yyyy} по {t:dd.MM.yyyy}"
    };

    public string TicketMonthsCaption => ScopeFilter?.Value switch
    {
        TicketScope.House when shell.SelectedHouse is not null => $"Заявки за {TicketYear} год · {shell.SelectedHouse.AddressLine}",
        TicketScope.Apartment when shell.SelectedHouse is not null => $"Заявки за {TicketYear} год · {shell.SelectedHouse.AddressLine}, кв. {ScopeApartment}",
        _ => $"Заявки за {TicketYear} год · все дома"
    };


    public House? TicketHouse => SelectedTicket is null ? null : shell.Houses.FirstOrDefault(h => h.Id == SelectedTicket.HouseId);

    /// <summary>Квартира открытой заявки с договором и оплатой; пока не пришла — краткий абонент из строки журнала.</summary>
    public Subscriber? TicketSubscriber => _ticketApartment?.Id == SelectedTicket?.SubscriberId ? _ticketApartment : SelectedTicket?.Subscriber;
    public bool HasTicketSubscriber => TicketSubscriber is not null;

    public string TicketHeader => SelectedTicket is null ? "Заявка не выбрана"
        : $"Заявка № {SelectedTicket.Number} от {SelectedTicket.Date:dd.MM.yyyy} {SelectedTicket.Time:HH\\:mm}";
    public string TicketAddress => SelectedTicket is null ? ""
        : $"{TicketHouse?.AddressLine ?? SelectedTicket.House?.AddressLine}, под. {SelectedTicket.Section}, кв. {SelectedTicket.Apartment}";
    public string TicketHomeowner => TicketHouse?.Organization is { } o ? $"{o.Name}, {o.Branch}" : "не указан";
    public string TicketZone => TicketHouse?.Zone ?? "";
    public string TicketKindText => SelectedTicket?.KindLabel ?? "";
    public string TicketStatusText => SelectedTicket?.Status switch
    {
        TicketStatus.Done => SelectedTicket.DoneDate is { } d ? $"выполнена {d:dd.MM.yyyy}" : "выполнена",
        TicketStatus.Deferred => "отложена",
        TicketStatus.InProgress => "в работе",
        TicketStatus.Accepted => "принята",
        _ => ""
    };
    /// <summary>Просроченные заявки в журнале — красные.</summary>
    public Func<object?, RowTone> TicketTone => item =>
        item is WorkTicket t && TicketJournal.IsOverdue(t, shell.Today) ? RowTone.Debt : RowTone.None;

    public string TicketDueText => SelectedTicket is not { } ticket ? ""
        : $"до {TicketJournal.DueDate(ticket):dd.MM.yyyy}" + (IsSelectedTicketOverdue ? ", просрочена" : "");
    public bool IsSelectedTicketOverdue => SelectedTicket is { } t && TicketJournal.IsOverdue(t, shell.Today);

    public string TicketAcceptedBy => SelectedTicket?.AcceptedBy ?? "";
    public string TicketSubscriberName => TicketSubscriber?.FullName ?? "без лицевого счёта";
    public string TicketAccount => TicketSubscriber?.Account ?? "—";
    public string TicketContract => TicketSubscriber switch
    {
        null => "—",
        { ContractDate: null } => "договора нет",
        { ContractTerminated: { } end } s => $"{ContractNo(s)}от {s.ContractDate:dd.MM.yyyy} с {s.ContractParty}, расторгнут {end:dd.MM.yyyy}",
        var s => $"{ContractNo(s)}от {s.ContractDate:dd.MM.yyyy} с {s.ContractParty}"
    };
    public string TicketLastPayment => TicketSubscriber?.LastPaymentDate is { } d
        ? $"{d:dd.MM.yyyy} ({PaymentAge.AgoText(d, shell.Today)})"
        : "нет";
    public bool IsTicketPaymentLate => TicketSubscriber is { } s && PaymentAge.IsLate(s, shell.Today, shell.PaymentWarningMonths);

    private static string ContractNo(Subscriber s) => string.IsNullOrWhiteSpace(s.ContractNumber) ? "" : $"№ {s.ContractNumber} ";
    public string TicketNotes => TicketSubscriber?.Notes is { Length: > 0 } n ? n : "—";

    public bool CanAcceptTickets => shell.User is not null && RoleCatalog.Can(shell.User.Role, AppModule.Disp, out var level) && level == RoleCatalog.AccessLevel.Edit;

    public bool CanEditSelectedTicket => shell.User is not null && SelectedTicket is not null && CanAcceptTickets &&
                                         RoleCatalog.CanEditTicket(shell.User.Role, shell.User.Id, SelectedTicket);

    public string TicketRightsHint => shell.User is null || SelectedTicket is null ? ""
        : CanEditSelectedTicket ? ""
        : !CanAcceptTickets ? $"Роль «{RoleCatalog.Title(shell.User.Role)}» смотрит заявки без правки."
        : $"Заявку принял(а) {SelectedTicket.AcceptedBy}: пользователь АДС правит только свои заявки, чужую меняет начальник АДС.";

    public bool HasTicketRightsHint => TicketRightsHint.Length > 0;


    public string HouseHomeowner => shell.SelectedHouse?.Organization is { } o ? $"{o.Name}, {o.Branch}" : "не указан";
    public string HouseHomeownerPhones => shell.SelectedHouse?.Organization?.Phones ?? "";
    public string HouseOpenTickets => shell.SelectedHouse is null ? ""
        : shell.HouseOpenTickets.ToString(CultureInfo.InvariantCulture);

    private string ScopeApartment => shell.SelectedSubscriber?.HouseId == shell.SelectedHouse?.Id && shell.SelectedSubscriber is not null
        ? shell.SelectedSubscriber.Apartment
        : shell.FindApartment.Trim();


    private Subscriber? _ticketApartment;
    private int _ticketsVersion;
    private int _apartmentVersion;
    /// <summary>Отбор, по которому загружен журнал: тот же отбор без <c>force</c> повторно не запрашивается.</summary>
    private (TicketFilter Filter, int Year)? _loadedFor;

    internal async Task LoadTicketYearsAsync()
    {
        EnsureTicketFilter();
        IReadOnlyList<int> years;
        try
        {
            years = await shell.Store.LoadTicketYearsAsync();
        }
        catch (StoreException e)
        {
            shell.Status = e.Message;
            return;
        }
        TicketYears.Clear();
        foreach (var y in years) TicketYears.Add(y);
        OnPropertyChanged(nameof(TicketYear));
    }

    /// <summary>Заявки прежнего сотрудника забываются при смене пользователя.</summary>
    internal void Forget()
    {
        _ticketsVersion++;
        _apartmentVersion++;
        _oekVersion++;
        _oekTickets = [];
        _loadedFor = null;
        _ticketApartment = null;
        DiscardNewTicketDraft();
        DiscardTicketEdits();
        SelectedTicket = null;
        Tickets.Clear();
        TicketYears.Clear();
        TicketMonths.Clear();
        OnPropertyChanged(nameof(TicketCountText));
    }

    private TicketFilter CurrentTicketFilter()
    {
        var filter = new TicketFilter
        {
            From = TicketFrom is { } f ? DateOnly.FromDateTime(f) : null,
            To = TicketTo is { } t ? DateOnly.FromDateTime(t) : null,
            Kind = KindFilter?.Value,
            Status = StatusFilter?.Value,
            OnlyOpen = OnlyOpenTickets,
            OverdueOn = OnlyOverdueTickets ? shell.Today : null,
            Text = TicketSearch
        };
        return ScopeFilter?.Value switch
        {
            TicketScope.House when shell.SelectedHouse is not null => filter with { HouseId = shell.SelectedHouse.Id },
            TicketScope.Apartment when shell.SelectedHouse is not null =>
                filter with { HouseId = shell.SelectedHouse.Id, Apartment = ScopeApartment },
            _ => filter
        };
    }

    internal void RefreshTickets() => _ = RefreshTicketsAsync();

    /// <summary>
    /// Журнал и помесячная сводка по текущему отбору — запросом к серверу (ADR-0015). Ответ на устаревший отбор
    /// отбрасывается; <paramref name="force"/> перечитывает и тот же отбор (после записи заявки).
    /// </summary>
    internal async Task RefreshTicketsAsync(bool force = false)
    {
        EnsureTicketFilter();
        if (_holdTicketRefresh || !shell.SeesTickets) return;
        var filter = CurrentTicketFilter();
        if (!force && _loadedFor == (filter, TicketYear)) return;
        _loadedFor = (filter, TicketYear);
        var version = ++_ticketsVersion;
        List<WorkTicket> rows;
        IReadOnlyList<TicketMonthStat> months;
        try
        {
            // Помесячная сводка — за выбранный год, по тому же дому/квартире и виду, без отбора по датам.
            var rowsTask = shell.Store.LoadTicketsAsync(filter);
            var monthsTask = shell.Store.LoadTicketMonthsAsync(TicketYear, filter);
            rows = await rowsTask;
            months = await monthsTask;
        }
        catch (StoreException e)
        {
            shell.Status = e.Message;
            _loadedFor = null;
            return;
        }
        if (version != _ticketsVersion) return;

        shell.LinkTickets(rows);
        var keep = SelectedTicket?.Id;
        Tickets.Clear();
        foreach (var t in rows)
            Tickets.Add(t);
        if (rows.Count == TicketQueries.MaxResults)
            shell.Status = $"Показаны последние {TicketQueries.MaxResults} заявок. Сузьте отбор, чтобы увидеть остальные.";
        if (keep is not null)
            SelectedTicket = Tickets.FirstOrDefault(t => t.Id == keep)
                ?? (shell.Module == AppModule.Ticket ? SelectedTicket : null);
        OnPropertyChanged(nameof(JournalSelectedTicket));

        ShowTicketMonths(months);
        OnPropertyChanged(nameof(TicketCountText));
        OnPropertyChanged(nameof(TicketPeriodText));
        OnPropertyChanged(nameof(TicketMonthsCaption));
    }

    private void ShowTicketMonths(IReadOnlyList<TicketMonthStat> stats)
    {
        var from = TicketFrom is { } f ? DateOnly.FromDateTime(f) : (DateOnly?)null;
        var to = TicketTo is { } t ? DateOnly.FromDateTime(t) : (DateOnly?)null;
        TicketMonths.Clear();
        foreach (var m in stats)
        {
            var month = TicketFilter.ForMonth(TicketYear, m.Month);
            var selected = from == month.From && to == month.To;
            TicketMonths.Add(new TicketMonthRow(shell.Months[m.Month - 1], m, selected, SelectTicketMonthCommand, m.Month));
        }
    }

    /// <summary>Договор, последняя оплата и примечание квартиры открытой заявки — отдельным запросом.</summary>
    private async Task LoadTicketApartmentAsync()
    {
        var version = ++_apartmentVersion;
        Subscriber? apartment = null;
        if (SelectedTicket is { SubscriberId: not null } t)
        {
            try
            {
                apartment = await shell.Store.LoadTicketApartmentAsync(t.Id);
            }
            catch (StoreException e)
            {
                shell.Status = e.Message;
            }
        }
        if (version != _apartmentVersion) return;
        _ticketApartment = apartment;
        NotifyTicketSubscriber();
    }

    private int _repeatCallVersion;

    internal void ClearRepeatCallTickets()
    {
        _repeatCallVersion++;
        RepeatCallTickets.Clear();
        RepeatCallStatus = "";
    }

    [RelayCommand]
    private async Task CheckRepeatCall()
    {
        var house = IsNewTicketOpen ? NewTicketHouse : shell.SelectedHouse;
        if (!CanAcceptTickets) return;
        if (house is null)
        {
            ClearRepeatCallTickets();
            RepeatCallStatus = "Выберите улицу и дом для проверки открытых заявок.";
            return;
        }
        var apartment = IsNewTicketOpen ? NewTicketApartment.Trim() : ScopeApartment.Trim();

        ClearRepeatCallTickets();
        var version = _repeatCallVersion;
        RepeatCallStatus = "Проверяем открытые заявки…";
        try
        {
            var houseTickets = await shell.Store.LoadTicketsAsync(new TicketFilter { HouseId = house.Id, OnlyOpen = true });
            var apartmentTickets = apartment.Length == 0 ? [] :
                await shell.Store.LoadTicketsAsync(new TicketFilter { HouseId = house.Id, Apartment = apartment, OnlyOpen = true });
            if (version != _repeatCallVersion) return;

            var results = apartmentTickets.Concat(houseTickets).DistinctBy(t => t.Id).ToList();
            shell.LinkTickets(results);
            foreach (var ticket in results)
                RepeatCallTickets.Add(ticket);
            RepeatCallStatus = results.Count == 0 ? "По этому дому открытых заявок нет."
                : apartment.Length == 0 ? "Открытые заявки по дому."
                : "Открытые заявки по дому. Заявки выбранной квартиры показаны первыми.";
        }
        catch (StoreException e)
        {
            if (version == _repeatCallVersion) RepeatCallStatus = e.Message;
        }
    }

    [RelayCommand]
    private void OpenRepeatCallTicket(WorkTicket? ticket)
    {
        if (!CanAcceptTickets || ticket is null || !RepeatCallTickets.Contains(ticket)) return;
        OpenTicketCard(ticket);
    }

    internal void NotifyTicketPanel()
    {
        OnPropertyChanged(nameof(HouseHomeowner));
        OnPropertyChanged(nameof(HouseHomeownerPhones));
        OnPropertyChanged(nameof(HouseOpenTickets));
        OnPropertyChanged(nameof(CanAcceptTickets));
        OnPropertyChanged(nameof(TicketMonthsCaption));
    }

    internal void BindTicket()
    {
        TicketConflictNotice = "";
        TicketEditStreet = TicketHouse?.Street;
        TicketEditHouse = TicketHouse;
        TicketSection = SelectedTicket?.Section ?? "";
        TicketApartmentNumber = SelectedTicket?.Apartment ?? "";
        TicketPhone = SelectedTicket?.Phone ?? "";
        TicketState = null;
        TicketFault = SelectedTicket?.Fault ?? "";
        TicketWork = SelectedTicket?.WorkDone ?? "";
        TicketMechanic = SelectedTicket?.Mechanic ?? "";
        TicketDoneDate = SelectedTicket?.DoneDate?.ToString("dd.MM.yyyy") ?? "";
        TicketState = SelectedTicket is { } t ? TicketStates.Single(s => s.Value == t.Status) : null;
        OnPropertyChanged(nameof(MechanicNames));
        OnPropertyChanged(nameof(TicketHouse));
        OnPropertyChanged(nameof(TicketHeader));
        OnPropertyChanged(nameof(TicketAddress));
        OnPropertyChanged(nameof(TicketHomeowner));
        OnPropertyChanged(nameof(TicketZone));
        OnPropertyChanged(nameof(TicketKindText));
        OnPropertyChanged(nameof(TicketStatusText));
        OnPropertyChanged(nameof(TicketDueText));
        OnPropertyChanged(nameof(IsSelectedTicketOverdue));
        OnPropertyChanged(nameof(TicketAcceptedBy));
        OnPropertyChanged(nameof(CanEditSelectedTicket));
        OnPropertyChanged(nameof(CanAcceptTickets));
        OnPropertyChanged(nameof(TicketRightsHint));
        OnPropertyChanged(nameof(HasTicketRightsHint));
        NotifyTicketSubscriber();
        shell.NotifyWindowTitle();
        _ticketEditBaseline = CaptureTicketEdit();
        // Каждый раз заново: после оплаты в карточке последняя оплата квартиры уже другая.
        _ = LoadTicketApartmentAsync();
    }

    private void NotifyTicketSubscriber()
    {
        OnPropertyChanged(nameof(TicketSubscriber));
        OnPropertyChanged(nameof(HasTicketSubscriber));
        OnPropertyChanged(nameof(TicketSubscriberName));
        OnPropertyChanged(nameof(TicketAccount));
        OnPropertyChanged(nameof(TicketContract));
        OnPropertyChanged(nameof(TicketLastPayment));
        OnPropertyChanged(nameof(IsTicketPaymentLate));
        OnPropertyChanged(nameof(TicketNotes));
    }

    private void SetPeriod(DateOnly? from, DateOnly? to)
    {
        // Обе даты меняем разом, чтобы журнал пересчитался один раз.
        _holdTicketRefresh = true;
        TicketFrom = from?.ToDateTime(TimeOnly.MinValue);
        TicketTo = to?.ToDateTime(TimeOnly.MinValue);
        _holdTicketRefresh = false;
        RefreshTickets();
    }


    [RelayCommand]
    private void PeriodToday() => SetPeriod(shell.Today, shell.Today);

    [RelayCommand]
    private void PeriodMonth() => SelectTicketMonth(shell.Today.Year == TicketYear ? shell.Today.Month : 1);

    [RelayCommand]
    private void PeriodYear() => SetPeriod(new DateOnly(TicketYear, 1, 1), new DateOnly(TicketYear, 12, 31));

    [RelayCommand]
    private void PeriodAll() => SetPeriod(null, null);

    [RelayCommand]
    private void SelectTicketMonth(int month)
    {
        var f = TicketFilter.ForMonth(TicketYear, month);
        SetPeriod(f.From, f.To);
    }

    private DateOnly OekDay => OekDate is { } d ? DateOnly.FromDateTime(d) : shell.Today;
    /// <summary>Заявки, принятые в <see cref="OekDay"/>: для предупреждения и списка ОЭК.</summary>
    private List<WorkTicket> _oekTickets = [];
    private int _oekVersion;

    public string OekWarning
    {
        get
        {
            var done = _oekTickets.Count(t => t.Status == TicketStatus.Done);
            return _oekTickets.Count == 0 ? $"За {OekDay:dd.MM.yyyy} заявок нет."
                : _oekTickets.Count > done ? $"За {OekDay:dd.MM.yyyy} принято {_oekTickets.Count}, выполнено {done}. Список для ОЭК скрыт."
                : $"За {OekDay:dd.MM.yyyy} принято {_oekTickets.Count}, выполнены все. Можно выгрузить список для ОЭК.";
        }
    }

    /// <summary>Перечитывает заявки дня для ОЭК: при смене дня, после входа и после записи заявки.</summary>
    public async Task LoadOekDayAsync()
    {
        var version = ++_oekVersion;
        var day = OekDay;
        List<WorkTicket> list = [];
        if (shell.SeesTickets)
        {
            try
            {
                list = await shell.Store.LoadTicketsAsync(new TicketFilter { From = day, To = day });
            }
            catch (StoreException e)
            {
                shell.Status = e.Message;
            }
        }
        if (version != _oekVersion) return;
        _oekTickets = list;
        OnPropertyChanged(nameof(OekWarning));
    }

    /// <summary>Список для ОЭК за выбранный день в Excel; при невыполненных заявках не выводится (Q-02).</summary>
    [RelayCommand]
    private async Task ExportOek()
    {
        var day = OekDay;
        await LoadOekDayAsync();
        if (TicketJournal.ForOek(_oekTickets, day) is not { Count: > 0 } list) { shell.Status = OekWarning; return; }
        shell.Export($"заявки-для-оэк-за-{day:dd.MM.yyyy}", $"список для ОЭК за {day:dd.MM.yyyy}", path => XlsxTable.Write(path,
            $"Заявки для ОЭК за {day:dd.MM.yyyy}",
            ["№", "Время", "Адрес", "Кв.", "ФИО", "Неисправность", "Что сделано", "Выполнена", "Механик"],
            list.Select(t => new object?[]
            {
                t.Number, t.Time.ToString("HH\\:mm"), shell.Houses.FirstOrDefault(h => h.Id == t.HouseId)?.AddressLine, t.Apartment,
                t.Subscriber?.FullName, t.Fault, t.WorkDone, t.DoneDate?.ToString("dd.MM.yyyy"), t.Mechanic
            })));
    }

    [RelayCommand]
    private void PrintWorkOrder()
    {
        if (SelectedTicket is not { } t) { shell.Status = "Выберите заявку в журнале."; return; }
        var address = TicketAddress;
        shell.OpenPdf(MainViewModel.PrintPath("наряд-заказ", t.Number.ToString()), $"наряд-заказ № {t.Number}", path => PdfForms.WorkOrder(t, address, path));
    }

    [RelayCommand]
    private async Task OpenTicketSubscriber()
    {
        if (TicketSubscriber is not { } s) { shell.Status = "У заявки нет лицевого счёта."; return; }
        await shell.OpenSubscriberAsync(s);
    }

    [RelayCommand]
    private async Task OpenTicketContract()
    {
        if (TicketSubscriber is not { } s) { shell.Status = "У заявки нет лицевого счёта, договора не найти."; return; }
        await shell.OpenSubscriberAsync(s, AppModule.Contract);
    }

    [RelayCommand]
    private async Task OpenTicketHouse()
    {
        if (TicketHouse is not { } h) return;
        await shell.OpenHouseCommand.ExecuteAsync(h);
    }

    [RelayCommand]
    private void EditTicket()
    {
        if (SelectedTicket is null) { shell.Status = "Выберите заявку в журнале."; return; }
        if (!CanEditSelectedTicket) { shell.Status = TicketRightsHint; return; }
        OpenTicketCard(SelectedTicket);
    }

    [RelayCommand]
    private void OpenTicket()
    {
        if (SelectedTicket is null) { shell.Status = "Выберите заявку в журнале."; return; }
        OpenTicketCard(SelectedTicket);
    }

    private void OpenTicketCard(WorkTicket ticket)
    {
        if (!shell.TryLeaveEdits(() => { OpenTicketCard(ticket); return Task.CompletedTask; })) return;
        shell.GoCommand.Execute(AppModule.Ticket);
        if (shell.Module == AppModule.Ticket) SelectedTicket = ticket;
    }

    [RelayCommand]
    private async Task AcceptTicket()
    {
        if (shell.User is null) return;
        if (!CanAcceptTickets) { shell.Status = $"Роль «{RoleCatalog.Title(shell.User.Role)}» не принимает заявки."; return; }
        var house = IsNewTicketOpen ? NewTicketHouse : shell.SelectedHouse;
        if (house is null) { shell.Status = "Выберите дом для новой заявки."; return; }
        if (string.IsNullOrWhiteSpace(NewTicketFault)) { shell.Status = "Опишите неисправность перед приёмом заявки."; return; }
        var contextualSubscriber = shell.SelectedSubscriber?.HouseId == house.Id ? shell.SelectedSubscriber : null;
        var section = IsNewTicketOpen ? NewTicketSection.Trim() : contextualSubscriber?.Section ?? shell.FindSection.Trim();
        var apartment = IsNewTicketOpen ? NewTicketApartment.Trim() : contextualSubscriber?.Apartment ?? shell.FindApartment.Trim();
        var subscriber = contextualSubscriber is { } selected
            && selected.Section.Trim() == section && selected.Apartment.Trim() == apartment ? selected : null;
        var request = new CreateTicketRequest(
            house.Id,
            NewTicketFault.Trim(),
            (NewTicketKind?.Value ?? TicketKind.Antenna).ToString(),
            subscriber?.Id,
            section,
            apartment,
            string.IsNullOrWhiteSpace(NewTicketPhone) ? subscriber?.Phone ?? "" : NewTicketPhone.Trim(),
            (NewTicketMechanic ?? "").Trim());
        var user = shell.User;
        var module = shell.Module;
        var draft = CaptureNewTicketDraft();
        await shell.Save(async () =>
        {
            var number = await shell.Store.AcceptTicketAsync(request, user);
            if (shell.User != user || shell.Module != module) return;
            await shell.ReloadTicketsAsync();
            if (shell.User != user || shell.Module != module) return;
            ClearRepeatCallTickets();
            if (CaptureNewTicketDraft() == draft) DiscardNewTicketDraft();
            SelectedTicket = Tickets.FirstOrDefault(t => t.Number == number);
            shell.Status = $"Принята заявка № {number}.";
            shell.Module = AppModule.Disp;
        });
    }

    private void ReconcileTicketDraft(WorkTicket current)
    {
        var original = _ticketEditBaseline!;
        var draft = CaptureTicketEdit()!;
        shell.LinkTickets([current]);
        SetProperty(ref _selectedTicket, current, nameof(SelectedTicket));
        OnPropertyChanged(nameof(JournalSelectedTicket));
        BindTicket();
        var latest = _ticketEditBaseline!;
        var changes = new List<string>();

        string Merge(string label, string initial, string mine, string saved)
        {
            if (initial != saved) changes.Add($"{label} — {(saved.Length == 0 ? "пусто" : saved)}");
            return mine == initial ? saved : mine;
        }

        TicketFault = Merge("Неисправность", original.Fault, draft.Fault, latest.Fault);
        TicketMechanic = Merge("Ответственный", original.Mechanic, draft.Mechanic, latest.Mechanic);
        TicketWork = Merge("Работы", original.Work, draft.Work, latest.Work);
        TicketPhone = Merge("Телефон", original.Phone, draft.Phone, latest.Phone);

        if ((original.Status, original.DoneDate) != (latest.Status, latest.DoneDate))
            changes.Add($"Состояние — {current.StatusLabel} {latest.DoneDate}".TrimEnd());
        var state = (draft.Status, draft.DoneDate) == (original.Status, original.DoneDate) ? latest : draft;
        TicketState = TicketStates.SingleOrDefault(s => s.Value == state.Status);
        TicketDoneDate = state.DoneDate;

        if ((original.HouseId, original.Section, original.Apartment) != (latest.HouseId, latest.Section, latest.Apartment))
            changes.Add($"Адрес — {TicketAddress}");
        if ((draft.HouseId, draft.Section, draft.Apartment) != (original.HouseId, original.Section, original.Apartment))
        {
            var house = shell.Houses.FirstOrDefault(h => h.Id == draft.HouseId);
            TicketEditStreet = house?.Street;
            TicketEditHouse = house;
            TicketSection = draft.Section;
            TicketApartmentNumber = draft.Apartment;
        }
        TicketConflictNotice = "Коллега изменил заявку. " + string.Join("; ", changes) +
            (changes.Count > 0 ? ". " : "") + "Проверьте черновик перед повторным сохранением.";
    }

    [RelayCommand]
    private async Task SaveTicket() => await SaveTicketCore(true);

    private async Task<bool> SaveTicketCore(bool returnToJournal)
    {
        if (SelectedTicket is null) return false;
        if (!CanEditSelectedTicket) { shell.Status = TicketRightsHint; return false; }
        if (string.IsNullOrWhiteSpace(TicketFault)) { shell.Status = "Опишите неисправность перед сохранением заявки."; return false; }
        if (TicketEditHouse is null) { shell.Status = "Выберите улицу и дом заявки."; return false; }
        var (id, number, accepted, revision) = (SelectedTicket.Id, SelectedTicket.Number, SelectedTicket.Date, SelectedTicket.Revision);
        var user = shell.User;
        var fault = TicketFault.Trim();
        var mechanic = (TicketMechanic ?? "").Trim();
        var work = TicketWork;
        var contact = new TicketContactRequest(TicketEditHouse.Id, TicketSection, TicketApartmentNumber, TicketPhone);
        var status = TicketState?.Value ?? SelectedTicket.Status;
        DateOnly? doneDate = null;
        if (status == TicketStatus.Done)
        {
            if (!MainViewModel.TryParseDate(TicketDoneDate, out doneDate) || doneDate is not { } d || d > shell.Today || d < accepted)
            {
                shell.Status = $"Дата выполнения — дд.мм.гггг, с {accepted:dd.MM.yyyy} по {shell.Today:dd.MM.yyyy}.";
                return false;
            }
        }
        var success = false;
        await shell.Save(async () =>
        {
            WorkTicket saved;
            try
            {
                saved = await shell.Store.SaveTicketAsync(id, revision, fault, mechanic, work, status, doneDate, contact);
            }
            catch (Exception e) when (e is StoreException { ConcurrentEdit: true } or Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
            {
                var current = await shell.Store.LoadTicketAsync(id);
                if (shell.User != user || SelectedTicket?.Id != id) return;
                ReconcileTicketDraft(current);
                shell.Status = TicketConflictNotice;
                return;
            }
            if (shell.User != user || SelectedTicket?.Id != id) return;
            SetProperty(ref _selectedTicket, saved, nameof(SelectedTicket));
            OnPropertyChanged(nameof(JournalSelectedTicket));
            BindTicket();
            await shell.ReloadTicketsAsync();
            if (shell.User != user || SelectedTicket?.Id != id) return;
            shell.LinkTickets([saved]);
            SelectedTicket = Tickets.FirstOrDefault(x => x.Id == id) ?? (returnToJournal ? null : saved);
            shell.Status = $"Заявка № {number} записана.";
            if (returnToJournal) shell.Module = AppModule.Disp;
            success = true;
        });
        return success;
    }
}

/// <summary>Клетка помесячной сводки: «Авг · 6 / 4».</summary>
public sealed class TicketMonthRow(string name, TicketMonthStat stat, bool selected, ICommand select, int month)
{
    public string Name { get; } = name;
    public int Month { get; } = month;
    public string Counts { get; } = stat.Accepted == 0 ? "—" : $"{stat.Accepted} / {stat.Done}";
    public bool HasOpen { get; } = stat.Open > 0;
    public bool IsSelected { get; } = selected;
    public string Tip { get; } = $"Принято {stat.Accepted}, выполнено {stat.Done}, не выполнено {stat.Open}. Нажмите — журнал за месяц.";
    public ICommand Select { get; } = select;
}
