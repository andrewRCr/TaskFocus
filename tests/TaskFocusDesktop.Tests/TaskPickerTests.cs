using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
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

    private static NewTaskDialogViewModel NewTaskDialog(EditFixture f, string taskName)
    {
        var vm = new NewTaskDialogViewModel(new EventAggregator(), new AppState { IsAuthenticated = true }, null!,
            f.State, f.Data, f.Helper);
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
    public Task NewTaskSubmitsAfterRecoveringFromRejectedPaste(bool project, bool empty) => WpfThread.Run(async () =>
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
    public Task NewTaskValidatesCurrentPickerTextAndSelection(bool project, bool selected) => WpfThread.Run(async () =>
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
    public Task ExactLimitPasteSelectsExistingCollection(bool project, bool newTask, bool padded) => WpfThread.Run(async () =>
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
}
