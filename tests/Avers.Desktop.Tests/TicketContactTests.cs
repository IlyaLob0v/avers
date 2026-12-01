using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avers.Domain;

namespace Avers.Desktop.Tests;

public class TicketContactTests
{
    [AvaloniaFact]
    public async Task TicketCard_CorrectsCallerPhoneAndAddress_AndSavesThem()
    {
        using var app = new DesktopApp();
        var screen = app.Vm.TicketsScreen;
        var id = screen.SelectedTicket!.Id;
        app.Go(AppModule.Ticket);
        var phone = app.Window.GetVisualDescendants().OfType<TextBox>()
            .Single(box => box.IsEffectivelyVisible && box.Text == screen.SelectedTicket.Phone);
        Assert.False(phone.IsReadOnly);
        phone.Text = "8-900-555-44-33";
        var apartment = app.Window.GetVisualDescendants().OfType<TextBox>()
            .Single(box => box.IsEffectivelyVisible && AutomationProperties.GetName(box) == "Квартира заявки");
        apartment.Text = "777";
        await screen.SaveTicketCommand.ExecuteAsync(null);

        var saved = screen.Tickets.Single(ticket => ticket.Id == id);
        Assert.Equal(("8-900-555-44-33", "777"), (saved.Phone, saved.Apartment));
        Assert.Null(saved.SubscriberId);
    }
}
