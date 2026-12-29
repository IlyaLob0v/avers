using System.Reflection;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avers.Desktop.Data;
using Avers.Desktop.ViewModels;

namespace Avers.Desktop.Views;

public partial class AboutWindow : Window
{
    private readonly string _client;
    private readonly CancellationTokenSource _closed = new();

    public AboutWindow()
    {
        InitializeComponent();
        var assembly = typeof(AboutWindow).Assembly;
        _client = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString(3) ?? "";
        VersionText.Text = $"Версия клиента {ShortBuild(_client)}";
        Opened += CheckServerBuild;
        Closed += (_, _) => { _closed.Cancel(); _closed.Dispose(); };
    }

    private static string ShortBuild(string value)
    {
        var parts = value.Split('+', 2);
        return parts.Length == 1 ? value : $"{parts[0]} · сборка {parts[1][..Math.Min(7, parts[1].Length)]}";
    }

    private async void CheckServerBuild(object? sender, EventArgs e)
    {
        if (DataContext is not MainViewModel { IsShared: true } vm) return;
        var closed = _closed.Token;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closed);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var server = await vm.Store.GetServerBuildAsync(timeout.Token);
            if (closed.IsCancellationRequested) return;
            if (server is null || !Regex.IsMatch(server, @"\A[0-9][0-9A-Za-z.-]{0,63}(\+[a-fA-F0-9]{40})?\z"))
            {
                ServerBuildText.Text = "Сервер не сообщил сборку. Сравнение недоступно.";
                return;
            }
            ServerBuildText.Text = $"Версия сервера {ShortBuild(server)}";
            BuildStatus.Text = !server.Contains('+') || !_client.Contains('+')
                ? "Не хватает сведений для сравнения сборок."
                : string.Equals(_client, server, StringComparison.OrdinalIgnoreCase)
                    ? "Сборки совпадают."
                    : "Сборки различаются. Сообщите администратору.";
        }
        catch (Exception error) when (error is StoreException or OperationCanceledException)
        {
            if (!closed.IsCancellationRequested)
                ServerBuildText.Text = "Не удалось проверить сервер. Откройте это окно позже.";
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
