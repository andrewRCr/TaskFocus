using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AutoMapper;
using Microsoft.Extensions.Logging.Abstractions;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class SessionSaveTests : IDisposable
{
    private readonly SessionFixture _fixture = new();

    [Theory]
    [InlineData("GET", "/api/user/GetAllProjectsForUser")]
    [InlineData("PUT", "/api/user/settings")]
    [InlineData("GET", "/api/user")]
    public async Task UnknownRequestsFailEvenWhenTheSendExceptionIsCaught(string method, string path)
    {
        var api = new SessionApi { RejectWrites = true };
        using var request = new HttpRequestMessage(new HttpMethod(method), path);

        var send = await Record.ExceptionAsync(async () =>
        {
            using var response = await api.APIClient.SendAsync(request, TestContext.Current.CancellationToken);
        });
        var teardown = Record.Exception(api.Dispose);

        var expected = $"Unexpected SessionApi request: {method} {path}";
        Assert.Equal(expected, Assert.IsType<InvalidOperationException>(send).Message);
        Assert.Contains(expected, Assert.IsType<Xunit.Sdk.FailException>(teardown).Message);
    }

    [Fact]
    public async Task SigningOutAnywayDiscardsPendingChangesBeforeAnotherSignIn()
    {
        var f = _fixture;
        await f.SignIn("first");
        f.Api.RejectWrites = true;
        f.RenameTask("First edit");
        f.Data.DeleteTask(f.Data.GetDataStateTasks()!.Single(t => t.Id == 2));
        f.Data.DeleteProject(Assert.Single(f.Data.GetDataStateProjects()!));
        f.Data.DeleteContext(Assert.Single(f.Data.GetDataStateContexts()!));
        f.Data.AddTask(new() { TaskName = "First task draft" });
        f.Data.AddProject(new() { ProjectName = "First project draft" });
        f.Data.AddContext(new() { ContextName = "First context draft" });
        f.RenameUser("First name draft");
        var settings = f.Data.GetDataStateUserSettings()!;
        settings.DeleteDelayDays = 20;
        f.Data.UpdateSettingsData(settings);

        int choices = 0;
        bool accepted = await f.Save(() => { choices++; return Task.FromResult(true); });
        f.Data.ResetDataStateOnLogout();
        Assert.Null(f.Data.GetDataStateTasks());
        Assert.Null(f.Data.GetDataStateProjects());
        Assert.Null(f.Data.GetDataStateContexts());
        Assert.Null(f.Data.GetDataStateCurrentUser());
        Assert.Null(f.Data.GetDataStateUserSettings());
        Assert.Empty(f.State.GetChangedTaskData());
        Assert.Empty(f.State.GetChangedProjectData());
        Assert.Empty(f.State.GetChangedContextData());
        Assert.Null(f.State.GetChangedUserData());
        Assert.Null(f.State.GetChangedSettingsData());
        Assert.True(accepted);
        Assert.Equal(1, choices);

        f.Api.RejectWrites = false;
        f.Api.Writes.Clear();
        await f.SignIn("second");
        Assert.Equal(new[] { "second task 1", "second task 2" }, f.Data.GetDataStateTasks()!.Select(t => t.TaskName));
        Assert.Equal("second project", Assert.Single(f.Data.GetDataStateProjects()!).ProjectName);
        Assert.Equal("second context", Assert.Single(f.Data.GetDataStateContexts()!).ContextName);
        Assert.Equal(30, f.Data.GetDataStateUserSettings()!.DeleteDelayDays);
        Assert.Empty(f.Api.Writes);
        f.RenameUser("Second saved name");
        Assert.True(await f.Sync.TrySync());
        Assert.Equal("Second saved name", f.Api.Accounts["second"].User.FirstName);
        Assert.Equal("second:PUT:UpdateName", Assert.Single(f.Api.Writes));
        Assert.True(await f.Save());
        f.Data.ResetDataStateOnLogout();
        await f.SignIn("first");
        Assert.Equal("first task 1", f.TaskName);
        Assert.Equal("first", f.Data.GetDataStateCurrentUser()!.FirstName);
        Assert.True(await f.Sync.TrySync());
        Assert.Single(f.Api.Writes);
    }

    [Fact]
    public async Task SignOutSavesPendingChangesFirstAfterAFailedSync()
    {
        var f = _fixture;
        await f.SignIn("first");
        f.RenameTask("Saved on sign-out");
        f.Api.RejectWrites = true;
        Assert.False(await f.Sync.TrySync());
        f.Api.RejectWrites = false;

        bool saved = await f.Save();
        Assert.Equal("Saved on sign-out", f.Api.Accounts["first"].Tasks.Single(t => t.Id == 1).TaskName);
        Assert.True(saved);
        f.Data.ResetDataStateOnLogout();
        await f.SignIn("first");
        Assert.Equal("Saved on sign-out", f.TaskName);
        Assert.Equal("Saved on sign-out", Assert.Single(f.Api.TaskPuts));
    }

    [Fact]
    public async Task SignOutSavesTheRenameMadeWhileAnEarlierRenameWasSending()
    {
        var f = _fixture;
        await f.SignIn("first");
        f.RenameTask("First rename");
        using var reply = f.Api.Hold("task", "Put");
        var running = f.Sync.TrySync();
        await reply.Arrived;
        f.RenameTask("Second rename");

        var saving = f.Save();
        reply.Release();
        Assert.True(await saving);
        await running;
        Assert.Equal(new[] { "First rename", "Second rename" }, f.Api.TaskPuts);
        Assert.Equal("Second rename", f.Api.Accounts["first"].Tasks.Single(t => t.Id == 1).TaskName);
    }

    [Theory]
    [InlineData("task", false)]
    [InlineData("task", true)]
    [InlineData("project", false)]
    [InlineData("project", true)]
    public async Task FinalSaveIncludesChangesMadeWhileCreatingAnItem(string resource, bool delete)
    {
        var f = _fixture;
        await f.SignIn("first");
        using var reply = f.Api.Hold(resource, "Post");
        if (resource == "task") f.Data.AddTask(new() { TaskName = "New item" });
        else f.Data.AddProject(new() { ProjectName = "New item" });
        var running = f.Sync.TrySync();
        await reply.Arrived;
        if (resource == "task")
        {
            var row = f.Data.GetDataStateTasks()!.Single(t => t.TaskName == "New item");
            if (delete) f.Data.DeleteTask(row);
            else { row.TaskName = "New name"; f.Data.UpdateTaskData(row); }
        }
        else
        {
            var row = f.Data.GetDataStateProjects()!.Single(t => t.ProjectName == "New item");
            if (delete) f.Data.DeleteProject(row);
            else { using (var rename = f.Data.CaptureRename(row, "New name")) f.Data.SaveCollectionRename(rename); }
        }

        var saving = f.Save();
        reply.Release();
        bool saved = await saving;
        await running;
        var account = f.Api.Accounts["first"];
        var names = resource == "task" ? account.Tasks.Select(t => t.TaskName) : account.Projects.Select(t => t.ProjectName);
        Assert.DoesNotContain("New item", names);
        Assert.Equal(!delete, names.Contains("New name"));
        Assert.Equal(1, f.Api.Writes.Count(w => w.Equals("first:POST:post", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(delete ? 1 : 0, f.Api.Writes.Count(w => w.Contains(":DELETE:")));
        Assert.True(saved);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeadlineChoiceKeepsTheSaveBoundToItsSession(bool signOut)
    {
        var f = _fixture;
        await f.SignIn("first");
        f.RenameTask("First rename");
        using var reply = f.Api.Hold("task", "Put");
        var running = f.Sync.TrySync();
        await reply.Arrived;
        f.RenameTask("Second rename");
        var deadline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chosen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saving = f.Save(() => { chosen.SetResult(); return Task.FromResult(signOut); }, deadline.Task);

        deadline.SetResult();
        await chosen.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(signOut, await saving);
        if (signOut)
        {
            f.Data.ResetDataStateOnLogout();
            await f.SignIn("second");
            int sent = f.Api.Requests;
            reply.Release();
            await running;
            Assert.Equal(sent, f.Api.Requests);
            Assert.Equal("second task 1", f.TaskName);
            Assert.Single(f.Api.TaskPuts);
        }
        else
        {
            var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.State.DataStateChanged += (kind, _) =>
            {
                if (kind == nameof(EDataRefreshType.SyncStatus) && f.Data.GetCurrentSyncStatus() == ESyncStatus.Synchronized &&
                    f.State.GetChangedTaskData().Count == 0)
                    drained.TrySetResult();
            };
            reply.Release();
            await running;
            await drained.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(new[] { "First rename", "Second rename" }, f.Api.TaskPuts);
            Assert.Equal("Second rename", f.Api.Accounts["first"].Tasks.Single(t => t.Id == 1).TaskName);
        }
    }

    [Fact]
    public async Task AnAcknowledgedDeleteIsNotSentAgainDuringSignOut()
    {
        var f = _fixture;
        await f.SignIn("first");
        f.Data.DeleteTask(f.Data.GetDataStateTasks()!.Single(t => t.Id == 2));
        f.RenameTask("Saved later");
        f.Api.RejectTaskUpdates = true;
        Assert.False(await f.Sync.TrySync());
        f.Api.RejectTaskUpdates = false;
        bool saved = await f.Save();
        Assert.Single(f.Api.Writes, w => w.StartsWith("first:DELETE:"));
        Assert.Equal("Saved later", Assert.Single(f.Api.Accounts["first"].Tasks).TaskName);
        Assert.True(saved);
    }

    [Fact]
    public async Task AStoredWriteWithAFailedReplyShowsTheSaveChoice()
    {
        var f = _fixture;
        await f.SignIn("first");
        f.RenameTask("Stored name");
        f.Api.RejectTaskUpdateReplies = true;
        bool offeredChoice = false;
        Assert.False(await f.Save(() => { offeredChoice = true; return Task.FromResult(false); }));
        Assert.True(offeredChoice);
        Assert.Equal("Stored name", f.Api.Accounts["first"].Tasks.Single(t => t.Id == 1).TaskName);
    }

    [Fact]
    public async Task SigningOutDuringALookupLeavesTheNextSessionToSaveItsOwnEdits()
    {
        var f = _fixture;
        await f.SignIn("first");
        f.RenameTask("First edit");
        var next = f.Data.GetDataStateTasks()!.Single(t => t.Id == 2);
        next.TaskName = "Second edit";
        f.Data.UpdateTaskData(next);
        using var lookup = f.Api.Hold("task", "GetTaskById");
        var running = f.Sync.TrySync();
        await lookup.Arrived;

        Assert.True(await f.Save(() => Task.FromResult(true), Task.CompletedTask));
        f.Data.ResetDataStateOnLogout();
        await f.SignIn("second");
        int sent = f.Api.Requests;
        lookup.Release();
        bool oldSyncCompleted = await running;

        Assert.Equal(sent, f.Api.Requests);
        Assert.Empty(f.Api.Writes);
        Assert.False(oldSyncCompleted);
        f.RenameTask("Saved in the current session");
        Assert.True(await f.Sync.TrySync());
        Assert.Equal("Saved in the current session", Assert.Single(f.Api.TaskPuts));
    }

    public void Dispose() => _fixture.Dispose();
}

public sealed class SessionAccountRequestTests : IDisposable
{
    private readonly SessionFixture _fixture = new();

    [Fact]
    public async Task ANameChangeSavesWhileAnEarlierSessionsEmailReplyIsPending()
    {
        var f = _fixture;
        await f.SignIn("first");
        using var reply = f.Api.Hold("user", "RequestUpdateEmail");
        var resend = f.Data.RequestUpdateEmail(new() { Email = "first@example.invalid" });
        await reply.Arrived;
        Assert.True(await f.Save());
        f.Data.ResetDataStateOnLogout();
        await f.SignIn("second");
        f.RenameUser("Second saved name");
        Assert.True(await f.Sync.TrySync());
        Assert.Equal("Second saved name", f.Api.Accounts["second"].User.FirstName);

        int sent = f.Api.Requests;
        reply.Release();
        await resend;
        Assert.Equal(sent, f.Api.Requests);
    }

    [Fact]
    public async Task SigningInAgainIgnoresTheEarlierSessionsLoadReply()
    {
        var f = _fixture;
        using var reply = f.Api.Hold("user", "GetCurrentUser");
        var first = f.SignIn("first");
        await reply.Arrived;
        f.Data.ResetDataStateOnLogout();
        await f.SignIn("second");
        int sent = f.Api.Requests;
        reply.Release();
        await first;
        Assert.Equal(sent, f.Api.Requests);
        Assert.Equal("second", f.Data.GetDataStateCurrentUser()!.Id);
        Assert.Equal("second task 1", f.TaskName);
    }

    [Fact]
    public async Task AProfileReplyFromAnEarlierSignInDoesNotReplaceTheCurrentIdentity()
    {
        var identity = new LoggedInUserModel();
        var api = new APIHelper(identity, _fixture.Api.APIClient);
        using var reply = _fixture.Api.Hold("user", "GetCurrentUser");
        var firstSignIn = api.GetLoggedInUserInfoAsync("first");
        await reply.Arrived;
        api.LogOutUser();
        await api.GetLoggedInUserInfoAsync("second");
        reply.Release();
        await firstSignIn;

        Assert.Equal("second", identity.Id);
        Assert.Equal("second", identity.Token);
        Assert.Equal("second", api.APIClient.DefaultRequestHeaders.Authorization?.Parameter);
    }

    [Fact]
    public async Task PeriodicSyncRecoversAfterTheSecondSignInLoadFails()
    {
        var clock = new SessionClock();
        using var f = new SessionFixture(clock);
        try
        {
            // use different intervals so the first session's timer cannot provide the second session's recovery
            f.State.SetSyncIntervalSeconds(60);
            Assert.True(await f.SignIn("first"));
            Assert.True(await f.Save());
            f.Data.ResetDataStateOnLogout();
            f.State.SetSyncIntervalSeconds(4);
            f.Api.RejectTaskLists = true;
            Assert.False(await f.SignIn("second"));
            Assert.False(f.Data.IsDataStateLoaded());

            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.State.DataStateChanged += (kind, _) =>
            {
                if (kind == nameof(EDataRefreshType.SyncStatus) && f.Data.GetCurrentSyncStatus() == ESyncStatus.Synchronized)
                    loaded.TrySetResult();
            };
            f.Api.RejectTaskLists = false;
            await Task.WhenAny(loaded.Task, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.True(loaded.Task.IsCompletedSuccessfully, "The second session did not recover on its sync interval.");
            Assert.Equal("second task 1", f.TaskName);
            Assert.Single(clock.Timers, timer => !timer.Disposed);
            Assert.Equal(2, clock.Timers.Count);
            Assert.Empty(f.Api.Writes);
        }
        finally
        {
            f.Data.ResetDataStateOnLogout();
        }
    }

    [Theory]
    [InlineData(true, 60)]
    [InlineData(false, 180)]
    public async Task PeriodicSyncUsesTheConfiguredInterval(bool useShortInterval, int seconds)
    {
        var clock = new SessionClock(useRealTimers: false);
        var state = useShortInterval ? new DataState { SyncIntervalSeconds = 60 } : new DataState();
        using var f = new SessionFixture(clock, state: state);
        try
        {
            Assert.True(await f.SignIn("first"));
            f.RenameTask("Saved on the interval");
            var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            state.DataStateChanged += (kind, _) =>
            {
                if (kind == nameof(EDataRefreshType.SyncStatus) && f.Data.GetCurrentSyncStatus() == ESyncStatus.Synchronized)
                    synced.TrySetResult();
            };
            var timer = Assert.Single(clock.Timers);

            clock.Advance(TimeSpan.FromSeconds(seconds - 1));
            Assert.Equal(0, timer.Ticks);
            Assert.Empty(f.Api.TaskPuts);

            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(1, timer.Ticks);
            await synced.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal("Saved on the interval", Assert.Single(f.Api.TaskPuts));
            Assert.Equal("Saved on the interval", f.Api.Accounts["first"].Tasks.Single(task => task.Id == 1).TaskName);
            Assert.Same(timer, Assert.Single(clock.Timers));
        }
        finally
        {
            f.Data.ResetDataStateOnLogout();
        }
    }

    [Fact]
    public async Task AFirstSignInRecoversOnItsTimerAfterTheInitialLoadFails()
    {
        var clock = new SessionClock(useRealTimers: false);
        using var f = new SessionFixture(clock);
        try
        {
            f.Api.RejectTaskLists = true;
            Assert.False(await f.SignIn("first"));
            Assert.False(f.Data.IsDataStateLoaded());

            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.State.DataStateChanged += (kind, _) =>
            {
                if (kind == nameof(EDataRefreshType.SyncStatus) && f.Data.GetCurrentSyncStatus() == ESyncStatus.Synchronized)
                    loaded.TrySetResult();
            };
            f.Api.RejectTaskLists = false;
            var timer = Assert.Single(clock.Timers);
            clock.Advance(TimeSpan.FromSeconds(180));
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal("first task 1", f.TaskName);
            Assert.Same(timer, Assert.Single(clock.Timers));

            f.Data.ResetDataStateOnLogout();
            await timer.Disposal.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            int requests = f.Api.Requests;
            clock.Advance(TimeSpan.FromSeconds(180));
            Assert.Equal(requests, f.Api.Requests);
        }
        finally
        {
            f.Data.ResetDataStateOnLogout();
        }
    }

    [Fact]
    public async Task ASessionEndedDuringItsFirstLoadDisposesItsTimer()
    {
        var clock = new SessionClock(useRealTimers: false);
        using var f = new SessionFixture(clock);
        using var reply = f.Api.Hold("user", "GetCurrentUser");
        try
        {
            var first = f.SignIn("first");
            await reply.Arrived;
            var timer = Assert.Single(clock.Timers);

            f.Data.ResetDataStateOnLogout();
            await timer.Disposal.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(await f.SignIn("second"));
            reply.Release();
            Assert.False(await first);

            Assert.Equal(2, clock.Timers.Count);
            Assert.Single(clock.Timers, active => !active.Disposed);
            Assert.Equal("second task 1", f.TaskName);
        }
        finally
        {
            f.Data.ResetDataStateOnLogout();
        }
    }

    [Fact]
    public async Task SigningOutDisposesTheTimerWhileItsRecoveryRequestIsHeld()
    {
        var clock = new SessionClock(useRealTimers: false);
        using var f = new SessionFixture(clock);
        try
        {
            f.Api.RejectTaskLists = true;
            Assert.False(await f.SignIn("first"));
            var timer = Assert.Single(clock.Timers);

            f.Api.RejectTaskLists = false;
            using var reply = f.Api.Hold("user", "GetCurrentUser");
            clock.Advance(TimeSpan.FromSeconds(180));
            await reply.Arrived;
            var recovery = f.State.GetSession().ActiveSync!;
            f.Data.ResetDataStateOnLogout();

            await timer.Disposal.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(recovery.IsCompleted);
            Assert.True(await f.SignIn("second"));
            reply.Release();
            Assert.False(await recovery);
            Assert.Single(clock.Timers, active => !active.Disposed);
            Assert.Equal("second task 1", f.TaskName);
        }
        finally
        {
            f.Data.ResetDataStateOnLogout();
        }
    }

    internal sealed class SessionClock(bool useRealTimers = true) : TimeProvider
    {
        private DateTimeOffset _now = TimeProvider.System.GetUtcNow();
        public List<TrackedTimer> Timers { get; } = [];

        public override DateTimeOffset GetUtcNow() => useRealTimers ? TimeProvider.System.GetUtcNow() : _now;

        public void Advance(TimeSpan elapsed)
        {
            _now += elapsed;
            foreach (var timer in Timers.ToArray())
                timer.Advance(elapsed);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var systemTimer = useRealTimers ? TimeProvider.System.CreateTimer(callback, state, dueTime, period) : null;
            var timer = new TrackedTimer(systemTimer, () => callback(state), dueTime, period);
            Timers.Add(timer);
            return timer;
        }

        public sealed class TrackedTimer(ITimer? timer, Action tick, TimeSpan dueTime, TimeSpan period) : ITimer
        {
            private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Task Disposal => _disposed.Task;
            public bool Disposed => Disposal.IsCompleted;
            public int Ticks { get; private set; }

            public void Advance(TimeSpan elapsed)
            {
                if (Disposed || dueTime == Timeout.InfiniteTimeSpan) return;
                dueTime -= elapsed;
                if (dueTime > TimeSpan.Zero) return;
                dueTime = period;
                Ticks++;
                tick();
            }

            public bool Change(TimeSpan nextDueTime, TimeSpan nextPeriod)
            {
                if (Disposed) return false;
                dueTime = nextDueTime;
                period = nextPeriod;
                return timer?.Change(nextDueTime, nextPeriod) ?? true;
            }

            public void Dispose()
            {
                timer?.Dispose();
                _disposed.TrySetResult();
            }

            public async ValueTask DisposeAsync()
            {
                if (timer != null) await timer.DisposeAsync();
                _disposed.TrySetResult();
            }
        }
    }

    public void Dispose() => _fixture.Dispose();
}

internal sealed class SessionFixture : IDisposable
{
    internal SessionApi Api { get; } = new();
    internal DataState State { get; }
    internal DataService Data { get; }
    internal DataSyncService Sync { get; }
    internal DataHelper Helper { get; }

    internal SessionFixture(TimeProvider? clock = null, Func<SessionApi, IAPIHelper>? connect = null, DataState? state = null)
    {
        State = state ?? new();
        var mapper = new MapperConfiguration(cfg =>
        {
            cfg.CreateMap<UserModel, UserDisplayModel>().ReverseMap();
            cfg.CreateMap<UserSettingsModel, UserSettingsDisplayModel>().ReverseMap();
            cfg.CreateMap<TaskModel, TaskDisplayModel>().ReverseMap();
            cfg.CreateMap<ProjectModel, ProjectDisplayModel>().ReverseMap();
            cfg.CreateMap<ContextModel, ContextDisplayModel>().ReverseMap();
        }).CreateMapper();
        Helper = new DataHelper(mapper, State);
        var wire = connect?.Invoke(Api) ?? Api;
        var users = new UserEndpoint(wire);
        var tasks = new TaskEndpoint(wire);
        var projects = new ProjectEndpoint(wire);
        var contexts = new ContextEndpoint(wire);
        Data = new(mapper, Helper, State, users, tasks, projects, contexts, NullLogger<DataService>.Instance);
        Sync = new(mapper, Helper, State, users, tasks, projects, contexts, NullLogger<DataSyncService>.Instance, Data)
        {
            Clock = clock ?? TimeProvider.System
        };
    }

    internal Task<bool> SignIn(string owner)
    {
        Api.APIClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", owner);
        return Sync.TrySync();
    }

    internal string TaskName => Data.GetDataStateTasks()!.Single(t => t.Id == 1).TaskName!;

    internal void RenameTask(string name)
    {
        var task = Data.GetDataStateTasks()!.Single(t => t.Id == 1);
        task.TaskName = name;
        Data.UpdateTaskData(task);
    }

    internal void RenameUser(string name)
    {
        var user = Data.GetDataStateCurrentUser()!;
        user.FirstName = name;
        Data.UpdateUserNameData(user);
    }

    internal Task<bool> Save(Func<Task<bool>>? choose = null, Task? deadline = null) =>
        Sync.SaveBeforeLeavingAsync(choose ?? (() => Task.FromResult(false)), deadline);

    public void Dispose() => Api.Dispose();
}

internal sealed class SessionApi : HttpMessageHandler, IAPIHelper
{
    // keep these method and route pairs in step with the task, project, context and user controllers
    private static readonly HashSet<string> Routes = new(StringComparer.OrdinalIgnoreCase)
    {
        "GET /api/task/GetTaskById/{id}",
        "GET /api/task/GetAllTasksForUser",
        "GET /api/task/GetInboxTasksForUser",
        "GET /api/task/GetAllProjectTasksById/{id}",
        "GET /api/task/GetAllContextTasksById/{id}",
        "POST /api/task/Post",
        "PUT /api/task/Put",
        "DELETE /api/task/Delete",
        "GET /api/project/GetProjectById/{id}",
        "GET /api/project/GetAllProjectsForUser",
        "POST /api/project/Post",
        "PUT /api/project/Put",
        "DELETE /api/project/Delete",
        "GET /api/context/GetContextById/{id}",
        "GET /api/context/GetAllContextsForUser",
        "POST /api/context/Post",
        "POST /api/context/PostWithResult",
        "PUT /api/context/Put",
        "DELETE /api/context/Delete",
        "GET /api/user/GetCurrentUser",
        "GET /api/user/GetCurrentUserSettings",
        "PUT /api/user/UpdateName",
        "PUT /api/user/RequestUpdateEmail",
        "PUT /api/user/Put/settings"
    };

    private readonly ConcurrentQueue<string> _invalidRequests = new();
    private int _nextId = 100;
    internal bool UseSqlShape;
    private readonly Dictionary<(string owner, string kind, Guid key), int> _keys = new();

    private T ReadRow<T>(T row, Account account)
    {
        if (!UseSqlShape || row is not TaskModel task) return row;
        var copy = System.Text.Json.JsonSerializer.Deserialize<TaskModel>(
            System.Text.Json.JsonSerializer.Serialize(task))!;
        copy.ProjectName = account.Projects.Find(p => p.Id == copy.ProjectId)?.ProjectName!;
        copy.ContextName = account.Contexts.Find(c => c.Id == copy.ContextId)?.ContextName!;
        return (T)(object)copy;
    }
    private HeldReply? _hold;

    internal SessionApi() => APIClient = new HttpClient(this, disposeHandler: false)
    {
        BaseAddress = new Uri("https://taskfocus.test")
    };

    public HttpClient APIClient { get; }
    internal Dictionary<string, Account> Accounts { get; } = new() { ["first"] = new("first"), ["second"] = new("second") };
    internal List<string> Writes { get; } = [];
    internal List<string> TaskPuts { get; } = [];
    internal Action<object>? RecordPut { get; set; }
    internal int Requests { get; private set; }
    internal bool RejectWrites { get; set; }
    internal bool RejectTaskLists { get; set; }
    internal bool RejectTaskUpdates { get; set; }
    internal bool RejectTaskUpdateReplies { get; set; }
    internal Func<string, string> TokenOwner { get; set; } = token => token;

    internal HeldReply Hold(string resource, string action) => _hold = new(resource, action);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var address = request.RequestUri!;
        var route = address.AbsolutePath;
        int lastSlash = route.LastIndexOf('/');
        if (int.TryParse(route.AsSpan(lastSlash + 1), out _))
            route = route[..lastSlash] + "/{id}";
        if (!Routes.Contains($"{request.Method} {route}"))
        {
            string message = $"Unexpected SessionApi request: {request.Method} {address.PathAndQuery}";
            _invalidRequests.Enqueue(message);
            throw new InvalidOperationException(message);
        }

        Requests++;
        var path = address.AbsolutePath.Split('/');
        path[2] = path[2].ToLowerInvariant();
        var owner = TokenOwner(request.Headers.Authorization!.Parameter!);
        var account = Accounts[owner];
        var method = request.Method;
        if (RejectTaskLists && path[3] == "GetAllTasksForUser") return new(HttpStatusCode.ServiceUnavailable);
        bool taskUpdate = path[2] == "task" && method == HttpMethod.Put;
        if ((RejectWrites && method != HttpMethod.Get || RejectTaskUpdates && taskUpdate) && !path[3].Equals("RequestUpdateEmail", StringComparison.OrdinalIgnoreCase))
            return new(HttpStatusCode.ServiceUnavailable);
        if (method != HttpMethod.Get) Writes.Add($"{owner}:{method}:{path[3]}");

        var response = path[2] switch
        {
            "task" => await HandleRows(account.Tasks, x => x.Id, (x, id, time) => (x.Id, x.ServerLastUpdated) = (id, time), x => x.ClientLastUpdated, request, path, cancellationToken),
            "project" => await HandleRows(account.Projects, x => x.Id, (x, id, time) => (x.Id, x.ServerLastUpdated) = (id, time), x => x.ClientLastUpdated, request, path, cancellationToken),
            "context" => await HandleRows(account.Contexts, x => x.Id, (x, id, time) => (x.Id, x.ServerLastUpdated) = (id, time), x => x.ClientLastUpdated, request, path, cancellationToken),
            "user" => await HandleUser(account, request, path[3], cancellationToken),
            _ => throw new InvalidOperationException(address.ToString())
        };
        if (taskUpdate && RejectTaskUpdateReplies)
        {
            response.Dispose();
            response = new(HttpStatusCode.ServiceUnavailable);
        }
        if (_hold is { } hold && hold.Resource == path[2] && string.Equals(hold.Action, path[3], StringComparison.OrdinalIgnoreCase))
        {
            _hold = null;
            await hold.WaitForRelease();
        }
        return response;
    }

    private async Task<HttpResponseMessage> HandleRows<T>(
        List<T> rows, Func<T, int?> id, Action<T, int, DateTimeOffset> initialize,
        Func<T, DateTimeOffset> clientTime, HttpRequestMessage request, string[] path, CancellationToken cancellationToken)
    {
        var owner = TokenOwner(request.Headers.Authorization!.Parameter!);
        var account = Accounts[owner];
        if (request.Method == HttpMethod.Get)
        {
            if (path.Length == 4) return Json(rows.Select(row => ReadRow(row, account)).ToList());
            var found = rows.SingleOrDefault(r => id(r) == int.Parse(path[4]));
            return found == null ? new(HttpStatusCode.NoContent) : Json(ReadRow(found, account));
        }
        var sent = (await request.Content!.ReadFromJsonAsync<T>(cancellationToken))!;
        if (request.Method == HttpMethod.Post &&
            request.Headers.TryGetValues("Idempotency-Key", out var keys))
        {
            var key = (owner, path[2], Guid.Parse(keys.Single()));
            if (_keys.TryGetValue(key, out int prior) && rows.Find(row => id(row) == prior) is { } hit)
                return Json(hit);
            if (!ValidParents(sent)) return new(HttpStatusCode.BadRequest);
            initialize(sent, ++_nextId, clientTime(sent).AddTicks(1));
            _keys[key] = _nextId;
            rows.Add(sent);
            return Json(sent);
        }
        if (request.Method == HttpMethod.Post)
        {
            if (!ValidParents(sent)) return new(HttpStatusCode.BadRequest);
            initialize(sent, ++_nextId, clientTime(sent).AddTicks(1));
            rows.Add(sent);
            return Json(sent);
        }

        if (UseSqlShape && request.Method == HttpMethod.Delete &&
            (path[2] == "project" && account.Tasks.Exists(task => task.ProjectId == id(sent)) ||
             path[2] == "context" && account.Tasks.Exists(task => task.ContextId == id(sent))))
            return new(HttpStatusCode.Conflict);
        if (request.Method == HttpMethod.Put && !ValidParents(sent)) return new(HttpStatusCode.BadRequest);

        rows.RemoveAll(r => id(r) == id(sent));
        if (request.Method == HttpMethod.Put)
        {
            RecordPut?.Invoke(sent!);
            rows.Add(sent);
            if (sent is TaskModel task) TaskPuts.Add(task.TaskName);
        }
        return new(HttpStatusCode.OK);

        bool ValidParents(T value)
        {
            if (!UseSqlShape || value is not TaskModel task) return true;
            task.ProjectName = task.ContextName = null!;
            return (!task.ProjectId.HasValue || account.Projects.Exists(p => p.Id == task.ProjectId))
                && (!task.ContextId.HasValue || account.Contexts.Exists(c => c.Id == task.ContextId));
        }
    }

    private static async Task<HttpResponseMessage> HandleUser(
        Account account, HttpRequestMessage request, string action, CancellationToken cancellationToken)
    {
        switch (action.ToLowerInvariant())
        {
            case "getcurrentuser": return Json(account.User);
            case "getcurrentusersettings": return Json(account.Settings);
            case "updatename": account.User = (await request.Content!.ReadFromJsonAsync<UserModel>(cancellationToken))!; break;
            case "put": account.Settings = (await request.Content!.ReadFromJsonAsync<UserSettingsModel>(cancellationToken))!; break;
            case "requestupdateemail": break;
            default: throw new InvalidOperationException(action);
        }
        return new(HttpStatusCode.OK);
    }

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    internal sealed class Account(string owner)
    {
        internal UserModel User { get; set; } = new() { Id = owner, FirstName = owner };
        internal UserSettingsModel Settings { get; set; } = new() { Id = owner, CleanUpDelayDays = 7, DeleteDelayDays = 30 };
        internal List<TaskModel> Tasks { get; } =
        [
            new() { Id = 1, UserId = owner, TaskName = $"{owner} task 1", InboxIndex = 0 },
            new() { Id = 2, UserId = owner, TaskName = $"{owner} task 2", InboxIndex = 1 }
        ];
        internal List<ProjectModel> Projects { get; } = [new() { Id = 1, UserId = owner, ProjectName = $"{owner} project", OrderIndex = 0 }];
        internal List<ContextModel> Contexts { get; } = [new() { Id = 1, UserId = owner, ContextName = $"{owner} context", OrderIndex = 0 }];
    }

    internal sealed class HeldReply(string resource, string action) : IDisposable
    {
        private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Resource { get; } = resource;
        internal string Action { get; } = action;
        internal Task Arrived => _arrived.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        internal Task WaitForRelease() { _arrived.SetResult(); return _release.Task; }
        internal void Release() => _release.TrySetResult();
        public void Dispose() => Release();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) APIClient.Dispose();
        base.Dispose(disposing);
        // report unknown addresses even when the client caught the exception during a sync
        if (disposing && !_invalidRequests.IsEmpty)
            Assert.Fail(string.Join(Environment.NewLine, _invalidRequests.Distinct()));
    }

    public string GetLoggedInUserId() => APIClient.DefaultRequestHeaders.Authorization!.Parameter!;
    public Task<AuthenticatedUser> AuthenticateAsync(string username, string password) => throw new NotSupportedException();
    public Task GetLoggedInUserInfoAsync(string token) => throw new NotSupportedException();
    public void LogOutUser() => throw new NotSupportedException();
}
