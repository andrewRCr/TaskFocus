using System.Net;
using System.Reflection;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class PushOnlyConsistencyTests
{
    private static Task<DataSyncResult> Push(EditFixture f) =>
        (Task<DataSyncResult>)typeof(DataSyncService).GetMethod("PushSync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(f.Sync, [f.State.GetSession()])!;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChildDeletedDuringItsUnlinkLookupIsSentBeforeItsParent(bool project)
    {
        using var f = new EditFixture();
        f.Api.UseSqlShape = true;
        var stored = f.Account.Tasks.Single(row => row.Id == 1);
        if (project) stored.ProjectId = 1;
        else stored.ContextId = 1;
        await f.SignIn();
        if (project) f.Data.DeleteProject((ProjectDisplayModel)f.Collection(false));
        else f.Data.DeleteContext((ContextDisplayModel)f.Collection(true));
        using var hold = f.Api.Hold("task", "GetTaskById");
        var push = Push(f);
        await hold.Arrived;
        f.Data.DeleteTask(f.Task());
        hold.Release();
        await push;
        Assert.True(f.Sync.SaveSnapshot.Pending);
        Assert.True(await f.FinalSave(() => throw new InvalidOperationException("Unexpected save choice"), null));
        Assert.DoesNotContain(f.Account.Tasks, row => row.Id == 1);
        if (project) Assert.Empty(f.Account.Projects);
        else Assert.Empty(f.Account.Contexts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALinkedTaskCanSelectADraftThatReusesItsParentsPreviousName(bool project)
    {
        using var f = new EditFixture();
        f.Api.UseSqlShape = true;
        f.DispatchSyncManually();
        var stored = f.Account.Tasks.Single(row => row.Id == 1);
        if (project) stored.ProjectId = 1;
        else stored.ContextId = 1;
        await f.SignIn();
        var parent = f.Collection(!project);
        var name = parent.Name;
        using (f.Save(parent, "Renamed")) await Push(f);
        if (project) f.Data.AddProject(new() { ProjectName = name });
        else f.Data.AddContext(new() { ContextName = name });
        var task = f.Task();
        if (project) task.ProjectName = name;
        else task.ContextName = name;
        f.Data.UpdateTaskData(task);
        await Push(f);
        Assert.False(f.Sync.SaveSnapshot.Pending);
        var saved = f.Account.Tasks.Single(row => row.Id == 1);
        if (project) Assert.Equal(f.Account.Projects.Single(row => row.ProjectName == name).Id, saved.ProjectId);
        else Assert.Equal(f.Account.Contexts.Single(row => row.ContextName == name).Id, saved.ContextId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFullSyncKeepsQueuedFieldsAvailableForTheNextEdit(bool settings)
    {
        using var f = new EditFixture();
        await f.SignIn();
        Change(1);
        await Push(f);
        using var hold = f.Api.Hold("user", settings ? "GetCurrentUserSettings" : "GetCurrentUser");
        var full = f.Sync.TrySync();
        await hold.Arrived;
        Change(2);
        using var tasks = f.Api.Hold("task", "GetAllTasksForUser");
        hold.Release();
        await tasks.Arrived;
        Change(3);
        tasks.Release();
        Assert.True(await full);
        await Push(f);
        if (settings) Assert.Equal((9, 60), (f.Account.Settings.CleanUpDelayDays, f.Account.Settings.DeleteDelayDays));
        else Assert.Equal(("Name 2", "Last"), (f.Account.User.FirstName, f.Account.User.LastName));

        void Change(int edit)
        {
            if (settings)
            {
                var row = f.Data.GetDataStateUserSettings()!;
                if (edit == 3) row.DeleteDelayDays = 60;
                else row.CleanUpDelayDays = 7 + edit;
                f.Data.UpdateSettingsData(row);
            }
            else
            {
                var row = f.Data.GetDataStateCurrentUser()!;
                if (edit == 3) row.LastName = "Last";
                else row.FirstName = $"Name {edit}";
                f.Data.UpdateUserNameData(row);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFullSyncPullsRemoteChangesAfterAQuickSave(bool settings)
    {
        using var f = new EditFixture();
        await f.SignIn();
        var updated = f.State.GetLastSync().AddTicks(1);
        if (settings)
        {
            var row = f.Data.GetDataStateUserSettings()!;
            row.DeleteDelayDays = 60;
            f.Data.UpdateSettingsData(row);
            await Push(f);
            f.Account.Settings.DeleteDelayDays = 90;
            f.Account.Settings.ServerLastUpdated = updated;
        }
        else
        {
            var row = f.Data.GetDataStateCurrentUser()!;
            row.FirstName = "Saved here";
            f.Data.UpdateUserNameData(row);
            await Push(f);
            f.Account.User.FirstName = "Saved elsewhere";
            f.Account.User.ServerLastUpdated = updated;
        }

        Assert.True(await f.Sync.TrySync());
        if (settings) Assert.Equal(90, f.Data.GetDataStateUserSettings()!.DeleteDelayDays);
        else Assert.Equal("Saved elsewhere", f.Data.GetDataStateCurrentUser()!.FirstName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConfirmedParentNotifiesItsListBeforeALaterWriteFails(bool project)
    {
        using var f = new EditFixture(saveImmediately: true);
        f.DispatchSyncManually();
        await f.SignIn();
        if (project) f.Data.AddProject(new() { ProjectName = "Draft" });
        else f.Data.AddContext(new() { ContextName = "Draft" });
        var task = f.Task();
        task.TaskName = "Updated";
        f.Data.UpdateTaskData(task);
        List<string> events = [];
        f.State.DataStateChanged += (kind, _) =>
        {
            Assert.False(Monitor.IsEntered(f.State.GetSession().Gate));
            events.Add(kind);
        };
        f.Wire.ReplyBeforeSend = (request, _) => Task.FromResult<HttpStatusCode?>(
            request.Method == HttpMethod.Put ? HttpStatusCode.ServiceUnavailable : null);
        await Assert.ThrowsAsync<HttpRequestException>(() => Push(f));
        Assert.Contains(project ? "Projects" : "Contexts", events);
    }
}
