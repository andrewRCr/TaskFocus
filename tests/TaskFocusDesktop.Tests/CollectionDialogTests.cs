using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Caliburn.Micro;
using TaskFocusDesktop.CustomControls;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusDesktop.ViewModels.Dialogs;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusDesktop.ViewModels.SidePanel;
using TaskFocusDesktop.ViewModels.TopPanel;
using TaskFocusDesktop.Views.SidePanel;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;
using TaskFocusUI.Library.Tests;

namespace TaskFocusDesktop.Tests;

public sealed class CollectionDialogTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task CollectionDialogRejectsExcessAndAcceptsPaddedLimit(bool context, bool rename) => WpfThread.Run(async () =>
    {
        using var f = new Fixture(context);
        await f.Start();
        f.Edits.DispatchSyncManually();
        DialogViewModelBase dialog;
        if (rename) dialog = await f.Open(false, f.FirstName);
        else
        {
            _ = f.Shell.ShowDialog(context ? ViewCatalog.DialogView.AddNewContextDialog : ViewCatalog.DialogView.AddNewProjectDialog);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            dialog = f.Shell.Dialog!;
        }

        var limit = context ? 50 : 128;
        var boundary = new string('N', limit);
        var excess = boundary + "X";
        void SetName(string name)
        {
            if (rename) dialog.UpdatedCollectionName = name;
            else dialog.NewCollectionName = name;
        }

        SetName(excess);
        await f.Press(dialog.ProcessSubmitActionCommand);
        Assert.Same(dialog, f.Shell.Dialog);
        Assert.True(dialog.IsFeedbackError);
        Assert.Contains(limit.ToString(), dialog.FeedbackMessage);
        Assert.Equal(excess, rename ? dialog.UpdatedCollectionName : dialog.NewCollectionName);
        await f.Sync();
        Assert.Empty(f.Edits.Api.Writes);
        Assert.Equal(f.FirstName, Assert.Single(f.ServerRows).Name);

        SetName($"  {boundary}  ");
        await f.Press(dialog.ProcessSubmitActionCommand);
        await f.Sync();
        Assert.Contains(f.ServerRows, row => row.Name.Trim() == boundary);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FinalSavePromptNamesTheDeletedRow(bool context) => WpfThread.Run(async () =>
    {
        using var f = new Fixture(context);
        await f.Start();
        f.Edits.DispatchSyncManually();
        f.Edits.Save(f.Edits.Collection(context), "Mine");
        f.RemoveOnServer();

        var leaving = f.Shell.RequestCloseAsync();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(leaving.IsCompleted);
        Assert.True(WpfThread.ShellHost.IsOpen);
        var content = Assert.IsType<StackPanel>(WpfThread.ShellHost.DialogContent);
        var text = Assert.IsType<TextBlock>(content.Children[0]);
        var buttons = Assert.IsType<StackPanel>(content.Children[1]);
        var stay = Assert.IsType<Button>(buttons.Children[0]);
        stay.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(await leaving);
        Assert.Equal(f.LossMessage, text.Text);
        Assert.Empty(f.Rows);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ShellShowsOneDeletionNoticeAndDismissesItAtSessionEnd(bool context) => WpfThread.Run(async () =>
    {
        using var f = new Fixture(context);
        await f.Start();
        f.Edits.DispatchSyncManually();
        f.Edits.Save(f.Edits.Collection(context), "Mine");
        f.RemoveOnServer();

        await f.Sync();
        await f.Sync();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var notice = Assert.Single(f.Shell.Notices);
        Assert.Equal(f.LossMessage, notice.Message);
        Assert.Same(notice, f.Shell.OpenNotice);
        Assert.Empty(f.Rows);

        f.Edits.Data.ResetDataStateOnLogout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Null(f.Shell.OpenNotice);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TaskPickerRefusesAnOversizePasteAsAWhole(bool context) => WpfThread.Run(() =>
    {
        var picker = new CollectionPicker
        {
            IsEditable = true,
            IsProject = !context,
            Template = new ControlTemplate(typeof(ComboBox))
            {
                VisualTree = new FrameworkElementFactory(typeof(TextBox), "PART_EditableTextBox")
            }
        };
        picker.ApplyTemplate();
        var box = Assert.IsType<TextBox>(picker.Template.FindName("PART_EditableTextBox", picker));
        box.Text = "Existing";
        box.SelectAll();
        var limit = context ? 50 : 128;
        var boundary = new string('N', limit);

        Assert.True(Paste(boundary + "X").CommandCancelled);
        Assert.Contains(limit.ToString(), picker.NameError);
        Assert.Equal("Existing", box.Text);
        Assert.False(Paste($"  {boundary}  ").CommandCancelled);
        Assert.Null(picker.NameError);
        return Task.CompletedTask;

        DataObjectPastingEventArgs Paste(string text)
        {
            var args = new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, text), false, DataFormats.UnicodeText);
            box.RaiseEvent(args);
            return args;
        }
    });

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public Task PendingRowIsTheTargetEvenWithAnotherRowOpen(bool context, bool previouslyOpened, bool delete) =>
        WpfThread.Run(async () =>
        {
            using var f = new Fixture(context);
            await f.Start();
            if (previouslyOpened) f.Select(f.Rows.Single());
            var page = f.Shell.MainContentPanel;
            var activeView = f.Shell.ActiveMainContentView;
            using var hold = f.HoldCreate();
            var draft = f.Add("Draft");
            await hold.Arrived;

            f.Select(draft);
            var dialog = await f.Open(delete, "Draft");
            Submit(dialog, delete);
            if (delete) Assert.DoesNotContain(draft, f.Rows);
            else Assert.Equal("Renamed", Name(draft));
            Assert.Equal(new[] { f.CreateWrite }, f.Edits.Api.Writes);
            Assert.Equal(((int?)1, f.FirstName, (int?)0), f.ServerRows[0]);
            Assert.Equal("Draft", f.ServerRows[1].Name);

            hold.Release();
            await f.Sync();
            Assert.Equal(new[] { f.CreateWrite, delete ? "first:DELETE:delete" : "first:PUT:put" }, f.Edits.Api.Writes);
            if (delete) Assert.Equal(new[] { ((int?)1, f.FirstName, (int?)0) }, f.ServerRows);
            else Assert.Equal(new[] { f.FirstName, "Renamed" }, f.ServerRows.Select(row => row.Name));

            await f.Close();
            Assert.Same(page, f.Shell.MainContentPanel);
            Assert.Equal(activeView, f.Shell.ActiveMainContentView);
            await f.Press(f.Shell.OpenNewTaskDialogCommand);
            var newTask = Assert.IsType<NewTaskDialogViewModel>(f.Shell.Dialog).NewTask!;
            Assert.Equal(previouslyOpened ? f.FirstName : null, context ? newTask.ContextName : newTask.ProjectName);
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task CreateCanFinishWhileTheDialogIsOpen(bool context, bool delete) => WpfThread.Run(async () =>
    {
        using var f = new Fixture(context);
        await f.Start();
        f.Select(f.Rows.Single());
        using var hold = f.HoldCreate();
        var draft = f.Add("Draft");
        await hold.Arrived;
        f.Select(draft);
        var dialog = await f.Open(delete, "Draft");

        hold.Release();
        await f.Sync();
        var savedId = Assert.IsType<int>(draft.Id);
        Assert.Null(draft.TempLocalId);
        Submit(dialog, delete);
        await f.Sync();

        Assert.Equal(new[] { f.CreateWrite, delete ? "first:DELETE:delete" : "first:PUT:put" }, f.Edits.Api.Writes);
        if (delete) Assert.Equal(new[] { ((int?)1, f.FirstName, (int?)0) }, f.ServerRows);
        else Assert.Equal(new[] { ((int?)1, f.FirstName, (int?)0), ((int?)savedId, "Renamed", (int?)1) }, f.ServerRows);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task DialogFollowsADraftThroughAListRefreshAndCreate(bool context, bool delete) => WpfThread.Run(async () =>
    {
        using var f = new Fixture(context);
        await f.Start();
        using var earlier = f.HoldCreate();
        f.Add("Earlier");
        await earlier.Arrived;
        var draft = f.Add("Draft");
        f.Select(draft);
        var dialog = await f.Open(delete, "Draft");

        using var held = f.HoldCreate();
        earlier.Release();
        await held.Arrived;
        var refreshed = f.Rows.Single(row => Name(row) == "Draft");
        Assert.NotSame(draft, refreshed);
        Assert.Null(refreshed.Id);
        held.Release();
        await f.Sync();
        Assert.NotNull(refreshed.Id);

        Submit(dialog, delete);
        await f.Sync();
        Assert.Equal(new[] { f.CreateWrite, f.CreateWrite, delete ? "first:DELETE:delete" : "first:PUT:put" }, f.Edits.Api.Writes);
        Assert.Equal(delete ? new[] { f.FirstName, "Earlier" } : new[] { f.FirstName, "Earlier", "Renamed" },
            f.ServerRows.Select(row => row.Name));
    });

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public Task MissingRowIsUnavailableEvenIfItsTemporaryIdIsReused(bool context, bool reuse, bool delete) =>
        WpfThread.Run(async () =>
        {
            using var f = new Fixture(context);
            await f.Start();
            f.Select(f.Rows.Single());
            using var first = f.HoldCreate();
            var draft = f.Add("Draft");
            await first.Arrived;
            var tempId = Assert.IsType<int>(draft.TempLocalId);
            f.Select(draft);
            var dialog = await f.Open(delete, "Draft");
            f.Delete(draft);
            first.Release();
            await f.Sync();
            Assert.Null(draft.Id);
            Assert.DoesNotContain(draft, f.Rows);

            using var next = f.HoldCreate();
            if (reuse)
            {
                // projects normally keep incrementing their counter, so force reuse to test the dialog's identity rule
                if (!context)
                    f.Edits.State.GetType().GetProperty("TaskFocusUI.Library.Data.State.IDataStateInternal.TempProjectId",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Edits.State, tempId - 1);
                var replacement = f.Add("Replacement");
                await next.Arrived;
                Assert.Equal(tempId, replacement.TempLocalId);
            }

            dialog.UpdatedCollectionName = "Renamed";
            dialog.ProcessSubmitActionCommand.Execute(null);
            Assert.True(dialog.IsFeedbackError);
            Assert.Equal($"This {f.Resource} is no longer available.", dialog.FeedbackMessage);
            Assert.Equal(reuse ? new[] { f.FirstName, "Replacement" } : new[] { f.FirstName }, f.Rows.Select(Name));
            next.Release();
            await f.Sync();

            var writes = new[] { f.CreateWrite, "first:DELETE:delete" };
            Assert.Equal(reuse ? writes.Append(f.CreateWrite) : writes, f.Edits.Api.Writes);
            Assert.Equal(reuse ? new[] { f.FirstName, "Replacement" } : new[] { f.FirstName }, f.ServerRows.Select(row => row.Name));
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task SavedRowSendsOnlyItsChangeAndAnyShiftedNeighbourPositions(bool context, bool delete) =>
        WpfThread.Run(async () =>
        {
            using var f = new Fixture(context);
            await f.Start();
            f.Add("Second");
            await f.Sync();
            f.Add("Third");
            await f.Sync();
            var second = f.Rows.Single(row => Name(row) == "Second").Id;
            var third = f.Rows.Single(row => Name(row) == "Third").Id;
            f.Edits.Api.Writes.Clear();
            var puts = new List<(int? Id, int? Index)>();
            f.Edits.Api.RecordPut = body => puts.Add(body switch
            {
                ProjectModel project => (project.Id, project.OrderIndex),
                ContextModel contextRow => (contextRow.Id, contextRow.OrderIndex),
                _ => throw new InvalidOperationException("Unexpected PUT body.")
            });
            f.Select(f.Rows.Single(row => row.Id == 1));
            var dialog = await f.Open(delete, f.FirstName);

            Submit(dialog, delete);
            await f.Sync();

            if (delete)
            {
                Assert.Equal(new[] { "first:DELETE:delete", "first:PUT:put", "first:PUT:put" }, f.Edits.Api.Writes);
                Assert.Equal(new[] { (second, (int?)0), (third, (int?)1) }, puts);
                Assert.Equal(new[] { (second, "Second", (int?)0), (third, "Third", (int?)1) }, f.ServerRows);
            }
            else
            {
                Assert.Equal(new[] { "first:PUT:put" }, f.Edits.Api.Writes);
                Assert.Equal(new[] { ((int?)1, (int?)0) }, puts);
                Assert.Equal(new[] { ((int?)1, "Renamed", (int?)0), (second, "Second", (int?)1), (third, "Third", (int?)2) }, f.ServerRows);
            }
        });

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public Task RightClickTargetSurvivesRefreshBeforeChoosingAction(bool context, bool draft, bool delete) =>
        WpfThread.Run(async () =>
        {
            using var f = new Fixture(context);
            await f.Start();
            using var earlier = f.HoldCreate();
            f.Add("Earlier");
            await earlier.Arrived;
            var chosen = draft ? f.Add("Draft") : f.Rows.Single(row => row.Id == 1);
            var name = Name(chosen);
            using var sidebar = new Sidebar(f.Menu);
            var action = await sidebar.Open(chosen, delete);

            using var next = f.HoldCreate();
            earlier.Release();
            if (draft) await next.Arrived;
            else await f.Sync();
            Assert.NotSame(chosen, f.Rows.Single(row => Name(row) == name));
            if (!draft) f.Select(f.Rows.Single(row => Name(row) == "Earlier"));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(sidebar.Menu.IsOpen);

            await f.Press(Assert.IsAssignableFrom<ICommand>(action.Command));
            var dialog = f.ShownDialog(delete, name);
            next.Release();
            await f.Sync();
            var targetId = f.ServerRows.Single(row => row.Name == name).Id;
            f.Edits.Api.Writes.Clear();
            Submit(dialog, delete);
            await f.Sync();

            string[] expectedWrites = (delete, draft) switch
            {
                (false, _) => ["first:PUT:put"],
                (true, true) => ["first:DELETE:delete"],
                _ => ["first:DELETE:delete", "first:PUT:put"]
            };
            Assert.Equal(expectedWrites, f.Edits.Api.Writes);
            Assert.Contains(f.ServerRows, row => row.Name == "Earlier");
            if (delete) Assert.DoesNotContain(f.ServerRows, row => row.Id == targetId);
            else Assert.Contains(f.ServerRows, row => row.Id == targetId && row.Name == "Renamed");
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RenameThenDeleteDraftThroughMenuClearsTaskAssignment(bool context) => WpfThread.Run(async () =>
    {
        using var f = new Fixture(context);
        await f.Start();
        f.Edits.DispatchSyncManually();
        var draft = f.Add("Draft");
        var task = f.Edits.Task();
        if (context) task.ContextName = "Draft";
        else task.ProjectName = "Draft";
        f.Edits.Data.UpdateTaskData(task);
        (int? Id, string? Name, int? Index) Assignment() => context
            ? (task.ContextId, task.ContextName, task.ContextIndex)
            : (task.ProjectId, task.ProjectName, task.ProjectIndex);
        Assert.Equal((null, "Draft", 0), Assignment());

        using var sidebar = new Sidebar(f.Menu);
        var rename = await sidebar.Open(draft, false);
        await f.Press(rename.Command!);
        Submit(f.ShownDialog(false, "Draft"), false);
        var renamed = Assignment();
        sidebar.Menu.IsOpen = false;
        await f.Close();

        var delete = await sidebar.Open(f.Rows.Single(row => Name(row) == "Renamed"), true);
        await f.Press(delete.Command!);
        Submit(f.ShownDialog(true, "Renamed"), true);
        Assert.Equal((null, "Renamed", 0), renamed);
        Assert.Equal((null, null, null), Assignment());
        await f.Sync();
        var stored = f.Edits.Account.Tasks.Single(row => row.Id == task.Id);
        Assert.Null(context ? stored.ContextIndex : stored.ProjectIndex);
    });

    private sealed class Sidebar : IDisposable
    {
        private readonly UserControl _view;
        private readonly HwndSource _root;
        internal ContextMenu Menu { get; private set; } = null!;

        internal Sidebar(TaskViewModelBase model)
        {
            _view = model is ContextSubNavMenuViewModel ? new ContextSubNavMenuView() : new ProjectSubNavMenuView();
            _view.DataContext = model;
            _root = new HwndSource(new HwndSourceParameters("Sidebar tests")
                { WindowStyle = unchecked((int)0x80000000), Width = 280, Height = 600, PositionX = -20000, PositionY = -20000 });
            _root.RootVisual = _view;
            typeof(TaskViewModelBase).GetMethod("OnViewLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(model, [_view]);
        }

        internal async Task<MenuItem> Open(ISyncableData row, bool delete)
        {
            var list = (ListBox)_view.FindName("subNavMenuListBox");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var size = new Size(280, 600);
            _view.Measure(size);
            _view.Arrange(new Rect(size));
            _view.UpdateLayout();
            var item = Descendants(list).OfType<ListBoxItem>()
                .Single(child => child.Name == "ListItem" && ReferenceEquals(child.DataContext, row));
            Menu = (ContextMenu)_view.FindResource("collectionEditContextMenu");
            Menu.Opacity = 0;
            Menu.StaysOpen = true;
            var handler = _view.GetType().GetMethod("ListItem_PreviewMouseRightButtonDown", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right);
            handler.Invoke(_view, [item, click]);
            if (!Menu.IsOpen) handler.Invoke(_view, [item, click]);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(Menu.IsOpen);
            var action = (MenuItem)Menu.Items[delete ? 1 : 0];
            Assert.NotNull(action.Command);
            return action;
        }

        private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                yield return child;
                foreach (var descendant in Descendants(child)) yield return descendant;
            }
        }

        public void Dispose()
        {
            if (Menu != null) Menu.IsOpen = false;
            _root.Dispose();
        }
    }

    private static void Submit(DialogViewModelBase dialog, bool delete)
    {
        if (!delete) dialog.UpdatedCollectionName = "Renamed";
        dialog.ProcessSubmitActionCommand.Execute(null);
        Assert.False(dialog.IsFeedbackError, dialog.FeedbackMessage);
    }

    private static string Name(ISyncableData row) => row is ContextDisplayModel context
        ? context.ContextName
        : ((ProjectDisplayModel)row).ProjectName;

    private sealed class Fixture(bool context) : IDisposable
    {
        private readonly EventAggregator _events = new();
        private readonly AppState _app = new() { IsAuthenticated = true, AppWindowHeight = 800 };
        private TaskViewModelBase? _menu;
        internal TaskViewModelBase Menu => _menu!;
        internal EditFixture Edits { get; } = new();
        internal TestShell Shell { get; private set; } = null!;
        internal string Resource => context ? "context" : "project";
        internal string FirstName => $"first {Resource}";
        internal string LossMessage => $"Couldn’t save your edit to ‘Mine’. This {Resource} was deleted on another device.";
        private string CreateAction => context ? "PostWithResult" : "post";
        internal string CreateWrite => $"first:POST:{CreateAction}";
        internal IEnumerable<ISyncableData> Rows => context ? Edits.Data.GetDataStateContexts()! : Edits.Data.GetDataStateProjects()!;
        internal (int? Id, string Name, int? Index)[] ServerRows => (context
            ? Edits.Account.Contexts.Select(row => (row.Id, row.ContextName, row.OrderIndex))
            : Edits.Account.Projects.Select(row => (row.Id, row.ProjectName, row.OrderIndex))).OrderBy(row => row.Id).ToArray();

        internal async Task Start()
        {
            await Edits.SignIn();
            var user = new LoggedInUserModel { Token = "first", FirstName = "first" };
            var getInstance = IoC.GetInstance;
            IoC.GetInstance = (type, _) => type == typeof(AuthWidgetViewModel)
                ? new AuthWidgetViewModel(user, _events, _app, Edits.Data, Edits.State)
                : type == typeof(NavMenuViewModel)
                    ? new NavMenuViewModel(_events, _app)
                    : new InboxViewModel(_events, _app, null!, Edits.State, Edits.Data, Edits.Helper);
            try { Shell = new TestShell(Edits, _events, _app, user); }
            finally { IoC.GetInstance = getInstance; }

            _menu = context
                ? new ContextSubNavMenuViewModel(_events, _app, null!, Edits.State, Edits.Data, Edits.Helper)
                : new ProjectSubNavMenuViewModel(_events, _app, null!, Edits.State, Edits.Data, Edits.Helper);
            var page = context ? ViewCatalog.MainContentView.Contexts : ViewCatalog.MainContentView.Projects;
            Shell.ActiveMainContentView = page;
            await _menu.HandleAsync(new ViewSwitchedEvent(ViewCatalog.ContentPanel.MainContent, page), default);
        }

        internal void Select(ISyncableData row)
        {
            if (_menu is ContextSubNavMenuViewModel contexts)
            {
                contexts.SelectedContext = (ContextDisplayModel)row;
                contexts.SelectedContextChangedCommand.Execute(null);
            }
            else if (_menu is ProjectSubNavMenuViewModel projects)
            {
                projects.SelectedProject = (ProjectDisplayModel)row;
                projects.SelectedProjectChangedCommand.Execute(null);
            }
        }

        internal async Task<DialogViewModelBase> Open(bool delete, string name)
        {
            var menu = new ContextMenu { PlacementTarget = new ListBoxItem { DataContext = Rows.Single(row => Name(row) == name) } };
            Menu.GetType().GetMethod("CaptureMenuTarget", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(Menu, [menu, new RoutedEventArgs(ContextMenu.OpenedEvent)]);
            await Press(Menu switch
            {
                ContextSubNavMenuViewModel contexts => delete ? contexts.RequestDeleteSelectedContextDialogCommand : contexts.RequestRenameSelectedContextDialogCommand,
                ProjectSubNavMenuViewModel projects => delete ? projects.RequestDeleteSelectedProjectDialogCommand : projects.RequestRenameSelectedProjectDialogCommand,
                _ => throw new InvalidOperationException("No sidebar selected.")
            });
            return ShownDialog(delete, name);
        }

        internal DialogViewModelBase ShownDialog(bool delete, string name)
        {
            if (delete) Assert.Equal(name, Assert.IsType<DeleteCollectionDialogViewModel>(Shell.Dialog).FocusedCollectionName);
            else Assert.Equal(name, Assert.IsType<RenameCollectionDialogViewModel>(Shell.Dialog).UpdatedCollectionName);
            return Shell.Dialog!;
        }

        internal async Task Press(ICommand command)
        {
            command.Execute(null);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }

        internal async Task Close()
        {
            Shell.Close();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }

        internal ISyncableData Add(string name)
        {
            if (context) Edits.Data.AddContext(new() { ContextName = name });
            else Edits.Data.AddProject(new() { ProjectName = name });
            return Rows.Single(row => Name(row) == name);
        }

        internal void Delete(ISyncableData row)
        {
            if (row is ContextDisplayModel contextRow) Edits.Data.DeleteContext(contextRow);
            else Edits.Data.DeleteProject((ProjectDisplayModel)row);
        }

        internal void RemoveOnServer()
        {
            if (context) Edits.Account.Contexts.Clear();
            else Edits.Account.Projects.Clear();
        }

        internal SessionApi.HeldReply HoldCreate() => Edits.Api.Hold(Resource, CreateAction);
        internal async Task Sync() => Assert.True(await Edits.Sync.TrySync()
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        public void Dispose()
        {
            Shell?.Close();
            _menu?.StopWatchingTaskData();
            (Shell?.MainContentPanel as TaskViewModelBase)?.StopWatchingTaskData();
            Edits.Data.ResetDataStateOnLogout();
            Edits.Dispose();
        }
    }

    internal sealed class TestShell(IAPIHelper api, LoggedInUserModel user, EventAggregator events,
        IDataService data, IDataSyncService sync, IDataHelper helper, IDataState state, AppState app, ISavedSignIn savedSignIn)
        : ShellViewModel(api, user, events, data, sync, helper, state, app, savedSignIn)
    {
        internal TestShell(EditFixture edits, EventAggregator events, AppState app, LoggedInUserModel user)
            : this(edits.Wire, user, events, edits.Data, edits.Sync, edits.Helper, edits.State, app,
                new SessionSignInTests.SavedSignIn()) { }

        private readonly Conductor<StatusInfoViewModel>.Collection.OneActive _notices = new();
        internal StatusInfoViewModel? OpenNotice => _notices.ActiveItem;
        internal List<StatusInfoViewModel> Notices { get; } = [];
        internal DialogViewModelBase? Dialog { get; private set; }
        internal List<SignInAgainDialogViewModel> SignInDialogs { get; } = [];
        internal bool ShowsViews { get; set; }
        private TaskCompletionSource? _closed;

        internal override Task PresentDialog(DialogViewModelBase dialog, bool bindView)
        {
            Dialog = dialog;
            if (dialog is SignInAgainDialogViewModel signIn)
            {
                // it opens and closes on its own, so it gets the real host, usually without its view
                SignInDialogs.Add(signIn);
                return base.PresentDialog(dialog, bindView && ShowsViews);
            }
            _closed = new TaskCompletionSource();
            return _closed.Task;
        }

        internal override async Task PresentStatusAsync(StatusInfoViewModel status)
        {
            Notices.Add(status);
            var dismissed = new TaskCompletionSource();
            status.Deactivated += (_, _) => { dismissed.TrySetResult(); return Task.CompletedTask; };
            await ((IActivate)_notices).ActivateAsync(default);
            await _notices.ActivateItemAsync(status);
            await dismissed.Task;
        }

        internal void Close()
        {
            Dialog?.StopWatchingTaskData();
            Dialog = null;
            _closed?.TrySetResult();
        }
    }
}
