using System.Text.Json;
using TaskFocusUI.Library.Models;
using TaskFocusUI.Library.Tests;

namespace TaskFocusWeb.Tests;

// a change saved on another device reaches an open page with its next sync, and leaves alone what is being typed, picked or dragged there
public sealed class ChangeElsewhereTests(WebFixture web) : WebTest(web)
{
    [Theory]
    [InlineData("typed")]
    [InlineData("emptied")]
    [InlineData("only focused")]
    public async Task ATaskNameBeingTypedStaysWhenTheTaskIsRenamed(string how)
    {
        await Start();
        var name = Page.Locator(".task-row").First.GetByPlaceholder("Task", new() { Exact = true });
        if (how == "only focused") await name.FocusAsync();
        else await name.FillAsync(how == "typed" ? "Half typ" : "");
        await Sync(account => (account.Tasks[0].TaskName, account.Tasks[0].ServerLastUpdated) = ("Renamed", DateTimeOffset.UtcNow));
        await Expect(name).ToHaveAttributeAsync("data-save-baseline", "Renamed");

        await Expect(name).ToHaveValueAsync(how switch { "typed" => "Half typ", "emptied" => "", _ => "Renamed" });
        await Expect(name).ToBeFocusedAsync();
        await ExpectUnsaved(how != "only focused");
        await name.PressAsync("Enter");
        await Expect(name).ToHaveValueAsync(how == "typed" ? "Half typ" : "Renamed");
        await StoresName(how == "typed" ? "Half typ" : "Renamed");
        await ExpectUnsaved(false);
    }

    [Theory]
    [InlineData("FirstName", "Else", "Mine")]
    [InlineData("LastName", "Else", "Mine")]
    [InlineData("CleanUpDelayDays", "20", "14")]
    [InlineData("DeleteDelayDays", "60", "45")]
    public async Task ASettingBeingTypedStaysWhenItIsChanged(string field, string elsewhere, string typed)
    {
        Api.Data.Accounts["first"].Settings.CleanUpImmediately = false;
        await Start();
        await MenuLink("Settings").ClickAsync();
        var editor = Page.Locator($"[data-save-editor$='-{field}']");
        var input = Page.Locator($"input[data-save-editor$='-{field}'], [data-save-editor$='-{field}'] input");
        await input.FocusAsync();
        await Page.Keyboard.PressAsync("Control+A");
        await Page.Keyboard.TypeAsync(typed);
        await Sync(account => Change(account, field, elsewhere));
        await Expect(editor).ToHaveAttributeAsync("data-save-baseline", elsewhere);
        await Expect(input).ToHaveValueAsync(typed);
        await ExpectUnsaved(true);
        await Page.Keyboard.PressAsync("Tab");
        await Stores(typed, account => Saved(account, field));
        await Expect(input).ToHaveValueAsync(typed);
        await ExpectUnsaved(false);

        // not typed in, it shows the change at once
        await input.FocusAsync();
        await Sync(account => Change(account, field, elsewhere));
        await Expect(input).ToHaveValueAsync(elsewhere);
        await ExpectUnsaved(false);
    }

    [Theory]
    [InlineData("FirstName", "Other", "Else", "first")]
    [InlineData("CleanUpDelayDays", "16", "20", "07")]
    public async Task ASettingTypedBackToWhatIsThenSavedIsSaved(string field, string typed, string elsewhere, string back)
    {
        Api.Data.Accounts["first"].Settings.CleanUpImmediately = false;
        await Start();
        await MenuLink("Settings").ClickAsync();
        var input = Page.Locator($"input[data-save-editor$='-{field}'], [data-save-editor$='-{field}'] input");
        await input.FillAsync(typed);
        await Sync(account => Change(account, field, elsewhere));
        await ExpectUnsaved(true);
        await input.FillAsync(back);
        await Sync(account => Change(account, field, back));
        await ExpectUnsaved(false);
        await Sync(account => Change(account, field, elsewhere));
        await Expect(input).ToHaveValueAsync(elsewhere);
        await Page.Keyboard.PressAsync("Tab");
        await ExpectUnsaved(false);
        Assert.Equal(elsewhere, await Api.Read(account => Saved(account, field)));
    }

    [Theory]
    [InlineData("Project", "another task")]
    [InlineData("Context", "another task")]
    [InlineData("Project", "what it is in")]
    [InlineData("Context", "what it is in")]
    public async Task AnOpenListStaysWithWhatIsTypedInItWhenSomethingChanges(string field, string change)
    {
        await Start(account =>
        {
            if (field == "Project") account.Tasks[0].ProjectId = 1;
            else account.Tasks[0].ContextId = WebApi.FirstContext;
            account.Projects.Add(new() { Id = 2, UserId = "first", ProjectName = "second project", OrderIndex = 1 });
            account.Contexts.Add(new() { Id = 20, UserId = "first", ContextName = "second context", OrderIndex = 1 });
        });
        await Field("first task 1", "Task").ClickAsync();
        var list = Field("first task 1", field);
        await list.FillAsync("sec");
        await Expect(OpenList).ToHaveTextAsync("second " + field.ToLowerInvariant());
        await Sync(account =>
        {
            if (change == "another task") (account.Tasks[1].TaskName, account.Tasks[1].ServerLastUpdated) = ("Renamed", DateTimeOffset.UtcNow);
            else RenameFirst(account);
        });
        await Expect(change == "another task" ? Row("Renamed") : Row("first task 1").Locator(".task-summary", new() { HasText = "renamed" })).ToHaveCountAsync(1);

        await Expect(list).ToHaveValueAsync("sec");
        await Expect(list).ToHaveAttributeAsync("aria-expanded", "true");
        await ExpectUnsaved(true);
        await OpenList.GetByText("second " + field.ToLowerInvariant(), new() { Exact = true }).ClickAsync();
        await Expect(list).ToHaveValueAsync("second " + field.ToLowerInvariant());
        await Stores<(int?, int?)>(field == "Project" ? (2, null) : (null, 20), account =>
            account.Tasks.Where(task => task.Id == 1).Select(task => (task.ProjectId, task.ContextId)).Single());
        await ExpectUnsaved(false);
    }

    [Fact]
    public async Task AnOpenListOffersWhatThereIsByThen()
    {
        await Start(account =>
        {
            account.Tasks[0].ProjectId = 1;
            account.Projects.Add(new() { Id = 2, UserId = "first", ProjectName = "second project", OrderIndex = 1 });
        });
        await Field("first task 1", "Task").ClickAsync();
        var list = Field("first task 1", "Project");
        await list.ClickAsync();
        await Expect(OpenList.GetByText("project")).ToHaveTextAsync(["first project", "second project"]);
        await Sync(account =>
        {
            account.Projects.RemoveAt(1);
            RenameFirst(account);
        });
        await Expect(OpenList.GetByText("project")).ToHaveTextAsync(["renamed project"]);
        await Expect(list).ToHaveValueAsync("renamed project");
        await Expect(list).ToBeFocusedAsync();
        await ExpectUnsaved(false);
    }

    [Fact]
    public async Task ANameTypedInAListThatArrivesFromElsewhereIsSaved()
    {
        await Start(account => account.Tasks[0].ProjectId = 1);
        await Field("first task 1", "Task").ClickAsync();
        var list = Field("first task 1", "Project");
        await list.FillAsync("renamed project");
        await ExpectUnsaved(true);
        await Sync(RenameFirst);
        await ExpectUnsaved(false);
        await Expect(list).ToHaveValueAsync("renamed project");
    }

    [Fact]
    public async Task AFieldOfAnOpenNewTaskStaysUsableWhenItsLastChoiceIsDeleted()
    {
        await Start();
        await Button("Add task").ClickAsync();
        await Draft("Task").FillAsync("Without one");
        var project = Draft("Project");
        await project.ClickAsync();
        await OpenList.GetByText("first project", new() { Exact = true }).ClickAsync();
        var tooLong = new string('p', 129);
        await project.FillAsync(tooLong);
        await Sync(account => account.Projects.Clear());
        await Expect(OpenList).ToHaveCountAsync(0);
        await Expect(project).ToHaveValueAsync(tooLong);
        await Expect(project).ToBeFocusedAsync();
        await project.FillAsync("");
        await Button("Add").ClickAsync();
        await Expect(Dialog).ToHaveCountAsync(0);
        await Stores(("Without one", (int?)null), account => account.Tasks.Find(row => row.Id > 2) is { } added ? (added.TaskName, added.ProjectId) : default);
    }

    [Fact]
    public async Task AnOpenNewTaskShowsTheNewNamesAndKeepsWhatIsHalfTyped()
    {
        await Start(account => account.Tasks[1].ProjectId = 1);
        await Button("Add task").ClickAsync();
        var (task, project, context) = (Draft("Task"), Draft("Project"), Draft("Context"));
        await task.FillAsync("Follows");
        await project.ClickAsync();
        await OpenList.GetByText("first project", new() { Exact = true }).ClickAsync();
        await context.FillAsync("fir");
        await Expect(OpenList).ToHaveTextAsync("first context");
        await Sync(RenameFirst);
        await Expect(Row("first task 2").Locator(".task-summary")).ToHaveTextAsync("renamed project");
        await Expect(project).ToHaveValueAsync("renamed project");
        await Expect(context).ToHaveValueAsync("fir");
        await Expect(context).ToBeFocusedAsync();
        // nothing is called that any more
        await Expect(OpenList).ToHaveCountAsync(0);
        await context.FillAsync("renamed context");
        await OpenList.GetByText("renamed context", new() { Exact = true }).ClickAsync();

        // deleted, it is no longer picked
        await Sync(account => account.Projects.Clear());
        await Expect(project).ToHaveValueAsync("");
        await Expect(task).ToHaveValueAsync("Follows");
        await Button("Add").ClickAsync();
        await Stores(("Follows", (int?)null, (int?)WebApi.FirstContext), account =>
            account.Tasks.Find(row => row.Id > 2) is { } added ? (added.TaskName, added.ProjectId, added.ContextId) : default);
        await ExpectUnsaved(false);
    }

    [Theory]
    [InlineData("Inbox", "renamed")]
    [InlineData("Inbox", "another deleted")]
    [InlineData("Inbox", "another at the top")]
    [InlineData("Inbox", "deleted")]
    [InlineData("Inbox", "no longer there")]
    [InlineData("Today", "another at the top")]
    [InlineData("Today", "no longer there")]
    [InlineData("Projects", "renamed")]
    [InlineData("Projects", "another at the top")]
    [InlineData("Projects", "no longer there")]
    public async Task ADragSavesItsOrderWhenTheListIsChangedMeanwhile(string view, string change)
    {
        await Start(account =>
        {
            for (int id = 3; id <= 4; id++) account.Tasks.Add(new() { Id = id, UserId = "first", TaskName = $"first task {id}" });
            foreach (var task in account.Tasks) (task.ProjectId, task.Starred, task.InboxIndex, task.TodayIndex, task.ProjectIndex) = (1, true, task.Id - 1, task.Id - 1, task.Id - 1);
        });
        if (view != "Inbox") await Open(view);
        await ShowsTasks("first task 1", "first task 2", "first task 3", "first task 4");
        await StartDrag("first task 1");
        await Page.RunAndWaitForResponseAsync(() => Sync(account =>
            {
                var task = account.Tasks[0];
                if (change == "renamed") account.Tasks[1].TaskName = "Renamed";
                else if (change == "another deleted") account.Tasks.RemoveAt(1);
                else if (change == "deleted") account.Tasks.RemoveAt(0);
                else if (change == "another at the top")
                {
                    foreach (var other in account.Tasks) (other.InboxIndex, other.TodayIndex, other.ProjectIndex) = (other.Id, other.Id, other.Id);
                    account.Tasks.Add(new() { Id = 5, UserId = "first", TaskName = "New", ProjectId = 1, Starred = true, InboxIndex = 0, TodayIndex = 0, ProjectIndex = 0 });
                }
                else
                {
                    if (view == "Inbox") task.ContextId = WebApi.FirstContext;
                    else if (view == "Today") task.Starred = false;
                    else task.ProjectId = null;
                    foreach (var other in account.Tasks.Skip(1)) (other.InboxIndex, other.TodayIndex, other.ProjectIndex) = (4 - other.Id, 4 - other.Id, 4 - other.Id);
                }
                foreach (var row in account.Tasks) row.ServerLastUpdated = DateTimeOffset.UtcNow;
            }), response => response.Ok && response.Url.Contains("GetAllContextsForUser", StringComparison.OrdinalIgnoreCase));
        // the sync goes on after its last answer
        await Page.Clock.RunForAsync(1000);
        await DropOn("first task 4");

        string[] shown = change switch
        {
            "renamed" => ["Renamed", "first task 3", "first task 1", "first task 4"],
            "another deleted" => ["first task 3", "first task 1", "first task 4"],
            "another at the top" => ["New", "first task 2", "first task 3", "first task 1", "first task 4"],
            "deleted" => ["first task 2", "first task 3", "first task 4"],
            _ => ["first task 4", "first task 3", "first task 2"]
        };
        await ShowsTasks(shown);
        await ExpectUnsaved(false);
        await Page.Clock.FastForwardAsync(180_000);
        await Stores(string.Join(", ", shown.Select((name, place) => $"{place} {name}")), account => string.Join(", ", account.Tasks
            .Where(task => view switch { "Inbox" => task.ContextId == null, "Today" => task.Starred, _ => task.ProjectId == 1 })
            .Select(task => (Place: view switch { "Inbox" => task.InboxIndex, "Today" => task.TodayIndex, _ => task.ProjectIndex }, task.TaskName))
            .Select(task => (Place: change == "deleted" ? task.Place - 1 : task.Place, task.TaskName))
            .OrderBy(task => task.Place).Select(task => $"{task.Place} {task.TaskName}")));
        await ShowsTasks(shown);
        if (change is "deleted" or "no longer there") Assert.Empty(Api.Data.TaskPuts);
    }

    // it has no ID until then, like the context of every task without one, and a sync under way can bring another with its name
    [Fact]
    public async Task ADropInAContextThatIsNotSavedYetLeavesOtherTasksAlone()
    {
        await Start(account => (account.Tasks[0].ContextId, account.Tasks[0].ContextIndex) = (WebApi.FirstContext, 70));
        var renamed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Page.RouteAsync("**/api/context/GetAllContextsForUser", async route =>
        {
            await renamed.Task;
            await route.ContinueAsync();
        });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Page.RouteAsync("**/api/context/PostWithResult", async route =>
        {
            await release.Task;
            var context = JsonSerializer.Deserialize<ContextModel>(route.Request.PostData!, JsonSerializerOptions.Web)!;
            (context.Id, context.ServerLastUpdated) = (41, DateTimeOffset.UtcNow);
            await Api.Read(account => { account.Contexts.Add(context); return true; });
            await route.FulfillAsync(new() { Json = context });
        });
        await Open("Contexts");
        await Page.RunAndWaitForRequestAsync(() => Page.Clock.FastForwardAsync(180_000), "**/api/context/GetAllContextsForUser");
        await Button("Add new Context").ClickAsync();
        await Draft("Context Name").FillAsync("New");
        await Button("Add").ClickAsync();
        await Expect(Dialog).ToHaveCountAsync(0);
        foreach (var name in new[] { "One", "Two", "Three" })
        {
            await Button("Add task").ClickAsync();
            await Draft("Task").FillAsync(name);
            await Draft("Context").ClickAsync();
            await OpenList.GetByText("New", new() { Exact = true }).ClickAsync();
            await Button("Add").ClickAsync();
            await Expect(Dialog).ToHaveCountAsync(0);
        }
        await ShowsTasks("first task 1", "One", "Two", "Three");
        await Api.Read(account => (account.Contexts[0].ContextName, account.Contexts[0].ServerLastUpdated) = ("New", DateTimeOffset.UtcNow));
        renamed.SetResult();
        await Expect(Page.Locator(".mud-main-content").GetByText("New", new() { Exact = true })).ToHaveCountAsync(2);
        await StartDrag("One");
        await DropOn("Three");
        await ShowsTasks("first task 1", "Two", "One", "Three");
        release.SetResult();
        await Stores("Two, One, Three", account => string.Join(", ", account.Tasks.Where(task => task.ContextId == 41).OrderBy(task => task.ContextIndex).Select(task => task.TaskName)));
        await ExpectUnsaved(false);
        await ShowsTasks("first task 1", "Two", "One", "Three");
        Assert.Equal((70, null), await Api.Read(account => (account.Tasks.Single(task => task.Id == 1).ContextIndex, account.Tasks.Single(task => task.Id == 2).ContextIndex)));
    }

    private ILocator Draft(string field) => Dialog.GetByPlaceholder(field, new() { Exact = true });

    private async Task Start(Action<SessionApi.Account>? prepare = null)
    {
        await Page.Clock.InstallAsync();
        prepare?.Invoke(Api.Data.Accounts["first"]);
        await SignIn();
    }

    private async Task Sync(Action<SessionApi.Account> change)
    {
        await Api.Read(account => { change(account); return true; });
        await Page.Clock.FastForwardAsync(180_000);
    }

    private static void RenameFirst(SessionApi.Account account)
    {
        (account.Projects[0].ProjectName, account.Projects[0].ServerLastUpdated) = ("renamed project", DateTimeOffset.UtcNow);
        (account.Contexts[0].ContextName, account.Contexts[0].ServerLastUpdated) = ("renamed context", DateTimeOffset.UtcNow);
    }

    private static void Change(SessionApi.Account account, string field, string value)
    {
        if (field == "FirstName") account.User.FirstName = value;
        else if (field == "LastName") account.User.LastName = value;
        else if (field == "CleanUpDelayDays") account.Settings.CleanUpDelayDays = int.Parse(value);
        else account.Settings.DeleteDelayDays = int.Parse(value);
        account.User.ServerLastUpdated = account.Settings.ServerLastUpdated = DateTimeOffset.UtcNow;
    }

    private static string? Saved(SessionApi.Account account, string field) => field switch
    {
        "FirstName" => account.User.FirstName,
        "LastName" => account.User.LastName,
        "CleanUpDelayDays" => account.Settings.CleanUpDelayDays.ToString(),
        _ => account.Settings.DeleteDelayDays.ToString()
    };

    // the status at the bottom, and whether closing the tab would ask first
    private async Task ExpectUnsaved(bool unsaved)
    {
        // Settings shows it too
        await Expect(Status.First).ToHaveTextAsync(unsaved ? "Not saved yet" : "Saved");
        Assert.Equal(unsaved, await Page.EvaluateAsync<bool>("() => !window.dispatchEvent(new Event('beforeunload', { cancelable: true }))"));
    }

    private async Task StartDrag(string task)
    {
        await Page.EvaluateAsync("() => { window.drag = ''; for (const type of ['dragstart', 'drop', 'dragend']) document.addEventListener(type, () => window.drag = type, true); }");
        var from = (await Row(task).Locator(".task-handle").BoundingBoxAsync())!;
        await Page.Mouse.MoveAsync(from.X + 8, from.Y + 8);
        await Page.Mouse.DownAsync();
        await Page.Mouse.MoveAsync(from.X + 20, from.Y + 14, new() { Steps = 8 });
        await Page.WaitForFunctionAsync("() => window.drag === 'dragstart'");
    }

    private async Task DropOn(string task)
    {
        var to = (await Row(task).Locator(".task-handle").BoundingBoxAsync())!;
        await Page.Mouse.MoveAsync(to.X + 9, to.Y + 8, new() { Steps = 8 });
        await Page.Mouse.MoveAsync(to.X + 10, to.Y + 12);
        await Page.Mouse.UpAsync();
        await Page.WaitForFunctionAsync("() => window.drag === 'drop' || window.drag === 'dragend'");
    }
}
