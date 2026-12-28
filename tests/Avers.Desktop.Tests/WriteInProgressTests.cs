using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avers.Data;
using Avers.Desktop.Data;
using Avers.Desktop.Views;
using Avers.Domain;

namespace Avers.Desktop.Tests;

public class WriteInProgressTests
{
    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task DelayedWrite_BlocksEditingNavigationAndClosingUntilSaved(int scenario)
    {
        var material = scenario == 1;
        var payment = scenario == 2;
        var invalidPhone = scenario == 3;
        await using var server = new ServerModeTests.SharedServer();
        var subscriberId = server.WithDb(db => db.Subscribers.Single(s => s.Account == DemoSeeder.StartAccount).Id);
        var path = material ? "/api/materials" : $"/api/subscribers/{subscriberId}/{(payment ? "payments" : "contract")}";
        using var delay = new ServerModeTests.ResponseDelayHandler(server.Server.CreateHandler(), path);
        using var client = new HttpClient(delay) { BaseAddress = new Uri("http://localhost/") };
        var vm = App.CreateMainViewModel(new ServerStore(client));
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 840 };
        window.Show();
        vm.LoginName = "admin";
        vm.Password = "avers";
        await vm.LoginCommand.ExecuteAsync(null);
        if (material)
        {
            vm.GoCommand.Execute(AppModule.Phonebook);
            vm.PhonebookScreen.NewMaterialCommand.Execute(null);
        }
        else
        {
            vm.SearchMode = SearchMode.Account;
            vm.FindQuery = DemoSeeder.StartAccount;
            await vm.FindCommand.ExecuteAsync(null);
            vm.GoCommand.Execute(AppModule.Subscriber);
        }
        Pump();
        var field = window.GetVisualDescendants().OfType<TextBox>().Single(input => input.IsEffectivelyVisible
            && (material ? input.PlaceholderText == "Наименование" : payment ? input.PlaceholderText == vm.ToPayText : input.Name == "SubscriberPhone"));
        var savedValue = material ? "Материал для проверки сохранения" : payment ? "95"
            : invalidPhone ? new string('1', 41) : "+7 900 000-00-01";
        var paymentYear = vm.SelectedCardPayment?.Payment.Year;
        var paymentMonth = vm.SelectedCardPayment?.Payment.Month;
        field.Text = savedValue;
        field.Focus();
        Pump();
        var logout = window.GetVisualDescendants().OfType<Button>()
            .Single(button => button.IsEffectivelyVisible && button.Content as string == "Выйти");
        delay.PauseNext();
        var save = material ? vm.PhonebookScreen.SaveMaterialCommand.ExecuteAsync(null)
            : payment ? vm.RecordPaymentCommand.ExecuteAsync(null) : vm.SaveCardCommand.ExecuteAsync(null);
        try
        {
            await delay.ResponseReady.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            Pump();
            Assert.False(field.IsEffectivelyEnabled);
            Assert.False(logout.IsEffectivelyEnabled);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == "Сохранение данных…");
            window.KeyTextInput("Несохранённое изменение");
            Pump();
            Assert.Equal(savedValue, field.Text);
            window.Close();
            Pump();
            Assert.True(window.IsVisible);
            Assert.False(vm.HasPendingEditTransition);
            delay.Release();
            await save;
            Pump();
            Assert.True(field.IsEffectivelyEnabled);
            Assert.True(logout.IsEffectivelyEnabled);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == "Сохранение данных…");
            if (invalidPhone)
            {
                Assert.Equal(savedValue, field.Text);
                Assert.Contains("Телефон", vm.Status);
                Assert.NotEqual(savedValue, vm.SelectedSubscriber?.Phone);
            }
            else if (payment)
                Assert.Contains(vm.SelectedSubscriber!.Payments, paid => paid.Year == paymentYear && paid.Month == paymentMonth && paid.Amount == 95m);
            else
                Assert.Equal(savedValue, material ? vm.PhonebookScreen.EditMaterial?.Name : vm.SelectedSubscriber?.Phone);
        }
        finally
        {
            delay.Release();
            await save;
            vm.StayWithEditsCommand.Execute(null);
            window.Close();
            if (vm.HasPendingEditTransition) await vm.DiscardEditsAndContinueCommand.ExecuteAsync(null);
            Pump();
        }
    }

    private static void Pump()
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }
}
