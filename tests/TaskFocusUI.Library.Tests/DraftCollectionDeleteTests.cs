using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class DraftCollectionDeleteTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DeletingDraftClearsOnlyItsOwnTask(bool context, bool saveInFlight)
    {
        using var f = new EditFixture();
        f.Account.Tasks.Add(new() { Id = 3, UserId = "first", TaskName = "Unassigned", InboxIndex = 2 });
        await f.SignIn();
        f.DispatchSyncManually();

        using var pull = f.Api.Hold("user", "GetCurrentUser");
        var sync = f.Sync.TrySync();
        await pull.Arrived;
        if (context)
        {
            f.Data.AddContext(new() { ContextName = "Other" });
            f.Data.AddContext(new() { ContextName = "Target" });
        }
        else
        {
            f.Data.AddProject(new() { ProjectName = "Other" });
            f.Data.AddProject(new() { ProjectName = "Target" });
        }

        TaskDisplayModel Task(int id) => f.Data.GetDataStateTasks()!.Single(row => row.Id == id);
        void Assign(TaskDisplayModel task, string name)
        {
            if (context) task.ContextName = name;
            else task.ProjectName = name;
            f.Data.UpdateTaskData(task);
        }
        (int? Id, string? Name, int? Index, int? Inbox, DateTimeOffset Updated) Assignment(TaskDisplayModel task) => context
            ? (task.ContextId, task.ContextName, task.ContextIndex, task.InboxIndex, task.ClientLastUpdated)
            : (task.ProjectId, task.ProjectName, task.ProjectIndex, task.InboxIndex, task.ClientLastUpdated);

        Assign(Task(1), "Other");
        Assign(Task(2), "Target");
        var puts = new List<TaskModel>();
        f.Api.RecordPut = body => { if (body is TaskModel task) puts.Add(task); };
        using var put = saveInFlight ? f.Api.Hold("task", "put") : null;
        Task<bool>? saving = null;
        if (put != null)
        {
            pull.Release();
            Assert.True(await sync);
            saving = f.Sync.TrySync();
            await put.Arrived;
        }

        var other = Assignment(Task(1));
        var own = Assignment(Task(2));
        var unassigned = Assignment(Task(3));
        var otherWrites = f.QueuedWrites(ESyncableDataType.Task).Where(row => row.Id == 1).ToArray();
        var otherParent = Collections(f, context).Single(row => row.Name == "Other");
        var targetParent = Collections(f, context).Single(row => row.Name == "Target");
        Assert.Equal((otherParent.Id, "Other"), (other.Id, other.Name));
        Assert.Equal((targetParent.Id, "Target"), (own.Id, own.Name));
        Assert.Equal((null, null), (unassigned.Id, unassigned.Name));

        if (context) f.Data.DeleteContext(f.Data.GetDataStateContexts()!.Single(row => row.ContextName == "Target"));
        else f.Data.DeleteProject(f.Data.GetDataStateProjects()!.Single(row => row.ProjectName == "Target"));

        var after = new[] { Assignment(Task(1)), Assignment(Task(2)), Assignment(Task(3)) };
        var queued = f.QueuedWrites(ESyncableDataType.Task).ToArray();
        put?.Release();
        pull.Release();
        Assert.True(await sync);
        if (saving != null) Assert.True(await saving);
        Assert.True(await f.Sync.TrySync());

        Assert.Equal(other, after[0]);
        Assert.Equal((null, null, null), (after[1].Id, after[1].Name, after[1].Index));
        Assert.Equal(unassigned, after[2]);
        Assert.Equal(otherWrites, queued.Where(row => row.Id == 1));
        Assert.DoesNotContain(queued, row => row.Id == 3);
        Assert.Equal(new int?[] { 1, 2 }, puts.Select(task => task.Id));
        Assert.Null(context ? puts[1].ContextId : puts[1].ProjectId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RenamedDraftKeepsTaskPositionUntilDeleted(bool context, bool saveInFlight)
    {
        using var f = new EditFixture();
        await f.SignIn();
        f.DispatchSyncManually();
        using var held = saveInFlight ? f.Api.Hold("task", "put") : HoldCreate(f, context);
        Task<bool>? saving = null;
        if (saveInFlight)
        {
            var earlier = f.Data.GetDataStateTasks()!.Single(row => row.Id == 2);
            earlier.TaskName = "Earlier write";
            f.Data.UpdateTaskData(earlier);
            saving = f.Sync.TrySync();
            await held.Arrived;
        }

        var draft = AddDraft(f, context);
        var task = f.Task();
        Assign(f, task, context);
        if (context) task.ContextIndex = 4;
        else task.ProjectIndex = 4;
        f.Data.UpdateTaskData(task);

        saving ??= f.Sync.TrySync();
        await held.Arrived;

        using var rename = f.Save(draft, "Renamed");
        var renamed = Assignment(task, context);
        var queuedRename = f.State.GetChangedTaskData().Where(row => row.Id == task.Id).Select(row => Assignment(row, context)).ToArray();
        Delete(f, draft);
        var cleared = Assignment(task, context);
        var queuedDelete = f.State.GetChangedTaskData().Where(row => row.Id == task.Id).Select(row => Assignment(row, context)).ToArray();
        held.Release();
        Assert.True(await saving);
        Assert.True(await f.Sync.TrySync());

        Assert.Equal((null, "Renamed", 4), renamed);
        Assert.Equal(renamed, Assert.Single(queuedRename));
        Assert.Equal((null, null, null), cleared);
        Assert.Equal(cleared, Assert.Single(queuedDelete));
        Assert.Equal(cleared, Assignment(f.Task(), context));
        Assert.Equal(cleared, StoredAssignment(f, context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletingJustCreatedCollectionClearsItsConfirmedAssignment(bool context)
    {
        using var f = new EditFixture();
        await f.SignIn();
        f.DispatchSyncManually();
        using var create = HoldCreate(f, context);
        AddDraft(f, context);
        var saving = f.Sync.TrySync();
        await create.Arrived;
        Assign(f, f.Task(), context);

        create.Release();
        Assert.True(await saving);
        var created = Collections(f, context).Single(row => row.Id != 1);
        Assert.NotNull(created.Id);
        Assert.Equal((created.Id, "Draft", 0), Assignment(f.Task(), context));
        Delete(f, created);
        Assert.Equal((null, null, null), Assignment(f.Task(), context));
        Assert.True(await f.Sync.TrySync());
        Assert.Equal((null, null, null), StoredAssignment(f, context));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReusingNameFreedByRemoteRenameLeavesNameOnlyAssignment(bool context, bool delete)
    {
        using var f = new EditFixture();
        await f.SignIn();
        f.DispatchSyncManually();
        AddDraft(f, context);
        Assert.True(await f.Sync.TrySync());

        var changed = DateTimeOffset.Now;
        if (context)
        {
            var remote = f.Account.Contexts.Single(row => row.ContextName == "Draft");
            (remote.ContextName, remote.ServerLastUpdated, remote.ClientLastUpdated) = ("Remote", changed, changed);
        }
        else
        {
            var remote = f.Account.Projects.Single(row => row.ProjectName == "Draft");
            (remote.ProjectName, remote.ServerLastUpdated, remote.ClientLastUpdated) = ("Remote", changed, changed);
        }
        Assert.True(await f.Sync.TrySync());
        Assert.Contains(Collections(f, context), row => row.Id != 1 && CollectionName(row) == "Remote");
        Assign(f, f.Task(), context);
        Assert.True(await f.Sync.TrySync());
        var assignment = Assignment(f.Task(), context);
        Assert.Equal((null, "Draft", 0), assignment);

        using var reuse = f.Save(f.Collection(context), "Draft");
        Assert.Equal(assignment, Assignment(f.Task(), context));
        var puts = new List<TaskModel>();
        f.Api.RecordPut = body => { if (body is TaskModel task) puts.Add(task); };
        if (delete) Delete(f, f.Collection(context));
        else f.Save(f.Collection(context), "Different")?.Dispose();
        var after = Assignment(f.Task(), context);
        Assert.True(await f.Sync.TrySync());

        Assert.Equal(assignment, after);
        Assert.Empty(puts);
        Assert.Equal(assignment, StoredAssignment(f, context));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TaskRefreshDuringCollectionRenameCanWaitForSync(bool context)
    {
        using var f = new EditFixture();
        await f.SignIn();
        f.DispatchSyncManually();
        Assign(f, f.Task(), context, CollectionName(f.Collection(context)));
        Assert.True(await f.Sync.TrySync());

        Task<bool>? worker = null;
        var observed = 0;
        var completedInCallback = false;
        var cancellation = TestContext.Current.CancellationToken;
        using var started = new ManualResetEventSlim();
        void OnChanged(string type, IDataState _)
        {
            if (type != nameof(EDataRefreshType.Tasks) || Interlocked.Exchange(ref observed, 1) != 0) return;
            worker = Task.Run(() =>
            {
                started.Set();
                return f.Sync.TrySync();
            });
            Assert.True(started.Wait(TimeSpan.FromSeconds(5), cancellation));
#pragma warning disable xUnit1031 // the observer waits synchronously for sync to finish
            completedInCallback = worker.Wait(TimeSpan.FromSeconds(3), cancellation);
#pragma warning restore xUnit1031
        }

        f.State.DataStateChanged += OnChanged;
        try { f.Save(f.Collection(context), "Renamed")?.Dispose(); }
        finally { f.State.DataStateChanged -= OnChanged; }

        Assert.NotNull(worker);
        Assert.True(await worker.WaitAsync(TimeSpan.FromSeconds(10), cancellation));
        Assert.True(completedInCallback);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenamingAndDeletingADraftWhileItsChildIsSendingKeepsTheChildEdit(bool context)
    {
        using var f = new EditFixture();
        f.Api.UseSqlShape = true;
        await f.SignIn();
        f.DispatchSyncManually();
        var child = f.Task();
        child.TaskName = "Sending child";
        f.Data.UpdateTaskData(child);
        using var held = f.Api.Hold("task", "put");
        var saving = f.Sync.TrySync();
        await held.Arrived.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("Sending child", f.Account.Tasks.Single(task => task.Id == child.Id).TaskName);

        var draft = AddDraft(f, context);
        Assign(f, child, context);
        if (context) child.ContextIndex = 4;
        else child.ProjectIndex = 4;
        f.Data.UpdateTaskData(child);
        using var rename = f.Save(draft, "Renamed");
        Assert.Equal((null, "Renamed", 4), Assignment(child, context));
        Delete(f, draft);
        Assert.Equal((null, null, null), Assignment(child, context));
        held.Release();

        Assert.True(await saving);
        Assert.True(await f.Sync.TrySync());
        Assert.Equal((null, null, null), StoredAssignment(f, context));
        Assert.Equal("Sending child", f.Account.Tasks.Single(task => task.Id == child.Id).TaskName);
        Assert.False(f.Sync.SaveSnapshot.Pending);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReusingANameFreedByRemoteRenameDoesNotChangeTheAssignedParent(bool context, bool delete)
    {
        using var f = new EditFixture();
        f.Api.UseSqlShape = true;
        await f.SignIn();
        f.DispatchSyncManually();
        AddDraft(f, context);
        Assign(f, f.Task(), context);
        Assert.True(await f.Sync.TrySync());
        var original = Assignment(f.Task(), context);
        Assert.NotNull(original.Id);
        Assert.Equal(original.Id, StoredAssignment(f, context).Id);

        var changed = DateTimeOffset.Now;
        if (context)
        {
            var remote = f.Account.Contexts.Single(row => row.Id == original.Id);
            (remote.ContextName, remote.ServerLastUpdated, remote.ClientLastUpdated) = ("Remote", changed, changed);
        }
        else
        {
            var remote = f.Account.Projects.Single(row => row.Id == original.Id);
            (remote.ProjectName, remote.ServerLastUpdated, remote.ClientLastUpdated) = ("Remote", changed, changed);
        }
        Assert.True(await f.Sync.TrySync());
        var expected = (original.Id, "Remote", original.Index);
        Assert.Equal(expected, Assignment(f.Task(), context));

        var puts = new List<TaskModel>();
        f.Api.RecordPut = body => { if (body is TaskModel task) puts.Add(task); };
        using var reuse = f.Save(f.Collection(context), "Draft");
        Assert.Equal(expected, Assignment(f.Task(), context));
        if (delete) Delete(f, f.Collection(context));
        else f.Save(f.Collection(context), "Different")?.Dispose();

        Assert.True(await f.Sync.TrySync());
        Assert.Equal(expected, Assignment(f.Task(), context));
        var stored = StoredAssignment(f, context);
        Assert.Equal((original.Id, original.Index), (stored.Id, stored.Index));
        Assert.Empty(puts);
    }

    private static ICollectionDisplayModel AddDraft(EditFixture f, bool context)
    {
        if (context) f.Data.AddContext(new() { ContextName = "Draft" });
        else f.Data.AddProject(new() { ProjectName = "Draft" });
        return Collections(f, context).Single(row => row.Id == null);
    }

    private static SessionApi.HeldReply HoldCreate(EditFixture f, bool context) =>
        context ? f.Api.Hold("context", "PostWithResult") : f.Api.Hold("project", "post");

    private static IEnumerable<ICollectionDisplayModel> Collections(EditFixture f, bool context) =>
        context ? f.Data.GetDataStateContexts()! : f.Data.GetDataStateProjects()!;

    private static string CollectionName(ICollectionDisplayModel row) => row is ProjectDisplayModel project
        ? project.ProjectName : ((ContextDisplayModel)row).ContextName;

    private static void Assign(EditFixture f, TaskDisplayModel task, bool context, string name = "Draft")
    {
        if (context) task.ContextName = name;
        else task.ProjectName = name;
        f.Data.UpdateTaskData(task);
    }

    private static void Delete(EditFixture f, ICollectionDisplayModel row)
    {
        if (row is ContextDisplayModel context) f.Data.DeleteContext(context);
        else f.Data.DeleteProject((ProjectDisplayModel)row);
    }

    private static (int? Id, string? Name, int? Index) Assignment(TaskDisplayModel task, bool context) => context
        ? (task.ContextId, task.ContextName, task.ContextIndex)
        : (task.ProjectId, task.ProjectName, task.ProjectIndex);

    private static (int? Id, string? Name, int? Index) StoredAssignment(EditFixture f, bool context)
    {
        var stored = f.Account.Tasks.Single(task => task.Id == 1);
        return context ? (stored.ContextId, stored.ContextName, stored.ContextIndex)
            : (stored.ProjectId, stored.ProjectName, stored.ProjectIndex);
    }
}
