using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avers.Domain;

namespace Avers.Desktop.Tests;

public class SubscriberWorkflowCompletionTests
{
    [AvaloniaFact]
    public async Task CancelPayment_WithIdentityDraftRequiresDecisionBeforeReload()
    {
        using var app = new DesktopApp();
        app.Go(AppModule.Subscriber);
        var paid = app.Vm.CardPayments.Last(r => r.Payment.Amount is not null);
        app.Vm.SelectedCardPayment = paid;
        app.Vm.EditSubscriberPhone = "+7 900 000-00-11";

        await app.Vm.CancelPaymentCommand.ExecuteAsync(null);

        Assert.True(app.Vm.HasPendingEditTransition);
        Assert.Equal("+7 900 000-00-11", app.Vm.EditSubscriberPhone);
        Assert.Equal(paid.Payment.Amount, app.Vm.SelectedSubscriber!.Payments.Single(p => p.Id == paid.Payment.Id).Amount);
    }

    [AvaloniaFact]
    public async Task ChangeTariff_WithCardDraftRequiresDecisionBeforeReload()
    {
        using var app = new DesktopApp();
        app.Go(AppModule.Subscriber);
        app.Vm.EditNotes = "Не потерять примечание";
        app.Vm.TariffFrom = "08.2026";
        app.Vm.NewTariffValue = "200";
        app.Vm.TariffScope = "этой квартире";

        await app.Vm.ChangeTariffCommand.ExecuteAsync(null);

        Assert.True(app.Vm.HasPendingEditTransition);
        Assert.Equal("Не потерять примечание", app.Vm.EditNotes);
        Assert.DoesNotContain(app.Vm.SelectedSubscriber!.Payments, p => p.Tariff == 200);
    }

    [AvaloniaFact]
    public async Task Payment_RecordsExplicitlySelectedMonth()
    {
        using var app = new DesktopApp();
        app.Go(AppModule.Subscriber);
        app.Vm.SelectedCardPayment = app.Vm.CardPayments.Single(r => r.Payment.Month == 12);
        app.Vm.PaymentAmount = "125,50";

        await app.Vm.RecordPaymentCommand.ExecuteAsync(null);

        Assert.Equal(125.50m, app.Vm.SelectedSubscriber!.Payments.Single(p => p.Year == 2026 && p.Month == 12).Amount);
    }

    [AvaloniaFact]
    public async Task SubscriberEditor_NameAndPhoneAreSavedByVisibleForm()
    {
        using var app = new DesktopApp();
        app.Go(AppModule.Subscriber);
        var lastName = app.Window.GetVisualDescendants().OfType<TextBox>().SingleOrDefault(c => c.Name == "SubscriberLastName");
        var phone = app.Window.GetVisualDescendants().OfType<TextBox>().SingleOrDefault(c => c.Name == "SubscriberPhone");
        Assert.NotNull(lastName);
        Assert.NotNull(phone);
        Assert.False(lastName.IsReadOnly);
        lastName.Text = "Смирнова";
        phone.Text = "+7 900 111-22-33";
        app.Pump();

        await app.Vm.SaveCardCommand.ExecuteAsync(null);

        Assert.Equal(("Смирнова", "+7 900 111-22-33"), (app.Vm.SelectedSubscriber!.LastName, app.Vm.SelectedSubscriber.Phone));
    }

    [AvaloniaFact]
    public async Task NewApartment_ChangingHouseRequiresDecisionBeforeSave()
    {
        using var app = new DesktopApp();
        app.Go(AppModule.Contract);
        var house = app.Vm.SelectedHouse;
        app.Vm.ContractsScreen.StartNewApartmentCommand.Execute(null);
        app.Vm.ContractsScreen.NewLastName = "Смирнов";

        app.Vm.SelectedHouse = app.Vm.HousesOnStreet.First(h => h.Id != house!.Id);
        app.Pump();

        Assert.True(app.Vm.HasPendingEditTransition);
        Assert.Same(house, app.Vm.SelectedHouse);
    }

    [AvaloniaFact]
    public async Task ContractSearch_FindsAccountIndependentOfContractNumber()
    {
        using var app = new DesktopApp();
        app.Go(AppModule.Contract);
        var screen = app.Vm.ContractsScreen;
        screen.StartNewApartmentCommand.Execute(null);
        screen.NewApartment = "99";
        screen.NewAccount = "77777";
        screen.NewLastName = "Смирнов";
        screen.NewContractNumber = "БЕЗ-ЦИФР";
        screen.NewTariff = "95";
        await screen.AddApartmentCommand.ExecuteAsync(null);
        screen.ContractQuery = "77777";
        await screen.FindContractCommand.ExecuteAsync(null);
        Assert.Equal("77777", screen.SelectedContractRow?.Account);
        Assert.StartsWith("Найден", app.Vm.Status);
    }

    [AvaloniaFact]
    public async Task ContractSearch_ShowsChoiceForSeveralSubscribers()
    {
        using var app = new DesktopApp();
        app.Go(AppModule.Contract);
        var screen = app.Vm.ContractsScreen;
        screen.StartNewApartmentCommand.Execute(null);
        screen.NewApartment = "99";
        screen.NewAccount = "77777";
        screen.NewLastName = "Савельев";
        screen.NewContractNumber = "Второй";
        screen.NewTariff = "95";
        await screen.AddApartmentCommand.ExecuteAsync(null);
        screen.ContractQuery = "Савельев";
        await screen.FindContractCommand.ExecuteAsync(null);
        app.Pump();

        var results = app.Window.GetVisualDescendants().OfType<DataGrid>().SingleOrDefault(c => c.Name == "ContractSearchResults");
        Assert.NotNull(results);
        Assert.True(results.IsEffectivelyVisible);
        Assert.Equal(2, results.ItemsSource!.Cast<object>().Count());
    }

    [AvaloniaFact]
    public async Task Payment_StoresEnteredDatePayerAndSource()
    {
        using var app = new DesktopApp();
        app.Go(AppModule.Subscriber);
        var fields = app.Window.GetVisualDescendants().OfType<TextBox>().Where(c => c.IsEffectivelyVisible).ToList();
        var date = fields.SingleOrDefault(c => c.Name == "PaymentDate");
        var payer = fields.SingleOrDefault(c => c.Name == "PaymentPayer");
        var source = fields.SingleOrDefault(c => c.Name == "PaymentSource");
        Assert.NotNull(date);
        Assert.NotNull(payer);
        Assert.NotNull(source);
        date.Text = "15.08.2026";
        payer.Text = "Иванов Павел";
        source.Text = "Банк";
        app.Pump();
        app.Vm.SelectedCardPayment = app.Vm.CardPayments.Single(r => r.Payment.Month == 12);

        await app.Vm.RecordPaymentCommand.ExecuteAsync(null);

        var paid = app.Vm.SelectedSubscriber!.Payments.Single(p => p.Year == 2026 && p.Month == 12);
        Assert.Equal((new DateOnly(2026, 8, 15), "Иванов Павел", "Банк"), (paid.PaidAt, paid.PayerName, paid.Source));
    }
}
