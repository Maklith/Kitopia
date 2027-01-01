using System.Net;
using System.Web;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.ViewModel.Pages;
using Kitopia.Feature.Localization;

namespace KitopiaTest.Services;

[TestClass]
[DoNotParallelize]
public sealed class MarketPageTests
{
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request);
    }

    private static HttpResponseMessage Page() => new()
    {
        Content = new StringContent("""
            {"flag":true,"data":{"items":[{"nameSign":"market-fixture","name":"item"}],"totalCount":25,"totalPages":3}}
            """)
    };

    [TestMethod]
    public Task Search_ResetFromLaterPage_SendsOneRequestPerAction() => HeadlessTest.RunAsync(async () =>
    {
        var queries = new List<string>();
        var typed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new Handler(request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            queries.Add($"{query["page"]}:{query["query"]}:{query["platform"]}");
            if (query["query"] == "typed") typed.TrySetResult();
            return Task.FromResult(Page());
        }));
        using var vm = new MarketPageViewModel(new AccountServiceTests.FakeAccountService(), client: client);
        vm.CurrentPage = 2;
        vm.Keyword = "ty";
        vm.Keyword = "typed";
        await typed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.CurrentPage = 2;
        vm.SelectedPlatform = vm.PlatformOptions[2];
        vm.CurrentPage = 2;
        vm.SearchCommand.Execute(null);
        vm.CurrentPage = 2;
        vm.Keyword = "manual";
        vm.SearchCommand.Execute(null);
        vm.CurrentPage = 2;
        vm.SearchAuthorByName("author");
        vm.CurrentPage = 2;
        vm.SearchTag(" tag ");
        // Leave the last automatic search enough time to fire if the explicit search did not consume it.
        await Task.Delay(350);
        CollectionAssert.AreEqual(new[]
        {
            "1::", "2::", "1:typed:", "2:typed:", "1:typed:windows", "2:typed:windows",
            "1:typed:windows", "2:typed:windows", "1:manual:windows", "2:manual:windows",
            "1:@author:windows", "2:@author:windows", "1:tag:windows"
        }, queries);
        Assert.AreEqual(1, vm.CurrentPage);
    });

    [TestMethod]
    [DataRow(0)]
    [DataRow(2)]
    public void Load_NullPluginPageOrScenarioException_ClearsResultsAndResetsPageWithoutRetry(int tab)
    {
        var requests = 0;
        var fail = false;
        using var client = new HttpClient(new Handler(_ =>
        {
            requests++;
            if (!fail) return Task.FromResult(Page());
            if (tab == 2) throw new HttpRequestException("scenario unavailable");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
        }));
        using var vm = new MarketPageViewModel(new AccountServiceTests.FakeAccountService(), client: client);
        vm.SelectedMarketTab = tab;
        Assert.AreEqual(1, tab == 0 ? vm.Plugins.Count : vm.Scenarios.Count);
        Assert.IsTrue(vm.CanNextPage);
        var before = requests;
        fail = true;
        vm.NextPageCommand.Execute(null);
        Assert.AreEqual(before + 1, requests);
        Assert.AreEqual(tab == 0 ? Lang.Get("lang.kitopia.plugin_operation_failed") : "scenario unavailable", vm.LoadError);
        Assert.IsEmpty(vm.Plugins);
        Assert.IsEmpty(vm.Scenarios);
        Assert.IsFalse(vm.IsLoading);
        Assert.IsFalse(vm.HasNoPlugins);
        Assert.IsFalse(vm.HasNoScenarios);
        Assert.AreEqual(0, vm.TotalCount);
        Assert.AreEqual("1 / 1", vm.PageDisplayText);
        Assert.IsFalse(vm.CanPreviousPage || vm.CanNextPage || vm.HasMultiplePages);
        fail = false;
        vm.SearchCommand.Execute(null);
        Assert.IsNull(vm.LoadError);
        Assert.AreEqual(25, vm.TotalCount);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task AccountSwitch_ClearsBothListsAndIgnoresPreviousRequestWhileNewPageLoads(bool lateSuccess) =>
        HeadlessTest.RunAsync(async () =>
        {
            var account = new AccountServiceTests.FakeAccountService { CurrentToken = "old" };
            var next = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requests = new List<string>();
            using var client = new HttpClient(new Handler(request =>
            {
                var page = HttpUtility.ParseQueryString(request.RequestUri!.Query)["page"];
                var token = request.Headers.Authorization?.Parameter;
                requests.Add($"{token}:{page}");
                if (token == "new") return next.Task;
                if (page != "2") return Task.FromResult(Page());
                // Switch sessions before the old handler responds; it deliberately ignores cancellation.
                _ = account.LoginWithTokenAsync("new");
                if (!lateSuccess) throw new HttpRequestException("stale error");
                return Task.FromResult(Page());
            }));
            using var vm = new MarketPageViewModel(account, client: client);
            vm.SelectedMarketTab = 2;
            vm.SelectedMarketTab = 0;
            var previous = vm.Plugins.Single();
            Assert.AreEqual(1, vm.Scenarios.Count);
            vm.NextPageCommand.Execute(null);
            vm.SearchCommand.Execute(null);
            CollectionAssert.AreEqual(new[] { "old:1", "old:1", "old:1", "old:2", "new:1" }, requests);
            Assert.IsEmpty(vm.Plugins);
            Assert.IsEmpty(vm.Scenarios);
            Assert.AreEqual(0, vm.TotalCount);
            Assert.AreEqual("1 / 1", vm.PageDisplayText);
            Assert.IsTrue(vm.IsLoading);
            Assert.IsNull(vm.LoadError);
            Assert.IsFalse(WeakReferenceMessenger.Default.IsRegistered<PluginsReloaded>(previous));
            vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(vm.IsLoading) && !vm.IsLoading) loaded.TrySetResult();
            };
            next.SetResult(new HttpResponseMessage
            {
                Content = new StringContent("""{"flag":true,"data":{"items":[],"totalCount":0,"totalPages":0}}""")
            });
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsNull(vm.LoadError);
            Assert.IsTrue(vm.HasNoPlugins);
        });
}
