using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Caliburn.Micro;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusDesktop.Views;
using TaskFocusDesktop.Views.Components;
using TaskFocusUI.Library.Tests;

namespace TaskFocusDesktop.Tests;

public sealed class TaskEditorCommitTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ShellFlushOnlyCommitsAChangedName(bool changed) => WpfThread.Run(async () =>
    {
        LoadResources();
        using var fixture = new EditFixture();
        fixture.Account.Tasks[0].TaskName = "  Remember  ";
        var app = new AppState { IsAuthenticated = true, AppWindowHeight = 800 };
        var model = new InboxViewModel(new EventAggregator(), app, null!,
            fixture.State, fixture.Data, fixture.Helper);
        try
        {
            await fixture.SignIn();
            var row = fixture.Task();
            var view = new TaskItemView { DataContext = row };
            var list = new ListBox { DataContext = model, Items = { view } };
            typeof(TaskViewModelBase).GetMethod("OnViewLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(model, [list]);
            using var source = new HwndSource(new HwndSourceParameters("Task editor")
            {
                WindowStyle = unchecked((int)0x80000000), Width = 1800, Height = 600
            }) { RootVisual = list };
            list.Measure(new Size(1800, 600));
            list.Arrange(new Rect(0, 0, 1800, 600));
            list.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var editor = view.FindDescendant<TextBox>(view);
            Assert.Equal(row.TaskName, editor.Text);
            var due = DateTime.Today.AddDays(5);
            var remote = fixture.Account.Tasks.Single(task => task.Id == row.Id);
            remote.DueDate = due;
            remote.ClientLastUpdated = remote.ServerLastUpdated = DateTimeOffset.Now.AddMinutes(1);
            if (changed) editor.SetCurrentValue(TextBox.TextProperty, "  Keep the date  ");
            Assert.Empty(fixture.QueuedWrites(row.DataType));

            Keyboard.Focus(editor);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Same(editor, Keyboard.FocusedElement);
            var shell = (ShellView)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ShellView));
            shell.CommitFocusedEditor();
            Assert.True(await fixture.FinalSave(() => Task.FromResult(false), null));
            var stored = fixture.Account.Tasks.Single(task => task.Id == row.Id);
            Assert.Equal((changed ? "Keep the date" : "  Remember  ", due), (stored.TaskName, stored.DueDate));
            Assert.Equal(changed ? 1 : 0, fixture.Api.TaskPuts.Count);
        }
        finally
        {
            model.StopWatchingTaskData();
        }
    });

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public Task ANameLeftEmptyShowsTheOldNameAgain(string blank) => WpfThread.Run(async () =>
    {
        LoadResources();
        using var fixture = new EditFixture();
        var app = new AppState { IsAuthenticated = true, AppWindowHeight = 800 };
        var model = new InboxViewModel(new EventAggregator(), app, null!,
            fixture.State, fixture.Data, fixture.Helper);
        try
        {
            await fixture.SignIn();
            var row = fixture.Task();
            var name = row.TaskName;
            var view = new TaskItemView { DataContext = row };
            var list = new ListBox { DataContext = model, Items = { view } };
            using var source = new HwndSource(new HwndSourceParameters("Task editor")
            {
                WindowStyle = unchecked((int)0x80000000), Width = 1800, Height = 600
            }) { RootVisual = list };
            list.Measure(new Size(1800, 600));
            list.Arrange(new Rect(0, 0, 1800, 600));
            list.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var editor = view.FindDescendant<TextBox>(view);
            Keyboard.Focus(editor);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Same(editor, Keyboard.FocusedElement);
            editor.SetCurrentValue(TextBox.TextProperty, blank);
            editor.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            Assert.Equal(name, row.TaskName);
            Assert.Equal(name, editor.Text);
            Assert.Empty(fixture.QueuedWrites(row.DataType));
        }
        finally
        {
            model.StopWatchingTaskData();
        }
    });

    [Fact]
    public Task CompletedTasksAreListedOldestFirst() => WpfThread.Run(async () =>
    {
        using var fixture = new EditFixture();
        var today = DateTime.UtcNow.Date;
        fixture.Account.Tasks.Clear();
        foreach (var (id, days) in new[] { (1, 2), (2, 5), (3, 1) })
            fixture.Account.Tasks.Add(new()
            {
                Id = id, UserId = "first", TaskName = $"Task {id}", Completed = true, DateCompleted = today.AddDays(-days)
            });
        await fixture.SignIn();
        var model = new CompletedViewModel(new EventAggregator(), new AppState { IsAuthenticated = true, AppWindowHeight = 800 },
            null!, fixture.State, fixture.Data, fixture.Helper);
        try
        {
            typeof(CompletedViewModel).GetMethod("LoadLocalTaskData", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(model, null);
            Assert.Equal([2, 1, 3], model.CompletedTasks!.Select(task => task.Id!.Value));
        }
        finally
        {
            model.StopWatchingTaskData();
        }
    });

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
}
