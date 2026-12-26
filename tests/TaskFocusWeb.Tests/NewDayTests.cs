namespace TaskFocusWeb.Tests;

public sealed class NewDayTests(WebFixture web) : WebTest(web)
{
    private ICDPSession? _browser;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterMidnightAnOpenPageSaysYesterdayAndKeepsWhatIsBeingTyped(bool asleepAndSignedOut)
    {
        var evening = DateTime.Today.AddMinutes(-1);
        await Page.Clock.InstallAsync(new() { TimeDate = evening });
        Api.Data.Accounts["first"].Tasks[1].DueDate = evening.Date;
        await SignIn();
        var words = Row("first task 2").Locator(".task-summary");
        await Expect(words).ToHaveTextAsync("Today");
        await Field("first task 1", "Task").FillAsync("Half typ");

        // a sync would redraw the row too, but none is due within three minutes, and none works once the sign-in has run out
        if (asleepAndSignedOut) await Api.EndSignIns();
        await Page.Clock.FastForwardAsync(asleepAndSignedOut ? 8 * 60 * 60_000 : 2 * 60_000);

        await Expect(words).ToHaveTextAsync("Yesterday");
        var typed = Page.Locator(".task-row").First.GetByPlaceholder("Task", new() { Exact = true });
        await Expect(typed).ToHaveValueAsync("Half typ");
        await Expect(typed).ToBeFocusedAsync();
    }

    [Fact]
    public async Task TodayLoadsOnRetryWhenMidnightPassedMeanwhile()
    {
        var evening = DateTime.Today.AddMinutes(-1);
        await Page.Clock.InstallAsync(new() { TimeDate = evening });
        Api.Data.Accounts["first"].Tasks[0].DueDate = evening.Date;
        const string taskList = "**/api/task/GetAllTasksForUser";
        await Page.RouteAsync(taskList, route => route.FulfillAsync(new() { Status = 503 }));
        await EnterSignIn(WebApi.Email("first"), WebApi.Password("first"));
        await Expect(Button("Retry")).ToBeVisibleAsync();
        await Open("Today");
        await Page.Clock.FastForwardAsync(2 * 60_000);
        await Page.UnrouteAsync(taskList);
        await Button("Retry").ClickAsync();
        await ShowsTasks("first task 1");
        await Expect(Page.Locator(".task-summary")).ToHaveTextAsync("Yesterday");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterTheComputerChangesTimeZoneAnOpenPageCountsDaysInTheNewOne(bool withATaskPutAside)
    {
        await MoveTo("UTC");
        // half past ten in the evening, when it is already the next morning in Tokyo
        await Page.Clock.InstallAsync(new() { TimeDate = new DateTime(2026, 12, 15, 22, 30, 0, DateTimeKind.Utc) });
        Api.Data.Accounts["first"].Tasks[0].DueDate = new DateTime(2026, 12, 15);
        Api.Data.Accounts["first"].Tasks[1].DueDate = new DateTime(2026, 12, 16);
        await SignIn();
        await Open("Today");
        await ShowsTasks("first task 1");
        await Expect(Page.Locator(".task-summary")).ToHaveTextAsync("Today");
        if (withATaskPutAside)
        {
            await Button("Add task").ClickAsync();
            await Dialog.GetByPlaceholder("Task", new() { Exact = true }).FillAsync("For later");
            await Page.Keyboard.PressAsync("Escape");
            await Expect(Status).ToHaveTextAsync("New task not added");
        }

        await MoveTo("Asia/Tokyo");
        await Page.Clock.FastForwardAsync(60_000);
        await Expect(Page.Locator(".task-summary")).ToHaveTextAsync("Yesterday");
        await MenuLink("Settings").ClickAsync();
        await Expect(Page.GetByText("Today, 7:30 AM")).ToBeVisibleAsync();
        await Open("Today");
        // the next sync adds what is due by now
        await Page.Clock.FastForwardAsync(3 * 60_000);
        await ShowsTasks("first task 1", "first task 2");
        await Expect(Page.Locator(".task-summary")).ToHaveTextAsync(["Yesterday", "Today"]);
    }

    [Fact]
    public async Task WhenAMoveWestMakesItYesterdayAgainARowLeavesTodayOnlyOnceItIsSaved()
    {
        await MoveTo("America/Denver");
        // half past midnight, still the evening before in Los Angeles
        await Page.Clock.InstallAsync(new() { TimeDate = new DateTime(2026, 12, 15, 7, 30, 0, DateTimeKind.Utc) });
        Api.Data.Accounts["first"].Tasks[0].DueDate = new DateTime(2026, 12, 15);
        Api.Data.Accounts["first"].Tasks[1].DueDate = new DateTime(2026, 12, 1);
        await SignIn();
        await Open("Today");
        await ShowsTasks("first task 1", "first task 2");
        var name = Page.Locator(".task-row").First.GetByPlaceholder("Task", new() { Exact = true });
        await name.FillAsync("Half typ");

        await MoveTo("America/Los_Angeles");
        await Page.Clock.FastForwardAsync(60_000);
        // a name changed elsewhere shows once the next sync is through
        await Api.Read(account => account.Tasks[1].TaskName = "Renamed elsewhere");
        await Page.Clock.FastForwardAsync(3 * 60_000);
        await ShowsTasks("Half typ", "Renamed elsewhere");
        await Expect(name).ToBeFocusedAsync();
        await name.PressAsync("Enter");
        await StoresName("Half typ");
        await Expect(Status).ToHaveTextAsync("Saved");
        await Page.Clock.FastForwardAsync(60_000);
        await ShowsTasks("Renamed elsewhere");
        await Open("Inbox");
        await Expect(Row("Half typ").Locator(".task-summary")).ToHaveTextAsync("Tomorrow");
    }

    private async Task MoveTo(string zone)
    {
        _browser ??= await Page.Context.NewCDPSessionAsync(Page);
        await _browser.SendAsync("Emulation.setTimezoneOverride", new() { ["timezoneId"] = zone });
    }
}
