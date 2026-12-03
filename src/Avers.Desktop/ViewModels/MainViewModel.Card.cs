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

/// <summary>
/// Карточка квартиры, договор и оплаты: лицевой счёт, фамилия, кем абонент приходится квартире,
/// договор и с кем он заключён, последняя оплата и кто её внёс, сколько месяцев без оплаты (жёлтая подсветка),
/// заявки по квартире.
/// </summary>
public sealed partial class MainViewModel
{
    internal static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private int? _cardBoundId;
    private Subscriber? _cardEditorSource;
    /// <summary>Заявки квартиры выбранного абонента (свои и по адресу), новые сверху.</summary>
    private List<WorkTicket> _apartmentTickets = [];
    private int? _apartmentTicketsOf;
    private int _apartmentTicketsVersion;

    public ObservableCollection<CardPaymentRow> CardPayments { get; } = [];
    public ObservableCollection<WorkTicket> ApartmentTicketRows { get; } = [];
    public ObservableCollection<int> CardPaymentYears { get; } = [];
    public ObservableCollection<YearOption> CardTicketYears { get; } = [];

    [ObservableProperty] private int? _cardPaymentYear;
    [ObservableProperty] private CardPaymentRow? _selectedCardPayment;
    [ObservableProperty] private YearOption? _cardTicketYear;
    [ObservableProperty] private int _paymentWarningMonths = PaymentAge.DefaultWarningMonths;
    [ObservableProperty] private decimal? _editWarningMonths = PaymentAge.DefaultWarningMonths;
    [ObservableProperty] private decimal _paymentConfirmFrom = AppSetting.DefaultPaymentConfirmFrom;
    [ObservableProperty] private decimal? _editPaymentConfirmFrom = AppSetting.DefaultPaymentConfirmFrom;
    [ObservableProperty] private string _paymentAmount = "";

    /// <summary>Оплата, которую ждут подтвердить повторным нажатием: квартира и сумма.</summary>
    private (int SubscriberId, RecordPaymentRequest Request)? _paymentToConfirm;
    private readonly Dictionary<(int UserId, int SubscriberId), RecordPaymentRequest> _paymentsAwaitingConfirmation = new();
    [ObservableProperty] private string _editContractNumber = "";
    [ObservableProperty] private string _editContractDate = "";
    [ObservableProperty] private string _editContractTerminated = "";
    [ObservableProperty] private string _editContractHolder = "";
    [ObservableProperty] private string _editNotes = "";
    [ObservableProperty] private string _editBenefit = Subscriber.NoBenefit;
    [ObservableProperty] private bool _editIsLegalEntity;
    [ObservableProperty] private string _editInn = "";
    [ObservableProperty] private string _editKpp = "";
    [ObservableProperty] private string _editOgrn = "";
    [ObservableProperty] private string _editLegalAddress = "";
    [ObservableProperty] private string _editDirector = "";

    public IReadOnlyList<string> Benefits => Subscriber.Benefits;

    public string CardSurname => SelectedSubscriber?.LastName ?? "";
    public string CardNameRest => SelectedSubscriber is null ? "" : $"{SelectedSubscriber.FirstName} {SelectedSubscriber.Patronymic}".Trim();
    public string CardAccount => SelectedSubscriber?.Account ?? "";
    public string CardAddress => SelectedSubscriber is null ? "" :
        $"{SelectedSubscriber.House.AddressLine}, под. {SelectedSubscriber.Section}, кв. {SelectedSubscriber.Apartment}";
    /// <summary>Обслуживающая дом организация (в старом Аверсе — «домовладелец»).</summary>
    public string CardOrganization => SelectedSubscriber is null ? "" : ServiceOrganizations.Title(HouseOf(SelectedSubscriber).Organization);
    public string CardOrganizationPhones => SelectedSubscriber is null ? "" : HouseOf(SelectedSubscriber).Organization?.Phones ?? "";
    public string CardContractLine
    {
        get
        {
            if (SelectedSubscriber is not { } s) return "";
            var number = string.IsNullOrWhiteSpace(s.ContractNumber) ? "без номера" : $"№ {s.ContractNumber}";
            var date = s.ContractDate is { } d ? $" от {d:dd.MM.yyyy}" : "";
            var state = s.ContractTerminated is { } t ? $", расторгнут {t:dd.MM.yyyy}" : ", действует";
            return $"Договор {number}{date}{state}. Заключён с: {s.ContractParty}";
        }
    }

    /// <summary>Кнопка «Договор» на экране оплат: номер и дата, по клику — в договор.</summary>
    public string CardContractShort => SelectedSubscriber is not { } s ? "" :
        $"{(string.IsNullOrWhiteSpace(s.ContractNumber) ? "б/н" : s.ContractNumber)}{(s.ContractDate is { } d ? $" от {d:dd.MM.yyyy}" : "")} →";

    public bool IsPaymentLate => SelectedSubscriber is not null && PaymentAge.IsLate(SelectedSubscriber, _today, PaymentWarningMonths);
    public string LastPaymentAgo => SelectedSubscriber is null ? "" : PaymentAge.AgoText(SelectedSubscriber.LastPaymentDate, _today);

    /// <summary>«Последняя оплата 09.07.2026 · 95,00 ₽ за июль 2026 · ОЭК · внёс: … · оплатил: …».</summary>
    public string LastPaymentLine
    {
        get
        {
            if (SelectedSubscriber is not { } s) return "";
            var last = PaymentAge.LastPayment(s.Payments);
            if (last is null || (s.LastPaymentDate is { } d && last.PaidAt < d))
                return s.LastPaymentDate is { } only
                    ? $"Последняя оплата {only:dd.MM.yyyy} (подробностей нет в базе)"
                    : "Оплат не было";
            var parts = new List<string>
            {
                $"Последняя оплата {last.PaidAt:dd.MM.yyyy}",
                $"{last.Amount:N2} ₽ за {MonthName(last.Month)} {last.Year}"
            };
            if (!string.IsNullOrWhiteSpace(last.Source)) parts.Add(last.Source);
            parts.Add($"внёс: {(string.IsNullOrWhiteSpace(last.RecordedBy) ? "не записано" : last.RecordedBy)}");
            if (!string.IsNullOrWhiteSpace(last.PayerName)) parts.Add($"оплатил: {last.PayerName}");
            return string.Join(" · ", parts);
        }
    }

    public string PaymentWarningHint =>
        $"Жёлтым подсвечивается, если без оплаты {PaymentAge.MonthsText(PaymentWarningMonths)} и больше " +
        "(если оплат не было — считается от даты договора).";

    public bool CanEditCard => User is { } u && (u.CanEditAccount || u.Role is UserRole.Administrator or UserRole.AdsHead);
    public bool CanEditSettings => User?.Role is UserRole.Administrator or UserRole.AdsHead;

    partial void OnCardPaymentYearChanged(int? value)
    {
        RebuildCardPayments();
        RebuildPayments();
        OnPropertyChanged(nameof(PaymentsCaption));
    }
    partial void OnCardTicketYearChanged(YearOption? value) => RebuildApartmentTickets();
    public string PaymentConfirmHint => $"Пусто — по тарифу. От {Money(PaymentConfirmFrom)} оплату надо подтвердить.";

    partial void OnPaymentConfirmFromChanged(decimal value)
    {
        EditPaymentConfirmFrom = value;
        OnPropertyChanged(nameof(PaymentConfirmHint));
    }

    partial void OnPaymentWarningMonthsChanged(int value)
    {
        EditWarningMonths = value;
        RefreshCard();
    }

    /// <summary>Вызывается из <c>RefreshDerived</c>: всё, что зависит от выбранной квартиры.</summary>
    private void RefreshCard()
    {
        ContractsScreen.RebuildRows();

        if (_cardBoundId != SelectedSubscriber?.Id)
        {
            _cardBoundId = SelectedSubscriber?.Id;
            _cardEditorSource = SelectedSubscriber;
            BindCardEditors();
            ResetPaymentDetails();

            CardPaymentYears.Clear();
            foreach (var y in SelectedSubscriber?.Payments.Select(p => p.Year).Distinct().OrderDescending() ?? Enumerable.Empty<int>())
                CardPaymentYears.Add(y);
            CardPaymentYear = CardPaymentYears.Contains(_today.Year) ? _today.Year : CardPaymentYears.FirstOrDefault();
        }

        RebuildCardPayments();
        _ = LoadApartmentTicketsAsync();

        OnPropertyChanged(nameof(CardSurname));
        OnPropertyChanged(nameof(CardNameRest));
        OnPropertyChanged(nameof(CardAccount));
        OnPropertyChanged(nameof(CardAddress));
        OnPropertyChanged(nameof(CardOrganization));
        OnPropertyChanged(nameof(CardOrganizationPhones));
        OnPropertyChanged(nameof(CardContractLine));
        OnPropertyChanged(nameof(CardContractShort));
        OnPropertyChanged(nameof(IsPaymentLate));
        OnPropertyChanged(nameof(LastPaymentAgo));
        OnPropertyChanged(nameof(LastPaymentLine));
        OnPropertyChanged(nameof(PaymentWarningHint));
        OnPropertyChanged(nameof(CanEditCard));
        LegalScreen.RefreshRights();
        OnPropertyChanged(nameof(CanEditSettings));
    }

    private void BindCardEditors()
    {
        CardConflictNotice = "";
        BindSubscriberIdentityEditors();
        var s = _cardEditorSource;
        EditContractNumber = s?.ContractNumber ?? "";
        EditContractDate = s?.ContractDate?.ToString("dd.MM.yyyy") ?? "";
        EditContractTerminated = s?.ContractTerminated?.ToString("dd.MM.yyyy") ?? "";
        EditContractHolder = s?.ContractHolder ?? "";
        EditNotes = s?.Notes ?? "";
        EditBenefit = s?.Benefit ?? Subscriber.NoBenefit;
        EditIsLegalEntity = s?.IsLegalEntity ?? false;
        EditInn = s?.Inn ?? "";
        EditKpp = s?.Kpp ?? "";
        EditOgrn = s?.Ogrn ?? "";
        EditLegalAddress = s?.LegalAddress ?? "";
        EditDirector = s?.Director ?? "";
        _cardEditBaseline = CaptureCardEdits();
    }

    private void RebuildCardPayments()
    {
        var selected = SelectedCardPayment?.Payment;
        CardPayments.Clear();
        if (SelectedSubscriber is null || CardPaymentYear is null)
        {
            SelectedCardPayment = null;
            return;
        }
        foreach (var p in SelectedSubscriber.Payments.Where(p => p.Year == CardPaymentYear).OrderBy(p => p.Month))
            CardPayments.Add(new CardPaymentRow(p, MonthName(p.Month)));
        SelectedCardPayment = CardPayments.FirstOrDefault(r => selected is not null && r.Payment.Year == selected.Year && r.Payment.Month == selected.Month)
            ?? CardPayments.FirstOrDefault(r => r.Payment.Amount is null) ?? CardPayments.FirstOrDefault();
    }

    /// <summary>
    /// Заявки квартиры выбранного абонента — запрос при смене квартиры (или после записи заявки, <paramref name="force"/>).
    /// Новая квартира открывается на «Все годы», после записи выбранный год сохраняется.
    /// </summary>
    private async Task LoadApartmentTicketsAsync(bool force = false)
    {
        var s = SelectedSubscriber;
        if (!force && s?.Id == _apartmentTicketsOf) return;
        _apartmentTicketsOf = s?.Id;
        var version = ++_apartmentTicketsVersion;
        List<WorkTicket> list = [];
        if (s is not null && _seesTickets)
        {
            try
            {
                list = await _store.LoadApartmentTicketsAsync(s.Id);
            }
            catch (StoreException e)
            {
                Status = e.Message;
                _apartmentTicketsOf = null;
            }
        }
        if (version != _apartmentTicketsVersion) return;
        LinkTickets(list);
        _apartmentTickets = list;

        var keepYear = force ? CardTicketYear?.Year : null;
        CardTicketYears.Clear();
        CardTicketYears.Add(new YearOption(null, "Все годы"));
        foreach (var y in list.Select(t => t.Date.Year).Distinct().OrderDescending())
            CardTicketYears.Add(new YearOption(y, y.ToString(CultureInfo.InvariantCulture)));
        CardTicketYear = CardTicketYears.FirstOrDefault(y => y.Year == keepYear) ?? CardTicketYears[0];
        RebuildApartmentTickets();
    }

    private void RebuildApartmentTickets()
    {
        ApartmentTicketRows.Clear();
        foreach (var t in _apartmentTickets.Where(t => CardTicketYear?.Year is not { } year || t.Date.Year == year))
            ApartmentTicketRows.Add(t);
    }

    [RelayCommand]
    private void OpenContract()
    {
        if (SelectedSubscriber is null) return;
        Go(AppModule.Contract);
        ContractsScreen.SelectedContractRow = ContractsScreen.ContractRows.FirstOrDefault(r => r.Subscriber.Id == SelectedSubscriber.Id);
    }

    [RelayCommand]
    private void NewContract()
    {
        if (SelectedSubscriber is not { } s) return;
        EditContractNumber = "";
        EditContractDate = _today.ToString("dd.MM.yyyy");
        EditContractTerminated = "";
        EditContractHolder = "";
        Status = $"Новый договор для кв. {s.Apartment}: впишите номер и нажмите «Сохранить». Прежний договор останется в журнале изменений.";
    }

    [RelayCommand]
    private async Task TerminateContract()
    {
        if (SelectedSubscriber is null || !CanEditCard) return;
        EditContractTerminated = _today.ToString("dd.MM.yyyy");
        await SaveCard();
    }

    /// <summary>Бланк договора с согласием на обработку ПнД в Word: паспорт, ИНН и СНИЛС вписывают от руки.</summary>
    [RelayCommand]
    private void PrintContract()
    {
        if (SelectedSubscriber is not { } s) return;
        if (s.IsLegalEntity)
        {
            Status = "Для юрлиц согласованного шаблона договора пока нет. Гражданский бланк не применяется; прикрепите скан подписанного договора.";
            return;
        }
        OpenWord(PrintPath("договор", s.Account, ".docx"), $"договор {s.FullName}", path => WordForms.Contract(ContractForm.Text(s), path));
    }

    [RelayCommand]
    private async Task SaveCard()
    {
        await SaveCardEdits();
    }

    private async Task<bool> SaveCardEdits()
    {
        if (SelectedSubscriber is null) return false;
        if (!CanEditCard)
        {
            Status = "Нет права править договор и примечание (нужно право правки лицевого счёта).";
            return false;
        }
        if (!TryParseDate(EditContractDate, out var signed) || !TryParseDate(EditContractTerminated, out var ended))
        {
            Status = "Дата договора — в виде дд.мм.гггг или пусто.";
            return false;
        }
        if (signed is not null && ended is not null && ended < signed)
        {
            Status = "Договор не может быть расторгнут раньше, чем заключён.";
            return false;
        }
        if (EditIsLegalEntity && Subscriber.RequisitesError(EditInn, EditKpp, EditOgrn) is { } requisites)
        {
            Status = requisites;
            return false;
        }

        var s = SelectedSubscriber;
        var user = User;
        var legal = EditIsLegalEntity
            ? new LegalEntityRequest(EditInn.Trim(), EditKpp.Trim(), EditOgrn.Trim(), EditLegalAddress.Trim(), EditDirector.Trim())
            : null;
        return await TrySave(async () =>
        {
            try
            {
                await _store.SaveContractAsync(s.Id, new UpdateContractRequest(
                    EditContractNumber.Trim(), signed, ended, EditContractHolder.Trim(), EditNotes.Trim(), EditBenefit, legal,
                    HasSubscriberIdentityEdits ? CaptureSubscriberIdentity() : null, _cardEditorSource!.CardRevision));
            }
            catch (StoreException e) when (e.ConcurrentEdit)
            {
                var records = await _store.LoadHouseAsync(HouseOf(s), s.Id);
                if (User != user || SelectedSubscriber?.Id != s.Id) throw;
                var current = records.FirstOrDefault(x => x.Id == s.Id) ?? throw new StoreException("Абонент больше недоступен.");
                ReconcileCardDraft(current);
                throw new StoreException(CardConflictNotice);
            }
            if (User != user) return;
            _subscriberIdentityBaseline = CaptureSubscriberIdentity();
            _cardEditBaseline = CaptureCardEdits();
            _cardBoundId = null;
            await ReloadAsync();
            if (User != user) return;
            Status = $"Карточка {s.LastName}, кв. {s.Apartment}, сохранена.";
        });
    }

    /// <summary>Ошибочную оплату отменяют администратор и начальник АДС; прежние данные остаются в журнале.</summary>
    [RelayCommand]
    private async Task CancelPayment()
    {
        if (!CanEditSettings || SelectedSubscriber is not { } s) return;
        if (!TryLeaveEdits(CancelPayment)) return;
        if (SelectedCardPayment?.Payment is not { Amount: not null } p)
        {
            Status = "Выберите в таблице оплаченный месяц.";
            return;
        }
        await Save(async () =>
        {
            await _store.CancelPaymentAsync(s.Id, p.Id, p.Revision);
            await ReloadAsync();
            Status = $"Оплата за {MonthName(p.Month)} {p.Year} отменена.";
        });
    }

    [RelayCommand]
    private async Task SavePaymentWarning()
    {
        if (!CanEditSettings)
        {
            Status = "Порог подсветки меняют администратор и начальник АДС.";
            return;
        }
        var months = (int)(EditWarningMonths ?? 0);
        if (!PaymentAge.IsValidThreshold(months))
        {
            Status = $"Порог — от {PaymentAge.MinWarningMonths} до {PaymentAge.MaxWarningMonths} месяцев.";
            return;
        }
        await Save(async () =>
        {
            await _store.SetPaymentWarningMonthsAsync(months);
            PaymentWarningMonths = months;
            Status = $"Жёлтая подсветка: без оплаты {PaymentAge.MonthsText(months)} и больше.";
        });
    }

    [RelayCommand]
    private async Task SavePaymentConfirm()
    {
        if (!CanEditSettings)
        {
            Status = "Порог подтверждения меняют администратор и начальник АДС.";
            return;
        }
        if (EditPaymentConfirmFrom is not { } amount || amount <= 0)
        {
            Status = "Порог подтверждения — больше 0 ₽.";
            return;
        }
        await Save(async () =>
        {
            await _store.SetPaymentConfirmFromAsync(amount);
            PaymentConfirmFrom = amount;
            Status = $"Оплату от {Money(amount)} надо подтверждать.";
        });
    }

    public static IReadOnlyList<string> TariffScopes { get; } = ["всем абонентам", "этому дому", "этой квартире"];

    [ObservableProperty] private string _tariffFrom = "";
    [ObservableProperty] private string _newTariffValue = "";
    [ObservableProperty] private string _tariffScope = TariffScopes[0];

    /// <summary>Новый тариф неоплаченным месяцам с выбранного: всем, дому карточки или её квартире.</summary>
    [RelayCommand]
    private async Task ChangeTariff()
    {
        if (!CanEditSettings || SelectedSubscriber is not { } s) return;
        if (!TryLeaveEdits(ChangeTariff)) return;
        if (!DateOnly.TryParseExact("01." + TariffFrom.Trim(), ["dd.MM.yyyy", "dd.M.yyyy"], Ru, DateTimeStyles.None, out var from))
        {
            Status = "Месяц, с которого действует тариф, — в виде мм.гггг.";
            return;
        }
        if (!decimal.TryParse(NewTariffValue.Trim(), NumberStyles.Number, Ru, out var tariff))
        {
            Status = "Тариф — сумма в рублях за месяц, например 100 или 100,50.";
            return;
        }
        var scope = Array.IndexOf([.. TariffScopes], TariffScope);
        await Save(async () =>
        {
            var months = await _store.ChangeTariffAsync(new TariffChangeRequest(from.Year, from.Month, tariff,
                scope == 1 ? s.HouseId : null, scope == 2 ? s.Id : null));
            await ReloadAsync();
            Status = $"Тариф {tariff:N2} ₽ с {from:MM.yyyy} {TariffScope}: изменено неоплаченных месяцев — {months}.";
        });
    }

    public string OpenYearTitle => $"Открыть {_today.Year + 1} год";

    /// <summary>Начисления на текущий и следующий год: если в декабре забыли открыть, в январе откроются оба.</summary>
    [RelayCommand]
    private async Task OpenYear()
    {
        if (!CanEditSettings) return;
        await Save(async () =>
        {
            var current = await _store.OpenYearAsync(_today.Year);
            var next = await _store.OpenYearAsync(_today.Year + 1);
            Status = $"Начисления открыты: на {_today.Year} год — абонентов {current}, на {_today.Year + 1} год — {next}.";
        });
    }

    internal static bool TryParseDate(string text, out DateOnly? date)
    {
        date = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!DateOnly.TryParseExact(text.Trim(), ["dd.MM.yyyy", "d.M.yyyy"], Ru, DateTimeStyles.None, out var d)) return false;
        date = d;
        return true;
    }

    /// <summary>Дом абонента с организацией: у абонентов дом загружен без неё, она есть в списке домов.</summary>
    private House HouseOf(Subscriber s) => _houses.FirstOrDefault(h => h.Id == s.HouseId) ?? s.House;

    private static string MonthName(int month) => Ru.DateTimeFormat.MonthNames[month - 1];
}

public sealed record YearOption(int? Year, string Title);


/// <summary>Месяц в таблице оплат карточки: кто внёс и кто оплатил.</summary>
public sealed class CardPaymentRow(YearPayment p, string monthName)
{
    public YearPayment Payment { get; } = p;
    public string Month { get; } = monthName;
    public string Tariff { get; } = p.Tariff.ToString("N2");
    public string Amount { get; } = p.Amount?.ToString("N2") ?? "";
    public string PaidAt { get; } = p.PaidAt?.ToString("dd.MM.yyyy") ?? "";
    public string Source { get; } = p.Source ?? "";
    public string RecordedBy { get; } = p.RecordedBy ?? "";
    public string PayerName { get; } = p.PayerName ?? "";
}
