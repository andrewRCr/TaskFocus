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
        using var first = f.Data.CaptureTaskField(task, nameof(task.TaskName), "First");
        f.Admit(first);
        var sent = new List<TaskModel>();
        f.Api.RecordPut = body => sent.Add(Assert.IsType<TaskModel>(body));
        using var held = f.Api.Hold("task", "Put");
        var syncing = f.Sync.TrySync();
        await held.Arrived;
        var laterField = sameField ? nameof(task.TaskName) : nameof(task.Starred);
        object laterValue = sameField ? "Second" : true;
        using var later = f.Data.CaptureTaskField(task, laterField, laterValue);
        f.Admit(later);
        held.Release();

        Assert.True(await syncing);
        if (sameField) f.AssertPending((laterField, laterValue));
        else f.AssertPending((laterField, laterValue), (nameof(task.TodayIndex), 0));
        Assert.Single(f.State.GetChangedTaskData());
        var stored = f.Account.Tasks.Single(row => row.Id == task.Id);
        var firstBody = Assert.Single(sent);
        Assert.Equal(first!.Change.MadeAt, firstBody.ClientLastUpdated);
        Assert.Equal(firstBody.ServerLastUpdated, stored.ServerLastUpdated);
        Assert.Equal(("First", false), (stored.TaskName, stored.Starred));
        Assert.Equal((sameField ? "Second" : "First", !sameField), (f.Task().TaskName, f.Task().Starred));
        Assert.True(await f.Sync.SaveBeforeLeavingAsync(() => Task.FromResult(false)));
        f.AssertPending();
        Assert.Equal(2, sent.Count);
        Assert.Equal(later!.Change.MadeAt, sent[1].ClientLastUpdated);
        Assert.Equal((sameField ? "Second" : "First", !sameField), (sent[1].TaskName, sent[1].Starred));
        Assert.Equal((sent[1].TaskName, sent[1].Starred), (f.Account.Tasks.Single(row => row.Id == task.Id).TaskName,
            f.Account.Tasks.Single(row => row.Id == task.Id).Starred));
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
        if (posted) f.Data.AddContext(new() { ContextName = "Draft" });
        var running = posted ? f.State.GetSession().ActiveSync! : f.Sync.TrySync();
        await hold.Arrived;
        if (!posted) f.Data.AddContext(new() { ContextName = "Draft" });
        var draft = f.Data.GetDataStateContexts()!.Single(c => c.Id == null);
        var oldId = draft.TempLocalId;
        f.Save(draft, "Old edit");
        var late = f.Submit(draft, "Late edit");
        f.Data.DeleteContext(draft);
        if (posted) f.AssertPending();
        else
        {
            var pending = Assert.Single(f.State.GetSession().PendingFields);
            Assert.Equal((1, nameof(TaskModel.TaskName), "Earlier write"), (pending.RowId, pending.Field, pending.Value));
            Assert.True(late!.Row.Ended);
        }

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
    public async Task AReplyAfterStayKeepsALaterDeleteAndRespectsTheRowsSyncRules(string kind, bool delete)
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

        Assert.Equal(delete ? 2 : 3, f.Api.Writes.Count(w => w.Contains(":PUT:")));
        Assert.Equal(delete ? 1 : 0, f.Api.Writes.Count(w => w.Contains(":DELETE:")));
        if (delete) return;
        if (kind == "task")
        {
            Assert.Equal(new[] { "First", "First", "After staying" }, f.Api.TaskPuts);
            Assert.Equal("After staying", f.Account.Tasks.Single(t => t.Id == 1).TaskName);
            return;
        }

        Assert.Equal("After staying", f.StoredCollectionName(isContext));
        for (int attempt = 0; attempt < 2; attempt++)
        {
            f.Save(f.Collection(isContext), "After staying");
            f.AssertPending();
            Assert.True(await f.Sync.TrySync());
            Assert.Equal(3, f.Api.Writes.Count);
        }
        Assert.Equal("After staying", f.StoredCollectionName(isContext));
        f.Save(f.Collection(isContext), "Another edit");
        f.AssertPending((EditFixture.NameField(isContext), "Another edit"));
        Assert.True(await f.Sync.TrySync());
        f.AssertPending();
        Assert.Equal(4, f.Api.Writes.Count);
        Assert.Equal("Another edit", f.StoredCollectionName(isContext));
    }

    [Fact]
    public async Task AWaitingNameIsSavedWhenItsCallbackIsAdmitted()
    {
        using var f = new EditFixture();
        await f.SignIn();
        var row = f.Task();
        using var first = f.Data.CaptureTaskField(row, nameof(row.TaskName), "Winner");
        f.Admit(first);
        f.Wire.LoseNextPut = "/api/task/put";
        Assert.False(await f.Sync.TrySync());
        using var held = f.Api.Hold("task", "Put");
        var choice = new TaskCompletionSource<bool>();
        var leaving = f.Sync.SaveBeforeLeavingAsync(() => choice.Task, false, Task.CompletedTask);
        await held.Arrived;
        var draining = f.State.GetSession().ActiveSync!;
        choice.SetResult(false);
        Assert.False(await leaving);

        using var waiting = f.Data.CaptureTaskField(row, nameof(row.TaskName), "After staying");
        using var star = f.Data.CaptureTaskField(row, nameof(row.Starred), true);
        f.Admit(star);
        f.AssertPending((nameof(row.TaskName), "Winner"), (nameof(row.Starred), true), (nameof(row.TodayIndex), 0));
        held.Release();
        Assert.True(await draining);
        Assert.Equal(new[] { "Winner", "Winner", "Winner" }, f.Api.TaskPuts);
        Assert.True(f.Account.Tasks.Single(task => task.Id == row.Id).Starred);
        Assert.Empty(f.State.GetChangedTaskData());
        f.AssertPending();

        var revision = f.Revision;
        f.Admit(waiting);
        f.AssertPending((nameof(row.TaskName), "After staying"));
        Assert.Equal(revision + 1, f.Revision);
        Assert.Equal("After staying", f.Task().TaskName);
        Assert.True(await f.Sync.TrySync());
        Assert.Equal(new[] { "Winner", "Winner", "Winner", "After staying" }, f.Api.TaskPuts);
        var stored = f.Account.Tasks.Single(task => task.Id == row.Id);
        Assert.Equal(("After staying", true), (stored.TaskName, stored.Starred));
        Assert.Empty(f.State.GetChangedTaskData());
        f.AssertPending();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FirstSaveAfterAcknowledgementComparesWithTheInstalledName(bool context, bool reuseFirstName)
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
        Assert.Equal("Another name", f.StoredCollectionName(context));
        Assert.Equal(3, f.Api.Writes.Count);
        f.AssertPending();

        f.Save(f.Collection(context), reuseFirstName ? "Winner" : "Another name");
        if (reuseFirstName) f.AssertPending((EditFixture.NameField(context), "Winner"));
        else f.AssertPending();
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

    [Theory]
    [InlineData(0)]
    [InlineData(null)]
    public async Task ReopeningAndRenamingACleanedUpTaskKeepsItVisible(int? oldInboxIndex)
    {
        using var f = new EditFixture();
        var seed = f.Account.Tasks.Single(t => t.Id == 1);
        seed.Completed = seed.CleanedUp = true;
        seed.DateCompleted = DateTime.UtcNow.AddDays(-10);
        seed.InboxIndex = oldInboxIndex;
        await f.SignIn();
        var task = f.Task();
        using var reopen = f.Data.CaptureTaskField(task, nameof(task.Completed), false);
        f.Admit(reopen);
        f.AssertPending((nameof(task.Completed), false), (nameof(task.CleanedUp), false),
            (nameof(task.DateCompleted), null), (nameof(task.InboxIndex), 2));
        Assert.Equal((false, false, null, 2), (task.Completed, task.CleanedUp, task.DateCompleted, task.InboxIndex));
        Assert.True(await f.Sync.TrySync());
        var reopened = f.Account.Tasks.Single(row => row.Id == task.Id);
        Assert.Equal((false, false, null, 2), (reopened.Completed, reopened.CleanedUp, reopened.DateCompleted, reopened.InboxIndex));
        f.AssertPending();
        task = f.Task();
        using var first = f.Data.CaptureTaskField(task, nameof(task.TaskName), "First rename");
        f.Admit(first);
        await f.Data.FetchRemoteTaskData();
        task = f.Task();
        using var second = f.Data.CaptureTaskField(task, nameof(task.TaskName), "Second rename");
        f.Admit(second);
        f.AssertPending((nameof(task.TaskName), "Second rename"));
        Assert.True(await f.Sync.TrySync());

        f.AssertPending();
        Assert.False(f.Task().CleanedUp);
        Assert.False(f.Task().Completed);
        Assert.Equal("Second rename", f.Task().TaskName);
        Assert.Equal("Second rename", f.Account.Tasks.Single(row => row.Id == task.Id).TaskName);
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

        var idField = project ? nameof(task.ProjectId) : nameof(task.ContextId);
        var nameField = project ? nameof(task.ProjectName) : nameof(task.ContextName);
        var rankField = project ? nameof(task.ProjectIndex) : nameof(task.ContextIndex);
        using var rename = f.Data.CaptureTaskField(task, nameof(task.TaskName), "Keep this rename");
        f.Admit(rename);
        string name = pending ? "Parent" : f.StoredCollectionName(!project);
        using var assignment = pending ? f.Data.CaptureTaskField(task, nameField, name)
            : f.Data.CaptureTaskAssignment(task, project, 1);
        f.Admit(assignment);
        var queued = Assert.Single(f.State.GetChangedTaskData());
        int? selectedId = pending ? null : 1;
        Assert.Equal(selectedId, queued[idField]);
        Assert.Equal((selectedId, name, 0), ((int?)task[idField], (string?)task[nameField], (int?)task[rankField]));
        if (!pending)
        {
            if (project) f.Data.DeleteProject((ProjectDisplayModel)f.Collection(false));
            else f.Data.DeleteContext((ContextDisplayModel)f.Collection(true));
            Assert.Null(queued[idField]);
        }
        f.AssertPending((nameof(task.TaskName), "Keep this rename"), (idField, null),
            (nameField, pending ? name : null), (rankField, pending ? 0 : null));
        Assert.Equal((null, pending ? name : null, pending ? 0 : null),
            ((int?)task[idField], (string?)task[nameField], (int?)task[rankField]));
        held.Release();
        Assert.True(await f.Sync.TrySync());

        var stored = f.Account.Tasks.Single(row => row.Id == 1);
        Assert.Equal("Keep this rename", stored.TaskName);
        int? expectedId = pending ? (project
            ? f.Account.Projects.Single(row => row.ProjectName == name).Id
            : f.Account.Contexts.Single(row => row.ContextName == name).Id) : null;
        Assert.Equal(expectedId, project ? stored.ProjectId : stored.ContextId);
        Assert.Equal(pending ? 0 : (int?)null, project ? stored.ProjectIndex : stored.ContextIndex);
        f.AssertPending();
    }

    [Fact]
    public async Task AReorderAndUnstarKeepTheOtherTasksRank()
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
        var ranks = f.Data.CaptureTaskRanks(nameof(first.TodayIndex), [(second, 0), (first, 1)]);
        f.Data.AdmitTaskRanks(ranks);
        foreach (var rank in ranks) rank?.Dispose();
        f.AssertPending((nameof(first.TodayIndex), 1), (nameof(second.TodayIndex), 0));
        using var unstar = f.Data.CaptureTaskField(first, nameof(first.Starred), false);
        f.Admit(unstar);
        f.AssertPending((nameof(first.Starred), false), (nameof(first.TodayIndex), null), (nameof(second.TodayIndex), 0));
        Assert.Equal((false, null, 0), (first.Starred, first.TodayIndex, second.TodayIndex));
        Assert.True(await f.Sync.TrySync());
        Assert.Null(f.Account.Tasks.Single(row => row.Id == 1).TodayIndex);
        Assert.Equal(0, f.Account.Tasks.Single(row => row.Id == 2).TodayIndex);
        Assert.False(f.Task().Starred);
        f.AssertPending();
    }
}
