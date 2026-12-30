using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avers.Desktop.ViewModels;
using Avers.Domain;

namespace Avers.Desktop.Views;

public partial class DispView : UserControl
{
    public DispView()
    {
        InitializeComponent();
        KeyDown += (_, e) =>
        {
            if (e.Handled || e.Key != Key.F || e.KeyModifiers != KeyModifiers.Control ||
                !JournalSearch.IsEffectivelyVisible || !JournalSearch.Focus()) return;
            JournalSearch.SelectAll();
            JournalSearch.BringIntoView();
            e.Handled = true;
        };
        // Оставляем место для заголовков и как минимум двух строк журнала.
        SizeChanged += (_, e) =>
        {
            var available = Math.Max(160, e.NewSize.Height - 150);
            NewTicketPanel.MaxHeight = Math.Min(400, available);
            JournalFilters.MaxHeight = available - 36; // Панель команд журнала.
        };
        RepeatStatus.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty && !string.IsNullOrEmpty(RepeatStatus.Text))
                Dispatcher.UIThread.Post(() =>
                {
                    if (RepeatStatus.IsEffectivelyVisible && !string.IsNullOrEmpty(RepeatStatus.Text))
                        RepeatStatus.BringIntoView(new Rect(0, 0, 1, RepeatStatus.Bounds.Height + 40));
                }, DispatcherPriority.Loaded);
        };
        NewTicketPanel.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && NewTicketPanel.IsVisible)
                NewTicketFields.ScrollToHome();
        };
    }

    private void OnJobSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedItem: string job } box || DataContext is not TicketsViewModel vm) return;
        var text = vm.NewTicketFault.TrimEnd();
        if (!text.EndsWith(job, StringComparison.OrdinalIgnoreCase))
            vm.NewTicketFault = text.Length == 0 ? job : text + ("!?.:".Contains(text[^1]) ? " " : ". ") + job;
        box.SelectedIndex = -1;
        NewTicketFault.Focus();
        NewTicketFault.CaretIndex = vm.NewTicketFault.Length;
    }

    private void OnChannelSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { SelectedItem: string name } box || DataContext is not TicketsViewModel vm) return;
        var names = vm.Channels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        vm.Channels = string.Join(", ", names.Append(name).Distinct(StringComparer.OrdinalIgnoreCase));
        box.SelectedIndex = -1;
    }

    private void OnTicketDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not TicketsViewModel screen || e.Source is not Control source) return;
        var row = source as DataGridRow ?? source.FindAncestorOfType<DataGridRow>();
        if (row?.DataContext is not WorkTicket ticket) return;
        screen.JournalSelectedTicket = ticket;
        screen.OpenTicketCommand.Execute(null);
        e.Handled = true;
    }
}
