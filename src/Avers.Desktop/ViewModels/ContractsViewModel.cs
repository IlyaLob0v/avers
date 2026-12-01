using System.Collections.ObjectModel;
using System.Globalization;
using Avers.Desktop.Controls;
using Avers.Desktop.Data;
using Avers.Desktop.Reports;
using Avers.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Avers.Desktop.ViewModels;

/// <summary>
/// Экран «Договоры»: выбор дома, поиск договора по номеру или фамилии во всей базе, новый договор,
/// расторжение, новая квартира и реестр дома в Excel. Договор хранится в квартире: новый договор заменяет прежний,
/// прежние данные остаются в журнале изменений.
/// </summary>
public sealed partial class ContractsViewModel(MainViewModel shell) : ObservableObject
{
    public MainViewModel Shell => shell;

    public ObservableCollection<ContractRow> ContractRows { get; } = [];
    public ObservableCollection<SubscriberMatch> ContractSearchResults { get; } = [];
    public bool HasContractSearchResults => ContractSearchResults.Count > 0;
    [ObservableProperty] private SubscriberMatch? _selectedContractSearchResult;
    private int _contractSearchVersion;
    internal void ClearSearchResults()
    {
        ++_contractSearchVersion;
        ContractSearchResults.Clear();
        SelectedContractSearchResult = null;
        OnPropertyChanged(nameof(HasContractSearchResults));
    }

    [ObservableProperty] private ContractRow? _selectedContractRow;
    [ObservableProperty] private bool _onlyActiveContracts = true;
    [ObservableProperty] private string _contractQuery = "";

    partial void OnSelectedContractRowChanged(ContractRow? oldValue, ContractRow? newValue)
    {
        if (newValue is null || shell.SelectedSubscriber?.Id == newValue.Subscriber.Id) return;
        if (!shell.TryLeaveEdits(() =>
            {
                SelectedContractRow = ContractRows.FirstOrDefault(row => row.Subscriber.Id == newValue.Subscriber.Id) ?? newValue;
                return Task.CompletedTask;
            }))
        {
            _selectedContractRow = oldValue;
            OnPropertyChanged(nameof(SelectedContractRow));
            return;
        }
        shell.SelectedSubscriber = newValue.Subscriber;
    }

    partial void OnOnlyActiveContractsChanged(bool value) => RebuildRows();

    /// <summary>Реестр договоров выбранного дома; выбранная квартира подсвечивается.</summary>
    internal void RebuildRows()
    {
        ContractRows.Clear();
        var list = shell.HouseSubscribers.AsEnumerable();
        if (shell.SelectedHouse is { } house) list = list.Where(s => s.HouseId == house.Id);
        if (OnlyActiveContracts) list = list.Where(s => s.ContractTerminated is null);
        foreach (var s in list.OrderBy(s => s.Section).ThenBy(s => s.Apartment, NaturalOrder.Instance))
            ContractRows.Add(new ContractRow(s, shell.Today, shell.PaymentWarningMonths));
        SelectedContractRow = ContractRows.FirstOrDefault(r => r.Subscriber.Id == shell.SelectedSubscriber?.Id);
        RefreshContractDocumentContext();
    }

    [RelayCommand]
    private async Task OpenCard(ContractRow? row)
    {
        if ((row?.Subscriber ?? shell.SelectedSubscriber) is not { } subscriber) return;
        await shell.OpenSubscriberAsync(subscriber);
    }


    /// <summary>Номер ищется по договору и лицевому счёту; несколько совпадений выбирает сотрудник.</summary>
    [RelayCommand]
    private async Task FindContract()
    {
        if (!shell.TryLeaveEdits(FindContract)) return;
        var user = shell.User;
        var module = shell.Module;
        if (user is null) return;
        var version = ++_contractSearchVersion;
        var query = ContractQuery.Trim();
        ContractSearchResults.Clear();
        SelectedContractSearchResult = null;
        OnPropertyChanged(nameof(HasContractSearchResults));
        try
        {
            var matches = query.Any(char.IsDigit)
                ? (await shell.Store.FindSubscribersAsync(SearchMode.Account, query, "", "", "", ""))
                    .Concat(await shell.Store.FindSubscribersAsync(SearchMode.Contract, query, "", "", "", ""))
                    .DistinctBy(match => match.Id).Take(50).ToList()
                : await shell.Store.FindSubscribersAsync(SearchMode.Surname, query, "", "", "", "");
            if (version != _contractSearchVersion || shell.User != user || shell.Module != module) return;
            if (!shell.TryLeaveEdits(FindContract)) return;
            var exact = matches.FirstOrDefault(match => match.Account.Equals(query, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) matches = [exact];
            if (matches.Count != 1)
            {
                shell.SelectedSubscriber = null;
                foreach (var match in matches) ContractSearchResults.Add(match);
                OnPropertyChanged(nameof(HasContractSearchResults));
                shell.Status = matches.Count == 0 ? $"По запросу «{query}» ничего не найдено."
                    : $"Найдено совпадений: {matches.Count}. Выберите абонента в списке; показано не больше 50 строк.";
                return;
            }
            await shell.ShowSubscriberAsync(matches[0].Id, matches[0].HouseId);
            if (shell.User != user || shell.Module != module) return;
        }
        catch (StoreException e)
        {
            if (shell.User == user && shell.Module == module) shell.Status = e.Message;
            return;
        }
        if (shell.SelectedSubscriber is not { } s) return;
        if (s.ContractTerminated is not null && OnlyActiveContracts)
            OnlyActiveContracts = false;
        shell.Status = $"Найден: {s.FullName}, {s.House.AddressLine}, кв. {s.Apartment}.";
    }

    [RelayCommand]
    private async Task OpenContractSearchResult()
    {
        if (SelectedContractSearchResult is not { } match || !ContractSearchResults.Contains(match)) return;
        if (!shell.TryLeaveEdits(OpenContractSearchResult)) return;
        await shell.ShowSubscriberAsync(match.Id, match.HouseId);
        if (shell.SelectedSubscriber?.Id != match.Id) return;
        if (shell.SelectedSubscriber.ContractTerminated is not null && OnlyActiveContracts) OnlyActiveContracts = false;
        ContractSearchResults.Clear();
        SelectedContractSearchResult = null;
        OnPropertyChanged(nameof(HasContractSearchResults));
        shell.Status = $"Найден: {shell.SelectedSubscriber.FullName}, {match.Address}, кв. {match.Apartment}.";
    }

    [ObservableProperty] private bool _isNewApartmentOpen;
    [ObservableProperty] private string _newSection = "";
    [ObservableProperty] private string _newApartment = "";
    [ObservableProperty] private string _newAccount = "";
    [ObservableProperty] private string _newLastName = "";
    [ObservableProperty] private string _newFirstName = "";
    [ObservableProperty] private string _newPatronymic = "";
    [ObservableProperty] private string _newPhone = "";
    [ObservableProperty] private string _newContractNumber = "";
    [ObservableProperty] private string _newContractDate = "";
    [ObservableProperty] private string _newTariff = "";
    private int? _newApartmentHouseId;
    public string NewApartmentAddress => shell.SelectedHouse is { } house && house.Id == _newApartmentHouseId
        ? house.AddressLine : "Дом черновика изменён";
    internal bool HasNewApartmentDraft => IsNewApartmentOpen;
    internal void DiscardNewApartmentDraft() => CancelNewApartment();

    [RelayCommand]
    private void StartNewApartment()
    {
        if (shell.SelectedHouse is null || !shell.CanEditCard) return;
        if (!shell.TryLeaveEdits(() => { StartNewApartment(); return Task.CompletedTask; })) return;
        _newApartmentHouseId = shell.SelectedHouse.Id;
        NewSection = NewApartment = NewAccount = NewLastName = NewFirstName = NewPatronymic = NewPhone = NewContractNumber = NewTariff = "";
        NewContractDate = shell.Today.ToString("dd.MM.yyyy");
        IsNewApartmentOpen = true;
        OnPropertyChanged(nameof(NewApartmentAddress));
    }

    [RelayCommand]
    private void CancelNewApartment() => IsNewApartmentOpen = false;

    [RelayCommand]
    private async Task AddApartment()
    {
        if (shell.SelectedHouse is not { } house || !shell.CanEditCard) return;
        if (house.Id != _newApartmentHouseId)
        {
            shell.Status = "Дом изменён после начала ввода квартиры. Вернитесь к исходному дому или отмените черновик и начните заново.";
            return;
        }
        if (!MainViewModel.TryParseDate(NewContractDate, out var signed))
        {
            shell.Status = "Дата договора — в виде дд.мм.гггг.";
            return;
        }
        if (!decimal.TryParse(NewTariff.Trim(), NumberStyles.Number, MainViewModel.Ru, out var tariff))
        {
            shell.Status = "Тариф — сумма в рублях за месяц, например 95 или 95,50.";
            return;
        }
        var account = NewAccount.Trim();
        await shell.Save(async () =>
        {
            await shell.Store.AddApartmentAsync(new Subscriber
            {
                HouseId = house.Id,
                Section = NewSection,
                Apartment = NewApartment,
                Account = account,
                LastName = NewLastName,
                FirstName = NewFirstName,
                Patronymic = NewPatronymic,
                Phone = NewPhone,
                ContractNumber = NewContractNumber,
                ContractDate = signed
            }, tariff);
            IsNewApartmentOpen = false;
            await shell.ReloadAsync();
            if (await shell.Store.FindSubscriberAsync(SearchMode.Account, account, "", "", "") is { } hit)
                await shell.ShowSubscriberAsync(hit.Id, hit.HouseId);
            shell.Status = $"Квартира {NewApartment.Trim()} добавлена, лицевой счёт {account}.";
        });
    }

    [RelayCommand]
    private void ExportContracts()
    {
        if (shell.SelectedHouse is not { } house) return;
        shell.Export("договоры", $"реестр договоров {house.AddressLine}", path => XlsxTable.Write(path,
            $"Реестр договоров · {house.AddressLine} · на {shell.Today:dd.MM.yyyy}",
            ["Секц", "Кв", "Лиц. счёт", "Фамилия И.О.", "№ договора", "С кем заключён", "Заключён", "Расторгнут", "Посл. оплата", "Примечания"],
            ContractRows.Select(r => new object?[]
                { r.Section, r.Apartment, r.Account, r.FullName, r.Number, r.Party, r.Signed, r.Terminated, r.LastPay, r.Notes })));
    }
}

/// <summary>Строка реестра договоров по дому: жёлтая — давно не было оплаты, серая — договор расторгнут.</summary>
public sealed class ContractRow(Subscriber s, DateOnly today, int warningMonths) : IRowTone
{
    public Subscriber Subscriber { get; } = s;
    public string Section => Subscriber.Section;
    public string Apartment => Subscriber.Apartment;
    public string Account => Subscriber.Account;
    public string FullName => Subscriber.FullName;
    public string Number => Subscriber.ContractNumber;
    public string Party => Subscriber.ContractParty;
    public string Signed => Subscriber.ContractDate?.ToString("dd.MM.yyyy") ?? "";
    public string Terminated => Subscriber.ContractTerminated?.ToString("dd.MM.yyyy") ?? "";
    public string Notes => Subscriber.Notes;
    public string LastPay => Subscriber.LastPaymentDate?.ToString("dd.MM.yyyy") ?? "нет";
    public string MonthsWithoutPay => PaymentAge.MonthsSince(Subscriber.LastPaymentDate, today)?.ToString(CultureInfo.InvariantCulture) ?? "—";
    public bool IsLate { get; } = PaymentAge.IsLate(s, today, warningMonths);
    public RowTone Tone => Subscriber.ContractTerminated is not null ? RowTone.Off : IsLate ? RowTone.Warn : RowTone.None;
}
