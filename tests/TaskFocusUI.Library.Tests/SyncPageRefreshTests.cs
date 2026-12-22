using AutoMapper;
using Microsoft.Extensions.Logging.Abstractions;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class SyncPageRefreshTests : IDisposable
{
    private readonly CompletedTaskCleanupTests.TaskApi _api = new();
    private readonly DataState _state = new();
    private readonly DataService _data;
    private readonly DataSyncService _sync;
    private readonly SyncClock _clock = new();
    private readonly List<string> _events = [];
    private DateTimeOffset _cursor;

    public SyncPageRefreshTests()
    {
        IMapper mapper = new MapperConfiguration(cfg =>
        {
            cfg.CreateMap<UserModel, UserDisplayModel>().ReverseMap();
            cfg.CreateMap<UserSettingsModel, UserSettingsDisplayModel>().ReverseMap();
            cfg.CreateMap<TaskModel, TaskDisplayModel>().ReverseMap();
            cfg.CreateMap<ProjectModel, ProjectDisplayModel>().ReverseMap();
            cfg.CreateMap<ContextModel, ContextDisplayModel>().ReverseMap();
        }).CreateMapper();

        var helper = new DataHelper(mapper, _state);
        var users = new UserEndpoint(_api);
        var tasks = new TaskEndpoint(_api);
        var projects = new ProjectEndpoint(_api);
        var contexts = new ContextEndpoint(_api);
        _data = new DataService(mapper, helper, _state, users, tasks, projects, contexts, NullLogger<DataService>.Instance);
        _sync = new DataSyncService(mapper, helper, _state, users, tasks, projects, contexts, NullLogger<DataSyncService>.Instance, _data)
        {
            Clock = _clock
        };
        _state.DataStateChanged += (kind, _) =>
        {
            if (kind is "Tasks" or "Projects" or "Contexts") _events.Add(kind);
        };
    }

    private List<TaskDisplayModel> Tasks => _data.GetDataStateTasks()!;
    private List<ProjectDisplayModel> Projects => _data.GetDataStateProjects()!;
    private List<ContextDisplayModel> Contexts => _data.GetDataStateContexts()!;

    private async Task Load()
    {
        Assert.True(await _sync.TrySync());
        SetCursor(DateTimeOffset.Now.AddMinutes(-2));
    }

    private void SetCursor(DateTimeOffset cursor)
    {
        _cursor = cursor;
        _state.SetLastSync(cursor);
    }

    private async Task Sync()
    {
        _events.Clear();
        Assert.True(await _sync.TrySync());
        Assert.Equal(ESyncStatus.Synchronized, _data.GetCurrentSyncStatus());
        Assert.True(_state.GetLastSync() > _cursor);
    }

    private void AddCollections()
    {
        _api.Projects.AddRange([
            new() { Id = 1, ProjectName = "First project", OrderIndex = 0 },
            new() { Id = 2, ProjectName = "Second project", OrderIndex = 1 }
        ]);
        _api.Contexts.AddRange([
            new() { Id = 1, ContextName = "First context", OrderIndex = 0 },
            new() { Id = 2, ContextName = "Second context", OrderIndex = 1 }
        ]);
    }

    private async Task AssertPageListsStayInPlace()
    {
        var lists = (Tasks, Projects, Contexts);
        var tasks = Tasks.ToArray();
        var projects = Projects.ToArray();
        var contexts = Contexts.ToArray();

        await Sync();

        Assert.True(_events.Count == 0, string.Join(", ", _events));
        Assert.Same(lists.Tasks, Tasks);
        Assert.Same(lists.Projects, Projects);
        Assert.Same(lists.Contexts, Contexts);
        Assert.Equal<TaskDisplayModel>(tasks, Tasks, ReferenceEqualityComparer.Instance);
        Assert.Equal<ProjectDisplayModel>(projects, Projects, ReferenceEqualityComparer.Instance);
        Assert.Equal<ContextDisplayModel>(contexts, Contexts, ReferenceEqualityComparer.Instance);
    }

    [Fact]
    public async Task QuietSyncKeepsPageListsAndRows()
    {
        _api.Add(1);
        AddCollections();
        await Load();

        await AssertPageListsStayInPlace();
    }

    [Fact]
    public async Task UnchangedRowsStampedAtTheLastSyncKeepPageListsAndCountAsUnchanged()
    {
        var stamp = DateTimeOffset.Now.AddMinutes(-2);
        _api.Add(1);
        AddCollections();
        _api.Tasks[0].ServerLastUpdated = stamp;
        foreach (var project in _api.Projects) project.ServerLastUpdated = stamp;
        foreach (var context in _api.Contexts) context.ServerLastUpdated = stamp;
        await Load();
        SetCursor(stamp);

        await AssertPageListsStayInPlace();

        Assert.Equal(0, _data.GetDataStateLastSyncResult().NumRowsUpdated);
    }

    [Fact]
    public async Task CancellingACreateBeforePushDoesNotRefreshThePageAtSync()
    {
        _api.Add(1);
        AddCollections();
        await Load();
        _data.AddTask(new TaskDisplayModel { TaskName = "Cancelled" });
        _data.DeleteTask(Tasks.Single(x => x.Id == null));

        await AssertPageListsStayInPlace();

        Assert.Empty(_api.Writes);
    }

    [Fact]
    public async Task QuietSyncKeepsPageListsSortedInPlace()
    {
        _api.Add(1);
        AddCollections();
        await Load();
        Projects.Sort((a, b) => Nullable.Compare(b.OrderIndex, a.OrderIndex));
        Contexts.Sort((a, b) => Nullable.Compare(b.OrderIndex, a.OrderIndex));

        Assert.Equal([2, 1], Projects.Select(x => x.Id));
        Assert.Equal([2, 1], Contexts.Select(x => x.Id));
        await AssertPageListsStayInPlace();
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    [InlineData("context")]
    public async Task AcknowledgingACreateRebuildsThePageLists(string kind)
    {
        await Load();
        var entered = HoldCreateReply(out var release);
        var sync = kind == "task" ? Task.CompletedTask : NextSyncResult();
        switch (kind)
        {
            case "task":
                _data.AddTask(new TaskDisplayModel { TaskName = "New" });
                sync = Sync();
                break;
            case "project": _data.AddProject(new ProjectModel { ProjectName = "New" }); break;
            case "context": _data.AddContext(new ContextModel { ContextName = "New" }); break;
        }
        var lists = (Tasks, Projects, Contexts);
        ISyncableData Acknowledged() => kind switch
        {
            "task" => Assert.Single(Tasks),
            "project" => Assert.Single(Projects),
            _ => Assert.Single(Contexts)
        };
        var pending = Acknowledged();
        using var rename = pending is TaskDisplayModel draft
            ? _data.CaptureTaskField(draft, nameof(draft.TaskName), "After create")
            : null;
        try
        {
            await WaitFor(entered);
            Assert.Null(pending.Id);
            _events.Clear();
        }
        finally
        {
            release.SetResult();
            await WaitFor(sync);
        }

        AssertRebuilt(lists);
        if (kind == "task")
        {
            var saved = Assert.Single(Tasks);
            Assert.Equal(Assert.Single(_api.Tasks).Id, saved.Id);
            Assert.NotNull(saved.Id);
            Assert.Equal("New", saved.TaskName);
            Assert.NotNull(pending.Id);
            Assert.Equal(pending.Id, saved.Id);
            Assert.NotSame(pending, saved);
            _data.AdmitEdit(rename);
            Assert.Equal("After create", saved.TaskName);
            return;
        }
        Assert.NotNull(pending.Id);
        Assert.Equal(pending.Id, Acknowledged().Id);
        Assert.NotSame(pending, Acknowledged());
    }

    [Fact]
    public async Task AContextAcknowledgedDuringTaskAssignmentRefreshesTheGroup()
    {
        _api.Add(1);
        await Load();
        var entered = HoldCreateReply(out var release);
        var sync = NextSyncResult();
        _data.AddContext(new ContextModel { ContextName = "Errands" });
        var lists = (Tasks, Projects, Contexts);
        try
        {
            await WaitFor(entered);
            var pending = Assert.Single(Contexts);
            Assert.Null(pending.Id);
            var task = Assert.Single(Tasks);
            task.ContextName = pending.ContextName;
            _data.UpdateTaskData(task);
            Assert.Same(task, Assert.Single(InContext(pending)));
            _events.Clear();
        }
        finally
        {
            release.SetResult();
            await WaitFor(sync);
        }

        AssertRebuilt(lists);
        var acknowledged = Assert.Single(Contexts);
        Assert.NotNull(acknowledged.Id);
        Assert.Equal(acknowledged.Id, Assert.Single(InContext(acknowledged)).ContextId);
    }

    private Task HoldCreateReply(out TaskCompletionSource reply)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.BeforeCreateReply = () =>
        {
            entered.SetResult();
            return release.Task;
        };
        reply = release;
        return entered.Task;
    }

    private Task NextSyncResult()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _state.DataStateChanged += OnChange;
        return completed.Task;

        void OnChange(string property, IDataState state)
        {
            if (property != nameof(EDataRefreshType.SyncResult)) return;
            _state.DataStateChanged -= OnChange;
            completed.SetResult();
        }
    }

    private static Task WaitFor(Task task) =>
        task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

    private IEnumerable<TaskDisplayModel> InContext(ContextDisplayModel context) =>
        Tasks.Where(task => !task.CleanedUp && (context.Id.HasValue
            ? task.ContextId == context.Id
            : task.ContextId == null && task.ContextName == context.ContextName));

    [Fact]
    public async Task ALocalEditSurvivesARemoteChangeToTheSameField()
    {
        _api.Add(1);
        await Load();
        using var rename = _data.CaptureTaskField(Tasks[0], nameof(TaskModel.TaskName), "Local");
        _data.AdmitEdit(rename);
        _api.Tasks[0].TaskName = "Remote";
        var remoteDue = DateTime.Today.AddDays(5);
        _api.Tasks[0].DueDate = remoteDue;
        _api.Tasks[0].ClientLastUpdated = _api.Tasks[0].ServerLastUpdated = DateTimeOffset.Now.AddMinutes(1);
        var lists = (Tasks, Projects, Contexts);

        await Sync();

        AssertRebuilt(lists);
        var visible = Assert.Single(Tasks);
        var stored = Assert.Single(_api.Tasks);
        Assert.Equal(("Local", remoteDue), (visible.TaskName, visible.DueDate));
        Assert.Equal(("Local", remoteDue), (stored.TaskName, stored.DueDate));
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    [InlineData("context")]
    public async Task PullingAnInsertUpdateAndRemovalRefreshesThePage(string kind)
    {
        _api.Add(1);
        _api.Add(2);
        AddCollections();
        await Load();
        var stamp = DateTimeOffset.Now;
        switch (kind)
        {
            case "task":
                _api.Tasks.RemoveAt(0);
                _api.Tasks[0].TaskName = "Updated";
                _api.Tasks[0].ServerLastUpdated = stamp;
                _api.Add(3);
                _api.Tasks[^1].ServerLastUpdated = stamp;
                break;
            case "project":
                _api.Projects.RemoveAt(0);
                _api.Projects[0].ProjectName = "Updated";
                _api.Projects[0].ServerLastUpdated = stamp;
                _api.Projects.Add(new() { Id = 3, ProjectName = "New", OrderIndex = 2, ServerLastUpdated = stamp });
                break;
            case "context":
                _api.Contexts.RemoveAt(0);
                _api.Contexts[0].ContextName = "Updated";
                _api.Contexts[0].ServerLastUpdated = stamp;
                _api.Contexts.Add(new() { Id = 3, ContextName = "New", OrderIndex = 2, ServerLastUpdated = stamp });
                break;
        }
        var lists = (Tasks, Projects, Contexts);

        await Sync();

        AssertRebuilt(lists);
        Assert.Equal(kind switch { "task" => "Tasks", "project" => "Projects", _ => "Contexts" }, _events[0]);
        Assert.Equal(4, _events.Count);
        switch (kind)
        {
            case "task":
                Assert.Equal([(2, "Updated"), (3, "Task 3")], Tasks.Select(x => (x.Id, x.TaskName)));
                break;
            case "project":
                Assert.Equal([(2, "Updated", 1), (3, "New", 2)], Projects.Select(x => (x.Id, x.ProjectName, x.OrderIndex)));
                break;
            case "context":
                Assert.Equal([(2, "Updated", 1), (3, "New", 2)], Contexts.Select(x => (x.Id, x.ContextName, x.OrderIndex)));
                break;
        }
    }

    [Fact]
    public async Task APulledTaskUsesItsCurrentParentName()
    {
        _api.Add(1);
        AddCollections();
        var remote = _api.Tasks[0];
        remote.ProjectId = 1;
        remote.ProjectName = _api.Projects[0].ProjectName;
        remote.ServerLastUpdated = DateTimeOffset.Now.AddMinutes(-2);
        await Load();
        SetCursor(remote.ServerLastUpdated);
        _api.Projects[0].ProjectName = "Renamed";
        _api.Projects[0].ServerLastUpdated = remote.ServerLastUpdated;
        var lists = (Tasks, Projects, Contexts);

        await Sync();

        AssertRebuilt(lists);
        Assert.Equal("Renamed", Assert.Single(Tasks).ProjectName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PullingOnlyANameOrSettingsChangeRefreshesThePage(bool name)
    {
        _api.Add(1);
        await Load();
        var lists = (Tasks, Projects, Contexts);
        if (name)
        {
            _api.User.LastName = "From server";
            _api.User.ServerLastUpdated = DateTimeOffset.Now;
        }
        else _api.SaveSettingsElsewhere(settings => settings.DeleteDelayDays = 60);

        await Sync();

        AssertRebuilt(lists);
        if (name) Assert.Equal("From server", _data.GetDataStateCurrentUser()!.LastName);
        else Assert.Equal(60, _data.GetDataStateUserSettings()!.DeleteDelayDays);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewTimestampsReachTheRowsAlreadyOnThePage(bool server)
    {
        _api.Add(1);
        AddCollections();
        await Load();
        DateTimeOffset[] stamps = [_cursor.AddSeconds(1), _cursor.AddSeconds(2), _cursor.AddSeconds(3)];
        if (server) (_api.Tasks[0].ServerLastUpdated, _api.Projects[0].ServerLastUpdated, _api.Contexts[0].ServerLastUpdated) = (stamps[0], stamps[1], stamps[2]);
        else (_api.Tasks[0].ClientLastUpdated, _api.Projects[0].ClientLastUpdated, _api.Contexts[0].ClientLastUpdated) = (stamps[0], stamps[1], stamps[2]);
        if (!server) _api.Projects[0].ServerLastUpdated = _api.Contexts[0].ServerLastUpdated = _cursor;
        var (task, project, context) = (Tasks[0], Projects[0], Contexts[0]);

        await Sync();

        Assert.Empty(_events);
        Assert.Same(task, Tasks[0]);
        Assert.Same(project, Projects[0]);
        Assert.Same(context, Contexts[0]);
        Assert.Equal(stamps, server
            ? [task.ServerLastUpdated, project.ServerLastUpdated, context.ServerLastUpdated]
            : [task.ClientLastUpdated, project.ClientLastUpdated, context.ClientLastUpdated]);

        using var rename = _data.CaptureTaskField(task, nameof(TaskModel.TaskName), "Later");
        _data.AdmitEdit(rename);
        await Sync();
        Assert.Equal("Later", Assert.Single(_api.Tasks).TaskName);
    }

    [Fact]
    public async Task ACompletedRowTakesTheServersCompletionTimeInPlace()
    {
        _api.Add(1);
        await Load();
        var row = Assert.Single(Tasks);
        using var complete = _data.CaptureTaskField(row, nameof(TaskModel.Completed), true);
        _data.AdmitEdit(complete);

        await Sync();

        Assert.Same(row, Assert.Single(Tasks));
        Assert.NotNull(row.DateCompleted);
        Assert.Equal(Assert.Single(_api.Tasks).DateCompleted, row.DateCompleted);
    }

    [Fact]
    public async Task AnEditMadeDuringTheFetchStaysOnTheRowAndIsSentNext()
    {
        _api.Add(1);
        _api.Tasks[0].ServerLastUpdated = DateTimeOffset.Now;
        await Load();
        var row = Assert.Single(Tasks);
        _api.OnPull = () =>
        {
            using var rename = _data.CaptureTaskField(row, nameof(TaskModel.TaskName), "During");
            _data.AdmitEdit(rename);
        };

        await Sync();

        Assert.Same(row, Assert.Single(Tasks));
        Assert.Equal("During", row.TaskName);
        Assert.Equal("Task 1", Assert.Single(_api.Tasks).TaskName);

        await Sync();

        Assert.Same(row, Assert.Single(Tasks));
        Assert.Equal("During", Assert.Single(_api.Tasks).TaskName);
    }

    [Fact]
    public async Task ExpiryNotifiesThePageBeforeSendingTheDelete()
    {
        _api.Add(1, daysSinceCompleted: 40, cleanedUp: true);
        await Load();
        var observed = false;
        _api.OnEveryDelete = () =>
        {
            Assert.Empty(Tasks);
            Assert.Contains("Tasks", _events);
            observed = true;
        };

        await Sync();

        Assert.True(observed);
        Assert.Empty(_api.Tasks);
    }

    [Fact]
    public async Task FinalCleanupShowsTheChangeAndQueuesItForTheNextPush()
    {
        _api.Add(1, daysSinceCompleted: 2);
        await Load();
        var settings = _data.GetDataStateUserSettings()!;
        settings.CleanUpImmediately = true;
        _data.UpdateSettingsData(settings);

        await Sync();

        Assert.True(Assert.Single(Tasks).CleanedUp);
        Assert.Single(_state.GetChangedTaskData());
        var cleanup = Assert.Single(_state.GetSession().PendingFields, field => field.Field == nameof(TaskModel.CleanedUp));
        Assert.Equal(true, cleanup.Value);
        Assert.False(Assert.Single(_api.Tasks).CleanedUp);
        Assert.Contains("Tasks", _events);

        await Sync();
        Assert.True(Assert.Single(_api.Tasks).CleanedUp);
        Assert.Empty(_state.GetChangedTaskData());
    }

    [Fact]
    public async Task SignOutSavesAReopenBeforeTheNextSignInAndCleanup()
    {
        _api.Add(1, daysSinceCompleted: 10);
        _api.Settings.DeleteDelayDays = 90;
        await Load();
        Tasks[0].Completed = false;
        _data.UpdateTaskData(Tasks[0]);
        _api.FailNext = "PUT 1";
        Assert.False(await _sync.TrySync());

        Assert.True(await _sync.SaveBeforeLeavingAsync(() => Task.FromResult(false)));
        _data.ResetDataStateOnLogout();
        await Load();
        var reloaded = Assert.Single(Tasks);
        Assert.False(reloaded.Completed);
        Assert.False(reloaded.CleanedUp);
        await Sync();

        var task = Assert.Single(Tasks);
        Assert.False(task.Completed);
        Assert.False(task.CleanedUp);
        Assert.False(Assert.Single(_api.Tasks).Completed);
        Assert.Empty(_state.GetChangedTaskData());
    }

    [Fact]
    public async Task MidnightRefreshesATaskWhoseDueLabelChangesFromTomorrowToToday()
    {
        var today = DateTimeOffset.Now;
        _api.Add(1, todayIndex: 0);
        _api.Tasks[0].DueDate = today.Date;
        _clock.UtcNow = new DateTimeOffset(today.Date.AddDays(-1)).ToUniversalTime();
        await Load();
        _clock.UtcNow = today.ToUniversalTime();
        var lists = (Tasks, Projects, Contexts);

        await Sync();

        AssertRebuilt(lists);
        Assert.Equal(today.Date, Assert.Single(Tasks).DueDate);
        Assert.Empty(_api.Writes);
    }

    [Fact]
    public async Task MidnightDuringInitialLoadRefreshesDueLabelsOnTheFirstFollowingSync()
    {
        var midnight = new DateTimeOffset(DateTime.Today.AddDays(1));
        _api.Add(1);
        _api.Tasks[0].DueDate = midnight.Date.AddDays(1);
        _clock.UtcNow = midnight.AddSeconds(-1).ToUniversalTime();
        _state.DataStateChanged += CrossMidnightWhenPagesLoad;

        Assert.True(await _sync.TrySync());
        Assert.Equal(midnight.AddSeconds(1), _state.GetLastSync());
        var lists = (Tasks, Projects, Contexts);
        _clock.UtcNow = midnight.AddMinutes(3).ToUniversalTime();

        await Sync();

        AssertRebuilt(lists);
        Assert.Empty(_api.Writes);

        void CrossMidnightWhenPagesLoad(string kind, IDataState _)
        {
            if (kind != "Contexts") return;
            _clock.UtcNow = midnight.AddSeconds(1).ToUniversalTime();
            _state.DataStateChanged -= CrossMidnightWhenPagesLoad;
        }
    }

    [Fact]
    public async Task MidnightAfterTheRefreshDecisionRefreshesDueLabelsOnTheNextSync()
    {
        var midnight = new DateTimeOffset(DateTime.Today.AddDays(1));
        _api.Add(1);
        _api.Tasks[0].DueDate = midnight.Date.AddDays(1);
        await Load();
        SetCursor(midnight.AddMinutes(-2));
        _clock.UtcNow = midnight.AddSeconds(-1).ToUniversalTime();
        _clock.Step = TimeSpan.FromSeconds(2);

        await AssertPageListsStayInPlace();
        Assert.Equal(midnight.AddSeconds(1), _state.GetLastSync());
        var lists = (Tasks, Projects, Contexts);

        await Sync();

        AssertRebuilt(lists);
        Assert.Empty(_api.Writes);
        await AssertPageListsStayInPlace();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData(21, false)]
    public async Task MidnightKeepsPageRowsWhoseLabelsAndTodayMembershipStayTheSame(int? daysUntilDue, bool starred)
    {
        var today = DateTimeOffset.Now;
        _api.Add(1, todayIndex: starred ? 0 : null);
        if (daysUntilDue.HasValue) _api.Tasks[0].DueDate = today.Date.AddDays(daysUntilDue.Value);
        _clock.UtcNow = new DateTimeOffset(today.Date.AddDays(-1)).ToUniversalTime();
        await Load();
        _clock.UtcNow = today.ToUniversalTime();

        await AssertPageListsStayInPlace();
    }

    private void AssertRebuilt((List<TaskDisplayModel> Tasks, List<ProjectDisplayModel> Projects, List<ContextDisplayModel> Contexts) before)
    {
        Assert.NotSame(before.Tasks, Tasks);
        Assert.NotSame(before.Projects, Projects);
        Assert.NotSame(before.Contexts, Contexts);
        Assert.Contains("Tasks", _events);
        Assert.Contains("Projects", _events);
        Assert.Contains("Contexts", _events);
    }

    private sealed class SyncClock : TimeProvider
    {
        public DateTimeOffset? UtcNow { get; set; }
        public TimeSpan Step { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            if (UtcNow is not DateTimeOffset now) return base.GetUtcNow();
            UtcNow = now + Step;
            return now;
        }
    }

    public void Dispose() => _api.Dispose();
}
