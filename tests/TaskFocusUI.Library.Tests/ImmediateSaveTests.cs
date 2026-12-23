using System.Net;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class ImmediateSaveTests
{
    private sealed class Clock : TimeProvider
    {
        internal List<(TimeSpan Delay, Action Run)> Timers { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Timers.Add((dueTime, () => callback(state)));
            return new Timer(_ => { });
        }

        internal async Task Run(EditFixture f, double seconds)
        {
            var entry = Assert.Single(Timers, timer => timer.Delay == TimeSpan.FromSeconds(seconds));
            Timers.Remove(entry);
            entry.Run();
            if (f.ActiveSync is { } active) await active;
        }
    }

    [Fact]
    public async Task AQuickSaveStoresAllKindsOfChangesWithoutPullingOrChangingSyncStatus()
    {
        var clock = new Clock();
        using var f = new EditFixture(clock, saveImmediately: true);
        await f.SignIn();
        var last = f.State.GetLastSync();
        var status = f.State.GetCurrentSyncStatus();
        var counts = f.State.GetLastSyncResult();
        var requests = new List<string>();
        f.Wire.ReplyBeforeSend = (request, _) =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult<HttpStatusCode?>(null);
        };

        var user = f.Data.GetDataStateCurrentUser()!;
        user.FirstName = "New name";
        f.Data.UpdateUserNameData(user);
        var settings = f.Data.GetDataStateUserSettings()!;
        settings.DeleteDelayDays = 45;
        f.Data.UpdateSettingsData(settings);
        f.Data.AddProject(new() { ProjectName = "New project" });
        f.Data.AddContext(new() { ContextName = "New context" });
        f.Data.AddTask(new() { TaskName = "New task" });
        RenameTask(f, "Edited task");
        Assert.Empty(requests);

        await clock.Run(f, .25);
        Assert.False(f.Sync.SaveSnapshot.Pending);
        Assert.Equal("New name", f.Account.User.FirstName);
        Assert.Equal(45, f.Account.Settings.DeleteDelayDays);
        Assert.Contains(f.Account.Projects, row => row.ProjectName == "New project");
        Assert.Contains(f.Account.Contexts, row => row.ContextName == "New context");
        Assert.Contains(f.Account.Tasks, row => row.TaskName == "New task");
        Assert.Equal("Edited task", f.Account.Tasks.Single(row => row.Id == 1).TaskName);
        Assert.DoesNotContain(requests, path => path.Contains("GetAll", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(last, f.State.GetLastSync());
        Assert.Equal(status, f.State.GetCurrentSyncStatus());
        Assert.Equal(counts, f.State.GetLastSyncResult());
    }

    [Fact]
    public async Task ARequestWaitsTenSecondsForAnAnswerAndFiveWhileLeaving()
    {
        var clock = new Clock();
        using var f = new EditFixture(clock, saveImmediately: true);
        var limits = new List<double?>();
        f.Wire.ReplyBeforeSend = (_, _) =>
        {
            limits.Add(f.Sync.RequestHeaderTimeout?.TotalSeconds);
            return Task.FromResult<HttpStatusCode?>(null);
        };
        double?[] Seen()
        {
            var seen = limits.Distinct().ToArray();
            limits.Clear();
            return seen;
        }

        await f.SignIn();
        Assert.Equal([null], Seen()); // the first load has no limit

        RenameTask(f, "Sent at once");
        await clock.Run(f, .25);
        Assert.Equal([10], Seen());
        Assert.True(await f.Sync.TrySync());
        Assert.Equal([10], Seen());

        RenameTask(f, "Sent on leaving");
        Assert.True(await f.FinalSave(() => Task.FromResult(false), null));
        Assert.Equal([5], Seen());
        Assert.Null(f.Sync.RequestHeaderTimeout);
    }

    [Fact]
    public async Task RequestsHaveNoLimitWithoutImmediateSaving()
    {
        using var f = new EditFixture();
        var limits = new List<TimeSpan?>();
        f.Wire.ReplyBeforeSend = (_, _) =>
        {
            limits.Add(f.Sync.RequestHeaderTimeout);
            return Task.FromResult<HttpStatusCode?>(null);
        };

        await f.SignIn();
        RenameTask(f, "Changed");
        Assert.True(await f.Sync.TrySync());
        RenameTask(f, "Changed again");
        Assert.True(await f.FinalSave(() => Task.FromResult(false), null));

        Assert.NotEmpty(limits);
        Assert.All(limits, limit => Assert.Null(limit));
    }

    [Fact]
    public async Task TransientFailuresBackOffAndASuccessRestartsTheRetrySequence()
    {
        var clock = new Clock();
        using var f = new EditFixture(clock, saveImmediately: true);
        await f.SignIn();
        int attempts = 0;
        bool fail = true;
        f.Wire.ReplyBeforeSend = (request, _) => Task.FromResult<HttpStatusCode?>(
            request.Method == HttpMethod.Put && ++attempts > 0 && fail ? HttpStatusCode.ServiceUnavailable : null);
        RenameTask(f, "Trying");
        foreach (double seconds in new[] { .25, 1, 4, 15, 30, 30 })
        {
            await clock.Run(f, seconds);
            Assert.True(f.Sync.SaveSnapshot.Pending);
        }

        fail = false;
        await clock.Run(f, 30);
        Assert.Equal(7, attempts);
        Assert.Equal("Trying", f.Account.Tasks.Single(row => row.Id == 1).TaskName);
        fail = true;
        RenameTask(f, "Again");
        await clock.Run(f, .25);
        fail = false;
        await clock.Run(f, 1);
        Assert.Equal("Again", f.Account.Tasks.Single(row => row.Id == 1).TaskName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewWorkOrManualSyncSupersedesARetry(bool manual)
    {
        var clock = new Clock();
        using var f = new EditFixture(clock, saveImmediately: true);
        await f.SignIn();
        f.Api.RejectTaskUpdates = true;
        RenameTask(f, "Retry pending");
        await clock.Run(f, .25);
        Assert.True(f.Sync.SaveSchedule.Retrying);
        f.Api.RejectTaskUpdates = false;

        if (manual)
        {
            using var pull = f.Api.Hold("task", "GetAllTasksForUser");
            var full = f.Sync.TrySync();
            await pull.Arrived;
            Assert.False(f.Sync.SaveSchedule.Retrying);
            pull.Release();
            Assert.True(await full);
        }
        else
        {
            RenameTask(f, "Superseding edit");
            Assert.False(f.Sync.SaveSchedule.Retrying);
            await clock.Run(f, .25);
        }

        int requests = f.Api.Requests;
        await clock.Run(f, 1);
        Assert.Equal(requests, f.Api.Requests);
        Assert.Equal(manual ? "Retry pending" : "Superseding edit", f.Account.Tasks.Single(row => row.Id == 1).TaskName);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(409)]
    public async Task RejectedWritesWaitForAnotherEdit(int status)
    {
        var clock = new Clock();
        using var f = new EditFixture(clock, saveImmediately: true);
        await f.SignIn();
        f.Wire.ReplyBeforeSend = (request, _) => Task.FromResult<HttpStatusCode?>(
            request.RequestUri!.AbsolutePath.Contains("/GetTaskById/", StringComparison.OrdinalIgnoreCase) ? (HttpStatusCode)status : null);
        RenameTask(f, "Rejected");
        await clock.Run(f, .25);
        Assert.Single(clock.Timers);
        Assert.True(f.Sync.SaveSnapshot.Pending);

        f.Wire.ReplyBeforeSend = null;
        RenameTask(f, "Next edit");
        await clock.Run(f, .25);
        Assert.Equal("Next edit", f.Account.Tasks.Single(row => row.Id == 1).TaskName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEditDuringASendGetsAnotherPassEvenAfterARejection(bool reject)
    {
        var clock = new Clock();
        using var f = new EditFixture(clock, saveImmediately: true);
        await f.SignIn();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        f.Wire.ReplyBeforeSend = async (request, _) =>
        {
            if (request.Method != HttpMethod.Put || ++writes != 1) return null;
            arrived.SetResult();
            await release.Task;
            return reject ? HttpStatusCode.BadRequest : null;
        };
        RenameTask(f, "First edit");
        var sending = clock.Run(f, .25);
        if (sending.IsCompleted) await sending;
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        RenameTask(f, "Next edit");
        Assert.Single(clock.Timers);
        release.SetResult();
        await sending;
        Assert.Equal(2, writes);
        Assert.Equal("Next edit", f.Account.Tasks.Single(row => row.Id == 1).TaskName);
    }

    [Fact]
    public async Task DeletingARejectedDraftWakesOtherPendingWrites()
    {
        var clock = new Clock();
        using var f = new EditFixture(clock, saveImmediately: true);
        await f.SignIn();
        f.Wire.ReplyBeforeSend = (request, _) => Task.FromResult<HttpStatusCode?>(
            request.Method == HttpMethod.Post ? HttpStatusCode.BadRequest : null);
        f.Data.AddTask(new() { TaskName = "Rejected" });
        await clock.Run(f, .25);
        Assert.Single(clock.Timers);
        f.Data.AddTask(new() { TaskName = "Keep" });
        int attempts = 0;
        f.Wire.ReplyBeforeSend = (request, _) => Task.FromResult<HttpStatusCode?>(
            request.Method == HttpMethod.Post && ++attempts == 1 ? HttpStatusCode.BadRequest
                : request.Method == HttpMethod.Post ? HttpStatusCode.Conflict : null);
        await clock.Run(f, .25);
        Assert.Single(clock.Timers);
        f.Data.DeleteTask(f.Data.GetDataStateTasks()!.Single(row => row.TaskName == "Rejected"));
        f.Wire.ReplyBeforeSend = null;
        await clock.Run(f, .25);
        Assert.DoesNotContain(f.Account.Tasks, row => row.TaskName == "Rejected");
        Assert.Contains(f.Account.Tasks, row => row.TaskName == "Keep");
    }

    [Fact]
    public async Task TheDefaultSavesTaskEditsOnTheSyncTimer()
    {
        var clock = new Clock();
        using var f = new EditFixture(clock);
        await f.SignIn();
        RenameTask(f, "Timer edit");
        Assert.Single(clock.Timers);
        Assert.Equal("first task 1", f.Account.Tasks.Single(row => row.Id == 1).TaskName);
        clock.Timers.Single().Run();
        if (f.ActiveSync is { } active) await active;
        Assert.Equal("Timer edit", f.Account.Tasks.Single(row => row.Id == 1).TaskName);
    }

    [Fact]
    public async Task DeletingAParentSendsAllOfItsUnlinksInOnePass()
    {
        var clock = new Clock();
        using var f = new EditFixture(clock, saveImmediately: true);
        f.Api.UseSqlShape = true;
        foreach (var task in f.Account.Tasks) task.ProjectId = 1;
        await f.SignIn();
        var session = f.State.GetSession();

        f.Data.DeleteProject((ProjectDisplayModel)f.Collection(false));
        Assert.Empty(f.Api.Writes);
        await clock.Run(f, .25);
        Assert.Equal(1, session.PushPass);
        Assert.Equal(new[] { "first:PUT:put", "first:PUT:put", "first:DELETE:delete" }, f.Api.Writes);
        Assert.All(f.Account.Tasks, task => Assert.Null(task.ProjectId));
        Assert.Empty(f.Account.Projects);
    }

    [Fact]
    public async Task AQuickSaveWaitsForTheFullSyncToFinish()
    {
        var clock = new Clock();
        using var f = new EditFixture(clock, saveImmediately: true);
        await f.SignIn();
        using var pull = f.Api.Hold("task", "GetAllTasksForUser");
        var full = f.Sync.TrySync();
        await pull.Arrived;
        RenameTask(f, "During pull");
        Assert.Single(clock.Timers);
        Assert.Empty(f.Api.Writes);
        pull.Release();
        Assert.True(await full);
        await clock.Run(f, .25);
        Assert.Equal("During pull", f.Account.Tasks.Single(row => row.Id == 1).TaskName);
    }

    [Fact]
    public async Task AFullSyncWaitsForTheQuickSaveToFinish()
    {
        var clock = new Clock();
        using var f = new EditFixture(clock, saveImmediately: true);
        await f.SignIn();
        using var reply = f.Api.Hold("task", "Put");
        RenameTask(f, "Sent first");
        var quick = clock.Run(f, .25);
        if (quick.IsCompleted) await quick;
        await reply.Arrived;
        int requests = f.Api.Requests;
        var full = f.Sync.TrySync();
        Assert.Equal(requests, f.Api.Requests);
        reply.Release();
        await quick;
        Assert.True(await full);
        Assert.True(f.Api.Requests > requests);
    }

    [Fact]
    public async Task SigningOutDuringBackoffSavesImmediatelyAndCancelsTheOldRetry()
    {
        var clock = new Clock();
        using var f = new EditFixture(clock, saveImmediately: true);
        await f.SignIn();
        f.Api.RejectTaskUpdates = true;
        RenameTask(f, "Stored before leaving");
        await clock.Run(f, .25);
        Assert.True(f.Sync.SaveSchedule.Retrying);
        f.Api.RejectTaskUpdates = false;

        Assert.True(await f.FinalSave(() => throw new InvalidOperationException("Unexpected save choice"), null));
        Assert.Equal("Stored before leaving", f.Account.Tasks.Single(row => row.Id == 1).TaskName);
        f.Data.ResetDataStateOnLogout();
        f.Authorization = "second";
        await f.SignIn();
        int requests = f.Api.Requests;
        await clock.Run(f, 1);
        Assert.Equal(requests, f.Api.Requests);
        Assert.Equal("second task 1", f.Task().TaskName);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LeavingStopsThePullAndKeepsItsCursor(bool immediate, bool stayDuringFetch)
    {
        using var f = new EditFixture(new Clock(), saveImmediately: immediate);
        await f.SignIn();
        var cursor = f.State.GetLastSync();
        var project = f.Account.Projects.Single();
        project.ServerLastUpdated = cursor;
        project.ProjectName = "Renamed elsewhere";
        var collectionReads = 0;
        f.Wire.ReplyBeforeSend = (request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("AllProjectsForUser"))
                collectionReads++;
            return Task.FromResult<HttpStatusCode?>(null);
        };

        using var pull = f.Api.Hold("task", "GetAllTasksForUser");
        var full = f.Sync.TrySync();
        await pull.Arrived;
        RenameTask(f, "Save while leaving");
        var leaving = f.FinalSave(() => Task.FromResult(false), stayDuringFetch ? Task.CompletedTask : null);
        var final = f.ActiveSync;
        if (stayDuringFetch) Assert.False(await leaving);
        pull.Release();
        await full;
        Assert.True(await final);
        if (!stayDuringFetch) Assert.True(await leaving);

        Assert.Equal(0, collectionReads);
        Assert.Equal(cursor, f.State.GetLastSync());
        Assert.Equal("Save while leaving", f.Account.Tasks.Single(row => row.Id == 1).TaskName);
        if (stayDuringFetch)
        {
            Assert.True(await f.Sync.TrySync());
            Assert.Equal("Renamed elsewhere", f.Collection(false).Name);
        }
    }

    [Fact]
    public async Task TheScheduleShowsSavingHasStoppedAtTheLeaveChoice()
    {
        using var f = new EditFixture(new Clock(), saveImmediately: true);
        await f.SignIn();
        RenameTask(f, "Unsaved");
        f.Wire.ReplyBeforeSend = (request, _) => Task.FromResult<HttpStatusCode?>(
            request.Method == HttpMethod.Put ? HttpStatusCode.BadRequest : null);
        var schedules = new List<(bool Saving, bool Retrying)>();
        f.Sync.SaveSnapshotChanged += () => schedules.Add(f.Sync.SaveSchedule);

        Assert.False(await f.FinalSave(() =>
        {
            Assert.True(f.Sync.SaveSnapshot.Pending);
            Assert.Equal((false, false), schedules.Last());
            return Task.FromResult(false);
        }, null));
    }

    [Fact]
    public async Task AFailedSendAfterStayIsRetried()
    {
        var clock = new Clock();
        using var f = new EditFixture(clock, saveImmediately: true);
        await f.SignIn();
        var attempts = 0;
        f.Wire.ReplyBeforeSend = (request, _) => Task.FromResult<HttpStatusCode?>(
            request.Method == HttpMethod.Put && ++attempts <= 2 ? HttpStatusCode.ServiceUnavailable : null);
        using var lookup = f.Api.Hold("task", "GetTaskById");
        RenameTask(f, "Saved after Stay");
        var quick = clock.Run(f, .25);
        await lookup.Arrived;
        Assert.False(await f.FinalSave(() => Task.FromResult(false), Task.CompletedTask));
        var final = f.ActiveSync;
        lookup.Release();
        await quick;
        Assert.False(await final);
        Assert.Equal(2, attempts);
        Assert.True(f.Sync.SaveSchedule.Retrying);

        await clock.Run(f, 1);
        Assert.Equal(3, attempts);
        Assert.Equal("Saved after Stay", f.Account.Tasks.Single(row => row.Id == 1).TaskName);
        Assert.False(f.Sync.SaveSnapshot.Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStalledSendOnlyResumesIfThePersonStays(bool discard)
    {
        var clock = new Clock();
        using var f = new EditFixture(clock, saveImmediately: true);
        await f.SignIn();
        using var lookup = f.Api.Hold("task", "GetTaskById");
        RenameTask(f, "Save only if staying");
        var quick = clock.Run(f, .25);
        if (quick.IsCompleted) await quick;
        await lookup.Arrived;
        Assert.Equal(discard, await f.FinalSave(() => Task.FromResult(discard), Task.CompletedTask));
        if (discard)
        {
            f.Data.ResetDataStateOnLogout();
            f.Authorization = "second";
            await f.SignIn();
        }
        var final = f.ActiveSync;
        lookup.Release();
        await quick;
        if (final != null) await final;
        Assert.Equal(discard ? "first task 1" : "Save only if staying",
            f.Account.Tasks.Single(row => row.Id == 1).TaskName);
        if (discard) Assert.Equal("second task 1", f.Task().TaskName);
    }

    private static void RenameTask(EditFixture f, string name)
    {
        var task = f.Task();
        task.TaskName = name;
        f.Data.UpdateTaskData(task);
    }
}
