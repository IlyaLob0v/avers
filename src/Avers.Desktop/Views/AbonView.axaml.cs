using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avers.Desktop.Data;
using Avers.Desktop.ViewModels;

namespace Avers.Desktop.Views;

public partial class AbonView : UserControl
{
    public AbonView()
    {
        InitializeComponent();
        Loaded += (_, _) => FocusSearch();
        SubscriberSearch.PropertyChanged += OnSearchVisibilityChanged;
        AddressFields.PropertyChanged += OnSearchVisibilityChanged;
        SubscriberSearch.AddHandler(Button.ClickEvent, (_, e) =>
        {
            if (e.Source is RadioButton) FocusSearch();
        });
        KeyDown += (_, e) =>
        {
            if (e.Handled || e.Key != Key.F || e.KeyModifiers != KeyModifiers.Control ||
                DataContext is not MainViewModel vm) return;
            if (vm.HasSelectedSubscriber) vm.ShowSubscriberSearchCommand.Execute(null);
            else FocusSearch();
            e.Handled = true;
        };
    }

    private void OnSearchVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) FocusSearch();
    }

    private void FocusSearch()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsLoaded || !SubscriberSearch.IsEffectivelyVisible) return;
            if (AddressFields.IsVisible) SearchStreet.Focus();
            else if (SearchText.Focus()) SearchText.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.Handled || sender is not Control search || DataContext is not MainViewModel vm) return;
        if (search.GetVisualDescendants().OfType<AutoCompleteBox>().Any(box => box.IsDropDownOpen)) return;
        if (!vm.FindCommand.CanExecute(null)) return;
        vm.FindCommand.Execute(null);
        e.Handled = true;
    }

    private void OnSubscriberDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || e.Source is not Control source) return;
        var row = source as DataGridRow ?? source.FindAncestorOfType<DataGridRow>();
        if (row?.DataContext is not SubscriberMatch match || !vm.OpenSearchMatchCommand.CanExecute(match)) return;
        vm.OpenSearchMatchCommand.Execute(match);
        e.Handled = true;
    }
}
