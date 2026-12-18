using System.Net;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class CreateReplayTests
{
    [Theory]
    [InlineData("task", "lost")]
    [InlineData("project", "lost")]
    [InlineData("context", "lost")]
    [InlineData("task", "unavailable")]
    [InlineData("project", "unavailable")]
    [InlineData("context", "unavailable")]
    [InlineData("task", "unreadable")]
    [InlineData("project", "unreadable")]
    [InlineData("context", "unreadable")]
    public async Task NextPassConfirmsTheOriginalCreate(string kind, string failure)
    {
        using var s = new Scenario(kind);
        await s.Start();
        s.Add();
        s.Fail(failure);
        Assert.False(await s.F.Sync.TrySync());
        Assert.Equal(failure == "unavailable" ? 0 : 1, s.StoredCount);
        Assert.True(s.F.Sync.SaveSnapshot.Pending);

        s.Fail(null);
        Assert.True(await s.F.Sync.TrySync());
        Assert.Equal(1, s.StoredCount);
        s.AssertReplay();
        Assert.False(s.F.Sync.SaveSnapshot.Pending);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    [InlineData("context")]
    public async Task EditsAfterALostReplyAreSavedAfterConfirmation(string kind)
    {
        using var s = new Scenario(kind);
        await s.Start();
        s.Add();
        s.Fail("lost");
        Assert.False(await s.F.Sync.TrySync());
        var due = DateTime.Today.AddDays(4);
        if (kind == "task")
        {
            Edit(s.Task, nameof(TaskModel.TaskName), "Edited");
            Edit(s.Task, nameof(TaskModel.DueDate), due);
            Edit(s.Task, nameof(TaskModel.ProjectId), 1);
            Edit(s.Task, nameof(TaskModel.ContextId), 1);
            Edit(s.Task, nameof(TaskModel.ProjectIndex), 9);
            Edit(s.Task, nameof(TaskModel.Completed), true);
        }
        else
        {
            using var rename = s.F.Save(s.Parent, "Edited");
            s.F.Move(s.Parent, 3);
        }

        s.Fail(null);
        Assert.True(await s.F.Sync.TrySync());
        s.AssertReplay();
        var account = s.F.Account;
        if (kind == "task")
        {
            var row = Assert.Single(account.Tasks, t => t.Id > 100);
            Assert.Equal(("Edited", due, 1, 1, 9, true),
                (row.TaskName, row.DueDate, row.ProjectId, row.ContextId, row.ProjectIndex, row.Completed));
            Assert.Null(row.InboxIndex);
        }
        else if (kind == "project")
            Assert.Equal(("Edited", 3), Assert.Single(account.Projects.Where(p => p.Id > 100).Select(p => (p.ProjectName, p.OrderIndex))));
        else
            Assert.Equal(("Edited", 3), Assert.Single(account.Contexts.Where(c => c.Id > 100).Select(c => (c.ContextName, c.OrderIndex))));
        Assert.Single(s.Writes, write => write == HttpMethod.Put);
        Assert.False(s.F.Sync.SaveSnapshot.Pending);

        void Edit(TaskDisplayModel row, string field, object value)
        {
            using var edit = s.F.Data.CaptureTaskField(row, field, value);
            s.F.Admit(edit);
        }
    }

    [Theory]
    [InlineData("task", false)]
    [InlineData("project", false)]
    [InlineData("context", false)]
    [InlineData("task", true)]
    [InlineData("project", true)]
    [InlineData("context", true)]
    public async Task DeletionAfterALostReplyUsesTheConfirmedId(string kind, bool unauthorized)
    {
        using var s = new Scenario(kind);
        await s.Start();
        s.Add();
        s.Fail("lost");
        Assert.False(await s.F.Sync.TrySync());
        if (kind == "task") s.F.Data.DeleteTask(s.Task);
        else if (kind == "project") s.F.Data.DeleteProject((ProjectDisplayModel)s.Parent);
        else s.F.Data.DeleteContext((ContextDisplayModel)s.Parent);
        Assert.True(s.F.Sync.SaveSnapshot.Pending);

        if (unauthorized)
        {
            s.Fail("unauthorized");
            Assert.False(await s.F.Sync.TrySync());
            Assert.True(s.F.Sync.SaveSnapshot.Pending);
            Assert.Equal(1, s.StoredCount);
        }

        s.Fail(null);
        Assert.True(await s.F.Sync.TrySync());
        s.AssertReplay(unauthorized ? 3 : 2);
        Assert.Equal(0, s.StoredCount);
        Assert.Single(s.Writes, write => write == HttpMethod.Delete);
        Assert.False(s.F.Sync.SaveSnapshot.Pending);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    [InlineData("context")]
    public async Task FinalSaveRetriesAfterALostReply(string kind)
    {
        using var s = new Scenario(kind);
        await s.Start();
        s.Add();
        s.Fail("lost");
        int choices = 0;
        Assert.True(await s.F.FinalSave(() =>
        {
            choices++;
            return Task.FromResult(false);
        }, null));
        Assert.Equal(0, choices);
        Assert.Equal(1, s.StoredCount);
        s.AssertReplay();
    }

    [Fact]
    public async Task FailedTaskCreateLetsOtherWritesFinishAndWithholdsPull()
    {
        using var s = new Scenario("task");
        await s.Start();
        s.Add();
        s.F.Data.AddTask(new() { TaskName = "Other new task" });
        using var edit = s.F.Data.CaptureTaskField(s.F.Task(), nameof(TaskModel.TaskName), "Edited");
        s.F.Admit(edit);
        var cursor = s.F.State.GetLastSync();
        s.Fail("unavailable");

        Assert.False(await s.F.Sync.TrySync());
        Assert.Equal(cursor, s.F.State.GetLastSync());
        Assert.Equal(0, s.StoredCount);
        Assert.Single(s.F.Account.Tasks, t => t.TaskName == "Other new task");
        Assert.Equal("Edited", s.F.Account.Tasks.Single(t => t.Id == 1).TaskName);
        Assert.Equal(2, s.Posts.Count);

        s.Fail(null);
        Assert.True(await s.F.Sync.TrySync());
        Assert.Single(s.F.Account.Tasks, t => t.TaskName == "Other new task");
        Assert.Equal(1, s.StoredCount);
        Assert.Equal(3, s.Posts.Count);
        Assert.Equal(s.Posts[0], s.Posts[2]);
        Assert.False(s.F.Sync.SaveSnapshot.Pending);
    }

    [Fact]
    public async Task FailedPullReleasesSyncForTheNextRequest()
    {
        using var f = new EditFixture();
        await f.SignIn();
        f.DispatchSyncManually();
        f.Api.RejectTaskLists = true;
        int failures = 0;
        f.Wire.ReplyBeforeSend = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/GetAllTasksForUser")) failures++;
            return Task.FromResult<HttpStatusCode?>(null);
        };
        Assert.False(await f.Sync.TrySync());
        Assert.Equal(ESyncStatus.SyncFailed, f.Data.GetCurrentSyncStatus());
        Assert.Equal(1, failures);
        f.Api.RejectTaskLists = false;
        Assert.True(await f.Sync.TrySync());
        Assert.Equal(2, failures);
    }

    private sealed class Scenario(string kind) : IDisposable
    {
        private const string Name = "New item";
        internal readonly EditFixture F = new();
        internal readonly List<(string? Key, string Body)> Posts = [];
        internal readonly List<HttpMethod> Writes = [];
        internal TaskDisplayModel Task => F.Data.GetDataStateTasks()!.Single(t => t.Id == null);
        internal ICollectionDisplayModel Parent => kind == "project"
            ? F.Data.GetDataStateProjects()!.Single(p => p.Id == null)
            : F.Data.GetDataStateContexts()!.Single(c => c.Id == null);
        internal int StoredCount => kind switch
        {
            "task" => F.Account.Tasks.Count(t => t.TaskName == Name),
            "project" => F.Account.Projects.Count(p => p.ProjectName == Name),
            _ => F.Account.Contexts.Count(c => c.ContextName == Name)
        };

        internal async Task Start()
        {
            await F.SignIn();
            F.DispatchSyncManually();
        }

        internal void Add()
        {
            if (kind == "task") F.Data.AddTask(new() { TaskName = Name });
            else if (kind == "project") Assert.NotNull(F.Data.AddProject(new() { ProjectName = Name }));
            else Assert.NotNull(F.Data.AddContext(new() { ContextName = Name }));
        }

        internal void Fail(string? failure)
        {
            bool first = true;
            F.Wire.ReplyBeforeSend = async (request, token) =>
            {
                if (request.RequestUri!.AbsolutePath.StartsWith($"/api/{kind}/")) Writes.Add(request.Method);
                if (!IsCreate(request)) return null;
                string body = await request.Content!.ReadAsStringAsync(token);
                string? key = request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null;
                Posts.Add((key, body));
                if (!body.Contains(Name) || !first && failure != "unreadable") return null;
                first = false;
                return failure switch
                {
                    "unavailable" => HttpStatusCode.ServiceUnavailable,
                    "unauthorized" => HttpStatusCode.Unauthorized,
                    _ => null
                };
            };
            F.Wire.AfterReply = (request, reply) =>
            {
                if (failure != "lost" || !IsCreate(request)) return;
                failure = null;
                reply.Dispose();
                throw new HttpRequestException("Create reply was lost");
            };
            F.Wire.PostReplyBody = failure == "unreadable" ? "{\"id\":\"invalid\"}" : null;
        }

        private bool IsCreate(HttpRequestMessage request) =>
            request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.StartsWith($"/api/{kind}/");

        internal void AssertReplay(int count = 2)
        {
            Assert.Equal(count, Posts.Count);
            Assert.True(Guid.TryParse(Posts[0].Key, out _));
            Assert.All(Posts, post => Assert.Equal(Posts[0], post));
        }

        public void Dispose() => F.Dispose();
    }
}
