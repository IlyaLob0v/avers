using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avers.Data;
using Avers.Domain;

namespace Avers.Desktop.Tests;

public class AddressSuggestionTests
{
    [AvaloniaFact]
    public async Task ChangingSearchMode_ClearsOldRowsAndFocusesInput()
    {
        using var app = new DesktopApp("orlov", selectRecord: false);
        var street = app.Window.GetVisualDescendants().OfType<AutoCompleteBox>().Single(b => b.Name == "SearchStreet");
        Assert.True(street.IsKeyboardFocusWithin);
        var vm = app.Vm;
        vm.FindStreet = DemoSeeder.StartStreet;
        vm.FindHouse = DemoSeeder.StartHouse;
        await vm.FindCommand.ExecuteAsync(null);
        Assert.True(vm.SearchMatches.Count > 1);
        vm.SelectedSearchMatch = vm.SearchMatches[0];
        vm.SetSearchCommand.Execute(SearchMode.Account);
        app.Pump();
        Assert.Empty(vm.SearchMatches);
        Assert.Null(vm.SelectedSearchMatch);
        app.Window.KeyTextInput(DemoSeeder.StartAccount);
        app.Pump();
        Assert.Equal(DemoSeeder.StartAccount, vm.FindQuery);
        await vm.FindCommand.ExecuteAsync(null);
        app.Pump();
        Assert.NotNull(vm.SelectedSubscriber);
        var button = app.Window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Новый поиск") && b.IsEffectivelyVisible);
        button.Focus();
        app.Window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
        app.Window.KeyRelease(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
        app.Pump();
        Assert.Null(vm.SelectedSubscriber);
        app.Window.KeyTextInput("123");
        app.Pump();
        Assert.Equal("123", vm.FindQuery);
    }

    [AvaloniaFact]
    public void TypingStreet_ShowsMatchingSuggestions_WithoutChoosingASubscriber()
    {
        using var app = new DesktopApp("orlov", selectRecord: false);
        var street = app.Window.GetVisualDescendants().OfType<AutoCompleteBox>()
            .SingleOrDefault(box => box.IsEffectivelyVisible && AutomationProperties.GetName(box) == "Улица для поиска абонента");
        Assert.NotNull(street);

        street.Focus();
        app.Window.KeyTextInput("Воло");
        app.Pump();

        Assert.Equal("Воло", app.Vm.FindStreet);
        Assert.True(street.IsDropDownOpen);
        Assert.Contains("Волочаевская", street.ItemsSource!.Cast<string>());
        Assert.Null(app.Vm.SelectedSubscriber);

        app.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        app.Window.KeyRelease(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
        app.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        app.Window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        app.Pump();
        Assert.Equal("Волочаевская", app.Vm.FindStreet);
        Assert.False(street.IsDropDownOpen);
        Assert.Null(app.Vm.SelectedSubscriber);
    }
}
