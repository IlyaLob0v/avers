using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avers.Domain;

namespace Avers.Desktop.Tests;

public class WorkflowEntryTests
{
    [AvaloniaFact]
    public void IntercomAtSmallSize_CanReachAcceptAndReadFault()
    {
        using var app = new DesktopApp("sokolova");
        app.Window.Width = 1000;
        app.Window.Height = 540;
        app.Go(AppModule.Domofo);
        var details = app.Window.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "IntercomDetails");
        var grid = details.GetVisualDescendants().OfType<DataGrid>().Single();
        Assert.True(grid.Columns.Single(c => Equals(c.Header, "Неисправность")).ActualWidth >= 120);
        Assert.All(grid.Columns, column => Assert.True(column.ActualWidth >= 50, $"{column.Header} — {column.ActualWidth}"));
        details.ScrollToEnd();
        app.Pump();
        var accept = details.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Принять заявку"));
        Assert.True(accept.IsEffectivelyVisible);
        Assert.InRange(accept.TranslatePoint(default, details)!.Value.Y, 0, details.Bounds.Height - accept.Bounds.Height);
    }

    [AvaloniaFact]
    public void LawyerAtSmallSize_CourtHistoryLeavesRoomForRowsAndOrder()
    {
        using var app = new DesktopApp("lawyer");
        app.Window.Width = 1000;
        app.Window.Height = 540;
        app.Go(AppModule.Legal);
        app.Vm.LegalScreen.ShowCourtHistory = true;
        app.Pump();
        var grid = app.Window.GetVisualDescendants().OfType<DataGrid>()
            .Single(g => ReferenceEquals(g.ItemsSource, app.Vm.LegalScreen.Debtors));
        Assert.True(grid.Bounds.Height >= 80, $"Высота списка {grid.Bounds.Height}");
        Assert.All(grid.Columns, column => Assert.True(column.ActualWidth >= 80, $"{column.Header} — {column.ActualWidth}"));
    }

    [AvaloniaTheory]
    [InlineData("admin", true)]
    [InlineData("orlov", true)]
    [InlineData("engineer", false)]
    [InlineData("lawyer", false)]
    public void CashierControls_RespectReadOnlyRoles(string login, bool canRecord)
    {
        using var app = new DesktopApp(login);
        app.Go(AppModule.Abon);
        var payment = app.Window.GetVisualDescendants().OfType<Button>()
            .Single(button => button.IsEffectivelyVisible && Equals(button.Content, "Внести оплату"));
        var amount = app.Window.GetVisualDescendants().OfType<StackPanel>()
            .Where(panel => panel.IsEffectivelyVisible && panel.Children.OfType<TextBlock>().Any(text => text.Text == "Сумма, ₽"))
            .SelectMany(panel => panel.Children.OfType<TextBox>()).Single();

        Assert.Equal(canRecord, payment.IsEnabled);
        Assert.Equal(!canRecord, amount.IsReadOnly);
    }

    [AvaloniaTheory]
    [InlineData(1000, 540)]
    [InlineData(1093, 570)]
    [InlineData(1366, 720)]
    [InlineData(1000, 680)]
    public void CashierAtSmallSize_KeepsPaymentActionAndRowLabelsVisible(int width, int height)
    {
        using var app = new DesktopApp("orlov");
        app.Window.Width = width;
        app.Window.Height = height;
        var house = app.Vm.SelectedHouse!;
        var account = app.Vm.SelectedSubscriber!.Account;
        app.Vm.SelectedHouse = null;
        house.OpenFault = new string('Я', 500);
        app.Vm.SearchMode = SearchMode.Account;
        app.Vm.FindQuery = account;
        app.Vm.FindCommand.Execute(null);
        app.Go(AppModule.Abon);
        Assert.False(app.Vm.HasPendingEditTransition);
        Assert.Contains(house.OpenFault, app.Vm.FaultBanner);
        var paymentGrid = app.Window.GetVisualDescendants().OfType<DataGrid>()
            .Single(grid => grid.IsEffectivelyVisible && ReferenceEquals(grid.ItemsSource, app.Vm.PaymentRows));
        var payment = app.Window.GetVisualDescendants().OfType<Button>()
            .Single(button => button.IsEffectivelyVisible && Equals(button.Content, "Внести оплату"));

        Assert.True(paymentGrid.Columns[0].ActualWidth >= 56, "Названия строк должны читаться целиком.");
        var bottom = payment.TranslatePoint(new Avalonia.Point(0, payment.Bounds.Height), app.Window);
        Assert.NotNull(bottom);
        Assert.InRange(bottom.Value.Y, 0, app.Window.Bounds.Height - 24);
        app.Vm.PaymentAmount = "125";
        app.Go(AppModule.Subscriber);
        Assert.True(app.Vm.HasPendingEditTransition);
        Assert.False(payment.IsEffectivelyEnabled);
        app.Vm.StayWithEditsCommand.Execute(null);
        app.Pump();
        Assert.True(payment.IsEffectivelyEnabled);
        Assert.Equal("125", app.Vm.PaymentAmount);
        Assert.InRange(payment.TranslatePoint(new Point(0, payment.Bounds.Height), app.Window)!.Value.Y, 0, height - 24);
    }

    [AvaloniaTheory]
    [InlineData("orlov", AppModule.Abon, "SubscriberSearch")]
    [InlineData("engineer", AppModule.Anten, "HouseRegistry")]
    public void Login_DoesNotChooseAnExampleRecord(string login, AppModule module, string visibleStage)
    {
        using var app = new DesktopApp(login, selectRecord: false);

        Assert.Equal(module, app.Vm.Module);
        Assert.Null(app.Vm.SelectedHouse);
        Assert.Null(app.Vm.SelectedSubscriber);
        Assert.Null(app.Vm.TicketsScreen.SelectedTicket);
        Assert.Empty(app.Vm.FindStreet);
        Assert.Empty(app.Vm.FindHouse);
        Assert.Empty(app.Vm.FindApartment);
        Assert.True(app.Window.GetVisualDescendants().OfType<Control>()
            .Single(control => control.Name == visibleStage).IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public async Task FindApartmentInCurrentHouse_UsesConfirmedHouseAfterSurnameSearch()
    {
        using var app = new DesktopApp("orlov");
        var houseId = app.Vm.SelectedHouse!.Id;
        var target = app.Vm.ContractsScreen.ContractRows.First(row => row.Subscriber.Id != app.Vm.SelectedSubscriber!.Id).Subscriber;
        app.Vm.SearchMode = SearchMode.Surname;
        app.Vm.FindQuery = "Другой запрос";
        app.Vm.FindStreet = "Другая улица";
        app.Vm.FindHouse = "999";
        app.Vm.FindSection = target.Section;
        app.Vm.FindApartment = target.Apartment;

        await app.Vm.FindApartmentInCurrentHouseCommand.ExecuteAsync(null);

        Assert.Equal(target.Id, app.Vm.SelectedSubscriber?.Id);
        Assert.Equal(houseId, app.Vm.SelectedHouse?.Id);
        Assert.Equal(SearchMode.Address, app.Vm.SearchMode);
    }
}
