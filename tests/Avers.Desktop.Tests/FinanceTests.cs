using System.Net;
using System.Net.Http.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avers.Contracts;
using Avers.Data.Finance;
using Avers.Desktop.Data;
using Avers.Desktop.ViewModels;
using Avers.Desktop.Views;
using Avers.Domain;
using ClosedXML.Excel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Avers.Desktop.Tests;

public sealed class FinanceTests
{
    private static void GrantFinance(ServerModeTests.SharedServer server)
    {
        int id = server.WithDb(db =>
        {
            var user = db.Users.Single(u => u.Login == "engineer");
            user.Role = UserRole.ChiefAccountant;
            db.SaveChanges();
            return user.Id;
        });
        server.Services.GetRequiredService<IConfiguration>()[$"Avers:Finance:Users:{id}:0"] = "Тест";
    }

    [AvaloniaFact]
    public async Task ReleasedPackage_FailedOrInterruptedReplacementKeepsOldFile()
    {
        await using var server = new ServerModeTests.SharedServer();
        GrantFinance(server);
        using var client = server.CreateClient();
        var store = new ServerStore(client);
        var vm = new MainViewModel(store) { LoginName = "engineer", Password = "avers" };
        await vm.LoginCommand.ExecuteAsync(null);
        Assert.Null(vm.LoginError);
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet("01");
        sheet.Cell(1, 1).InsertData(new[]
        {
            new[] { "ACCOUNT", "LS", "PERIOD", "DATE_PAY", "SUMMA_AN", "SUM_P_AN", "SUMMA_DMF", "SUM_P_DMF", "KVIT_ID", "TYPE_PL" },
            new[] { "0001", "001", "0826", "01.09.2026", "150.00", "0", "0", "0", "09", "Касса" }
        });
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        stream.Position = 0;
        var month = await store.PreviewFinanceAsync(await store.FinancePeriodAsync("Тест", 2026, 9), stream);
        var id = month.Id!.Value;
        var control = new MonthControl(2026, 9, 1, 150m, "Сводка № 9", string.Join(",", Enumerable.Range(2, 29)));
        await store.DecideFinanceAsync(id, "accept", new FinanceCommand(1, Guid.NewGuid(), "", Control: control));
        await store.DecideFinanceAsync(id, "close", new FinanceCommand(2, Guid.NewGuid(), ""));
        var released = await store.DecideFinanceAsync(id, "release", new FinanceCommand(3, Guid.NewGuid(), ""));
        var bytes = await store.DownloadFinanceAsync(id);
        var dir = Directory.CreateTempSubdirectory("avers-export-");
        try
        {
            var path = Path.Combine(dir.FullName, "oek.json");
            await File.WriteAllTextAsync(path, "предыдущий пакет");
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(() =>
                FinancePackageFile.SaveAsync(path, bytes[..^1], released, () => true));
            await Assert.ThrowsAsync<IOException>(() =>
                FinancePackageFile.SaveAsync(path, bytes, released with { Id = Guid.NewGuid() }, () => true));
            var checks = 0;
            Assert.False(await FinancePackageFile.SaveAsync(path, bytes, released, () => ++checks == 1));
            if (OperatingSystem.IsWindows())
            {
                using var locked = File.OpenRead(path);
                await Assert.ThrowsAnyAsync<IOException>(() =>
                    FinancePackageFile.SaveAsync(path, bytes, released, () => true));
            }
            Assert.Equal("предыдущий пакет", await File.ReadAllTextAsync(path));
            Assert.Single(dir.GetFiles());
            Assert.True(await FinancePackageFile.SaveAsync(path, bytes, released, () => true));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            var retry = await store.DownloadFinanceAsync(id);
            Assert.Equal(bytes, retry);
            var copy = Path.Combine(dir.FullName, "copy.json");
            Assert.True(await FinancePackageFile.SaveAsync(copy, retry, released, () => true));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(copy));
        }
        finally { dir.Delete(true); }
    }

    [AvaloniaFact]
    public async Task ServerSession_BankPreviewAndLogout()
    {
        await using var server = new ServerModeTests.SharedServer();
        GrantFinance(server);
        using var client = server.CreateClient();
        var store = new ServerStore(client);
        var vm = new MainViewModel(store) { LoginName = "engineer", Password = "avers" };
        await vm.LoginCommand.ExecuteAsync(null);
        Assert.Null(vm.LoginError);
        var screen = vm.FinanceScreen;
        if (screen.OpenCommand.ExecutionTask != null) await screen.OpenCommand.ExecutionTask;
        Assert.Equal("Тест", screen.Organization);
        Assert.Equal("Empty", screen.Period?.Status);
        await screen.CheckQuarterCommand.ExecuteAsync(null);
        Assert.Equal(3, screen.QuarterRows.Count);
        Assert.Contains("0 из 3", screen.QuarterSummary);
        screen.Tab = 4;
        screen.Bank = new SberRegister("001", new DateOnly(2026, 9, 30), 1720m, 1678.03m, 41.97m, []);
        screen.StatementCredit = "1678,02";
        Assert.Contains("Расхождение", screen.BankSummary);
        screen.StatementCredit = "1678,03";
        Assert.Contains("совпадает", screen.BankSummary);
        Assert.Contains("не проверены", screen.BankSummary);
        screen.StatementCredit = "";
        screen.RecipientAccount = "40702810000000000001";
        screen.MatchedCredit = new BankCredit(new DateOnly(2026, 10, 1), 1678.03m);
        Assert.Contains("01.10.2026", screen.BankSummary);
        Assert.Contains("не указан в выписке", screen.BankSummary);
        Assert.Contains("не указано в выписке", screen.BankSummary);
        screen.RecipientAccount = "";
        Assert.Null(screen.MatchedCredit);
        Assert.DoesNotContain("Плательщик", screen.BankSummary);
        vm.LogoutCommand.Execute(null);
        Assert.Empty(screen.QuarterRows);
        Assert.Null(screen.Bank);
        Assert.Empty(screen.StatementCredit);
        Assert.Null(screen.Period);
    }

    [Fact]
    public void NoFinancialPrivilegesForOtherRoles()
    {
        var entry = NavCatalog.Owner(AppModule.Finance)!;
        foreach (var role in Enum.GetValues<UserRole>())
            Assert.Equal(role is UserRole.Accountant or UserRole.ChiefAccountant, NavCatalog.IsAvailable(role, entry));
    }

    [AvaloniaTheory]
    [InlineData(UserRole.Accountant)]
    [InlineData(UserRole.ChiefAccountant)]
    public async Task ReconcileMonthAndAcceptWithReason(UserRole role)
    {
        var server = new FinanceHandler(role);
        using var client = new HttpClient(server) { BaseAddress = new Uri("https://test.invalid/") };
        var vm = new MainViewModel(new ServerStore(client)) { LoginName = "finance" };
        var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1000, Height = 680 };
        window.Show();
        try
        {
            await vm.LoginCommand.ExecuteAsync(null);
            var view = vm.FinanceScreen;
            if (view.OpenCommand.ExecutionTask != null) await view.OpenCommand.ExecutionTask;
            Assert.Equal(AppModule.Finance, vm.Module);
            Assert.Equal("Бухгалтерия", Assert.Single(vm.NavigationGroups).Title);
            Assert.Equal(AppModule.Finance, Assert.Single(vm.Navigation).Module);
            Assert.DoesNotContain(vm.AccessScreen.RoleOptions, o => o.Role == role);
            Pump();
            Assert.True(window.GetVisualDescendants().OfType<FinanceView>().Single().IsEffectivelyVisible);
            window.Height = 540;
            view.Tab = 5;
            await view.CheckQuarterCommand.ExecuteAsync(null);
            Pump();
            Assert.False(view.ShowMonthlySummary);
            Assert.Contains("Реализация ОЭК", view.QuarterSummary);
            var quarterGrid = window.GetVisualDescendants().OfType<DataGrid>().Single(g => ReferenceEquals(g.ItemsSource, view.QuarterRows));
            Assert.True(quarterGrid.IsEffectivelyVisible && quarterGrid.Bounds.Height >= 110);
            view.Tab = 4;
            Pump();
            var statement = window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == view.CheckStatementCommand);
            Assert.True(statement.IsEffectivelyVisible);
            Assert.False(statement.IsEnabled);
            view.Bank = new SberRegister("001", new DateOnly(2026, 9, 30), 1720m, 1678.03m, 41.97m, []);
            view.RecipientAccount = "40702810000000000001";
            view.MatchedCredit = new BankCredit(new DateOnly(2026, 10, 1), 1678.03m, "Тестовый банк", new string('Я', 600));
            Pump();
            var bankGrid = window.GetVisualDescendants().OfType<DataGrid>().Single(g => ReferenceEquals(g.ItemsSource, view.Bank.Transfers));
            Assert.True(bankGrid.IsEffectivelyVisible && bankGrid.Bounds.Height >= 60, $"Высота списка: {bankGrid.Bounds.Height}");
            var summary = window.GetVisualDescendants().OfType<SelectableTextBlock>().Single(t => t.Text == view.BankSummary);
            Assert.Contains("Тестовый банк", summary.Text);
            Assert.Contains("Назначение платежа", summary.Text);
            view.StatementCredit = "1678,03";
            Assert.DoesNotContain("Тестовый банк", view.BankSummary);
            view.Tab = 0;
            window.Height = 680;
            Pump();
            Assert.True(view.ShowMonthlySummary);
            Assert.Equal(155.50m, Assert.Single(view.Groups).Total);
            Assert.Equal(2, view.Details.Count);
            view.Grouping = 1;
            Assert.Equal(2, view.Groups.Count);
            view.SelectedGroup = view.Groups.Single(g => g.Title == "Касса");
            view.ShowRowsCommand.Execute(null);
            Pump();
            Assert.Equal("001", Assert.Single(view.Details).Ls);
            view.ClearGroupCommand.Execute(null);
            view.Filter = 1;
            Assert.Equal("0002", Assert.Single(view.Details).Account);
            view.Filter = 2;
            Assert.Equal("0002", Assert.Single(view.Details).Account);
            view.Filter = 3;
            Assert.Equal("0002", Assert.Single(view.Details).Account);
            view.Filter = 5;
            Assert.Equal(50m, Assert.Single(view.Details).Total);
            view.Tab = 2;
            Pump();
            Assert.True(view.CanAccept);
            view.DecideCommand.Execute("issue");
            view.Reason = "Проверить строку";
            view.Assignee = "Бухгалтер";
            view.DueDate = "31.02.2026";
            await view.ConfirmCommand.ExecuteAsync(null);
            Assert.Contains("срок", view.Message);
            view.CancelCommand.Execute(null);
            view.DecideCommand.Execute("accept");
            await view.ConfirmCommand.ExecuteAsync(null);
            Assert.Contains("основание", view.Message);
            Assert.Equal(0, server.Accepted);
            view.Reason = "Обнаруженные различия проверены";
            view.CompareAgent = true;
            view.Reported = "155,51";
            view.Basis = "Тестовый отчёт";
            await view.ConfirmCommand.ExecuteAsync(null);
            Assert.Equal(3, view.Tab);
            Assert.Contains("Расхождение", view.Message);
            Assert.Equal(0, server.Accepted);
            view.Reported = "155,50";
            Assert.Contains("совпадают", view.AgentSummary);
            await view.ConfirmCommand.ExecuteAsync(null);
            Assert.Equal(0, server.Accepted);
            Assert.True(view.NeedsControl);
            Assert.Contains("документа сверки", view.Message);
            view.ControlDocument = "Сводка № 12";
            view.ControlCount = "2";
            view.ControlTotal = "155,50";
            view.EmptyDays = string.Join(",", MonthControl.MissingDays(view.Period!.Year, view.Period.Month, view.Period.Rows));
            await view.ConfirmCommand.ExecuteAsync(null);
            Assert.Equal(1, server.Accepted);
            Assert.False(view.CanAccept);
            Assert.Equal(role == UserRole.ChiefAccountant, view.CanRelease);
            Assert.Equal(role == UserRole.ChiefAccountant, view.CanClose);
            view.SelectedEvent = Assert.Single(view.History);
            await view.ViewSnapshotCommand.ExecuteAsync(null);
            Assert.True(view.Archive);
            Assert.False(view.CanRelease || view.CanUpload || view.CanClose || view.CanAccept);
            vm.LogoutCommand.Execute(null);
            Assert.Null(view.Period);
            Assert.Empty(view.Details);
            Assert.Empty(view.History);
        }
        finally { window.Close(); }
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class FinanceHandler(UserRole role) : HttpMessageHandler
    {
        private readonly Guid _id = Guid.NewGuid();
        public int Accepted { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var today = DateOnly.FromDateTime(DateTime.Today);
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/finance/snapshots/{_id}/accept")
            {
                var command = await request.Content!.ReadFromJsonAsync<FinanceCommand>(ct);
                Assert.Equal(1, command!.Revision);
                Assert.NotEqual(Guid.Empty, command.RequestId);
                Assert.False(string.IsNullOrEmpty(command.Reason));
                Assert.Equal(155.50m, command.Control!.Total);
                Assert.Equal(2, command.Control.Count);
                Accepted++;
            }
            object result = path switch
            {
                "/api/auth/login" => new { accessToken = "test" },
                "/api/auth/me" => new CurrentUserDto(10, "finance", "Тест", role.ToString(), RoleCatalog.Title(role), "", false, false),
                "/api/finance/organizations" => new[] { "Аверс" },
                _ when path.StartsWith("/api/finance/quarters/") =>
                    Enumerable.Range((today.Month - 1) / 3 * 3 + 1, 3)
                        .Select(m => new QuarterMonth(m, 3, 1, 150, 0, 0, 140, "Закрыт", true)).ToArray(),
                _ when path.StartsWith("/api/finance/snapshots/") || path == $"/api/finance/periods/{today.Year}/{today.Month}" =>
                    new FinancePeriod("Аверс", today.Year, today.Month, 1 + Accepted, _id, Accepted == 0 ? "Review" : "Accepted",
                        false, false, "hash",
                        [
                            new("01", 2, "0001", "001", "0126", today, 150, 0, 0, "A", "Касса"),
                            new("01", 3, "0002", "", "", today, 0, 5, 0.50m, "B", "Банк", PossibleDuplicate: true),
                            new("01", 4, "0003", "003", "0126", today.AddMonths(-1), 50, 0, 0, "C", "Банк")
                        ], [new FinanceEvent(DateTimeOffset.UtcNow, "Тест", "preview", "", _id)]),
                _ => throw new InvalidOperationException(path)
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
        }
    }
}
