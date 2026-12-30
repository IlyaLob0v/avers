using System.Collections.ObjectModel;
using System.Globalization;
using Avers.Contracts;
using Avers.Data;
using Avers.Desktop.Controls;
using Avers.Desktop.Data;
using Avers.Desktop.Printing;
using Avers.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Avers.Desktop.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly IAversStore _store;
    private readonly DateOnly _today;
    private List<House> _houses = [];
    private Dictionary<int, House> _housesById = [];
    /// <summary>Абоненты выбранного дома: грузятся при выборе дома, вся база в память не читается.</summary>
    private List<Subscriber> _subscribers = [];
    private int _houseSubscribersVersion;
    [ObservableProperty] private bool _isLoadingSubscriber;
    private bool _seesSubscribers;
    private Dictionary<int, decimal> _debtByHouse = [];
    /// <summary>Видит ли сотрудник заявки (модуль «Заявки»): только тогда программа их запрашивает.</summary>
    private bool _seesTickets;
    private int? _houseTicketsOf;
    private int _houseTicketsVersion;
    private bool _holdRefresh;
    private int? _intercomHouseId;

    public MainViewModel(IAversStore store)
    {
        _store = store;
        _today = store.Today;
        AccessScreen = new AccessViewModel(this);
        ChangeLogScreen = new ChangeLogViewModel(this);
        PhonebookScreen = new PhonebookViewModel(this);
        PprScreen = new PprViewModel(this);
        IntercomScreen = new IntercomViewModel(this);
        SchemeScreen = new SchemeViewModel(this);
        ReportsScreen = new ReportsViewModel(this);
        FinanceScreen = new FinanceViewModel(this);
        ReceiptsScreen = new ReceiptsViewModel(this);
        LegalScreen = new LegalViewModel(this);
        ArchiveScreen = new SubscriberArchiveViewModel(this);
        ContractsScreen = new ContractsViewModel(this);
        TicketsScreen = new TicketsViewModel(this);
    }

    internal IAversStore Store => _store;
    internal DateOnly Today => _today;
    internal IReadOnlyList<House> Houses => _houses;
    internal IReadOnlyList<Subscriber> HouseSubscribers => _subscribers;
    internal bool SeesTickets => _seesTickets;
    internal IReadOnlyDictionary<int, decimal> DebtByHouse => _debtByHouse;

    public AccessViewModel AccessScreen { get; }
    public ChangeLogViewModel ChangeLogScreen { get; }
    public PhonebookViewModel PhonebookScreen { get; }
    public PprViewModel PprScreen { get; }
    public IntercomViewModel IntercomScreen { get; }
    public SchemeViewModel SchemeScreen { get; }
    public ReportsViewModel ReportsScreen { get; }
    public FinanceViewModel FinanceScreen { get; }
    public ReceiptsViewModel ReceiptsScreen { get; }
    public LegalViewModel LegalScreen { get; }
    public SubscriberArchiveViewModel ArchiveScreen { get; }
    public ContractsViewModel ContractsScreen { get; }
    public TicketsViewModel TicketsScreen { get; }

    public ObservableCollection<AppUser> Users { get; } = [];
    public ObservableCollection<Street> Streets { get; } = [];
    public ObservableCollection<House> HousesOnStreet { get; } = [];
    public ObservableCollection<WorkTicket> HouseTickets { get; } = [];
    public ObservableCollection<Mechanic> Mechanics { get; } = [];
    public ObservableCollection<Material> Materials { get; } = [];
    public ObservableCollection<PaymentGridRow> PaymentRows { get; } = [];

    [ObservableProperty] private AppUser? _loginUser;
    [ObservableProperty] private string _loginName = "";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string? _loginError;
    /// <summary>Предупреждение на экране входа: адрес сервера без https://.</summary>
    [ObservableProperty] private string? _connectionWarning;
    [ObservableProperty] private AppUser? _user;
    [ObservableProperty] private AppModule _module = AppModule.Desktop;
    private Street? _selectedStreet;
    private House? _selectedHouse;
    [ObservableProperty] private Subscriber? _selectedSubscriber;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SearchByAddress))]
    private SearchMode _searchMode = SearchMode.Address;
    [ObservableProperty] private string _findStreet = "";
    [ObservableProperty] private string _findHouse = "";
    [ObservableProperty] private string _findSection = "";
    [ObservableProperty] private string _findApartment = "";
    [ObservableProperty] private string _findQuery = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSearchMatches))]
    private IReadOnlyList<SubscriberMatch> _searchMatches = [];
    [ObservableProperty] private SubscriberMatch? _selectedSearchMatch;
    [ObservableProperty] private string _paymentStatus = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText))] private string _status = "Готово.";
    public bool HasSearchMatches => SearchMatches.Count > 0;
    public bool HasSelectedSubscriber => SelectedSubscriber is not null;
    public bool SearchByAddress => SearchMode == SearchMode.Address;

    public string LoginRoleTitle => LoginUser is null ? "" : RoleCatalog.Title(LoginUser.Role);
    public bool ShowLogin => User is null;
    public bool ShowShell => User is not null;
    public bool IsShared => _store.IsShared;
    public string StoreTitle => _store.Title;

    public string WindowTitle => Module switch
    {
        AppModule.Abon => HasSelectedSubscriber ? $"Лицевой счёт · {SelectedSubscriber!.Account}" : "Поиск абонента",
        AppModule.Disp => $"Приём заявок от населения · {_today:dd.MM.yyyy}",
        AppModule.Ticket => TicketsScreen.SelectedTicket is not { } t ? "Заявка" : $"Заявка № {t.Number} от {t.Date:dd.MM.yyyy}",
        AppModule.Anten => IsHouseList ? "Дома Аверса" : SelectedHouse is null ? "Паспорт дома" : $"Паспорт дома · {SelectedHouse.AddressLine}",
        AppModule.AntenInfo => "Сведения по антенне / дому",
        AppModule.Scheme => SelectedHouse is null ? "Схема СКПТ" : $"Схема СКПТ · {SelectedHouse.AddressLine}",
        AppModule.Subscriber => "Данные и договор",
        AppModule.PrDubl => "Данные о платежах по единым квитанциям",
        AppModule.Contract => SelectedHouse is null ? "Договоры" : $"Договоры · {SelectedHouse.AddressLine}",
        AppModule.Print => "Печать документов абонента",
        AppModule.Ppr => "План и выполнение работ",
        AppModule.Legal => "Задолженность и судебные дела",
        AppModule.Claim => "Досудебное уведомление",
        AppModule.Reports => "Отчёты · Excel",
        AppModule.Finance => "Реестры ОЭК",
        AppModule.Phonebook => "Словарь",
        AppModule.Domofo => SelectedHouse is null ? "Домофон" : $"Домофон · {SelectedHouse.AddressLine}",
        AppModule.Reader => "Заявки и оборудование",
        AppModule.Access => "Сотрудники и роли",
        AppModule.ChangeLog => "Журнал изменений",
        _ => "Аверс"
    };

    public string WorkDateText => _today.ToString("dd.MM.yyyy");
    public bool HasFault => !string.IsNullOrWhiteSpace(SelectedHouse?.OpenFault);
    public bool FaultOverdue => HasFault && SelectedHouse?.OpenFaultPlannedFix is { } plan && plan < _today;
    public string FaultBanner => HasFault && SelectedHouse is { } h
        ? (FaultOverdue ? "Срок устранения прошёл. " : "")
          + $"Неисправность СКПТ: {h.OpenFault}"
          + (string.IsNullOrWhiteSpace(h.OpenFaultReason) ? "" : $" · Причина: {h.OpenFaultReason}")
          + (h.OpenFaultPlannedFix is { } date ? $" · План устранения: {date:dd.MM.yyyy}" : "")
        : "";
    public string ChargedText => Money(SelectedSubscriber is null ? 0 : Billing.Charged(DuePayments));
    public string PaidText => Money(SelectedSubscriber is null ? 0 : Billing.Paid(DuePayments));
    private decimal DueBalance => Billing.Balance(DuePayments);
    public string BalanceCaption => DueBalance < 0 ? "Переплата" : "Долг";
    public string DebtText => Money(DueBalance);
    public bool HasDebt => DueBalance > 0;
    private List<YearPayment> DuePayments => Billing.Due(SelectedSubscriber?.Payments ?? [], _today);
    public string ToPayText => SelectedCardPayment?.Payment is { } p
        ? Money(p.Tariff)
        : "";
    public string PaymentsCaption => $"Оплата за {CardPaymentYear ?? _today.Year} год";
    public string HouseCaption => SelectedHouse is null ? "" : SelectedHouse.AddressLine;
    public string HouseStats => SelectedHouse is null ? "" :
        $"{SelectedHouse.Floors} этажей · {SelectedHouse.Entrances} подъезда · {SelectedHouse.Risers} стояков · {SelectedHouse.Apartments} кв. · зона {SelectedHouse.Zone} · {(SelectedHouse.Serviced ? "на обслуживании" : "снят")} · индекс {SelectedHouse.PzhreuIndex} · счёт {SelectedHouse.PzhreuAccount}";

    public string HouseAptLine => SelectedSubscriber is null ? "" : $"{SelectedSubscriber.House.Number} / {SelectedSubscriber.Section} / {SelectedSubscriber.Apartment}";
    public string LastPayCell => SelectedSubscriber?.LastPaymentDate is { } d ? d.ToString("dd.MM") : "";
    public string ContractDateText => SelectedSubscriber?.ContractDate is { } d ? d.ToString("dd.MM.yyyy") : "";
    public string LastPprText => SelectedHouse?.LastPpr is { } d ? d.ToString("dd.MM.yyyy") : "";
    public IReadOnlyList<string> Months { get; } = ["Янв", "Фев", "Мар", "Апр", "Май", "Июн", "Июл", "Авг", "Сен", "Окт", "Ноя", "Дек"];

    /// <summary>Экран входа: в учебной базе — список пользователей, на сервере логин вводят руками.</summary>
    public void Start()
    {
        Users.Clear();
        foreach (var u in _store.LoginUsers())
            Users.Add(u);
        LoginUser = Users.FirstOrDefault(x => x.Login == DemoSeeder.StartLogin) ?? Users.FirstOrDefault();
    }

    /// <summary>Перечитать данные после записи: своя запись и чужие изменения в общей базе.</summary>
    internal async Task ReloadAsync()
    {
        var user = User;
        if (user is null) return;
        var snapshot = await _store.LoadAsync(user);
        if (User != user) return;
        _isReloading = true;
        try { await Apply(snapshot, user); }
        finally { _isReloading = false; }
    }

    private async Task Apply(AversSnapshot data, AppUser user)
    {
        var keepSubscriberId = SelectedSubscriber?.Id;
        var keepHouseId = SelectedHouse?.Id;
        _seesSubscribers = RoleCatalog.Can(user.Role, AppModule.Abon, out _);
        _seesTickets = RoleCatalog.Can(user.Role, AppModule.Disp, out _);
        PaymentWarningMonths = data.PaymentWarningMonths;
        PaymentConfirmFrom = data.PaymentConfirmFrom;

        Streets.Clear();
        foreach (var s in data.Streets)
            Streets.Add(s);

        _houses = data.Houses;
        _housesById = _houses.ToDictionary(h => h.Id);
        OnPropertyChanged(nameof(FindStreetSuggestions));
        OnPropertyChanged(nameof(FindHouseSuggestions));
        // Заявок в снимке нет: уже загруженные строки только переставляем на новые дома.
        LinkTickets(TicketsScreen.Tickets);
        LinkTickets(HouseTickets);
        LinkTickets(_apartmentTickets);

        Mechanics.Clear();
        foreach (var m in data.Mechanics) Mechanics.Add(m);
        Materials.Clear();
        foreach (var m in data.Materials) Materials.Add(m);
        PhonebookScreen.Organizations.Clear();
        foreach (var o in data.Organizations) PhonebookScreen.Organizations.Add(o);
        PhonebookScreen.RefreshEntries();

        RefreshTotals();

        // После записи остаёмся на том же доме и квартире; экраны пересчитываем один раз, в конце.
        var keep = keepHouseId is { } id ? _housesById.GetValueOrDefault(id) : null;
        _holdRefresh = true;
        SelectedStreet = Streets.FirstOrDefault(s => s.Id == keep?.StreetId);
        RefreshHouses();
        SelectedHouse = HousesOnStreet.FirstOrDefault(h => h.Id == keep?.Id);
        _holdRefresh = false;
        _intercomHouseId = null;
        TicketsScreen.BindTicket();
        await ShowHouseAsync(keepSubscriberId);
    }

    /// <summary>
    /// После входа: годы журнала, журнал со сводкой и итоги дня, без автоматически выбранной заявки.
    /// </summary>
    private async Task LoadTicketsAfterLoginAsync()
    {
        if (!_seesTickets) return;
        await Task.WhenAll(TicketsScreen.LoadTicketYearsAsync(), TicketsScreen.RefreshTicketsAsync(), TicketsScreen.LoadOekDayAsync());
    }

    /// <summary>
    /// После записи заявки перечитываются только заявки на экранах: журнал со сводкой, заявки дома и квартиры,
    /// итоги дня. Снимок справочников не трогаем.
    /// </summary>
    internal async Task ReloadTicketsAsync()
    {
        await TicketsScreen.RefreshTicketsAsync(force: true);
        await LoadHouseTicketsAsync(force: true);
        await LoadApartmentTicketsAsync(force: true);
        await TicketsScreen.LoadOekDayAsync();
    }

    /// <summary>Перед входом: заявки прежнего сотрудника забываются, всё запрашивается заново.</summary>
    private void ForgetTickets()
    {
        TicketsScreen.Forget();
        HouseTickets.Clear();
        _houseTicketsOf = null;
        _apartmentTickets = [];
        _apartmentTicketsOf = null;
        HouseOpenTickets = 0;
    }

    /// <summary>Связывает строки заявок с домами снимка (улица, организация).</summary>
    internal void LinkTickets(IEnumerable<WorkTicket> tickets)
    {
        foreach (var t in tickets)
            t.House = _housesById.GetValueOrDefault(t.HouseId) ?? t.House;
    }

    /// <summary>Невыполненные заявки выбранного дома — отдельным запросом: в паспорт приходят только последние 1000.</summary>
    internal int HouseOpenTickets { get; private set; }

    /// <summary>Заявки выбранного дома — для паспорта дома и числа невыполненных на экране приёма.</summary>
    private async Task LoadHouseTicketsAsync(bool force = false)
    {
        var house = Module is AppModule.Anten or AppModule.Disp or AppModule.Ticket ? SelectedHouse : null;
        if (!force && house?.Id == _houseTicketsOf) return;
        _houseTicketsOf = house?.Id;
        var version = ++_houseTicketsVersion;
        List<WorkTicket> list = [];
        var open = 0;
        if (house is not null && _seesTickets)
        {
            try
            {
                var listTask = _store.LoadTicketsAsync(new TicketFilter { HouseId = house.Id });
                var openTask = _store.LoadTicketsAsync(new TicketFilter { HouseId = house.Id, OnlyOpen = true });
                list = await listTask;
                open = (await openTask).Count;
            }
            catch (StoreException e)
            {
                if (version != _houseTicketsVersion) return;
                Status = e.Message;
                _houseTicketsOf = null;
            }
        }
        if (version != _houseTicketsVersion) return;
        LinkTickets(list);
        HouseOpenTickets = open;
        HouseTickets.Clear();
        foreach (var t in list)
            HouseTickets.Add(t);
        TicketsScreen.NotifyTicketPanel();
    }

    /// <summary>Загружает абонентов выбранного дома и открывает только явно указанную квартиру.</summary>
    private async Task ShowHouseAsync(int? subscriberId, bool afterPayment = false)
    {
        var version = ++_houseSubscribersVersion;
        var house = SelectedHouse;
        IsLoadingSubscriber = house is not null && _seesSubscribers;
        List<Subscriber> list = [];
        if (house is not null && _seesSubscribers)
        {
            try
            {
                var data = await _store.LoadHouseDataAsync(house.Id, subscriberId, afterPayment);
                if (SelectedHouse != house || version != _houseSubscribersVersion) return;
                if (afterPayment)
                {
                    if (data.PaymentConfirmFrom is not { } threshold || data.PaymentWarningMonths is not { } months)
                    {
                        // Сервер предыдущей версии отдаёт настройки только в общем снимке.
                        await ReloadAsync();
                        return;
                    }
                    PaymentConfirmFrom = threshold;
                    PaymentWarningMonths = months;
                }
                list = data.Link(house);
                // Сервер без поддержки selectedOnly возвращает полный список как обычно.
                if (afterPayment && data.SelectedOnly)
                {
                    var index = _subscribers.FindIndex(s => s.Id == subscriberId && s.HouseId == house.Id);
                    if (index < 0 || list.Count != 1 || list[0].Id != subscriberId || list[0].HouseId != house.Id)
                        throw new StoreException("Карточка абонента изменилась. Откройте её заново.");
                    _subscribers[index] = list[0];
                    list = _subscribers;
                }
            }
            catch (StoreException e) when (!afterPayment)
            {
                if (version == _houseSubscribersVersion) Status = e.Message;
            }
            finally
            {
                if (version == _houseSubscribersVersion) IsLoadingSubscriber = false;
            }
        }
        // Пока грузили, сотрудник мог выбрать другой дом.
        if (SelectedHouse != house || version != _houseSubscribersVersion) return;

        _subscribers = list;
        _holdRefresh = true;
        SelectedSubscriber = subscriberId is { } id
            ? list.FirstOrDefault(s => s.Id == id)
            : null;
        _holdRefresh = false;
        RefreshDerived();
    }

    /// <summary>Переходит к дому абонента и выбирает его квартиру.</summary>
    internal async Task ShowSubscriberAsync(int subscriberId, int houseId)
    {
        var house = _housesById.GetValueOrDefault(houseId);
        if (house is null)
        {
            SelectedSubscriber = null;
            Status = "Дом отсутствует в справочнике. Обновите данные и повторите поиск.";
            return;
        }
        _holdRefresh = true;
        SelectedStreet = Streets.First(s => s.Id == house.StreetId);
        SelectedHouse = house;
        _holdRefresh = false;
        await ShowHouseAsync(subscriberId);
    }

    /// <summary>Страница должников с текущим отбором.</summary>
    internal async Task LoadDebtsAsync()
    {
        if (!_seesSubscribers) return;
        await LegalScreen.LoadPageAsync();
    }

    private async Task LoadDebtTotalsAsync()
    {
        if (!_seesSubscribers) return;
        var user = User;
        try
        {
            var totals = await _store.LoadDebtTotalsAsync();
            if (User != user) return;
            _debtByHouse = totals;
        }
        catch (StoreException e)
        {
            Status = e.Message;
            return;
        }
        ReportsScreen.RefreshReport();
    }

    partial void OnLoginUserChanged(AppUser? value) => OnPropertyChanged(nameof(LoginRoleTitle));

    partial void OnUserChanged(AppUser? value)
    {
        ClearReaderTickets();
        OnPropertyChanged(nameof(ShowLogin));
        OnPropertyChanged(nameof(ShowShell));
        OnPropertyChanged(nameof(CanEditCard));
        OnPropertyChanged(nameof(CanEditSettings));
        OnPropertyChanged(nameof(CanEditHousePassport));
        PprScreen.RefreshRights();
        SchemeScreen.RefreshRights();
        IntercomScreen.RefreshRights();
        PhonebookScreen.RefreshRights();
        LegalScreen.RefreshRights();
        ReportsScreen.RefreshRights();
        TicketsScreen.NotifyTicketPanel();
        TicketsScreen.BindTicket();
        RebuildNavigation();
        NotifyWorkflowContextChanged();
        OnPropertyChanged(nameof(UserLine));
        OnPropertyChanged(nameof(CanOpenMap));
        OnPropertyChanged(nameof(UserRoleTitle));
        OnPropertyChanged(nameof(WindowTitle));
    }

    partial void OnModuleChanged(AppModule value)
    {
        // Пустая форма не должна переносить адрес предыдущего звонка в следующий.
        if (value != AppModule.Disp && TicketsScreen.IsNewTicketOpen && !TicketsScreen.HasNewTicketDraft)
            TicketsScreen.DiscardNewTicketDraft();
        _ = LoadHouseTicketsAsync();
        ContractsScreen.RefreshContractDocumentContext();
        if (value == AppModule.Reader) _ = LoadReaderTicketsAsync(force: true);
        else ClearReaderTickets();
        MarkCurrent();
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ModuleTitle));
        OnPropertyChanged(nameof(IsOnDesktop));
        if (value == AppModule.Access)
            _ = AccessScreen.LoadAsync();
        if (value == AppModule.ChangeLog)
            _ = ChangeLogScreen.LoadAsync();
        if (value == AppModule.Finance)
            _ = FinanceScreen.OpenAsync();
        if (value == AppModule.Scheme)
            _ = SchemeScreen.ShowSchemeAsync();
        if (value == AppModule.Domofo)
            _ = IntercomScreen.LoadTicketsAsync();
        if (value is AppModule.Legal or AppModule.Claim)
            _ = LoadDebtsAsync();
        if (value == AppModule.Reports)
        {
            _ = LoadDebtTotalsAsync();
            _ = ReportsScreen.LoadTicketCountsAsync();
        }
    }

    private void OnSelectedStreetChanged(Street? value)
    {
        PhonebookScreen.BindStreet(value);
        RefreshHouses();
        SelectedHouse = HousesOnStreet.FirstOrDefault();
    }

    /// <summary>План устранения неисправности на паспорте дома, дд.мм.гггг.</summary>
    [ObservableProperty] private string _editFaultFix = "";

    private void OnSelectedHouseChanged(House? value)
    {
        _ = LoadReaderTicketsAsync();
        TicketsScreen.ClearRepeatCallTickets();
        PhonebookScreen.BindHouse(value);
        EditFaultFix = value?.OpenFaultPlannedFix?.ToString("dd.MM.yyyy") ?? "";
        BindHouseEditBaseline();
        if (!_holdRefresh)
            _ = ShowHouseAsync(null);
    }

    partial void OnSelectedSubscriberChanged(Subscriber? value)
    {
        OnPropertyChanged(nameof(HasSelectedSubscriber));
        TicketsScreen.ClearRepeatCallTickets();
        PrintWithPayDate = value?.PrintAccountWithPayDate ?? true;
        PaymentAmount = "";
        PaymentStatus = "";
        CheckPendingPayment();
        if (!_holdRefresh)
        {
            if (value is null) RefreshDerived();
            else if (value.HouseId != SelectedHouse?.Id) _ = ShowSubscriberAsync(value.Id, value.HouseId);
            else _ = ShowHouseAsync(value.Id);
        }
    }


    private void RefreshHouses()
    {
        HousesOnStreet.Clear();
        if (SelectedStreet is null) return;
        foreach (var h in _houses.Where(x => x.StreetId == SelectedStreet.Id).OrderBy(x => x.Number, NaturalOrder.Instance))
            HousesOnStreet.Add(h);
    }

    /// <summary>Сводки по всей базе (ППР, отчёт): меняются только после записи, считаем их в <see cref="Apply"/>.</summary>
    private void RefreshTotals()
    {
        PprScreen.LoadPprYears();

        ReportsScreen.RefreshReport();
    }

    /// <summary>Всё, что зависит от выбранного дома и квартиры.</summary>
    private void RefreshDerived()
    {
        if (_holdRefresh) return;
        NotifyWorkflowContextChanged();
        // При входе журнал загружается один раз в LoadTicketsAfterLoginAsync.
        if (User is not null) TicketsScreen.RefreshTickets();
        _ = LoadHouseTicketsAsync();
        RebuildPayments();
        ArchiveScreen.SelectSubscriber(SelectedSubscriber?.Id);
        ReceiptsScreen.RebuildReceiptPeriods();

        var houseChanged = _intercomHouseId != SelectedHouse?.Id;
        if (houseChanged)
        {
            _intercomHouseId = SelectedHouse?.Id;
            SchemeScreen.ShowHouse(SelectedHouse);
        }
        IntercomScreen.Refresh(houseChanged);

        OnPropertyChanged(nameof(FaultBanner));
        OnPropertyChanged(nameof(HasFault));
        OnPropertyChanged(nameof(FaultOverdue));
        OnPropertyChanged(nameof(ChargedText));
        OnPropertyChanged(nameof(PaidText));
        OnPropertyChanged(nameof(DebtText));
        OnPropertyChanged(nameof(BalanceCaption));
        OnPropertyChanged(nameof(ReceiptMonthsText));
        OnPropertyChanged(nameof(ReceiptSumText));
        OnPropertyChanged(nameof(HasDebt));
        OnPropertyChanged(nameof(ToPayText));
        OnPropertyChanged(nameof(HouseCaption));
        OnPropertyChanged(nameof(HouseStats));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(ContractDateText));
        OnPropertyChanged(nameof(LastPprText));
        OnPropertyChanged(nameof(HouseAptLine));
        TicketsScreen.NotifyTicketPanel();
        RefreshCard();
        LegalScreen.BuildClaim();
    }

    internal void NotifyWindowTitle() => OnPropertyChanged(nameof(WindowTitle));

    private void RebuildPayments()
    {
        PaymentRows.Clear();
        var pays = Enumerable.Range(1, 12).Select(month => SelectedSubscriber?.Payments
            .FirstOrDefault(p => p.Year == (CardPaymentYear ?? _today.Year) && p.Month == month)).ToList();
        PaymentRows.Add(new PaymentGridRow("Тариф", pays.Select(p => p?.Tariff.ToString("N2") ?? "").ToArray()));
        PaymentRows.Add(new PaymentGridRow("Источник", pays.Select(p => p?.Source ?? "").ToArray()));
        PaymentRows.Add(new PaymentGridRow("Сумма", pays.Select(p => p?.Amount?.ToString("N2") ?? "").ToArray()));
        PaymentRows.Add(new PaymentGridRow("Дата оплаты", pays.Select(p => p?.PaidAt?.ToString("dd.MM") ?? "").ToArray()));
        PaymentRows.Add(new PaymentGridRow("Внёс", pays.Select(p => p?.RecordedBy ?? "").ToArray()));
    }

    [RelayCommand]
    private async Task Login()
    {
        LoginError = null;
        var login = ShowDemoAccounts ? SelectedDemoAccount.Login : IsShared ? LoginName.Trim() : LoginUser?.Login;
        if (string.IsNullOrEmpty(login)) { LoginError = IsShared ? "Введите логин." : "Выберите пользователя."; return; }
        try
        {
            var user = await _store.SignInAsync(login, Password);
            ForgetTickets();
            var finance = RoleCatalog.Can(user.Role, AppModule.Finance, out _);
            if (finance && !IsShared) throw new StoreException("Для работы с бухгалтерией подключитесь к серверу Аверса.");
            await Apply(finance ? new AversSnapshot() : await _store.LoadAsync(user), user);
            await LoadTicketsAfterLoginAsync();
            User = user;
        }
        catch (StoreException e)
        {
            TicketsScreen.ClearRepeatCallTickets();
            _store.SignOut();
            LoginError = e.Message;
            return;
        }
        Password = "";
        Module = User.Role switch
        {
            UserRole.Dispatcher => AppModule.Desktop,
            UserRole.Lawyer => AppModule.Legal,
            UserRole.Reader => AppModule.Reader,
            UserRole.Accountant or UserRole.ChiefAccountant => AppModule.Finance,
            UserRole.ChiefEngineer => AppModule.Anten,
            UserRole.AdsHead => AppModule.Abon,
            _ => AppModule.Desktop
        };
        Status = $"Вход: {User.DisplayName}, {RoleCatalog.Title(User.Role)}.";
    }

    [RelayCommand]
    private void Logout()
    {
        if (!TryLeaveEdits(() => { Logout(); return Task.CompletedTask; })) return;
        ++_houseSubscribersVersion;
        IsLoadingSubscriber = false;
        SearchMatches = [];
        SelectedSearchMatch = null;
        _store.SignOut();
        _paymentToConfirm = null;
        _paymentsAwaitingConfirmation.Clear();
        RequiresPaymentCheck = false;
        User = null;
        FinanceScreen.Clear();
        ResetWorkflows();
        LegalScreen.Clear();
        IntercomScreen.ClearTickets();
        ArchiveScreen.SelectSubscriber(null);
        _debtByHouse = [];
        _history.Clear();
        BackCommand.NotifyCanExecuteChanged();
        Module = AppModule.Desktop;
        Status = "Сеанс завершён.";
    }

    [RelayCommand]
    private void Go(AppModule page)
    {
        if (!TryLeaveEdits(() => { Go(page); return Task.CompletedTask; })) return;
        if (User is null) return;
        // Право на окно — как у кнопки модуля, которому оно принадлежит (NavCatalog).
        if (NavCatalog.Owner(page) is { } owner && !CanEnterModule(page))
        {
            Status = $"Раздел «{owner.Title}» для роли «{RoleCatalog.Title(User.Role)}» закрыт.";
            return;
        }
        if (page != Module)
            Remember(Module);
        PrepareContextualNavigation(page);
        Module = page;
        Status = WindowTitle;
    }

    /// <summary>Кнопка «Карта»: дома видны тем, у кого есть просмотр раздела «Дома и антенны».</summary>
    public bool CanOpenMap => User is not null && RoleCatalog.Can(User.Role, AppModule.Anten, out var level) && level != RoleCatalog.AccessLevel.ScreenOnly;

    /// <summary>Офлайн-карта в браузере: на заявках — дом выбранной заявки, на остальных экранах — выбранный дом.</summary>
    [RelayCommand]
    private void OpenMap()
    {
        var house = Module is AppModule.Disp or AppModule.Ticket ? TicketsScreen.TicketHouse ?? SelectedHouse : SelectedHouse;
        if (_store.MapAddress(house?.Id) is not { } address)
        {
            Status = "Карта работает, когда программа подключена к серверу Аверса.";
            return;
        }
        OpenFile(address.ToString());
        Status = house is null ? "Карта открыта в браузере." : $"Карта открыта в браузере: {house.AddressLine}.";
    }

    [RelayCommand]
    private void SetSearch(SearchMode mode) => SearchMode = mode;

    /// <summary>Ищет сервер (или учебная база); программа переходит к дому найденного абонента.</summary>
    [RelayCommand]
    private async Task Find()
    {
        if (!TryLeaveEdits(Find)) return;
        var user = User;
        if (user is null) return;
        ClearSubscriberSelection();
        var version = _houseSubscribersVersion;
        var module = Module;
        var mode = SearchMode;
        var query = FindQuery;
        var street = FindStreet;
        var house = FindHouse;
        var apartment = FindApartment;
        var section = FindSection;
        try
        {
            var matches = await _store.FindSubscribersAsync(mode, query, street, house, apartment, section);
            if (User != user || version != _houseSubscribersVersion || Module != module) return;
            if (matches.Count == 0) { Status = "Абонент не найден."; return; }
            if (matches.Count > 1)
            {
                SelectedSubscriber = null;
                SearchMatches = matches;
                Status = matches.Count == SubscriberSearch.MaxResults
                    ? $"Показаны первые {matches.Count} совпадений. Уточните адрес или лицевой счёт, если нужного абонента нет."
                    : $"Найдено несколько абонентов ({matches.Count}). Сверьте адрес и лицевой счёт.";
                return;
            }
            await OpenSearchMatch(matches[0]);
        }
        catch (StoreException e)
        {
            if (User == user && version == _houseSubscribersVersion && Module == module) Status = e.Message;
            return;
        }
    }

    [RelayCommand]
    private async Task FindApartmentInCurrentHouse()
    {
        if (!TryLeaveEdits(FindApartmentInCurrentHouse)) return;
        if (SelectedSubscriber is not { } subscriber) return;
        FindStreet = subscriber.House.Street.Name;
        FindHouse = subscriber.House.Number;
        SearchMode = SearchMode.Address;
        await Find();
    }

    [RelayCommand]
    private async Task OpenSearchMatch(SubscriberMatch? match)
    {
        if (match is null) return;
        if (!TryLeaveEdits(() => OpenSearchMatch(match))) return;
        await ShowSubscriberAsync(match.Id, match.HouseId);
        if (SelectedSubscriber?.Id == match.Id)
        {
            SearchMatches = [];
            SelectedSearchMatch = null;
            Status = $"Найден {match.Label}.";
        }
    }

    [RelayCommand]
    private async Task RecordPayment()
    {
        if (IsLoadingSubscriber) return;
        if (HasSearchMatches) return;
        if (SelectedSubscriber is not { } subscriber || User is not { } user) return;
        if (!CanEditCard)
        {
            PaymentStatus = Status = "Нет права вносить оплату.";
            return;
        }
        if (HasHouseEdits || HasCardEdits || HasSubscriberIdentityEdits)
        {
            PaymentStatus = Status = "Сохраните или отмените правки карточки и дома перед внесением оплаты.";
            return;
        }
        var key = (user.Id, subscriber.Id);
        var journal = _store.PaymentJournal;
        _paymentsAwaitingConfirmation.TryGetValue(key, out var request);
        if (journal is not null)
        {
            try
            {
                var previous = journal.Find(subscriber.Id);
                if (RequiresPaymentCheck || previous != request?.OperationId)
                {
                    _paymentsAwaitingConfirmation.Remove(key);
                    _paymentToConfirm = null;
                    await ResolvePendingPayment(journal, user, subscriber.Id, previous);
                    return;
                }
            }
            catch (StoreException e)
            {
                RequiresPaymentCheck = true;
                PaymentStatus = Status = e.Message;
                return;
            }
        }
        if (request is null)
        {
            var target = SelectedCardPayment?.Payment;
            if (target is not null && !subscriber.Payments.Any(p => p.Id == target.Id)) target = null;
            if (target is null)
            {
                PaymentStatus = Status = "Выберите год и месяц начисления для оплаты.";
                return;
            }
            if (target.Amount is not null)
            {
                PaymentStatus = Status = $"Месяц {target.Month:00}.{target.Year} уже оплачен. Выберите неоплаченный месяц.";
                return;
            }
            if (target.Year is < 2000 or > 2100)
            {
                PaymentStatus = Status = "Ввод оплат доступен за 2000–2100 годы; ранние операции просматривайте в архиве JACK.";
                return;
            }
            if (!TryParseDate(PaymentDate, out var paidAt) || paidAt > _today || paidAt?.Year < 2000)
            {
                PaymentStatus = Status = "Дата оплаты — дд.мм.гггг, с 2000 года и не позже сегодняшней.";
                return;
            }
            if (PaymentSource.Trim().Length > 40 || PaymentPayerName.Trim().Length > 250)
            {
                PaymentStatus = Status = "Источник — до 40 символов, плательщик — до 250.";
                return;
            }
            var sum = target.Tariff;
            if (!string.IsNullOrWhiteSpace(PaymentAmount) &&
                (!decimal.TryParse(PaymentAmount.Trim(), NumberStyles.Number, Ru, out sum) || sum < 0 || decimal.Round(sum, 2) != sum))
            {
                PaymentStatus = Status = "Сумма оплаты — число с точностью до копеек, например 150 или 150,50.";
                return;
            }
            var draft = new RecordPaymentRequest(target.Year, target.Month, sum, paidAt ?? _today,
                PaymentSource.Trim(), PaymentPayerName.Trim());
            var pending = (subscriber.Id, draft);
            if (sum >= PaymentConfirmFrom && _paymentToConfirm != pending)
            {
                _paymentToConfirm = pending;
                PaymentStatus = Status = $"Внести {Money(sum)} за {target.Month:00}.{target.Year}, л/с {subscriber.Account}? Нажмите «Внести оплату» ещё раз.";
                return;
            }
            _paymentToConfirm = null;
            request = draft with { OperationId = Guid.NewGuid() };
            try { journal?.Begin(subscriber.Id, request.OperationId.Value); }
            catch (StoreException e)
            {
                CheckPendingPayment();
                PaymentStatus = Status = e.Message;
                return;
            }
        }

        BeginWrite();
        try
        {
            PaymentDto paid;
            try
            {
                paid = await _store.RecordPaymentAsync(subscriber.Id, request, user);
            }
            catch (StoreException e)
            {
                if (User != user) return;
                if (e.OutcomeUnknown)
                    _paymentsAwaitingConfirmation[key] = request;
                else if (e.ConcurrentEdit)
                    _paymentsAwaitingConfirmation.Remove(key);
                var retry = _paymentsAwaitingConfirmation.ContainsKey(key);
                var warning = retry ? "" : FinishPayment(journal, subscriber.Id, request.OperationId!.Value);
                if (SelectedSubscriber?.Id != subscriber.Id) return;
                PaymentStatus = Status = retry
                    ? $"Подтверждение оплаты за {request.Month:00}.{request.Year}, л/с {subscriber.Account}, не получено. «Внести оплату» повторит ту же операцию. {e.Message}"
                    : e.Message + warning;
                return;
            }
            if (User != user || SelectedSubscriber?.Id != subscriber.Id) return;
            _paymentsAwaitingConfirmation.Remove(key);
            PaymentAmount = "";
            ResetPaymentDetails();
            var result = $"Внесена оплата {paid.Amount:N2} ₽ за {Months[paid.Month - 1]} {paid.Year}.";
            PaymentStatus = Status = result;
            try
            {
                await ShowHouseAsync(subscriber.Id, afterPayment: true);
            }
            catch (StoreException)
            {
                result += " Карточку обновить не удалось. Откройте её заново перед следующей оплатой.";
            }
            if (User != user || SelectedSubscriber?.Id != subscriber.Id) return;
            PaymentStatus = Status = result + FinishPayment(journal, subscriber.Id, request.OperationId!.Value);
        }
        finally
        {
            EndWrite();
        }
    }

    [RelayCommand]
    private async Task SaveHouse()
    {
        await SaveHouseEdits();
    }

    private async Task<bool> SaveHouseEdits()
    {
        if (SelectedHouse is not { } h) return false;
        if (!CanEditHousePassport)
        {
            Status = "Нет права редактировать паспорт дома.";
            return false;
        }
        if (!TryParseDate(EditFaultFix, out var fix))
        {
            Status = "План устранения — дата в виде дд.мм.гггг.";
            return false;
        }
        var org = h.Organization is { } o ? new HouseOrganizationRequest(o.Name, o.Branch, o.Address, o.Phones, o.HeadName, o.EngineerName) : null;
        return await TrySave(async () =>
        {
            await _store.SaveHousePassportAsync(h.Id, new HousePassportRequest(
                h.Antennas, h.AerialCables, h.Amplifiers, h.PowerSupplies, h.TechFloorKey, h.OtherNotes,
                h.OpenFault, h.OpenFaultReason, fix, org, h.Revision, h.Organization?.Revision ?? 0));
            // Как сохранил сервер: пустая неисправность снимает причину и план.
            h.OpenFault = string.IsNullOrWhiteSpace(h.OpenFault) ? null : h.OpenFault.Trim();
            h.OpenFaultReason = h.OpenFault is null || string.IsNullOrWhiteSpace(h.OpenFaultReason) ? null : h.OpenFaultReason.Trim();
            h.OpenFaultPlannedFix = h.OpenFault is null ? null : fix;
            EditFaultFix = h.OpenFaultPlannedFix?.ToString("dd.MM.yyyy") ?? "";
            OnPropertyChanged(nameof(FaultBanner));
            OnPropertyChanged(nameof(HasFault));
            OnPropertyChanged(nameof(FaultOverdue));
            await ReloadAsync();
            Status = "Паспорт дома сохранён.";
        });
    }

    /// <summary>Выполняет запись; отказ хранилища показывает в строке состояния.</summary>
    internal async Task Save(Func<Task> action)
    {
        await TrySave(action);
    }

    private async Task<bool> TrySave(Func<Task> action)
    {
        BeginWrite();
        try
        {
            await action();
            return true;
        }
        catch (StoreException e)
        {
            Status = e.Message;
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
        {
            Status = "Запись уже изменена другим сотрудником. Обновите сведения и повторите действие.";
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException e) when (DatabaseErrors.IsReferenceConflict(e))
        {
            Status = DatabaseErrors.LinkedDataMessage;
        }
        finally
        {
            EndWrite();
        }
        return false;
    }

    private int _activeWriteCount;

    private void BeginWrite()
    {
        _activeWriteCount++;
        IsSaving = true;
    }

    private void EndWrite() => IsSaving = --_activeWriteCount > 0;

    internal static string Money(decimal value) => value.ToString("N2") + " ₽";
}

public sealed class PaymentGridRow
{
    public PaymentGridRow(string title, string[] cells)
    {
        Title = title;
        var c = cells.Concat(Enumerable.Repeat("", 12)).Take(12).ToArray();
        Jan = c[0]; Feb = c[1]; Mar = c[2]; Apr = c[3]; May = c[4]; Jun = c[5];
        Jul = c[6]; Aug = c[7]; Sep = c[8]; Oct = c[9]; Nov = c[10]; Dec = c[11];
    }
    public string Title { get; }
    public string Jan { get; }
    public string Feb { get; }
    public string Mar { get; }
    public string Apr { get; }
    public string May { get; }
    public string Jun { get; }
    public string Jul { get; }
    public string Aug { get; }
    public string Sep { get; }
    public string Oct { get; }
    public string Nov { get; }
    public string Dec { get; }
}

public sealed class ReportMetric(string name, string value, bool on)
{
    public string Name { get; } = name;
    public string Value { get; } = value;
    public bool On { get; set; } = on;
}
