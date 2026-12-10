using TaskFocusUI.Library.Data.State;

namespace TaskFocusUI.Library.Tests;

public sealed class ScalarEditLifetimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteAcknowledgesARenameRestoredAfterARejectedSave(bool context)
    {
        using var f = new EditFixture();
        f.Account.Projects.Add(new() { Id = 2, ProjectName = "Occupied", OrderIndex = 1, UserId = "first" });
        f.Account.Contexts.Add(new() { Id = 2, ContextName = "Occupied", OrderIndex = 1, UserId = "first" });
        await f.SignIn();
        var row = f.Collection(context);
        var field = EditFixture.NameField(context);
        f.Save(row, "Mine");
        var revision = f.Revision;
        f.Save(row, "Occupied");
        f.Save(row, "Mine");
        f.AssertPending((field, "Mine"));
        Assert.Equal(revision, f.Revision);

        row.OrderIndex = 1;
        f.Copy(row);
        Assert.True(await f.Sync.TrySync());

        Assert.Equal("Mine", f.StoredCollectionName(context));
        Assert.Single(f.Api.Writes);
        Assert.Equal(revision, f.Revision);
        f.AssertPending();
    }

    [Fact]
    public async Task AWriteAcknowledgesTheSavedDelayUsedAlongsideAValidSettingsEdit()
    {
        using var f = new EditFixture();
        await f.SignIn();
        var settings = f.Data.GetDataStateUserSettings()!;
        f.Admit(f.Change(settings, () => settings.CleanUpDelayDays = 21));
        f.Data.UpdateSettingsData(settings);
        f.Admit(f.Change(settings, () => settings.CleanUpDelayDays = 0));
        f.Data.UpdateSettingsData(settings);
        f.Admit(f.Change(settings, () => settings.DeleteDelayDays = 80));
        f.Data.UpdateSettingsData(settings);
        f.AssertPending((nameof(settings.CleanUpDelayDays), 21), (nameof(settings.DeleteDelayDays), 80));

        Assert.True(await f.Sync.TrySync());

        Assert.Equal(21, f.Account.Settings.CleanUpDelayDays);
        Assert.Equal(80, f.Account.Settings.DeleteDelayDays);
        Assert.Null(f.State.GetChangedSettingsData());
        f.AssertPending();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriteAcknowledgesADelayReenteredAfterInvalidInput(bool cleanup)
    {
        using var f = new EditFixture();
        await f.SignIn();
        var settings = f.Data.GetDataStateUserSettings()!;
        void Edit(int value)
        {
            using var edit = f.Change(settings, () =>
            {
                if (cleanup) settings.CleanUpDelayDays = value;
                else settings.DeleteDelayDays = value;
            });
            f.Admit(edit);
            f.Data.UpdateSettingsData(settings);
        }

        Edit(21);
        var revision = f.Revision;
        Edit(0);
        Assert.Equal(revision, f.Revision);
        Edit(21);
        Assert.True(f.Revision > revision);
        f.AssertPending((cleanup ? nameof(settings.CleanUpDelayDays) : nameof(settings.DeleteDelayDays), 21));

        Assert.True(await f.Sync.TrySync());

        var stored = f.Account.Settings;
        Assert.Equal(21, cleanup ? stored.CleanUpDelayDays : stored.DeleteDelayDays);
        Assert.Null(f.State.GetChangedSettingsData());
        Assert.Single(f.Api.Writes);
        f.AssertPending();
    }

    [Theory]
    [InlineData("task")]
    [InlineData("project")]
    [InlineData("context")]
    public async Task RefreshingARemovedRowEndsItsFieldRecords(string kind)
    {
        using var f = new EditFixture();
        await f.SignIn();
        const string name = "New name";
        if (kind == "task")
        {
            var row = f.Task();
            f.Admit(f.Change(row, () => row.TaskName = name));
            f.Data.UpdateTaskData(row);
            f.AssertPending((nameof(row.TaskName), name));
            f.Account.Tasks.RemoveAll(r => r.Id == row.Id);
            await f.Data.FetchRemoteTaskData();
            Assert.DoesNotContain(f.State.GetTasks()!, r => r.Id == row.Id);
            Assert.DoesNotContain(f.Data.GetDataStateTasks()!, r => r.Id == row.Id);
        }
        else
        {
            bool context = kind == "context";
            var row = f.Collection(context);
            f.Save(row, name);
            f.AssertPending((EditFixture.NameField(context), name));
            if (context)
            {
                f.Account.Contexts.RemoveAll(r => r.Id == row.Id);
                await f.Data.FetchRemoteContextData();
                Assert.Empty(f.State.GetContexts()!);
                Assert.Empty(f.Data.GetDataStateContexts()!);
            }
            else
            {
                f.Account.Projects.RemoveAll(r => r.Id == row.Id);
                await f.Data.FetchRemoteProjectData();
                Assert.Empty(f.State.GetProjects()!);
                Assert.Empty(f.Data.GetDataStateProjects()!);
            }
        }
        f.AssertPending();
    }
}
