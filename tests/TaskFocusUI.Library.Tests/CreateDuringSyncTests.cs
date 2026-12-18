using System.Net;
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

public sealed class CreateDuringSyncTests : IDisposable
{
    private readonly DataState _state = new();
    private readonly FakeApi _api = new();
    private readonly DataService _data;
    private readonly DataSyncService _sync;

    public CreateDuringSyncTests()
    {
        var mapper = new MapperConfiguration(config =>
        {
            config.CreateMap<TaskModel, TaskDisplayModel>().ReverseMap();
            config.CreateMap<ProjectModel, ProjectDisplayModel>().ReverseMap();
            config.CreateMap<ContextModel, ContextDisplayModel>().ReverseMap();
            config.CreateMap<UserModel, UserDisplayModel>();
            config.CreateMap<UserSettingsModel, UserSettingsDisplayModel>().ReverseMap();
        }).CreateMapper();
        var helper = new DataHelper(mapper, _state);
        var users = new UserEndpoint(_api);
        var tasks = new TaskEndpoint(_api);
        var projects = new ProjectEndpoint(_api);
        var contexts = new ContextEndpoint(_api);
        _data = new(mapper, helper, _state, users, tasks, projects, contexts, NullLogger<DataService>.Instance);

        // drive sync explicitly so AddProject cannot start a retry while the test holds the pull
        var syncData = new DataService(mapper, helper, _state, users, tasks, projects, contexts, NullLogger<DataService>.Instance);
        _sync = new(mapper, helper, _state, users, tasks, projects, contexts, NullLogger<DataSyncService>.Instance, syncData);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    public async Task CreateDuringDeletionReadStaysOnPageAndIsAcknowledgedOnNextSync(string resource)
    {
        await LoadAsync();
        await DuringListReadAsync(resource, resource == "task" ? 1 : 2, () => Add(resource, "New", completed: resource == "task"));

        var saved = Assert.Single(Saved(resource));
        var page = Assert.Single(Page(resource));
        var queued = Assert.Single(Queued(resource));
        Assert.NotNull(queued.TempLocalId);
        foreach (var copy in new[] { saved, page, queued })
        {
            Assert.Equal("New", Name(copy));
            Assert.Null(copy.Id);
            Assert.Equal(queued.TempLocalId, copy.TempLocalId);
        }
        Assert.Empty(_api.PostedNames);

        if (resource == "task")
        {
            await DuringListReadAsync(resource, 1, () =>
                Assert.Equal(FakeApi.User, Assert.IsType<TaskDisplayModel>(Assert.Single(Page(resource))).UserId));
        }
        else Assert.True(await _sync.TrySync());

        var serverId = Assert.Single(_api.ServerIds(resource));
        Assert.Equal(new[] { "New" }, _api.PostedNames);
        var acknowledged = new[] { Assert.Single(Saved(resource)), Assert.Single(Page(resource)) };
        ISyncableData[] copies = resource == "task" ? [page, .. acknowledged] : [saved, page, queued, .. acknowledged];
        foreach (var copy in copies)
        {
            Assert.Equal(serverId, copy.Id);
            Assert.Null(copy.TempLocalId);
            Assert.Equal(_api.LastCreateServerTime, copy.ServerLastUpdated);
            Assert.Equal(_api.LastCreateClientTime, copy.ClientLastUpdated);
            if (copy is TaskDisplayModel done) Assert.Equal(_api.CompletionDate, done.DateCompleted);
        }
        if (resource == "task") Assert.Equal(FakeApi.User, Assert.IsType<TaskDisplayModel>(page).UserId);
        else
            foreach (var copy in new[] { saved, page, queued })
                Assert.Equal(FakeApi.User, ((ProjectDisplayModel)copy).UserId);
        Assert.Empty(Queued(resource));
        Assert.Equal(ESyncStatus.Synchronized, _data.GetCurrentSyncStatus());
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    public async Task DeletingJustPostedItemDoesNotCancelNewSiblingOrReuseItsTemporaryId(string resource)
    {
        await LoadAsync();
        Add(resource, "First");
        var first = Assert.Single(Page(resource));
        var firstTemporaryId = first.TempLocalId;
        int? secondTemporaryId = null;
        await DuringListReadAsync(resource, resource == "task" ? 1 : 2, () =>
        {
            Add(resource, "Second");
            secondTemporaryId = Page(resource).Single(row => Name(row) == "Second").TempLocalId;
            Delete(first);
        });

        Assert.NotNull(secondTemporaryId);
        Assert.NotEqual(firstTemporaryId, secondTemporaryId);
        var second = Assert.Single(Page(resource));
        Assert.Equal("Second", Name(second));

        Assert.True(await _sync.TrySync());

        Assert.Equal(new[] { "First", "Second" }, _api.PostedNames);
        Assert.Equal(new[] { "Second" }, _api.ServerNames(resource));
        Assert.Equal("Second", Name(Assert.Single(Page(resource))));
        if (second is ProjectDisplayModel project)
        {
            Assert.Equal(project.OrderIndex, _api.PostedProjectOrders.Last());
        }
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    [InlineData("task", true)]
    public async Task RenameImmediatelyAfterCreateIsSavedOnNextSync(string resource, bool capturedBeforePost = false)
    {
        await LoadAsync();
        Add(resource, "Before");
        var page = Assert.Single(Page(resource));

        if (page is TaskDisplayModel draft)
        {
            using var beforePost = capturedBeforePost ? _data.CaptureTaskField(draft, nameof(draft.TaskName), "After") : null;
            await DuringListReadAsync(resource, 1, () =>
            {
                using var duringPull = capturedBeforePost ? null : _data.CaptureTaskField(draft, nameof(draft.TaskName), "After");
                _data.AdmitEdit(beforePost ?? duringPull);
                Assert.Equal("After", Name(Assert.Single(Page(resource))));
            });
        }
        else await DuringListReadAsync(resource, 1, () => Rename(page, "After"));

        Assert.True(await _sync.TrySync());
        Assert.Equal(new[] { "Before" }, _api.PostedNames);
        Assert.Equal(new[] { "After" }, _api.ServerNames(resource));
        Assert.Equal("After", Name(Assert.Single(Page(resource))));
        Assert.Empty(Queued(resource));
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    public async Task DeleteImmediatelyAfterCreateStaysOffPageAndReachesServer(string resource)
    {
        await LoadAsync();
        Add(resource, "Remove");
        var page = Assert.Single(Page(resource));

        await DuringListReadAsync(resource, 1, () => Delete(page));
        var rowsAfterPull = Page(resource).ToArray();

        Assert.True(await _sync.TrySync());

        Assert.Equal(new[] { "Remove" }, _api.PostedNames);
        Assert.Empty(_api.ServerIds(resource));
        Assert.Empty(rowsAfterPull);
        Assert.Empty(Page(resource));
        Assert.Empty(Queued(resource));
    }

    [Theory]
    [InlineData("project")]
    [InlineData("context")]
    public async Task RetryingDeleteAfterServerCommittedItClearsQueueAndReturnsToIdle(string resource)
    {
        if (resource == "context")
            _api.Contexts.Add(1, new ContextModel { Id = 1, ContextName = "Remove" });
        await LoadAsync();

        if (resource == "project")
        {
            Add(resource, "Remove");
            var project = Assert.Single(_data.GetDataStateProjects()!);
            await DuringListReadAsync(resource, 1, () => _data.DeleteProject(project));
        }
        else
        {
            _data.DeleteContext(Assert.Single(_data.GetDataStateContexts()!));
        }

        var queued = Assert.Single(Queued(resource));
        Assert.NotNull(queued.Deleted);
        Assert.Equal(queued.Id, Assert.Single(_api.ServerIds(resource)));
        _api.DeleteResponse = HttpStatusCode.ServiceUnavailable;
        Assert.False(await _sync.TrySync());
        Assert.Empty(_api.ServerIds(resource));
        Assert.Same(queued, Assert.Single(Queued(resource)));

        _api.DeleteLookups.Clear();
        Assert.True(await _sync.SaveBeforeLeavingAsync(() => Task.FromResult(false)));

        Assert.Equal((resource, queued.Id!.Value), Assert.Single(_api.DeleteLookups));
        Assert.Empty(Queued(resource));
        Assert.Empty(Page(resource));
        Assert.Equal(ESyncStatus.Synchronized, _data.GetCurrentSyncStatus());
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    public async Task RenameDuringCreatePostIsSavedOnSignOut(string resource)
    {
        await CreateWithRenameDuringPostAsync(resource);
        Assert.Equal(resource == "project" ? "After" : "Before", Assert.Single(_api.ServerNames(resource)));
        Assert.Equal("After", Name(Assert.Single(Page(resource))));

        if (resource == "project") Rename(Assert.Single(Page(resource)), "Final name");
        var expectedName = resource == "project" ? "Final name" : "After";
        Assert.True(await _sync.SaveBeforeLeavingAsync(() => Task.FromResult(false)));
        Assert.Equal(expectedName, Assert.Single(_api.ServerNames(resource)));
        Assert.Equal(expectedName, Name(Assert.Single(Saved(resource))));
        Assert.Empty(Queued(resource));
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    public async Task RetryingRenameAfterCreatePostSavesIt(string resource)
    {
        await CreateWithRenameDuringPostAsync(resource);

        Assert.Equal(resource == "project" ? "After" : "Before", Assert.Single(_api.ServerNames(resource)));
        Rename(Assert.Single(Page(resource)), "Final name");
        Assert.True(await _sync.TrySync());

        Assert.Equal("Final name", Assert.Single(_api.ServerNames(resource)));
        Assert.Equal("Final name", Name(Assert.Single(Page(resource))));
    }

    [Fact]
    public async Task TaskStoresAssignmentWhenItAndItsProjectAreCreatedTogether()
    {
        await LoadAsync();
        Task<bool>? requestedSync = null;
        _data.SyncRequestHandler += (_, _) => requestedSync = _sync.TrySync();
        await DuringListReadAsync("context", 2, () =>
        {
            // both deletion reads have finished, so AddProject's requested sync can push both rows
            Add("project", "New project");
            _data.AddTask(new TaskDisplayModel { TaskName = "Task", ProjectName = "New project" });
        });
        Assert.NotNull(requestedSync);
        Assert.True(await requestedSync.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        var projectId = Assert.Single(_api.Projects.Values).Id;
        Assert.Equal(projectId, Assert.Single(_api.Tasks.Values).ProjectId);
        Assert.Equal(projectId, Assert.Single(_data.GetDataStateTasks()!).ProjectId);
        Assert.Equal("New project", Assert.Single(_state.GetTasks()!).ProjectName);
    }

    [Fact]
    public async Task StoredProjectNamePreventsDuplicateAfterCreate()
    {
        await LoadAsync();
        var storedName = new string('x', 128);
        Add("project", storedName + " ");
        Assert.True(await _sync.TrySync());

        Assert.Equal(storedName, Assert.Single(_api.Projects.Values).ProjectName);
        Assert.Null(_data.AddProject(new ProjectModel { ProjectName = storedName }));
        Assert.Equal(storedName, Name(Assert.Single(Saved("project"))));
        Assert.Equal(storedName, Name(Assert.Single(Page("project"))));
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    public async Task FirstPullShowsAnotherDevicesRenameOfCreatedRow(string resource)
    {
        await LoadAsync();
        Add(resource, "Before");

        await DuringListReadAsync(resource, 1, () =>
        {
            var when = _api.LastCreateServerTime.AddTicks(1);
            if (resource == "task")
            {
                var row = Assert.Single(_api.Tasks.Values);
                row.TaskName = "Other edit";
                row.ClientLastUpdated = row.ServerLastUpdated = when;
            }
            else
            {
                var row = Assert.Single(_api.Projects.Values);
                row.ProjectName = "Other edit";
                row.ClientLastUpdated = row.ServerLastUpdated = when;
            }
        });

        Assert.Equal("Other edit", Name(Assert.Single(Saved(resource))));
        Assert.Equal("Other edit", Name(Assert.Single(Page(resource))));
    }

    [Fact]
    public async Task RemoteProjectDeletionShiftsPendingProjectOnPageAndInItsPost()
    {
        _api.Projects.Add(1, new ProjectModel { Id = 1, ProjectName = "Earlier", OrderIndex = 0 });
        await LoadAsync();
        ProjectDisplayModel? page = null;

        await DuringListReadAsync("project", 2, () =>
        {
            Add("project", "Later");
            page = _data.GetDataStateProjects()!.Single(project => project.ProjectName == "Later");
            _api.Projects.Remove(1);
        });

        Assert.NotNull(page);
        Assert.Equal(0, Assert.Single(_state.GetProjects()!).OrderIndex);
        Assert.Equal(0, Assert.Single(_data.GetDataStateProjects()!).OrderIndex);
        Assert.Equal(0, page.OrderIndex);
        Assert.Equal(0, Assert.Single(_state.GetChangedProjectData()).OrderIndex);

        Assert.True(await _sync.TrySync());

        Assert.Equal(0, Assert.Single(_api.PostedProjectOrders));
        Assert.Equal("Later", Assert.Single(_api.Projects.Values).ProjectName);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    public async Task TemporaryIdsAreNotReusedAfterSignOut(string resource)
    {
        await LoadAsync();
        Add(resource, "Older");
        var older = Assert.Single(Page(resource));
        _data.ResetDataStateOnLogout();
        await LoadAsync();
        Add(resource, "Newer");
        var newer = Assert.Single(Page(resource));

        Assert.NotNull(newer.TempLocalId);
        Assert.NotEqual(older.TempLocalId, newer.TempLocalId);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    public async Task RemoteDeletionRemovesSavedRowAndReindexesProjects(string resource)
    {
        _api.Tasks.Add(1, new TaskModel { Id = 1, TaskName = "Remote task" });
        _api.Projects.Add(1, new ProjectModel { Id = 1, ProjectName = "Remote project", OrderIndex = 0 });
        _api.Projects.Add(2, new ProjectModel { Id = 2, ProjectName = "Remaining", OrderIndex = 1 });
        await LoadAsync();

        await DuringListReadAsync(resource, resource == "task" ? 1 : 2, () =>
        {
            if (resource == "task") _api.Tasks.Remove(1);
            else _api.Projects.Remove(1);
        });

        Assert.DoesNotContain(Saved(resource), row => row.Id == 1);
        Assert.DoesNotContain(Page(resource), row => row.Id == 1);
        if (resource == "project")
        {
            Assert.Equal(0, Assert.Single(_state.GetProjects()!).OrderIndex);
            Assert.Equal(0, Assert.Single(_data.GetDataStateProjects()!).OrderIndex);
        }
        Assert.Empty(_api.PostedNames);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    public async Task CancelBeforePostNeverSendsTheCreate(string resource)
    {
        await LoadAsync();
        Add(resource, "Cancel");
        Delete(Assert.Single(Page(resource)));

        Assert.True(await _sync.TrySync());

        Assert.Empty(Saved(resource));
        Assert.Empty(Page(resource));
        Assert.Empty(Queued(resource));
        Assert.Empty(_api.PostedNames);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    public async Task DeletionReadRemovesRowsWithoutAnIdOrLiveQueuedCreate(string resource)
    {
        await LoadAsync();
        Add(resource, "Unqueued");
        if (resource == "task") _state.GetChangedTaskData().Clear();
        else _state.GetChangedProjectData().Clear();

        await DuringListReadAsync(resource, resource == "task" ? 1 : 2, () => Add(resource, "Already deleted", deleted: DateTimeOffset.Now));

        Assert.Empty(Saved(resource));
        Assert.Empty(Page(resource));
        Assert.True(await _sync.TrySync());
        Assert.Empty(Queued(resource));
        Assert.Empty(_api.PostedNames);
    }

    private async Task LoadAsync()
    {
        await _data.FetchAllRemoteData();
        _state.SetLastSync(DateTimeOffset.UnixEpoch);
    }

    private async Task CreateWithRenameDuringPostAsync(string resource)
    {
        await LoadAsync();
        Add(resource, "Before");
        var page = Assert.Single(Page(resource));
        _api.BeforeCreateReply = () => Rename(page, "After");
        Assert.True(await _sync.TrySync());
    }

    private async Task DuringListReadAsync(string resource, int listRead, Action change)
    {
        var arrival = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.BeforeList = async requestedResource =>
        {
            if (requestedResource != resource || --listRead != 0) return;
            _api.BeforeList = null;
            arrival.SetResult();
            await release.Task;
        };

        var sync = _sync.TrySync();
        try
        {
            await arrival.Task.WaitAsync(TimeSpan.FromSeconds(10));
            change();
        }
        finally
        {
            release.SetResult();
            Assert.True(await sync);
        }
    }

    private IEnumerable<ISyncableData> Saved(string resource) =>
        resource == "task" ? _state.GetTasks()! : _state.GetProjects()!;

    private IEnumerable<ISyncableData> Page(string resource) =>
        resource switch
        {
            "task" => _data.GetDataStateTasks()!,
            "context" => _data.GetDataStateContexts()!,
            _ => _data.GetDataStateProjects()!
        };

    private IEnumerable<ISyncableData> Queued(string resource) =>
        resource switch
        {
            "task" => _state.GetChangedTaskData(),
            "context" => _state.GetChangedContextData(),
            _ => _state.GetChangedProjectData()
        };

    private void Add(string resource, string name, bool completed = false, DateTimeOffset? deleted = null)
    {
        if (resource == "task") _data.AddTask(new TaskDisplayModel { TaskName = name, Completed = completed, Deleted = deleted });
        else _data.AddProject(new ProjectModel { ProjectName = name, Completed = completed, Deleted = deleted });
    }

    private void Rename(ISyncableData row, string name)
    {
        if (row is TaskDisplayModel task)
        {
            task.TaskName = name;
            _data.UpdateTaskData(task);
        }
        else if (row is ProjectDisplayModel project)
        {
            using (var rename = _data.CaptureRename(project, name)) _data.SaveCollectionRename(rename);
        }
    }

    private void Delete(ISyncableData row)
    {
        if (row is TaskDisplayModel task) _data.DeleteTask(task);
        else _data.DeleteProject((ProjectDisplayModel)row);
    }

    private static string? Name(ISyncableData row) =>
        row is TaskDisplayModel task ? task.TaskName : ((ProjectDisplayModel)row).ProjectName;

    public void Dispose() => _api.Dispose();

    private sealed class FakeApi : HttpMessageHandler, IAPIHelper
    {
        public const string User = "unit-user";
        private int _nextId = 100;

        public FakeApi()
        {
            APIClient = new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("https://taskfocus.test") };
        }

        public HttpClient APIClient { get; }
        public Dictionary<int, TaskModel> Tasks { get; } = new();
        public Dictionary<int, ProjectModel> Projects { get; } = new();
        public Dictionary<int, ContextModel> Contexts { get; } = new();
        public Func<string, Task>? BeforeList { get; set; }
        public Action? BeforeCreateReply { get; set; }
        public HttpStatusCode DeleteResponse { get; set; } = HttpStatusCode.OK;
        public List<(string Resource, int Id)> DeleteLookups { get; } = new();
        public List<string> PostedNames { get; } = new();
        public List<int?> PostedProjectOrders { get; } = new();
        public DateTime CompletionDate { get; } = DateTime.UtcNow;
        public DateTimeOffset LastCreateServerTime { get; private set; }
        public DateTimeOffset LastCreateClientTime { get; private set; }

        public IEnumerable<int> ServerIds(string resource) => resource switch
        {
            "task" => Tasks.Keys,
            "context" => Contexts.Keys,
            _ => Projects.Keys
        };

        public IEnumerable<string> ServerNames(string resource) =>
            resource == "task" ? Tasks.Values.Select(task => task.TaskName) : Projects.Values.Select(project => project.ProjectName);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.Split('/');
            switch (path[2])
            {
                case "user" when path[3] == "GetCurrentUser":
                    return Reply(new UserModel { Id = User });
                case "user" when path[3] == "GetCurrentUserSettings":
                    return Reply(new UserSettingsModel());
                case "context" when path[3] == "GetAllContextsForUser":
                    if (BeforeList is { } beforeContexts) await beforeContexts("context");
                    return Reply(Contexts.Values.ToArray());
                case "task" when path[3] == "GetAllTasksForUser":
                    if (BeforeList is { } beforeTasks) await beforeTasks("task");
                    foreach (var row in Tasks.Values)
                        row.ProjectName = row.ProjectId is int id ? Projects[id].ProjectName : null!;
                    return Reply(Tasks.Values.ToArray());
                case "project" when path[3] == "GetAllProjectsForUser":
                    if (BeforeList is { } beforeProjects) await beforeProjects("project");
                    return Reply(Projects.Values.ToArray());
                case "task" when path[3] == "GetTaskById":
                    return Reply(Tasks[int.Parse(path[4])]);
                case "project" when path[3] == "GetProjectById":
                    int projectId = int.Parse(path[4]);
                    DeleteLookups.Add(("project", projectId));
                    return Projects.TryGetValue(projectId, out var existingProject)
                        ? Reply(existingProject) : new(HttpStatusCode.NoContent);
                case "context" when path[3] == "GetContextById":
                    int contextId = int.Parse(path[4]);
                    DeleteLookups.Add(("context", contextId));
                    return Contexts.TryGetValue(contextId, out var existingContext)
                        ? Reply(existingContext) : new(HttpStatusCode.NoContent);
                case "task" when request.Method == HttpMethod.Post:
                    var task = (await request.Content!.ReadFromJsonAsync<TaskModel>(cancellationToken))!;
                    PostedNames.Add(task.TaskName);
                    task.Id = ++_nextId;
                    (task.ClientLastUpdated, task.ServerLastUpdated) = CreateTimestamps(task.ClientLastUpdated, task.ServerLastUpdated);
                    if (task.Completed) task.DateCompleted = CompletionDate;
                    Tasks.Add(task.Id.Value, task);
                    BeforeCreateReply?.Invoke();
                    return Reply(task);
                case "project" when request.Method == HttpMethod.Post:
                    var project = (await request.Content!.ReadFromJsonAsync<ProjectModel>(cancellationToken))!;
                    PostedNames.Add(project.ProjectName);
                    PostedProjectOrders.Add(project.OrderIndex);
                    project.Id = ++_nextId;
                    (project.ClientLastUpdated, project.ServerLastUpdated) = CreateTimestamps(project.ClientLastUpdated, project.ServerLastUpdated);
                    if (project.Completed) project.DateCompleted = CompletionDate;
                    if (project.ProjectName.Length > 128 && project.ProjectName.TrimEnd(' ').Length <= 128)
                        project.ProjectName = project.ProjectName[..128];
                    Projects.Add(project.Id.Value, project);
                    BeforeCreateReply?.Invoke();
                    return Reply(project);
                case "task" when request.Method == HttpMethod.Put:
                    var changedTask = (await request.Content!.ReadFromJsonAsync<TaskModel>(cancellationToken))!;
                    Tasks[changedTask.Id!.Value] = changedTask;
                    return new(HttpStatusCode.OK);
                case "project" when request.Method == HttpMethod.Put:
                    var changedProject = (await request.Content!.ReadFromJsonAsync<ProjectModel>(cancellationToken))!;
                    Projects[changedProject.Id!.Value] = changedProject;
                    return new(HttpStatusCode.OK);
                case "task" when request.Method == HttpMethod.Delete:
                    var deletedTask = (await request.Content!.ReadFromJsonAsync<TaskModel>(cancellationToken))!;
                    Tasks.Remove(deletedTask.Id!.Value);
                    return new(HttpStatusCode.OK);
                case "project" when request.Method == HttpMethod.Delete:
                    var deletedProject = (await request.Content!.ReadFromJsonAsync<ProjectModel>(cancellationToken))!;
                    Projects.Remove(deletedProject.Id!.Value);
                    return new(DeleteResponse);
                case "context" when request.Method == HttpMethod.Delete:
                    var deletedContext = (await request.Content!.ReadFromJsonAsync<ContextModel>(cancellationToken))!;
                    Contexts.Remove(deletedContext.Id!.Value);
                    return new(DeleteResponse);
                default:
                    throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
            }
        }

        private (DateTimeOffset, DateTimeOffset) CreateTimestamps(DateTimeOffset requestedClientTime, DateTimeOffset requestedServerTime)
        {
            LastCreateClientTime = requestedClientTime.AddTicks(1);
            LastCreateServerTime = requestedServerTime.AddTicks(2);
            return (LastCreateClientTime, LastCreateServerTime);
        }

        private static HttpResponseMessage Reply<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

        protected override void Dispose(bool disposing)
        {
            if (disposing) APIClient.Dispose();
            base.Dispose(disposing);
        }

        public string GetLoggedInUserId() => User;
        public Task<AuthenticatedUser> AuthenticateAsync(string username, string password) => throw new NotSupportedException();
        public Task GetLoggedInUserInfoAsync(string token) => throw new NotSupportedException();
        public void LogOutUser() => throw new NotSupportedException();
    }
}
