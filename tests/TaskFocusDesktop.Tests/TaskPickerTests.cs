using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using MaterialDesignThemes.Wpf.Internal;
using System.Windows.Documents;
using MaterialDesignThemes.Wpf;
using System.Windows.Media;
using System.Windows.Threading;
using TaskFocusDesktop.CustomControls;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.Views.Components;
using TaskFocusDesktop.Views.Dialogs;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusDesktop.ViewModels.Dialogs;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusUI.Library.Tests;
using Caliburn.Micro;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.Tests;

public sealed class TaskPickerTests
{
    private sealed class PickerData
    {
        public TaskDisplayModel NewTask { get; set; } = new();
        public List<ProjectDisplayModel> LocalProjects { get; set; } = [];
        public List<ContextDisplayModel> LocalContexts { get; set; } = [];
        public bool UserHasProjects => true;
        public bool UserHasContexts => true;
    }

    private static void LoadResources()
    {
        var resources = Application.Current.Resources;
        if (resources.Contains("TaskPickerResourcesLoaded")) return;

        foreach (string source in new[]
        {
            "MaterialDesignThemes.Wpf;component/Themes/MaterialDesign3.Defaults.xaml",
            "TaskFocusDesktop;component/Styles/Colors.xaml",
            "TaskFocusDesktop;component/Styles/Fonts.xaml",
            "TaskFocusDesktop;component/Styles/Buttons.xaml",
            "TaskFocusDesktop;component/Styles/Texts.xaml"
        })
            resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/" + source) });
        resources["IsNullConverterInstance"] = new IsNullConverter();
        resources["InverseBooleanConverter"] = new InverseBooleanConverter();
        resources["DueTextStrConverter"] = new DueTextStrConverter();
        resources["DueTextColorConverter"] = new DueTextColorConverter();
        resources["TaskPickerResourcesLoaded"] = true;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T item) yield return item;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static HwndSource Mount(FrameworkElement root)
    {
        var size = new Size(1800, 600);
        var source = new HwndSource(new HwndSourceParameters("Task picker")
        {
            WindowStyle = unchecked((int)0x80000000), Width = (int)size.Width, Height = (int)size.Height,
            PositionX = -20000, PositionY = -20000
        });
        source.RootVisual = root;
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
        return source;
    }

    private static TextBox Editor(CollectionPicker picker) =>
        Assert.IsType<TextBox>(picker.Template.FindName("PART_EditableTextBox", picker));

    private static DataObjectPastingEventArgs Paste(TextBox editor, string text)
    {
        string format = DataFormats.UnicodeText;
        var paste = new DataObjectPastingEventArgs(new DataObject(format, text), false, format);
        editor.SelectAll();
        editor.RaiseEvent(paste);
        if (!paste.CommandCancelled) editor.SelectedText = (string)paste.DataObject.GetData(paste.FormatToApply);
        return paste;
    }

    private static NewTaskDialogViewModel NewTaskDialog(EditFixture f, string taskName, string? openProject = null, string? openContext = null)
    {
        var vm = new NewTaskDialogViewModel(new EventAggregator(), new AppState { IsAuthenticated = true }, null!,
            f.State, f.Data, f.Helper, openProject, openContext);
        vm.NewTask!.TaskName = taskName;
        vm.LocalProjects = new(f.Data.GetDataStateProjects()!);
        vm.LocalContexts = new(f.Data.GetDataStateContexts()!);
        vm.UserHasProjects = vm.UserHasContexts = true;
        return vm;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TaskPickerPersistsSelectionThroughItsListOwner(bool project) => WpfThread.Run(async () =>
    {
        LoadResources();
        using var f = new EditFixture();
        await f.SignIn();
        var vm = new InboxViewModel(new EventAggregator(), new AppState { IsAuthenticated = true }, null!,
            f.State, f.Data, f.Helper);
        try
        {
            var row = f.Task();
            var view = new TaskItemView { DataContext = row };
            var list = new ListBox { DataContext = vm, Items = { view } };
            typeof(TaskViewModelBase).GetMethod("OnViewLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(vm, [list]);
            using var source = Mount(list);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var picker = Descendants<CollectionPicker>(view).Single(p => p.IsProject == project);
            Assert.Single(picker.Items);
            picker.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(await f.FinalSave(() => Task.FromResult(false), null));
            Assert.Single(f.Api.TaskPuts);
            var stored = f.Account.Tasks.Single(task => task.Id == row.Id);
            Assert.Equal((1, 0), project ? (stored.ProjectId, stored.ProjectIndex) : (stored.ContextId, stored.ContextIndex));
        }
        finally
        {
            vm.StopWatchingTaskData();
        }
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public Task RejectedPasteIsolationControl(bool project, bool empty) => WpfThread.Run(async () =>
    {
        LoadResources();
        var name = new string('N', project ? 128 : 50);
        using var f = new EditFixture();
        f.Account.Projects[0].ProjectName = project ? name : "Project";
        f.Account.Contexts[0].ContextName = project ? "Context" : name;
        await f.SignIn();
        const string taskName = "New task with optional assignment";
        var vm = NewTaskDialog(f, taskName);
        var view = new NewTaskDialogView { DataContext = vm };
        ((IViewAware)vm).AttachView(view, null);
        using var source = Mount(view);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        var picker = Descendants<CollectionPicker>(view).Single(p => p.IsProject == project);
        if (!empty) picker.SelectedIndex = 0;
        var editor = Editor(picker);
        Assert.True(Paste(editor, name + "X").CommandCancelled);
        Assert.Equal(empty ? string.Empty : name, editor.Text);
        Assert.Equal($"Enter up to {name.Length} characters.", HintAssist.GetHelperText(picker));

        if (empty)
        {
            editor.SelectAll();
            EditingCommands.Delete.Execute(null, editor);
        }
        else
        {
            picker.IsDropDownOpen = true;
            picker.SelectedIndex = 0;
            picker.IsDropDownOpen = false;
        }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        string? expected = empty ? null : name;
        Assert.Equal(expected, project ? vm.NewTask!.ProjectName : vm.NewTask!.ContextName);

        vm.ProcessSubmitActionCommand.Execute(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var added = Assert.Single(f.Data.GetDataStateTasks()!, task => task.TaskName == taskName);
        Assert.Equal(expected, project ? added.ProjectName : added.ContextName);
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public Task NewTaskPickerLengthValidationControl(bool project, bool selected) => WpfThread.Run(async () =>
    {
        LoadResources();
        using var f = new EditFixture();
        int limit = project ? 128 : 50;
        string name = new('N', limit + 1);
        if (selected)
        {
            if (project) f.Account.Projects[0].ProjectName = name;
            else f.Account.Contexts[0].ContextName = name;
        }
        await f.SignIn();
        const string taskName = "New task with oversized input";
        var vm = NewTaskDialog(f, taskName);
        var view = new NewTaskDialogView { DataContext = vm };
        ((IViewAware)vm).AttachView(view, null);
        using var source = Mount(view);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        var picker = Descendants<CollectionPicker>(view).Single(p => p.IsProject == project);
        if (selected) picker.SelectedIndex = 0;
        else Editor(picker).SelectedText = name;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(name, Editor(picker).Text);
        Assert.Equal(selected ? name : null, project ? vm.NewTask!.ProjectName : vm.NewTask!.ContextName);

        vm.ProcessSubmitActionCommand.Execute(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.DoesNotContain(f.Data.GetDataStateTasks()!, task => task.TaskName == taskName);
        Assert.Equal($"Enter up to {limit} characters.", vm.FeedbackMessage);
    });

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public Task FullSelectionPasteAtLimitControl(bool project, bool newTask, bool padded) => WpfThread.Run(async () =>
    {
        LoadResources();
        string name = new('N', project ? 128 : 50);
        var data = new PickerData
        {
            LocalProjects = [new() { Id = 11, ProjectName = project ? name : "Project" }],
            LocalContexts = [new() { Id = 12, ContextName = project ? "Context" : name }]
        };
        var list = new ListBox { DataContext = data };
        list.Items.Add(new TaskItemView { DataContext = data.NewTask });
        FrameworkElement root = newTask ? new NewTaskItemView { DataContext = data } : list;
        using var source = Mount(root);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        var picker = Descendants<CollectionPicker>(root).Single(p => p.IsProject == project);
        Assert.Single(picker.Items);
        Assert.False(Paste(Editor(picker), padded ? $"  {name}  " : name).CommandCancelled);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(name, project ? data.NewTask.ProjectName : data.NewTask.ContextName);
    });

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public Task ShortPaddedTextSelectsUniqueCollection(bool project, bool newTask, bool paste) => WpfThread.Run(async () =>
    {
        LoadResources();
        string name = "Desk";
        var data = new PickerData
        {
            LocalProjects = [new() { Id = 11, ProjectName = project ? name : "Project" }],
            LocalContexts = [new() { Id = 12, ContextName = project ? "Context" : name }]
        };
        var list = new ListBox { DataContext = data };
        list.Items.Add(new TaskItemView { DataContext = data.NewTask });
        FrameworkElement root = newTask ? new NewTaskItemView { DataContext = data } : list;
        using var source = Mount(root);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        var picker = Descendants<CollectionPicker>(root).Single(p => p.IsProject == project);
        Assert.Single(picker.Items);
        var editor = Editor(picker);
        if (paste) Assert.False(Paste(editor, $"  {name}  ").CommandCancelled);
        else
        {
            editor.SelectAll();
            var input = new System.Windows.Input.TextCompositionEventArgs(System.Windows.Input.InputManager.Current.PrimaryKeyboardDevice,
                new System.Windows.Input.TextComposition(System.Windows.Input.InputManager.Current, editor, $"  {name}  "));
            input.RoutedEvent = System.Windows.Input.TextCompositionManager.PreviewTextInputEvent;
            editor.RaiseEvent(input);
            if (!input.Handled) editor.SelectedText = input.Text;
        }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(name, project ? data.NewTask.ProjectName : data.NewTask.ContextName);
    });

    [Fact]
    public Task NewTaskSubmitsOnlyOnceDuringSuccessFeedback() => WpfThread.Run(async () =>
    {
        using var f = new EditFixture();
        await f.SignIn();
        var vm = NewTaskDialog(f, "Only one");
        vm.ProcessSubmitActionCommand.Execute(null);
        Assert.Equal("Task added!", vm.FeedbackMessage);
        vm.ProcessSubmitActionCommand.Execute(null);
        Assert.True(await f.FinalSave(() => Task.FromResult(false), null));
        Assert.Single(f.Account.Tasks, task => task.TaskName == "Only one");
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ExactPaddedNameAndInvalidInputControl(bool project) => WpfThread.Run(async () =>
    {
        LoadResources();
        using var f = new EditFixture();
        if (project)
        {
            f.Account.Projects[0].ProjectName = "Desk";
            f.Account.Projects.Add(new() { Id = 8, UserId = "first", ProjectName = "  Desk  ", OrderIndex = 1 });
        }
        else
        {
            f.Account.Contexts[0].ContextName = "Desk";
            f.Account.Contexts.Add(new() { Id = 8, UserId = "first", ContextName = "  Desk  ", OrderIndex = 1 });
        }
        await f.SignIn();
        var vm = NewTaskDialog(f, "Exact assignment");
        var view = new NewTaskDialogView { DataContext = vm };
        ((IViewAware)vm).AttachView(view, null);
        using var source = Mount(view);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var picker = Descendants<CollectionPicker>(view).Single(p => p.IsProject == project);
        var editor = Editor(picker);
        Assert.False(Paste(editor, "  Desk  ").CommandCancelled);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal("  Desk  ", picker.SelectedValue);
        foreach (var text in new[] { " Desk ", "Unknown", "   " })
        {
            Assert.False(Paste(editor, text).CommandCancelled);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal("  Desk  ", project ? vm.NewTask!.ProjectName : vm.NewTask!.ContextName);
        }
        Assert.True(Paste(editor, new string('X', project ? 129 : 51)).CommandCancelled);
        Assert.False(Paste(editor, "  Desk  ").CommandCancelled);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        vm.ProcessSubmitActionCommand.Execute(null);
        Assert.True(await f.FinalSave(() => Task.FromResult(false), null));
        var saved = Assert.Single(f.Account.Tasks, task => task.TaskName == "Exact assignment");
        Assert.Equal(8, project ? saved.ProjectId : saved.ContextId);
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task ExplicitPickerClearControl(bool project, bool newTask) => WpfThread.Run(async () =>
    {
        LoadResources();
        using var f = new EditFixture();
        await f.SignIn();
        var owner = new InboxViewModel(new EventAggregator(), new AppState { IsAuthenticated = true }, null!,
            f.State, f.Data, f.Helper);
        try
        {
            var row = f.Task();
            var list = new ListBox { DataContext = owner, Items = { new TaskItemView { DataContext = row } } };
            typeof(TaskViewModelBase).GetMethod("OnViewLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(owner, [list]);
            var dialog = NewTaskDialog(f, "Cleared assignment");
            FrameworkElement root = newTask ? new NewTaskItemView { DataContext = dialog } : list;
            using var source = Mount(root);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var picker = Descendants<CollectionPicker>(root).Single(p => p.IsProject == project);
            picker.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.NotNull(picker.SelectedValue);
            ClearText.ClearCommand.Execute(null, Editor(picker));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            if (newTask) dialog.ProcessSubmitActionCommand.Execute(null);
            Assert.True(await f.FinalSave(() => Task.FromResult(false), null));
            var saved = newTask
                ? Assert.Single(f.Account.Tasks, task => task.TaskName == "Cleared assignment")
                : Assert.Single(f.Account.Tasks, task => task.Id == row.Id);
            Assert.Null(project ? saved.ProjectId : saved.ContextId);
        }
        finally
        {
            owner.StopWatchingTaskData();
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SelectingUnsavedCollectionUsesMainAssignmentControl(bool project) => WpfThread.Run(async () =>
    {
        LoadResources();
        using var f = new EditFixture();
        await f.SignIn();
        f.DispatchSyncManually();
        if (project) f.Data.AddProject(new() { ProjectName = "Pending" });
        else f.Data.AddContext(new() { ContextName = "Pending" });
        var owner = new InboxViewModel(new EventAggregator(), new AppState { IsAuthenticated = true }, null!,
            f.State, f.Data, f.Helper);
        try
        {
            var row = f.Task();
            var list = new ListBox { DataContext = owner, Items = { new TaskItemView { DataContext = row } } };
            typeof(TaskViewModelBase).GetMethod("OnViewLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(owner, [list]);
            var dialog = NewTaskDialog(f, "Pending assignment");
            var draft = new NewTaskItemView { DataContext = dialog };
            using var listSource = Mount(list);
            using var draftSource = Mount(draft);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            foreach (var root in new FrameworkElement[] { list, draft })
            {
                var picker = Descendants<CollectionPicker>(root).Single(p => p.IsProject == project);
                picker.SetCurrentValue(ComboBox.SelectedValueProperty, "Pending");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal("Pending", picker.SelectedValue);
            }

            dialog.ProcessSubmitActionCommand.Execute(null);
            Assert.True(await f.FinalSave(() => Task.FromResult(false), null));
            var added = Assert.Single(f.Account.Tasks, task => task.TaskName == "Pending assignment");
            var existing = Assert.Single(f.Account.Tasks, task => task.Id == row.Id);
            var parentId = project ? f.Account.Projects.Single(parent => parent.ProjectName == "Pending").Id
                : f.Account.Contexts.Single(parent => parent.ContextName == "Pending").Id;
            Assert.Equal(parentId, project ? added.ProjectId : added.ContextId);
            Assert.Equal(parentId, project ? existing.ProjectId : existing.ContextId);
        }
        finally
        {
            owner.StopWatchingTaskData();
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ReopeningTaskWithDuplicateParentNamesKeepsSavedAssignment(bool project) => WpfThread.Run(async () =>
    {
        LoadResources();
        using var f = new EditFixture();
        await f.SignIn();
        f.DispatchSyncManually();
        if (project) f.Data.AddProject(new() { ProjectName = "Desk" });
        else f.Data.AddContext(new() { ContextName = "Desk" });
        f.Wire.ReplyBeforeSend = (request, _) =>
        {
            if (request.Method != System.Net.Http.HttpMethod.Post)
                return Task.FromResult<System.Net.HttpStatusCode?>(null);
            var timestamp = DateTimeOffset.Now;
            if (project)
                f.Account.Projects.Add(new() { Id = 9, ProjectName = "Desk", OrderIndex = 1, UserId = "first",
                    ServerLastUpdated = timestamp, ClientLastUpdated = timestamp });
            else
                f.Account.Contexts.Add(new() { Id = 9, ContextName = "Desk", OrderIndex = 1, UserId = "first",
                    ServerLastUpdated = timestamp, ClientLastUpdated = timestamp });
            return Task.FromResult<System.Net.HttpStatusCode?>(System.Net.HttpStatusCode.ServiceUnavailable);
        };
        Assert.False(await f.Sync.TrySync());
        f.Wire.ReplyBeforeSend = null;
        Assert.True(await f.Sync.TrySync());
        f.Data.ResetDataStateOnLogout();
        await f.SignIn();

        IEnumerable<ICollectionDisplayModel> parents = project
            ? f.Data.GetDataStateProjects()!
            : f.Data.GetDataStateContexts()!;
        var choices = parents.Where(parent => parent.Name == "Desk").ToArray();
        Assert.Equal(2, choices.Length);
        using (var assignment = f.Data.CaptureTaskAssignment(f.Task(), project, choices[1].Id))
            f.Admit(assignment);
        Assert.True(await f.Sync.TrySync());
        var row = f.Task();
        int? StoredId()
        {
            var stored = f.Account.Tasks.Single(task => task.Id == row.Id);
            return project ? stored.ProjectId : stored.ContextId;
        }

        Assert.Equal(choices[1].Id, StoredId());
        f.Api.TaskPuts.Clear();
        var owner = new InboxViewModel(new EventAggregator(), new AppState { IsAuthenticated = true }, null!,
            f.State, f.Data, f.Helper);
        try
        {
            var list = new ListBox { DataContext = owner, Items = { new TaskItemView { DataContext = row } } };
            typeof(TaskViewModelBase).GetMethod("OnViewLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(owner, [list]);
            using var source = Mount(list);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(await f.FinalSave(() => Task.FromResult(false), null));
            Assert.Equal(choices[1].Id, StoredId());
            Assert.Empty(f.Api.TaskPuts);
        }
        finally
        {
            owner.StopWatchingTaskData();
        }
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task ANewTaskKeepsItsProjectOrContextWhenItIsRenamedElsewhere(bool project, bool picked) => WpfThread.Run(async () =>
    {
        LoadResources();
        using var f = new EditFixture();
        await f.SignIn();
        f.DispatchSyncManually();
        var name = f.StoredCollectionName(!project);
        // picked in the window, or filled in from the open page
        var vm = picked ? NewTaskDialog(f, "Follows") : NewTaskDialog(f, "Follows", project ? name : null, project ? null : name);
        var view = new NewTaskDialogView { DataContext = vm };
        ((IViewAware)vm).AttachView(view, null);
        using var source = Mount(view);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var picker = Descendants<CollectionPicker>(view).Single(p => p.IsProject == project);
        if (picked) picker.SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
        // with both it stays out of the Inbox
        Descendants<CollectionPicker>(view).Single(p => p.IsProject != project).SetCurrentValue(ComboBox.SelectedIndexProperty, 0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(name, picker.Text);

        var renamed = DateTimeOffset.Now;
        if (project)
        {
            (f.Account.Projects[0].ProjectName, f.Account.Projects[0].ServerLastUpdated) = ("Elsewhere", renamed);
            f.Account.Projects.Add(new() { Id = 5, UserId = "first", ProjectName = name, OrderIndex = 1 });
        }
        else
        {
            (f.Account.Contexts[0].ContextName, f.Account.Contexts[0].ServerLastUpdated) = ("Elsewhere", renamed);
            f.Account.Contexts.Add(new() { Id = 5, UserId = "first", ContextName = name, OrderIndex = 1 });
        }
        Assert.True(await f.Sync.TrySync());
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        vm.ProcessSubmitActionCommand.Execute(null);
        Assert.Equal("Task added!", vm.FeedbackMessage);
        Assert.Equal(name, picker.Text);
        var added = Assert.Single(f.Data.GetDataStateTasks()!, task => task.TaskName == "Follows");
        Assert.Equal(("Elsewhere", null), (project ? added.ProjectName : added.ContextName, added.InboxIndex));
        Assert.True(await f.Sync.TrySync());
        var saved = Assert.Single(f.Account.Tasks, task => task.TaskName == "Follows");
        Assert.Equal((1, 1, null), (saved.ProjectId, saved.ContextId, saved.InboxIndex));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OfTwoWithTheSameNameANewTaskGoesToTheOneThatStillHasIt(bool project) => WpfThread.Run(async () =>
    {
        LoadResources();
        using var f = new EditFixture();
        var name = f.StoredCollectionName(!project);
        if (project) f.Account.Projects.Add(new() { Id = 5, UserId = "first", ProjectName = name, OrderIndex = 1 });
        else f.Account.Contexts.Add(new() { Id = 5, UserId = "first", ContextName = name, OrderIndex = 1 });
        await f.SignIn();
        f.DispatchSyncManually();
        var vm = NewTaskDialog(f, "Follows");
        var view = new NewTaskDialogView { DataContext = vm };
        ((IViewAware)vm).AttachView(view, null);
        using var source = Mount(view);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Descendants<CollectionPicker>(view).Single(p => p.IsProject == project).SetCurrentValue(ComboBox.SelectedIndexProperty, 1);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        if (project) (f.Account.Projects[0].ProjectName, f.Account.Projects[0].ServerLastUpdated) = ("Elsewhere", DateTimeOffset.Now);
        else (f.Account.Contexts[0].ContextName, f.Account.Contexts[0].ServerLastUpdated) = ("Elsewhere", DateTimeOffset.Now);
        Assert.True(await f.Sync.TrySync());
        vm.ProcessSubmitActionCommand.Execute(null);
        Assert.Equal("Task added!", vm.FeedbackMessage);
        Assert.True(await f.Sync.TrySync());
        var saved = Assert.Single(f.Account.Tasks, task => task.TaskName == "Follows");
        Assert.Equal(5, project ? saved.ProjectId : saved.ContextId);
    });

    [Fact]
    public Task NewTaskCanRetryAfterAddThrows() => WpfThread.Run(async () =>
    {
        using var f = new EditFixture();
        await f.SignIn();
        var vm = NewTaskDialog(f, "Retry");
        var submit = typeof(NewTaskDialogViewModel).GetMethod("ProcessSubmitAction",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var helper = typeof(TaskFocusUI.Library.Data.Services.DataService).BaseType!
            .GetField("_dataHelper", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var original = helper.GetValue(f.Data);
        helper.SetValue(f.Data, null);
        try
        {
            await Assert.ThrowsAsync<NullReferenceException>(() => (Task)submit.Invoke(vm, null)!);
        }
        finally
        {
            helper.SetValue(f.Data, original);
        }

        Assert.DoesNotContain(f.Data.GetDataStateTasks()!, task => task.TaskName == "Retry");
        vm.ProcessSubmitActionCommand.Execute(null);
        Assert.Single(f.Data.GetDataStateTasks()!, task => task.TaskName == "Retry");
    });
}
