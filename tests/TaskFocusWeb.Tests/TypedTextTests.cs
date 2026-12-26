namespace TaskFocusWeb.Tests;

// leaving a view while the cursor is still in a field
public sealed class TypedTextTests(WebFixture web) : WebTest(web)
{
    [Fact]
    public async Task ANameStillBeingTypedIsSavedWhenGoingBack()
    {
        await OpenInboxFromToday();
        await Field("first task 1", "Task").FillAsync("Typed, then Back");
        await GoBackToToday();
        await StoresName("Typed, then Back");
        await Expect(Status).ToHaveTextAsync("Saved");
    }

    [Fact]
    public async Task AProjectStillBeingTypedWithItsListOpenIsSavedWhenGoingBack()
    {
        await OpenInboxFromToday();
        await Row("first task 1").Locator(".task-handle").ClickAsync();
        await Field("first task 1", "Project").PressSequentiallyAsync("first project");
        await Expect(OpenList.GetByText("first project", new() { Exact = true })).ToBeVisibleAsync();
        await GoBackToToday();
        await Stores(1, account => account.Tasks.Single(task => task.Id == 1).ProjectId);
        await Expect(Status).ToHaveTextAsync("Saved");
    }

    [Fact]
    public async Task ANameStillBeingTypedIsSavedWhenLogOutLeavesTheCursorInTheField()
    {
        await SignIn();
        await Field("first task 1", "Task").FillAsync("Typed, then Log Out");
        await KeepTheCursorInTheField();
        await LogOut.ClickAsync();
        await Expect(Button("Sign in")).ToBeVisibleAsync();
        await StoresName("Typed, then Log Out");
    }

    private async Task OpenInboxFromToday()
    {
        await SignIn();
        await Open("Today");
        await Open("Inbox");
    }

    private async Task GoBackToToday()
    {
        await Page.GoBackAsync(new() { WaitUntil = WaitUntilState.Commit });
        await Expect(Page).ToHaveTitleAsync("TaskFocus: Today");
    }
}
