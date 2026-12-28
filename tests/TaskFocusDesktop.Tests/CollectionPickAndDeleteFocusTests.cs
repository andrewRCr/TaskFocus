using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using MaterialDesignThemes.Wpf;
using TaskFocusDesktop.CustomControls;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusDesktop.ViewModels.Dialogs;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusDesktop.Views.Components;
using TaskFocusUI.Library.Models;
using Fixture = TaskFocusDesktop.Tests.TypedTextTests.Fixture;
using MainContentView = TaskFocusDesktop.Utilities.ViewCatalog.MainContentView;

namespace TaskFocusDesktop.Tests;

public sealed class CollectionPickAndDeleteFocusTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TheRenamedCollectionStaysPickedWithoutReloadingThePage(bool project) => WpfThread.Run(async () =>
    {
        using var f = await OpenCollection(project);
        var list = CollectionList(f);
        list.SelectedIndex = 1;
        await f.Settle();
        var picked = Assert.IsAssignableFrom<ICollectionDisplayModel>(list.SelectedItem);
        var page = Assert.IsAssignableFrom<TaskViewModelBase>(f.Shell.MainContentPanel);
        Assert.Equal(picked.Name.ToUpper(), Heading(page));
        int selectionChanges = 0;
        page.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(ProjectsViewModel.FocusedProjectId) or nameof(ContextsViewModel.FocusedContextId))
                selectionChanges++;
        };

        var editor = TaskEditor(f);
        await f.Type(editor, "Half typed");
        editor.Select(4, 0);
        var remote = f.Edits.Account;
        var renamedAt = DateTimeOffset.Now.AddMinutes(1);
        if (project)
        {
            var row = remote.Projects.Single(item => item.Id == picked.Id);
            row.ProjectName = "Renamed";
            row.OrderIndex = 2;
            row.ClientLastUpdated = row.ServerLastUpdated = renamedAt;
            var last = remote.Projects.Single(item => item.Id == 3);
            last.OrderIndex = 1;
            last.ClientLastUpdated = last.ServerLastUpdated = renamedAt;
        }
        else
        {
            var row = remote.Contexts.Single(item => item.Id == picked.Id);
            row.ContextName = "Renamed";
            row.OrderIndex = 2;
            row.ClientLastUpdated = row.ServerLastUpdated = renamedAt;
            var last = remote.Contexts.Single(item => item.Id == 3);
            last.OrderIndex = 1;
            last.ClientLastUpdated = last.ServerLastUpdated = renamedAt;
        }

        await WithNewTask(f, async draft =>
        {
            draft.TaskName = "Unfinished new task";
            await f.Sync();
            Assert.Same(draft, Assert.IsType<NewTaskDialogViewModel>(f.Shell.Dialog).NewTask);
            Assert.Equal("Unfinished new task", draft.TaskName);
        });

        Assert.Same(page, f.Shell.MainContentPanel);
        Assert.Equal("RENAMED", Heading(page));
        Assert.Same(editor, TaskEditor(f));
        Assert.Same(editor, Keyboard.FocusedElement);
        Assert.Equal(("Half typed", 4), (editor.Text, editor.SelectionStart));
        Assert.Equal(0, selectionChanges);
        var restored = Assert.IsAssignableFrom<ICollectionDisplayModel>(list.SelectedItem);
        Assert.Equal((picked.Id, "Renamed"), (restored.Id, restored.Name));
        Assert.Same(list.Items[2], restored);
        Assert.True(((ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(restored)).IsSelected);
        await AssertNewTaskCollection(f, project, "Renamed");
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ADeletedCollectionIsNoLongerPicked(bool project) => WpfThread.Run(async () =>
    {
        using var f = await OpenCollection(project);
        var list = CollectionList(f);
        list.SelectedIndex = 1;
        await f.Settle();
        var picked = Assert.IsAssignableFrom<ICollectionDisplayModel>(list.SelectedItem);

        if (project) f.Edits.Account.Projects.RemoveAll(row => row.Id == picked.Id);
        else f.Edits.Account.Contexts.RemoveAll(row => row.Id == picked.Id);
        await f.Sync();

        Assert.Equal(2, list.Items.Count);
        Assert.Null(list.SelectedItem);
        var page = Assert.IsAssignableFrom<TaskViewModelBase>(f.Shell.MainContentPanel);
        Assert.Null(Heading(page));
        await AssertNewTaskCollection(f, project, null);

        list.SelectedIndex = 0;
        await f.Settle();
        Assert.Equal("OTHER", Heading(page));
        await AssertNewTaskCollection(f, project, "Other");
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AClickOnAnUnsavedCollectionDoesNotReplaceTheOpenCollectionOnSync(bool project) => WpfThread.Run(async () =>
    {
        using var f = await OpenCollection(project);
        var list = CollectionList(f);
        list.SelectedIndex = 1;
        await f.Settle();
        var picked = Assert.IsAssignableFrom<ICollectionDisplayModel>(list.SelectedItem);
        var page = Assert.IsAssignableFrom<TaskViewModelBase>(f.Shell.MainContentPanel);

        if (project) Assert.NotNull(f.Edits.Data.AddProject(new() { ProjectName = "Pending" }));
        else Assert.NotNull(f.Edits.Data.AddContext(new() { ContextName = "Pending" }));
        await f.Settle();
        var pending = list.Items.Cast<ICollectionDisplayModel>().Single(row => row.Name == "Pending");
        Assert.Null(pending.Id);
        list.SelectedItem = pending;
        await f.Settle();
        Assert.Equal(picked.Name.ToUpper(), Heading(page));

        await f.Sync();

        var saved = list.Items.Cast<ICollectionDisplayModel>().Single(row => row.Name == "Pending");
        Assert.NotNull(saved.Id);
        Assert.Equal(picked.Id, Assert.IsAssignableFrom<ICollectionDisplayModel>(list.SelectedItem).Id);
        Assert.Equal(picked.Name.ToUpper(), Heading(page));
        await AssertNewTaskCollection(f, project, picked.Name);

        list.SelectedItem = saved;
        await f.Settle();
        Assert.Equal("PENDING", Heading(page));
        await AssertNewTaskCollection(f, project, "Pending");
    });

    [Fact]
    public Task TabbingToDeleteShowsTheIconAndItsCircleUntilFocusLeaves() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Inbox);
        var button = Fixture.Descendants<CircularButton>(f.View(1)).Single(control => control.Command != null);
        var icon = Assert.IsType<Grid>(button.Template.FindName("buttonGrid", button));
        var circle = Assert.IsType<Ellipse>(button.Template.FindName("focusEllipse", button));

        Keyboard.Focus(button);
        Assert.True(button.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous)));
        var previous = Assert.IsAssignableFrom<FrameworkElement>(Keyboard.FocusedElement);
        Assert.NotSame(button, previous);
        await f.Settle();
        Assert.False(icon.IsVisible);

        Assert.True(previous.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
        await f.Settle();
        Assert.Same(button, Keyboard.FocusedElement);
        Assert.True(icon.IsVisible);
        Assert.Equal(button.FocusEllipseHoverColor, circle.Fill);

        Assert.True(button.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous)));
        await f.Settle();
        Assert.False(icon.IsVisible);
    });

    private static async Task<Fixture> OpenCollection(bool project)
    {
        var f = await Fixture.Open(MainContentView.Inbox, account =>
        {
            var task = account.Tasks[0];
            if (project)
            {
                var picked = account.Projects.Single();
                picked.OrderIndex = 1;
                task.ProjectId = picked.Id;
                task.ProjectIndex = 0;
                account.Projects.Add(new() { Id = 2, UserId = "first", OrderIndex = 0, ProjectName = "Other" });
                account.Projects.Add(new() { Id = 3, UserId = "first", OrderIndex = 2, ProjectName = "Last" });
            }
            else
            {
                var picked = account.Contexts.Single();
                picked.OrderIndex = 1;
                task.ContextId = picked.Id;
                task.ContextIndex = 0;
                account.Contexts.Add(new() { Id = 2, UserId = "first", OrderIndex = 0, ContextName = "Other" });
                account.Contexts.Add(new() { Id = 3, UserId = "first", OrderIndex = 2, ContextName = "Last" });
            }
        }, wholeWindow: true);
        try
        {
            await f.Shell.SwitchMainContentView(project ? MainContentView.Projects : MainContentView.Contexts);
            await f.Settle();
            return f;
        }
        catch
        {
            f.Dispose();
            throw;
        }
    }

    private static Task AssertNewTaskCollection(Fixture f, bool project, string? name) =>
        WithNewTask(f, draft =>
        {
            Assert.Equal(name, project ? draft.ProjectName : draft.ContextName);
            return Task.CompletedTask;
        });

    private static async Task WithNewTask(Fixture f, Func<TaskDisplayModel, Task> check)
    {
        var host = Fixture.Descendants<DialogHost>(f.Window)
            .Single(candidate => Equals(candidate.Identifier, WpfThread.ShellHost.Identifier));
        var identifier = host.Identifier;
        host.Identifier = new object();
        try
        {
            var dialog = f.Shell.ShowDialog(ViewCatalog.DialogView.AddNewTaskDialog);
            try
            {
                await check(Assert.IsType<NewTaskDialogViewModel>(f.Shell.Dialog).NewTask!);
            }
            finally
            {
                f.Shell.Close();
                await dialog;
            }
        }
        finally
        {
            host.Identifier = identifier;
        }
    }

    private static TextBox TaskEditor(Fixture f)
    {
        var row = Fixture.Descendants<TaskItemView>(f.Window).Single(item => item.IsVisible);
        return Fixture.Descendants<TextBox>(row).First();
    }

    private static ListBox CollectionList(Fixture f) =>
        Fixture.Descendants<ListBox>(f.Window).Single(list => list.Name == "subNavMenuListBox");

    private static string? Heading(TaskViewModelBase page) => page is ProjectsViewModel project
        ? project.FocusedProjectName
        : Assert.IsType<ContextsViewModel>(page).FocusedContextName;
}
