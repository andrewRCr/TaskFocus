namespace TaskFocusWeb.Tests;

public sealed class PendingProjectTests(WebFixture web) : WebTest(web)
{
    private const string ProjectName = "Pending project";
    private const string OtherProjectName = "Other pending project";
    private const string TaskName = "Task for the pending project";
    private ILocator Tree => Page.Locator(".content-column .mud-treeview");

    [Theory]
    [InlineData(1440)]
    [InlineData(390)]
    public async Task TheProjectsPageShowsATaskUnderItsUnsavedProject(int width)
    {
        var release = await HoldProjectAndOpenProjects(width);
        try
        {
            await AddProject(ProjectName);
            await AddProject(OtherProjectName);
            if (width == 390)
            {
                await Page.Keyboard.PressAsync("Escape");
                await Expect(MenuLink("Today")).Not.ToBeInViewportAsync();
            }

            await Button("Add task").ClickAsync();
            await Dialog.GetByPlaceholder("Task", new() { Exact = true }).FillAsync(TaskName);
            await Dialog.GetByPlaceholder("Project", new() { Exact = true }).ClickAsync();
            await OpenList.GetByText(ProjectName, new() { Exact = true }).ClickAsync();
            await Dialog.GetByRole(AriaRole.Button, new() { Name = "Add", Exact = true }).ClickAsync();
            await Expect(Dialog).ToHaveCountAsync(0);
            Assert.False(await Api.Read(account => account.Projects.Any(row => row.ProjectName == ProjectName)));

            var project = ProjectPanel(ProjectName);
            var otherProject = ProjectPanel(OtherProjectName);
            var checkbox = new LocatorGetByRoleOptions { Name = $"Done: {TaskName}", Exact = true };
            await Expect(otherProject).ToBeVisibleAsync();
            await Expect(project.GetByRole(AriaRole.Checkbox, checkbox)).ToHaveCountAsync(1);
            await Expect(otherProject.GetByRole(AriaRole.Checkbox, checkbox)).ToHaveCountAsync(0);
            await Expect(Row(TaskName)).ToHaveCountAsync(1);

            release.TrySetResult();
            await Stores((1, true), account =>
            {
                var savedProject = account.Projects.SingleOrDefault(row => row.ProjectName == ProjectName);
                var savedTasks = account.Tasks.Where(row => row.TaskName == TaskName).ToArray();
                return (savedTasks.Length, savedProject?.Id is int id && savedTasks.All(row => row.ProjectId == id));
            });
            await Expect(Status).ToHaveTextAsync("Saved");
            await Expect(project.GetByRole(AriaRole.Checkbox, checkbox)).ToHaveCountAsync(1);
            await Expect(otherProject.GetByRole(AriaRole.Checkbox, checkbox)).ToHaveCountAsync(0);
            await Expect(Row(TaskName)).ToHaveCountAsync(1);
        }
        finally { release.TrySetResult(); }
    }

    private async Task<TaskCompletionSource> HoldProjectAndOpenProjects(int width)
    {
        await Page.SetViewportSizeAsync(width, 900);
        await SignIn();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Page.RouteAsync("**/api/project/post", async request =>
        {
            await release.Task;
            await request.ContinueAsync();
        });
        if (width == 390) await OpenMenu();
        await Open("Projects");
        if (width == 390) await OpenMenu();
        return release;
    }

    private async Task OpenMenu()
    {
        await Button("Menu").ClickAsync();
        await Expect(MenuLink("Today")).ToBeInViewportAsync(new() { Ratio = 1 });
    }

    private ILocator ProjectPanel(string name) => Tree.Locator(".mud-treeview-item").Filter(new()
    {
        Has = Page.GetByText(name, new() { Exact = true })
    });

    private async Task AddProject(string name)
    {
        await Button("Add new Project").ClickAsync();
        await Dialog.GetByPlaceholder("Project Name", new() { Exact = true }).FillAsync(name);
        await Dialog.GetByRole(AriaRole.Button, new() { Name = "Add", Exact = true }).ClickAsync();
        await Expect(Dialog).ToHaveCountAsync(0);
    }
}
