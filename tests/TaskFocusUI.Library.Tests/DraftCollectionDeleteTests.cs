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
        if (put != null)
        {
            pull.Release();
            Assert.True(await sync);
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
        Assert.True(await f.Sync.TrySync());

        Assert.Equal(other, after[0]);
        Assert.Equal((null, null, null), (after[1].Id, after[1].Name, after[1].Index));
        Assert.Equal(unassigned, after[2]);
        Assert.Equal(otherWrites, queued.Where(row => row.Id == 1));
        Assert.DoesNotContain(queued, row => row.Id == 3);
        Assert.Equal(new int?[] { 1, 2 }, puts.Select(task => task.Id));
        Assert.Null(context ? puts[1].ContextId : puts[1].ProjectId);
    }
}
