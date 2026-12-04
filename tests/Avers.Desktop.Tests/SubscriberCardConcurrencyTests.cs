using Avalonia.Headless.XUnit;
using Avers.Domain;

namespace Avers.Desktop.Tests;

public class SubscriberCardConcurrencyTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleCardKeepsDraftAndShowsOtherEditorsChangesBeforeRetry(bool sameField)
    {
        using var app = new DesktopApp();
        app.Go(AppModule.Subscriber);
        var id = app.Vm.SelectedSubscriber!.Id;
        var phone = app.Vm.EditSubscriberPhone;
        app.Vm.EditSubscriberPhone = "1234567890";
        if (sameField) app.Vm.EditNotes = "Мой текст";
        app.WithDb(db =>
        {
            db.Subscribers.Single(s => s.Id == id).Notes = "Текст коллеги";
            db.SaveChanges();
        });

        await app.Vm.SaveCardCommand.ExecuteAsync(null);

        Assert.Contains("Примечание", app.Vm.Status);
        Assert.Equal("1234567890", app.Vm.EditSubscriberPhone);
        Assert.Equal(sameField ? "Мой текст" : "Текст коллеги", app.Vm.EditNotes);
        app.WithDb(db => Assert.Equal(phone, db.Subscribers.Single(s => s.Id == id).Phone));
        if (sameField) app.Vm.EditNotes = "Согласованный текст";
        await app.Vm.SaveCardCommand.ExecuteAsync(null);
        app.WithDb(db =>
        {
            var saved = db.Subscribers.Single(s => s.Id == id);
            Assert.Equal(sameField ? "Согласованный текст" : "Текст коллеги", saved.Notes);
            Assert.Equal("1234567890", saved.Phone);
        });
    }
}
