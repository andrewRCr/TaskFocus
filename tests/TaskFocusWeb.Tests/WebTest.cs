using System.Diagnostics;
using TaskFocusUI.Library.Tests;
using TaskFocusWeb.Tests;
using Xunit.v3;

[assembly: AssemblyFixture(typeof(WebFixture))]
// each running test holds one browser context of a hundred megabytes or more
[assembly: Parallelization(MaxThreads = 3)]

namespace TaskFocusWeb.Tests;

// one web server and one browser for the whole run
public sealed class WebFixture : IAsyncLifetime
{
    private IPlaywright? _playwright;
    internal WebServer Server { get; private set; } = default!;
    internal IBrowser Browser { get; private set; } = default!;

    public async ValueTask InitializeAsync()
    {
        // the first page load on a busy machine can take longer than Playwright's five seconds
        SetDefaultExpectTimeout(30_000);
        Server = await WebServer.Start();
        _playwright = await Playwright.CreateAsync();
        // no other host resolves, so the fonts and styles the page links to elsewhere fail at once and a run needs no network
        Browser = await _playwright.Chromium.LaunchAsync(new() { Args = ["--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1"] });
    }

    public async ValueTask DisposeAsync()
    {
        if (Browser != null) await Browser.CloseAsync();
        _playwright?.Dispose();
        if (Server != null) await Server.DisposeAsync();
    }
}

// a fresh browser context and a fresh API for each test
public abstract class WebTest(WebFixture web, bool phone = false) : IAsyncLifetime
{
    private readonly List<string> _errors = [];
    // what nothing in the app caught; a test fails on these even when the page recovers
    private readonly List<string> _crashes = [];
    private IBrowserContext _context = default!;
    internal WebApi Api { get; } = new();
    // the tab that the helpers below act on
    protected IPage Page { get; set; } = default!;

    public async ValueTask InitializeAsync()
    {
        _context = await web.Browser.NewContextAsync(new()
        {
            BaseURL = web.Server.Address,
            ExtraHTTPHeaders = new Dictionary<string, string> { [WebServer.ApiHeader] = web.Server.Add(Api) },
            ServiceWorkers = ServiceWorkerPolicy.Block,
            Locale = "en-US",
            ReducedMotion = ReducedMotion.Reduce,
            ViewportSize = phone ? new() { Width = 390, Height = 844 } : new() { Width = 1440, Height = 900 },
            HasTouch = phone,
            IsMobile = phone
        });
        await OpenTab();
    }

    protected async Task OpenTab()
    {
        Page = await _context.NewPageAsync();
        Page.PageError += (_, error) => _crashes.Add(error);
        Page.Console += (_, message) =>
        {
            // every page load makes requests to other hosts, which are refused
            if (message.Type != "error" || message.Text.Contains("ERR_NAME_NOT_RESOLVED")) return;
            (message.Text.Contains("Unhandled exception") ? _crashes : _errors).Add(message.Text);
        };
    }

    public async ValueTask DisposeAsync()
    {
        var page = await Page.Locator("body").InnerTextAsync();
        await _context.CloseAsync();
        string[] uncaught = [.. _crashes, .. Api.Faults];
        if (uncaught.Length > 0 || TestContext.Current.TestState?.Result == TestResult.Failed)
            TestContext.Current.TestOutputHelper?.WriteLine(string.Join('\n', [Page.Url, page, "Browser errors:", .. _errors]));
        // the whole text, which Assert.Empty would cut short
        Assert.True(uncaught.Length == 0, string.Join('\n', uncaught));
    }

    protected ILocator Status => Page.Locator("[data-workspace-save]");
    protected ILocator Dialog => Page.GetByRole(AriaRole.Dialog);
    protected ILocator OpenList => Page.Locator(".mud-popover-open");
    protected ILocator LogOut => Page.GetByRole(AriaRole.Link, new() { Name = "Log Out", Exact = true });

    protected ILocator Button(string name) => Page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

    protected ILocator MenuLink(string view) =>
        Page.Locator(".mud-drawer .nav-mini").GetByRole(AriaRole.Link, new() { Name = view, Exact = true, IncludeHidden = true });

    protected ILocator Row(string task) =>
        Page.Locator(".task-row").Filter(new() { Has = Page.GetByRole(AriaRole.Checkbox, new() { Name = $"Done: {task}", Exact = true }) });

    protected ILocator Field(string task, string field) => Row(task).GetByPlaceholder(field, new() { Exact = true });

    protected async Task EnterSignIn(string email, string password)
    {
        await Page.GotoAsync("/");
        await FillSignIn(email, password);
    }

    protected async Task FillSignIn(string email, string password)
    {
        await Page.GetByPlaceholder("Email Address", new() { Exact = true }).FillAsync(email);
        await Page.GetByPlaceholder("Password", new() { Exact = true }).FillAsync(password);
        await Button("Sign in").ClickAsync();
    }

    protected async Task SignIn(string owner = "first")
    {
        await EnterSignIn(WebApi.Email(owner), WebApi.Password(owner));
        await Expect(Status).ToHaveTextAsync("Saved");
    }

    protected async Task Open(string view)
    {
        await MenuLink(view).ClickAsync();
        await Expect(Page).ToHaveTitleAsync($"TaskFocus: {view}");
    }

    // an ordinary click takes the cursor out of the field, which saves what was typed by itself
    protected Task KeepTheCursorInTheField() =>
        Page.EvaluateAsync("() => document.addEventListener('mousedown', event => event.preventDefault(), true)");

    protected async Task ShowsTasks(params string[] names)
    {
        var fields = Page.Locator(".task-row").GetByPlaceholder("Task", new() { Exact = true });
        await Expect(fields).ToHaveCountAsync(names.Length);
        for (int i = 0; i < names.Length; i++)
        {
            await Expect(fields.Nth(i)).ToBeVisibleAsync();
            await Expect(fields.Nth(i)).ToHaveValueAsync(names[i]);
        }
    }

    // polls, because the page shows an edit before the API has it
    internal async Task Stores<T>(T expected, Func<SessionApi.Account, T> read)
    {
        var waited = Stopwatch.StartNew();
        while (!Equals(expected, await Api.Read(read)) && waited.Elapsed < TimeSpan.FromSeconds(30))
            await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(expected, await Api.Read(read));
    }

    internal Task StoresName(string expected) => Stores(expected, account => account.Tasks.Single(task => task.Id == 1).TaskName);
}
