using static TaskFocusDesktop.Tests.DragFixture;

namespace TaskFocusDesktop.Tests;

public sealed class TaskDropCommitTests
{
    [Theory]
    [InlineData(ListKind.Inbox)]
    [InlineData(ListKind.Today)]
    [InlineData(ListKind.ProjectTasks)]
    [InlineData(ListKind.ContextTasks)]
    public Task ReturningADropAfterStayingSurvivesTheRetryReply(ListKind kind) => WpfThread.Run(async () =>
    {
        using var fixture = new DragFixture(kind, 0, 1, 2);
        await fixture.Sync();
        var list = await fixture.Open();
        list.Drop(list.Hover(0, 1));
        await fixture.LoseFirstPut();

        using var held = fixture.HoldPut();
        var choice = new TaskCompletionSource<bool>();
        var leaving = fixture.FinalSave(() => choice.Task, Task.CompletedTask);
        await held.Arrived;
        var draining = fixture.ActiveSync;
        choice.SetResult(false);
        Assert.False(await leaving);

        list.Drop(list.Hover(1, 0));
        AssertShown(list, 1, 2, 3);
        held.Release();
        Assert.True(await draining);
        await fixture.Sync();
        fixture.AssertStored((1, 0), (2, 1), (3, 2));
        AssertShown(await fixture.Reopen(), 1, 2, 3);
    });
}
