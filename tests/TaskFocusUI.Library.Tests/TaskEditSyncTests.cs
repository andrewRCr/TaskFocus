using System.Net;
using System.Text.Json;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class TaskEditSyncTests
{
    [Fact]
    public async Task ANameAndStarDuringLookupKeepTheRemoteDueDate()
    {
        using var f = new EditFixture();
        await f.SignIn();
        Edit(f, f.Task(), task => task.TaskName = "My name");
        var due = DateTime.Today.AddDays(8);
        var remote = f.Account.Tasks[0];
        remote.DueDate = due;
        remote.ClientLastUpdated = remote.ServerLastUpdated = DateTimeOffset.Now.AddMinutes(5);

        using var held = f.Api.Hold("task", "GetTaskById");
        var sync = f.Sync.TrySync();
        await held.Arrived;
        Edit(f, f.Task(), task => task.Starred = true);
        held.Release();
        Assert.True(await sync);

        var stored = f.Account.Tasks.Single(row => row.Id == 1);
        Assert.Equal(("My name", true, due), (stored.TaskName, stored.Starred, stored.DueDate));
        f.AssertPending();
    }

    [Fact]
    public async Task ARefreshDuringPullKeepsAcceptedEditsAndPendingSiblings()
    {
        using var f = new EditFixture();
        await f.SignIn();
        var remote = f.Account.Tasks[0];
        remote.DueDate = DateTime.Today.AddDays(2);
        remote.ServerLastUpdated = DateTimeOffset.Now.AddMinutes(5);
        using var held = f.Api.Hold("task", "GetAllTasksForUser");
        var sync = f.Sync.TrySync();
        await held.Arrived;
        Edit(f, f.Task(), task => task.TaskName = "Keep");
        held.Release();
        Assert.True(await sync);
        Assert.Equal(("Keep", remote.DueDate), (f.Task().TaskName, f.Task().DueDate));

        Edit(f, f.Task(), task => task.Starred = true);
        Assert.True(await f.Sync.TrySync());
        var stored = f.Account.Tasks.Single(row => row.Id == 1);
        Assert.Equal(("Keep", true, remote.DueDate), (stored.TaskName, stored.Starred, stored.DueDate));
    }

    [Fact]
    public async Task AReturnAfterStayIsSentEvenWhenAnOlderReplyArrives()
    {
        using var f = new EditFixture();
        await f.SignIn();
        var original = f.Task().TaskName;
        Edit(f, f.Task(), task => task.TaskName = "Before leaving");
        f.Wire.LoseNextPut = "/api/task/put";
        Assert.False(await f.Sync.TrySync());

        using var held = f.Api.Hold("task", "Put");
        var choose = new TaskCompletionSource<bool>();
        var leaving = f.FinalSave(() => choose.Task, Task.CompletedTask);
        await held.Arrived;
        var draining = f.ActiveSync;
        choose.SetResult(false);
        Assert.False(await leaving);
        Edit(f, f.Task(), task => task.TaskName = original);
        held.Release();
        Assert.True(await draining);

        Assert.Equal(original, f.Task().TaskName);
        Assert.True(await f.Sync.TrySync());
        Assert.Equal(new[] { "Before leaving", "Before leaving", original }, f.Api.TaskPuts);
        Assert.True(await f.Sync.TrySync());
        Assert.Equal(3, f.Api.TaskPuts.Count);
        f.AssertPending();
    }

    [Theory]
    [InlineData("lookup")]
    [InlineData("pull")]
    [InlineData("refresh")]
    public async Task ATaskDeletedRemotelyEndsItsEditAndReportsTheLoss(string during)
    {
        using var f = new EditFixture();
        var notices = new List<string>();
        f.Sync.CollectionEditLost += (_, notice) => notices.Add(notice);
        await f.SignIn();
        if (during == "pull")
        {
            using var held = f.Api.Hold("task", "GetAllTasksForUser");
            f.Account.Tasks.RemoveAll(task => task.Id == 1);
            var sync = f.Sync.TrySync();
            await held.Arrived;
            Edit(f, f.Task(), task => task.TaskName = "Mine");
            held.Release();
            Assert.True(await sync);
        }
        else
        {
            Edit(f, f.Task(), task => task.TaskName = "Mine");
            f.Account.Tasks.RemoveAll(task => task.Id == 1);
            if (during == "refresh")
            {
                var changes = new List<string>();
                f.State.DataStateChanged += (property, _) => changes.Add(property);
                await f.Data.FetchRemoteTaskData();
                Assert.Equal(nameof(EDataRefreshType.Tasks), Assert.Single(changes));
            }
            else Assert.True(await f.Sync.TrySync());
        }

        Assert.DoesNotContain(f.Data.GetDataStateTasks()!, task => task.Id == 1);
        Assert.Contains("‘Mine’", Assert.Single(notices), StringComparison.Ordinal);
        f.AssertPending();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANameAdmittedDuringParentLookupWaitsForItsChildStamp(bool context)
    {
        using var f = new EditFixture();
        var parent = context ? "context" : "project";
        if (context) (f.Account.Tasks[0].ContextId, f.Account.Tasks[0].ContextName) = (1, f.StoredCollectionName(true));
        else (f.Account.Tasks[0].ProjectId, f.Account.Tasks[0].ProjectName) = (1, f.StoredCollectionName(false));
        await f.SignIn();
        f.Move(f.Collection(context), 1);
        var writes = new List<string>();
        f.Api.RecordPut = row => writes.Add(row switch
        {
            TaskModel => "task",
            ProjectModel project => project.ProjectName,
            ContextModel item => item.ContextName,
            _ => throw new InvalidOperationException()
        });

        using var held = f.Api.Hold(parent, context ? "GetContextById" : "GetProjectById");
        var sync = f.Sync.TrySync();
        await held.Arrived;
        f.Save(f.Collection(context), "Office");
        held.Release();
        Assert.True(await sync);
        Assert.Equal(new[] { "task", "Office" }, writes);
    }

    [Fact]
    public async Task PostHandoffMergesIndependentDraftAndReturnedIdEdits()
    {
        using var f = new EditFixture();
        await f.SignIn();
        f.Data.AddTask(new() { TaskName = "Draft" });
        using var held = f.Api.Hold("task", "Post");
        var sync = f.Sync.TrySync();
        await held.Arrived;
        var draft = f.Data.GetDataStateTasks()!.Single(row => row.Id == null);
        Edit(f, draft, task => task.TaskName = "From draft");
        await f.Data.FetchRemoteTaskData();
        var id = f.Account.Tasks.Single(row => row.TaskName == "Draft").Id;
        var returned = f.Data.GetDataStateTasks()!.Single(row => row.Id == id);
        Edit(f, returned, task => task.Starred = true);
        held.Release();
        Assert.True(await sync);
        Assert.True(await f.Sync.TrySync());

        var stored = f.Account.Tasks.Single(row => row.Id == id);
        Assert.Equal(("From draft", true), (stored.TaskName, stored.Starred));
        Assert.Single(f.Data.GetDataStateTasks()!, row => row.Id == id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARejectedNameRenewsItsChildStampAfterStay(bool context)
    {
        using var f = new EditFixture();
        var parent = context ? "context" : "project";
        if (context) (f.Account.Tasks[0].ContextId, f.Account.Tasks[0].ContextName) = (1, f.StoredCollectionName(true));
        else (f.Account.Tasks[0].ProjectId, f.Account.Tasks[0].ProjectName) = (1, f.StoredCollectionName(false));
        await f.SignIn();
        var writes = new List<object>();
        f.Api.RecordPut = writes.Add;
        f.Wire.ReplyBeforeSend = (request, _) => Task.FromResult<HttpStatusCode?>(
            request.RequestUri!.AbsolutePath == $"/api/{parent}/put" ? HttpStatusCode.BadRequest : null);

        f.Save(f.Collection(context), "Office");
        Assert.False(await f.FinalSave(() => Task.FromResult(false), null));
        var firstStamp = Assert.IsType<TaskModel>(Assert.Single(writes)).ServerLastUpdated;
        writes.Clear();
        f.Wire.ReplyBeforeSend = null;
        Assert.True(await f.Sync.TrySync());
        Assert.Equal(2, writes.Count);
        Assert.True(Assert.IsType<TaskModel>(writes[0]).ServerLastUpdated > firstStamp);
        Assert.Equal("Office", f.StoredCollectionName(context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalSaveRenewsTheChildStampAfterATransientRenameFailure(bool context)
    {
        using var f = new EditFixture();
        var parent = context ? "context" : "project";
        if (context) f.Account.Tasks[0].ContextId = 1;
        else f.Account.Tasks[0].ProjectId = 1;
        await f.SignIn();
        f.DispatchSyncManually();
        var stamps = new List<DateTimeOffset>();
        f.Api.RecordPut = body => { if (body is TaskModel task) stamps.Add(task.ServerLastUpdated); };
        int attempts = 0;
        f.Wire.ReplyBeforeSend = (request, _) => Task.FromResult<HttpStatusCode?>(
            request.RequestUri!.AbsolutePath == $"/api/{parent}/put" && ++attempts == 1
                ? HttpStatusCode.ServiceUnavailable : null);
        using var rename = f.Save(f.Collection(context), "Office");

        Assert.True(await f.FinalSave(() => Task.FromResult(false), null));

        Assert.Equal(2, attempts);
        Assert.Equal(2, stamps.Count);
        Assert.True(stamps[0] < stamps[1]);
        Assert.Equal("Office", f.StoredCollectionName(context));
        Assert.False(f.Sync.SaveSnapshot.Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndingAFailedRecompletionAllowsOtherWritesToRetry(bool deletedRemotely)
    {
        using var f = new EditFixture();
        f.Account.Tasks[0].Completed = true;
        f.Account.Tasks[0].DateCompleted = DateTime.UtcNow.AddDays(-1);
        await f.SignIn();
        f.DispatchSyncManually();
        Edit(f, f.Task(), row => row.Completed = false);
        Edit(f, f.Task(), row => row.Completed = true);
        int puts = 0;
        f.Wire.ReplyBeforeSend = (request, _) => Task.FromResult<HttpStatusCode?>(
            request.Method == HttpMethod.Put && ++puts == 2 ? HttpStatusCode.ServiceUnavailable : null);
        Assert.False(await f.FinalSave(() => Task.FromResult(false), null));
        Assert.NotNull(f.State.GetSession().FailedCompletion);

        if (deletedRemotely) f.Account.Tasks.RemoveAll(row => row.Id == 1);
        else f.Data.DeleteTask(f.Task());
        Assert.True(await f.Sync.TrySync());
        Assert.False(f.Sync.SaveSnapshot.Pending);

        f.Data.AddTask(new() { TaskName = "New task" });
        int posts = 0;
        f.Wire.ReplyBeforeSend = (request, _) => Task.FromResult<HttpStatusCode?>(
            request.Method == HttpMethod.Post && ++posts == 1 ? HttpStatusCode.ServiceUnavailable : null);
        Assert.True(await f.FinalSave(() => Task.FromResult(false), null));
        Assert.Equal(2, posts);
        Assert.Single(f.Account.Tasks, row => row.TaskName == "New task");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SigningOutAnywayRetriesAFailedRecompletionFromAFreshRow(bool failLookup)
    {
        using var f = new EditFixture();
        var task = f.Account.Tasks[0];
        task.Completed = true;
        var oldDate = DateTime.UtcNow.AddDays(-2);
        task.DateCompleted = oldDate;
        await f.SignIn();
        Edit(f, f.Task(), row => row.Completed = false);
        Edit(f, f.Task(), row => row.Completed = true);

        var requests = new List<string>();
        int gets = 0;
        int puts = 0;
        f.Wire.ReplyBeforeSend = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/task/GetTaskById/1")
            {
                requests.Add("GET");
                return Task.FromResult<HttpStatusCode?>(++gets == 2 && failLookup ? HttpStatusCode.ServiceUnavailable : null);
            }
            if (path != "/api/task/put") return Task.FromResult<HttpStatusCode?>(null);
            requests.Add("PUT");
            return Task.FromResult<HttpStatusCode?>(++puts == 2 && !failLookup ? HttpStatusCode.ServiceUnavailable : null);
        };

        var concurrentDueDate = DateTime.Today.AddDays(3);
        Assert.True(await f.FinalSave(() =>
        {
            var reopened = f.Account.Tasks.Single(row => row.Id == 1);
            Assert.False(reopened.Completed);
            Assert.Null(reopened.DateCompleted);
            reopened.DueDate = concurrentDueDate;
            return Task.FromResult(true);
        }, null));
        f.Data.ResetDataStateOnLogout();

        Assert.Equal(failLookup ? new[] { "GET", "PUT", "GET", "GET", "PUT" } :
            new[] { "GET", "PUT", "GET", "PUT", "GET", "PUT" }, requests);
        var stored = f.Account.Tasks.Single(row => row.Id == 1);
        Assert.True(stored.Completed);
        Assert.True(stored.DateCompleted > oldDate);
        Assert.Equal(concurrentDueDate, stored.DueDate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenamingASavedParentStampsTheSavedChildAndLeavesThePostingDraftAlone(bool context)
    {
        using var f = new EditFixture();
        var name = f.StoredCollectionName(context);
        if (context) (f.Account.Tasks[0].ContextId, f.Account.Tasks[0].ContextName) = (1, name);
        else (f.Account.Tasks[0].ProjectId, f.Account.Tasks[0].ProjectName) = (1, name);
        await f.SignIn();
        f.Data.AddTask(new() { TaskName = "  Remember  ", ProjectName = context ? null : name, ContextName = context ? name : null });
        var writes = new List<TaskModel>();
        f.Api.RecordPut = body => { if (body is TaskModel task) writes.Add(task); };

        using var held = f.Api.Hold("task", "Post");
        var sync = f.Sync.TrySync();
        await held.Arrived;
        await f.Data.FetchRemoteTaskData();
        using var rename = f.Save(f.Collection(context), "Office");
        var renameTime = rename!.Change.MadeAt;
        held.Release();
        Assert.True(await sync);
        Assert.True(await f.Sync.TrySync());

        var stamp = Assert.Single(writes);
        Assert.Equal(1, stamp.Id);
        Assert.Equal(renameTime, stamp.ClientLastUpdated);
        Assert.Contains(f.Account.Tasks, task => task.TaskName == "  Remember  ");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARejectedAssignmentClearsOnlyAConfirmedMissingParent(bool lookupFails)
    {
        using var f = new EditFixture();
        var current = f.Account.Tasks[0];
        current.ContextId = 1;
        current.ContextName = f.StoredCollectionName(true);
        current.ContextIndex = 0;
        await f.SignIn();
        var projectName = f.StoredCollectionName(false);
        f.Account.Projects.Clear();
        Edit(f, f.Task(), task => task.ProjectName = projectName);
        Edit(f, f.Task(), task => task.TaskName = "Keep the name");

        var requests = new List<string>();
        var sends = new List<TaskModel>();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        f.Wire.ReplyBeforeSend = async (request, token) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Put && path == "/api/task/put")
            {
                var body = await request.Content!.ReadAsStringAsync(token);
                var task = JsonSerializer.Deserialize<TaskModel>(body, json)!;
                sends.Add(task);
                requests.Add($"PUT {task.ProjectId}/{task.ContextId}");
                return task.ProjectId.HasValue ? HttpStatusCode.BadRequest : null;
            }
            if (path == "/api/project/GetProjectById/1")
            {
                requests.Add("GET project 1");
                return lookupFails ? HttpStatusCode.ServiceUnavailable : null;
            }
            return null;
        };

        Assert.Equal(!lookupFails, await f.Sync.TrySync());
        var stored = f.Account.Tasks.Single(task => task.Id == 1);
        if (lookupFails)
        {
            Assert.All(requests.Where(request => request.StartsWith("PUT", StringComparison.Ordinal)),
                request => Assert.Equal("PUT 1/1", request));
            Assert.Equal(current.TaskName, stored.TaskName);
            return;
        }
        Assert.Equal(new[] { "PUT 1/1", "GET project 1", "PUT /1" }, requests);
        Assert.Collection(sends,
            sent => Assert.Equal(("Keep the name", 1, 0, 1, 0),
                (sent.TaskName, sent.ProjectId, sent.ProjectIndex, sent.ContextId, sent.ContextIndex)),
            sent => Assert.Equal(("Keep the name", null, null, 1, 0),
                (sent.TaskName, sent.ProjectId, sent.ProjectIndex, sent.ContextId, sent.ContextIndex)));
        Assert.Equal(("Keep the name", null, null, 1, 0),
            (stored.TaskName, stored.ProjectId, stored.ProjectIndex, stored.ContextId, stored.ContextIndex));
        Assert.Equal(0, sends[1].InboxIndex);
        Assert.Equal(0, stored.InboxIndex);
    }

    [Fact]
    public async Task TwoRejectedReplacementsAppendAtDifferentInboxRanks()
    {
        using var f = new EditFixture();
        f.Account.Projects.Add(new() { Id = 2, ProjectName = "Replacement", OrderIndex = 1 });
        foreach (var task in f.Account.Tasks)
            (task.ProjectId, task.ContextId, task.InboxIndex) = (1, 1, null);
        f.Account.Tasks.Add(new() { Id = 3, TaskName = "Already in Inbox", InboxIndex = 4 });
        await f.SignIn();

        foreach (var task in f.Data.GetDataStateTasks()!.Where(task => task.ProjectId == 1))
        {
            using var edit = f.Data.CaptureTaskAssignment(task, true, 2);
            f.Admit(edit);
        }
        f.Account.Projects.RemoveAll(project => project.Id == 2);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        f.Wire.ReplyBeforeSend = async (request, token) =>
        {
            if (request.Method != HttpMethod.Put || request.RequestUri!.AbsolutePath != "/api/task/put")
                return null;
            var body = await request.Content!.ReadAsStringAsync(token);
            var task = JsonSerializer.Deserialize<TaskModel>(body, json)!;
            return task.ProjectId == 2 ? HttpStatusCode.BadRequest : null;
        };

        Assert.True(await f.Sync.TrySync());
        var recovered = f.Account.Tasks.Where(task => task.Id != 3).ToArray();
        Assert.All(recovered, task =>
        {
            Assert.Null(task.ProjectId);
            Assert.Equal(1, task.ContextId);
        });
        Assert.Equal(4, f.Account.Tasks.Single(task => task.Id == 3).InboxIndex);
        Assert.Equal(new int?[] { 5, 6 }, recovered.Select(task => task.InboxIndex).Order());
    }

    [Theory]
    [InlineData("reopened")]
    [InlineData("completion date")]
    [InlineData("membership")]
    [InlineData("unchanged")]
    public async Task AutomaticCleanupUsesFreshCompletionAndMembership(string remoteChange)
    {
        using var f = new EditFixture();
        f.Account.Settings.CleanUpImmediately = true;
        var stored = f.Account.Tasks[0];
        stored.Completed = true;
        stored.DateCompleted = DateTime.UtcNow.AddDays(-2);
        await f.SignIn();
        Edit(f, f.Task(), task => task.TaskName = "Keep my rename");
        switch (remoteChange)
        {
            case "reopened":
                stored.Completed = false;
                stored.DateCompleted = null;
                break;
            case "completion date":
                stored.DateCompleted = DateTime.UtcNow.AddDays(-1);
                break;
            case "membership":
                stored.ProjectId = 1;
                stored.ProjectIndex = 0;
                break;
        }

        var writes = new List<TaskModel>();
        f.Api.RecordPut = row => writes.Add(Assert.IsType<TaskModel>(row));
        Assert.True(await f.Sync.TrySync());
        var sent = Assert.Single(writes);
        Assert.Equal("Keep my rename", sent.TaskName);
        Assert.Equal(remoteChange == "unchanged", sent.CleanedUp);
        Assert.Equal(remoteChange == "unchanged" ? null : 0, sent.InboxIndex);
        Assert.Equal(stored.ProjectIndex, sent.ProjectIndex);
    }

    [Fact]
    public async Task ImmediateCleanupDoesNotClearRanksFromAChangedMembership()
    {
        using var f = new EditFixture();
        f.Account.Settings.CleanUpImmediately = true;
        var stored = f.Account.Tasks[0];
        stored.ProjectId = 1;
        stored.ProjectIndex = 0;
        await f.SignIn();

        using var done = f.Data.CaptureTaskField(f.Task(), nameof(TaskModel.Completed), true);
        f.Admit(done);
        Assert.True(f.Task().CleanedUp);
        (stored.ProjectId, stored.ProjectIndex) = (null, null);
        (stored.ContextId, stored.ContextIndex, stored.InboxIndex) = (1, 3, 4);
        var sent = new List<TaskModel>();
        f.Api.RecordPut = write => sent.Add(Assert.IsType<TaskModel>(write));

        Assert.True(await f.Sync.TrySync());
        var checkOff = Assert.Single(sent);
        Assert.True(checkOff.Completed);
        Assert.False(checkOff.CleanedUp);
        Assert.Equal((1, 3, 4), (checkOff.ContextId, checkOff.ContextIndex, checkOff.InboxIndex));
    }

    private static void Edit(EditFixture f, TaskDisplayModel row, Action<TaskDisplayModel> action)
    {
        using var edit = f.Change(row, () => action(row));
        f.Admit(edit);
        f.Data.UpdateTaskData(row);
    }
}
