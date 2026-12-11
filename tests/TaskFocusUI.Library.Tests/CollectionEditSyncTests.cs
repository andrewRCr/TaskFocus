using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class CollectionEditSyncTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LocalNameAndRankSurviveLookupOfRemoteChanges(bool context, bool moveFirst)
    {
        using var f = new EditFixture();
        SeedSecond(f);
        await f.SignIn();
        var row = f.Collection(context);
        if (moveFirst) f.Move(row, 2);
        else f.Save(row, "Mine");

        var future = DateTimeOffset.Now.AddDays(1);
        if (context)
        {
            var stored = f.Account.Contexts[0];
            stored.ContextName = "Remote";
            stored.OrderIndex = 5;
            stored.ClientLastUpdated = stored.ServerLastUpdated = future;
        }
        else
        {
            var stored = f.Account.Projects[0];
            stored.ProjectName = "Remote";
            stored.OrderIndex = 5;
            stored.ClientLastUpdated = stored.ServerLastUpdated = future;
        }

        var puts = Record(f);
        using var held = f.Api.Hold(context ? "context" : "project", context ? "GetContextById" : "GetProjectById");
        var sync = f.Sync.TrySync();
        await held.Arrived;
        if (moveFirst) f.Save(row, "Mine");
        else f.Move(row, 2);
        f.Save(f.Collection(context, 2), "Other row");
        held.Release();
        Assert.True(await sync);
        Assert.Contains((1, "Mine", 2), puts);
        Assert.True(await f.Sync.TrySync());
        Assert.Equal("Mine", f.StoredCollectionName(context));
        Assert.Equal(2, f.Collection(context).OrderIndex);
        Assert.Equal("Other row", Name(f.Collection(context, 2)));
        f.AssertPending();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewerRenameSurvivesAcknowledgementAfterStayAndQuietPull(bool context)
    {
        using var f = new EditFixture();
        await f.SignIn();
        var kind = context ? "context" : "project";
        var puts = Record(f);
        f.Save(f.Collection(context), "First edit");
        f.Wire.LoseNextPut = $"/api/{kind}/put";
        Assert.False(await f.Sync.TrySync());
        f.AssertPending((EditFixture.NameField(context), "First edit"));
        Assert.Equal("First edit", f.StoredCollectionName(context));

        using var held = f.Api.Hold(kind, "Put");
        var choice = new TaskCompletionSource<bool>();
        var leaving = f.Sync.SaveBeforeLeavingAsync(() => choice.Task, false, Task.CompletedTask);
        await held.Arrived;
        var draining = f.State.GetSession().ActiveSync!;
        choice.SetResult(false);
        Assert.False(await leaving);
        f.Save(f.Collection(context), "After staying");
        held.Release();
        Assert.True(await draining);
        Assert.Equal("After staying", Name(f.Collection(context)));
        Assert.True(await f.Sync.TrySync());
        Assert.Equal("After staying", f.StoredCollectionName(context));
        Assert.Equal(new[] { (1, "First edit", 0), (1, "First edit", 0), (1, "After staying", 0) }, puts);
        f.AssertPending();
        Assert.True(await f.Sync.TrySync());
        Assert.Equal(3, puts.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PullKeepsAcceptedRenameWhileNextDropIsRecorded(bool context)
    {
        using var f = new EditFixture();
        var stamp = DateTimeOffset.Now.AddMinutes(1);
        if (context) f.Account.Contexts[0].ServerLastUpdated = stamp;
        else f.Account.Projects[0].ServerLastUpdated = stamp;
        await f.SignIn();
        var kind = context ? "context" : "project";
        using var held = f.Api.Hold(kind, $"GetAll{kind}sForUser");
        var sync = f.Sync.TrySync();
        await held.Arrived;
        f.Save(f.Collection(context), "Keep");
        held.Release();
        Assert.True(await sync);
        Assert.Equal("Keep", Name(f.Collection(context)));
        f.AssertPending((EditFixture.NameField(context), "Keep"));
        f.Move(f.Collection(context), 1);

        var puts = Record(f);
        Assert.True(await f.Sync.TrySync());
        Assert.Equal(new[] { (1, "Keep", 1) }, puts);
        f.AssertPending();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapturedCollectionTargetsCanSaveOrderAfterPullReplacesRows(bool context)
    {
        using var f = new EditFixture();
        SeedSecond(f);
        await f.SignIn();
        var first = f.Collection(context);
        var second = f.Collection(context, 2);
        var firstTarget = f.Data.CaptureCollectionTarget(first);
        var secondTarget = f.Data.CaptureCollectionTarget(second);

        f.DispatchSyncManually();
        f.Data.AddTask(new() { TaskName = "Task to sync during drag" });
        var kind = context ? "context" : "project";
        using var held = f.Api.Hold(kind, $"GetAll{kind}sForUser");
        var sync = f.Sync.TrySync();
        await held.Arrived;
        held.Release();
        Assert.True(await sync);
        Assert.NotSame(first, f.Collection(context));
        Assert.NotSame(second, f.Collection(context, 2));

        var puts = Record(f);
        f.Data.SaveCollectionOrder([(secondTarget()!, 0), (firstTarget()!, 1)]);
        Assert.Equal(1, f.Collection(context).OrderIndex);
        Assert.Equal(0, f.Collection(context, 2).OrderIndex);
        Assert.True(await f.Sync.TrySync());
        Assert.Equal(new[] { (1, first.Name, 1), (2, second.Name, 0) }, puts.OrderBy(put => put.Item1));
        f.AssertPending();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RejectsLongNamesBeforePublishingOrQueueing(bool context, bool create)
    {
        using var f = new EditFixture();
        await f.SignIn();
        f.DispatchSyncManually();
        int limit = context ? 50 : 128;
        string name = "   " + new string('X', limit);
        string tooLong = name + "Y   ";
        if (create)
        {
            object? Add(string value) => context ? f.Data.AddContext(new() { ContextName = value })
                : f.Data.AddProject(new() { ProjectName = value });
            Assert.Null(Add(tooLong));
            Assert.NotNull(Add(name + "   "));
        }
        else
        {
            f.Save(f.Collection(context), tooLong);
            Assert.Equal(f.StoredCollectionName(context), Name(f.Collection(context)));
            f.AssertPending();
            f.Save(f.Collection(context), name + "   ");
            Assert.Equal(name.Trim(), Name(f.Collection(context)));
            f.AssertPending((EditFixture.NameField(context), name.Trim()));
        }
    }

    private static List<(int, string, int)> Record(EditFixture f)
    {
        var puts = new List<(int, string, int)>();
        f.Api.RecordPut = body =>
        {
            if (body is ProjectModel project)
                puts.Add((project.Id!.Value, project.ProjectName, project.OrderIndex!.Value));
            if (body is ContextModel context)
                puts.Add((context.Id!.Value, context.ContextName, context.OrderIndex!.Value));
        };
        return puts;
    }

    private static void SeedSecond(EditFixture f)
    {
        f.Account.Projects.Add(new() { Id = 2, UserId = "first", ProjectName = "Second", OrderIndex = 1 });
        f.Account.Contexts.Add(new() { Id = 2, UserId = "first", ContextName = "Second", OrderIndex = 1 });
    }

    private static string Name(ICollectionDisplayModel row) => row is ProjectDisplayModel project
        ? project.ProjectName : ((ContextDisplayModel)row).ContextName;
}
