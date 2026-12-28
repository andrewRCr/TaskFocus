using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;

namespace TaskFocusUI.Library.Tests;

public sealed class OtherDeviceChangeTests
{
    // the other device stamps its change with its own clock, here one that is behind this device's last sync
    [Theory]
    [InlineData("project")]
    [InlineData("context")]
    [InlineData("name")]
    [InlineData("settings")]
    public async Task AChangeStampedBeforeTheLastSyncIsShownOnceAtTheNextOne(string kind)
    {
        using var f = new EditFixture();
        StampAll(f, DateTimeOffset.Now);
        await f.SignIn();
        SaveElsewhere(f, kind, f.State.GetLastSync().AddMinutes(-1));

        Assert.True(await f.Sync.TrySync());
        Assert.Equal(("Elsewhere", "Elsewhere"), Shown(f, kind));
        // a sync's count leaves out the name and settings
        Assert.Equal(kind is "project" or "context" ? 1 : 0, f.State.GetLastSyncResult().NumRowsUpdated);

        Assert.True(await f.Sync.TrySync());
        Assert.Equal(("Elsewhere", "Elsewhere"), Shown(f, kind));
        Assert.Equal(0, f.State.GetLastSyncResult().NumRowsUpdated);
    }

    // a change saved here gets this device's stamp, so neither it nor an untouched row replaces what is being typed
    [Theory]
    [InlineData("name", false)]
    [InlineData("name", true)]
    [InlineData("settings", false)]
    [InlineData("settings", true)]
    public async Task AnUnsavedDraftInSettingsSurvivesASyncThatBringsNothingNew(string kind, bool savedHereBefore)
    {
        using var f = new EditFixture();
        StampAll(f, DateTimeOffset.Now.AddMinutes(5)); // last saved by a device whose clock is ahead
        await f.SignIn();
        if (savedHereBefore)
        {
            Type(f, kind, "Saved here", 60);
            if (kind == "name") f.Data.UpdateUserNameData(f.Data.GetDataStateCurrentUser()!);
            else f.Data.UpdateSettingsData(f.Data.GetDataStateUserSettings()!);
            Assert.True(await f.Sync.TrySync());
        }
        Type(f, kind, "Half typed", 61);

        Assert.True(await f.Sync.TrySync());

        if (kind == "name") Assert.Equal("Half typed", f.Data.GetDataStateCurrentUser()!.FirstName);
        else Assert.Equal(61, f.Data.GetDataStateUserSettings()!.DeleteDelayDays);
        if (savedHereBefore) Assert.Equal(("Saved here", 60), kind == "name"
            ? (f.Account.User.FirstName, 60) : ("Saved here", f.Account.Settings.DeleteDelayDays));
    }

    // the deleting device also saves the order of the rows that are left
    [Theory]
    [InlineData(false, -1)]
    [InlineData(false, 1)]
    [InlineData(true, -1)]
    [InlineData(true, 1)]
    public async Task ADeletionElsewhereKeepsTheOrderSavedWithIt(bool context, int minutesFromLastSync)
    {
        using var f = new EditFixture();
        AddRows(f);
        await f.SignIn();
        var stamp = f.State.GetLastSync().AddMinutes(minutesFromLastSync);
        f.Account.Projects.RemoveAt(0);
        f.Account.Contexts.RemoveAt(0);
        foreach (var row in f.Account.Projects) (row.OrderIndex, row.ClientLastUpdated, row.ServerLastUpdated) = (row.OrderIndex - 1, stamp, stamp);
        foreach (var row in f.Account.Contexts) (row.OrderIndex, row.ClientLastUpdated, row.ServerLastUpdated) = (row.OrderIndex - 1, stamp, stamp);

        Assert.True(await f.Sync.TrySync());
        Assert.Equal([(2, 0), (3, 1), (4, 2)], PageOrder(f, context));

        if (context) f.Data.DeleteContext((ContextDisplayModel)f.Collection(context, 2));
        else f.Data.DeleteProject((ProjectDisplayModel)f.Collection(context, 2));
        Assert.True(await f.Sync.TrySync());
        Assert.Equal([(3, 0), (4, 1)], context
            ? f.Account.Contexts.Select(x => (x.Id, x.OrderIndex)).Order()
            : f.Account.Projects.Select(x => (x.Id, x.OrderIndex)).Order());
        Assert.True(await f.Sync.TrySync());
        Assert.Equal([(3, 0), (4, 1)], PageOrder(f, context));
        Assert.Equal(0, f.State.GetLastSyncResult().NumRowsUpdated);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ADraftAddedWhileDeletionsElsewhereArriveStaysLast(bool context, bool newOrderSaved)
    {
        using var f = new EditFixture();
        AddRows(f);
        await f.SignIn();
        f.Account.Projects.RemoveRange(0, 2);
        f.Account.Contexts.RemoveRange(0, 2);
        if (newOrderSaved)
        {
            foreach (var row in f.Account.Projects) row.OrderIndex -= 2;
            foreach (var row in f.Account.Contexts) row.OrderIndex -= 2;
        }
        using var held = f.Api.Hold(context ? "context" : "project", context ? "GetAllContextsForUser" : "GetAllProjectsForUser");
        var sync = f.Sync.TrySync();
        await held.Arrived;
        Add("First");
        held.Release();
        Assert.True(await sync);
        // both lists lost two rows, and the rows that are left count as updated only if they moved
        var result = f.State.GetLastSyncResult();
        Assert.Equal((4, newOrderSaved ? 4 : 0), (result.NumRowsDeleted, result.NumRowsUpdated));
        Add("Second");
        Assert.True(await f.Sync.TrySync());

        var saved = context
            ? f.Account.Contexts.Select(x => (Place: x.OrderIndex, Name: x.ContextName)).Order().ToList()
            : f.Account.Projects.Select(x => (Place: x.OrderIndex, Name: x.ProjectName)).Order().ToList();
        Assert.Equal(["Row 3", "Row 4", "First", "Second"], saved.Select(x => x.Name));
        Assert.Equal(4, saved.Select(x => x.Place).Distinct().Count());

        void Add(string name)
        {
            if (context) f.Data.AddContext(new() { ContextName = name });
            else f.Data.AddProject(new() { ProjectName = name });
        }
    }

    // a deletion whose new order was never saved leaves a gap
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewRowGoesLastWhenTheSavedOrderHasAGap(bool context)
    {
        using var f = new EditFixture();
        f.Account.Projects.Single().OrderIndex = f.Account.Contexts.Single().OrderIndex = 1;
        await f.SignIn();
        if (context) f.Data.AddContext(new() { ContextName = "New" });
        else f.Data.AddProject(new() { ProjectName = "New" });
        Assert.True(await f.Sync.TrySync());

        Assert.Equal([1, 2], context
            ? f.Account.Contexts.Select(x => x.OrderIndex).Order()
            : f.Account.Projects.Select(x => x.OrderIndex).Order());
    }

    [Theory]
    [InlineData(false, "renamed")]
    [InlineData(true, "renamed")]
    [InlineData(false, "renamed, and another takes the name")]
    [InlineData(true, "renamed, and another takes the name")]
    [InlineData(false, "deleted, and another takes the name")]
    [InlineData(true, "deleted, and another takes the name")]
    public async Task ANewTaskGoesToWhatWasPickedWhateverItIsCalledByThen(bool context, string change)
    {
        using var f = new EditFixture();
        await f.SignIn();
        f.DispatchSyncManually();
        TaskDisplayModel picked = new() { TaskName = "New", ProjectId = 1, ProjectName = f.StoredCollectionName(false), ContextId = 1, ContextName = f.StoredCollectionName(true) };
        SaveElsewhere(f, context ? "context" : "project", DateTimeOffset.Now);
        bool deleted = change.StartsWith("deleted");
        if (deleted && context) f.Account.Contexts.Clear();
        else if (deleted) f.Account.Projects.Clear();
        if (change != "renamed" && context) f.Account.Contexts.Add(new() { Id = 5, ContextName = picked.ContextName, OrderIndex = 1 });
        else if (change != "renamed") f.Account.Projects.Add(new() { Id = 5, ProjectName = picked.ProjectName, OrderIndex = 1 });
        Assert.True(await f.Sync.TrySync());

        f.Data.AddTask(picked);
        Assert.Equal(deleted ? null : "Elsewhere", context ? picked.ContextName : picked.ProjectName);
        Assert.True(await f.Sync.TrySync());
        var saved = Assert.Single(f.Account.Tasks, task => task.TaskName == "New");
        int? kept = deleted ? null : 1;
        Assert.Equal(context ? (1, kept) : (kept, 1), (saved.ProjectId, saved.ContextId));
        // only a task with both isn't in the Inbox
        Assert.Equal(deleted, saved.InboxIndex.HasValue);
        Assert.Equal(!deleted, (context ? saved.ContextIndex : saved.ProjectIndex).HasValue);
    }

    private static void AddRows(EditFixture f)
    {
        for (int id = 2; id <= 4; id++)
        {
            f.Account.Projects.Add(new() { Id = id, ProjectName = $"Row {id}", OrderIndex = id - 1 });
            f.Account.Contexts.Add(new() { Id = id, ContextName = $"Row {id}", OrderIndex = id - 1 });
        }
    }

    private static IEnumerable<(int?, int?)> PageOrder(EditFixture f, bool context) => context
        ? f.Data.GetDataStateContexts()!.Select(x => (x.Id, x.OrderIndex)).Order()
        : f.Data.GetDataStateProjects()!.Select(x => (x.Id, x.OrderIndex)).Order();

    private static void StampAll(EditFixture f, DateTimeOffset stamp)
    {
        f.Account.User.ServerLastUpdated = f.Account.Settings.ServerLastUpdated = stamp;
        f.Account.Projects.Single().ServerLastUpdated = f.Account.Contexts.Single().ServerLastUpdated = stamp;
    }

    private static void Type(EditFixture f, string kind, string name, int days)
    {
        if (kind == "name") f.Data.GetDataStateCurrentUser()!.FirstName = name;
        else f.Data.GetDataStateUserSettings()!.DeleteDelayDays = days;
    }

    private static void SaveElsewhere(EditFixture f, string kind, DateTimeOffset stamp)
    {
        switch (kind)
        {
            case "project":
                var project = f.Account.Projects.Single();
                (project.ProjectName, project.ClientLastUpdated, project.ServerLastUpdated) = ("Elsewhere", stamp, stamp);
                break;
            case "context":
                var context = f.Account.Contexts.Single();
                (context.ContextName, context.ClientLastUpdated, context.ServerLastUpdated) = ("Elsewhere", stamp, stamp);
                break;
            case "name":
                (f.Account.User.FirstName, f.Account.User.ClientLastUpdated, f.Account.User.ServerLastUpdated) = ("Elsewhere", stamp, stamp);
                break;
            default:
                (f.Account.Settings.DeleteDelayDays, f.Account.Settings.ClientLastUpdated, f.Account.Settings.ServerLastUpdated) = (90, stamp, stamp);
                break;
        }
    }

    // the saved copy and the one on the page
    private static (string? Saved, string? Page) Shown(EditFixture f, string kind) => kind switch
    {
        "project" => (f.State.GetProjects()!.Single().ProjectName, f.Data.GetDataStateProjects()!.Single().ProjectName),
        "context" => (f.State.GetContexts()!.Single().ContextName, f.Data.GetDataStateContexts()!.Single().ContextName),
        "name" => (f.State.GetCurrentUser()!.FirstName, f.Data.GetDataStateCurrentUser()!.FirstName),
        _ => (Delay(f.State.GetUserSettings()!.DeleteDelayDays), Delay(f.Data.GetDataStateUserSettings()!.DeleteDelayDays))
    };

    private static string Delay(int days) => days == 90 ? "Elsewhere" : days.ToString();
}
