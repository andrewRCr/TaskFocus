using System.Net;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class WorkspaceSaveStatusTests
{
    private sealed class ManualClock : TimeProvider
    {
        private Action? _tick;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _tick = () => callback(state);
            return new Timer(_ => { });
        }

        internal void Tick() => _tick!();
    }

    private static (CancellationToken Session, bool Pending, bool Writing) Snapshot(EditFixture f) =>
        f.Sync.SaveSnapshot;

    private static bool Pending(EditFixture f) => Snapshot(f).Pending;

    [Theory]
    [InlineData("task", "put")]
    [InlineData("task", "post")]
    [InlineData("task", "delete")]
    [InlineData("project", "put")]
    [InlineData("context", "put")]
    [InlineData("user", "UpdateName")]
    [InlineData("user", "settings")]
    [InlineData("expiry", "delete")]
    public async Task WritesStayPendingUntilConfirmedEvenWhenTheFollowingPullIsHeld(string kind, string action)
    {
        using var f = new EditFixture(new ManualClock());
        if (kind == "expiry")
        {
            var t = f.Account.Tasks[0];
            t.Completed = t.CleanedUp = true;
            t.DateCompleted = DateTime.UtcNow.AddDays(-45);
            t.InboxIndex = null;
        }
        await f.SignIn();
        Assert.False(Pending(f));
        switch (kind)
        {
            case "task" when action == "put":
                using (var edit = f.Data.CaptureTaskField(f.Task(), nameof(TaskModel.TaskName), "Updated")) f.Admit(edit);
                break;
            case "task" when action == "post": f.Data.AddTask(new() { TaskName = "New" }); break;
            case "task": f.Data.DeleteTask(f.Task()); break;
            case "context":
            case "project":
                using (f.Save(f.Collection(kind == "context"), "Updated")) { }
                break;
            case "user" when action == "UpdateName":
                var user = f.Data.GetDataStateCurrentUser()!;
                user.FirstName = "Updated";
                f.Data.UpdateUserNameData(user);
                break;
            case "user":
                var settings = f.Data.GetDataStateUserSettings()!;
                settings.DeleteDelayDays = 45;
                f.Data.UpdateSettingsData(settings);
                break;
        }
        Assert.Equal(kind != "expiry", Pending(f));
        using var held = f.Api.Hold(kind == "expiry" ? "task" : kind, action);
        var sync = f.Sync.TrySync();
        await held.Arrived;
        Assert.True(Snapshot(f).Writing);
        Assert.True(Pending(f));
        if (kind == "expiry")
        {
            Assert.DoesNotContain(f.Data.GetDataStateTasks()!, row => row.Id == 1);
            held.Release();
        }
        else
        {
            using var pull = f.Api.Hold("task", "GetAllTasksForUser");
            held.Release();
            await pull.Arrived;
            Assert.False(Pending(f));
            Assert.False(Snapshot(f).Writing);
            pull.Release();
        }
        Assert.True(await sync);
        Assert.False(Pending(f));
        Assert.Single(f.Api.Writes);
        f.Data.ResetDataStateOnLogout();
    }

    [Fact]
    public async Task CleanupAfterSettingsConfirmationQueuesEvenAfterSuccessfulSync()
    {
        using var f = new EditFixture(new ManualClock());
        var t = f.Account.Tasks[0];
        t.Completed = true;
        t.DateCompleted = DateTime.UtcNow.AddDays(-2);
        await f.SignIn();
        Assert.False(Pending(f));
        var settings = f.Data.GetDataStateUserSettings()!;
        settings.CleanUpImmediately = true;
        f.Data.UpdateSettingsData(settings);
        using var pull = f.Api.Hold("task", "GetAllTasksForUser");
        var sync = f.Sync.TrySync();
        await pull.Arrived;
        Assert.False(Pending(f));
        pull.Release();
        Assert.True(await sync);
        Assert.True(Pending(f));
        Assert.True(f.Task().CleanedUp);
        Assert.False(f.Account.Tasks[0].CleanedUp);
        Assert.True(await f.Sync.TrySync());
        Assert.False(Pending(f));
        f.Data.ResetDataStateOnLogout();
    }

    [Fact]
    public async Task CancelWhileDefinitivelyRejectedTaskPostInFlight()
    {
        using var f = new EditFixture(new ManualClock());
        await f.SignIn();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Wire.ReplyBeforeSend = async (request, token) =>
        {
            if (request.Method != HttpMethod.Post) return null;
            started.TrySetResult();
            await finish.Task.WaitAsync(token);
            return HttpStatusCode.BadRequest;
        };
        f.Data.AddTask(new() { TaskName = "Cancellable" });
        var sync = f.Sync.TrySync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        f.Data.DeleteTask(f.Data.GetDataStateTasks()!.Single(row => row.Id == null));
        Assert.True(Snapshot(f).Writing);
        finish.SetResult();
        Assert.True(await sync);
        Assert.Empty(f.Api.Writes);
        Assert.Null(f.State.GetSession().Creating);
        var tombstone = Assert.Single(f.State.GetChangedTaskData());
        Assert.Null(tombstone.Id);
        Assert.NotNull(tombstone.Deleted);
        Assert.False(Pending(f));
        Assert.True(await f.FinalSave(() => Task.FromResult(false), null));
        Assert.Empty(f.Api.Writes);
        Assert.False(Pending(f));
        f.Data.ResetDataStateOnLogout();
    }

    [Theory]
    [InlineData("task", "null")]
    [InlineData("task", "{}")]
    [InlineData("task", "{\"id\":0}")]
    [InlineData("project", "{}")]
    [InlineData("project", "{\"id\":-1}")]
    [InlineData("context", "{}")]
    [InlineData("context", "{\"id\":0}")]
    public async Task UnusableCreateReplyLeavesTheDraftUnconfirmed(string kind, string body)
    {
        using var f = new EditFixture(new ManualClock());
        await f.SignIn();
        f.DispatchSyncManually();
        var (queued, draft) = AddDraft(f, kind);
        f.Wire.PostReplyBody = body;

        await f.Sync.TrySync();

        Assert.Single(f.Api.Writes);
        Assert.Null(queued.Id);
        Assert.Contains(queued, f.State.GetSession().UnconfirmedCreates);
        Assert.True(Pending(f));
        Assert.False(Snapshot(f).Writing);

        DeleteDraft(f, draft);
        Assert.True(Pending(f));
        Assert.Single(f.Api.Writes);
    }

    [Theory]
    [InlineData("task", "")]
    [InlineData("project", "{\"id\":0}")]
    [InlineData("context", "{\"id\":\"invalid\"}")]
    public async Task CreateWithoutUsableIdStaysProtectedWithoutAnotherPost(string kind, string body)
    {
        var clock = new ManualClock();
        using var f = new EditFixture(clock);
        await f.SignIn();
        f.DispatchSyncManually();
        var (queued, _) = AddDraft(f, kind);
        f.Wire.PostReplyBody = body;
        Assert.False(await f.Sync.TrySync());
        f.Wire.PostReplyBody = null;

        if (kind != "task")
        {
            f.Data.AddTask(new() { TaskName = "Child", ProjectName = kind == "project" ? "Draft" : null });
            if (kind == "context")
            {
                var child = f.Data.GetDataStateTasks()!.Single(row => row.TaskName == "Child");
                using var edit = f.Data.CaptureTaskField(child, nameof(TaskModel.ContextName), "Draft");
                f.Admit(edit);
            }
        }

        clock.Tick();
        await (f.State.GetSession().ActiveSync ?? Task.CompletedTask);
        await f.Sync.TrySync();
        int choices = 0;
        bool left = await f.FinalSave(() =>
        {
            choices++;
            return Task.FromResult(false);
        }, null);

        Assert.Single(f.Api.Writes);
        Assert.False(left);
        Assert.Equal(1, choices);
        Assert.Null(queued.Id);
        Assert.True(Pending(f));
        Assert.False(Snapshot(f).Writing);
    }

    [Theory]
    [InlineData("task", HttpStatusCode.Unauthorized, false)]
    [InlineData("project", HttpStatusCode.Unauthorized, false)]
    [InlineData("context", HttpStatusCode.Forbidden, false)]
    [InlineData("task", HttpStatusCode.BadRequest, false)]
    [InlineData("task", null, true)]
    public async Task OnlyAmbiguousCreateFailuresStayPendingAfterDraftDeletion(
        string kind, HttpStatusCode? rejection, bool pendingAfterDeletion)
    {
        using var f = new EditFixture(new ManualClock());
        await f.SignIn();
        f.DispatchSyncManually();
        var (_, draft) = AddDraft(f, kind);
        f.Wire.ReplyBeforeSend = (request, _) =>
        {
            if (request.Method == HttpMethod.Post && rejection == null) throw new HttpRequestException();
            return Task.FromResult(request.Method == HttpMethod.Post ? rejection : null);
        };

        Assert.False(await f.Sync.TrySync());
        Assert.True(Pending(f));
        Assert.False(Snapshot(f).Writing);

        DeleteDraft(f, draft);
        Assert.Equal(pendingAfterDeletion, Pending(f));
        Assert.Empty(f.Api.Writes);
    }

    private static (ISyncableData Queued, ISyncableData Draft) AddDraft(EditFixture f, string kind)
    {
        switch (kind)
        {
            case "task":
                f.Data.AddTask(new() { TaskName = "Draft" });
                return (Assert.Single(f.State.GetChangedTaskData()), f.Data.GetDataStateTasks()!.Single(row => row.Id == null));
            case "project":
                f.Data.AddProject(new() { ProjectName = "Draft" });
                return (Assert.Single(f.State.GetChangedProjectData()), f.Data.GetDataStateProjects()!.Single(row => row.Id == null));
            default:
                f.Data.AddContext(new() { ContextName = "Draft" });
                return (Assert.Single(f.State.GetChangedContextData()), f.Data.GetDataStateContexts()!.Single(row => row.Id == null));
        }
    }

    private static void DeleteDraft(EditFixture f, ISyncableData draft)
    {
        switch (draft)
        {
            case TaskDisplayModel task: f.Data.DeleteTask(task); break;
            case ProjectDisplayModel project: f.Data.DeleteProject(project); break;
            case ContextDisplayModel context: f.Data.DeleteContext(context); break;
        }
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    [InlineData("context")]
    public async Task CancelNewWhilePullIsHeldBeforeAnyPost(string kind)
    {
        using var f = new EditFixture(new ManualClock());
        await f.SignIn();
        using var pull = f.Api.Hold("task", "GetAllTasksForUser");
        var sync = f.Sync.TrySync();
        await pull.Arrived;
        Assert.False(Pending(f));
        switch (kind)
        {
            case "task": f.Data.AddTask(new() { TaskName = "Draft" }); break;
            case "project": f.Data.AddProject(new() { ProjectName = "Draft" }); break;
            case "context": f.Data.AddContext(new() { ContextName = "Draft" }); break;
        }
        Assert.True(Pending(f));
        switch (kind)
        {
            case "task": f.Data.DeleteTask(f.Data.GetDataStateTasks()!.Single(r => r.Id == null)); break;
            case "project": f.Data.DeleteProject(f.Data.GetDataStateProjects()!.Single(r => r.Id == null)); break;
            case "context": f.Data.DeleteContext(f.Data.GetDataStateContexts()!.Single(r => r.Id == null)); break;
        }
        Assert.Empty(f.Api.Writes);
        Assert.Null(f.State.GetSession().Creating);
        Assert.False(Pending(f));
        if (kind == "context")
        {
            var tombstone = Assert.Single(f.State.GetChangedContextData());
            Assert.Null(tombstone.Id);
            Assert.NotNull(tombstone.Deleted);
        }
        pull.Release();
        Assert.True(await sync);
        Assert.True(await f.FinalSave(() => Task.FromResult(false), null));
        Assert.False(Pending(f));
        Assert.Empty(f.Api.Writes);
        f.Data.ResetDataStateOnLogout();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedWriteSettlesAndKeepsOnlyQueuedWork(bool expiry)
    {
        using var f = new EditFixture(new ManualClock());
        if (expiry)
        {
            var task = f.Account.Tasks[0];
            task.Completed = task.CleanedUp = true;
            task.DateCompleted = DateTime.UtcNow.AddDays(-45);
            task.InboxIndex = null;
        }
        await f.SignIn();
        if (!expiry)
            f.Data.AddTask(new() { TaskName = "Needs saving" });

        var method = expiry ? HttpMethod.Delete : HttpMethod.Post;
        f.Wire.ReplyBeforeSend = (request, _) => Task.FromResult<HttpStatusCode?>(
            request.Method == method ? HttpStatusCode.ServiceUnavailable : null);
        Assert.False(await f.Sync.TrySync());
        Assert.False(Snapshot(f).Writing);
        Assert.Equal(!expiry, Pending(f));
        f.Data.ResetDataStateOnLogout();
        Assert.False(Pending(f));
    }

    [Fact]
    public async Task ResetClearsSnapshotAndAnOldReplyCannotReplaceIt()
    {
        using var f = new EditFixture(new ManualClock());
        await f.SignIn();
        f.Data.AddTask(new() { TaskName = "Old draft" });
        using var write = f.Api.Hold("task", "post");
        var sync = f.Sync.TrySync();
        await write.Arrived;
        var old = Snapshot(f);
        Assert.True(old.Writing);

        f.Data.ResetDataStateOnLogout();
        Assert.True(old.Session.IsCancellationRequested);
        Assert.False(Pending(f));
        await f.SignIn();
        f.Data.AddTask(new() { TaskName = "Current draft" });
        var current = Snapshot(f);
        Assert.NotEqual(old.Session, current.Session);
        write.Release();
        Assert.False(await sync);
        Assert.Equal(current, Snapshot(f));
        f.Data.ResetDataStateOnLogout();
    }

    [Fact]
    public async Task ReadsDoNotArmWarningAndANewerRevisionSurvivesTheOlderReply()
    {
        var clock = new ManualClock();
        using var f = new EditFixture(clock);
        using (var read = f.Api.Hold("task", "GetAllTasksForUser"))
        {
            var load = f.SignIn();
            await read.Arrived;
            Assert.False(Pending(f));
            read.Release();
            await load;
        }
        using (var read = f.Api.Hold("task", "GetAllTasksForUser"))
        {
            var sync = f.Sync.TrySync();
            await read.Arrived;
            Assert.False(Pending(f));
            Assert.False(Snapshot(f).Writing);
            read.Release();
            Assert.True(await sync);
        }

        using (var read = f.Api.Hold("task", "GetAllTasksForUser"))
        {
            clock.Tick();
            await read.Arrived;
            var periodic = f.ActiveSync;
            Assert.False(Pending(f));
            Assert.False(Snapshot(f).Writing);
            Assert.Empty(f.Api.Writes);
            read.Release();
            Assert.True(await periodic);
        }

        using (var edit = f.Data.CaptureTaskField(f.Task(), nameof(TaskModel.TaskName), "First revision"))
            f.Admit(edit);
        using var write = f.Api.Hold("task", "put");
        var update = f.Sync.TrySync();
        await write.Arrived;
        using (var edit = f.Data.CaptureTaskField(f.Task(), nameof(TaskModel.TaskName), "Later revision"))
            f.Admit(edit);
        using var pull = f.Api.Hold("task", "GetAllTasksForUser");
        write.Release();
        await pull.Arrived;
        Assert.True(Pending(f));
        Assert.False(Snapshot(f).Writing);
        pull.Release();
        Assert.True(await update);
        Assert.Equal("First revision", Assert.Single(f.Api.TaskPuts));
        f.Data.ResetDataStateOnLogout();
    }
    [Fact]
    public async Task DeletingDuringACreateKeepsProtectionThroughTheConfirmedDelete()
    {
        using var f = new EditFixture(new ManualClock());
        await f.SignIn();
        f.Data.AddTask(new() { TaskName = "Remove after handoff" });
        using (var create = f.Api.Hold("task", "post"))
        {
            var sync = f.Sync.TrySync();
            await create.Arrived;
            f.Data.DeleteTask(Assert.Single(f.Data.GetDataStateTasks()!, task => task.Id == null));
            Assert.True(Snapshot(f).Writing);
            create.Release();
            Assert.True(await sync);
        }
        Assert.True(Pending(f));
        Assert.False(Snapshot(f).Writing);

        using var delete = f.Api.Hold("task", "delete");
        var deleting = f.Sync.TrySync();
        await delete.Arrived;
        Assert.True(Snapshot(f).Writing);
        delete.Release();
        Assert.True(await deleting);
        Assert.False(Pending(f));
        Assert.DoesNotContain(f.Account.Tasks, task => task.TaskName == "Remove after handoff");
        f.Data.ResetDataStateOnLogout();
    }

    [Fact]
    public async Task SaveChangesArePublishedOutsideTheGateAndResetClearsTheSession()
    {
        using var f = new EditFixture(new ManualClock());
        var notices = new List<(CancellationToken Session, bool Pending, bool Writing)>();
        void OnChanged()
        {
            Assert.False(Monitor.IsEntered(f.State.GetSession().Gate));
            notices.Add(Snapshot(f));
        }
        f.Sync.SaveSnapshotChanged += OnChanged;
        await f.SignIn();
        Assert.Empty(notices);

        f.Data.AddTask(new() { TaskName = "Later" });
        var session = f.State.GetSession().Token;
        Assert.Equal((session, true, false), Assert.Single(notices));
        using var hold = f.Api.Hold("task", "post");
        var sync = f.Sync.TrySync();
        await hold.Arrived;
        Assert.Equal((session, true, true), notices[^1]);
        hold.Release();
        Assert.True(await sync);
        Assert.Equal((session, false, false), notices[^1]);

        f.Data.ResetDataStateOnLogout();
        Assert.Equal((f.State.GetSession().Token, false, false), notices[^1]);
        Assert.True(session.IsCancellationRequested);
    }
}
