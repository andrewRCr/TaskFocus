using AutoMapper;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Net.Http.Headers;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class ClientWriteRevisionTests
{
    internal sealed class Transport : DelegatingHandler, IAPIHelper
    {
        internal SessionApi Api { get; } = new();
        internal Action<HttpRequestMessage, HttpResponseMessage>? AfterReply;
        internal string? LoseNextPut { get; set; }
        internal string? PostReplyBody { get; set; }
        internal Func<HttpRequestMessage, CancellationToken, Task<HttpStatusCode?>>? ReplyBeforeSend { get; set; }
        public HttpClient APIClient { get; }
        public Transport()
        {
            InnerHandler = Api;
            APIClient = new(this, false) { BaseAddress = new Uri("https://taskfocus.test") };
            APIClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "first");
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/user/put/settings") request.RequestUri = new(APIClient.BaseAddress!, "/api/user/settings");
            if (ReplyBeforeSend != null && await ReplyBeforeSend(request, token) is { } status) return new(status);
            var response = await base.SendAsync(request, token);
            AfterReply?.Invoke(request, response);
            if (request.Method == HttpMethod.Post && response.IsSuccessStatusCode && PostReplyBody is { } body)
            {
                response.Content.Dispose();
                response.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            }
            if (request.Method == HttpMethod.Put && path.Equals(LoseNextPut, StringComparison.OrdinalIgnoreCase))
            {
                LoseNextPut = null;
                response.Dispose();
                return new(HttpStatusCode.ServiceUnavailable);
            }
            return response;
        }
        public string GetLoggedInUserId() => "first";
        public Task<AuthenticatedUser> AuthenticateAsync(string username, string password) => throw new NotSupportedException();
        public Task GetLoggedInUserInfoAsync(string token) => throw new NotSupportedException();
        public void LogOutUser() => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) APIClient.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class Fixture : IDisposable
    {
        internal readonly Transport Wire = new();
        internal readonly DataState State = new();
        internal readonly DataHelper Helper;
        internal readonly DataService Data;
        internal readonly DataSyncService Sync;
        internal SessionApi.Account Account => Wire.Api.Accounts["first"];
        internal Fixture(TimeProvider? clock = null, bool saveImmediately = false)
        {
            var mapper = new MapperConfiguration(c =>
            {
                c.CreateMap<UserModel, UserDisplayModel>().ReverseMap();
                c.CreateMap<UserSettingsModel, UserSettingsDisplayModel>().ReverseMap();
                c.CreateMap<TaskModel, TaskDisplayModel>().ReverseMap();
                c.CreateMap<ProjectModel, ProjectDisplayModel>().ReverseMap();
                c.CreateMap<ContextModel, ContextDisplayModel>().ReverseMap();
            }).CreateMapper();
            Helper = new DataHelper(mapper, State);
            var u = new UserEndpoint(Wire);
            var t = new TaskEndpoint(Wire);
            var p = new ProjectEndpoint(Wire);
            var c = new ContextEndpoint(Wire);
            Data = new(mapper, Helper, State, u, t, p, c, NullLogger<DataService>.Instance);
            Sync = new(mapper, Helper, State, u, t, p, c, NullLogger<DataSyncService>.Instance, Data, saveImmediately)
            {
                Clock = clock ?? TimeProvider.System
            };
        }
        internal DateTimeOffset Edit(string kind, int value, DateTimeOffset? stamp = null, bool create = false)
        {
            string name = $"Name {value}";
            switch (kind)
            {
                case "task":
                    var t = Data.GetDataStateTasks()!.Single(x => create ? x.Id == null : x.Id == 1);
                    t.TaskName = name;
                    Data.UpdateTaskData(t);
                    var tq = Assert.Single(State.GetChangedTaskData());
                    if (stamp.HasValue) t.ClientLastUpdated = State.GetTasks()!.Single(x => create ? x.Id == null : x.Id == 1).ClientLastUpdated = tq.ClientLastUpdated = stamp.Value;
                    return tq.ClientLastUpdated;
                case "project":
                    var p = Data.GetDataStateProjects()!.Single(x => create ? x.Id == null : x.Id == 1);
                    using (var rename = Data.CaptureRename(p, name)) Data.SaveCollectionRename(rename);
                    var pq = Assert.Single(State.GetChangedProjectData());
                    if (stamp.HasValue) p.ClientLastUpdated = State.GetProjects()!.Single(x => create ? x.Id == null : x.Id == 1).ClientLastUpdated = pq.ClientLastUpdated = stamp.Value;
                    return pq.ClientLastUpdated;
                case "context":
                    var c = Data.GetDataStateContexts()!.Single(x => create ? x.Id == null : x.Id == 1);
                    using (var rename = Data.CaptureRename(c, name)) Data.SaveCollectionRename(rename);
                    var cq = Assert.Single(State.GetChangedContextData());
                    if (stamp.HasValue) c.ClientLastUpdated = State.GetContexts()!.Single(x => create ? x.Id == null : x.Id == 1).ClientLastUpdated = cq.ClientLastUpdated = stamp.Value;
                    return cq.ClientLastUpdated;
                case "user":
                    var u = Data.GetDataStateCurrentUser()!;
                    u.FirstName = name;
                    Data.UpdateUserNameData(u);
                    var uq = State.GetChangedUserData()!;
                    if (stamp.HasValue) u.ClientLastUpdated = State.GetCurrentUser()!.ClientLastUpdated = uq.ClientLastUpdated = stamp.Value;
                    return uq.ClientLastUpdated;
                case "settings":
                    var s = Data.GetDataStateUserSettings()!;
                    s.DeleteDelayDays = value;
                    Data.UpdateSettingsData(s);
                    var sq = State.GetChangedSettingsData()!;
                    if (stamp.HasValue) s.ClientLastUpdated = State.GetUserSettings()!.ClientLastUpdated = sq.ClientLastUpdated = stamp.Value;
                    return sq.ClientLastUpdated;
                default: throw new ArgumentOutOfRangeException(nameof(kind));
            }
        }
        internal string? Stored(string kind, bool create = false) => kind switch
        {
            "task" => Account.Tasks.Single(x => create ? x.Id > 2 : x.Id == 1).TaskName,
            "project" => Account.Projects.SingleOrDefault(x => create ? x.Id > 1 : x.Id == 1)?.ProjectName,
            "context" => Account.Contexts.SingleOrDefault(x => create ? x.Id > 1 : x.Id == 1)?.ContextName,
            "user" => Account.User.FirstName,
            _ => $"Name {Account.Settings.DeleteDelayDays}"
        };
        public void Dispose()
        {
            Data.ResetDataStateOnLogout();
            Wire.Dispose();
        }
    }

    [Theory]
    [InlineData("task", "task", "GetTaskById")]
    [InlineData("project", "project", "GetProjectById")]
    [InlineData("context", "context", "GetContextById")]
    [InlineData("user", "user", "GetCurrentUser")]
    [InlineData("settings", "user", "GetCurrentUserSettings")]
    public async Task AnEditDuringLookupIsSentInTheFirstPut(string kind, string resource, string action)
    {
        using var f = new Fixture();
        Assert.True(await f.Sync.TrySync());
        var stamp = f.Edit(kind, 41);
        using var held = f.Wire.Api.Hold(resource, action);
        var saving = f.Sync.TrySync();
        await held.Arrived;
        f.Edit(kind, 42, stamp);
        held.Release();
        Assert.True(await saving);
        Assert.True(await f.Sync.TrySync());
        Assert.Equal("Name 42", f.Stored(kind));
        Assert.Single(f.Wire.Api.Writes);
    }

    [Theory]
    [InlineData("task", "task", "Put")]
    [InlineData("project", "project", "Put")]
    [InlineData("context", "context", "Put")]
    [InlineData("user", "user", "UpdateName")]
    [InlineData("settings", "user", "settings")]
    public Task ASecondEditMadeWhileTheFirstIsSavingIsStillSent(string kind, string resource, string action) =>
        CheckSecondEdit(kind, resource, action, create: false, sameTime: true);

    [Theory]
    [InlineData("task", "Post")]
    [InlineData("project", "Post")]
    [InlineData("context", "PostWithResult")]
    public Task AnEditMadeWhileTheNewRowIsSavingIsStillSent(string kind, string action) =>
        CheckSecondEdit(kind, kind, action, create: true, sameTime: true);

    [Theory]
    [InlineData("task", "task", "Put")]
    [InlineData("user", "user", "UpdateName")]
    [InlineData("settings", "user", "settings")]
    public Task AnEditWithALaterTimestampIsStillSent(string kind, string resource, string action) =>
        CheckSecondEdit(kind, resource, action, create: false, sameTime: false);

    private static DateTimeOffset AddTask(Fixture fixture)
    {
        fixture.Data.AddTask(new() { TaskName = "Name 41" });
        return Assert.Single(fixture.State.GetChangedTaskData()).ClientLastUpdated;
    }

    private static async Task CheckSecondEdit(string kind, string resource, string action, bool create, bool sameTime)
    {
        using var f = new Fixture();
        Assert.True(await f.Sync.TrySync());
        using var held = f.Wire.Api.Hold(resource, action);
        DateTimeOffset stamp;
        if (create)
        {
            stamp = kind switch
            {
                "task" => AddTask(f),
                "project" => f.Data.AddProject(new() { ProjectName = "Name 41" })!.ClientLastUpdated,
                _ => f.Data.AddContext(new() { ContextName = "Name 41" })!.ClientLastUpdated
            };
        }
        else stamp = f.Edit(kind, 41);

        var saving = f.State.GetSession().ActiveSync ?? f.Sync.TrySync();
        await held.Arrived;
        Assert.Equal("Name 41", f.Stored(kind, create));
        f.Edit(kind, 42, sameTime ? stamp : stamp.AddTicks(1), create);
        held.Release();
        Assert.True(await saving);
        Assert.True(await f.Sync.TrySync());
        Assert.Equal("Name 42", f.Stored(kind, create));
        Assert.Equal(2, f.Wire.Api.Writes.Count);
    }
}
