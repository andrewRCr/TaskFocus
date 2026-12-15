using System.Net;
using System.Net.Http.Json;
using AutoMapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class TaskNameLoggingTests : IDisposable
{
    private const string BraceName = "Review {draft}";
    private const string ContextName = "Office";
    private const int ContextId = 7;
    private readonly DataState _state = new();
    private readonly TaskApi _api = new();
    private readonly RecordingLogger _logger = new();
    private readonly DataService _data;
    private readonly DataSyncService _sync;

    public TaskNameLoggingTests()
    {
        var mapper = new MapperConfiguration(config =>
        {
            config.CreateMap<TaskModel, TaskDisplayModel>().ReverseMap();
            config.CreateMap<ProjectModel, ProjectDisplayModel>().ReverseMap();
            config.CreateMap<ContextModel, ContextDisplayModel>().ReverseMap();
            config.CreateMap<UserModel, UserDisplayModel>();
            config.CreateMap<UserSettingsModel, UserSettingsDisplayModel>();
        }).CreateMapper();
        var helper = new DataHelper(mapper, _state);
        var users = new UserEndpoint(_api);
        var tasks = new TaskEndpoint(_api);
        var projects = new ProjectEndpoint(_api);
        var contexts = new ContextEndpoint(_api);
        _data = new(mapper, helper, _state, users, tasks, projects, contexts, _logger);
        _sync = new(mapper, helper, _state, users, tasks, projects, contexts, NullLogger<DataSyncService>.Instance, _data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TaskNameWithBracesIsQueuedSavedAndLogged(bool rename)
    {
        if (rename)
            _api.SavedTask = new TaskModel { Id = 1, UserId = TaskApi.UserId, TaskName = "Old name", InboxIndex = 0 };

        await _data.FetchAllRemoteData();
        _state.SetLastSync(DateTimeOffset.UnixEpoch);

        if (rename)
        {
            var task = Assert.Single(_data.GetDataStateTasks()!);
            using var name = _data.CaptureTaskField(task, nameof(task.TaskName), BraceName);
            _data.AdmitEdit(name);
            using var assignment = _data.CaptureTaskAssignment(task, project: false, ContextId);
            _data.AdmitEdit(assignment);
            Assert.Contains(_state.GetSession().PendingFields,
                field => field.Field == nameof(task.TaskName) && Equals(field.Value, BraceName));
            Assert.Contains(_state.GetSession().PendingFields,
                field => field.Field == nameof(task.ContextId) && Equals(field.Value, ContextId));
            Assert.Equal((BraceName, ContextId), (task.TaskName, task.ContextId));
        }
        else
        {
            _data.AddTask(new TaskDisplayModel { TaskName = BraceName, ContextName = ContextName });
        }

        var queued = Assert.Single(_state.GetChangedTaskData());
        if (!rename) Assert.Equal(BraceName, queued.TaskName);
        Assert.Equal(ContextId, queued.ContextId);
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Information && entry.Text.Contains(BraceName));

        Assert.True(await _sync.TrySync());
        Assert.Equal(rename ? HttpMethod.Put : HttpMethod.Post, _api.SaveMethod);
        Assert.Equal(BraceName, _api.SavedTask?.TaskName);
        Assert.Equal(ContextId, _api.SavedTask?.ContextId);
        Assert.Empty(_state.GetChangedTaskData());
    }

    [Fact]
    public async Task FailedLoadLogsAtErrorLevel()
    {
        _api.FailTaskLoad = true;
        var error = await Assert.ThrowsAsync<HttpRequestException>(_data.FetchAllRemoteData);
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.EndsWith(error.Message, entry.Text);
    }

    public void Dispose() => _api.Dispose();

    private sealed class RecordingLogger : ILogger<DataService>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class TaskApi : HttpMessageHandler, IAPIHelper
    {
        public const string UserId = "test-user";
        public HttpClient APIClient { get; }
        public TaskModel? SavedTask { get; set; }
        public HttpMethod? SaveMethod { get; private set; }
        public bool FailTaskLoad { get; set; }

        public TaskApi() =>
            APIClient = new HttpClient(this, disposeHandler: false) { BaseAddress = new Uri("https://taskfocus.test") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            switch (path)
            {
                case "/api/user/GetCurrentUser": return Reply(new UserModel { Id = UserId });
                case "/api/user/GetCurrentUserSettings": return Reply(new UserSettingsModel());
                case "/api/project/GetAllProjectsForUser": return Reply(Array.Empty<ProjectModel>());
                case "/api/context/GetAllContextsForUser":
                    return Reply(new[] { new ContextModel { Id = ContextId, ContextName = ContextName } });
                case "/api/task/GetAllTasksForUser":
                    return FailTaskLoad ? new(HttpStatusCode.ServiceUnavailable) :
                        Reply(SavedTask is { } task ? new[] { task } : Array.Empty<TaskModel>());
                case "/api/task/GetTaskById/1": return Reply(SavedTask);
                case "/api/task/post" when request.Method == HttpMethod.Post:
                case "/api/task/put" when request.Method == HttpMethod.Put:
                    var saved = (await request.Content!.ReadFromJsonAsync<TaskModel>(cancellationToken))!;
                    saved.Id ??= 1;
                    saved.ServerLastUpdated = DateTimeOffset.UtcNow;
                    SavedTask = saved;
                    SaveMethod = request.Method;
                    return request.Method == HttpMethod.Post ? Reply(saved) : new(HttpStatusCode.OK);
                default: throw new InvalidOperationException($"Unexpected request {request.Method} {path}");
            }
        }

        private static HttpResponseMessage Reply<T>(T value) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

        public string GetLoggedInUserId() => UserId;
        public Task<AuthenticatedUser> AuthenticateAsync(string username, string password) => throw new NotSupportedException();
        public Task GetLoggedInUserInfoAsync(string token) => throw new NotSupportedException();
        public void LogOutUser() => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) APIClient.Dispose();
            base.Dispose(disposing);
        }
    }
}
