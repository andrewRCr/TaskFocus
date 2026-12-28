namespace TaskFocusWeb.Tests;

public sealed class PhoneTests(WebFixture web) : WebTest(web, phone: true)
{
    [Fact]
    public async Task TheMenuOpensGoesToTodayAndCloses()
    {
        await SignIn();
        await Expect(MenuLink("Today")).Not.ToBeInViewportAsync();
        await OpenMenu();
        await MenuLink("Today").TapAsync();
        await Expect(Page).ToHaveTitleAsync("TaskFocus: Today");
        await Expect(MenuLink("Today")).Not.ToBeInViewportAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheOpenMenuTakesTheFocusAndItsButtonGetsItBack(bool byEscape)
    {
        await SignIn();
        await OpenMenu();
        await MenuLink("Today").TapAsync();
        await Expect(Page).ToHaveTitleAsync("TaskFocus: Today");
        await Button("Menu").FocusAsync();
        await Page.Keyboard.PressAsync("Enter");
        await Expect(Page.GetByRole(AriaRole.Complementary, new() { Name = "Menu" })).ToBeFocusedAsync();
        // a key held down a little long chooses nothing
        await Page.Keyboard.PressAsync("Enter");
        await Expect(MenuLink("Today")).ToBeInViewportAsync(new() { Ratio = 1 });
        await Expect(Page).ToHaveTitleAsync("TaskFocus: Today");
        if (byEscape) await Page.Keyboard.PressAsync("Escape");
        else await Page.Touchscreen.TapAsync(380, 400);
        await Expect(MenuLink("Today")).Not.ToBeInViewportAsync();
        await Expect(Button("Menu")).ToBeFocusedAsync();
    }

    [Fact]
    public async Task EscapeInAListOrADialogOverTheMenuLeavesTheMenuOpen()
    {
        await SignIn();
        await OpenMenu();
        await MenuLink("Projects").TapAsync();
        await Expect(Page).ToHaveTitleAsync("TaskFocus: Projects");
        await OpenMenu();
        await Button("Options for first project").TapAsync();
        await Expect(OpenList).ToBeVisibleAsync();
        await Page.Keyboard.PressAsync("Escape");
        await Expect(OpenList).ToHaveCountAsync(0);
        await Expect(MenuLink("Today")).ToBeInViewportAsync(new() { Ratio = 1 });
        await Button("Add new Project").TapAsync();
        await Dialog.GetByPlaceholder("Project Name").FillAsync("Half typ");
        await Page.Keyboard.PressAsync("Escape");
        await Dialog.GetByText("Cancel").TapAsync();
        await Expect(Dialog).ToHaveCountAsync(0);
        await Expect(MenuLink("Today")).ToBeInViewportAsync(new() { Ratio = 1 });
        await Page.Keyboard.PressAsync("Escape");
        await Expect(MenuLink("Today")).Not.ToBeInViewportAsync();
    }

    // the icons beside the text links lead to the same views, and at 768 px the open menu lies over the page's own icons
    [Theory]
    [InlineData(390)]
    [InlineData(768)]
    [InlineData(1440)]
    public async Task TabMeetsEachViewOnceInTheOpenMenu(int width)
    {
        const string views = "Inbox, Today, Projects, Contexts, Completed, Settings";
        await Page.SetViewportSizeAsync(width, 900);
        await SignIn();
        if (width < 960) await OpenMenu();
        Assert.Equal("TaskFocus, " + views, await TabStops());
        Assert.Equal(views, await Page.Locator(".mud-drawer").GetByRole(AriaRole.Navigation).GetByRole(AriaRole.Link).EvaluateAllAsync<string>("links => links.map(link => link.textContent.trim() || link.title).join(', ')"));

        // an icon still takes a tap; with the projects in the text's place the icons are the only way to the other views
        await MenuLink("Projects").TapAsync();
        await Expect(Page).ToHaveTitleAsync("TaskFocus: Projects");
        if (width == 768) Assert.Equal("TaskFocus, " + views, await TabStops());
        if (width < 960) await OpenMenu();
        Assert.Equal($"TaskFocus, {views}, Back to menu, Projects, first project, Options for first project, Add new Project", await TabStops());
    }

    // read from the browser's own accessibility tree: a hidden icon that keeps the focus brings them all back there, and only there
    [Fact]
    public async Task AScreenReaderMeetsEachViewOnceAfterAClickOnAnIcon()
    {
        await Page.SetViewportSizeAsync(1440, 900);
        await SignIn();
        var browser = await Page.Context.NewCDPSessionAsync(Page);
        await browser.SendAsync("Accessibility.enable");
        await MenuLink("Today").ClickAsync();
        await Expect(Page).ToHaveTitleAsync("TaskFocus: Today");
        const string views = "Inbox, Today, Projects, Contexts, Completed, Settings";
        Assert.Equal(views, await Links());
        // the click still says where Tab goes on from
        await Page.Keyboard.PressAsync("Tab");
        await Expect(Page.Locator(":focus")).ToHaveTextAsync("Inbox");
        Assert.Equal(views, await Links());

        async Task<string> Links()
        {
            var tree = await browser.SendAsync("Accessibility.getFullAXTree");
            return string.Join(", ", tree!.Value.GetProperty("nodes").EnumerateArray()
                .Where(node => !node.GetProperty("ignored").GetBoolean() && node.GetProperty("role").GetProperty("value").GetString() == "link")
                .Select(node => node.GetProperty("name").GetProperty("value").GetString()!).Where(name => views.Split(", ").Contains(name)));
        }
    }

    private async Task<string> TabStops()
    {
        await Button("Menu").FocusAsync();
        List<string> stops = [];
        while (stops.Count < 40)
        {
            await Page.Keyboard.PressAsync("Tab");
            var stop = await Page.EvaluateAsync<string?>("""
                () => { const at = document.activeElement; return at.closest('.mud-drawer, .nav-rail, .taskfocus-title') && (at.getAttribute('aria-label') || at.title || at.textContent.trim()); }
                """);
            if (stop != null) stops.Add(stop);
            else if (stops.Count > 1) break;
        }
        return string.Join(", ", stops);
    }

    [Fact]
    public async Task InAWideWindowTheMenuLeavesTheFocusAloneAndStaysOnEscape()
    {
        await Page.SetViewportSizeAsync(1440, 900);
        await SignIn();
        await Button("Menu").FocusAsync();
        await Page.Keyboard.PressAsync("Enter");
        await Expect(Page.Locator(".mud-drawer")).ToHaveAttributeAsync("inert", "");
        await Page.Keyboard.PressAsync("Enter");
        await Expect(MenuLink("Today")).ToBeInViewportAsync(new() { Ratio = 1 });
        await Page.Keyboard.PressAsync("Escape");
        await Expect(Button("Menu")).ToBeFocusedAsync();
        await Expect(MenuLink("Today")).ToBeInViewportAsync(new() { Ratio = 1 });
        // nor does a click on its blank space put the focus on it
        await Page.Mouse.ClickAsync(200, 500);
        await Expect(Button("Menu")).Not.ToBeFocusedAsync();
        await Expect(Page.GetByRole(AriaRole.Complementary, new() { Name = "Menu" })).Not.ToBeFocusedAsync();
    }

    [Fact]
    public async Task ARowOpensByTouchAndAnEditInItIsSaved()
    {
        await SignIn();
        await Expect(Field("first task 1", "Due")).ToBeHiddenAsync();
        await Field("first task 1", "Task").TapAsync();
        await Expect(Field("first task 1", "Due")).ToBeVisibleAsync();
        await Page.Keyboard.TypeAsync(", edited");
        await Page.Keyboard.PressAsync("Enter");
        await StoresName("first task 1, edited");
        await Expect(Status).ToHaveTextAsync("Saved");
    }

    // it slides in, and a tap before it stops would miss
    private async Task OpenMenu()
    {
        await Button("Menu").TapAsync();
        await Expect(MenuLink("Today")).ToBeInViewportAsync(new() { Ratio = 1 });
    }
}
