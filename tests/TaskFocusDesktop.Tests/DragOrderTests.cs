using TaskFocusUI.Library.Models;
using static TaskFocusDesktop.Tests.DragFixture;

namespace TaskFocusDesktop.Tests;

public sealed class DragOrderTests
{
    public static TheoryData<ListKind, int, int, bool> Moves()
    {
        var data = new TheoryData<ListKind, int, int, bool>();
        foreach (var kind in Enum.GetValues<ListKind>())
        {
            data.Add(kind, 0, 1, false);
            data.Add(kind, 2, 0, false);
            data.Add(kind, 0, 2, false);
            data.Add(kind, 0, 1, true);
        }
        return data;
    }

    public static TheoryData<ListKind, bool> EveryListWithBothValues()
    {
        var data = new TheoryData<ListKind, bool>();
        foreach (var kind in Enum.GetValues<ListKind>())
        {
            data.Add(kind, false);
            data.Add(kind, true);
        }
        return data;
    }

    [Theory]
    [InlineData(ListKind.Projects)]
    [InlineData(ListKind.Contexts)]
    public Task ReturnDropAfterLostReplyStoresOriginalOrder(ListKind kind) => WpfThread.Run(async () =>
    {
        using var f = new DragFixture(kind, 0, 1, 2);
        await f.Sync();
        var list = await f.Open();
        list.Drop(list.Hover(0, 1));
        await f.LoseFirstPut();
        list.Drop(list.Hover(1, 0));
        AssertShown(list, 1, 2, 3);

        Assert.True(await f.FinalSave(() => Task.FromResult(false)));
        f.AssertStored((1, 0), (2, 1), (3, 2));
    });

    [Theory]
    [InlineData(ListKind.Projects)]
    [InlineData(ListKind.Contexts)]
    public Task RenameDialogKeepsSaveMadeAfterChoosingStay(ListKind kind) => WpfThread.Run(async () =>
    {
        using var f = new DragFixture(kind, 0, 1, 2);
        await f.Sync();
        var list = await f.Open();
        Assert.Equal("First edit", f.Rename(1, "First edit"));
        await f.LoseFirstPut();

        using var held = f.HoldPut();
        var choice = new TaskCompletionSource<bool>();
        var leaving = f.FinalSave(() => choice.Task, Task.CompletedTask);
        await held.Arrived;
        var draining = f.ActiveSync;
        choice.SetResult(false);
        Assert.False(await leaving);
        Assert.Equal("After staying", f.Rename(1, "After staying"));
        held.Release();
        Assert.True(await draining);
        Assert.Equal("After staying", Name(list.Rows.Single(row => row.Id == 1)));
        await f.Sync();
        Assert.Equal("After staying", Name((await f.Reopen()).Rows.Single(row => row.Id == 1)));
    });

    [Theory]
    [MemberData(nameof(Moves))]
    public Task DropSavesOnlyChangedPositions(ListKind kind, int source, int target, bool sparse) => WpfThread.Run(async () =>
    {
        int[] startingIndices = sparse ? [0, 4, 7] : [0, 1, 2];
        using var f = new DragFixture(kind, startingIndices);
        await f.Sync();
        var list = await f.Open();
        AssertShown(list, 1, 2, 3);
        var order = new List<int> { 1, 2, 3 };
        order.RemoveAt(source);
        order.Insert(target, source + 1);

        var row = list.Hover(source, target);
        AssertShown(list, order.ToArray());
        list.Drop(row);
        AssertShown(list, order.ToArray());
        var positions = order.Select((id, index) => (Id: id, Index: index)).ToArray();
        var changed = positions.Where(position => startingIndices[position.Id - 1] != position.Index).ToArray();
        Assert.Equal(changed.Select(position => ((int?)position.Id, 1L)), f.QueuedWrites());
        await f.Sync();
        f.AssertPuts(changed);
        f.AssertStored(positions);
        AssertShown(await f.Reopen(), order.ToArray());
    });

    [Theory]
    [MemberData(nameof(EveryListWithBothValues))]
    public Task SameSlotSendsNothingAndReleasesTheDrag(ListKind kind, bool tied) => WpfThread.Run(async () =>
    {
        using var f = new DragFixture(kind, 0, tied ? 0 : 4, 7);
        await f.Sync();
        var list = await f.Open();

        var source = list.Hover(0, 1);
        list.Hover(1, 0);
        list.Drop(source);
        AssertShown(list, 1, 2, 3);
        await f.Sync();
        f.AssertPuts();

        f.RenameOnServer();
        await f.Sync();
        Assert.DoesNotContain(source, list.Rows);
        f.AssertStored((1, 0), (2, tied ? 0 : 4), (3, 7));

        list.Drop(list.Hover(0, 1));
        AssertShown(list, 2, 1, 3);
        await f.Sync();
        if (tied) f.AssertPuts((1, 1), (3, 2));
        else f.AssertPuts((2, 0), (1, 1), (3, 2));
        f.AssertStored((2, 0), (1, 1), (3, 2));
        AssertShown(await f.Reopen(), 2, 1, 3);
    });

    [Theory]
    [MemberData(nameof(EveryListWithBothValues))]
    public Task EndingWithoutARowDropRestoresOrder(ListKind kind, bool reportedMove) => WpfThread.Run(async () =>
    {
        using var f = new DragFixture(kind, 0, 4, 7);
        await f.Sync();
        var list = await f.Open();

        list.EndWithoutRowDrop(() =>
        {
            list.Hover(0, 1);
            AssertShown(list, 2, 1, 3);
        }, reportedMove);
        Assert.False(list.IsDragging);
        AssertShown(list, 1, 2, 3);
        Assert.Empty(f.QueuedWrites());
        await f.Sync();
        Assert.Empty(f.Writes);

        list.Drop(list.Hover(2, 2));
        AssertShown(list, 1, 2, 3);
        await f.Sync();
        Assert.Empty(f.Writes);
        f.AssertStored((1, 0), (2, 4), (3, 7));

        list.Drop(list.Hover(2, 0));
        AssertShown(list, 3, 1, 2);
        await f.Sync();
        f.AssertPuts((3, 0), (1, 1), (2, 2));
        f.AssertStored((3, 0), (1, 1), (2, 2));
        AssertShown(await f.Reopen(), 3, 1, 2);
    });

    [Theory]
    [MemberData(nameof(EveryListWithBothValues))]
    public Task ReturningDragRestoresStoredOrder(ListKind kind, bool firstReplyHeld) => WpfThread.Run(async () =>
    {
        using var f = new DragFixture(kind, 0, 1, 2);
        await f.Sync();
        var list = await f.Open();
        list.Drop(list.Hover(0, 1));
        AssertShown(list, 2, 1, 3);
        Assert.Equal(new[] { ((int?)2, 1L), ((int?)1, 1L) }, f.QueuedWrites());

        if (firstReplyHeld)
        {
            using var held = f.HoldPut();
            var firstSync = f.Sync();
            await held.Arrived;
            f.AssertPuts((2, 0));
            list.Drop(list.Hover(1, 0));
            AssertShown(list, 1, 2, 3);
            held.Release();
            await firstSync;
            await f.Sync();
            // the second drop can replace the queued first-drop PUT that hasn't been sent
            f.AssertPuts((2, 0), (1, 0), (2, 1));
        }
        else
        {
            await f.Sync();
            f.AssertPuts((2, 0), (1, 1));
            list.Drop(list.Hover(1, 0));
            AssertShown(list, 1, 2, 3);
            await f.Sync();
            f.AssertPuts((2, 0), (1, 1), (1, 0), (2, 1));
        }

        f.AssertStored((1, 0), (2, 1), (3, 2));
        AssertShown(await f.Reopen(), 1, 2, 3);
    });

    [Theory]
    [MemberData(nameof(EveryListWithBothValues))]
    public Task DropAfterReplacementDoesNotSave(ListKind kind, bool sparse) => WpfThread.Run(async () =>
    {
        int second = sparse ? 4 : 1;
        int third = sparse ? 7 : 2;
        using var f = new DragFixture(kind, 0, second, third);
        await f.Sync();
        var list = await f.Open();
        var row = list.Hover(0, 1);
        AssertShown(list, 2, 1, 3);
        f.RenameOnServer();
        await f.Sync();
        Assert.DoesNotContain(row, list.Rows);
        list.Drop(row);
        AssertShown(list, 1, 2, 3);
        await f.Sync();
        Assert.Empty(f.Writes);
        f.AssertStored((1, 0), (2, second), (3, third));
        AssertShown(await f.Reopen(), 1, 2, 3);
    });

    [Theory]
    [InlineData(ListKind.ProjectTasks, ListKind.Projects)]
    [InlineData(ListKind.ContextTasks, ListKind.Contexts)]
    public Task SidebarDragDoesNotEnableOtherTaskWrites(ListKind tasks, ListKind sidebar) => WpfThread.Run(async () =>
    {
        using var f = new DragFixture(tasks, 0, 1, 2);
        await f.Sync();
        var side = await f.Open(sidebar);
        var list = await f.Open();
        side.Drop(side.Hover(2, 0));
        await f.Sync();
        f.Puts.Clear();

        list.Drop(list.Hover(0, 1));
        AssertShown(list, 2, 1, 3);
        Assert.Equal(new[] { ((int?)2, 1L), ((int?)1, 1L) }, f.QueuedWrites());
        await f.Sync();
        f.AssertPuts((2, 0), (1, 1));
        f.AssertStored((1, 1), (2, 0), (3, 2));

        // a later notification from a shared row must not borrow the completed drag's permission
        ((TaskDisplayModel)side.Model.LocalTasks!.Single(row => row.Id == 3))[list.Model.OrderingIndex!] = 8;
        await f.Sync();
        f.AssertPuts((2, 0), (1, 1));
        f.AssertStored((1, 1), (2, 0), (3, 2));
        AssertShown(await f.Reopen(), 2, 1, 3);
    });

    [Theory]
    [InlineData(ListKind.Projects)]
    [InlineData(ListKind.Contexts)]
    public Task SidebarDragQueuesEachRowOnlyOnceWithARetainedSidebar(ListKind kind) => WpfThread.Run(async () =>
    {
        using var f = new DragFixture(kind, 0, 1, 2);
        await f.Sync();
        var previous = await f.Open();
        var tail = previous.Hover(2, 0);
        previous.Drop(tail);
        await f.Sync();
        var current = await f.Reopen();
        f.AddCollection();
        await f.Sync();
        f.Puts.Clear();

        Assert.Equal(current.Rows, previous.Rows);
        var before = current.Rows.Select(row => (Id: row.Id!.Value, ((ICollectionDisplayModel)row).OrderIndex)).ToArray();
        var order = before.Select(row => row.Id).ToArray();
        (order[0], order[1]) = (order[1], order[0]);
        var positions = order.Select((id, index) => (Id: id, Index: index)).ToArray();
        var changed = positions.Where(position => before.Single(row => row.Id == position.Id).OrderIndex != position.Index).ToArray();

        current.Drop(current.Hover(0, 1));
        AssertShown(current, order);
        Assert.Equal(changed.Select(put => ((int?)put.Id, 1L)), f.QueuedWrites());
        await f.Sync();
        f.AssertPuts(changed);
        f.AssertStored(positions);
        AssertShown(await f.Reopen(), order);
    });

    [Theory]
    [InlineData(ListKind.Projects, false)]
    [InlineData(ListKind.Projects, true)]
    [InlineData(ListKind.Contexts, false)]
    [InlineData(ListKind.Contexts, true)]
    public Task LocalDeleteStoresShiftsBeforeAddingAnotherRow(ListKind kind, bool earlierDrag) => WpfThread.Run(async () =>
    {
        using var f = new DragFixture(kind, 0, 1, 2, 3, 4);
        await f.Sync();
        var list = await f.Open();
        if (earlierDrag)
        {
            list.Drop(list.Hover(0, 1));
            await f.Sync();
            f.Puts.Clear();
        }

        await f.DeleteLocally(3);
        int[] remaining = earlierDrag ? [2, 1, 4, 5] : [1, 2, 4, 5];
        AssertShown(list, remaining);
        Assert.Equal(new int?[] { 0, 1, 2, 3 }, list.Rows.Cast<ICollectionDisplayModel>().Select(row => row.OrderIndex));
        Assert.Equal(new[] { ((int?)4, 1L), ((int?)5, 1L) },
            f.QueuedWrites().Where(row => row.Id != 3));
        await f.Sync();
        f.AssertPuts((4, 2), (5, 3));

        f.AddCollection();
        await f.Sync();
        f.AssertPuts((4, 2), (5, 3));
        var reopened = await f.Reopen();
        int newId = reopened.Rows.Single(row => row.Id > 5).Id!.Value;
        int[] order = [..remaining, newId];
        AssertShown(reopened, order);
        f.AssertStored(order.Select((id, index) => (id, index)).ToArray());
    });

    [Theory]
    [InlineData(ListKind.Projects, false)]
    [InlineData(ListKind.Projects, true)]
    [InlineData(ListKind.Contexts, false)]
    [InlineData(ListKind.Contexts, true)]
    public Task DeletingWithSidebarInactiveSavesEachShift(ListKind kind, bool earlierDrag) => WpfThread.Run(async () =>
    {
        using var f = new DragFixture(kind, 0, 1, 2, 3, 4);
        await f.Sync();
        var list = await f.Open();
        if (earlierDrag)
        {
            list.Drop(list.Hover(0, 1));
            await f.Sync();
            f.Puts.Clear();
        }

        await f.Navigate(ListKind.Inbox);
        await f.DeleteLocally(3);
        Assert.Equal(new[] { ((int?)4, 1L), ((int?)5, 1L) },
            f.QueuedWrites().Where(row => row.Id != 3));
        await f.Sync();
        f.AssertPuts((4, 2), (5, 3));
        f.AssertStored((1, earlierDrag ? 1 : 0), (2, earlierDrag ? 0 : 1), (4, 2), (5, 3));
        AssertShown(await f.Reopen(), earlierDrag ? [2, 1, 4, 5] : [1, 2, 4, 5]);
    });

    [Theory]
    [InlineData(ListKind.Projects)]
    [InlineData(ListKind.Contexts)]
    public Task TwoDeletesSaveOnlyTheIndexThatShifted(ListKind kind) => WpfThread.Run(async () =>
    {
        using var f = new DragFixture(kind, 0, 1, 2, 3);
        f.ClearSidebarIndexOnServer(1);
        await f.Sync();
        await f.Open();
        await f.Navigate(ListKind.Inbox);

        await f.DeleteLocally(1);
        Assert.DoesNotContain(f.QueuedWrites(), row => row.Id != 1);
        await f.DeleteLocally(3);
        Assert.Equal(new[] { ((int?)4, 1L) },
            f.QueuedWrites().Where(row => row.Id != 1 && row.Id != 3));
        await f.Sync();
        f.AssertPuts((4, 2));
        f.AssertStored((2, 1), (4, 2));
        AssertShown(await f.Reopen(), 2, 4);
    });

    [Theory]
    [InlineData(ListKind.Projects)]
    [InlineData(ListKind.Contexts)]
    public Task RemoteDeleteKeepsTheServersPositionsWithoutSendingWrites(ListKind kind) => WpfThread.Run(async () =>
    {
        using var f = new DragFixture(kind, 0, 1, 2, 3);
        await f.Sync();
        var list = await f.Open();
        f.DeleteOnServer(3);
        await f.Sync();
        AssertShown(list, 1, 2, 4);
        Assert.Equal(3, ((ICollectionDisplayModel)list.Rows[2]).OrderIndex);
        await f.Sync();
        Assert.Empty(f.Writes);
        f.AssertStored((1, 0), (2, 1), (4, 3));
        AssertShown(await f.Reopen(), 1, 2, 4);
    });
}
