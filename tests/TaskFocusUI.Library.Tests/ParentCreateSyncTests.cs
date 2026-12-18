using System.Net;
using System.Text.Json;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class ParentCreateSyncTests
{
    private const string ParentName = "Draft parent";
    private const string ChildName = "New child";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed record Sent(string Method, string Path, string? Body, string? Key)
    {
        internal bool Is(string method, string kind) => Method == method && Path.StartsWith($"/api/{kind}/");
        internal TaskModel Task => JsonSerializer.Deserialize<TaskModel>(Body!, Json)!;
        internal int? Id => JsonSerializer.Deserialize<TaskModel>(Body!, Json)!.Id;
        internal string Parent(bool project) => JsonDocument.Parse(Body!).RootElement
            .GetProperty(project ? "projectName" : "contextName").GetString()!;
        public override string ToString() => $"{Method} {Path}";
    }

    private sealed class Scenario(bool project) : IDisposable
    {
        internal readonly EditFixture F = new();
        internal readonly List<Sent> Requests = [];
        internal string Kind => project ? "project" : "context";
        internal string Field => project ? nameof(TaskModel.ProjectId) : nameof(TaskModel.ContextId);
        internal string Label => project ? nameof(TaskModel.ProjectName) : nameof(TaskModel.ContextName);
        internal string Rank => project ? nameof(TaskModel.ProjectIndex) : nameof(TaskModel.ContextIndex);
        internal Func<Sent, HttpStatusCode?>? Before;
        internal Func<Sent, HttpResponseMessage, bool>? LoseReply;

        internal async Task Start()
        {
            F.Api.UseSqlShape = true;
            F.Wire.ReplyBeforeSend = async (r, token) =>
            {
                if (Requests.Count >= 35) throw new HttpRequestException("Too many sync requests");
                var sent = new Sent(r.Method.Method, r.RequestUri!.AbsolutePath,
                    r.Content == null ? null : await r.Content.ReadAsStringAsync(token),
                    r.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null);
                Requests.Add(sent);
                return Before?.Invoke(sent);
            };
            F.Wire.AfterReply = (_, reply) =>
            {
                if (LoseReply?.Invoke(Requests[^1], reply) != true) return;
                reply.Dispose();
                throw new HttpRequestException("Reply lost after storage");
            };
            await F.SignIn();
            F.DispatchSyncManually();
            Requests.Clear();
        }

        internal ICollectionDisplayModel Draft(string name = ParentName) => project
            ? F.Data.GetDataStateProjects()!.Single(p => p.Id == null && p.ProjectName == name)
            : F.Data.GetDataStateContexts()!.Single(c => c.Id == null && c.ContextName == name);
        internal void AddParent(string name = ParentName)
        {
            if (project) Assert.NotNull(F.Data.AddProject(new() { ProjectName = name }));
            else Assert.NotNull(F.Data.AddContext(new() { ContextName = name }));
        }

        internal void Delete(ICollectionDisplayModel row)
        {
            if (project) F.Data.DeleteProject((ProjectDisplayModel)row);
            else F.Data.DeleteContext((ContextDisplayModel)row);
        }

        internal void AddChild(string name = ChildName) => F.Data.AddTask(new()
        {
            TaskName = name,
            ProjectName = project ? ParentName : "first project",
            ContextName = project ? "first context" : ParentName
        });

        internal void Select(TaskDisplayModel row, string name = ParentName) => Edit(row, Label, name);
        internal void Edit(TaskDisplayModel row, string field, object? value)
        {
            using var edit = F.Data.CaptureTaskField(row, field, value);
            Assert.NotNull(edit);
            F.Admit(edit);
        }
        internal void Clear(TaskDisplayModel row)
        {
            using var edit = F.Data.CaptureTaskAssignment(row, project, null);
            Assert.NotNull(edit);
            F.Admit(edit);
        }
        internal TaskDisplayModel Working(string name = ChildName) => F.Data.GetDataStateTasks()!.Single(t => t.TaskName == name);
        internal IEnumerable<TaskDisplayModel> Children() => F.Data.GetDataStateTasks()!.Where(t => t.Id != 2);
        internal TaskModel StoredChild(string name = ChildName) => F.Account.Tasks.Single(t => t.TaskName == name);
        internal TaskModel Saved => F.Account.Tasks.Single(t => t.Id == 1);
        internal int? Link(TaskModel row) => project ? row.ProjectId : row.ContextId;
        internal int? Position(TaskModel row) => project ? row.ProjectIndex : row.ContextIndex;
        internal IEnumerable<(int Id, string Name)> StoredParents() => project
            ? F.Account.Projects.Select(p => (p.Id!.Value, p.ProjectName))
            : F.Account.Contexts.Select(c => (c.Id!.Value, c.ContextName));
        internal int StoredParent(string name = ParentName) => StoredParents().Single(p => p.Name == name).Id;
        internal Sent[] Posts => Requests.Where(r => r.Is("POST", Kind)).ToArray();
        internal Sent[] TaskWrites => Requests.Where(r => r.Is("POST", "task") || r.Is("PUT", "task")).ToArray();
        internal void AssertLinks(int? saved, int? added)
        {
            Assert.Equal(saved, Link(Saved));
            Assert.Equal(added, Link(StoredChild()));
        }
        internal void AssertRetryBody()
        {
            Assert.Equal(2, Posts.Length);
            Assert.True(Guid.TryParse(Posts[0].Key, out _));
            Assert.Equal(Posts[0].Key, Posts[1].Key);
            Assert.Equal(Posts[0].Body, Posts[1].Body);
        }
        internal async Task Unconfirmed(bool stored = false)
        {
            AddParent();
            if (stored) LoseReply = (r, _) => r.Is("POST", Kind);
            else Before = r => r.Is("POST", Kind) ? HttpStatusCode.ServiceUnavailable : null;
            Assert.False(await F.Sync.TrySync());
            Assert.Single(Posts);
            Assert.True(F.Sync.SaveSnapshot.Pending);
            LoseReply = null;
            Before = null;
        }

        public void Dispose() => F.Dispose();
    }


    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CorrectedTaskCreateWaitsForAReplacementParentAddedDuringReplay(bool project)
    {
        using var s = new Scenario(project);
        await s.Start();
        await RejectFirstTaskCreateAndDeleteParent(s, project);
        using var hold = s.F.Api.Hold("task", "post");
        var replay = s.F.Sync.TrySync();
        await hold.Arrived.WaitAsync(TimeSpan.FromSeconds(5), Token);
        s.AddParent();
        s.Select(s.Working());
        hold.Release();

        Assert.True(await replay);
        Assert.True(await s.F.Sync.TrySync());
        Assert.Equal(s.StoredParent(), s.Link(s.StoredChild()));
        Assert.Equal(3, s.TaskWrites.Length);
        Assert.Equal(s.TaskWrites[0].Key, s.TaskWrites[2].Key);
        Assert.False(s.F.Sync.SaveSnapshot.Pending);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task CorrectedTaskCreateDoesNotReportLossOfAnAbandonedSelection(bool project, bool replace)
    {
        using var s = new Scenario(project);
        await s.Start();
        await RejectFirstTaskCreateAndDeleteParent(s, project);
        if (replace)
        {
            s.AddParent();
            s.Select(s.Working());
        }
        else s.Clear(s.Working());
        var notices = new List<string>();
        s.F.Sync.CollectionEditLost += (_, notice) => notices.Add(notice);

        var saved = await s.F.FinalSave(() => Task.FromResult(false), null);

        Assert.Equal(replace ? s.StoredParent() : (int?)null, s.Link(s.StoredChild()));
        Assert.Empty(notices);
        Assert.True(saved);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task TaskCompletedUnderAnUnconfirmedParentIsCleanedUpByTheNextSync(bool project, bool newTask)
    {
        using var s = new Scenario(project);
        s.F.Account.Settings.CleanUpImmediately = true;
        await s.Start();
        await s.Unconfirmed(stored: true);
        if (newTask) s.AddChild();
        var child = newTask ? s.Working() : s.F.Task();
        s.Select(child);
        s.Edit(child, nameof(TaskModel.Completed), true);
        Assert.True(child.CleanedUp);

        Assert.True(await s.F.Sync.TrySync());
        Assert.True(await s.F.Sync.TrySync());

        var stored = newTask ? s.StoredChild() : s.Saved;
        Assert.Equal(s.StoredParent(), s.Link(stored));
        Assert.True(stored.Completed);
        Assert.True(stored.CleanedUp);
        Assert.Null(stored.InboxIndex);
    }

    private static async Task RejectFirstTaskCreateAndDeleteParent(Scenario s, bool project)
    {
        s.F.Data.AddTask(new() { TaskName = ChildName, ProjectName = "first project", ContextName = "first context" });
        s.Before = request =>
        {
            if (!request.Is("POST", "task")) return null;
            s.Before = null;
            s.Delete(s.F.Collection(!project));
            return HttpStatusCode.ServiceUnavailable;
        };
        Assert.False(await s.F.Sync.TrySync());
        Assert.Empty(s.StoredParents());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewAndSavedTasksStoreTheirLinksOnTheFirstPass(bool project)
    {
        using var s = new Scenario(project);
        await s.Start();
        s.AddParent();
        s.AddChild();
        s.Select(s.F.Task());
        Assert.True(await s.F.Sync.TrySync());
        int id = s.StoredParent();
        s.AssertLinks(id, id);
        Assert.Single(s.Posts);
        Assert.Equal(2, s.TaskWrites.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TasksKeepTheirLinksAfterAParentCreateReplyIsLost(bool project)
    {
        using var s = new Scenario(project);
        await s.Start();
        s.AddParent();
        s.AddChild();
        s.Select(s.F.Task());
        s.LoseReply = (r, _) =>
        {
            if (!r.Is("POST", s.Kind)) return false;
            return true;
        };
        Assert.False(await s.F.Sync.TrySync());
        var id = s.StoredParent();
        Assert.Empty(s.TaskWrites);
        s.LoseReply = null;
        Assert.True(await s.F.Sync.TrySync());
        s.AssertRetryBody();
        Assert.Equal(id, s.StoredParent());
        Assert.Single(s.StoredParents(), p => p.Name == ParentName);
        s.AssertLinks(id, id);
        Assert.False(s.F.Sync.SaveSnapshot.Pending);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParentFailureHoldsTasksUntilTheNewParentIsStored(bool project)
    {
        using var s = new Scenario(project);
        var t = s.Saved;
        (t.ProjectId, t.ContextId, t.ProjectIndex, t.ContextIndex) = (1, 1, 0, 0);
        await s.Start();
        await s.Unconfirmed();
        s.Select(s.F.Task());
        s.AddChild();
        using var targetRename = s.F.Save(s.Draft(), "Renamed draft");
        using var otherRename = s.F.Save(s.F.Collection(project), "Renamed other parent");
        Assert.Equal(0, Assert.Single(s.F.State.GetSession().RenameStamps).Value.Children[1]);

        s.Requests.Clear();
        s.Before = r => r.Is("POST", s.Kind) ? HttpStatusCode.ServiceUnavailable : null;
        Assert.False(await s.F.Sync.TrySync());
        Assert.Equal("POST", Assert.Single(s.Requests).Method);
        Assert.Equal(1, s.Link(s.Saved));
        Assert.Equal(0, Assert.Single(s.F.State.GetSession().RenameStamps).Value.Children[1]);

        s.Delete(s.F.Collection(!project));
        s.Requests.Clear();
        Assert.False(await s.F.Sync.TrySync());
        Assert.Equal("POST", Assert.Single(s.Requests).Method);
        Assert.Contains(s.StoredParents(), p => p.Id == 1);

        s.Before = null;
        s.Requests.Clear();
        Assert.True(await s.F.Sync.TrySync());
        var id = s.StoredParent("Renamed draft");
        s.AssertLinks(id, id);
        var move = Assert.Single(s.TaskWrites, r => r.Method == "PUT" && r.Task.Id == 1 && s.Link(r.Task) == id);
        var delete = Assert.Single(s.Requests, r => r.Is("DELETE", s.Kind) && r.Id == 1);
        Assert.True(s.Requests.IndexOf(move) < s.Requests.IndexOf(delete));
        Assert.DoesNotContain(s.StoredParents(), p => p.Id == 1);
        Assert.Equal("Renamed other parent", s.F.StoredCollectionName(project));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task RejectedParentReplaySendsCorrectedValuesOnce(bool project, bool secondRejection)
    {
        using var s = new Scenario(project);
        await s.Start();
        await s.Unconfirmed();
        s.AddChild();
        s.Select(s.F.Task());
        using var rename = s.F.Save(s.Draft(), "Corrected draft");
        var replies = 0;
        s.Before = r => r.Is("POST", s.Kind) && (++replies == 1 || secondRejection) ? HttpStatusCode.BadRequest : null;
        Assert.Equal(!secondRejection, await s.F.Sync.TrySync());
        Assert.Equal(2, replies);
        Assert.Equal(3, s.Posts.Length);
        Assert.Single(s.Posts.Select(r => r.Key).Distinct());
        Assert.Equal(s.Posts[0].Body, s.Posts[1].Body);
        Assert.Equal(new[] { ParentName, ParentName, "Corrected draft" }, s.Posts.Select(r => r.Parent(project)));
        if (secondRejection)
        {
            Assert.Empty(s.TaskWrites);
            Assert.DoesNotContain(s.Requests, r => r.Is("GET", "user"));
            Assert.True(s.F.Sync.SaveSnapshot.Pending);
            s.Before = null;
            Assert.True(await s.F.Sync.TrySync());
            var id = s.StoredParent("Corrected draft");
            s.AssertLinks(id, id);
        }
        else
        {
            var id = s.StoredParent("Corrected draft");
            s.AssertLinks(id, id);
        }
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    public async Task DeletingUnconfirmedParentKeepsItsChildrenUnassigned(bool project, bool replace, bool stored)
    {
        using var s = new Scenario(project);
        await s.Start();
        await s.Unconfirmed(stored);
        int? oldId = stored ? s.StoredParent() : null;
        s.AddChild();
        s.Select(s.F.Task());
        s.Delete(s.Draft());
        Assert.All(s.Children(), row => Assert.Null(row[s.Label]));
        Assert.True(s.F.Sync.SaveSnapshot.Pending);
        if (replace) s.AddParent();
        Assert.True(await s.F.Sync.TrySync());
        s.AssertLinks(null, null);
        Assert.All(s.Children(), row => Assert.Null(row[s.Label]));
        var deletion = Assert.Single(s.Requests, r => r.Is("DELETE", s.Kind));
        Assert.NotNull(deletion.Id);
        if (oldId.HasValue) Assert.Equal(oldId, deletion.Id);
        Assert.DoesNotContain(s.StoredParents(), p => p.Id == deletion.Id);
        Assert.Equal(s.Posts[0].Body, s.Posts[1].Body);
        Assert.Equal(s.Posts[0].Key, s.Posts[1].Key);
        if (replace)
        {
            Assert.NotEqual(deletion.Id, s.StoredParent());
            Assert.NotEqual(s.Posts[0].Key, s.Posts[2].Key);
        }
        else Assert.DoesNotContain(s.StoredParents(), p => p.Name == ParentName);
        Assert.False(s.F.Sync.SaveSnapshot.Pending);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinalSaveStoresLinksInTaskOrder(bool project)
    {
        using var s = new Scenario(project);
        await s.Start();
        await s.Unconfirmed(stored: true);
        int id = s.StoredParent();
        s.Select(s.F.Task());
        s.AddChild();
        s.AddChild("Third child");
        var desired = new[] { s.Working("Third child"), s.Working(), s.F.Task() };
        s.F.Data.AdmitTaskRanks(s.F.Data.CaptureTaskRanks(s.Rank, desired.Select((row, position) => (row, position))));
        Assert.Equal(new int?[] { 0, 1, 2 }, desired.Select(t => (int?)t[s.Rank]));
        using var queuedEdit = s.F.Data.CaptureTaskField(s.F.Task(), nameof(TaskModel.TaskName), "Rejected edit");
        using var held = s.F.Api.Hold(s.Kind, project ? "post" : "PostWithResult");
        int choices = 0;
        var leaving = s.F.FinalSave(() => { choices++; return Task.FromResult(false); }, null);
        await held.Arrived;
        using var forbidden = s.F.Data.CaptureTaskField(s.F.Task(), nameof(TaskModel.TaskName), "Rejected capture");
        Assert.Null(forbidden);
        s.F.Admit(queuedEdit);
        Assert.Equal("first task 1", s.F.Task().TaskName);
        Assert.All(desired, row => Assert.Null(row[s.Field]));
        held.Release();
        Assert.True(await leaving);
        Assert.Equal(0, choices);
        var actual = s.F.Account.Tasks.Where(t => s.Link(t) == id).OrderBy(s.Position).ToArray();
        Assert.Equal(desired.Select(t => t.TaskName), actual.Select(t => t.TaskName));
        Assert.Equal(new int?[] { 0, 1, 2 }, actual.Select(s.Position));
        Assert.False(s.F.Sync.SaveSnapshot.Pending);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearedSelectionStaysClearWhenParentReceivesItsId(bool project)
    {
        using var s = new Scenario(project);
        await s.Start();
        await s.Unconfirmed();
        s.Select(s.F.Task());
        s.AddChild();
        s.AddChild("Cleared draft");
        s.Clear(s.Working("Cleared draft"));
        Assert.Null(s.Working("Cleared draft")[s.Label]);
        Assert.Null(s.F.Task()[s.Field]);
        Assert.Equal(ParentName, s.F.Task()[s.Label]);
        s.Clear(s.F.Task());
        Assert.Null(s.F.Task()[s.Label]);
        Assert.Null(s.F.Task()[s.Rank]);
        Assert.True(await s.F.Sync.TrySync());
        var id = s.StoredParent();
        s.AssertLinks(null, id);
        Assert.Null(s.Link(s.StoredChild("Cleared draft")));
        var child = s.Working();
        using (var same = s.F.Data.CaptureTaskAssignment(child, project, id)) s.F.Admit(same);
        Assert.False(s.F.Sync.SaveSnapshot.Pending);
        s.Clear(child);
        Assert.Null(child[s.Field]);
        Assert.Null(child[s.Label]);
        Assert.True(await s.F.Sync.TrySync());
        s.AssertLinks(null, null);
        Assert.Null(s.Position(s.StoredChild()));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task RenamedParentStoresBothLinks(bool project, bool finalSave)
    {
        using var s = new Scenario(project);
        await s.Start();
        await s.Unconfirmed(stored: true);
        s.AddChild();
        s.Select(s.F.Task());
        using var rename = s.F.Save(s.Draft(), "Renamed parent");

        Assert.True(await (finalSave
            ? s.F.FinalSave(() => Task.FromResult(false), null)
            : s.F.Sync.TrySync()));
        s.AssertRetryBody();
        s.AssertLinks(s.StoredParent("Renamed parent"), s.StoredParent("Renamed parent"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParentAddedDuringTaskWritesHasBothLinksAfterTheNextPass(bool project)
    {
        using var s = new Scenario(project);
        await s.Start();
        s.Edit(s.F.Task(), nameof(TaskModel.TaskName), "Renamed task");
        using var lookup = s.F.Api.Hold("task", "GetTaskById");
        var first = s.F.Sync.TrySync();
        await lookup.Arrived.WaitAsync(TimeSpan.FromSeconds(5), Token);
        s.AddParent();
        s.AddChild();
        s.Select(s.F.Task());
        lookup.Release();

        Assert.True(await first);
        Assert.True(await s.F.Sync.TrySync());
        int id = s.StoredParent();
        s.AssertLinks(id, id);
        Assert.Single(s.Posts);
        Assert.Single(s.TaskWrites, r => r.Method == "POST");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewTaskWaitsForParentAddedEarlierInTheSameTaskLoop(bool project)
    {
        using var s = new Scenario(project);
        await s.Start();
        s.Edit(s.F.Task(), nameof(TaskModel.TaskName), "Renamed task");
        s.F.Data.AddTask(new() { TaskName = ChildName });
        using var lookup = s.F.Api.Hold("task", "GetTaskById");
        var first = s.F.Sync.TrySync();
        await lookup.Arrived.WaitAsync(TimeSpan.FromSeconds(5), Token);
        s.AddParent();
        s.Select(s.Working());
        s.Select(s.F.Task());
        lookup.Release();

        Assert.True(await first);
        Assert.DoesNotContain(s.TaskWrites, r => r.Method == "POST");
        Assert.True(await s.F.Sync.TrySync());
        int id = s.StoredParent();
        s.AssertLinks(id, id);
        Assert.Single(s.Posts);
        Assert.Single(s.TaskWrites, r => r.Method == "POST");
    }
}
