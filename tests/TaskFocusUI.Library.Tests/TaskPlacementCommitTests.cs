using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class TaskPlacementCommitTests
{
    [Theory]
    [InlineData(nameof(TaskDisplayModel.ProjectIndex))]
    [InlineData(nameof(TaskDisplayModel.ContextIndex))]
    [InlineData(nameof(TaskDisplayModel.TodayIndex))]
    public async Task DropKeepsItsRankWhenTheSameWriteAddsItsMembership(string rank)
    {
        using var fixture = new EditFixture();
        fixture.Account.Tasks[0].ProjectId = null;
        fixture.Account.Tasks[0].ContextId = null;
        fixture.Account.Tasks[0].Starred = false;
        fixture.Account.Tasks[0].DueDate = null;
        fixture.Account.Tasks[0].TodayIndex = null;
        await fixture.SignIn();
        var row = fixture.Task();
        using var membership = rank == nameof(TaskDisplayModel.TodayIndex)
            ? fixture.Data.CaptureTaskField(row, nameof(TaskDisplayModel.Starred), true)
            : fixture.Data.CaptureTaskAssignment(row, rank == nameof(TaskDisplayModel.ProjectIndex), 1);
        fixture.Data.AdmitEdit(membership);
        Assert.Equal(0, row[rank]);
        var batch = fixture.Data.CaptureTaskRanks(rank, [(row, 2)]);
        try { fixture.Data.AdmitTaskRanks(batch); }
        finally { foreach (var edit in batch) edit?.Dispose(); }

        Assert.True(await fixture.Sync.TrySync());
        var stored = fixture.Account.Tasks.Single(task => task.Id == 1);
        Assert.Equal(2, typeof(TaskModel).GetProperty(rank)!.GetValue(stored));
        Assert.Equal(2, fixture.Task()[rank]);
    }
}
