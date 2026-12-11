using System.Reflection;
using Caliburn.Micro;
using TaskFocusDesktop;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusDesktop.ViewModels.Dialogs;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusDesktop.ViewModels.SidePanel;
using TaskFocusUI.Library.Models;
using TaskFocusUI.Library.Tests;

namespace TaskFocusDesktop.Tests;

public enum ListKind { Inbox, Today, ProjectTasks, ContextTasks, Projects, Contexts }

internal sealed class DragFixture : IDisposable
{
    private readonly EditFixture _edits = new();
    private readonly AppState _app = new() { IsAuthenticated = true, AppWindowHeight = 800 };
    private readonly EventAggregator _events = new();
    private readonly List<TaskViewModelBase> _models = [];
    private readonly ListKind _kind;

    internal DragFixture(ListKind kind, params int[] indices)
    {
        _kind = kind;
        _edits.Account.Tasks.Add(new() { Id = 3, UserId = "first", TaskName = "Third task" });
        for (int i = 0; i < _edits.Account.Tasks.Count; i++)
        {
            var task = _edits.Account.Tasks[i];
            task.InboxIndex = i;
            switch (kind)
            {
                case ListKind.Inbox:
                    task.InboxIndex = indices[i];
                    break;
                case ListKind.Today:
                    task.Starred = true;
                    task.TodayIndex = indices[i];
                    break;
                case ListKind.ProjectTasks:
                    task.ProjectId = 1;
                    task.ProjectName = _edits.Account.Projects[0].ProjectName;
                    task.ProjectIndex = indices[i];
                    break;
                case ListKind.ContextTasks:
                    task.ContextId = 1;
                    task.ContextName = _edits.Account.Contexts[0].ContextName;
                    task.ContextIndex = indices[i];
                    break;
            }
        }

        if (kind == ListKind.Projects) _edits.Account.Projects[0].OrderIndex = indices[0];
        if (kind == ListKind.Contexts) _edits.Account.Contexts[0].OrderIndex = indices[0];
        for (int i = 1; i < indices.Length; i++)
        {
            _edits.Account.Projects.Add(new() { Id = i + 1, UserId = "first", ProjectName = $"Project {i + 1}",
                OrderIndex = kind == ListKind.Projects ? indices[i] : i });
            _edits.Account.Contexts.Add(new() { Id = i + 1, UserId = "first", ContextName = $"Context {i + 1}",
                OrderIndex = kind == ListKind.Contexts ? indices[i] : i });
        }

        _edits.Api.RecordPut = body => Puts.Add(body switch
        {
            TaskModel task => ("task", task.Id, _kind switch
            {
                ListKind.Today => task.TodayIndex,
                ListKind.ProjectTasks => task.ProjectIndex,
                ListKind.ContextTasks => task.ContextIndex,
                _ => task.InboxIndex
            }),
            ProjectModel project => ("project", project.Id, project.OrderIndex),
            ContextModel context => ("context", context.Id, context.OrderIndex),
            _ => throw new ArgumentException("Unexpected PUT body", nameof(body))
        });
    }

    internal string Resource => _kind switch
    {
        ListKind.Projects => "project",
        ListKind.Contexts => "context",
        _ => "task"
    };
    internal List<(string Resource, int? Id, int? Index)> Puts { get; } = [];
    internal IReadOnlyList<string> Writes => _edits.Api.Writes;
    internal IEnumerable<(int? Id, long Revision)> QueuedWrites() => _edits.QueuedWrites(_kind switch
    {
        ListKind.Projects => ESyncableDataType.Project,
        ListKind.Contexts => ESyncableDataType.Context,
        _ => ESyncableDataType.Task
    });

    internal async Task Sync()
    {
        Exception? failure = null;
        var result = await _edits.Sync.TrySync(error => failure = error)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(result, failure?.ToString() ?? "The in-memory sync did not finish successfully.");
    }

    internal async Task<DragList> Open(ListKind? kind = null)
    {
        var list = kind ?? _kind;
        var vm = list switch
        {
            ListKind.Inbox => (TaskViewModelBase)new InboxViewModel(_events, _app, null!, _edits.State, _edits.Data, _edits.Helper),
            ListKind.Today => new TodayViewModel(_events, _app, null!, _edits.State, _edits.Data, _edits.Helper),
            ListKind.ProjectTasks => new ProjectsViewModel(_events, _app, null!, _edits.State, _edits.Data, _edits.Helper),
            ListKind.ContextTasks => new ContextsViewModel(_events, _app, null!, _edits.State, _edits.Data, _edits.Helper),
            ListKind.Projects => new ProjectSubNavMenuViewModel(_events, _app, null!, _edits.State, _edits.Data, _edits.Helper),
            ListKind.Contexts => new ContextSubNavMenuViewModel(_events, _app, null!, _edits.State, _edits.Data, _edits.Helper),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        _models.Add(vm);
        await Navigate(list);
        var drag = new DragList(list, vm);
        typeof(TaskViewModelBase).GetMethod("OnViewLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, [drag.View]);
        if (vm is ProjectsViewModel projects)
            await projects.HandleAsync(new FocusedProjectChangedEvent(1, "Project"), default);
        if (vm is ContextsViewModel contexts)
            await contexts.HandleAsync(new FocusedContextChangedEvent(1, "Context"), default);
        await drag.WaitForRows(list);
        return drag;
    }

    internal Task Navigate(ListKind kind)
    {
        var page = kind switch
        {
            ListKind.Today => ViewCatalog.MainContentView.Today,
            ListKind.Projects or ListKind.ProjectTasks => ViewCatalog.MainContentView.Projects,
            ListKind.Contexts or ListKind.ContextTasks => ViewCatalog.MainContentView.Contexts,
            _ => ViewCatalog.MainContentView.Inbox
        };
        var change = new ViewSwitchedEvent(ViewCatalog.ContentPanel.MainContent, page);
        return Task.WhenAll(_models.Select(vm => vm.HandleAsync(change, default)));
    }

    internal async Task<DragList> Reopen()
    {
        await Navigate(_kind == ListKind.Inbox ? ListKind.Today : ListKind.Inbox);
        await _edits.Data.FetchAllRemoteData().WaitAsync(TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken);
        return await Open();
    }

    internal async Task LoseFirstPut()
    {
        _edits.Wire.LoseNextPut = $"/api/{Resource}/put";
        Assert.False(await _edits.Sync.TrySync());
    }

    internal Task<bool> FinalSave(Func<Task<bool>> choose, Task? deadline = null) =>
        _edits.FinalSave(choose, deadline);

    internal Task<bool> ActiveSync => _edits.ActiveSync;

    internal string Rename(int id, string name)
    {
        var row = _edits.Collection(_kind == ListKind.Contexts, id);
        var resolve = _edits.Data.CaptureCollectionTarget(row);
        var dialog = new RenameCollectionDialogViewModel(_events, _app, null!, _edits.State, _edits.Data,
            _edits.Helper, _kind == ListKind.Projects, resolve, null) { UpdatedCollectionName = name };
        try
        {
            dialog.ProcessSubmitActionCommand.Execute(null);
            Assert.False(dialog.IsFeedbackError, dialog.FeedbackMessage);
            return Name((ISyncableData)row);
        }
        finally
        {
            dialog.StopWatchingTaskData();
        }
    }

    internal static string Name(ISyncableData row) => row is ProjectDisplayModel project
        ? project.ProjectName : ((ContextDisplayModel)row).ContextName;

    internal SessionApi.HeldReply HoldPut() => _edits.Api.Hold(Resource, "put");

    internal void RenameOnServer()
    {
        var stamp = DateTimeOffset.Now.AddSeconds(2);
        switch (_kind)
        {
            case ListKind.Projects:
                var project = _edits.Account.Projects.Single(row => row.Id == 3);
                project.ProjectName = "Renamed elsewhere";
                project.ClientLastUpdated = project.ServerLastUpdated = stamp;
                break;
            case ListKind.Contexts:
                var context = _edits.Account.Contexts.Single(row => row.Id == 3);
                context.ContextName = "Renamed elsewhere";
                context.ClientLastUpdated = context.ServerLastUpdated = stamp;
                break;
            default:
                var task = _edits.Account.Tasks.Single(row => row.Id == 3);
                task.TaskName = "Renamed elsewhere";
                task.ClientLastUpdated = task.ServerLastUpdated = stamp;
                break;
        }
    }

    internal async Task DeleteLocally(int id)
    {
        var dialog = new DeletionDialog(_events, _app, _edits, _kind == ListKind.Projects, id);
        try
        {
            await dialog.Submit().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(dialog.IsFeedbackError, dialog.FeedbackMessage);
        }
        finally
        {
            dialog.StopWatchingTaskData();
        }
    }

    private sealed class DeletionDialog(EventAggregator events, AppState app, EditFixture edits, bool project, int id)
        : DeleteCollectionDialogViewModel(events, app, null!, edits.State, edits.Data, edits.Helper, project,
            () => project ? edits.Data.GetDataStateProjects()?.Find(row => row.Id == id)
                          : edits.Data.GetDataStateContexts()?.Find(row => row.Id == id), "")
    {
        internal Task Submit() => ProcessSubmitAction();
    }

    internal void ClearSidebarIndexOnServer(int id)
    {
        if (_kind == ListKind.Projects) _edits.Account.Projects.Single(row => row.Id == id).OrderIndex = null;
        else _edits.Account.Contexts.Single(row => row.Id == id).OrderIndex = null;
    }

    internal void DeleteOnServer(int id)
    {
        if (_kind == ListKind.Projects) _edits.Account.Projects.RemoveAll(row => row.Id == id);
        else _edits.Account.Contexts.RemoveAll(row => row.Id == id);
    }

    internal void AddCollection()
    {
        if (_kind == ListKind.Projects)
            Assert.NotNull(_edits.Data.AddProject(new() { ProjectName = "New project" }));
        else
            Assert.NotNull(_edits.Data.AddContext(new() { ContextName = "New context" }));
    }

    internal void AssertPuts(params (int Id, int Index)[] expected) =>
        Assert.Equal(expected.Select(put => (Resource, (int?)put.Id, (int?)put.Index)), Puts);

    internal void AssertStored(params (int Id, int Index)[] expected)
    {
        IEnumerable<(int? Id, int? Index)> stored = _kind switch
        {
            ListKind.Projects => _edits.Account.Projects.Select(row => (row.Id, row.OrderIndex)),
            ListKind.Contexts => _edits.Account.Contexts.Select(row => (row.Id, row.OrderIndex)),
            _ => _edits.Account.Tasks.Select(row => (row.Id, _kind switch
            {
                ListKind.Today => row.TodayIndex,
                ListKind.ProjectTasks => row.ProjectIndex,
                ListKind.ContextTasks => row.ContextIndex,
                _ => row.InboxIndex
            }))
        };
        Assert.Equal(expected.OrderBy(row => row.Id).Select(row => ((int?)row.Id, (int?)row.Index)),
            stored.OrderBy(row => row.Id));
    }

    internal static void AssertShown(DragList list, params int[] ids) =>
        Assert.Equal(ids.Select(id => (int?)id), list.Rows.Select(row => row.Id));

    public void Dispose()
    {
        foreach (var model in _models) model.StopWatchingTaskData();
        _edits.Data.ResetDataStateOnLogout();
        _edits.Dispose();
    }
}
