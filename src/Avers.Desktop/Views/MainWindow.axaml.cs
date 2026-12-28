using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avers.Desktop.ViewModels;
using Avers.Domain;

namespace Avers.Desktop.Views;

public partial class MainWindow : Window
{
    private readonly Dictionary<AppModule, Control> _pages = [];
    private MainViewModel? _shell;
    private Control? _current;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => BindShell(DataContext as MainViewModel);
        Closed += (_, _) => BindShell(null);
        Closing += OnClosing;
    }

    private void BindShell(MainViewModel? shell)
    {
        if (_shell is not null) _shell.PropertyChanged -= ShellChanged;
        _shell = shell;
        if (shell is not null) shell.PropertyChanged += ShellChanged;
        ClearPages();
        ShowModule();
    }

    private void ClearPages()
    {
        _current = null;
        _pages.Clear();
        ModulePages.Children.Clear();
    }

    private void ShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.Module)) ShowModule();
        if (e.PropertyName != nameof(MainViewModel.User)) return;
        ClearPages();
        // При входе начальный модуль роли выбирается сразу после установки User.
        if (_shell?.User is not null) Dispatcher.UIThread.Post(ShowModule, DispatcherPriority.Loaded);
    }

    private void ShowModule()
    {
        if (_shell is not { User: not null } vm) return;
        if (!_pages.TryGetValue(vm.Module, out var page))
        {
            page = vm.Module switch
            {
                AppModule.Desktop => new DesktopView(),
                AppModule.Abon => new AbonView(),
                AppModule.Disp => new DispView { DataContext = vm.TicketsScreen },
                AppModule.Ticket => new TicketView { DataContext = vm.TicketsScreen },
                AppModule.Anten => new AntenView(),
                AppModule.AntenInfo => new AntenInfoView(),
                AppModule.Scheme => new SchemeView { DataContext = vm.SchemeScreen },
                AppModule.Subscriber => new SubscriberView(),
                AppModule.PrDubl => new PrDublView { DataContext = vm.ReceiptsScreen },
                AppModule.Contract => new ContractView { DataContext = vm.ContractsScreen },
                AppModule.Print => new PrintView(),
                AppModule.Ppr => new PprView { DataContext = vm.PprScreen },
                AppModule.Legal => new LegalView { DataContext = vm.LegalScreen },
                AppModule.Claim => new ClaimView { DataContext = vm.LegalScreen },
                AppModule.Reports => new ReportsView { DataContext = vm.ReportsScreen },
                AppModule.Finance => new FinanceView { DataContext = vm.FinanceScreen },
                AppModule.Phonebook => new PhonebookView { DataContext = vm.PhonebookScreen },
                AppModule.Domofo => new DomofoView { DataContext = vm.IntercomScreen },
                AppModule.Reader => new ReaderView(),
                AppModule.Access => new AccessView { DataContext = vm.AccessScreen },
                AppModule.ChangeLog => new ChangeLogView { DataContext = vm.ChangeLogScreen },
                _ => throw new InvalidOperationException($"Неизвестный модуль {vm.Module}")
            };
            _pages.Add(vm.Module, page);
            ModulePages.Children.Add(page);
        }
        if (_current == page) return;
        if (_current is not null) _current.IsVisible = false;
        page.IsVisible = true;
        _current = page;
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (DataContext is MainViewModel vm && (vm.IsSaving || !vm.TryLeaveEdits(() => { Close(); return Task.CompletedTask; })))
            e.Cancel = true;
    }

    private void OnAboutClick(object? sender, RoutedEventArgs e) => new AboutWindow { DataContext = DataContext }.ShowDialog(this);
}
