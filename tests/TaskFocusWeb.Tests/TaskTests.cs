namespace TaskFocusWeb.Tests;

public sealed class TaskTests(WebFixture web) : WebTest(web)
{
    [Fact]
    public async Task AddingATaskStoresItsNameProjectContextAndDateAndShowsItInItsViews()
    {
        await SignIn();
        await Button("Add task").ClickAsync();
        await Dialog.GetByPlaceholder("Task", new() { Exact = true }).FillAsync("Plan the trip");
        await Pick("Project", "first project");
        await Pick("Context", "first context");
        // Today also shows what is overdue, so a past date belongs there whenever this runs
        await Dialog.GetByPlaceholder("Due", new() { Exact = true }).FillAsync("1/15/2024");
        await Page.Keyboard.PressAsync("Tab");
        await Dialog.GetByRole(AriaRole.Button, new() { Name = "Add", Exact = true }).ClickAsync();

        await Stores(("Plan the trip", 1, WebApi.FirstContext, new DateTime(2024, 1, 15)), account =>
            account.Tasks.Find(task => task.Id > 2) is { } added ? (added.TaskName, added.ProjectId, added.ContextId, added.DueDate) : default);
        // the Inbox holds what still lacks a project or a context
        await ShowsTasks("first task 1", "first task 2");
        foreach (var view in new[] { "Projects", "Contexts", "Today" })
        {
            await Open(view);
            await ShowsTasks("Plan the trip");
        }

        async Task Pick(string field, string name)
        {
            await Dialog.GetByPlaceholder(field, new() { Exact = true }).ClickAsync();
            await OpenList.GetByText(name, new() { Exact = true }).ClickAsync();
        }
    }

    [Fact]
    public async Task RenamingATaskStoresTheNewNameAndSaysSaved()
    {
        await SignIn();
        var name = Field("first task 1", "Task");
        await name.FillAsync("Renamed");
        await Expect(Status).ToHaveTextAsync("Not saved yet");
        await name.PressAsync("Enter");
        await StoresName("Renamed");
        await Expect(Status).ToHaveTextAsync("Saved");
    }

    [Fact]
    public async Task CompletingATaskMovesItToCompleted()
    {
        await SignIn();
        await Page.GetByRole(AriaRole.Checkbox, new() { Name = "Done: first task 1", Exact = true }).ClickAsync();
        await Stores(true, account => account.Tasks.Single(task => task.Id == 1).Completed);
        await Open("Completed");
        await ShowsTasks("first task 1");
    }

    [Fact]
    public async Task StarringATaskPutsItInToday()
    {
        await SignIn();
        // the star shows while the mouse is over the row
        await Row("first task 1").HoverAsync();
        await Page.GetByRole(AriaRole.Checkbox, new() { Name = "Starred: first task 1", Exact = true }).ClickAsync();
        await Stores(true, account => account.Tasks.Single(task => task.Id == 1).Starred);
        await Open("Today");
        await ShowsTasks("first task 1");
    }

    [Fact]
    public async Task DeletingATaskRemovesItFromThePageAndFromStorage()
    {
        await SignIn();
        await Row("first task 1").Locator(".task-handle").ClickAsync();
        await Row("first task 1").Locator(".task-delete").ClickAsync();
        await Dialog.GetByRole(AriaRole.Button, new() { Name = "Delete", Exact = true }).ClickAsync();
        await ShowsTasks("first task 2");
        await Stores("first task 2", account => string.Join(", ", account.Tasks.Select(task => task.TaskName)));
    }
}
