namespace TaskFocusWeb.Tests;

public sealed class PhoneTests(WebFixture web) : WebTest(web, phone: true)
{
    [Fact]
    public async Task TheMenuOpensGoesToTodayAndCloses()
    {
        await SignIn();
        await Expect(MenuLink("Today")).Not.ToBeInViewportAsync();
        await Button("Menu").TapAsync();
        await Expect(MenuLink("Today")).ToBeInViewportAsync(new() { Ratio = 1 });
        await MenuLink("Today").TapAsync();
        await Expect(Page).ToHaveTitleAsync("TaskFocus: Today");
        await Expect(MenuLink("Today")).Not.ToBeInViewportAsync();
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
}
