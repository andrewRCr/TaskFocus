using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusDesktop.Views.Components;
using TaskFocusDesktop.Views.SidePanel;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.Tests;

internal sealed class DragList
{
    private readonly ListBox _list;
    private readonly Action<ISyncableData, ISyncableData> _hover;
    private readonly Action<ISyncableData> _drop;
    private readonly Action<Func<DragDropEffects>> _runDrag;

    internal UserControl View { get; }
    internal TaskViewModelBase Model { get; }
    internal bool IsDragging => (bool)View.GetValue(IsDraggingProperty());
    internal ISyncableData[] Rows => _list.Items.Cast<ISyncableData>().ToArray();

    internal DragList(ListKind kind, TaskViewModelBase model)
    {
        Model = model;
        switch (kind)
        {
            case ListKind.Projects:
                var projects = new ProjectSubNavMenuView { DataContext = model };
                View = projects;
                _list = (ListBox)projects.FindName("subNavMenuListBox");
                _hover = (source, target) => projects.PreviewDrag((ProjectDisplayModel)source, (ProjectDisplayModel)target);
                _drop = source => projects.CompleteDrop((ProjectDisplayModel)source);
                _runDrag = projects.RunDrag;
                break;
            case ListKind.Contexts:
                var contexts = new ContextSubNavMenuView { DataContext = model };
                View = contexts;
                _list = (ListBox)contexts.FindName("subNavMenuListBox");
                _hover = (source, target) => contexts.PreviewDrag((ContextDisplayModel)source, (ContextDisplayModel)target);
                _drop = source => contexts.CompleteDrop((ContextDisplayModel)source);
                _runDrag = contexts.RunDrag;
                break;
            default:
                var tasks = new TaskItemContainerView
                {
                    DataContext = model,
                    CanReorder = true,
                    OrderingIndex = model.OrderingIndex!,
                    IsProjectContainer = kind == ListKind.ProjectTasks,
                    IsContextContainer = kind == ListKind.ContextTasks
                };
                tasks.SetBinding(TaskItemContainerView.ContainerTasksProperty, nameof(TaskViewModelBase.LocalTasks));
                View = tasks;
                _list = (ListBox)tasks.FindName("TaskContainerListBox");
                _hover = (source, target) => tasks.PreviewDrag((TaskDisplayModel)source, (TaskDisplayModel)target);
                _drop = source => tasks.CompleteDrop((TaskDisplayModel)source);
                _runDrag = tasks.RunDrag;
                break;
        }
        Assert.Same(model, _list.DataContext);
    }

    internal async Task WaitForRows(ListKind kind)
    {
        try
        {
            var cancellation = TestContext.Current.CancellationToken;
            var bind = _list.Dispatcher.InvokeAsync(() =>
            {
                IEnumerable? expected = kind switch
                {
                    ListKind.Projects => Model.LocalProjects,
                    ListKind.Contexts => Model.LocalContexts,
                    _ => Model.LocalTasks
                };
                Assert.True(expected != null && ReferenceEquals(expected, _list.ItemsSource),
                    $"The {kind} list did not bind its ItemsSource after the WPF dispatcher reached ContextIdle.");
            }, DispatcherPriority.ContextIdle, cancellation);
            await bind.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation);
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException($"The WPF dispatcher did not reach ContextIdle while binding the {kind} list.", error);
        }
    }

    internal void EndWithoutRowDrop(Action preview, bool reportedMove) => _runDrag(() =>
    {
        preview();
        return reportedMove ? DragDropEffects.Move : DragDropEffects.None;
    });

    internal ISyncableData Hover(int source, int target)
    {
        var rows = Rows;
        View.SetCurrentValue(IsDraggingProperty(), true);
        _hover(rows[source], rows[target]);
        return rows[source];
    }

    // the drag's own cleanup also runs after a row has taken the drop
    internal void Drop(ISyncableData source) => _runDrag(() =>
    {
        _drop(source);
        return DragDropEffects.Move;
    });

    private DependencyProperty IsDraggingProperty() => View switch
    {
        ProjectSubNavMenuView => ProjectSubNavMenuView.IsDraggingProperty,
        ContextSubNavMenuView => ContextSubNavMenuView.IsDraggingProperty,
        _ => TaskItemContainerView.IsDraggingProperty
    };
}
