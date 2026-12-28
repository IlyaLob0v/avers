using System.Globalization;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avers.Data.Finance;
using Avers.Desktop.Data;
using Avers.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Avers.Desktop.ViewModels;

public sealed record FinanceGroup(string Title, FinanceRow[] Rows)
{
    public int Count => Rows.Length;
    public decimal Antenna => Rows.Sum(x => x.Antenna);
    public decimal Intercom => Rows.Sum(x => x.Intercom);
    public decimal Extra => Rows.Sum(x => x.Extra);
    public decimal Total => Antenna + Intercom + Extra;
}

public sealed record FinanceHistoryRow(FinanceEvent Entry, bool IsOpen = false)
{
    public string Details => Entry.Issue is { } issue
        ? $"№ {issue.Id.ToString("N")[..8]} · {issue.Assignee} · до {issue.Due:dd.MM.yyyy} · {Entry.Reason}"
        : Entry.Reason;
    public string When => Entry.At.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    public string Version => Entry.SnapshotId.ToString("N")[..8];
    public string Action => Entry.Action switch
    {
        "issue" => IsOpen ? "Открыто расхождение" : "Расхождение проверено",
        "resolve" => "Результат проверки",
        "preview" => "Загрузка",
        "accept" => "Приёмка",
        "reject" => "Отклонение",
        "resubmit" => "Возврат на проверку",
        "close" => "Закрытие",
        "reopen" => "Открытие",
        "release" => "Разрешение выгрузки",
        _ => Entry.Action
    };
}

public sealed partial class FinanceViewModel(MainViewModel shell) : ObservableObject
{
    private FinanceRow[] _month = [];
    private int _session;
    public string[] Months { get; } = ["Январь", "Февраль", "Март", "Апрель", "Май", "Июнь", "Июль", "Август", "Сентябрь", "Октябрь", "Ноябрь", "Декабрь"];
    public int[] Years { get; } = Enumerable.Range(1990, shell.Today.Year - 1988).Reverse().ToArray();
    public string[] Groupings { get; } = ["По дням оплаты", "По каналам"];
    public string[] Filters { get; } = ["Все оплаты месяца", "Без лицевого счёта", "Без периода услуги", "Возможные дубли", "Ошибки файла", "Другие месяцы", "Антенна", "Домофон", "Дополнительное поле", "Добавлено к принятой версии", "Убрано из принятой версии"];
    [ObservableProperty] private string[] _organizations = [];
    [ObservableProperty] private string? _organization;
    [ObservableProperty] private int _year = shell.Today.Year;
    [ObservableProperty] private int _monthIndex = shell.Today.Month - 1;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _message = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowMonthlySummary))] private int _tab;
    [ObservableProperty] private int _grouping;
    [ObservableProperty] private IReadOnlyList<FinanceGroup> _groups = [];
    [ObservableProperty] private FinanceGroup? _selectedGroup;
    [ObservableProperty] private int _filter;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private IReadOnlyList<FinanceRow> _details = [];
    [ObservableProperty] private string _detailsCaption = "";
    [ObservableProperty] private string _assignee = "";
    [ObservableProperty] private string _dueDate = "";
    [ObservableProperty] private string _issueSummary = "";
    [ObservableProperty] private string _reason = "";
    [ObservableProperty] private string _controlDocument = "";
    [ObservableProperty] private string _controlCount = "";
    [ObservableProperty] private string _controlTotal = "";
    [ObservableProperty] private string _emptyDays = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private string _warnings = "";
    [ObservableProperty] private IReadOnlyList<FinanceHistoryRow> _history = [];
    [ObservableProperty] private FinanceHistoryRow? _selectedEvent;
    [ObservableProperty] private string? _pendingAction;
    [ObservableProperty] private bool _archive;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowMonthlySummary))] private FinancePeriod? _period;
    public bool ShowMonthlySummary => HasVersion && Tab < 4;
    [ObservableProperty] private FinanceGroup? _drill;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BankSummary))] private SberRegister? _bank;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BankSummary))] private string _statementCredit = "";
    [ObservableProperty] private string _recipientAccount = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BankSummary))] private BankCredit? _matchedCredit;
    [ObservableProperty] private IReadOnlyList<QuarterMonth> _quarterRows = [];
    [ObservableProperty] private string _quarterSummary = "";
    partial void OnRecipientAccountChanged(string value) => MatchedCredit = null;
    partial void OnStatementCreditChanged(string value) => MatchedCredit = null;
    partial void OnBankChanged(SberRegister? value) => MatchedCredit = null;
    public bool HasPeriod => Period != null;
    public string BankSummary
    {
        get
        {
            if (Bank is not { } bank) return "";
            var totals = $"Поручение № {bank.Order} от {bank.OrderDate:dd.MM.yyyy} · Платежей {bank.Transfers.Count:N0} · Сумма {bank.Gross:N2} ₽ · Комиссия {bank.Fee:N2} ₽ · К зачислению {bank.Net:N2} ₽";
            if (bank.OrderDate.Year != Year || bank.OrderDate.Month != MonthIndex + 1)
                totals += " · Дата поручения вне выбранного месяца";
            if (MatchedCredit is { } matched && RecipientAccount.Length == 20)
            {
                var payer = string.IsNullOrWhiteSpace(matched.Payer) ? "не указан в выписке" : matched.Payer;
                var purpose = string.IsNullOrWhiteSpace(matched.Purpose) ? "не указано в выписке" : matched.Purpose;
                return totals + $" · Зачислено {matched.Posted:dd.MM.yyyy} на …{RecipientAccount[^4..]}: {matched.Amount:N2} ₽" +
                    (matched.Amount == bank.Net ? " · Сумма, счёт, номер и дата совпадают. Проверьте плательщика и назначение." : $" · Расхождение с выпиской {matched.Amount - bank.Net:N2} ₽") +
                    $"\nПлательщик: {payer}\nНазначение платежа: {purpose}";
            }
            if (string.IsNullOrWhiteSpace(StatementCredit)) return totals;
            if (!decimal.TryParse(StatementCredit.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var credit) || decimal.Round(credit, 2) != credit)
                return totals + " · Проверьте сумму из выписки";
            return totals + (credit == bank.Net ? " · Сумма совпадает по ручному вводу. Реквизиты не проверены." : $" · Расхождение с выпиской {credit - bank.Net:N2} ₽");
        }
    }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AgentSummary))] private bool _compareAgent;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AgentSummary))] private string _direct = "0";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AgentSummary))] private string _deferred = "0";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AgentSummary))] private string _broughtForward = "0";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AgentSummary))] private string _adjustment = "0";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AgentSummary))] private string _reported = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AgentSummary))] private string _basis = "";

    private AgentCheck? AgentInput()
    {
        string[] fields = [Direct, Deferred, BroughtForward, Adjustment, Reported];
        var amounts = new decimal[fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            var value = fields[i].Trim().Replace(',', '.');
            if (!decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out amounts[i]) || amounts[i] is < -999999999999.99m or > 999999999999.99m)
                return null;
        }
        return new AgentCheck(amounts[0], amounts[1], amounts[2], amounts[3], amounts[4], Basis.Trim());
    }

    public string AgentSummary
    {
        get
        {
            if (!CompareAgent) return "Сверка с отчётом агента не приложена. В реестре отражены поступления по дате оплаты.";
            if (AgentInput() is not { } check) return "Введите суммы без разделителей тысяч, например 1250,95.";
            var received = _month.Sum(r => r.Total);
            return $"Оплаты {received:N2} ₽ · Расчёт по агенту {check.Calculate(received):N2} ₽ · " +
                (check.Validate(received) ?? "Суммы совпадают.");
        }
    }
    private bool Chief => shell.User?.Role == UserRole.ChiefAccountant;
    public bool CanUpload => !Archive && Period is { Closed: false };
    public bool HasVersion => Period?.Id != null;
    public bool Reviewing => CanUpload && Period?.Status == "Review";
    public bool CanAccept => Reviewing && Period!.OpenIssues.Length == 0 && _month.Length > 0 && !Period!.Rows.Any(r => r.Error != null);
    public bool CanResubmit => CanUpload && Period?.Status == "Rejected";
    public bool CanClose => CanUpload && Chief && Period!.OpenIssues.Length == 0 && Period?.Status == "Accepted";
    public bool CanReopen => !Archive && Chief && Period is { Closed: true };
    public bool CanRelease => !Archive && Chief && Period is { Status: "Accepted", Released: false } && Period.OpenIssues.Length == 0;
    public bool CanDownload => !Archive && Chief && Period is { Released: true };
    public bool HasDrill => Drill != null;
    public bool HasDecision => PendingAction != null;
    public bool AddingIssue => PendingAction == "issue";
    public bool CanResolve => CanUpload && SelectedEvent is { IsOpen: true };
    partial void OnSelectedEventChanged(FinanceHistoryRow? value) => OnPropertyChanged(nameof(CanResolve));
    public bool NeedsControl => Period is { Control: null } && PendingAction is "accept" or "close" or "release";
    public string Confirmation => PendingAction switch
    {
        "issue" => "Опишите расхождение в основании решения. Укажите строку или сумму, ответственного и срок.",
        "resolve" => $"Укажите результат проверки в основании решения. {SelectedEvent?.Details}",
        "accept" => "Принять версию? Строки останутся неизменными. При замечаниях укажите основание.",
        "reject" => "Отклонить версию? Укажите причину.",
        "resubmit" => "Вернуть на проверку? Укажите основание.",
        "release" => "Разрешить скачивание контрольного пакета для 1С?",
        "close" => "Закрыть месяц? Новую версию можно будет загрузить только после повторного открытия.",
        "reopen" => "Открыть месяц повторно? Укажите основание.",
        _ => ""
    };

    partial void OnPendingActionChanged(string? value)
    {
        OnPropertyChanged(nameof(HasDecision));
        OnPropertyChanged(nameof(NeedsControl));
        OnPropertyChanged(nameof(AddingIssue));
        OnPropertyChanged(nameof(Confirmation));
    }
    partial void OnOrganizationChanged(string? value) => Reset();
    partial void OnMonthIndexChanged(int value) => Reset();
    partial void OnYearChanged(int value) => Reset();
    partial void OnGroupingChanged(int value) => Regroup();
    partial void OnFilterChanged(int value) => ApplyFilters();
    partial void OnSearchChanged(string value) => ApplyFilters();
    partial void OnDrillChanged(FinanceGroup? value)
    {
        OnPropertyChanged(nameof(HasDrill));
        ApplyFilters();
    }

    private void Regroup()
    {
        Groups = Grouping == 0
            ? _month.GroupBy(x => x.PaidAt).OrderBy(g => g.Key).Select(g => new FinanceGroup($"{g.Key:dd.MM.yyyy}", g.ToArray())).ToArray()
            : _month.GroupBy(x => x.Channel).OrderBy(g => g.Key).Select(g => new FinanceGroup(string.IsNullOrWhiteSpace(g.Key) ? "Без канала" : g.Key, g.ToArray())).ToArray();
        SelectedGroup = null;
    }

    [RelayCommand]
    private void ShowRows()
    {
        if (SelectedGroup is not { } group) return;
        Filter = 0;
        Search = "";
        Drill = group;
        Tab = 1;
    }

    [RelayCommand]
    private void ClearGroup() => Drill = null;

    private void ApplyFilters()
    {
        if (Filter is 4 or 5 or 9 or 10 && Drill != null) { Drill = null; return; }
        IEnumerable<FinanceRow> rows = Drill?.Rows ?? _month;
        rows = Filter switch
        {
            1 => rows.Where(r => string.IsNullOrWhiteSpace(r.Ls)),
            2 => rows.Where(r => string.IsNullOrWhiteSpace(r.ServicePeriod)),
            3 => rows.Where(r => r.PossibleDuplicate),
            4 => Period?.Rows.Where(r => r.Error != null) ?? [],
            5 => Period?.Rows.Where(r => r.Error == null && !InMonth(r)) ?? [],
            6 => rows.Where(r => r.Antenna != 0),
            7 => rows.Where(r => r.Intercom != 0),
            8 => rows.Where(r => r.Extra != 0),
            9 => Period?.Changes?.Added ?? [],
            10 => Period?.Changes?.Removed ?? [],
            _ => rows
        };
        var q = Search.Trim();
        if (q.Length != 0) rows = rows.Where(r => r.Ls.Contains(q, StringComparison.OrdinalIgnoreCase)
            || r.Account.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Receipt.Contains(q, StringComparison.OrdinalIgnoreCase));
        Details = rows as FinanceRow[] ?? rows.ToArray();
        var sum = Filter == 4 ? "" : $" · {Details.Sum(r => Filter switch { 6 => r.Antenna, 7 => r.Intercom, 8 => r.Extra, _ => r.Total }):N2} ₽";
        DetailsCaption = (Drill == null ? "" : Drill.Title + " · ") + $"Строк: {Details.Count:N0}" + sum;
    }

    private bool InMonth(FinanceRow r) => r.PaidAt is { } date && date.Year == Year && date.Month == MonthIndex + 1;

    private void Reset() => Display(null);

    private void Display(FinancePeriod? data, bool archive = false)
    {
        Period = data;
        RecipientAccount = "";
        Bank = null;
        StatementCredit = "";
        OnPropertyChanged(nameof(HasPeriod));
        Archive = archive;
        Message = data == null ? "Выберите организацию и месяц, затем нажмите «Открыть»." : "";
        Tab = 0;
        Cancel();
        _month = data?.Rows.Where(r => r.Error == null && InMonth(r)).ToArray() ?? [];
        CompareAgent = data?.Agent != null;
        Direct = data?.Agent?.Direct.ToString("F2") ?? "0";
        Deferred = data?.Agent?.Deferred.ToString("F2") ?? "0";
        BroughtForward = data?.Agent?.BroughtForward.ToString("F2") ?? "0";
        Adjustment = data?.Agent?.Adjustment.ToString("F2") ?? "0";
        Reported = data?.Agent?.Reported.ToString("F2") ?? "";
        Basis = data?.Agent?.Basis ?? "";
        OnPropertyChanged(nameof(AgentSummary));
        Summary = Warnings = "";
        ControlDocument = ControlCount = ControlTotal = EmptyDays = "";
        if (data?.Id is { } id)
        {
            var status = data.Status switch { "Review" => "На проверке", "Rejected" => "Отклонена", "Accepted" => "Принята", _ => data.Status };
            Summary = $"{(archive ? "Архив · " : "")}{status} · версия {id.ToString("N")[..8]} · {_month.Length:N0} оплат · {_month.Sum(r => r.Total):N2} ₽"
                + (data.Closed ? " · Месяц закрыт" : "") + (data.Released ? " · Выгрузка разрешена" : "");
            var unmapped = _month.Where(r => string.IsNullOrWhiteSpace(r.Ls)).ToArray();
            if (data.Changes is { } diff)
                Summary += $" · К принятой версии {diff.PreviousId.ToString("N")[..8]} добавлено {diff.Added.Count}, убрано {diff.Removed.Count}, разница {diff.Added.Sum(r => r.Total) - diff.Removed.Sum(r => r.Total):N2} ₽";
            Warnings = $"Без ЛС: {unmapped.Length:N0} на {unmapped.Sum(r => r.Total):N2} ₽ · Без периода услуги: {_month.Count(r => string.IsNullOrWhiteSpace(r.ServicePeriod)):N0}" +
                $" · Возможные дубли: {_month.Count(r => r.PossibleDuplicate):N0} · Ошибки: {data.Rows.Count(r => r.Error != null):N0} · Вне месяца: {data.Rows.Count(r => r.Error == null && !InMonth(r)):N0}";
            var gaps = MonthControl.MissingDays(data.Year, data.Month, _month);
            if (data.Control != null) Warnings += $" · Сверено по документу «{data.Control.Document}»";
            if (gaps.Length > 0) Warnings += (data.Control == null ? " · Нет данных за дни " : " · Дни без оплат ") + string.Join(", ", gaps);
        }
        else if (data != null) Message = "За этот месяц реестр ещё не загружен. Выберите книгу ОЭК с дневными листами.";
        RefreshJournal(data);
        Regroup();
        Drill = null;
        Search = "";
        Filter = 0;
        ApplyFilters();
        foreach (var name in new[] { nameof(CanUpload), nameof(HasVersion), nameof(Reviewing), nameof(CanAccept), nameof(CanResubmit),
                     nameof(CanClose), nameof(CanReopen), nameof(CanRelease), nameof(CanDownload) }) OnPropertyChanged(name);
    }

    private void RefreshJournal(FinancePeriod? data)
    {
        SelectedEvent = null;
        var open = data?.OpenIssues.Select(i => i.Id).ToHashSet() ?? [];
        IssueSummary = open.Count == 0 ? "" : $"Открытых расхождений — {open.Count}. Выберите запись в журнале и укажите результат проверки до приёмки.";
        History = data?.History.AsEnumerable().Reverse().Select(e =>
            new FinanceHistoryRow(e, e.Action == "issue" && e.Issue != null && open.Contains(e.Issue.Id))).ToArray() ?? [];
        foreach (var name in new[] { nameof(CanResolve), nameof(CanAccept), nameof(CanClose), nameof(CanRelease) })
            OnPropertyChanged(name);
    }

    internal void Clear()
    {
        _session++;
        Busy = false;
        Organizations = [];
        Organization = null;
        Reset();
    }

    internal Task OpenAsync() => OpenCommand.ExecuteAsync(null);

    [RelayCommand]
    private Task Open() => Run(async (store, session) =>
    {
        if (Organizations.Length == 0)
        {
            var options = await store.FinanceOrganizationsAsync();
            if (_session != session) return;
            Organizations = options;
            Organization = options.FirstOrDefault();
        }
        if (string.IsNullOrWhiteSpace(Organization) || Year < 1990 || MonthIndex < 0)
        {
            Message = "Нет доступной организации или периода. Проверьте назначение прав.";
            return;
        }
        var result = await store.FinancePeriodAsync(Organization, Year, MonthIndex + 1);
        if (_session == session) Display(result);
    });

    [RelayCommand]
    private Task CheckQuarter() => Run(async (store, session) =>
    {
        if (Period is not { } period) return;
        QuarterRows = [];
        QuarterSummary = "";
        var quarter = (period.Month - 1) / 3 + 1;
        var months = await store.FinanceQuarterAsync(period.Organization, period.Year, quarter);
        if (_session != session || Period != period) return;
        QuarterRows = months;
        var title = $"{period.Organization} · {quarter} квартал {period.Year}";
        QuarterSummary = months.Length == 3 && months.All(x => x.Confirmed)
            ? $"{title} · Оплат {months.Sum(x => x.Count):N0} · Получено {months.Sum(x => x.Received):N2} ₽ · Реализация ОЭК {months.Sum(x => x.Realization):N2} ₽"
            : $"{title} · Сверено месяцев {months.Count(x => x.Confirmed)} из 3. Итог доступен после закрытия трёх месяцев со сводками и отчётами ОЭК.";
    });

    partial void OnPeriodChanged(FinancePeriod? value)
    {
        QuarterRows = [];
        QuarterSummary = "";
    }

    [RelayCommand]
    private Task CheckStatement() => Run(async (_, session) =>
    {
        if (Bank is not { } bank || Storage is not { } storage) return;
        var account = RecipientAccount;
        if (account.Length != 20 || !account.All(char.IsAsciiDigit))
        {
            Message = "Введите 20 цифр расчётного счёта получателя.";
            return;
        }
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Выписка 1CClientBankExchange",
            FileTypeFilter = [new FilePickerFileType("Выписка банка") { Patterns = ["*.txt"] }]
        });
        if (files.Count == 0 || _session != session) return;
        MatchedCredit = null;
        StatementCredit = "";
        await using var stream = await files[0].OpenReadAsync();
        try
        {
            var result = await Task.Run(() => BankStatement.Match(stream, bank, account));
            if (session == _session && Bank == bank && account == RecipientAccount) MatchedCredit = result;
        }
        catch (InvalidDataException e)
        {
            if (session == _session) Message = e.Message;
        }
    });

    [RelayCommand]
    private Task CheckBank() => Run(async (_, session) =>
    {
        if (Period == null || Storage is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Входящий реестр переводов Сбера",
            FileTypeFilter = [new FilePickerFileType("Текстовый реестр") { Patterns = ["*.txt"] }]
        });
        if (files.Count == 0 || _session != session) return;
        Bank = null;
        StatementCredit = "";
        await using var stream = await files[0].OpenReadAsync();
        try
        {
            var result = await Task.Run(() => SberRegister.Read(stream));
            if (session == _session) Bank = result;
        }
        catch (InvalidDataException e)
        {
            if (session == _session) Message = e.Message;
        }
    });

    [RelayCommand]
    private Task Upload() => Run(async (store, session) =>
    {
        if (!CanUpload || Period is not { } period || Storage is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Полный реестр ОЭК за месяц",
            FileTypeFilter = [new FilePickerFileType("Книга Excel") { Patterns = ["*.xlsx"] }]
        });
        if (files.Count == 0 || _session != session) return;
        await using var stream = await files[0].OpenReadAsync();
        var result = await store.PreviewFinanceAsync(period, stream);
        if (_session != session) return;
        Display(result);
        if (period.Id == result.Id) Message = "Этот набор строк уже загружен. Повторно суммы не учтены.";
    });

    [RelayCommand]
    private Task ViewSnapshot() => Run(async (store, session) =>
    {
        if (SelectedEvent is not { } selected) return;
        var result = await store.FinanceSnapshotAsync(selected.Entry.SnapshotId);
        if (_session == session) Display(result, true);
    });

    [RelayCommand]
    private void Decide(string action)
    {
        var allowed = action switch
        {
            "issue" => Reviewing,
            "resolve" => CanResolve,
            "accept" => CanAccept,
            "reject" => Reviewing,
            "resubmit" => CanResubmit,
            "release" => CanRelease,
            "close" => CanClose,
            "reopen" => CanReopen,
            _ => false
        };
        if (allowed) PendingAction = action;
    }

    [RelayCommand]
    private void Cancel()
    {
        PendingAction = null;
        Assignee = DueDate = Reason = "";
    }

    [RelayCommand]
    private Task Confirm() => Run(async (store, session) =>
    {
        if (PendingAction is not { } action || Period?.Id is not { } id || Archive) return;
        if (string.IsNullOrWhiteSpace(Reason) && (action is "reject" or "resubmit" or "reopen" or "issue" or "resolve" ||
            action == "accept" && (Period.Changes != null || _month.Any(r => r.PossibleDuplicate || string.IsNullOrWhiteSpace(r.Ls) || string.IsNullOrWhiteSpace(r.ServicePeriod)))))
        {
            Message = "Укажите основание решения и поясните, как проверены замечания.";
            return;
        }
        if (action is "issue" or "resolve")
        {
            var key = Guid.NewGuid();
            var issue = SelectedEvent?.Entry.Issue;
            if (action == "issue")
            {
                if (string.IsNullOrWhiteSpace(Assignee) || !DateOnly.TryParseExact(DueDate.Trim(), "dd.MM.yyyy",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var due) || due == default)
                {
                    Message = "Заполните ответственного и срок в формате дд.мм.гггг.";
                    return;
                }
                issue = new FinanceIssue(key, Assignee.Trim(), due);
            }
            else if (!CanResolve) return;
            var updated = await store.DecideFinanceAsync(id, action, new FinanceCommand(Period.Revision, key, Reason.Trim(), Issue: issue));
            if (_session != session) return;
            Period = updated;
            Cancel();
            RefreshJournal(updated);
            Message = action == "issue" ? "Расхождение зарегистрировано." : "Результат проверки сохранён.";
            return;
        }
        AgentCheck? agent = null;
        if (action == "accept" && CompareAgent)
        {
            agent = AgentInput();
            if (agent == null || agent.Validate(_month.Sum(x => x.Total)) != null)
            {
                Message = AgentSummary;
                Tab = 3;
                return;
            }
        }
        MonthControl? control = null;
        if (NeedsControl)
        {
            Tab = 2;
            if (!int.TryParse(ControlCount.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
                !decimal.TryParse(ControlTotal.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var total))
            {
                Message = "Введите число оплат и сумму из документа сверки без разделителей тысяч.";
                return;
            }
            control = new(Period.Year, Period.Month, count, total, ControlDocument.Trim(), EmptyDays.Trim());
            if (control.Validate(Period.Year, Period.Month, _month) is { } problem)
            {
                Message = problem;
                return;
            }
        }
        var result = await store.DecideFinanceAsync(id, action, new FinanceCommand(Period.Revision, Guid.NewGuid(), Reason.Trim(), agent, control));
        if (_session != session) return;
        Display(result);
        if (action == "reject" && result.Id != id)
            Message = "Исправление отклонено. Открыта ранее принятая версия. Отклонённая сохранена в журнале.";
    });

    private static IStorageProvider? Storage =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.StorageProvider;

    [RelayCommand]
    private Task Download() => Run(async (store, session) =>
    {
        if (!CanDownload || Period is not { Id: { } id } period || Storage is not { } storage) return;
        bool StillCurrent() => _session == session && ReferenceEquals(period, Period) && CanDownload;
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Сохранить контрольный пакет",
            SuggestedFileName = $"ОЭК-{Year}-{MonthIndex + 1:00}-{id:N}.json",
            DefaultExtension = "json",
            ShowOverwritePrompt = true
        });
        if (file == null || !StillCurrent()) return;
        if (file.TryGetLocalPath() is not { } path)
        {
            Message = "Выберите папку на компьютере для безопасной замены файла.";
            return;
        }
        var bytes = await store.DownloadFinanceAsync(id);
        if (StillCurrent() && await FinancePackageFile.SaveAsync(path, bytes, period, StillCurrent))
            Message = "Пакет сохранён. Документы в 1С не проводились.";
    });

    private async Task Run(Func<ServerStore, int, Task> work)
    {
        if (Busy || shell.Store is not ServerStore server || shell.User?.Role is not (UserRole.Accountant or UserRole.ChiefAccountant)) return;
        var session = _session;
        Busy = true;
        Message = "";
        try { await work(server, session); }
        catch (StoreException e) when (session == _session)
        {
            if (e.ConcurrentEdit || e.OutcomeUnknown) Reset();
            Message = e.Message + (e.ConcurrentEdit || e.OutcomeUnknown ? " Откройте месяц заново и проверьте журнал." : "");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or StoreException)
        {
            if (session == _session) Message = "Не удалось прочитать данные или сохранить файл. " + e.Message;
        }
        finally { if (session == _session) Busy = false; }
    }
}
