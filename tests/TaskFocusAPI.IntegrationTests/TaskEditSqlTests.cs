using System.Net;
using System.Net.Http.Json;
using AutoMapper;
using Dapper;
using Microsoft.Extensions.Logging.Abstractions;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusAPI.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class TaskEditSqlTests(ApiFixture fixture)
{
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 40)]
    public async Task ReopeningAndCompletingWaitsForConfirmationAndKeepsTheNewSqlDate(bool loseReply, int daysAgo)
    {
        var token = TestContext.Current.CancellationToken;
        var user = await fixture.CreateUserAsync();
        using var server = await fixture.CreateAuthenticatedClientAsync(user);
        var endpoint = new TaskEndpoint(new Session(server, user.Id));
        var stamp = DateTimeOffset.Now;
        var seed = await endpoint.AddTask(new()
        {
            TaskName = "Finish", Completed = true, InboxIndex = 0, ClientLastUpdated = stamp, ServerLastUpdated = stamp
        }, user.Id);
        await using var sql = fixture.CreateDataConnection();
        var oldDate = DateTime.UtcNow.Date.AddDays(-daysAgo);
        await sql.ExecuteAsync("UPDATE dbo.Task SET DateCompleted = @oldDate WHERE Id = @Id", new { oldDate, seed.Id });

        using var wire = new CompletionWire(server, loseReply);
        using var http = new HttpClient(wire) { BaseAddress = server.BaseAddress };
        var (data, sync) = MakeClient(new Session(http, user.Id));
        try
        {
            Assert.True(await sync.TrySync());
            var before = DateTime.UtcNow;
            SetCompleted(data, false);
            SetCompleted(data, true);
            var saving = loseReply
                ? sync.SaveBeforeLeavingAsync(() => Task.FromResult(false))
                : sync.TrySync();
            bool first;
            bool storedDuringHold;
            try
            {
                first = await wire.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                storedDuringHold = (await endpoint.GetTaskById(seed.Id!.Value))!.Completed;
                Assert.True(Assert.Single(data.GetDataStateTasks()!).Completed);
            }
            finally
            {
                wire.Release.TrySetResult();
                await saving;
            }

            Assert.False(first);
            Assert.False(storedDuringHold);
            Assert.True(await saving);
            if (loseReply)
            {
                Assert.False(data.CanEdit);
                data.ResetDataStateOnLogout();
                Assert.True(await sync.TrySync());
            }
            Assert.Equal(loseReply ? [false, false, true] : new[] { false, true }, wire.Sent);
            var saved = Assert.Single(await endpoint.GetAllTasksForUser());
            Assert.True(saved.Completed);
            Assert.NotNull(saved.DateCompleted);
            Assert.InRange(saved.DateCompleted.Value, before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));
            Assert.Equal(saved.DateCompleted, Assert.Single(data.GetDataStateTasks()!).DateCompleted);
        }
        finally
        {
            data.ResetDataStateOnLogout();
        }
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("reopen")]
    [InlineData("name")]
    [InlineData("star")]
    [InlineData("date")]
    [InlineData("order")]
    [InlineData("assign")]
    [InlineData("rename project")]
    [InlineData("rename context")]
    [InlineData("order project")]
    [InlineData("add task")]
    [InlineData("add linked task")]
    [InlineData("add project")]
    [InlineData("add context")]
    public async Task ASavedChangeKeepsThePageRowsAtTheNextFullSync(string change)
    {
        var user = await fixture.CreateUserAsync();
        using var server = await fixture.CreateAuthenticatedClientAsync(user);
        var session = new Session(server, user.Id);
        var time = DateTimeOffset.Now;
        var project = await new ProjectEndpoint(session).AddProject(new() { ProjectName = "Project", OrderIndex = 0, ClientLastUpdated = time, ServerLastUpdated = time }, user.Id);
        var context = await new ContextEndpoint(session).AddContext(new() { ContextName = "Context", OrderIndex = 0, ClientLastUpdated = time, ServerLastUpdated = time }, user.Id);
        var tasks = new TaskEndpoint(session);
        await tasks.AddTask(new() { TaskName = "Linked", ProjectId = project.Id, ContextId = context.Id, ProjectIndex = 0, ContextIndex = 0, Completed = change == "reopen", ClientLastUpdated = time, ServerLastUpdated = time }, user.Id);
        await tasks.AddTask(new() { TaskName = "Inbox", InboxIndex = 0, ClientLastUpdated = time, ServerLastUpdated = time }, user.Id);

        var (data, sync) = MakeClient(session, saveImmediately: true);
        try
        {
            Assert.True(await sync.TrySync());
            var linked = data.GetDataStateTasks()!.Single(row => row.TaskName == "Linked");
            var inbox = data.GetDataStateTasks()!.Single(row => row.TaskName == "Inbox");
            void Task(TaskDisplayModel row, string field, object? value)
            {
                using var edit = data.CaptureTaskField(row, field, value);
                data.AdmitEdit(edit);
            }
            void Rename(ICollectionDisplayModel row, string name)
            {
                using var edit = data.CaptureRename(row, name);
                Assert.Null(data.SaveCollectionRename(edit));
            }
            switch (change)
            {
                case "complete": Task(linked, nameof(TaskModel.Completed), true); break;
                case "reopen": Task(linked, nameof(TaskModel.Completed), false); break;
                case "name": Task(linked, nameof(TaskModel.TaskName), "Renamed"); break;
                case "star": Task(linked, nameof(TaskModel.Starred), true); break;
                case "date": Task(linked, nameof(TaskModel.DueDate), DateTime.Now.Date.AddDays(3)); break;
                case "order": Task(inbox, nameof(TaskModel.InboxIndex), 5); break;
                case "assign": Task(inbox, nameof(TaskModel.ProjectId), project.Id); break;
                case "rename project": Rename(data.GetDataStateProjects()!.Single(), "Renamed"); break;
                case "rename context": Rename(data.GetDataStateContexts()!.Single(), "Renamed"); break;
                case "order project": data.SaveCollectionOrder([(data.GetDataStateProjects()!.Single(), 3)]); break;
                case "add task": data.AddTask(new() { TaskName = "New" }); break;
                case "add linked task": data.AddTask(new() { TaskName = "New", ProjectId = project.Id, ProjectName = "Project" }); break;
                case "add project": Assert.NotNull(data.AddProject(new() { ProjectName = "New" })); break;
                case "add context": Assert.NotNull(data.AddContext(new() { ContextName = "New" })); break;
            }
            Assert.True(sync.SaveSnapshot.Pending);
            for (int i = 0; i < 100 && (sync.SaveSnapshot.Pending || sync.SaveSnapshot.Writing || sync.SaveSchedule.Saving); i++)
                await System.Threading.Tasks.Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.False(sync.SaveSnapshot.Pending);
            var pageTasks = data.GetDataStateTasks()!.ToArray();
            var pageProjects = data.GetDataStateProjects()!.ToArray();
            var pageContexts = data.GetDataStateContexts()!.ToArray();

            Assert.True(await sync.TrySync());

            Assert.Equal<TaskDisplayModel>(pageTasks, data.GetDataStateTasks()!, ReferenceEqualityComparer.Instance);
            Assert.Equal<ProjectDisplayModel>(pageProjects, data.GetDataStateProjects()!, ReferenceEqualityComparer.Instance);
            Assert.Equal<ContextDisplayModel>(pageContexts, data.GetDataStateContexts()!, ReferenceEqualityComparer.Instance);
            foreach (var stored in await tasks.GetAllTasksForUser())
            {
                var row = pageTasks.Single(row => row.Id == stored.Id);
                Assert.Equal((stored.TaskName, stored.Completed, stored.Starred, stored.DueDate, stored.ProjectName, stored.ContextName),
                    (row.TaskName, row.Completed, row.Starred, row.DueDate, row.ProjectName, row.ContextName));
                Assert.Equal((stored.ServerLastUpdated, stored.ClientLastUpdated, stored.DateCompleted),
                    (row.ServerLastUpdated, row.ClientLastUpdated, row.DateCompleted));
            }
        }
        finally
        {
            data.ResetDataStateOnLogout();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinalSaveStoresARejectedNewTaskWithoutItsDeletedParent(bool projectMissing)
    {
        var user = await fixture.CreateUserAsync();
        using var server = await fixture.CreateAuthenticatedClientAsync(user);
        var session = new Session(server, user.Id);
        var projects = new ProjectEndpoint(session);
        var contexts = new ContextEndpoint(session);
        var tasks = new TaskEndpoint(session);
        var time = DateTimeOffset.Now;
        var project = await projects.AddProject(new()
        {
            ProjectName = "Project", OrderIndex = 0, ClientLastUpdated = time, ServerLastUpdated = time
        }, user.Id);
        var context = await contexts.AddContext(new()
        {
            ContextName = "Context", OrderIndex = 0, ClientLastUpdated = time, ServerLastUpdated = time
        }, user.Id);

        var (data, sync) = MakeClient(session);
        try
        {
            Assert.True(await sync.TrySync());
            if (projectMissing) await projects.DeleteProject(project);
            else await contexts.DeleteContext(context);

            const string title = "  Keep this exact title  ";
            var due = DateTime.Today.AddDays(7);
            data.AddTask(new()
            {
                TaskName = title, ProjectName = project.ProjectName, ContextName = context.ContextName,
                Starred = true, DueDate = due
            });

            string? notice = null;
            Assert.False(await sync.SaveBeforeLeavingAsync(() =>
            {
                notice = sync.FinalCollectionLoss;
                return Task.FromResult(false);
            }));
            var stored = Assert.Single(await tasks.GetAllTasksForUser());
            Assert.Equal(title, stored.TaskName);
            Assert.True(stored.Starred);
            Assert.Equal(due, stored.DueDate);
            Assert.Equal(0, stored.TodayIndex);
            Assert.Equal(0, stored.InboxIndex);
            Assert.Equal(projectMissing ? null : project.Id, stored.ProjectId);
            Assert.Equal(projectMissing ? null : 0, stored.ProjectIndex);
            Assert.Equal(projectMissing ? context.Id : null, stored.ContextId);
            Assert.Equal(projectMissing ? 0 : null, stored.ContextIndex);
            Assert.Contains(projectMissing ? "project assignment" : "context assignment", notice);
        }
        finally
        {
            data.ResetDataStateOnLogout();
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task RetryingARejectedDraftAfterStayStoresTheSelectionAndInboxRank(bool projectMissing, bool reselect)
    {
        var user = await fixture.CreateUserAsync();
        using var server = await fixture.CreateAuthenticatedClientAsync(user);
        var session = new Session(server, user.Id);
        var projects = new ProjectEndpoint(session);
        var contexts = new ContextEndpoint(session);
        var tasks = new TaskEndpoint(session);
        var time = DateTimeOffset.Now;
        var project = await projects.AddProject(new()
        {
            ProjectName = "Project", OrderIndex = 0, ClientLastUpdated = time, ServerLastUpdated = time
        }, user.Id);
        var context = await contexts.AddContext(new()
        {
            ContextName = "Context", OrderIndex = 0, ClientLastUpdated = time, ServerLastUpdated = time
        }, user.Id);
        int? originalId = null;
        if (reselect)
        {
            originalId = projectMissing
                ? (await projects.AddProject(new()
                {
                    ProjectName = "Original", OrderIndex = 1, ClientLastUpdated = time, ServerLastUpdated = time
                }, user.Id)).Id
                : (await contexts.AddContext(new()
                {
                    ContextName = "Original", OrderIndex = 1, ClientLastUpdated = time, ServerLastUpdated = time
                }, user.Id)).Id;
        }
        await tasks.AddTask(new()
        {
            TaskName = "Untouched", InboxIndex = 0, ClientLastUpdated = time, ServerLastUpdated = time
        }, user.Id);

        using var wire = new FailFirstCorrectedPost(server);
        using var http = new HttpClient(wire) { BaseAddress = server.BaseAddress };
        var (data, sync) = MakeClient(new Session(http, user.Id));
        try
        {
            Assert.True(await sync.TrySync());
            var originalName = reselect ? "Original" : null;
            data.AddTask(new()
            {
                TaskName = "Draft", ProjectName = projectMissing ? originalName : project.ProjectName,
                ContextName = projectMissing ? context.ContextName : originalName
            });
            Select(projectMissing ? project.Id : context.Id);
            if (projectMissing) await projects.DeleteProject(project);
            else await contexts.DeleteContext(context);

            Assert.False(await sync.SaveBeforeLeavingAsync(() => Task.FromResult(false)));
            Assert.Equal(2, wire.Posts);
            Assert.Equal("Untouched", Assert.Single(await tasks.GetAllTasksForUser()).TaskName);
            if (reselect) Select(originalId);
            Assert.True(await sync.SaveBeforeLeavingAsync(() => Task.FromResult(false)));
            Assert.Equal(3, wire.Posts);

            var rows = await tasks.GetAllTasksForUser();
            Assert.Equal(0, Assert.Single(rows, row => row.TaskName == "Untouched").InboxIndex);
            var draft = Assert.Single(rows, row => row.TaskName == "Draft");
            Assert.Equal(projectMissing ? context.Id : project.Id, projectMissing ? draft.ContextId : draft.ProjectId);
            Assert.Equal(originalId, projectMissing ? draft.ProjectId : draft.ContextId);
            Assert.Equal(reselect ? null : 1, draft.InboxIndex);
            Assert.Equal(reselect ? 0 : null, projectMissing ? draft.ProjectIndex : draft.ContextIndex);
        }
        finally
        {
            data.ResetDataStateOnLogout();
        }

        void Select(int? id)
        {
            var draft = Assert.Single(data.GetDataStateTasks()!, row => row.TaskName == "Draft");
            using var edit = data.CaptureTaskAssignment(draft, projectMissing, id);
            Assert.NotNull(edit);
            data.AdmitEdit(edit);
        }
    }

    private static void SetCompleted(DataService data, bool value)
    {
        var row = Assert.Single(data.GetDataStateTasks()!);
        using var edit = data.CaptureTaskField(row, nameof(row.Completed), value);
        data.AdmitEdit(edit);
    }

    private static (DataService Data, DataSyncService Sync) MakeClient(IAPIHelper api, bool saveImmediately = false)
    {
        var mapper = new MapperConfiguration(m =>
        {
            m.CreateMap<TaskModel, TaskDisplayModel>().ReverseMap();
            m.CreateMap<ProjectModel, ProjectDisplayModel>().ReverseMap();
            m.CreateMap<ContextModel, ContextDisplayModel>().ReverseMap();
            m.CreateMap<UserModel, UserDisplayModel>();
            m.CreateMap<UserSettingsModel, UserSettingsDisplayModel>();
        }).CreateMapper();
        var state = new DataState();
        var helper = new DataHelper(mapper, state);
        var users = new UserEndpoint(api);
        var tasks = new TaskEndpoint(api);
        var projects = new ProjectEndpoint(api);
        var contexts = new ContextEndpoint(api);
        var data = new DataService(mapper, helper, state, users, tasks, projects, contexts, NullLogger<DataService>.Instance);
        return (data, new DataSyncService(mapper, helper, state, users, tasks, projects, contexts,
            NullLogger<DataSyncService>.Instance, data, saveImmediately: saveImmediately));
    }

    private sealed class Session(HttpClient client, string userId) : IAPIHelper
    {
        public HttpClient APIClient => client;
        public string GetLoggedInUserId() => userId;
        public Task<AuthenticatedUser> AuthenticateAsync(string username, string password) => throw new NotSupportedException();
        public Task GetLoggedInUserInfoAsync(string token) => throw new NotSupportedException();
        public void LogOutUser() => throw new NotSupportedException();
    }

    private sealed class FailFirstCorrectedPost(HttpClient target) : HttpMessageHandler
    {
        internal int Posts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/task/post" && ++Posts == 2)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            return Forward();

            async Task<HttpResponseMessage> Forward()
            {
                using var copy = new HttpRequestMessage(request.Method, request.RequestUri) { Content = request.Content };
                foreach (var header in request.Headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
                return await target.SendAsync(copy, token);
            }
        }
    }

    private sealed class CompletionWire(HttpClient target, bool loseReply) : HttpMessageHandler
    {
        internal TaskCompletionSource<bool> Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<bool> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            bool? completed = request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath == "/api/task/put"
                ? (await request.Content!.ReadFromJsonAsync<TaskModel>(token))!.Completed : null;
            using var copy = new HttpRequestMessage(request.Method, request.RequestUri) { Content = request.Content };
            var reply = await target.SendAsync(copy, token);
            if (completed is bool value)
            {
                Sent.Add(value);
                if (Arrived.TrySetResult(value))
                {
                    await Release.Task.WaitAsync(token);
                    if (loseReply)
                    {
                        reply.Dispose();
                        return new(HttpStatusCode.ServiceUnavailable);
                    }
                }
            }
            return reply;
        }
    }
}
