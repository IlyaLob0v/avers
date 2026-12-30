using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using Avers.Data;
using Avers.Desktop.Controls;
using Avers.Desktop.ViewModels;
using Avers.Domain;

namespace Avers.Desktop.Tests;

public class ShellTests
{
    [AvaloniaFact]
    public void Modules_AreCreatedOnDemandAndClearedOnLogout()
    {
        using var app = new DesktopApp("sokolova", selectRecord: false);
        var pages = app.Window.FindControl<Panel>("ModulePages")!;
        Assert.Single(pages.Children);
        app.Go(AppModule.Abon);
        var page = Assert.Single(pages.Children, c => c.IsEffectivelyVisible);
        app.Go(AppModule.Desktop);
        app.Go(AppModule.Abon);
        Assert.Equal(2, pages.Children.Count);
        Assert.Same(page, Assert.Single(pages.Children, c => c.IsEffectivelyVisible));
        app.Vm.LogoutCommand.Execute(null);
        app.Pump();
        Assert.Empty(pages.Children);
    }

    [AvaloniaTheory]
    [InlineData("sokolova", true)]
    [InlineData("lawyer", false)]
    public void Desktop_MapShortcutAndVersion(string login, bool hasMapAccess)
    {
        using var app = new DesktopApp(login);
        app.Go(AppModule.Desktop);
        var shortcut = app.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CityMapShortcut");
        Assert.Equal(hasMapAccess, shortcut.IsEffectivelyVisible);
        Assert.Equal(app.Vm.OpenMapCommand, shortcut.Command);
        Assert.False(shortcut.IsEnabled); // Локальная учебная база не подключена к серверу карты.
        var version = app.Window.FindControl<TextBlock>("ShellVersion")!;
        Assert.True(version.IsEffectivelyVisible);
        Assert.Equal(app.Vm.ApplicationVersion, version.Text);
    }

    [AvaloniaFact]
    public void ChangeLog_CanSwitchBackFromViewsToChanges()
    {
        using var app = new DesktopApp();
        app.Go(AppModule.ChangeLog);
        var radios = app.Window.GetVisualDescendants().OfType<RadioButton>().Where(r => r.IsEffectivelyVisible).ToArray();
        var views = radios.Single(r => Equals(r.Content, "Просмотры данных абонентов"));
        var changes = radios.Single(r => Equals(r.Content, "Изменения"));
        views.IsChecked = true;
        app.Pump();
        Assert.True(app.Vm.ChangeLogScreen.ShowViews);
        changes.IsChecked = true;
        app.Pump();
        Assert.False(app.Vm.ChangeLogScreen.ShowViews);
    }

    [AvaloniaTheory]
    [InlineData("admin")]
    [InlineData("engineer")]
    [InlineData("sokolova")]
    [InlineData("orlov")]
    [InlineData("lawyer")]
    [InlineData("novikov")]
    public void EveryModule_OpensForEveryRole(string login)
    {
        using var app = new DesktopApp(login);

        foreach (var module in Enum.GetValues<AppModule>().Where(m => NavCatalog.Owner(m) is not { } owner || NavCatalog.IsAvailable(app.Vm.User!.Role, owner)))
        {
            app.Go(module);
            Assert.Equal(module, app.Vm.Module);
            Assert.Single(app.Window.FindControl<Panel>("ModulePages")!.Children, c => c.IsEffectivelyVisible);
            Assert.DoesNotContain("Макет", app.Vm.Status);
            Assert.NotNull(app.Window.CaptureRenderedFrame());
            var unbound = app.Window.GetLogicalDescendants().OfType<Button>()
                .Where(button => button.GetType() == typeof(Button) && button.IsEffectivelyVisible && button.Command is null)
                .Select(button => $"{module}: {button.Content}")
                .ToArray();
            Assert.Empty(unbound);
        }
    }

    [AvaloniaFact]
    public async Task Find_ByCallerPhone_OpensApartment()
    {
        using var app = new DesktopApp("sokolova");
        app.Vm.ShowSubscriberSearchCommand.Execute(null);
        app.Pump();
        var radio = app.Window.GetVisualDescendants().OfType<RadioButton>().Single(r => r.IsEffectivelyVisible && Equals(r.Content, "Телефону"));
        radio.Command!.Execute(radio.CommandParameter);

        app.Vm.FindQuery = "+7 983 623-31-22";
        await app.Vm.FindCommand.ExecuteAsync(null);

        Assert.Equal(SearchMode.Phone, app.Vm.SearchMode);
        Assert.Equal(DemoSeeder.StartAccount, app.Vm.SelectedSubscriber!.Account);
        Assert.StartsWith("Найден Иванова Мария Петровна", app.Vm.Status);
    }

    [AvaloniaFact]
    public void ClosedModule_DoesNotOpen()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Legal);

        app.Go(AppModule.Disp);

        Assert.Equal(AppModule.Legal, app.Vm.Module);
        Assert.Equal("Раздел «Заявки АДС» для роли «Юрист» закрыт.", app.Vm.Status);
    }

    [AvaloniaFact]
    public async Task ChangeTariff_ForThisHouse_ChangesUnpaidMonths()
    {
        using var app = new DesktopApp("admin");
        app.Go(AppModule.Abon);
        var s = app.Vm.SelectedSubscriber!;
        app.Go(AppModule.Subscriber);

        app.Vm.TariffFrom = "01." + app.Vm.CardPaymentYear;
        app.Vm.NewTariffValue = "120";
        app.Vm.TariffScope = MainViewModel.TariffScopes[1];
        await app.Vm.ChangeTariffCommand.ExecuteAsync(null);

        Assert.Contains("изменено неоплаченных месяцев", app.Vm.Status);
        Assert.All(app.Vm.SelectedSubscriber!.Payments.Where(p => p.Amount is null), p => Assert.Equal(120m, p.Tariff));
        Assert.Equal(s.Id, app.Vm.SelectedSubscriber.Id);
    }

    [AvaloniaFact]
    public async Task CancelPayment_SelectedPaidMonthBecomesUnpaid()
    {
        using var app = new DesktopApp("orlov");
        app.Go(AppModule.Abon);
        await app.Vm.RecordPaymentCommand.ExecuteAsync(null);
        var id = app.Vm.SelectedSubscriber!.Id;
        app.Go(AppModule.Subscriber);

        app.Vm.SelectedCardPayment = app.Vm.CardPayments.Last(r => r.Payment.Amount is not null);
        var month = app.Vm.SelectedCardPayment.Payment.Month;
        await app.Vm.CancelPaymentCommand.ExecuteAsync(null);

        Assert.EndsWith("отменена.", app.Vm.Status);
        Assert.Equal(id, app.Vm.SelectedSubscriber!.Id);
        Assert.Null(app.Vm.SelectedSubscriber.Payments.Single(p => p.Year == app.Vm.CardPaymentYear && p.Month == month).Amount);
    }

    [AvaloniaFact]
    public void OpenYear_ReportsOpenedSubscribers()
    {
        using var app = new DesktopApp("admin");

        app.Vm.OpenYearCommand.Execute(null);
        app.Pump();

        Assert.StartsWith("Начисления открыты:", app.Vm.Status);
        Assert.DoesNotContain("— 0.", app.Vm.Status);
    }

    [AvaloniaFact]
    public void Journal_SelectingAnotherHouse_KeepsIt()
    {
        using var app = new DesktopApp("orlov");
        app.Go(AppModule.Disp);
        var other = app.Vm.HousesOnStreet.First(h => h.Id != app.Vm.SelectedHouse!.Id);

        app.Vm.SelectedHouse = other;
        app.Pump();

        Assert.Same(other, app.Vm.SelectedHouse);
        Assert.Contains(app.Vm.HousesOnStreet, h => h.Id == other.Id);
    }

    [AvaloniaTheory]
    [InlineData("orlov", true)]     // начальник АДС
    [InlineData("sokolova", true)]  // пользователь АДС
    [InlineData("engineer", false)] // главный инженер только смотрит
    public void Journal_CreationEntry_RespectsRoleRightAfterLogin(string login, bool enabled)
    {
        using var app = new DesktopApp(login);
        app.Go(AppModule.Disp);

        var entries = app.Window.GetVisualDescendants().OfType<Button>()
            .Where(b => Equals(b.Content, "Новая заявка")).ToList();
        var create = entries.Single(b => b.Command == app.Vm.TicketsScreen.ShowNewTicketCommand);
        Assert.Equal(enabled, create.IsEffectivelyVisible);
        Assert.DoesNotContain(entries, b => b != create && b.IsEffectivelyVisible);
        Assert.Equal(enabled, app.Vm.TicketsScreen.CanAcceptTickets);
        app.Vm.TicketsScreen.ShowNewTicketCommand.Execute(null);
        app.Pump();
        Assert.Equal(enabled, app.Vm.TicketsScreen.IsNewTicketOpen);
        if (enabled)
        {
            var accept = app.Window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Принять заявку"));
            Assert.True(accept.IsEffectivelyEnabled);
        }
    }

    [AvaloniaFact]
    public async Task Passport_EngineerSetsAndClearsOpenFault()
    {
        using var app = new DesktopApp("engineer");
        app.Go(AppModule.Anten);
        var house = app.Vm.SelectedHouse!;
        var id = house.Id;

        house.OpenFault = "Нет сигнала на стояке 3";
        house.OpenFaultReason = "нет ключа";
        app.Vm.EditFaultFix = "05.09.2026";
        house.Organization!.Phones = "40-55-52";
        await app.Vm.SaveHouseCommand.ExecuteAsync(null);
        app.Vm.LogoutCommand.Execute(null);
        app.Vm.LoginUser = app.Vm.Users.Single(u => u.Login == "engineer");
        app.Vm.Password = "avers";
        app.Vm.LoginCommand.Execute(null);
        app.Pump();
        app.Vm.SelectedStreet = app.Vm.Streets.Single(s => s.Id == house.StreetId);
        house = app.Vm.HousesOnStreet.Single(h => h.Id == id);
        Assert.Equal(("Нет сигнала на стояке 3", "нет ключа", new DateOnly(2026, 9, 5), "40-55-52"),
            (house.OpenFault, house.OpenFaultReason, house.OpenFaultPlannedFix, house.Organization!.Phones));

        app.Vm.SelectedHouse = house;
        app.Vm.SelectedHouse.OpenFault = "";
        await app.Vm.SaveHouseCommand.ExecuteAsync(null);
        Assert.False(app.Vm.HasFault);
        Assert.Equal("", app.Vm.EditFaultFix);
    }

    [AvaloniaFact]
    public void Claim_CourtCaseForm_EnabledRightAfterLogin()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Claim);

        var save = app.Window.GetVisualDescendants().OfType<Button>()
            .SingleOrDefault(b => b.IsEffectivelyVisible && Equals(b.Content, "Сохранить дело"));
        Assert.NotNull(save);
    }

    [AvaloniaFact]
    public void RecordPayment_StaysOnTheSameApartment()
    {
        using var app = new DesktopApp("orlov");
        app.Go(AppModule.Abon);
        var subscriber = app.Vm.SelectedSubscriber!;
        var paidBefore = subscriber.Payments.Count(p => p.Amount is not null);

        app.Vm.RecordPaymentCommand.Execute(null);
        app.Pump();

        Assert.Equal(subscriber.Id, app.Vm.SelectedSubscriber!.Id);
        Assert.Equal(subscriber.HouseId, app.Vm.SelectedHouse!.Id);
        Assert.Equal(paidBefore + 1, app.Vm.SelectedSubscriber.Payments.Count(p => p.Amount is not null));
        Assert.Equal("Орлов С.А.", app.Vm.SelectedSubscriber.Payments.Where(p => p.PaidAt == DemoSeeder.WorkDate).Single().RecordedBy);
        Assert.Contains($"{DemoSeeder.WorkDate.Year}", app.Vm.Status);
    }

    [AvaloniaFact]
    public void RecordPayment_FromThreshold_NeedsSecondPress()
    {
        using var app = new DesktopApp("orlov");
        app.Go(AppModule.Abon);
        var paidBefore = app.Vm.SelectedSubscriber!.Payments.Count(p => p.Amount is not null);

        app.Vm.PaymentAmount = "1 200,50";
        app.Vm.RecordPaymentCommand.Execute(null);
        app.Pump();
        Assert.EndsWith("Нажмите «Внести оплату» ещё раз.", app.Vm.Status);
        Assert.Equal(paidBefore, app.Vm.SelectedSubscriber!.Payments.Count(p => p.Amount is not null));

        app.Vm.RecordPaymentCommand.Execute(null);
        app.Pump();
        Assert.Contains(app.Vm.SelectedSubscriber!.Payments, p => p.Amount == 1200.50m && p.PaidAt == DemoSeeder.WorkDate);
        Assert.Equal("", app.Vm.PaymentAmount);
    }

    [AvaloniaFact]
    public void Dispatcher_CannotRecordPayment()
    {
        using var app = new DesktopApp("sokolova");
        var paidBefore = app.Vm.SelectedSubscriber!.Payments.Count(p => p.Amount is not null);

        app.Vm.RecordPaymentCommand.Execute(null);

        Assert.Equal("Нет права вносить оплату.", app.Vm.Status);
        Assert.Equal(paidBefore, app.Vm.SelectedSubscriber!.Payments.Count(p => p.Amount is not null));
    }

    [AvaloniaFact]
    public void Debtors_AreColored()
    {
        using var app = new DesktopApp("lawyer");

        Assert.NotEmpty(app.Vm.LegalScreen.Debtors);
        Assert.All(app.Vm.LegalScreen.Debtors, d => Assert.Equal(d.IsDebt ? RowTone.Debt : RowTone.Warn, d.Tone));
    }

    [AvaloniaFact]
    public void Debtors_OldPayerMarked_EvenInRedRow()
    {
        using var app = new DesktopApp("lawyer");

        var kozlov = app.Vm.LegalScreen.Debtors.Single(d => d.FullName.StartsWith("Козлов", StringComparison.Ordinal));
        Assert.Equal(RowTone.Debt, kozlov.Tone);
        Assert.True(kozlov.OldPayer);
        Assert.DoesNotContain(app.Vm.LegalScreen.Debtors, d => d.OldPayer && d.LastPay.StartsWith("26.02.2026", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void Fault_PlannedFixInPast_MarkedOverdue()
    {
        using var app = new DesktopApp("engineer");
        House FaultyHouse()
        {
            app.Vm.SelectedStreet = app.Vm.Streets.Single(s => s.Name == "Волочаевская");
            return app.Vm.HousesOnStreet.Single(h => h.OpenFault is not null);
        }
        app.Vm.SelectedHouse = FaultyHouse();

        Assert.True(app.Vm.FaultOverdue);
        Assert.Contains("Срок устранения прошёл", app.Vm.FaultBanner);

        var today = DateOnly.ParseExact(app.Vm.WorkDateText, "dd.MM.yyyy");
        app.Vm.SelectedHouse.OpenFaultPlannedFix = today.AddDays(3);
        app.Vm.SelectedHouse = null;
        app.Vm.SelectedHouse = FaultyHouse();
        Assert.False(app.Vm.FaultOverdue);
        Assert.DoesNotContain("Срок устранения прошёл", app.Vm.FaultBanner);
        app.Vm.SelectedHouse.OpenFaultReason = null;
        app.Vm.SelectedHouse.OpenFaultPlannedFix = null;
        Assert.DoesNotContain("Причина:", app.Vm.FaultBanner);
        Assert.DoesNotContain("План устранения:", app.Vm.FaultBanner);
    }

    [AvaloniaFact]
    public void Claim_FollowsLawyersSampleForSelectedDebtor()
    {
        using var app = new DesktopApp("lawyer");

        foreach (var debtor in app.Vm.LegalScreen.Debtors.ToList())
        {
            app.Vm.LegalScreen.SelectedDebtor = debtor;
            Assert.Contains(MoneyWords.Rubles(debtor.Debt), app.Vm.LegalScreen.ClaimText);
            Assert.Contains($"г. Омск, {debtor.Address}", app.Vm.LegalScreen.ClaimText);
            Assert.Contains("10 (десяти) календарных дней", app.Vm.LegalScreen.ClaimText);
        }

        app.Vm.LegalScreen.ClaimVariant = app.Vm.LegalScreen.ClaimVariants[1];
        Assert.StartsWith("Досудебное уведомление о погашении задолженности", app.Vm.LegalScreen.ClaimText);
    }

    [AvaloniaFact]
    public void Report_CountsDoneTicketsOfThePeriodOnly()
    {
        using var app = new DesktopApp();
        app.Go(AppModule.Disp);
        app.Vm.TicketsScreen.PeriodAllCommand.Execute(null);
        // Счёт заявок по домам сервер отдаёт, когда открывают отчёты (как долги).
        app.Go(AppModule.Reports);
        var inPeriod = app.Vm.TicketsScreen.Tickets.Where(t => t.Date >= app.Vm.ReportsScreen.ReportFrom && t.Date <= app.Vm.ReportsScreen.ReportTo).ToList();

        Assert.Equal(inPeriod.Count.ToString(), app.Vm.ReportsScreen.ReportMetrics.Single(m => m.Name == "Принято заявок").Value);
        Assert.Equal(inPeriod.Count(t => t.Status == TicketStatus.Done).ToString(),
            app.Vm.ReportsScreen.ReportMetrics.Single(m => m.Name == "Выполнено заявок").Value);
        Assert.True(app.Vm.TicketsScreen.Tickets.Count > inPeriod.Count, "в учебной базе есть заявки вне периода отчёта");
    }

    [AvaloniaFact]
    public void Report_NewPeriod_AsksTicketCountsAgain()
    {
        using var app = new DesktopApp();
        app.Go(AppModule.Disp);
        app.Vm.TicketsScreen.PeriodAllCommand.Execute(null);
        app.Go(AppModule.Reports);
        var august = app.Vm.TicketsScreen.Tickets.Where(t => t.Date.Year == 2026 && t.Date.Month == 8).ToList();

        app.Vm.ReportsScreen.ReportFrom = new DateOnly(2026, 8, 1);
        app.Vm.ReportsScreen.ReportTo = new DateOnly(2026, 8, 31);
        app.Pump();

        Assert.Equal(august.Count.ToString(), app.Vm.ReportsScreen.ReportMetrics.Single(m => m.Name == "Принято заявок").Value);
    }

    [AvaloniaFact]
    public void AcceptTicket_AppearsInJournalAndOnlyAuthorEdits()
    {
        using var app = new DesktopApp("orlova");
        app.Go(AppModule.Disp);
        app.Vm.TicketsScreen.NewTicketFault = "Нет изображения на 1-м канале";

        app.Vm.TicketsScreen.AcceptTicketCommand.Execute(null);
        app.Pump();

        var ticket = app.Vm.TicketsScreen.SelectedTicket!;
        Assert.Equal("Нет изображения на 1-м канале", ticket.Fault);
        Assert.Contains(app.Vm.TicketsScreen.Tickets, t => t.Id == ticket.Id);
        Assert.True(app.Vm.TicketsScreen.CanEditSelectedTicket);

        app.Vm.TicketsScreen.SelectedTicket = app.Vm.TicketsScreen.Tickets.First(t => t.AcceptedByUserId != ticket.AcceptedByUserId);
        Assert.False(app.Vm.TicketsScreen.CanEditSelectedTicket);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Print_ReceiptAndAccountOpenAsPdf(bool receipt)
    {
        using var app = new DesktopApp("orlov");
        string? opened = null;
        app.Vm.OpenFile = path => opened = path;

        (receipt ? app.Vm.PrintReceiptCommand : app.Vm.PrintAccountCommand).Execute(null);

        Assert.NotNull(opened);
        Assert.StartsWith("%PDF", File.ReadAllText(opened)[..4]);
        Assert.StartsWith("Открыт PDF", app.Vm.Status);
    }

    [AvaloniaFact]
    public void Print_WorkOrderOfSelectedTicketOpensAsPdf()
    {
        using var app = new DesktopApp("orlov");
        app.Go(AppModule.Disp);
        string? opened = null;
        app.Vm.OpenFile = path => opened = path;

        app.Vm.TicketsScreen.PrintWorkOrderCommand.Execute(null);

        Assert.NotNull(opened);
        Assert.StartsWith("%PDF", File.ReadAllText(opened)[..4]);
        Assert.Contains($"наряд-заказ № {app.Vm.TicketsScreen.SelectedTicket!.Number}", app.Vm.Status);
    }

    [AvaloniaFact]
    public async Task CourtCase_LawyerAddsCase_ShownInDebtors()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Claim);
        app.Pump();
        var debtor = app.Vm.LegalScreen.Debtors.First(d => d.CourtCase is null);
        app.Vm.LegalScreen.SelectedDebtor = debtor;

        app.Vm.LegalScreen.NewCourtCaseCommand.Execute(null);
        app.Vm.LegalScreen.CaseOrder = "2-9/2026";
        app.Vm.LegalScreen.CaseDate = "20.08.2026";
        app.Vm.LegalScreen.CaseCourt = "Мировой судья с/у № 47";
        app.Vm.LegalScreen.CaseDuty = "200";
        app.Vm.LegalScreen.CaseWritTo = "ОСП";
        app.Vm.LegalScreen.CaseWritDate = "15.08.2026";
        app.Vm.LegalScreen.CaseReceipts = "100,00-30.08.26";
        app.Vm.LegalScreen.CaseNotes = "Пенсионер";
        await app.Vm.LegalScreen.SaveCourtCaseCommand.ExecuteAsync(null);

        Assert.True(app.Vm.LegalScreen.CanEditCourtCases);
        Assert.Equal("2-9/2026 от 20.08.2026", app.Vm.LegalScreen.Debtors.Single(d => d.SubscriberId == debtor.SubscriberId).Case);
        Assert.Equal(("2-9/2026", "200,00", "ОСП", "15.08.2026", "100,00-30.08.26", "Пенсионер"),
            (app.Vm.LegalScreen.CaseOrder, app.Vm.LegalScreen.CaseDuty, app.Vm.LegalScreen.CaseWritTo, app.Vm.LegalScreen.CaseWritDate, app.Vm.LegalScreen.CaseReceipts, app.Vm.LegalScreen.CaseNotes));
    }

    [AvaloniaFact]
    public async Task Claim_LawyerAddsOpensAndDeletesScan()
    {
        using var app = new DesktopApp("lawyer");
        var file = Path.Combine(Path.GetTempPath(), $"Договор-{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(file, "%PDF-1.4\n%%EOF"u8.ToArray());
        try
        {
            app.Go(AppModule.Claim);
            app.Pump();
            var opened = new List<string>();
            app.Vm.OpenFile = opened.Add;

            app.Vm.LegalScreen.PickDocumentFile = () => Task.FromResult<string?>(file);
            await app.Vm.LegalScreen.AddDocumentCommand.ExecuteAsync(null);
            app.Vm.LegalScreen.SelectedDocument = app.Vm.LegalScreen.Documents.Single();
            await app.Vm.LegalScreen.OpenDocumentCommand.ExecuteAsync(null);

            Assert.Equal(("Договор", Path.GetFileNameWithoutExtension(file)), (app.Vm.LegalScreen.SelectedDocument!.Kind, app.Vm.LegalScreen.SelectedDocument.Name));
            Assert.EndsWith(".pdf", opened.Single());
            Assert.StartsWith("%PDF", File.ReadAllText(opened.Single()));

            await app.Vm.LegalScreen.DeleteDocumentCommand.ExecuteAsync(null);
            await app.Vm.LegalScreen.DeleteDocumentCommand.ExecuteAsync(null);
            Assert.Empty(app.Vm.LegalScreen.Documents);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [AvaloniaFact]
    public async Task Claim_OpensCourtOrderApplicationInWord()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Claim);
        var opened = new List<string>();
        app.Vm.OpenFile = opened.Add;
        var debtor = app.Vm.LegalScreen.SelectedDebtor!;

        await app.Vm.LegalScreen.PrintCourtOrderCommand.ExecuteAsync(null);

        using var word = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(opened.Single(), false);
        var text = word.MainDocumentPart!.Document!.Body!.InnerText;
        Assert.Contains("Заявление о выдаче судебного приказа", text);
        Assert.Contains(MoneyWords.Rubles(debtor.Debt), text);
        Assert.Contains("Коньшин С.А.", text);
    }

    [AvaloniaFact]
    public async Task Claim_OpensEnforcementApplicationWithCourtCase()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Claim);
        app.Pump();
        var opened = new List<string>();
        app.Vm.OpenFile = opened.Add;
        app.Vm.LegalScreen.SelectedDebtor = app.Vm.LegalScreen.Debtors.First(d => d.CourtCase is { OrderNumber: not "" });
        var order = app.Vm.LegalScreen.SelectedDebtor.CourtCase!;

        await app.Vm.LegalScreen.PrintEnforcementCommand.ExecuteAsync(null);

        using var word = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(opened.Single(), false);
        var text = word.MainDocumentPart!.Document!.Body!.InnerText;
        Assert.Contains("Заявление о возбуждении исполнительного производства", text);
        Assert.Contains($"судебного приказа № {order.OrderNumber} от {order.OrderDate:dd.MM.yyyy}", text);
        Assert.Contains(MoneyWords.Rubles(order.Amount), text);
    }

    [AvaloniaFact]
    public async Task Claim_PrintsPenaltyOnChosenDate()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Claim);
        var opened = new List<string>();
        app.Vm.OpenFile = opened.Add;

        app.Vm.LegalScreen.PenaltyDate = new DateTime(2026, 11, 1);
        await app.Vm.LegalScreen.PrintPenaltyCommand.ExecuteAsync(null);

        Assert.StartsWith("%PDF", File.ReadAllText(opened.Single())[..4]);
        Assert.Contains("расчёт неустойки", app.Vm.Status);
    }

    [AvaloniaFact]
    public async Task Claim_OpensNoticeInWordAndCourtPackageAsArchive()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Claim);
        var opened = new List<string>();
        app.Vm.OpenFile = opened.Add;

        app.Vm.LegalScreen.PrintClaimCommand.Execute(null);
        await app.Vm.LegalScreen.ExportCourtPackageCommand.ExecuteAsync(null);

        Assert.Equal(2, opened.Count);
        using (var word = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(opened[0], false))
            Assert.Contains("10 (десяти) календарных дней", word.MainDocumentPart!.Document!.Body!.InnerText);
        using var archive = System.IO.Compression.ZipFile.OpenRead(opened[1]);
        using var pdfReader = new StreamReader(archive.GetEntry("расчёт.pdf")!.Open());
        var pdf = await pdfReader.ReadToEndAsync();
        Assert.StartsWith("%PDF", pdf);
        var pages = System.Text.RegularExpressions.Regex.Count(pdf, @"/Type /Page\b");
        Assert.True(pages >= 2, $"В пакете {pages} стр.: справка и хотя бы один год оплат.");
        Assert.Contains("пакет для суда", app.Vm.Status);
    }

    [AvaloniaFact]
    public async Task Legal_PrintAllClaims_OneWordFileForDebtorsNotInCourt()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Legal);
        var opened = new List<string>();
        app.Vm.OpenFile = opened.Add;

        await app.Vm.LegalScreen.PrintAllClaimsCommand.ExecuteAsync(null);

        var file = Assert.Single(opened);
        using var word = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(file, false);
        var body = word.MainDocumentPart!.Document!.Body!;
        var expected = app.Vm.LegalScreen.Debtors.Where(d => !d.IsLegalEntity && d.Debt > 0 && d.Unpaid >= Billing.ClaimUnpaidMonths && d.CourtCase is null && d.ContractTerminated is null).ToList();
        Assert.NotEmpty(expected);
        var addresses = body.Elements<DocumentFormat.OpenXml.Wordprocessing.Paragraph>()
            .Select(p => p.InnerText).Where(s => s.StartsWith("Россия, ", StringComparison.Ordinal));
        Assert.Equal(expected.Select(d => $"Россия, г. Омск, {d.Address}."), addresses);
        Assert.Equal(expected.Count - 1, body.Descendants<DocumentFormat.OpenXml.Wordprocessing.Break>()
            .Count(b => b.Type?.Value == DocumentFormat.OpenXml.Wordprocessing.BreakValues.Page));
        Assert.Contains($"уведомлений: {expected.Count}", app.Vm.Status);
    }

    [AvaloniaFact]
    public async Task Legal_PrintAllClaims_ChangingFilterDiscardsDocument()
    {
        using var app = new DesktopApp("lawyer");
        var screen = app.Vm.LegalScreen;
        var opened = new List<string>();
        app.Vm.OpenFile = opened.Add;
        var pending = screen.PrintAllClaimsCommand.ExecuteAsync(null);
        Assert.True(screen.PrintAllClaimsCommand.IsRunning);
        screen.ClientFilter = "Юрлица";
        await pending;
        Assert.Empty(opened);
    }

    [AvaloniaFact]
    public void Legal_ClaimForSelectedDebtor_OpensItsNotice()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Legal);
        var debtor = app.Vm.LegalScreen.Debtors.Last();
        app.Vm.LegalScreen.SelectedDebtor = debtor;

        var button = app.Window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Уведомление выбранному"));
        button.Command!.Execute(button.CommandParameter);
        app.Pump();

        Assert.Equal(AppModule.Claim, app.Vm.Module);
        Assert.Contains(debtor.Address, app.Vm.LegalScreen.ClaimText);
    }

    [AvaloniaTheory]
    [InlineData("admin", true)]
    [InlineData("orlov", true)]
    [InlineData("lawyer", false)]
    public void ForOneC_ShownOnlyToAdministratorAndAdsHead(string login, bool shown)
    {
        // Q-21: итоги месяца для 1С сервер отдаёт только администратору и начальнику АДС — у остальных кнопки нет.
        using var app = new DesktopApp(login);
        app.Go(AppModule.Reports);
        Assert.Equal(AppModule.Reports, app.Vm.Module);

        var buttons = app.Window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && Equals(b.Content, "Для 1С"));

        Assert.Equal(shown, buttons.Any());
    }

    [AvaloniaFact]
    public void Back_ReturnsToPreviousScreens()
    {
        using var app = new DesktopApp("admin");
        var start = app.Vm.Module;
        app.Go(AppModule.Disp);
        app.Go(AppModule.Anten);

        app.Vm.BackCommand.Execute(null);
        Assert.Equal(AppModule.Disp, app.Vm.Module);
        app.Vm.BackCommand.Execute(null);
        Assert.Equal(start, app.Vm.Module);
        Assert.False(app.Vm.BackCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public void About_ShowsVersionAndDatabase()
    {
        using var app = new DesktopApp();
        var about = new Views.AboutWindow { DataContext = app.Vm };

        about.Show(app.Window);
        app.Pump();

        Assert.StartsWith("Версия ", about.FindControl<TextBlock>("VersionText")!.Text);
        Assert.False(about.FindControl<TextBlock>("ServerBuildText")!.IsEffectivelyVisible);
        Assert.NotNull(about.Icon);
        Assert.NotNull(about.CaptureRenderedFrame());
        about.Close();
    }

    [AvaloniaFact]
    public void Ppr_ClickOnMonthMarksItAndCountsPercent()
    {
        using var app = new DesktopApp("engineer");
        app.Go(AppModule.Ppr);
        var row = app.Vm.PprScreen.PprRows.First(r => r.Cells[7].Status == PprStatus.Empty);
        var houseId = row.House.Id;

        app.Vm.PprScreen.MarkPprCommand.Execute(row.Cells[7]);
        app.Pump();
        app.Vm.PprScreen.MarkPprCommand.Execute(app.Vm.PprScreen.PprRows.Single(r => r.House.Id == houseId).Cells[7]);
        app.Pump();

        var marked = app.Vm.PprScreen.PprRows.Single(r => r.House.Id == houseId);
        Assert.Equal(PprStatus.Done, marked.Cells[7].Status);
        Assert.Equal(DemoSeeder.WorkDate, marked.House.LastPpr);
        Assert.StartsWith($"Выполнено на {DemoSeeder.WorkDate:dd.MM.yyyy}:", app.Vm.PprScreen.PprSummary);
        Assert.Equal(app.Vm.PprScreen.PprRows.Count(r => r.Cells[7].Status != PprStatus.Empty), app.Vm.PprScreen.PprTotals[0].Values[7]);
    }

    [AvaloniaFact]
    public void Ppr_OnlyOverdueShowsHousesWithMissedPlan()
    {
        using var app = new DesktopApp("engineer");
        app.Go(AppModule.Ppr);

        app.Vm.PprScreen.PprOnlyOverdue = true;

        Assert.NotEmpty(app.Vm.PprScreen.PprRows);
        Assert.All(app.Vm.PprScreen.PprRows, r => Assert.True(r.HasOverdue));
    }

    [AvaloniaFact]
    public void Ppr_DispatcherSeesPlanButCannotMark()
    {
        using var app = new DesktopApp("sokolova");
        app.Go(AppModule.Ppr);
        var cell = app.Vm.PprScreen.PprRows.First().Cells[11];

        app.Vm.PprScreen.MarkPprCommand.Execute(cell);

        Assert.False(app.Vm.PprScreen.CanEditPpr);
        Assert.Equal(cell.Status, app.Vm.PprScreen.PprRows.First().Cells[11].Status);
    }

    [AvaloniaFact]
    public void LegalCalculator_ShowsDaysLeft()
    {
        using var app = new DesktopApp("lawyer");
        app.Go(AppModule.Legal);

        app.Vm.LegalScreen.LegalStart = new DateTime(2026, 8, 3);

        Assert.Equal("осталось 2 дн. (до 02.09.2026)", app.Vm.LegalScreen.LegalRemaining);
    }

    [AvaloniaFact]
    public void Report_ExportsCheckedMetricsByGroupToExcel()
    {
        using var app = new DesktopApp("lawyer");
        string? opened = null;
        app.Vm.OpenFile = path => opened = path;
        app.Vm.ReportsScreen.ReportMetrics.Single(m => m.Name == "Домов на обслуживании").On = false;

        app.Vm.ReportsScreen.ExportReportCommand.Execute(null);

        using var book = new ClosedXML.Excel.XLWorkbook(opened!);
        var sheet = book.Worksheet(1);
        Assert.Equal("Обслуживающая организация", sheet.Cell(3, 1).GetString());
        Assert.DoesNotContain(sheet.Row(3).CellsUsed(), c => c.GetString() == "Домов на обслуживании");
        var total = sheet.Column(1).CellsUsed().Single(c => c.GetString() == "Итого").Address.RowNumber;
        Assert.Equal(app.Vm.ReportsScreen.ReportMetrics.Single(m => m.Name == "Принято заявок").Value, sheet.Cell(total, 2).GetString());
    }

    [AvaloniaFact]
    public async Task Debtors_ExportToExcel()
    {
        using var app = new DesktopApp("lawyer");
        string? opened = null;
        app.Vm.OpenFile = path => opened = path;

        await app.Vm.LegalScreen.ExportDebtorsCommand.ExecuteAsync(null);

        using var book = new ClosedXML.Excel.XLWorkbook(opened!);
        Assert.Equal(app.Vm.LegalScreen.Debtors.Count, book.Worksheet(1).RowsUsed().Count() - 2);
    }

    [AvaloniaFact]
    public async Task Debtors_BadThresholdNeverExpandsBulkSelection()
    {
        using var app = new DesktopApp("lawyer");
        var screen = app.Vm.LegalScreen;
        var opened = new List<string>();
        app.Vm.OpenFile = opened.Add;
        Assert.NotEmpty(screen.Debtors);
        foreach (var (sum, months) in new[] { ("12О0", ""), ("-1", ""), ("1,234", ""), ("", "2.5"), ("", "-1") })
        {
            screen.DebtFrom = sum;
            screen.UnpaidFrom = months;
            Assert.False(string.IsNullOrEmpty(screen.FilterError));
            Assert.Empty(screen.Debtors);
            Assert.False(screen.ExportDebtorsCommand.CanExecute(null));
            Assert.False(screen.PrintAllClaimsCommand.CanExecute(null));
            await screen.ExportDebtorsCommand.ExecuteAsync(null);
            await screen.PrintAllClaimsCommand.ExecuteAsync(null);
            Assert.Empty(opened);
        }
        screen.UnpaidFrom = "";
        screen.DebtFrom = "0,50";
        Assert.Null(screen.FilterError);
        var expected = screen.Debtors.Select(row => row.Account).ToArray();
        Assert.NotEmpty(expected);
        screen.DebtFrom = "0.50";
        Assert.Equal(expected, screen.Debtors.Select(row => row.Account));
        Assert.True(screen.ExportDebtorsCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task Debtors_FilterBySumMonthsAddressAndCase_ExportsSelection()
    {
        using var app = new DesktopApp("lawyer");
        var screen = app.Vm.LegalScreen;
        string? opened = null;
        app.Vm.OpenFile = path => opened = path;
        var all = screen.Debtors.ToList();
        var street = all[0].Address.Split(',')[0].Replace("ул. ", "");

        screen.DebtFrom = "1000";
        screen.UnpaidFrom = "3";
        screen.CaseFilter = "Нет приказа";
        Assert.All(screen.Debtors, d => Assert.True(d.Debt >= 1000 && d.Unpaid >= 3 && d.CourtCase is null));
        Assert.Equal(all.Count(d => d.Debt >= 1000 && d.Unpaid >= 3 && d.CourtCase is null), screen.Debtors.Count);

        screen.DebtFrom = screen.UnpaidFrom = "";
        screen.CaseFilter = "Любые";
        screen.AddressFilter = street.ToLower();
        Assert.All(screen.Debtors, d => Assert.Contains(street, d.Address));
        Assert.Equal($"1–{screen.Debtors.Count} из {screen.Debtors.Count}", screen.DebtorsCountText);

        await screen.ExportDebtorsCommand.ExecuteAsync(null);
        using var book = new ClosedXML.Excel.XLWorkbook(opened!);
        Assert.Equal(screen.Debtors.Count, book.Worksheet(1).RowsUsed().Count() - 2);
    }

    [AvaloniaFact]
    public async Task Debtors_ChangingSelectionDuringExportDoesNotOpenStaleReport()
    {
        using var app = new DesktopApp("lawyer");
        var screen = app.Vm.LegalScreen;
        string? opened = null;
        app.Vm.OpenFile = path => opened = path;
        var export = screen.ExportDebtorsCommand.ExecuteAsync(null);
        Assert.True(screen.ExportDebtorsCommand.IsRunning);
        screen.DebtFrom = "ошибка";
        await export;
        Assert.Null(opened);
        Assert.False(screen.ExportDebtorsCommand.IsRunning);
    }

    [AvaloniaFact]
    public void Map_OnLocalDemoBase_ExplainsItNeedsServer()
    {
        using var app = new DesktopApp("sokolova");
        var opened = new List<string>();
        app.Vm.OpenFile = opened.Add;

        app.Vm.OpenMapCommand.Execute(null);

        Assert.Empty(opened);
        Assert.Equal("Карта работает, когда программа подключена к серверу Аверса.", app.Vm.Status);
    }

    [AvaloniaFact]
    public void Map_IsHiddenForLawyer()
    {
        using var app = new DesktopApp("lawyer");

        Assert.False(app.Vm.CanOpenMap);
    }
}
