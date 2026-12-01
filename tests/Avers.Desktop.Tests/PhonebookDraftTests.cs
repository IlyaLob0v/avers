using Avalonia.Headless.XUnit;
using Avers.Domain;

namespace Avers.Desktop.Tests;

public class PhonebookDraftTests
{
    [AvaloniaFact]
    public void MaterialDraft_DoesNotChangeSharedList()
    {
        using var app = new DesktopApp("engineer");
        app.Go(AppModule.Phonebook);
        var material = app.Vm.Materials[0];
        var original = material.Name;
        app.Vm.PhonebookScreen.SelectedMaterial = material;
        app.Vm.PhonebookScreen.EditMaterial!.Name = "Черновик материала";
        Assert.Equal(original, material.Name);
    }

    [AvaloniaFact]
    public void OrganizationAndMechanicDrafts_DoNotChangeSharedLists()
    {
        using var app = new DesktopApp("engineer");
        app.Go(AppModule.Phonebook);
        var screen = app.Vm.PhonebookScreen;
        var organization = screen.Organizations[0];
        var name = organization.Name;
        screen.SelectedOrganization = organization;
        screen.EditOrganization!.Name = "Черновик организации";
        Assert.Equal(name, organization.Name);
        screen.EditOrganization.Name = name;
        var mechanic = app.Vm.Mechanics[0];
        var phone = mechanic.Phone;
        screen.SelectedMechanic = mechanic;
        screen.EditMechanic!.Phone = "123";
        Assert.Equal(phone, mechanic.Phone);
    }

    [AvaloniaFact]
    public void HouseDraft_DoesNotChangeSharedHouse()
    {
        using var app = new DesktopApp("engineer");
        app.Go(AppModule.Phonebook);
        var house = app.Vm.SelectedHouse!;
        var original = house.Number;
        app.Vm.PhonebookScreen.EditHouse!.Number = "999";
        Assert.Equal(original, house.Number);
    }

    [AvaloniaFact]
    public async Task ChangedDictionary_TransitionRequiresDecision_AndDiscardRestoresEditor()
    {
        using var app = new DesktopApp("engineer");
        app.Go(AppModule.Phonebook);
        var screen = app.Vm.PhonebookScreen;
        var material = app.Vm.Materials[0];
        var original = material.Name;
        screen.SelectedMaterial = material;
        screen.EditMaterial!.Name = "Не сохранять";
        app.Go(AppModule.Desktop);
        Assert.True(app.Vm.HasPendingEditTransition);
        Assert.Equal(AppModule.Phonebook, app.Vm.Module);
        await app.Vm.DiscardEditsAndContinueCommand.ExecuteAsync(null);
        Assert.Equal(AppModule.Desktop, app.Vm.Module);
        Assert.Equal(original, material.Name);
        Assert.Equal(original, screen.EditMaterial!.Name);
    }

    [AvaloniaFact]
    public async Task NewHouseDraft_ChangingStreetWaitsForDecision()
    {
        using var app = new DesktopApp("engineer");
        app.Go(AppModule.Phonebook);
        var oldStreet = app.Vm.SelectedStreet;
        var nextStreet = app.Vm.Streets.First(s => s.Id != oldStreet!.Id);
        app.Vm.PhonebookScreen.NewHouseCommand.Execute(null);
        app.Vm.PhonebookScreen.EditHouse!.Number = "999";
        app.Vm.SelectedStreet = nextStreet;
        Assert.Same(oldStreet, app.Vm.SelectedStreet);
        Assert.True(app.Vm.HasPendingEditTransition);
        await app.Vm.DiscardEditsAndContinueCommand.ExecuteAsync(null);
        Assert.Same(nextStreet, app.Vm.SelectedStreet);
        Assert.NotEqual("999", app.Vm.PhonebookScreen.EditHouse?.Number);
    }

    [AvaloniaFact]
    public async Task SavingMaterial_DoesNotEraseAnotherEditorDraft()
    {
        using var app = new DesktopApp("engineer");
        app.Go(AppModule.Phonebook);
        var screen = app.Vm.PhonebookScreen;
        screen.SelectedOrganization = screen.Organizations[0];
        screen.SelectedMaterial = app.Vm.Materials[0];
        screen.EditOrganization!.Phones = "Несохранённый телефон";
        screen.EditMaterial!.Unit = "компл";
        await screen.SaveMaterialCommand.ExecuteAsync(null);
        Assert.Equal("Несохранённый телефон", screen.EditOrganization!.Phones);
        Assert.False(app.Vm.HasPendingEditTransition);
        Assert.Equal("компл", screen.EditMaterial!.Unit);
        app.Go(AppModule.Desktop);
        Assert.True(app.Vm.HasPendingEditTransition);
    }
}
