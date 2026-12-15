using System.Net;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class TaskSyncRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AssigningThenCompletingCleansTheTaskOnTheFirstSync(bool project)
    {
        using var f = new EditFixture();
        f.Account.Settings.CleanUpImmediately = true;
        await f.SignIn();
        using var assignment = f.Data.CaptureTaskAssignment(f.Task(), project, 1);
        f.Admit(assignment);
        Assert.Equal(0, project ? f.Task().ProjectIndex : f.Task().ContextIndex);
        Set(f, nameof(TaskModel.Completed), true);
        Assert.True(f.Task().CleanedUp);

        Assert.True(await f.Sync.TrySync());
        var stored = f.Account.Tasks.Single(task => task.Id == 1);
        Assert.Equal((true, true, (int?)1, (int?)null, (int?)null),
            (stored.Completed, stored.CleanedUp, project ? stored.ProjectId : stored.ContextId,
                stored.InboxIndex, project ? stored.ProjectIndex : stored.ContextIndex));
    }

    [Fact]
    public async Task AnInvalidatedCleanupKeepsThePendingAssignmentRank()
    {
        using var f = new EditFixture();
        f.Account.Settings.CleanUpImmediately = true;
        await f.SignIn();
        using var assignment = f.Data.CaptureTaskAssignment(f.Task(), true, 1);
        f.Admit(assignment);
        Set(f, nameof(TaskModel.Completed), true);
        (f.Account.Tasks[0].ContextId, f.Account.Tasks[0].ContextIndex) = (1, 4);

        Assert.True(await f.FinalSave(() => Task.FromResult(false), null));
        var stored = f.Account.Tasks.Single(task => task.Id == 1);
        Assert.Equal((true, false, (int?)1, (int?)0, (int?)1, (int?)4),
            (stored.Completed, stored.CleanedUp, stored.ProjectId, stored.ProjectIndex, stored.ContextId, stored.ContextIndex));
    }

    [Fact]
    public async Task InvalidatedCleanupRetiresTheAssignmentRankAfterDraftHandoff()
    {
        using var f = new EditFixture();
        f.Account.Settings.CleanUpImmediately = true;
        await f.SignIn();
        f.Data.AddTask(new() { TaskName = "Child" });
        using var post = f.Api.Hold("task", "Post");
        var sync = f.Sync.TrySync();
        await post.Arrived;
        var draft = f.Data.GetDataStateTasks()!.Single(task => task.Id == null);
        using var rename = f.Data.CaptureTaskField(draft, nameof(TaskModel.TaskName), "Renamed child");
        f.Admit(rename);
        await f.Data.FetchRemoteTaskData();

        var stored = f.Account.Tasks.Single(task => task.TaskName == "Child");
        var returned = f.Data.GetDataStateTasks()!.Single(task => task.Id == stored.Id);
        using var assignment = f.Data.CaptureTaskAssignment(returned, true, 1);
        f.Admit(assignment);
        using var complete = f.Data.CaptureTaskField(returned, nameof(TaskModel.Completed), true);
        f.Admit(complete);
        Assert.True(returned.CleanedUp);
        (stored.ContextId, stored.ContextIndex) = (1, 4);
        post.Release();
        Assert.True(await sync);

        f.Account.Settings.CleanUpImmediately = false;
        await f.Data.FetchRemoteSettingsData();
        Assert.True(await f.Sync.TrySync());
        Assert.Equal(0, f.Account.Tasks.Single(task => task.Id == stored.Id).ProjectIndex);
        f.AssertPending();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopeningSendsTheSubsequentEditInTheSameSync(bool move)
    {
        using var f = new EditFixture();
        var first = f.Account.Tasks[0];
        first.Completed = first.CleanedUp = true;
        first.DateCompleted = DateTime.UtcNow.AddDays(-12);
        first.InboxIndex = null;
        var second = f.Account.Tasks.Single(task => task.Id == 2);
        second.InboxIndex = 0;
        await f.SignIn();

        Set(f, nameof(TaskModel.Completed), false);
        if (move)
        {
            var sibling = f.Data.GetDataStateTasks()!.Single(row => row.Id == 2);
            var batch = f.Data.CaptureTaskRanks(nameof(TaskModel.InboxIndex), [(f.Task(), 0), (sibling, 1)]);
            try { f.Data.AdmitTaskRanks(batch); }
            finally { foreach (var edit in batch) edit?.Dispose(); }
            Assert.Equal(0, f.Task().InboxIndex);
        }
        else Set(f, nameof(TaskModel.TaskName), "Now");

        Assert.True(await f.Sync.TrySync());
        var stored = f.Account.Tasks.Single(task => task.Id == 1);
        Assert.False(stored.Completed);
        if (move)
            Assert.Equal(new int?[] { 0, 1 }, f.Account.Tasks.OrderBy(task => task.Id).Select(task => task.InboxIndex));
        else Assert.Equal("Now", stored.TaskName);
        f.AssertPending();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARejectedTaskWriteDoesNotReadTheNextAccount(bool duringProjectLookup)
    {
        using var f = new EditFixture();
        await f.SignIn();
        using var assignment = f.Data.CaptureTaskAssignment(f.Task(), true, 1);
        f.Admit(assignment);
        if (duringProjectLookup)
        {
            using var context = f.Data.CaptureTaskAssignment(f.Task(), false, 1);
            f.Admit(context);
        }
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new List<string>();
        f.Wire.ReplyBeforeSend = async (request, token) =>
        {
            if (request.Method == HttpMethod.Put)
            {
                if (!duringProjectLookup)
                {
                    started.TrySetResult();
                    await finish.Task.WaitAsync(token);
                }
                return HttpStatusCode.BadRequest;
            }
            if (duringProjectLookup && request.RequestUri!.AbsolutePath == "/api/project/GetProjectById/1")
            {
                started.TrySetResult();
                await finish.Task.WaitAsync(token);
                return null;
            }
            if (finish.Task.IsCompleted)
                seen.Add($"{request.Method} {request.RequestUri!.AbsolutePath} {request.Headers.Authorization!.Parameter}");
            return null;
        };
        var sync = f.Sync.TrySync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(await f.FinalSave(() => Task.FromResult(true), Task.CompletedTask));
        f.Data.ResetDataStateOnLogout();
        f.Authorization = "second";
        await f.SignIn();
        finish.SetResult();

        Assert.False(await sync);
        Assert.Empty(seen);
    }

    private static void Set(EditFixture f, string field, object value)
    {
        using var edit = f.Data.CaptureTaskField(f.Task(), field, value);
        f.Admit(edit);
    }
}
