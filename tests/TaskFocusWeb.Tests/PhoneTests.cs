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
