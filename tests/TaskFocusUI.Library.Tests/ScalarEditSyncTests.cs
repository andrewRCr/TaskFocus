using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class ScalarEditSyncTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClientReplyRetiresTheFieldsItCarriedAndLeavesTheLaterEdit(bool sameField)
    {
        using var f = new EditFixture();
        await f.SignIn();
        var task = f.Task();
        f.Admit(f.Change(task, () => task.TaskName = "First"));
        f.Data.UpdateTaskData(task);
        using var held = f.Api.Hold("task", "Put");
        var syncing = f.Sync.TrySync();
        await held.Arrived;
        var laterField = sameField ? nameof(task.TaskName) : nameof(task.Starred);
        object laterValue = sameField ? "Second" : true;
        f.Admit(f.Change(task, () =>
        {
            if (sameField) task.TaskName = "Second";
            else task.Starred = true;
        }));
        f.Data.UpdateTaskData(task);
        held.Release();

        Assert.True(await syncing);
        f.AssertPending((laterField, laterValue));
        var queued = Assert.Single(f.State.GetChangedTaskData());
        var stored = f.Account.Tasks.Single(row => row.Id == task.Id);
        Assert.Equal(stored.ServerLastUpdated, queued.ServerLastUpdated);
        Assert.Equal("First", stored.TaskName);
        Assert.False(stored.Starred);
        Assert.True(await f.Sync.SaveBeforeLeavingAsync(() => Task.FromResult(false)));
        f.AssertPending();
        Assert.Equal(2, f.Api.TaskPuts.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletingANewContextDropsItsRecordsBeforeItsTemporaryIdIsReused(bool posted)
    {
        using var f = new EditFixture();
        await f.SignIn();
        if (!posted)
        {
            f.Task().TaskName = "Earlier write";
            f.Data.UpdateTaskData(f.Task());
        }
        using var hold = posted ? f.Api.Hold("context", "PostWithResult") : f.Api.Hold("task", "GetTaskById");
        f.Data.AddContext(new() { ContextName = "Draft" });
        var running = f.State.GetSession().ActiveSync!;
        await hold.Arrived;
        var draft = f.Data.GetDataStateContexts()!.Single(c => c.Id == null);
        var oldId = draft.TempLocalId;
        f.Save(draft, "Old edit");
        var late = f.Submit(draft, "Late edit");
        f.Data.DeleteContext(draft);
        f.AssertPending();

        hold.Release();
        Assert.True(await running);
        Assert.True(await f.Sync.TrySync());
        Assert.Single(f.Account.Contexts);

        using var second = f.Api.Hold("context", "PostWithResult");
        f.Data.AddContext(new() { ContextName = "New draft" });
        await second.Arrived;
        var newDraft = f.Data.GetDataStateContexts()!.Single(c => c.Id == null);
        Assert.Equal(oldId, newDraft.TempLocalId);
        f.Admit(late);
        f.AssertPending();
        f.Save(newDraft, "New edit");
        f.AssertPending((nameof(newDraft.ContextName), "New edit"));
        second.Release();
        Assert.True(await f.Sync.TrySync());
        f.AssertPending();
        Assert.Contains(f.Account.Contexts, row => row.ContextName == "New edit");
    }

    [Fact]
    public async Task DiscardingAWriteKeepsItsLateReplyOutOfTheNextSignInWithTheSameAccount()
    {
        using var f = new EditFixture();
        await f.SignIn();
        var task = f.Task();
        f.Admit(f.Change(task, () => task.TaskName = "Original write"));
        f.Data.UpdateTaskData(task);
        using var held = f.Api.Hold("task", "Put");
        var running = f.Sync.TrySync();
        await held.Arrived;
        f.Admit(f.Change(task, () => task.TaskName = "Discard me"));
        f.Data.UpdateTaskData(task);
        Assert.True(await f.Sync.SaveBeforeLeavingAsync(() => Task.FromResult(true), false, Task.CompletedTask));

        f.Data.ResetDataStateOnLogout();
        f.Authorization = "second";
        await f.SignIn();
        f.AssertPending();
        f.Data.ResetDataStateOnLogout();
        f.Authorization = "first";
        await f.SignIn();
        var returned = f.Task();
        f.Admit(f.Change(returned, () => returned.TaskName = "New session"));
        f.Data.UpdateTaskData(returned);
        held.Release();
        Assert.False(await running);
        f.AssertPending((nameof(returned.TaskName), "New session"));
        Assert.True(await f.Sync.TrySync());
        f.AssertPending();
    }

    [Theory]
    [InlineData("task", false)]
    [InlineData("task", true)]
    [InlineData("project", false)]
    [InlineData("project", true)]
    [InlineData("context", false)]
    [InlineData("context", true)]
    public async Task AServerWinnerConsumesQueuedEditsAfterStayAndKeepsALaterDelete(string kind, bool delete)
    {
        using var f = new EditFixture();
        await f.SignIn();
        bool isContext = kind == "context";
        var task = f.Task();
        object current = kind == "task" ? task : f.Collection(isContext);
        void Rename(string name)
        {
            if (current is TaskDisplayModel row)
            {
                f.Admit(f.Change(row, () => row.TaskName = name));
                f.Data.UpdateTaskData(row);
            }
            else f.Save((ICollectionDisplayModel)current, name);
        }

        Rename("First");
        f.Wire.LoseNextPut = $"/api/{kind}/put";
        Assert.False(await f.Sync.TrySync());
        Assert.Single(f.Api.Writes);
        using var held = f.Api.Hold(kind, "Put");
        var choice = new TaskCompletionSource<bool>();
        var leaving = f.Sync.SaveBeforeLeavingAsync(() => choice.Task, false, Task.CompletedTask);
        await held.Arrived;
        var draining = f.State.GetSession().ActiveSync!;
        choice.SetResult(false);
        Assert.False(await leaving);
        Rename("After staying");
        f.AssertPending((kind == "task" ? nameof(task.TaskName) : EditFixture.NameField(isContext), "After staying"));
        if (delete)
        {
            if (current is TaskDisplayModel t) f.Data.DeleteTask(t);
            else if (current is ProjectDisplayModel p) f.Data.DeleteProject(p);
            else f.Data.DeleteContext((ContextDisplayModel)current);
        }
        held.Release();
        Assert.True(await draining);
        if (delete || kind == "task") Assert.True(await f.Sync.TrySync());
        f.AssertPending();

        Assert.Equal(2, f.Api.Writes.Count(w => w.Contains(":PUT:")));
        Assert.Equal(delete ? 1 : 0, f.Api.Writes.Count(w => w.Contains(":DELETE:")));
        if (delete) return;
        if (kind == "task")
        {
            Assert.Equal(new[] { "First", "First" }, f.Api.TaskPuts);
            Assert.Equal("First", f.Account.Tasks.Single(t => t.Id == 1).TaskName);
            return;
        }

        Assert.Equal("First", f.StoredCollectionName(isContext));
        var page = f.Collection(isContext);
        f.Save(page, "First");
        f.AssertPending();
        Assert.True(await f.Sync.TrySync());
        Assert.Equal(3, f.Api.Writes.Count);
        f.Save(f.Collection(isContext), "First");
        f.AssertPending();
        Assert.True(await f.Sync.TrySync());
        var count = isContext ? 4 : 3;
        Assert.Equal(count, f.Api.Writes.Count);
        Assert.Equal("First", f.StoredCollectionName(isContext));
        f.Save(f.Collection(isContext), "After staying");
        f.AssertPending((EditFixture.NameField(isContext), "After staying"));
        Assert.True(await f.Sync.TrySync());
        f.AssertPending();
        Assert.Equal(count + 1, f.Api.Writes.Count);
        Assert.Equal("After staying", f.StoredCollectionName(isContext));
    }

    [Fact]
    public async Task AServerWinnerConsumesAQueuedNameWhoseCallbackIsStillWaiting()
    {
        using var f = new EditFixture();
        await f.SignIn();
        var row = f.Task();
        using var first = f.Change(row, () => row.TaskName = "Winner");
        f.Admit(first);
        f.Data.UpdateTaskData(row);
        f.Wire.LoseNextPut = "/api/task/put";
        Assert.False(await f.Sync.TrySync());
        using var held = f.Api.Hold("task", "Put");
        var choice = new TaskCompletionSource<bool>();
        var leaving = f.Sync.SaveBeforeLeavingAsync(() => choice.Task, false, Task.CompletedTask);
        await held.Arrived;
        var draining = f.State.GetSession().ActiveSync!;
        choice.SetResult(false);
        Assert.False(await leaving);

        using var waiting = f.Change(row, () => row.TaskName = "After staying");
        using var star = f.Change(row, () => row.Starred = true);
        f.Admit(star);
        f.Data.UpdateTaskData(row);
        Assert.Equal("After staying", Assert.Single(f.State.GetChangedTaskData()).TaskName);
        held.Release();
        Assert.True(await draining);
        Assert.Equal(new[] { "Winner", "Winner" }, f.Api.TaskPuts);
        Assert.Empty(f.State.GetChangedTaskData());
        f.AssertPending();

        var revision = f.Revision;
        f.Admit(waiting);
        f.Data.UpdateTaskData(row);
        Assert.Empty(f.State.GetChangedTaskData());
        f.AssertPending();
        Assert.Equal(revision, f.Revision);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FirstSaveAfterAConflictComparesWithTheInstalledName(bool context, bool reuseWinner)
    {
        using var f = new EditFixture();
        await f.SignIn();
        var row = f.Collection(context);
        string kind = context ? "context" : "project";
        f.Save(row, "Winner");
        f.Wire.LoseNextPut = $"/api/{kind}/put";
        Assert.False(await f.Sync.TrySync());
        using var held = f.Api.Hold(kind, "Put");
        var choice = new TaskCompletionSource<bool>();
        var leaving = f.Sync.SaveBeforeLeavingAsync(() => choice.Task, false, Task.CompletedTask);
        await held.Arrived;
        var draining = f.State.GetSession().ActiveSync!;
        choice.SetResult(false);
        Assert.False(await leaving);
        f.Save(row, "Another name");
        held.Release();
        Assert.True(await draining);
        Assert.Equal("Winner", f.StoredCollectionName(context));
        Assert.Equal(2, f.Api.Writes.Count);
        f.AssertPending();

        f.Save(f.Collection(context), reuseWinner ? "Winner" : "Another name");
        if (reuseWinner) f.AssertPending();
        else f.AssertPending((EditFixture.NameField(context), "Another name"));
    }

    [Theory]
    [InlineData("user", "GetCurrentUser")]
    [InlineData("settings", "GetCurrentUserSettings")]
    public async Task AServerWinnerOnLookupDiscardsTheFieldsWithoutAPut(string kind, string lookup)
    {
        using var f = new EditFixture();
        await f.SignIn();
        var user = f.Data.GetDataStateCurrentUser()!;
        var settings = f.Data.GetDataStateUserSettings()!;
        void Edit(int value)
        {
            if (kind == "user")
            {
                f.Admit(f.Change(user, () => user.FirstName = value.ToString()));
                f.Data.UpdateUserNameData(user);
            }
            else
            {
                f.Admit(f.Change(settings, () => settings.DeleteDelayDays = value));
                f.Data.UpdateSettingsData(settings);
            }
        }
        Edit(41);
        var stamp = DateTimeOffset.Now.AddDays(1);
        f.Account.User.FirstName = "45";
        f.Account.User.ClientLastUpdated = f.Account.User.ServerLastUpdated = stamp;
        f.Account.Settings.DeleteDelayDays = 45;
        f.Account.Settings.ClientLastUpdated = f.Account.Settings.ServerLastUpdated = stamp;
        using var held = f.Api.Hold("user", lookup);
        var saving = f.Sync.TrySync();
        await held.Arrived;
        Edit(42);
        if (kind == "user") f.AssertPending((nameof(user.FirstName), "42"));
        else f.AssertPending((nameof(settings.DeleteDelayDays), 42));
        held.Release();
        Assert.True(await saving);

        f.AssertPending();
        Assert.Empty(f.Api.Writes);
        Assert.Equal("45", f.Data.GetDataStateCurrentUser()!.FirstName);
        Assert.Equal(45, f.Data.GetDataStateUserSettings()!.DeleteDelayDays);
    }

    [Fact]
    public async Task ReopeningAndRenamingACleanedUpTaskKeepsItVisible()
    {
        using var f = new EditFixture();
        var seed = f.Account.Tasks.Single(t => t.Id == 1);
        seed.Completed = seed.CleanedUp = true;
        seed.DateCompleted = DateTime.UtcNow.AddDays(-10);
        await f.SignIn();
        var task = f.Task();
        f.Admit(f.Change(task, () => task.Completed = false));
        f.Data.UpdateTaskData(task);
        f.AssertPending((nameof(task.Completed), false));
        Assert.True(await f.Sync.TrySync());
        f.AssertPending();
        task = f.Task();
        f.Admit(f.Change(task, () => task.TaskName = "First rename"));
        f.Data.UpdateTaskData(task);
        await f.Data.FetchRemoteTaskData();
        task = f.Task();
        f.Admit(f.Change(task, () => task.TaskName = "Second rename"));
        f.Data.UpdateTaskData(task);
        f.AssertPending((nameof(task.TaskName), "Second rename"));
        Assert.True(await f.Sync.TrySync());

        f.AssertPending();
        Assert.False(f.Task().CleanedUp);
        Assert.False(f.Task().Completed);
        Assert.Equal("Second rename", f.Task().TaskName);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task ChangingTaskMembershipLeavesTheIndependentRenameRecorded(bool project, bool pending)
    {
        using var f = new EditFixture();
        await f.SignIn();
        var task = f.Task();
        using var held = f.Api.Hold(project ? "project" : "context", project ? "Post" : "PostWithResult");
        if (pending)
        {
            if (project) f.Data.AddProject(new() { ProjectName = "Parent" });
            else f.Data.AddContext(new() { ContextName = "Parent" });
            await held.Arrived;
        }

        f.Admit(f.Change(task, () => task.TaskName = "Keep this rename"));
        f.Data.UpdateTaskData(task);
        string name = pending ? "Parent" : f.StoredCollectionName(!project);
        f.Admit(f.Change(task, () =>
        {
            if (project) task.ProjectName = name;
            else task.ContextName = name;
        }));
        f.Data.UpdateTaskData(task);
        var queued = Assert.Single(f.State.GetChangedTaskData());
        Assert.Equal(pending ? (int?)null : 1, project ? queued.ProjectId : queued.ContextId);
        if (!pending)
        {
            if (project) f.Data.DeleteProject((ProjectDisplayModel)f.Collection(false));
            else f.Data.DeleteContext((ContextDisplayModel)f.Collection(true));
            Assert.Null(project ? queued.ProjectId : queued.ContextId);
        }
        f.AssertPending((nameof(task.TaskName), "Keep this rename"));
        held.Release();
        Assert.True(await f.Sync.TrySync());

        var stored = f.Account.Tasks.Single(row => row.Id == 1);
        Assert.Equal("Keep this rename", stored.TaskName);
        Assert.Null(project ? stored.ProjectId : stored.ContextId);
        f.AssertPending();
    }

    [Fact]
    public async Task AReorderAndUnstarRetainOnlyTheStarEdit()
    {
        using var f = new EditFixture();
        foreach (var task in f.Account.Tasks)
        {
            task.Starred = true;
            task.TodayIndex = task.Id - 1;
        }
        await f.SignIn();
        var first = f.Task();
        var second = f.Data.GetDataStateTasks()!.Single(t => t.Id == 2);
        f.Admit(f.Change(second, () => second.TodayIndex = 0));
        f.Data.UpdateTaskData(second);
        f.Admit(f.Change(first, () => first.TodayIndex = 1));
        f.Data.UpdateTaskData(first);
        f.AssertPending();
        f.Admit(f.Change(first, () => first.Starred = false));
        f.Data.UpdateTaskData(first);
        f.AssertPending((nameof(first.Starred), false));
        Assert.Null(f.State.GetChangedTaskData().Single(row => row.Id == 1).TodayIndex);
        Assert.True(await f.Sync.TrySync());
        Assert.Null(f.Account.Tasks.Single(row => row.Id == 1).TodayIndex);
        Assert.False(f.Task().Starred);
        f.AssertPending();
    }
}
