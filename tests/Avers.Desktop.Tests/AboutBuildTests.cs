using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avers.Desktop.Data;
using Avers.Desktop.Views;

namespace Avers.Desktop.Tests;

public class AboutBuildTests
{
    [AvaloniaTheory]
    [InlineData("same", "Сборки совпадают")]
    [InlineData("other", "Сборки различаются")]
    [InlineData("old", "Сравнение недоступно")]
    [InlineData("broken", "Не удалось проверить")]
    [InlineData("missing", "Не хватает сведений")]
    [InlineData("invalid", "Сравнение недоступно")]
    [InlineData("offline", "Не удалось проверить")]
    public async Task About_ReportsBuildOnlyOnDemand(string scenario, string message)
    {
        var clientBuild = typeof(AboutWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        var version = clientBuild.Split('+')[0];
        var handler = new BuildHandler(scenario, clientBuild);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var vm = App.CreateMainViewModel(new ServerStore(client));
        var window = new AboutWindow { DataContext = vm };
        Assert.Equal(0, handler.Calls);
        window.Show();
        try
        {
            var server = window.FindControl<TextBlock>("ServerBuildText")!;
            var status = window.FindControl<TextBlock>("BuildStatus")!;
            for (var i = 0; i < 100 && server.Text!.StartsWith("Проверяем"); i++)
                await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.Equal(1, handler.Calls);
            Assert.Contains(version, window.FindControl<TextBlock>("VersionText")!.Text);
            Assert.DoesNotContain("raw-error", server.Text);
            if (!clientBuild.Contains('+') && scenario is "same" or "other")
                message = "Не хватает сведений";
            Assert.Contains(message, server.Text + " " + status.Text);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ClosingAbout_CancelsPendingBuildRequest()
    {
        var handler = new BuildHandler("delayed", "");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var window = new AboutWindow { DataContext = App.CreateMainViewModel(new ServerStore(client)) };
        window.Show();
        Assert.Equal(1, handler.Calls);
        window.Close();
        await handler.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    private sealed class BuildHandler(string scenario, string clientBuild) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal("/api/desktop/build", request.RequestUri!.AbsolutePath);
            if (scenario == "offline") throw new HttpRequestException("raw-error");
            if (scenario == "delayed")
            {
                var responseTask = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                ct.Register(() =>
                {
                    responseTask.TrySetCanceled(ct);
                    Cancelled.TrySetResult();
                });
                return responseTask.Task;
            }
            var build = scenario switch
            {
                "other" => clientBuild.Contains('+')
                    ? clientBuild[..^1] + (clientBuild[^1] == '0' ? '1' : '0')
                    : clientBuild + "+" + new string('0', 40),
                "missing" => clientBuild.Split('+')[0],
                "invalid" => "raw-error",
                _ => clientBuild
            };
            var response = new HttpResponseMessage(scenario == "old" ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = scenario == "broken" ? new StringContent("<html>raw-error</html>") : JsonContent.Create(build)
            };
            return Task.FromResult(response);
        }
    }
}
