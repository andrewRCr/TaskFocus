using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Models;
using static TaskFocusAPI.IntegrationTests.RealClient;

namespace TaskFocusAPI.IntegrationTests;

// one person signed in on two devices: the real client twice, against the real API and SQL.
// each case runs as the desktop saves (at a sync) and as the web does (right away)
[Collection(ApiCollection.Name)]
public sealed class TwoDeviceTests(ApiFixture fixture)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DeletingAParentAnotherDeviceJustUsedKeepsTheTask(bool context, bool saveImmediately)
    {
        using var pair = await SignInTwiceAsync(saveImmediately);
        var (here, there) = (pair.Here, pair.There);
        there.Data.AddTask(new()
        {
            TaskName = "Filed elsewhere",
            ProjectId = pair.Project.Id, ProjectName = pair.Project.ProjectName,
            ContextId = pair.Context.Id, ContextName = pair.Context.ContextName
        });
        await SaveAndSync(there);

        // this device hasn't fetched that task yet
        if (context) here.Data.DeleteContext(Assert.Single(here.Data.GetDataStateContexts()!));
        else here.Data.DeleteProject(Assert.Single(here.Data.GetDataStateProjects()!));
        await SaveAndSync(here);
        await SaveAndSync(there);

        var stored = Assert.Single(await pair.Tasks.GetAllTasksForUser(), row => row.TaskName == "Filed elsewhere");
        Assert.Equal(context ? pair.Project.Id : null, stored.ProjectId);
        Assert.Equal(context ? null : pair.Context.Id, stored.ContextId);
        Assert.Equal(1, stored.InboxIndex);
        foreach (var device in new[] { here, there })
        {
            Assert.Equal(context ? 1 : 0, device.Data.GetDataStateProjects()!.Count);
            Assert.Equal(context ? 0 : 1, device.Data.GetDataStateContexts()!.Count);
            var shown = Row(device, "Filed elsewhere");
            Assert.Equal((stored.ProjectId, stored.ContextId, stored.InboxIndex), (shown.ProjectId, shown.ContextId, shown.InboxIndex));
            Assert.Null(context ? shown.ContextName : shown.ProjectName);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ATaskEditedUnderAParentDeletedElsewhereIsSavedWithoutIt(bool context, bool saveImmediately)
    {
        using var pair = await SignInTwiceAsync(saveImmediately);
        var (here, there) = (pair.Here, pair.There);
        here.Data.AddTask(new()
        {
            TaskName = "Filed here",
            ProjectId = pair.Project.Id, ProjectName = pair.Project.ProjectName,
            ContextId = pair.Context.Id, ContextName = pair.Context.ContextName
        });
        await SaveAndSync(here);
        // the other device takes the parent off the task it knows; the server does it for the one it doesn't
        if (context) there.Data.DeleteContext(Assert.Single(there.Data.GetDataStateContexts()!));
        else there.Data.DeleteProject(Assert.Single(there.Data.GetDataStateProjects()!));
        await SaveAndSync(there);

        foreach (var name in new[] { "Shared", "Filed here" }) Edit(here, name, nameof(TaskModel.TaskName), name + ", renamed");
        await SaveAndSync(here);

        var stored = await pair.Tasks.GetAllTasksForUser();
        Assert.Equal(["Shared, renamed", "Filed here, renamed"], stored.OrderBy(row => row.InboxIndex).Select(row => row.TaskName));
        foreach (var row in stored)
        {
            Assert.Equal(context ? pair.Project.Id : null, row.ProjectId);
            Assert.Equal(context ? null : pair.Context.Id, row.ContextId);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ATaskMovedOnAnotherDeviceStaysThereWhenItsOldParentIsDeleted(bool context, bool saveImmediately)
    {
        using var pair = await SignInTwiceAsync(saveImmediately);
        var (here, there) = (pair.Here, pair.There);
        var second = await AddSecondParent(pair, context);
        Assign(there, "Shared", context, second);
        await SaveAndSync(there);
        var moved = Assert.Single(await pair.Tasks.GetAllTasksForUser());

        // this device still shows the task in the old one
        DeleteParent(here, context, context ? pair.Context.Id : pair.Project.Id);
        await SaveAndSync(here);
        await SaveAndSync(there);

        var stored = Assert.Single(await pair.Tasks.GetAllTasksForUser());
        Assert.Equal(second, context ? stored.ContextId : stored.ProjectId);
        Assert.Equal((moved.ProjectId, moved.ContextId, moved.ProjectIndex, moved.ContextIndex, moved.InboxIndex),
            (stored.ProjectId, stored.ContextId, stored.ProjectIndex, stored.ContextIndex, stored.InboxIndex));
        foreach (var device in new[] { here, there })
        {
            var shown = Row(device, "Shared");
            Assert.Equal((second, "Second"), context ? (shown.ContextId, shown.ContextName) : (shown.ProjectId, shown.ProjectName));
            Assert.Null(shown.InboxIndex);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMoveFoundByASaveThatGoesOutByItselfShowsWithoutWaitingForTheNextSync(bool context)
    {
        using var pair = await SignInTwiceAsync(saveImmediately: true);
        var (here, there) = (pair.Here, pair.There);
        // this device doesn't have the new parent yet either
        var second = await AddSecondParent(pair, context, devices: there);
        Assign(there, "Shared", context, second);
        await SaveAndSync(there);

        DeleteParent(here, context, context ? pair.Context.Id : pair.Project.Id);
        for (int i = 0; i < 200 && (context ? Row(here, "Shared").ContextId : Row(here, "Shared").ProjectId) != second; i++)
            await Task.Delay(50, TestContext.Current.CancellationToken);

        var shown = Row(here, "Shared");
        Assert.Equal((second, "Second"), context ? (shown.ContextId, shown.ContextName) : (shown.ProjectId, shown.ProjectName));
        Assert.Null(shown.InboxIndex);
        Assert.Equal("Second", context
            ? Assert.Single(here.Data.GetDataStateContexts()!).ContextName
            : Assert.Single(here.Data.GetDataStateProjects()!).ProjectName);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AMovedTaskThatLosesItsOtherParentGoesToTheEndOfTheInbox(bool context, bool saveImmediately)
    {
        using var pair = await SignInTwiceAsync(saveImmediately);
        var (here, there) = (pair.Here, pair.There);
        here.Data.AddTask(new() { TaskName = "First in the Inbox" });
        await SaveAndSync(here);
        var second = await AddSecondParent(pair, context);
        Assign(there, "Shared", context, second);
        await SaveAndSync(there);

        DeleteParent(here, context, context ? pair.Context.Id : pair.Project.Id);
        DeleteParent(here, !context, context ? pair.Project.Id : pair.Context.Id);
        await SaveAndSync(here);

        var stored = Assert.Single(await pair.Tasks.GetAllTasksForUser(), row => row.TaskName == "Shared");
        Assert.Equal((second, null), context ? (stored.ContextId, stored.ProjectId) : (stored.ProjectId, stored.ContextId));
        Assert.Equal((1, 1), (stored.InboxIndex, Row(here, "Shared").InboxIndex));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AMovedTaskGivenItsOtherParentLeavesTheInbox(bool context, bool saveImmediately)
    {
        using var pair = await SignInTwiceAsync(saveImmediately);
        var (here, there) = (pair.Here, pair.There);
        var other = context ? pair.Project.Id : pair.Context.Id;
        Assign(here, "Shared", !context, null);
        await SaveAndSync(here);
        var second = await AddSecondParent(pair, context);
        Assign(there, "Shared", context, second);
        await SaveAndSync(there);

        DeleteParent(here, context, context ? pair.Context.Id : pair.Project.Id);
        Assign(here, "Shared", !context, other);
        await SaveAndSync(here);

        var stored = Assert.Single(await pair.Tasks.GetAllTasksForUser());
        Assert.Equal((second, other), context ? (stored.ContextId, stored.ProjectId) : (stored.ProjectId, stored.ContextId));
        Assert.Equal((null, null), (stored.InboxIndex, Row(here, "Shared").InboxIndex));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AMoveIsKeptWhenThisDeviceNeverHeardThatItsOwnSaveArrived(bool context, bool created)
    {
        using var pair = await SignInTwiceAsync(saveImmediately: false);
        var second = await AddSecondParent(pair, context);
        var third = await AddSecondParent(pair, context, "Third");
        using var wire = new HttpClient(new LostReply(fixture.Factory.Server.CreateHandler())) { BaseAddress = pair.Server.BaseAddress };
        wire.DefaultRequestHeaders.Authorization = pair.Server.DefaultRequestHeaders.Authorization;
        var here = MakeClient(new Session(wire, pair.Project.UserId));
        try
        {
            Assert.True(await here.Sync.TrySync());
            if (created) here.Data.AddTask(new() { TaskName = "New", ProjectName = context ? null : "Second", ContextName = context ? "Second" : null });
            else Assign(here, "Shared", context, second);
            Assert.False(await here.Sync.TrySync());

            var name = created ? "New" : "Shared";
            await SaveAndSync(pair.There);
            Assign(pair.There, name, context, third);
            await SaveAndSync(pair.There);
            DeleteParent(here, context, second);
            await SaveAndSync(here);

            var stored = Assert.Single(await pair.Tasks.GetAllTasksForUser(), row => row.TaskName == name);
            var shown = Row(here, name);
            Assert.Equal((third, third), context ? (stored.ContextId, shown.ContextId) : (stored.ProjectId, shown.ProjectId));
        }
        finally { here.Data.ResetDataStateOnLogout(); }
    }

    // the server stores the first task save, and its reply never arrives
    private sealed class LostReply(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private bool _lost;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (_lost || request.Method == HttpMethod.Get || !request.RequestUri!.AbsolutePath.StartsWith("/api/task/")) return response;
            _lost = true;
            using (response) response.EnsureSuccessStatusCode();
            throw new HttpRequestException("The connection was lost.");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATaskMovedElsewhereBeforeADeleteIsSentStaysThere(bool context)
    {
        using var pair = await SignInTwiceAsync(saveImmediately: false);
        var (here, there) = (pair.Here, pair.There);
        var second = await AddSecondParent(pair, context);
        DeleteParent(here, context, context ? pair.Context.Id : pair.Project.Id);
        Assert.Equal(0, Row(here, "Shared").InboxIndex);

        // the delete is still waiting on this device
        Assign(there, "Shared", context, second);
        await SaveAndSync(there);
        await SaveAndSync(here);

        var stored = Assert.Single(await pair.Tasks.GetAllTasksForUser());
        Assert.Equal(second, context ? stored.ContextId : stored.ProjectId);
        var shown = Row(here, "Shared");
        Assert.Equal(second, context ? shown.ContextId : shown.ProjectId);
        Assert.Equal((null, null), (stored.InboxIndex, shown.InboxIndex));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ATaskJustPutInAParentThatIsThenDeletedGoesToTheInbox(bool context, bool saveImmediately)
    {
        using var pair = await SignInTwiceAsync(saveImmediately);
        var here = pair.Here;
        var second = await AddSecondParent(pair, context);

        // the server may still have the task in its first parent when the second is deleted
        Assign(here, "Shared", context, second);
        DeleteParent(here, context, second);
        await SaveAndSync(here);

        var stored = Assert.Single(await pair.Tasks.GetAllTasksForUser());
        Assert.Null(context ? stored.ContextId : stored.ProjectId);
        Assert.Equal(0, stored.InboxIndex);
        var shown = Row(here, "Shared");
        Assert.Equal((stored.ProjectId, stored.ContextId, stored.InboxIndex), (shown.ProjectId, shown.ContextId, shown.InboxIndex));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ATaskPutInAnotherParentAfterADeleteStaysThere(bool context, bool saveImmediately)
    {
        using var pair = await SignInTwiceAsync(saveImmediately);
        var here = pair.Here;
        var second = await AddSecondParent(pair, context);

        DeleteParent(here, context, context ? pair.Context.Id : pair.Project.Id);
        Assign(here, "Shared", context, second);
        await SaveAndSync(here);

        var stored = Assert.Single(await pair.Tasks.GetAllTasksForUser());
        Assert.Equal(second, context ? stored.ContextId : stored.ProjectId);
        Assert.Null(stored.InboxIndex);
        var shown = Row(here, "Shared");
        Assert.Equal((stored.ProjectId, stored.ContextId, stored.InboxIndex), (shown.ProjectId, shown.ContextId, shown.InboxIndex));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditsToDifferentFieldsOfOneTaskAreBothKept(bool saveImmediately)
    {
        using var pair = await SignInTwiceAsync(saveImmediately);
        var (here, there) = (pair.Here, pair.There);
        var due = DateTime.Today.AddDays(3);
        Edit(here, "Shared", nameof(TaskModel.TaskName), "Renamed here");
        await SaveAndSync(here);

        // the other device still shows the old name
        Edit(there, "Shared", nameof(TaskModel.DueDate), due);
        await SaveAndSync(there);
        await SaveAndSync(here);

        var stored = Assert.Single(await pair.Tasks.GetAllTasksForUser());
        Assert.Equal(("Renamed here", due), (stored.TaskName, stored.DueDate));
        foreach (var device in new[] { here, there }) Assert.Equal(due, Row(device, "Renamed here").DueDate);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ARenameFromADeviceWhoseClockIsBehindArrives(bool context, bool saveImmediately)
    {
        using var pair = await SignInTwiceAsync(saveImmediately);
        await SaveAndSync(pair.Here);
        var theirs = DateTimeOffset.Now.AddHours(-1);
        if (context)
        {
            (pair.Context.ContextName, pair.Context.ClientLastUpdated, pair.Context.ServerLastUpdated) = ("Renamed", theirs, theirs);
            await pair.Contexts.UpdateContext(pair.Context);
        }
        else
        {
            (pair.Project.ProjectName, pair.Project.ClientLastUpdated, pair.Project.ServerLastUpdated) = ("Renamed", theirs, theirs);
            await pair.Projects.UpdateProject(pair.Project);
        }

        await SaveAndSync(pair.Here);

        Assert.Equal("Renamed", context
            ? Assert.Single(pair.Here.Data.GetDataStateContexts()!).ContextName
            : Assert.Single(pair.Here.Data.GetDataStateProjects()!).ProjectName);
        var shown = Row(pair.Here, "Shared");
        Assert.Equal("Renamed", context ? shown.ContextName : shown.ProjectName);
    }

    private static TaskDisplayModel Row((DataService Data, DataSyncService Sync) device, string name) =>
        Assert.Single(device.Data.GetDataStateTasks()!, row => row.TaskName == name);

    private static void Edit((DataService Data, DataSyncService Sync) device, string task, string field, object? value)
    {
        using var edit = device.Data.CaptureTaskField(Row(device, task), field, value);
        Assert.NotNull(edit);
        device.Data.AdmitEdit(edit);
    }

    private static void Assign((DataService Data, DataSyncService Sync) device, string task, bool context, int? parentId)
    {
        using var edit = device.Data.CaptureTaskAssignment(Row(device, task), !context, parentId);
        Assert.NotNull(edit);
        device.Data.AdmitEdit(edit);
    }

    private static void DeleteParent((DataService Data, DataSyncService Sync) device, bool context, int? parentId)
    {
        if (context) device.Data.DeleteContext(Assert.Single(device.Data.GetDataStateContexts()!, row => row.Id == parentId));
        else device.Data.DeleteProject(Assert.Single(device.Data.GetDataStateProjects()!, row => row.Id == parentId));
    }

    // the devices given fetch it, or both
    private static async Task<int?> AddSecondParent(Pair pair, bool context, string name = "Second",
        params (DataService Data, DataSyncService Sync)[] devices)
    {
        var (user, time) = (pair.Project.UserId, DateTimeOffset.Now);
        var id = context
            ? (await pair.Contexts.AddContext(new() { ContextName = name, OrderIndex = 1, ClientLastUpdated = time, ServerLastUpdated = time }, user)).Id
            : (await pair.Projects.AddProject(new() { ProjectName = name, OrderIndex = 1, ClientLastUpdated = time, ServerLastUpdated = time }, user)).Id;
        foreach (var device in devices.Length > 0 ? devices : [pair.Here, pair.There]) await SaveAndSync(device);
        return id;
    }

    // lets a save that goes out by itself finish, then runs the timed sync
    private static async Task SaveAndSync((DataService Data, DataSyncService Sync) device)
    {
        var sync = device.Sync;
        for (int i = 0; i < 200 && sync.SaveImmediately && (sync.SaveSnapshot.Pending || sync.SaveSnapshot.Writing || sync.SaveSchedule.Saving); i++)
            await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(sync.SaveImmediately && sync.SaveSnapshot.Pending);
        Assert.True(await sync.TrySync());
        Assert.False(sync.SaveSnapshot.Pending);
    }

    private async Task<Pair> SignInTwiceAsync(bool saveImmediately)
    {
        var user = await fixture.CreateUserAsync();
        var server = await fixture.CreateAuthenticatedClientAsync(user);
        var session = new Session(server, user.Id);
        var (projects, contexts, tasks) = (new ProjectEndpoint(session), new ContextEndpoint(session), new TaskEndpoint(session));
        var time = DateTimeOffset.Now;
        var project = await projects.AddProject(new() { ProjectName = "Project", OrderIndex = 0, ClientLastUpdated = time, ServerLastUpdated = time }, user.Id);
        var context = await contexts.AddContext(new() { ContextName = "Context", OrderIndex = 0, ClientLastUpdated = time, ServerLastUpdated = time }, user.Id);
        await tasks.AddTask(new()
        {
            TaskName = "Shared", ProjectId = project.Id, ProjectIndex = 0, ContextId = context.Id, ContextIndex = 0,
            ClientLastUpdated = time, ServerLastUpdated = time
        }, user.Id);
        var pair = new Pair(server, projects, contexts, tasks, project, context, MakeClient(session, saveImmediately), MakeClient(session, saveImmediately));
        Assert.True(await pair.Here.Sync.TrySync());
        Assert.True(await pair.There.Sync.TrySync());
        return pair;
    }

    private sealed record Pair(HttpClient Server, ProjectEndpoint Projects, ContextEndpoint Contexts, TaskEndpoint Tasks,
        ProjectModel Project, ContextModel Context, (DataService Data, DataSyncService Sync) Here, (DataService Data, DataSyncService Sync) There) : IDisposable
    {
        public void Dispose()
        {
            Here.Data.ResetDataStateOnLogout();
            There.Data.ResetDataStateOnLogout();
            Server.Dispose();
        }
    }
}
