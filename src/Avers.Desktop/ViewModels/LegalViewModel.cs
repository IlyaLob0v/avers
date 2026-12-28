using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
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

/// <summary>
/// Должники и судебная работа: список должников, калькулятор обратного отсчёта (этап, дата события, сколько дней осталось),
/// досудебное уведомление, судебное дело, пакет документов для суда и сканы документов должника.
/// </summary>
public sealed partial class LegalViewModel(MainViewModel shell) : ObservableObject
{
    public MainViewModel Shell => shell;

    public ObservableCollection<DebtorRow> Debtors { get; } = [];

    private DebtorRow? _selectedDebtor;
    private bool _reloadingDebtors;
    public DebtorRow? SelectedDebtor
    {
        get => _selectedDebtor;
        set
        {
            if (ReferenceEquals(_selectedDebtor, value)) return;
            if (!_reloadingDebtors && !shell.TryLeaveEdits(() => { SelectedDebtor = value; return Task.CompletedTask; }))
            {
                OnPropertyChanged();
                return;
            }
            if (SetProperty(ref _selectedDebtor, value)) OnSelectedDebtorChanged(value);
        }
    }
    [ObservableProperty] private string _claimText = "";

    private void OnSelectedDebtorChanged(DebtorRow? value)
    {
        OnPropertyChanged(nameof(CanUsePersonTemplates));
        OnPropertyChanged(nameof(PackageTitle));
        OnPropertyChanged(nameof(PackageExplanation));
        BuildClaim();
        ResetCourtCases();
        _ = LoadCourtCasesAsync();
        _ = LoadDocumentsAsync();
    }

    private int _offset;
    private int _totalCount;
    private int _requestVersion;
    private CancellationTokenSource? _pageCancellation;
    [ObservableProperty] private bool _isLoadingDebtors;
    [ObservableProperty] private string? _filterError;
    private DebtorFilter? _loadedFilter;

    public IReadOnlyList<string> CaseFilters { get; } = ["Любые", "Есть приказ", "Нет приказа"];
    public IReadOnlyList<string> ClientFilters { get; } = ["Все", "Физлица", "Юрлица"];

    private string _debtFrom = "", _unpaidFrom = "", _addressFilter = "", _caseFilter = "Любые", _clientFilter = "Все";
    private bool _showCourtHistory;
    public string DebtFrom { get => _debtFrom; set => SetFilter(ref _debtFrom, value, v => DebtFrom = v); }
    public string UnpaidFrom { get => _unpaidFrom; set => SetFilter(ref _unpaidFrom, value, v => UnpaidFrom = v); }
    public string AddressFilter { get => _addressFilter; set => SetFilter(ref _addressFilter, value, v => AddressFilter = v); }
    public string CaseFilter { get => _caseFilter; set => SetFilter(ref _caseFilter, value, v => CaseFilter = v); }
    public string ClientFilter { get => _clientFilter; set => SetFilter(ref _clientFilter, value, v => ClientFilter = v); }
    public bool ShowCourtHistory
    {
        get => _showCourtHistory;
        set
        {
            SetFilter(ref _showCourtHistory, value, v => ShowCourtHistory = v);
            OnPropertyChanged(nameof(JournalTitle));
        }
    }
    public string JournalTitle => ShowCourtHistory ? "История судебных дел" : "Должники";
    private void SetFilter<T>(ref T field, T value, Action<T> retry, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        if (!shell.TryLeaveEdits(() => { retry(value); return Task.CompletedTask; }))
        {
            OnPropertyChanged(name);
            return;
        }
        if (SetProperty(ref field, value, name)) FilterDebtors();
    }

    public string DebtorsCountText => IsLoadingDebtors ? "Загрузка…" : _totalCount == 0
        ? "Должников: 0" : $"{_offset + 1}–{_offset + Debtors.Count} из {_totalCount}";
    private bool CanPreviousPage => !IsLoadingDebtors && _offset > 0;
    private bool CanNextPage => !IsLoadingDebtors && _offset + Debtors.Count < _totalCount;

    private bool CanUseFilter => !IsLoadingDebtors && _loadedFilter != null && Debtors.Count > 0;

    private DebtorFilter? ReadFilter()
    {
        var amount = DebtFrom.Trim().Replace('\u00a0', ' ').Replace('\u202f', ' ').Replace(',', '.');
        var sum = 0m;
        if (amount.Length > 0 && (!Regex.IsMatch(amount, @"^(?:[0-9]+|[0-9]{1,3}(?: [0-9]{3})+)(?:\.[0-9]{1,2})?$")
            || !decimal.TryParse(amount.Replace(" ", ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out sum)))
        {
            FilterError = "В поле «Долг от» введите сумму от нуля, например 1 200,50.";
            return null;
        }
        var months = 0;
        if (!string.IsNullOrWhiteSpace(UnpaidFrom) &&
            !int.TryParse(UnpaidFrom.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out months))
        {
            FilterError = "В поле «Неоплачено от» введите целое число месяцев от нуля.";
            return null;
        }
        FilterError = null;
        return new DebtorFilter(sum, months, AddressFilter.Trim(),
            CaseFilter switch { "Есть приказ" => true, "Нет приказа" => false, _ => null },
            ClientFilter switch { "Физлица" => false, "Юрлица" => true, _ => null }, ShowCourtHistory);
    }

    partial void OnIsLoadingDebtorsChanged(bool value) => NotifyPaging();

    private void NotifyPaging()
    {
        OnPropertyChanged(nameof(DebtorsCountText));
        PreviousPageCommand.NotifyCanExecuteChanged();
        NextPageCommand.NotifyCanExecuteChanged();
        PrintAllClaimsCommand.NotifyCanExecuteChanged();
        ExportDebtorsCommand.NotifyCanExecuteChanged();
    }

    private void FilterDebtors() => _ = ReloadFilteredAsync();

    private async Task ReloadFilteredAsync()
    {
        var version = ++_requestVersion;
        _pageCancellation?.Cancel();
        if (shell.User is null) return;
        IsLoadingDebtors = true;
        if (shell.Store.IsShared) await Task.Delay(250);
        if (version == _requestVersion) await LoadPageAsync();
    }

    internal async Task LoadPageAsync(int offset = 0)
    {
        if (!_savingCourtCase && !shell.TryLeaveEdits(() => LoadPageAsync(offset))) return;
        _loadedFilter = null;
        if (ReadFilter() is not { } filter)
        {
            Clear();
            return;
        }
        var version = ++_requestVersion;
        _pageCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _pageCancellation = cancellation;
        var keep = SelectedDebtor?.SubscriberId;
        IsLoadingDebtors = true;
        try
        {
            var page = await shell.Store.LoadDebtsAsync(filter, offset, cancellationToken: cancellation.Token);
            if (version != _requestVersion) return;
            var houses = shell.Houses.ToDictionary(h => h.Id);
            _offset = page.Offset;
            _totalCount = page.TotalCount;
            _caseSelectionToRestore = SelectedCourtCase;
            _reloadingDebtors = true;
            try
            {
                Debtors.Clear();
                foreach (var d in page.Debtors) Debtors.Add(new DebtorRow(d, houses[d.HouseId]));
                _loadedFilter = filter;
                SelectedDebtor = Debtors.FirstOrDefault(d => d.SubscriberId == keep) ?? Debtors.FirstOrDefault();
            }
            finally { _reloadingDebtors = false; _caseSelectionToRestore = null; }
        }
        catch (StoreException e)
        {
            if (version == _requestVersion) shell.Status = e.Message;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (version == _requestVersion)
            {
                IsLoadingDebtors = false;
                NotifyPaging();
            }
            if (_pageCancellation == cancellation) _pageCancellation = null;
            cancellation.Dispose();
        }
    }

    [RelayCommand(CanExecute = nameof(CanPreviousPage))]
    private Task PreviousPage() => LoadPageAsync(_offset - Debts.PageSize);

    [RelayCommand(CanExecute = nameof(CanNextPage))]
    private Task NextPage() => LoadPageAsync(_offset + Debts.PageSize);

    [RelayCommand]
    private Task Refresh() => LoadPageAsync(_offset);

    internal void Clear()
    {
        _loadedFilter = null;
        ++_requestVersion;
        _pageCancellation?.Cancel();
        _offset = _totalCount = 0;
        Debtors.Clear();
        _reloadingDebtors = true;
        try { SelectedDebtor = null; }
        finally { _reloadingDebtors = false; }
        IsLoadingDebtors = false;
        NotifyPaging();
    }

    private async Task<List<DebtorRow>?> LoadAllDebtorsAsync()
    {
        var user = shell.User;
        if (user is null || !CanUseFilter || _loadedFilter is not { } filter) return null;
        var version = _requestVersion;
        try
        {
            var result = await shell.Store.LoadDebtsAsync(filter, all: true);
            if (shell.User != user || version != _requestVersion) return null;
            var houses = shell.Houses.ToDictionary(h => h.Id);
            return result.Debtors.Select(d => new DebtorRow(d, houses[d.HouseId])).ToList();
        }
        catch (StoreException e)
        {
            shell.Status = e.Message;
            return null;
        }
    }

    internal void BuildClaim()
    {
        var row = SelectedDebtor ?? Debtors.FirstOrDefault(d => d.Unpaid >= Billing.ClaimUnpaidMonths);
        ClaimText = row is null ? "" : row.IsLegalEntity
            ? "Для юрлиц согласованного шаблона уведомления пока нет. Доступен расчётный комплект с реквизитами и сканами договора."
            : ClaimNotice.Text(ClaimVariant.Kind, $"г. Омск, {row.Address}", row.Debt, row.ContractTerminated);
    }

    public bool CanUsePersonTemplates => SelectedDebtor is { IsLegalEntity: false };
    public string PackageTitle => SelectedDebtor?.IsLegalEntity == true ? "Расчётный комплект организации" : "Пакет документов физлица";
    public string PackageExplanation => SelectedDebtor?.IsLegalEntity == true
        ? "Юрлицо: справка, история платежей, реквизиты и сканы договора. Согласованных юридических шаблонов для организаций пока нет. Неустойка не рассчитывается: ставка и условия договора юрлица не заданы."
        : "Физлицо: справка, история платежей и сканы договора. Уведомление и заявления формируются отдельными кнопками.";

    private bool RequirePersonTemplate()
    {
        if (SelectedDebtor is null) { shell.Status = "Выберите должника."; return false; }
        if (CanUsePersonTemplates) return true;
        shell.Status = "Для юрлиц согласованного шаблона пока нет. Используйте расчётный комплект; формы физлица не применяются.";
        return false;
    }

    internal void RefreshRights() => OnPropertyChanged(nameof(CanEditCourtCases));

    public IReadOnlyList<LegalStage> LegalStages => LegalDeadline.Stages;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LegalRemaining))]
    [NotifyPropertyChangedFor(nameof(LegalStageSummary))]
    private LegalStage _legalStage = LegalDeadline.Stages[0];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LegalRemaining))]
    private DateTime? _legalStart;

    public string LegalRemaining => LegalStart is { } start
        ? LegalDeadline.Remaining(LegalDeadline.Due(LegalStage, DateOnly.FromDateTime(start)), shell.Today)
        : "Укажите дату исходного события.";

    public string LegalStageSummary => $"{LegalStage.Title}: " + (LegalStage.Days > 0
        ? $"{LegalStage.Days} дн." : LegalStage.Months > 0 ? $"{LegalStage.Months} мес." : $"{LegalStage.Years} г.") +
        " от указанной даты. Это справочный расчёт; список должников и судебное дело не изменяются.";

    private int _caseId;
    [ObservableProperty] private string _caseOrder = "";
    [ObservableProperty] private string _caseDate = "";
    [ObservableProperty] private string _caseCourt = "";
    [ObservableProperty] private string _caseAmount = "";
    [ObservableProperty] private string _caseStatus = "";
    [ObservableProperty] private string _caseDuty = "";
    [ObservableProperty] private string _caseWritTo = "";
    [ObservableProperty] private string _caseWritDate = "";
    [ObservableProperty] private string _caseReceipts = "";
    [ObservableProperty] private string _caseNotes = "";

    public bool CanEditCourtCases => shell.User is { } u && RoleCatalog.Can(u.Role, AppModule.Legal, out var level) && level == RoleCatalog.AccessLevel.Edit;

    /// <summary>Выбранное дело в редакторах; нет дела — пустая форма для нового.</summary>
    private void BindCourtCase()
    {
        var c = SelectedCourtCase;
        _caseId = c?.Id ?? 0;
        CaseOrder = c?.OrderNumber ?? "";
        CaseDate = c?.OrderDate.ToString("dd.MM.yyyy") ?? "";
        CaseCourt = c?.Court ?? "";
        CaseAmount = c?.Amount.ToString("0.00", MainViewModel.Ru) ?? SelectedDebtor?.Debt.ToString("0.00", MainViewModel.Ru) ?? "";
        CaseStatus = c?.Status ?? "";
        CaseDuty = c?.StateDuty.ToString("0.00", MainViewModel.Ru) ?? "";
        CaseWritTo = c?.WritSentTo ?? "";
        CaseWritDate = c?.WritSentDate?.ToString("dd.MM.yyyy") ?? "";
        CaseReceipts = c?.Receipts ?? "";
        CaseNotes = c?.Notes ?? "";
        _isNewCourtCaseDraft = false;
        _caseRevision = c?.Revision ?? 0;
        _courtCaseBaseline = CaptureCourtCase();
    }

    [RelayCommand]
    private void NewCourtCase()
    {
        if (SelectedDebtor is not { } d) return;
        if (!shell.TryLeaveEdits(() => { NewCourtCase(); return Task.CompletedTask; })) return;
        _caseId = 0;
        _caseRevision = 0;
        _caseBeforeNew = SelectedCourtCase;
        _selectedCourtCase = null;
        OnPropertyChanged(nameof(SelectedCourtCase));
        CaseOrder = CaseCourt = CaseStatus = CaseDuty = CaseWritTo = CaseWritDate = CaseReceipts = CaseNotes = "";
        CaseDate = shell.Today.ToString("dd.MM.yyyy");
        CaseAmount = d.Debt.ToString("0.00", MainViewModel.Ru);
        _isNewCourtCaseDraft = true;
        shell.Status = $"Новое дело для {d.FullName}: заполните и нажмите «Сохранить дело».";
    }

    [RelayCommand]
    private async Task SaveCourtCase() => await SaveCourtCaseEditsAsync();

    internal async Task<bool> SaveCourtCaseEditsAsync()
    {
        if (SelectedDebtor is not { } d)
        {
            shell.Status = "Выберите абонента в списке должников или в истории судебных дел.";
            return false;
        }
        if (!CanEditCourtCases || _savingCourtCase) return false;
        if (!MainViewModel.TryParseDate(CaseDate, out var date) || date is null)
        {
            shell.Status = "Дата приказа — в виде дд.мм.гггг.";
            return false;
        }
        if (!decimal.TryParse(CaseAmount.Trim(), System.Globalization.NumberStyles.Number, MainViewModel.Ru, out var amount))
        {
            shell.Status = "Сумма — в рублях, например 475 или 475,50.";
            return false;
        }
        var duty = 0m;
        if (CaseDuty.Trim() != "" && !decimal.TryParse(CaseDuty.Trim(), System.Globalization.NumberStyles.Number, MainViewModel.Ru, out duty))
        {
            shell.Status = "Госпошлина — в рублях, например 200 или 200,50.";
            return false;
        }
        if (!MainViewModel.TryParseDate(CaseWritDate, out var writDate))
        {
            shell.Status = "Дата направления листа — в виде дд.мм.гггг.";
            return false;
        }
        _savingCourtCase = true;
        var user = shell.User;
        var module = shell.Module;
        var saved = false;
        try
        {
            await shell.Save(async () =>
            {
                await shell.Store.SaveCourtCaseAsync(d.SubscriberId, new CourtCase
                {
                    Id = _caseId,
                    Revision = _caseRevision,
                    OrderNumber = CaseOrder,
                    OrderDate = date.Value,
                    Court = CaseCourt,
                    Amount = amount,
                    Status = CaseStatus,
                    StateDuty = duty,
                    WritSentTo = CaseWritTo,
                    WritSentDate = writDate,
                    Receipts = CaseReceipts,
                    Notes = CaseNotes
                });
                saved = true;
                if (shell.User != user || shell.Module != module || SelectedDebtor != d) return;
                _isNewCourtCaseDraft = false;
                _courtCaseBaseline = CaptureCourtCase();
                await LoadPageAsync(_offset);
                shell.Status = $"Дело {d.FullName} сохранено.";
            });
        }
        finally { _savingCourtCase = false; }
        return saved;
    }

    [ObservableProperty] private bool _packageDebtNote = true;
    [ObservableProperty] private bool _packageHistory = true;
    [ObservableProperty] private bool _packageContractScans = true;

    public IReadOnlyList<ClaimVariant> ClaimVariants => ClaimNotice.Variants;

    [ObservableProperty] private ClaimVariant _claimVariant = ClaimNotice.Variants[0];

    partial void OnClaimVariantChanged(ClaimVariant value) => BuildClaim();

    /// <summary>Уведомление в Word: юристы правят текст и печатают оттуда.</summary>
    [RelayCommand]
    private void PrintClaim()
    {
        if (!RequirePersonTemplate()) return;
        if (SelectedDebtor is not { } d) { shell.Status = "Выберите должника."; return; }
        shell.OpenWord(MainViewModel.PrintPath("уведомление", d.Account, ".docx"), $"уведомление {d.FullName}",
            path => WordForms.Claim($"г. Омск, {d.Address}", ClaimText, path));
    }

    /// <summary>
    /// Уведомления всем, у кого не оплачено от <see cref="Billing.ClaimUnpaidMonths"/> месяцев, одним файлом Word.
    /// Без тех, по кому уже есть судебный приказ, и без расторгнутых договоров: им текст выбирают по одному.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanUseFilter))]
    private async Task PrintAllClaims()
    {
        if (await LoadAllDebtorsAsync() is not { } all) return;
        var rows = all.Where(d => !d.IsLegalEntity && d.Unpaid >= Billing.ClaimUnpaidMonths && d.Debt > 0 && d.CourtCase is null && d.ContractTerminated is null).ToList();
        if (rows.Count == 0) { shell.Status = $"Нет должников-физлиц без судебного приказа с долгом от {Billing.ClaimUnpaidMonths} мес."; return; }
        var date = shell.Today.ToString("yyyy-MM-dd");
        await PrepareReportAsync(".docx",
            path => WordForms.Claims(rows.Select(d =>
            {
                var address = $"г. Омск, {d.Address}";
                return (address, ClaimNotice.Text(ClaimKind.Connected, address, d.Debt, null));
            }), path),
            temporary => shell.OpenWord(MainViewModel.PrintPath("уведомления", date, ".docx"), $"уведомлений: {rows.Count}",
                path => File.Move(temporary, path, overwrite: true)));
    }

    /// <summary>Пакет для суда по выбранному должнику: его оплаты грузятся вместе с домом.</summary>
    [RelayCommand]
    private async Task ExportCourtPackage()
    {
        if (SelectedDebtor is not { } d) { shell.Status = "Выберите должника."; return; }
        var debtNote = PackageDebtNote;
        var history = PackageHistory;
        var includeContracts = PackageContractScans;
        if (!debtNote && !history) { shell.Status = "Отметьте, что положить в пакет."; return; }
        var user = shell.User;
        var module = shell.Module;
        bool Current() => shell.User == user && SelectedDebtor == d && shell.Module == module;
        try
        {
            if (await LoadDebtorAsync(d) is not { } s || !Current()) return;
            var contracts = includeContracts
                ? (await shell.Store.LoadDocumentsAsync(d.SubscriberId)).Where(doc => doc.Kind == SubscriberDocuments.ContractKind).ToList()
                : [];
            if (!Current()) return;
            var path = MainViewModel.PrintPath(s.IsLegalEntity ? "расчётный-комплект-юрлица" : "пакет-физлица", d.Account, ".zip");
            await LegalPackageArchive.WriteAsync(path, s, shell.Today, debtNote, history, contracts, async id =>
            {
                if (!Current()) throw new OperationCanceledException();
                var content = await shell.Store.LoadDocumentFileAsync(id);
                if (!Current()) throw new OperationCanceledException();
                return content;
            });
            if (!Current()) return;
            shell.OpenFile(path);
            shell.Status = $"Открыт ZIP: {(s.IsLegalEntity ? "расчётный комплект юрлица" : "пакет для суда физлица")} {d.FullName}; сканов договора: {contracts.Count}.";
        }
        catch (OperationCanceledException) when (!Current()) { }
        catch (Exception e) when (e is StoreException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            if (Current()) shell.Status = $"Не удалось выгрузить комплект: {e.Message}";
        }
    }

    [ObservableProperty] private DateTime? _penaltyDate;

    /// <summary>Расчёт неустойки на дату заявления; по умолчанию — на сегодня.</summary>
    [RelayCommand]
    private async Task PrintPenalty()
    {
        if (!RequirePersonTemplate())
        {
            if (SelectedDebtor?.IsLegalEntity == true)
                shell.Status = "Для юрлиц ставка и условия неустойки в договоре не заданы. Процент из договора физлица не применяется.";
            return;
        }
        if (SelectedDebtor is not { } d) { shell.Status = "Выберите должника."; return; }
        var date = PenaltyDate is { } chosen ? DateOnly.FromDateTime(chosen) : shell.Today;
        if (await LoadDebtorAsync(d) is not { } s) return;
        if (s.IsLegalEntity) { shell.Status = "Для юрлиц ставка и условия неустойки в договоре не заданы."; return; }
        shell.OpenPdf(MainViewModel.PrintPath("неустойка", d.Account), $"расчёт неустойки {d.FullName}", path => PdfForms.Penalty(s, date, path));
    }

    /// <summary>Заявление о выдаче судебного приказа в Word: долг и неустойка на ту же дату, что и расчёт неустойки.</summary>
    [RelayCommand]
    private async Task PrintCourtOrder()
    {
        var date = PenaltyDate is { } chosen ? DateOnly.FromDateTime(chosen) : shell.Today;
        await OpenApplication("заявление-на-приказ", "заявление на приказ", s => CourtOrderApplication.Text(s, date));
    }

    /// <summary>Заявление в ОСП в Word по выбранному судебному делу.</summary>
    [RelayCommand]
    private Task PrintEnforcement()
    {
        var courtCase = SelectedCourtCase;
        return OpenApplication("заявление-в-осп", "заявление в ОСП", s => EnforcementApplication.Text(s, courtCase));
    }

    private async Task OpenApplication(string file, string title, Func<Subscriber, (string[] Header, string Title, string[] Body)> text)
    {
        if (!RequirePersonTemplate()) return;
        if (SelectedDebtor is not { } d) { shell.Status = "Выберите должника."; return; }
        if (await LoadDebtorAsync(d) is not { } s) return;
        if (s.IsLegalEntity) { shell.Status = "Для юрлиц согласованного шаблона заявления пока нет."; return; }
        var (header, heading, body) = text(s);
        shell.OpenWord(MainViewModel.PrintPath(file, d.Account, ".docx"), $"{title} {d.FullName}",
            path => WordForms.Application(header, heading, body, path));
    }

    /// <summary>История только выбранного должника.</summary>
    private async Task<Subscriber?> LoadDebtorAsync(DebtorRow d)
    {
        try
        {
            return (await shell.Store.LoadHouseAsync(shell.Houses.First(h => h.Id == d.HouseId), d.SubscriberId)).First(x => x.Id == d.SubscriberId);
        }
        catch (StoreException e)
        {
            shell.Status = e.Message;
            return null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanUseFilter))]
    private async Task ExportDebtors()
    {
        if (await LoadAllDebtorsAsync() is not { } rows) return;
        var title = $"Должники на {shell.Today:dd.MM.yyyy}, по выбранным условиям: {rows.Count}";
        await PrepareReportAsync(".xlsx",
            path => XlsxTable.Write(path, title,
                ["ФИО", "Адрес", "Лиц. счёт", "Долг, руб.", "Неоплачено мес.", "Последняя оплата", "Судебный приказ"],
                rows.Select(d => new object?[] { d.FullName, d.Address, d.Account, d.Debt, d.Unpaid, d.OldPayer ? d.LastPay + " (≥ 3 лет)" : d.LastPay, d.Case })),
            temporary => shell.Export("должники", "отчёт по должникам", path => File.Move(temporary, path, overwrite: true)));
    }

    private async Task PrepareReportAsync(string extension, Action<string> write, Action<string> publish)
    {
        var version = _requestVersion;
        var user = shell.User;
        try
        {
            var dir = Directory.CreateDirectory(AversPaths.FilesDirectory);
            var temporary = Path.Combine(dir.FullName, $"должники-{Guid.NewGuid():N}{extension}");
            try
            {
                await Task.Run(() => write(temporary));
                if (version != _requestVersion || shell.User != user) return;
                publish(temporary);
            }
            finally { File.Delete(temporary); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (version == _requestVersion && shell.User == user) shell.Status = $"Не удалось сохранить отчёт: {e.Message}";
        }
    }

    public ObservableCollection<DocumentInfo> Documents { get; } = [];
    public IReadOnlyList<string> DocumentKinds => SubscriberDocuments.Kinds;

    [ObservableProperty] private DocumentInfo? _selectedDocument;
    [ObservableProperty] private string _documentKind = SubscriberDocuments.Kinds[0];

    /// <summary>Скан, который попросили удалить: удаляется вторым нажатием «Удалить скан».</summary>
    private int? _deleteDocumentId;

    /// <summary>Выбор скана на диске; в тестах подменяется.</summary>
    public Func<Task<string?>> PickDocumentFile { get; set; } = PickDocumentAsync;

    partial void OnSelectedDocumentChanged(DocumentInfo? value) => _deleteDocumentId = null;

    private async Task LoadDocumentsAsync()
    {
        Documents.Clear();
        if (shell.Module != AppModule.Claim || SelectedDebtor is not { } d) return;
        try
        {
            var list = await shell.Store.LoadDocumentsAsync(d.SubscriberId);
            if (d != SelectedDebtor) return;
            foreach (var doc in list)
                Documents.Add(doc);
        }
        catch (StoreException e)
        {
            shell.Status = e.Message;
        }
    }

    [RelayCommand]
    private async Task AddDocument()
    {
        if (SelectedDebtor is not { } d || await PickDocumentFile() is not { } path) return;
        byte[] content;
        try
        {
            content = await File.ReadAllBytesAsync(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            shell.Status = $"Не удалось прочитать файл: {e.Message}";
            return;
        }
        var name = Path.GetFileNameWithoutExtension(path);
        if (SubscriberDocuments.Check(DocumentKind, name, content) is { } error)
        {
            shell.Status = error;
            return;
        }
        await shell.Save(async () =>
        {
            await shell.Store.AddDocumentAsync(d.SubscriberId, new AddDocumentRequest(DocumentKind, name, content));
            await LoadDocumentsAsync();
            shell.Status = $"Скан «{name}» добавлен: {d.FullName}.";
        });
    }

    [RelayCommand]
    private async Task OpenDocument()
    {
        if (SelectedDocument is not { } doc) { shell.Status = "Выберите скан."; return; }
        try
        {
            if (await shell.Store.LoadDocumentFileAsync(doc.Id) is not { } content)
            {
                shell.Status = "Скан уже удалён.";
                return;
            }
            var dir = AversPaths.FilesDirectory;
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"скан-{doc.Id}{SubscriberDocuments.Extension(doc.Format)}");
            await File.WriteAllBytesAsync(path, content);
            shell.OpenFile(path);
            shell.Status = $"Открыт скан: {doc.Kind}, {doc.Name}.";
        }
        catch (StoreException e)
        {
            shell.Status = e.Message;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            shell.Status = $"Не удалось открыть скан: {e.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteDocument()
    {
        if (SelectedDocument is not { } doc) return;
        if (_deleteDocumentId != doc.Id)
        {
            _deleteDocumentId = doc.Id;
            shell.Status = $"Удалить скан «{doc.Name}»? Нажмите «Удалить скан» ещё раз.";
            return;
        }
        await shell.Save(async () =>
        {
            await shell.Store.DeleteDocumentAsync(doc.Id);
            await LoadDocumentsAsync();
            shell.Status = $"Скан «{doc.Name}» удалён.";
        });
    }

    private static async Task<string?> PickDocumentAsync()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } window })
            return null;
        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Скан документа",
            FileTypeFilter = [new FilePickerFileType("PDF, JPG, PNG") { Patterns = ["*.pdf", "*.jpg", "*.jpeg", "*.png"] }]
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }
}

/// <summary>Строка списка должников: красная — долг от <see cref="Billing.DebtHighlight"/> ₽, жёлтая — давно не платил.</summary>
public sealed class DebtorRow : IRowTone
{
    public DebtorRow(Debtor d, House house)
    {
        SubscriberId = d.SubscriberId;
        HouseId = d.HouseId;
        Account = d.Account;
        FullName = d.FullName;
        Address = $"{house.AddressLine}, кв. {d.Apartment}";
        Debt = d.Debt;
        ContractTerminated = d.ContractTerminated;
        DebtText = d.Debt.ToString("N2") + " ₽";
        Unpaid = d.Unpaid;
        LastPay = d.LastPaymentDate is { } date ? date.ToString("dd.MM.yyyy") : "нет";
        OldPayer = d.IsOld;
        Limitation = d.LimitationEnds is { } end ? $"{d.OldestUnpaid:MM.yyyy} — до {end:dd.MM.yyyy}" : "";
        CourtCase = d.Case;
        Case = d.Case is { } c ? $"{c.OrderNumber} от {c.OrderDate:dd.MM.yyyy}" : "—";
        IsDebt = d.Debt >= Billing.DebtHighlight;
        IsOld = d.IsOld && !IsDebt;
        IsLegalEntity = d.IsLegalEntity;
    }
    public int SubscriberId { get; }
    public int HouseId { get; }
    public string Account { get; }
    public string FullName { get; }
    public string Address { get; }
    public decimal Debt { get; }
    public DateOnly? ContractTerminated { get; }
    public string DebtText { get; }
    public int Unpaid { get; }
    public string LastPay { get; }

    /// <summary>Самый старый неоплаченный месяц и последний день, когда его можно взыскать.</summary>
    public string Limitation { get; }
    public string Case { get; }

    /// <summary>Последнее судебное дело должника.</summary>
    public CourtCase? CourtCase { get; }
    public bool IsDebt { get; }
    public bool IsOld { get; }
    public bool IsLegalEntity { get; }
    public string ClientKind => IsLegalEntity ? "Юрлицо" : "Физлицо";

    /// <summary>Последняя оплата 3 года и более назад — жёлтая метка в столбце даты, видна и в красной строке.</summary>
    public bool OldPayer { get; }
    public RowTone Tone => IsDebt ? RowTone.Debt : IsOld ? RowTone.Warn : RowTone.None;
}
