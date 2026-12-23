using System.ComponentModel;
using System.Net.Http.Headers;
using System.Reflection;
using TaskFocusUI.Library.Data.Services;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class ScalarEditTests
{
    [Fact]
    public async Task AStaleWorkingRowRecordsOnlyTheEditedField()
    {
        using var f = new EditFixture();
        await f.SignIn();
        var task = f.Task();
        f.State.GetTasks()!.Single(t => t.Id == task.Id).CleanedUp = true;
        var stored = f.Account.Tasks.Single(t => t.Id == task.Id);
        stored.CleanedUp = true;
        TaskModel? sent = null;
        f.Api.RecordPut = body => sent = Assert.IsType<TaskModel>(body);

        using var rename = f.Data.CaptureTaskField(task, nameof(task.TaskName), "Mine");
        f.Admit(rename);

        f.AssertPending((nameof(task.TaskName), "Mine"));
        Assert.Equal(("Mine", true, 0), (task.TaskName, task.CleanedUp, task.InboxIndex));
        Assert.True(await f.Sync.TrySync());
        Assert.NotNull(sent);
        Assert.Equal(("Mine", true, 0), (sent.TaskName, sent.CleanedUp, sent.InboxIndex));
        Assert.Equal(("Mine", true, 0),
            (f.Account.Tasks.Single(t => t.Id == task.Id).TaskName, f.Task().CleanedUp, f.Task().InboxIndex));
        f.AssertPending();
    }

    [Fact]
    public async Task DisjointCallbacksCanFinishOutOfOrderAndAnEarlierValueCanBeRestored()
    {
        using var f = new EditFixture();
        await f.SignIn();
        var task = f.Task();
        var oldName = task.TaskName;
        using var rename = f.Data.CaptureTaskField(task, nameof(task.TaskName), "Mine");
        using var star = f.Data.CaptureTaskField(task, nameof(task.Starred), true);
        f.Admit(star);
        f.Admit(rename);
        f.AssertPending((nameof(task.TaskName), "Mine"), (nameof(task.Starred), true), (nameof(task.TodayIndex), 0));

        using var restore = f.Data.CaptureTaskField(task, nameof(task.TaskName), oldName);
        f.Admit(restore);
        f.Admit(rename);
        f.AssertPending((nameof(task.TaskName), oldName), (nameof(task.Starred), true), (nameof(task.TodayIndex), 0));
        Assert.True(await f.Sync.TrySync());
        var revision = f.Revision;
        f.Admit(restore);
        f.AssertPending();
        Assert.Equal(revision, f.Revision);
        var stored = f.Account.Tasks.Single(t => t.Id == task.Id);
        Assert.Equal((oldName, true, 0), (stored.TaskName, stored.Starred, stored.TodayIndex));
    }

    [Fact]
    public async Task InvalidDelayDoesNotPreventAValidSettingFromBeingRecorded()
    {
        using var f = new EditFixture();
        await f.SignIn();
        var settings = f.Data.GetDataStateUserSettings()!;
        var invalid = f.Change(settings, () => settings.CleanUpDelayDays = 0);
        var valid = f.Change(settings, () => settings.DeleteDelayDays = 90);
        f.Admit(valid);
        f.Admit(invalid);
        f.Data.UpdateSettingsData(settings);

        f.AssertPending((nameof(settings.DeleteDelayDays), 90));
        Assert.Equal(7, f.State.GetChangedSettingsData()!.CleanUpDelayDays);
        Assert.True(await f.Sync.TrySync());
        f.AssertPending();
        Assert.Equal(90, f.Account.Settings.DeleteDelayDays);
    }

    [Fact]
    public async Task ATaskDueDateCanBeSetAndCleared()
    {
        using var f = new EditFixture();
        await f.SignIn();
        var task = f.Task();
        var date = DateTime.Today.AddDays(4);
        f.Admit(f.Change(task, () => task.DueDate = date));
        f.Data.UpdateTaskData(task);
        f.AssertPending((nameof(task.DueDate), date));
        Assert.True(await f.Sync.TrySync());
        f.AssertPending();
        Assert.Equal(date, f.Account.Tasks.Single(row => row.Id == task.Id).DueDate);

        task = f.Task();
        f.Admit(f.Change(task, () => task.DueDate = null));
        f.Data.UpdateTaskData(task);
        f.AssertPending((nameof(task.DueDate), null));
        Assert.True(await f.Sync.TrySync());
        f.AssertPending();
        Assert.Null(f.Account.Tasks.Single(row => row.Id == task.Id).DueDate);
    }

    [Fact]
    public async Task AnUnchangedSetterKeepsTheRevisionOfTheOriginalEdit()
    {
        using var f = new EditFixture();
        await f.SignIn();
        var user = f.Data.GetDataStateCurrentUser()!;
        f.Admit(f.Change(user, () => user.LastName = "Surname"));
        f.Data.UpdateUserNameData(user);
        f.AssertPending((nameof(user.LastName), "Surname"));
        var revision = f.Revision;
        f.Admit(f.Change(user, () => user.LastName = "Surname"));
        Assert.Equal(revision, f.Revision);

        Assert.True(await f.Sync.TrySync());
        f.AssertPending();
        Assert.Equal("Surname", f.Account.User.LastName);
    }

    [Fact]
    public async Task ACallbackCapturedBeforeRefreshSurvivesButAReplacedRowCannotCaptureAnother()
    {
        using var f = new EditFixture();
        await f.SignIn();
        var before = f.Task();
        var rename = f.Change(before, () => before.TaskName = "Before refresh");
        await f.Data.FetchRemoteTaskData();
        Assert.NotSame(before, f.Task());
        f.Admit(f.Change(before, () => before.Starred = true));
        f.Admit(rename);

        f.AssertPending((nameof(before.TaskName), "Before refresh"));
    }

    [Fact]
    public async Task ProgrammaticPickerRefreshAndEditsOnARemovedRowCreateNoRecords()
    {
        using var f = new EditFixture();
        await f.SignIn();
        var task = f.Task();
        f.Admit(f.Change(task, () => task.ProjectName = f.Account.Projects.Single().ProjectName));
        f.Admit(f.Change(task, () => task.ContextName = null));
        var rename = f.Change(task, () => task.TaskName = "Removed");
        f.Data.DeleteTask(task);
        f.Admit(rename);

        f.AssertPending();
        Assert.DoesNotContain(f.Data.GetDataStateTasks()!, row => row.Id == task.Id);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "   ")]
    [InlineData(true, "")]
    [InlineData(true, "   ")]
    public async Task ATaskRenamedToNothingKeepsItsName(bool draft, string blank)
    {
        using var f = new EditFixture();
        await f.SignIn();
        if (draft) f.Data.AddTask(new() { TaskName = "Draft" });
        var task = f.Data.GetDataStateTasks()!.Single(row => draft ? row.Id == null : row.Id == 1);
        var name = task.TaskName;
        var before = f.QueuedWrites(ESyncableDataType.Task).ToArray();

        using (var edit = f.Data.CaptureTaskField(task, nameof(task.TaskName), blank)) f.Admit(edit);

        Assert.Equal(name, task.TaskName);
        f.AssertPending();
        Assert.Equal(before, f.QueuedWrites(ESyncableDataType.Task));
        Assert.Equal(draft, f.Sync.SaveSnapshot.Pending);

        // the same rule holds for a row that already carries the text
        task.TaskName = blank;
        f.Data.UpdateTaskData(task);
        f.AssertPending();
        Assert.Equal(before, f.QueuedWrites(ESyncableDataType.Task));

        Assert.True(await f.Sync.TrySync());
        Assert.Contains(f.Account.Tasks, row => row.TaskName == name);
        Assert.DoesNotContain(f.Account.Tasks, row => string.IsNullOrWhiteSpace(row.TaskName));
        Assert.Contains(f.Data.GetDataStateTasks()!, row => row.TaskName == name);
        Assert.DoesNotContain(f.Data.GetDataStateTasks()!, row => string.IsNullOrWhiteSpace(row.TaskName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOlderNameThatArrivesLateDoesNotReplaceANewerOne(bool restored)
    {
        using var f = new EditFixture();
        await f.SignIn();
        var task = f.Task();
        var latest = restored ? task.TaskName! : "Newer";

        using var older = f.Data.CaptureTaskField(task, nameof(task.TaskName), "Older");
        using var newer = f.Data.CaptureTaskField(task, nameof(task.TaskName), latest);
        f.Admit(newer);
        f.Admit(older);

        Assert.Equal(latest, f.Task().TaskName);
        if (restored) f.AssertPending();
        else f.AssertPending((nameof(task.TaskName), latest));
        Assert.True(await f.Sync.TrySync());
        Assert.Equal(latest, f.Account.Tasks.Single(row => row.Id == 1).TaskName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANameThatDiffersOnlyByCaseOrSpacesIsTaken(bool context)
    {
        using var f = new EditFixture();
        f.Account.Projects.Add(new() { Id = 2, UserId = "first", ProjectName = "Home", OrderIndex = 1 });
        f.Account.Contexts.Add(new() { Id = 2, UserId = "first", ContextName = "Home", OrderIndex = 1 });
        await f.SignIn();

        Assert.Null(context ? f.Data.AddContext(new() { ContextName = " hOME " }) : f.Data.AddProject(new() { ProjectName = " hOME " }));
        Assert.EndsWith("name is already in use.", f.Data.SaveCollectionRename(f.Submit(f.Collection(context), " hOME ")));
        f.AssertPending();

        // its own name can change case
        Assert.Null(f.Data.SaveCollectionRename(f.Submit(f.Collection(context, 2), "HOME")));
        f.AssertPending((EditFixture.NameField(context), "HOME"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOccupiedNameCanBeRetriedWithTheSameWorkingText(bool context)
    {
        using var f = new EditFixture();
        f.Account.Projects.Add(new() { Id = 2, UserId = "first", ProjectName = "Taken", OrderIndex = 1 });
        f.Account.Contexts.Add(new() { Id = 2, UserId = "first", ContextName = "Taken", OrderIndex = 1 });
        await f.SignIn();

        var first = f.Collection(context);
        var other = f.Collection(context, 2);
        var field = EditFixture.NameField(context);
        f.Save(first, "Taken");
        f.AssertPending();
        Assert.Empty(f.State.GetChangedProjectData());
        Assert.Empty(f.State.GetChangedContextData());

        f.Save(other, "Freed");
        var retry = f.Save(first, "Taken");
        f.AssertPending((field, "Freed"), (field, "Taken"));
        var revision = f.Revision;
        f.Save(first, "Taken");
        f.Data.SaveCollectionRename(retry);
        Assert.Equal(revision, f.Revision);
        Assert.True(await f.Sync.TrySync());

        f.AssertPending();
        Assert.Equal("Taken", f.StoredCollectionName(context));
        Assert.Equal(2, f.Api.Writes.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARepeatedSaveDoesNotHideTheNameAlreadyCarriedByAWrite(bool context)
    {
        using var f = new EditFixture();
        await f.SignIn();
        var row = f.Collection(context);
        var field = EditFixture.NameField(context);
        f.Save(row, "Mine");
        var revision = f.Revision;
        f.AssertPending((field, "Mine"));

        var repeated = f.Submit(row, "Mine");
        f.Move(row, 1);
        Assert.True(await f.Sync.TrySync());

        Assert.Single(f.Api.Writes);
        Assert.Equal("Mine", f.StoredCollectionName(context));
        f.AssertPending();
        f.Data.SaveCollectionRename(repeated);

        f.AssertPending();
        Assert.Equal(revision + 1, f.Revision);
        Assert.Empty(f.State.GetChangedProjectData());
        Assert.Empty(f.State.GetChangedContextData());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANameWaitsForItsOwnCallbackBeforeSaving(bool admitBeforeReply)
    {
        using var f = new EditFixture();
        await f.SignIn();
        var task = f.Task();
        var original = task.TaskName;
        using var rename = f.Data.CaptureTaskField(task, nameof(task.TaskName), "Mine");
        using var star = f.Data.CaptureTaskField(task, nameof(task.Starred), true);
        f.Admit(star);
        var beforeRename = f.Revision;
        using var held = f.Api.Hold("task", "Put");
        var syncing = f.Sync.TrySync();
        await held.Arrived;
        var first = f.Account.Tasks.Single(t => t.Id == task.Id);
        Assert.Equal((original, true), (first.TaskName, first.Starred));
        if (admitBeforeReply)
        {
            f.Admit(rename);
            f.AssertPending((nameof(task.TaskName), "Mine"), (nameof(task.Starred), true), (nameof(task.TodayIndex), 0));
        }
        held.Release();
        Assert.True(await syncing);
        if (!admitBeforeReply) f.Admit(rename);

        Assert.Equal(beforeRename + 1, f.Revision);
        f.AssertPending((nameof(task.TaskName), "Mine"));
        Assert.Single(f.State.GetChangedTaskData());
        Assert.Equal("Mine", f.Task().TaskName);
        Assert.True(await f.Sync.TrySync());
        Assert.Equal(new[] { original, "Mine" }, f.Api.TaskPuts);
        Assert.Equal("Mine", f.Account.Tasks.Single(t => t.Id == task.Id).TaskName);
        Assert.Empty(f.State.GetChangedTaskData());
        f.AssertPending();
    }

    [Theory]
    [InlineData("mismatched value")]
    [InlineData("lost reply")]
    [InlineData("failed request")]
    [InlineData("later mutation")]
    public async Task AReplyCanOnlySettleTheSameMutationAndValue(string scenario)
    {
        using var f = new EditFixture();
        await f.SignIn();
        var task = f.Task();
        var renamed = f.Change(task, () => task.TaskName = "Mine");
        f.Admit(f.Change(task, () => task.Starred = true));
        f.Data.UpdateTaskData(task);
        if (scenario == "mismatched value") Assert.Single(f.State.GetChangedTaskData()).TaskName = "Different";
        f.Api.RejectTaskUpdates = scenario == "failed request";
        f.Api.RejectTaskUpdateReplies = scenario == "lost reply";

        if (scenario == "later mutation")
        {
            using var held = f.Api.Hold("task", "Put");
            var sync = f.Sync.TrySync();
            await held.Arrived;
            f.Admit(f.Change(task, () => task.TaskName = "Intermediate"));
            renamed = f.Change(task, () => task.TaskName = "Mine");
            f.Data.UpdateTaskData(task);
            held.Release();
            Assert.True(await sync);
        }
        else
        {
            Assert.Equal(scenario == "mismatched value", await f.Sync.TrySync());
        }

        f.Admit(renamed);
        Assert.Contains(f.Pending, item => item.Field == nameof(task.TaskName) && Equals(item.Value, "Mine"));
    }
}

internal sealed class EditFixture(TimeProvider? clock = null, bool saveImmediately = false) : IDisposable
{
    private readonly ClientWriteRevisionTests.Fixture _fixture = new(clock, saveImmediately);
    internal DataService Data => _fixture.Data;
    internal DataState State => _fixture.State;
    internal Data.Utilities.IDataHelper Helper => _fixture.Helper;
    internal Data.Services.Synchronization.DataSyncService Sync => _fixture.Sync;
    internal ClientWriteRevisionTests.Transport Wire => _fixture.Wire;
    internal SessionApi Api => Wire.Api;
    internal string Authorization
    {
        set => Wire.APIClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", value);
    }
    internal SessionApi.Account Account => _fixture.Account;
    internal void DispatchSyncManually() =>
        typeof(DataService).GetField(nameof(DataService.SyncRequestHandler), BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(Data, null);

    internal IEnumerable<(int? Id, long Revision)> QueuedWrites(ESyncableDataType type)
    {
        IEnumerable<ISyncableData> rows = type switch
        {
            ESyncableDataType.Task => State.GetChangedTaskData(),
            ESyncableDataType.Project => State.GetChangedProjectData(),
            ESyncableDataType.Context => State.GetChangedContextData(),
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        return rows.Select(row => (row.Id, State.GetSession().RevisionOf(row)));
    }
    internal Task<bool> FinalSave(Func<Task<bool>> choose, Task? deadline) =>
        Sync.SaveBeforeLeavingAsync(choose, deadline);

    internal Task<bool> ActiveSync => State.GetSession().ActiveSync!;

    internal async Task SignIn() => Assert.True(await Sync.TrySync());
    internal TaskDisplayModel Task() => Data.GetDataStateTasks()!.Single(t => t.Id == 1);
    internal ICollectionDisplayModel Collection(bool context, int id = 1) => context
        ? Data.GetDataStateContexts()!.Single(c => c.Id == id)
        : Data.GetDataStateProjects()!.Single(p => p.Id == id);
    internal string StoredCollectionName(bool context) => context
        ? Account.Contexts.Single(c => c.Id == 1).ContextName
        : Account.Projects.Single(p => p.Id == 1).ProjectName;
    internal static string NameField(bool context) => context
        ? nameof(ContextDisplayModel.ContextName)
        : nameof(ProjectDisplayModel.ProjectName);

    internal ScalarEdit? Change(INotifyPropertyChanged row, Action setter)
    {
        ScalarEdit? edit = null;
        void Changed(object? sender, PropertyChangedEventArgs args) => edit = Data.CaptureEdit(row, args);
        row.PropertyChanged += Changed;
        setter();
        row.PropertyChanged -= Changed;
        return edit;
    }

    internal ScalarEdit? Submit(ICollectionDisplayModel row, string name) => Data.CaptureRename(row, name);

    internal ScalarEdit? Save(ICollectionDisplayModel row, string name)
    {
        var edit = Submit(row, name);
        Data.SaveCollectionRename(edit);
        return edit;
    }

    internal void Move(ICollectionDisplayModel row, int position) => Data.SaveCollectionOrder([(row, position)]);

    internal void Admit(ScalarEdit? edit) => Data.AdmitEdit(edit);

    internal long Revision => State.GetSession().AcceptedRevision;

    internal (string Field, object? Value)[] Pending =>
        State.GetSession().PendingFields.Select(record => (record.Field, record.Value)).ToArray();

    internal void AssertPending(params (string Field, object? Value)[] expected) =>
        Assert.Equal(expected.OrderBy(item => item.Field).ThenBy(item => item.Value?.ToString()),
            Pending.OrderBy(item => item.Field).ThenBy(item => item.Value?.ToString()));

    public void Dispose() => _fixture.Dispose();
}
