using System.Net;
using System.Text.Json;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class RejectedTaskCreateTests
{
    private const string DraftTitle = "  Take the full draft  ";
    private const string ProjectLookup = "/api/project/GetProjectById/1";
    private const string ContextLookup = "/api/context/GetContextById/1";
    private const string TaskPost = "/api/task/post";
    private const string TaskPut = "/api/task/put";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinalSaveRecoversARejectedDraftAndReportsTheMissingAssignment(bool project)
    {
        using var f = new EditFixture();
        await f.SignIn();
        AddDraft(f);
        RemoveParent(f, project);
        var wire = new Rejection(f);
        var notices = new List<string>();
        f.Sync.CollectionEditLost += (_, notice) => notices.Add(notice);
        string? prompt = null;

        Assert.False(await f.FinalSave(() =>
        {
            prompt = f.Sync.FinalCollectionLoss;
            return Task.FromResult(false);
        }, null));

        Assert.Equal(project ? [TaskPost, ProjectLookup, TaskPost] : new[] { TaskPost, ProjectLookup, ContextLookup, TaskPost },
            wire.Requests);
        var stored = Assert.Single(f.Account.Tasks, row => row.TaskName == DraftTitle);
        AssertRecovered(project, stored);
        AssertRecovered(project, wire.Posts[1]);
        Assert.Equal(Assert.Single(notices), prompt);
        Assert.Contains(project ? "project assignment" : "context assignment", prompt);
    }

    [Fact]
    public async Task FinalSaveCannotSaveAnUnrelatedBadRequest()
    {
        using var f = new EditFixture();
        await f.SignIn();
        AddDraft(f);
        var wire = new Rejection(f) { RejectEveryPost = true };
        f.Sync.CollectionEditLost += (_, notice) => Assert.Fail(notice);

        Assert.False(await f.FinalSave(() => Task.FromResult(false), null));
        Assert.Equal(new[] { TaskPost, ProjectLookup, ContextLookup }, wire.Requests);
        Assert.DoesNotContain(f.Account.Tasks, row => row.TaskName == DraftTitle);
        Assert.Single(f.QueuedWrites(ESyncableDataType.Task));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FinalSaveRetriesTransientTaskCreatesBeforeOfferingTheLeaveChoice(bool badRequestFirst)
    {
        using var f = new EditFixture();
        await f.SignIn();
        f.DispatchSyncManually();
        f.Data.AddTask(new() { TaskName = badRequestFirst ? "Invalid" : "Valid" });
        f.Data.AddTask(new() { TaskName = badRequestFirst ? "Valid" : "Invalid" });
        var requests = new List<string>();
        f.Wire.ReplyBeforeSend = async (request, token) =>
        {
            if (request.Method != HttpMethod.Post) return null;
            var body = JsonSerializer.Deserialize<TaskModel>(await request.Content!.ReadAsStringAsync(token),
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            requests.Add(body.TaskName);
            if (body.TaskName == "Invalid") return HttpStatusCode.BadRequest;
            return requests.Count <= 2 ? HttpStatusCode.ServiceUnavailable : null;
        };
        int choices = 0;

        Assert.False(await f.FinalSave(() =>
        {
            choices++;
            Assert.Single(f.Account.Tasks, row => row.TaskName == "Valid");
            return Task.FromResult(false);
        }, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)));

        Assert.Equal(1, choices);
        Assert.Equal(badRequestFirst ? new[] { "Invalid", "Valid", "Invalid", "Valid" } :
            new[] { "Valid", "Invalid", "Valid", "Invalid" }, requests);
        Assert.True(f.Sync.SaveSnapshot.Pending);
    }

    [Fact]
    public async Task FinalSaveOffersTheLeaveChoiceWithoutRetryingWhenEveryCreateReturns400()
    {
        using var f = new EditFixture();
        await f.SignIn();
        f.DispatchSyncManually();
        f.Data.AddTask(new() { TaskName = "First" });
        f.Data.AddTask(new() { TaskName = "Second" });
        var wire = new Rejection(f) { RejectEveryPost = true };

        Assert.False(await f.FinalSave(() => Task.FromResult(false), null));

        Assert.Equal(2, wire.Posts.Count);
        Assert.Equal(2, f.QueuedWrites(ESyncableDataType.Task).Count());
    }

    [Fact]
    public async Task FinalSaveCreatesTheParentBeforePostingTheTask()
    {
        using var f = new EditFixture();
        await f.SignIn();
        f.DispatchSyncManually();
        f.Data.AddProject(new() { ProjectName = "Pending project" });
        f.Data.AddTask(new() { TaskName = DraftTitle, ProjectName = "Pending project", ContextName = f.StoredCollectionName(true) });
        var wire = new Rejection(f);

        Assert.True(await f.FinalSave(() => Task.FromResult(false), null));

        var sent = Assert.Single(wire.Posts);
        Assert.Equal(f.Account.Projects.Single(row => row.ProjectName == "Pending project").Id, sent.ProjectId);
        Assert.Equal(0, sent.ProjectIndex);
        Assert.Equal(1, sent.ContextId);
        Assert.Null(sent.InboxIndex);
        Assert.Equal(new[] { TaskPost }, wire.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheDraftKeepsANewerSelectionAndItsRank(bool editedBeforePost)
    {
        using var f = new EditFixture();
        f.Account.Projects.Add(new() { Id = 2, ProjectName = "Other", OrderIndex = 1 });
        f.Account.Projects.Add(new() { Id = 3, ProjectName = "Newer", OrderIndex = 2 });
        await f.SignIn();
        if (editedBeforePost)
        {
            f.Data.AddTask(new() { TaskName = DraftTitle, ProjectName = "Other", ContextName = f.StoredCollectionName(true) });
            using var stale = f.Data.CaptureTaskAssignment(Draft(f), true, 1);
            f.Admit(stale);
        }
        else AddDraft(f);
        RemoveParent(f, true);
        var wire = new Rejection(f);
        using var lookup = f.Api.Hold("project", "GetProjectById");
        var saving = f.Sync.TrySync();
        await lookup.Arrived;
        using (var newer = f.Data.CaptureTaskAssignment(Draft(f), true, 3)) f.Admit(newer);
        using (var rank = f.Data.CaptureTaskField(Draft(f), nameof(TaskModel.ProjectIndex), 8)) f.Admit(rank);
        lookup.Release();

        Assert.True(await saving);
        Assert.True(await f.Sync.TrySync());
        var saved = Assert.Single(f.Account.Tasks, row => row.TaskName == DraftTitle);
        Assert.Equal((3, 8, 1, 0), (saved.ProjectId, saved.ProjectIndex, saved.ContextId, saved.ContextIndex));
        Assert.Equal(new[] { TaskPost, ProjectLookup, TaskPost }, wire.Requests);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AReplacementChosenDuringLookupKeepsTheDraftOutOfInbox(bool project, bool failCorrection)
    {
        using var f = new EditFixture();
        f.Account.Projects.Add(new() { Id = 3, ProjectName = "Replacement", OrderIndex = 1 });
        f.Account.Contexts.Add(new() { Id = 3, ContextName = "Replacement", OrderIndex = 1 });
        await f.SignIn();
        AddDraft(f);
        RemoveParent(f, project);
        int attempt = 0;
        var wire = new Rejection(f)
        {
            Override = (_, task) => Task.FromResult<HttpStatusCode?>(
                task != null && ++attempt == 2 && failCorrection ? HttpStatusCode.ServiceUnavailable : null)
        };
        using var lookup = project ? f.Api.Hold("project", "GetProjectById") : f.Api.Hold("context", "GetContextById");
        var saving = f.Sync.TrySync();
        await lookup.Arrived;
        using (var replacement = f.Data.CaptureTaskAssignment(Draft(f), project, 3)) f.Admit(replacement);
        lookup.Release();

        Assert.Equal(!failCorrection, await saving);
        Assert.True(await f.FinalSave(() => Task.FromResult(false), null));
        Assert.Equal(failCorrection ? 3 : 2, wire.Posts.Count);
        var saved = Assert.Single(f.Account.Tasks, row => row.TaskName == DraftTitle);
        Assert.Equal(3, project ? saved.ProjectId : saved.ContextId);
        Assert.Equal(0, project ? saved.ProjectIndex : saved.ContextIndex);
        Assert.Equal(1, project ? saved.ContextId : saved.ProjectId);
        Assert.Null(saved.InboxIndex);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletingTheDraftDuringLookupPreventsAnotherPost(bool project)
    {
        using var f = new EditFixture();
        await f.SignIn();
        AddDraft(f);
        RemoveParent(f, project);
        var wire = new Rejection(f);
        f.Sync.CollectionEditLost += (_, notice) => Assert.Fail(notice);
        using var lookup = project ? f.Api.Hold("project", "GetProjectById") : f.Api.Hold("context", "GetContextById");
        var saving = f.Sync.TrySync();
        await lookup.Arrived;
        f.Data.DeleteTask(Draft(f));
        lookup.Release();

        Assert.True(await saving);
        Assert.True(await f.Sync.TrySync());
        Assert.Single(wire.Posts);
        Assert.DoesNotContain(f.Account.Tasks, row => row.TaskName == DraftTitle);
        Assert.Empty(f.QueuedWrites(ESyncableDataType.Task));
    }

    [Fact]
    public async Task BothMissingParentsAreConfirmedAndCleared()
    {
        using var f = new EditFixture();
        await f.SignIn();
        AddDraft(f);
        RemoveParent(f, true);
        RemoveParent(f, false);
        var wire = new Rejection(f);
        var notices = new List<string>();
        f.Sync.CollectionEditLost += (_, notice) => notices.Add(notice);

        Assert.False(await f.FinalSave(() => Task.FromResult(false), null));
        Assert.Equal(new[] { TaskPost, ProjectLookup, TaskPost, ContextLookup, TaskPost }, wire.Requests);
        var saved = Assert.Single(f.Account.Tasks, row => row.TaskName == DraftTitle);
        Assert.Null(saved.ProjectId);
        Assert.Null(saved.ProjectIndex);
        Assert.Null(saved.ContextId);
        Assert.Null(saved.ContextIndex);
        Assert.Equal(2, saved.InboxIndex);
        Assert.Equal(2, notices.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task AnUnconfirmedFirstPostDoesNotStartParentRecovery(HttpStatusCode status)
    {
        using var f = new EditFixture();
        await f.SignIn();
        AddDraft(f);
        var wire = new Rejection(f) { Override = (path, _) => Task.FromResult<HttpStatusCode?>(path == TaskPost ? status : null) };

        Assert.False(await f.Sync.TrySync());
        Assert.Equal(new[] { TaskPost }, wire.Requests);
        Assert.Null(f.Sync.FinalCollectionLoss);
        Assert.Single(f.QueuedWrites(ESyncableDataType.Task));
    }

    public static TheoryData<string, bool, string> RecoveryFaults()
    {
        var cases = new TheoryData<string, bool, string>();
        foreach (var phase in new[] { ProjectLookup, ContextLookup, TaskPost })
            foreach (var held in new[] { false, true })
                foreach (var outcome in new[] { "stay", "leave", "periodic" })
                    cases.Add(phase, held, outcome);
        return cases;
    }

    [Theory]
    [MemberData(nameof(RecoveryFaults))]
    public async Task RecoveryMatchesSavedTaskLifetime(string phase, bool held, string outcome)
    {
        var updated = await ExerciseRecovery(phase, held, outcome, saved: true);
        var created = await ExerciseRecovery(phase, held, outcome, saved: false);
        Assert.Equal(updated, created);
        Assert.Equal(outcome == "stay" || held && (outcome == "periodic" || phase == TaskPost), created);
    }

    private static async Task<bool> ExerciseRecovery(string phase, bool held, string outcome, bool saved)
    {
        var clock = new ManualClock();
        using var f = new EditFixture(clock);
        bool project = phase != ContextLookup;
        var expectedName = saved ? f.Account.Tasks[0].TaskName : DraftTitle;
        if (saved)
        {
            var row = f.Account.Tasks[0];
            (row.ProjectId, row.ProjectName, row.ProjectIndex) = (1, f.StoredCollectionName(false), 0);
            (row.ContextId, row.ContextName, row.ContextIndex) = (1, f.StoredCollectionName(true), 0);
        }
        await f.SignIn();
        if (saved)
        {
            using var star = f.Data.CaptureTaskField(f.Task(), nameof(TaskModel.Starred), true);
            f.Admit(star);
        }
        else AddDraft(f);
        RemoveParent(f, project);

        var signal = new TaskCompletionSource<SessionApi.HeldReply?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var respond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new Rejection(f)
        {
            Override = async (path, task) =>
            {
                string writePath = saved ? TaskPut : TaskPost;
                bool corrected = path == writePath && task != null && (project ? task.ProjectId : task.ContextId) == null;
                if (signal.Task.IsCompleted || (phase == TaskPost ? !corrected : path != phase)) return null;
                if (held)
                {
                    var gate = phase == TaskPost ? f.Api.Hold("task", saved ? "Put" : "Post")
                        : project ? f.Api.Hold("project", "GetProjectById") : f.Api.Hold("context", "GetContextById");
                    signal.SetResult(gate);
                    return null;
                }

                signal.SetResult(null);
                await respond.Task;
                return outcome == "periodic" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Forbidden;
            }
        };

        var deadline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var choice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? final = null;
        if (outcome == "periodic") clock.Tick();
        else final = f.FinalSave(() =>
        {
            choice.SetResult();
            return Task.FromResult(outcome == "leave");
        }, deadline.Task);

        using var gate = await Within(signal.Task);
        var active = f.ActiveSync;
        if (gate != null) await gate.Arrived;
        if (final == null)
        {
            if (held) Assert.False(active.IsCompleted);
            gate?.Release();
            respond.SetResult();
            Assert.Equal(held, await Within(active));
        }
        else
        {
            if (held)
            {
                Assert.False(active.IsCompleted);
                deadline.SetResult();
            }
            else respond.SetResult();
            await choice.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(outcome == "leave", await Within(final));

            if (outcome == "leave")
            {
                f.Data.ResetDataStateOnLogout();
                f.Authorization = "second";
                await f.SignIn();
                var requests = wire.AllRequests.Count;
                gate?.Release();
                await Within(active);
                Assert.Equal(requests, wire.AllRequests.Count);
                Assert.DoesNotContain(f.Api.Writes, write => write.StartsWith("second:", StringComparison.Ordinal));
            }
            else
            {
                gate?.Release();
                await Within(active);
                if (!held)
                {
                    Assert.Single(f.QueuedWrites(ESyncableDataType.Task));
                    await f.FinalSave(() => Task.FromResult(false), null);
                }
            }
        }

        Assert.All(wire.AllRequests.Where(request => request.Method != HttpMethod.Get),
            request => Assert.Equal(saved ? TaskPut : TaskPost, request.Path));
        Assert.Equal("first task 2", Assert.Single(f.Account.Tasks, row => row.Id == 2).TaskName);
        Assert.Equal(project ? "first context" : "first project",
            project ? Assert.Single(f.Account.Contexts).ContextName : Assert.Single(f.Account.Projects).ProjectName);
        var sentToWrongUser = wire.AllRequests.Any(request => request.Owner == "second" &&
            (request.Path == TaskPost || request.Path == TaskPut || request.Path == ProjectLookup || request.Path == ContextLookup));
        Assert.False(sentToWrongUser);
        return f.Account.Tasks.Any(row => row.TaskName == expectedName && row.Starred);
    }

    private static Task<T> Within<T>(Task<T> task) =>
        task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    private static TaskDisplayModel Draft(EditFixture f) => Assert.Single(f.Data.GetDataStateTasks()!, row => row.Id == null);

    private sealed class ManualClock : TimeProvider
    {
        private Action? tick;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            tick = () => callback(state);
            return new Timer(_ => { });
        }

        internal void Tick() => tick!();
    }

    private static void AddDraft(EditFixture f) => f.Data.AddTask(new()
    {
        TaskName = DraftTitle,
        ProjectName = f.StoredCollectionName(false),
        ContextName = f.StoredCollectionName(true),
        DueDate = DateTime.Today.AddDays(7),
        Starred = true
    });

    private static void RemoveParent(EditFixture f, bool project)
    {
        if (project) f.Account.Projects.RemoveAll(row => row.Id == 1);
        else f.Account.Contexts.RemoveAll(row => row.Id == 1);
    }

    private static void AssertRecovered(bool project, TaskModel task)
    {
        Assert.Equal(DraftTitle, task.TaskName);
        Assert.True(task.Starred);
        Assert.Equal(DateTime.Today.AddDays(7), task.DueDate);
        Assert.Equal(0, task.TodayIndex);
        Assert.Equal(2, task.InboxIndex);
        Assert.Equal(project ? ((int?)null, (int?)null, 1, 0) : (1, 0, (int?)null, (int?)null),
            (task.ProjectId, task.ProjectIndex, task.ContextId, task.ContextIndex));
    }

    private sealed class Rejection
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private readonly EditFixture f;
        internal List<string> Requests { get; } = [];
        internal List<TaskModel> Posts { get; } = [];
        internal bool RejectEveryPost { get; init; }
        internal List<(string? Owner, HttpMethod Method, string Path)> AllRequests { get; } = [];
        internal Func<string, TaskModel?, Task<HttpStatusCode?>>? Override { get; init; }

        internal Rejection(EditFixture fixture)
        {
            f = fixture;
            f.Wire.ReplyBeforeSend = Reply;
        }

        private async Task<HttpStatusCode?> Reply(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            AllRequests.Add((request.Headers.Authorization?.Parameter, request.Method, path));
            if (path == ProjectLookup || path == ContextLookup || path == TaskPost) Requests.Add(path);
            var task = path is TaskPost or TaskPut
                ? JsonSerializer.Deserialize<TaskModel>(await request.Content!.ReadAsStringAsync(token), Json)
                : null;
            if (path == TaskPost) Posts.Add(task!);
            if (Override != null && await Override(path, task) is { } status) return status;
            if (task == null) return null;
            return RejectEveryPost ||
                (task.ProjectId is int project && f.Account.Projects.All(row => row.Id != project)) ||
                (task.ContextId is int context && f.Account.Contexts.All(row => row.Id != context))
                ? HttpStatusCode.BadRequest : null;
        }
    }
}
