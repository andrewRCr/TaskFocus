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
        Assert.Equal((null, "Other"), (other.Id, other.Name));
        Assert.Equal((null, "Target"), (own.Id, own.Name));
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
        var draft = AddDraft(f, context);
        var task = f.Task();
        Assign(f, task, context);
        if (context) task.ContextIndex = 4;
        else task.ProjectIndex = 4;
        f.Data.UpdateTaskData(task);

        using var held = saveInFlight ? f.Api.Hold("task", "put") : HoldCreate(f, context);
        var saving = f.Sync.TrySync();
        await held.Arrived;

        using var rename = f.Save(draft, "Renamed");
        var renamed = Assignment(task, context);
        var queuedRename = f.State.GetChangedTaskData().Select(row => Assignment(row, context)).ToArray();
        Delete(f, draft);
        var cleared = Assignment(task, context);
        var queuedDelete = f.State.GetChangedTaskData().Select(row => Assignment(row, context)).ToArray();
        held.Release();
        Assert.True(await saving);
        Assert.True(await f.Sync.TrySync());

        Assert.Equal((null, "Renamed", 4), renamed);
        Assert.Equal(renamed, Assert.Single(queuedRename));
        Assert.Equal((null, null, null), cleared);
        Assert.Equal(cleared, Assert.Single(queuedDelete));
        Assert.Equal(cleared, Assignment(f.Task(), context));
        AssertStoredAssignmentCleared(f, context);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletingJustCreatedCollectionClearsTaskAssignedWhileCreateWasOut(bool context)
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
        Assert.Equal((null, "Draft", 0), Assignment(f.Task(), context));
        Delete(f, created);
        Assert.Equal((null, null, null), Assignment(f.Task(), context));
        Assert.True(await f.Sync.TrySync());
        AssertStoredAssignmentCleared(f, context);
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

    private static void Assign(EditFixture f, TaskDisplayModel task, bool context)
    {
        if (context) task.ContextName = "Draft";
        else task.ProjectName = "Draft";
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

    private static void AssertStoredAssignmentCleared(EditFixture f, bool context)
    {
        var stored = f.Account.Tasks.Single(task => task.Id == 1);
        Assert.Null(context ? stored.ContextId : stored.ProjectId);
        Assert.Null(context ? stored.ContextName : stored.ProjectName);
        Assert.Null(context ? stored.ContextIndex : stored.ProjectIndex);
    }
}
