namespace TaskFocusWeb.Tests;

public sealed class KeptTaskTests(WebFixture web) : WebTest(web)
{
    private const string Kept = "New task not added";
    private ILocator Draft(string field) => Dialog.GetByPlaceholder(field, new() { Exact = true });

    [Fact]
    public async Task BackKeepsAllFourFieldsAndAddingTheTaskClearsThem()
    {
        await SignIn();
        await Open("Today");
        await Open("Inbox");
        await OpenDraft();
        await Draft("Task").FillAsync("Plan the trip");
        await Pick("Project", "first project");
        await Pick("Context", "first context");
        await Draft("Due").FillAsync("1/15/2024");

        await Page.GoBackAsync(new() { WaitUntil = WaitUntilState.Commit });
        await Expect(Page).ToHaveTitleAsync("TaskFocus: Today");
        await Expect(Dialog).ToHaveCountAsync(0);
        await OpenDraft();
        await Expect(Draft("Task")).ToHaveValueAsync("Plan the trip");
        await Expect(Draft("Project")).ToHaveValueAsync("first project");
        await Expect(Draft("Context")).ToHaveValueAsync("first context");
        await Expect(Draft("Due")).ToHaveValueAsync("1/15/2024");

        await Button("Add").ClickAsync();
        await Stores(("Plan the trip", 1, WebApi.FirstContext, new DateTime(2024, 1, 15)), account =>
            account.Tasks.Find(task => task.Id > 2) is { } added ? (added.TaskName, added.ProjectId, added.ContextId, added.DueDate) : default);
        await Expect(Status).ToHaveTextAsync("Saved");
        await OpenDraft();
        foreach (var field in new[] { "Task", "Project", "Context", "Due" })
            await Expect(Draft(field)).ToHaveValueAsync("");
    }

    [Theory]
    [InlineData("Project", "first project")]
    [InlineData("Context", "first context")]
    public async Task BackKeepsANameStillBeingTypedWithItsListOpen(string field, string text)
    {
        await SignIn();
        await Open("Today");
        await Open("Inbox");
        await OpenDraft();
        await Draft(field).PressSequentiallyAsync(text);
        await Expect(OpenList.GetByText(text, new() { Exact = true })).ToBeVisibleAsync();
        await Page.GoBackAsync(new() { WaitUntil = WaitUntilState.Commit });
        await Expect(Page).ToHaveTitleAsync("TaskFocus: Today");
        await Expect(Status).ToHaveTextAsync(Kept);
        await OpenDraft();
        await Expect(Draft(field)).ToHaveValueAsync(text);
    }

    [Theory]
    [InlineData("Task", "Typed then Escape")]
    [InlineData("Project", "first project")]
    [InlineData("Context", "first context")]
    public async Task EscapeKeepsTextStillInTheField(string field, string text)
    {
        await SignIn();
        await OpenDraft();
        await Draft(field).FillAsync(text);
        if (field != "Task")
        {
            await Expect(Draft(field)).ToHaveAttributeAsync("aria-expanded", "true");
            await Page.Keyboard.PressAsync("Alt+ArrowUp");
            await Expect(Draft(field)).ToHaveAttributeAsync("aria-expanded", "false");
        }

        await EscapeDialog();
        await OpenDraft();
        await Expect(Draft(field)).ToHaveValueAsync(text);
    }

    [Fact]
    public async Task ClickingOutsideKeepsTheNameStillBeingTyped()
    {
        await SignIn();
        await OpenDraft();
        await Draft("Task").FillAsync("Typed then clicked outside");

        await Page.Locator(".mud-overlay-dialog").ClickAsync(new() { Position = new() { X = 5, Y = 5 } });
        await Expect(Dialog).ToHaveCountAsync(0);
        await OpenDraft();
        await Expect(Draft("Task")).ToHaveValueAsync("Typed then clicked outside");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingOrEmptyingAKeptTaskClearsItsStatusAndUnloadWarning(bool cancel)
    {
        await SignIn();
        await KeepNamedDraft();
        await Expect(Status).ToHaveTextAsync(Kept);
        await OpenDraft();
        if (cancel)
        {
            await Button("Cancel").ClickAsync();
            await Expect(Dialog).ToHaveCountAsync(0);
        }
        else
        {
            await Draft("Task").FillAsync("   ");
            await EscapeDialog();
        }

        await Expect(Status).ToHaveTextAsync("Saved");
        Assert.False(await AsksBeforeUnload());
        await OpenDraft();
        await Expect(Draft("Task")).ToHaveValueAsync("");
    }

    [Fact]
    public async Task AKeptTaskWarnsOnUnloadAndOtherEditsGetSaveStatusFirst()
    {
        await SignIn();
        Assert.False(await AsksBeforeUnload());
        await KeepNamedDraft();
        await Expect(Status).ToHaveTextAsync(Kept);
        Assert.True(await AsksBeforeUnload());
        var name = Field("first task 1", "Task");
        await name.FillAsync("Saving another task");
        await Expect(Status).ToHaveTextAsync("Not saved yet");

        using (var save = Api.Data.Hold("task", "put"))
        {
            await name.PressAsync("Enter");
            await save.Arrived;
            await Expect(Status).ToHaveTextAsync("Saving…");
        }

        await StoresName("Saving another task");
        await Expect(Status).ToHaveTextAsync(Kept);
        Api.Data.RejectTaskUpdates = true;
        name = Field("Saving another task", "Task");
        await name.FillAsync("Retrying another task");
        await name.PressAsync("Enter");
        await Expect(Status).ToHaveTextAsync("Not saved. Trying again…");
        Api.Data.RejectTaskUpdates = false;
        await StoresName("Retrying another task");
        await Expect(Status).ToHaveTextAsync(Kept);
        Assert.True(await AsksBeforeUnload());

        Page.Dialog += (_, dialog) => dialog.AcceptAsync();
        await Page.ReloadAsync();
        await Expect(Status).ToHaveTextAsync("Saved");
        Assert.False(await AsksBeforeUnload());
        await OpenDraft();
        await Expect(Draft("Task")).ToHaveValueAsync("");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EscapeForTheCalendarLeavesTheTaskDialogOpen(bool typeOverCalendar)
    {
        await SignIn();
        await OpenDraft();
        await Button("Open Date Picker").ClickAsync();
        var due = Draft("Due");
        await Expect(due).ToHaveAttributeAsync("aria-expanded", "true");
        if (typeOverCalendar)
        {
            await due.FillAsync("1/");
            await Expect(due).ToHaveAttributeAsync("aria-expanded", "false");
        }

        await Page.Keyboard.PressAsync("Escape");
        await Expect(due).ToHaveAttributeAsync("aria-expanded", "false");
        await Expect(due).ToBeFocusedAsync();
        await EscapeDialog();
    }

    [Theory]
    [InlineData("Project", "first project")]
    [InlineData("Context", "first context")]
    public async Task TheFirstEscapeClosesTheListAndTheNextKeepsTheDraft(string field, string choice)
    {
        await SignIn();
        await OpenDraft();
        await Draft(field).FillAsync(choice);
        await Expect(OpenList.GetByText(choice, new() { Exact = true })).ToBeVisibleAsync();
        await EscapeList(field);
        await Expect(Draft(field)).ToHaveValueAsync(choice);
        await EscapeDialog();
        await OpenDraft();
        await Expect(Draft(field)).ToHaveValueAsync(choice);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EscapeForgetsTheArrowKeySelectionWhenTheListReopens(bool inDialog)
    {
        await SignIn();
        if (inDialog) await OpenDraft();
        else await Row("first task 1").Locator(".task-handle").ClickAsync();
        var project = inDialog ? Draft("Project") : Field("first task 1", "Project");

        await project.ClickAsync();
        await Expect(OpenList.GetByText("first project", new() { Exact = true })).ToBeVisibleAsync();
        await Page.Keyboard.PressAsync("ArrowDown");
        await Expect(OpenList.Locator(".arrow-keys").First).ToBeVisibleAsync();
        await Page.Keyboard.PressAsync("Escape");
        await Expect(project).ToHaveAttributeAsync("aria-expanded", "false");
        await project.ClickAsync();
        await Expect(OpenList.GetByText("first project", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(OpenList.Locator(".arrow-keys")).ToHaveCountAsync(0);
        await Page.Keyboard.PressAsync("Enter");
        await Expect(project).ToHaveValueAsync("");
    }

    [Fact]
    public async Task AKeptTaskUsesItsOwnProjectAndAnEmptyTaskUsesTheCurrentProject()
    {
        Api.Data.Accounts["first"].Projects.Add(new() { Id = 2, UserId = "first", ProjectName = "other project", OrderIndex = 1 });
        await SignIn();
        await Open("Projects");
        await FocusProject("first project");
        await OpenDraft();
        await Expect(Draft("Project")).ToHaveValueAsync("first project");
        await EscapeDialog();
        await Expect(Status).ToHaveTextAsync("Saved");

        // taking the page's project out leaves nothing to keep either
        await OpenDraft();
        await Dialog.Locator(".mud-autocomplete").Filter(new() { Has = Page.GetByPlaceholder("Project", new() { Exact = true }) }).Locator(".mud-input-clear-button").ClickAsync();
        await Expect(Draft("Project")).ToHaveValueAsync("");
        await Draft("Task").FocusAsync();
        await EscapeDialog();
        await Expect(Status).ToHaveTextAsync("Saved");

        await FocusProject("other project");
        await OpenDraft();
        await Expect(Draft("Project")).ToHaveValueAsync("other project");
        await Draft("Task").FillAsync("Belongs to the other project");
        await EscapeDialog();

        await FocusProject("first project");
        await OpenDraft();
        await Expect(Draft("Task")).ToHaveValueAsync("Belongs to the other project");
        await Expect(Draft("Project")).ToHaveValueAsync("other project");
    }

    [Fact]
    public async Task UnmatchedTextAndAnIncompleteDateAreDiscardedOnClose()
    {
        await SignIn();
        await Open("Projects");
        await FocusProject("first project");
        await OpenDraft();
        await Draft("Task").FillAsync("The original project");
        await Draft("Project").FillAsync("unmatched");
        await Draft("Due").FillAsync("1/");
        await EscapeDialog();

        await OpenDraft();
        await Expect(Draft("Task")).ToHaveValueAsync("The original project");
        await Expect(Draft("Project")).ToHaveValueAsync("first project");
        await Expect(Draft("Due")).ToHaveValueAsync("");
    }

    [Fact]
    public async Task SigningOutDiscardsTheKeptTaskAndItsUnloadWarning()
    {
        await SignIn();
        await Page.EvaluateAsync("() => window.samePage = true");
        await KeepNamedDraft();
        await Expect(Status).ToHaveTextAsync(Kept);
        await LogOut.ClickAsync();
        await Expect(Button("Sign in")).ToBeVisibleAsync();
        Assert.False(await AsksBeforeUnload());
        await Page.GetByPlaceholder("Email Address", new() { Exact = true }).FillAsync(WebApi.Email("second"));
        await Page.GetByPlaceholder("Password", new() { Exact = true }).FillAsync(WebApi.Password("second"));
        await Button("Sign in").ClickAsync();
        await Expect(Status).ToHaveTextAsync("Saved");
        await ShowsTasks("second task 1", "second task 2");
        Assert.True(await Page.EvaluateAsync<bool>("() => window.samePage === true"));
        await OpenDraft();
        await Expect(Draft("Task")).ToHaveValueAsync("");
    }

    [Fact]
    public async Task SigningInAgainInPlaceKeepsTheNewTask()
    {
        await SignIn();
        await KeepNamedDraft();
        await EndSignInAndResume();
        await OpenDraft();
        await Expect(Draft("Task")).ToHaveValueAsync("Unfinished task");
        await Expect(Status).ToHaveTextAsync(Kept);
    }

    [Fact]
    public async Task AKeptTaskCanBeAddedAfterItsProjectAndContextAreRemoved()
    {
        await SignIn();
        await OpenDraft();
        await Draft("Task").FillAsync("Still useful without a project or context");
        await Pick("Project", "first project");
        await Pick("Context", "first context");
        await EscapeDialog();

        Api.Data.Accounts["first"].Projects.Clear();
        Api.Data.Accounts["first"].Contexts.Clear();
        await EndSignInAndResume();
        await Open("Projects");
        await Expect(Page.GetByText("Group related or dependent tasks", new() { Exact = false })).ToBeVisibleAsync();
        await Open("Contexts");
        await Expect(Page.GetByText("Group tasks that will be performed in similar conditions", new() { Exact = false })).ToBeVisibleAsync();

        await OpenDraft();
        await Expect(Draft("Task")).ToHaveValueAsync("Still useful without a project or context");
        await Expect(Draft("Project")).ToHaveValueAsync("");
        await Expect(Draft("Context")).ToHaveValueAsync("");
        await Button("Add").ClickAsync();
        await Stores(("Still useful without a project or context", (int?)null, (int?)null, (int?)null, (int?)null), account =>
            account.Tasks.Find(task => task.Id > 2) is { } added
                ? (added.TaskName, added.ProjectId, added.ContextId, added.ProjectIndex, added.ContextIndex) : default);
        await Expect(Status).ToHaveTextAsync("Saved");
    }

    [Fact]
    public async Task AKeptTaskFollowsItsRenamedProjectWhenAnotherTakesTheOldName()
    {
        await SignIn();
        await OpenDraft();
        await Draft("Task").FillAsync("Stays in its project");
        await Pick("Project", "first project");
        await EscapeDialog();

        var projects = Api.Data.Accounts["first"].Projects;
        (projects[0].ProjectName, projects[0].ServerLastUpdated) = ("renamed project", DateTimeOffset.UtcNow);
        projects.Add(new() { Id = 2, UserId = "first", ProjectName = "first project", OrderIndex = 1 });
        await EndSignInAndResume();
        await Open("Projects");
        await Expect(Page.Locator(".subNavLink").GetByText("renamed project", new() { Exact = true })).ToBeVisibleAsync();

        await OpenDraft();
        await Expect(Draft("Project")).ToHaveValueAsync("renamed project");
        await Button("Add").ClickAsync();
        await Stores(("Stays in its project", (int?)1), account =>
            account.Tasks.Find(task => task.Id > 2) is { } added ? (added.TaskName, added.ProjectId) : default);
    }

    [Fact]
    public async Task AnOpenNewTaskKeepsItsProjectAndContextWhenTheyAreRenamed()
    {
        await Page.Clock.InstallAsync();
        Api.Data.Accounts["first"].Tasks[1].ProjectId = 1;
        await SignIn();
        await OpenDraft();
        await Draft("Task").FillAsync("Keeps both");
        await Pick("Project", "first project");
        await Pick("Context", "first context");
        await Api.Read(account =>
        {
            (account.Projects[0].ProjectName, account.Projects[0].ServerLastUpdated) = ("renamed project", DateTimeOffset.UtcNow);
            (account.Contexts[0].ContextName, account.Contexts[0].ServerLastUpdated) = ("renamed context", DateTimeOffset.UtcNow);
            return true;
        });
        await Page.Clock.FastForwardAsync(180_000);
        // the task already there shows when the new names have arrived
        await Expect(Row("first task 2").Locator(".task-summary")).ToContainTextAsync("renamed project");
        await Button("Add").ClickAsync();
        await Stores(("Keeps both", (int?)1, (int?)WebApi.FirstContext), account =>
            account.Tasks.Find(task => task.Id > 2) is { } added ? (added.TaskName, added.ProjectId, added.ContextId) : default);
    }

    [Theory]
    [InlineData("Project")]
    [InlineData("Context")]
    public async Task OfTwoWithTheSameNameANewTaskGetsTheOnePickedLast(string field)
    {
        var account = Api.Data.Accounts["first"];
        account.Projects.Add(new() { Id = 9, UserId = "first", ProjectName = "first project", OrderIndex = 1 });
        account.Contexts.Add(new() { Id = 9, UserId = "first", ContextName = "first context", OrderIndex = 1 });
        await SignIn();
        await OpenDraft();
        await Draft("Task").FillAsync("Back to the first");
        foreach (var which in new[] { 1, 0 })
        {
            await Draft(field).ClickAsync();
            await OpenList.GetByText("first " + field.ToLowerInvariant(), new() { Exact = true }).Nth(which).ClickAsync();
            await Expect(OpenList).ToHaveCountAsync(0);
        }
        await Button("Add").ClickAsync();
        await Stores<(string?, int?, int?)>(field == "Project" ? ("Back to the first", 1, null) : ("Back to the first", null, WebApi.FirstContext), account =>
            account.Tasks.Find(task => task.Id > 2) is { } added ? (added.TaskName, added.ProjectId, added.ContextId) : default);
    }

    [Theory]
    [InlineData("Project")]
    [InlineData("Context")]
    public async Task PickingTheOtherOneWithThePagesNameIsKept(string field)
    {
        var account = Api.Data.Accounts["first"];
        account.Projects.Add(new() { Id = 9, UserId = "first", ProjectName = "first project", OrderIndex = 1 });
        account.Contexts.Add(new() { Id = 9, UserId = "first", ContextName = "first context", OrderIndex = 1 });
        var name = "first " + field.ToLowerInvariant();
        await SignIn();
        await Open(field + "s");
        await Page.Locator(".subNavLink").GetByText(name, new() { Exact = true }).First.ClickAsync();
        await OpenDraft();
        await Draft(field).ClickAsync();
        await OpenList.GetByText(name, new() { Exact = true }).Nth(1).ClickAsync();
        await Expect(OpenList).ToHaveCountAsync(0);
        await Page.Keyboard.PressAsync("Escape");
        await Expect(Dialog).ToHaveCountAsync(0);
        await Expect(Status).ToHaveTextAsync("New task not added");

        await OpenDraft();
        await Draft("Task").FillAsync("In the other");
        await Button("Add").ClickAsync();
        await Stores<(string?, int?, int?)>(field == "Project" ? ("In the other", 9, null) : ("In the other", null, 9), account =>
            account.Tasks.Find(task => task.Id > 2) is { } added ? (added.TaskName, added.ProjectId, added.ContextId) : default);
    }

    private Task FocusProject(string name) =>
        Page.Locator(".subNavLink").GetByText(name, new() { Exact = true }).ClickAsync();

    private async Task OpenDraft()
    {
        await Button("Add task").ClickAsync();
        await Expect(Draft("Task")).ToBeVisibleAsync();
    }

    private async Task Pick(string field, string name)
    {
        await Draft(field).ClickAsync();
        await OpenList.GetByText(name, new() { Exact = true }).ClickAsync();
    }

    private async Task EscapeList(string field)
    {
        await Expect(Draft(field)).ToHaveAttributeAsync("aria-expanded", "true");
        await Page.Keyboard.PressAsync("Escape");
        await Expect(Draft(field)).ToHaveAttributeAsync("aria-expanded", "false");
    }

    private async Task EscapeDialog()
    {
        await Page.Keyboard.PressAsync("Escape");
        await Expect(Dialog).ToHaveCountAsync(0);
    }

    private async Task KeepNamedDraft()
    {
        await OpenDraft();
        await Draft("Task").FillAsync("Unfinished task");
        await EscapeDialog();
    }

    private Task<bool> AsksBeforeUnload() => Page.EvaluateAsync<bool>(
        "() => !window.dispatchEvent(new Event('beforeunload', { cancelable: true }))");

    private async Task EndSignInAndResume()
    {
        await Api.EndSignIns();
        await Field("first task 1", "Task").FillAsync("Waiting for sign-in");
        await Page.Keyboard.PressAsync("Enter");
        await Button("Sign in again").ClickAsync();
        await Dialog.GetByLabel("Password").FillAsync(WebApi.Password("first"));
        await Dialog.GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true }).ClickAsync();
        await Expect(Dialog).ToHaveCountAsync(0);
        await StoresName("Waiting for sign-in");
    }
}

public sealed class PhoneKeptTaskTests(WebFixture web) : WebTest(web, phone: true)
{
    [Fact]
    public async Task BackKeepsTheNewTaskOnATouchScreen()
    {
        await SignIn();
        await Button("Menu").TapAsync();
        await MenuLink("Today").TapAsync();
        await Expect(Page).ToHaveTitleAsync("TaskFocus: Today");
        await Button("Add task").TapAsync();
        var name = Dialog.GetByPlaceholder("Task", new() { Exact = true });
        await name.TapAsync();
        await Page.Keyboard.TypeAsync("Typed on a phone");

        await Page.GoBackAsync(new() { WaitUntil = WaitUntilState.Commit });
        await Expect(Page).ToHaveTitleAsync("TaskFocus: Inbox");
        await Expect(Dialog).ToHaveCountAsync(0);
        await Button("Add task").TapAsync();
        await Expect(name).ToHaveValueAsync("Typed on a phone");
    }
}
