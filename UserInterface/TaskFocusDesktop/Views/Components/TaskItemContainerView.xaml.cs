using MaterialDesignThemes.Wpf;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using TaskFocusDesktop.Commands;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusUI.Library.Models;

[assembly: InternalsVisibleTo("TaskFocusDesktop.Tests")]

namespace TaskFocusDesktop.Views.Components
{
    /// <summary>
    /// interaction logic for TaskItemContainerView.xaml
    /// </summary>
    public partial class TaskItemContainerView : UserControl
    {
        public static readonly DependencyProperty ContainerTasksProperty =
            DependencyProperty.Register("ContainerTasks", typeof(ObservableCollection<TaskDisplayModel>), typeof(TaskItemContainerView), new PropertyMetadata(null));

        public ObservableCollection<TaskDisplayModel> ContainerTasks
        {
            get { return (ObservableCollection<TaskDisplayModel>)GetValue(ContainerTasksProperty); }
            set { SetValue(ContainerTasksProperty, value); }
        }

        public static readonly DependencyProperty IsProjectContainerProperty =
                DependencyProperty.Register("IsProjectContainer", typeof(bool), typeof(TaskItemContainerView), new PropertyMetadata(false));
        
        public bool IsProjectContainer
        {
            get { return (bool)GetValue(IsProjectContainerProperty); }
            set { SetValue(IsProjectContainerProperty, value); }
        }

        public static readonly DependencyProperty IsContextContainerProperty =
        DependencyProperty.Register("IsContextContainer", typeof(bool), typeof(TaskItemContainerView), new PropertyMetadata(false));

        public bool IsContextContainer
        {
            get { return (bool)GetValue(IsContextContainerProperty); }
            set { SetValue(IsContextContainerProperty, value); }
        }

        private ObservableCollection<TaskDisplayModel>? _dragRows;
        private TaskDisplayModel[]? _previousLocalOrder;

        private object? _lastSelection;

        public static readonly DependencyProperty IsDraggingProperty =
            DependencyProperty.Register("IsDragging", typeof(bool), typeof(TaskItemContainerView), new PropertyMetadata(false));

        public bool IsDragging
        {
            get { return (bool)GetValue(IsDraggingProperty); }
            set { SetValue(IsDraggingProperty, value); }
        }

        public static readonly DependencyProperty CanReorderProperty =
            DependencyProperty.Register("CanReorder", typeof(bool), typeof(TaskItemContainerView), new PropertyMetadata(false));

        public bool CanReorder
        {
            get { return (bool)GetValue(CanReorderProperty); }
            set { SetValue(CanReorderProperty, value); }
        }

        public static readonly DependencyProperty OrderingIndexProperty =
            DependencyProperty.Register("OrderingIndex", typeof(string), typeof(TaskItemContainerView), new PropertyMetadata(null));

        public string OrderingIndex
        {
            get { return (string)GetValue(OrderingIndexProperty); }
            set { SetValue(OrderingIndexProperty, value); }
        }

        public static readonly DependencyProperty TaskItemInsertedCommandProperty =
            DependencyProperty.Register("TaskItemInsertedCommand", typeof(RelayCommand), typeof(TaskItemContainerView), new PropertyMetadata(null));

        public int ListBoxHeight
        {
            get { return (int)GetValue(ListBoxHeightProperty); }
            set { SetValue(ListBoxHeightProperty, value); }
        }

        public static readonly DependencyProperty ListBoxHeightProperty =
            DependencyProperty.Register("ListBoxHeight", typeof(int), typeof(TaskItemContainerView), new PropertyMetadata(null));

        public RelayCommand TaskItemInsertedCommand
        {
            get { return (RelayCommand)GetValue(TaskItemInsertedCommandProperty); }
            set { SetValue(TaskItemInsertedCommandProperty, value); }
        }

        public TaskItemContainerView()
        {
            InitializeComponent();

        }

        private void TaskItem_MouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed && sender is FrameworkElement frameworkElement && CanReorder)
            {
                List<Type> typesToIgnore = new() {
                    typeof(CheckBox), typeof(TextBox), typeof(TextBlock), typeof(PackIcon), typeof(DatePicker), typeof(ComboBox), 
                    typeof(Button), typeof(CustomControls.CircularButton), typeof(CalendarDayButton),
                    typeof(CustomControls.CheckBoxButton), typeof(CustomControls.TaskCollectionComboBox), typeof(DatePickerTextBox) };
                string textBoxViewStr = "System.Windows.Controls.TextBoxView"; // internal WPF component; no public API

                // ignore drag if clicked on any controls
                if (typesToIgnore.Contains(e.OriginalSource.GetType()) || e.OriginalSource.ToString() == textBoxViewStr)
                {
                    e.Handled = true;
                    //Debug.WriteLine($"OriginalSourceType = {e.OriginalSource.GetType()}; IGNORED");
                    return;
                }

                object taskItem = frameworkElement.DataContext;
                RunDrag(() => DragDrop.DoDragDrop(frameworkElement,
                    new DataObject(DataFormats.Serializable, taskItem), DragDropEffects.Move));
            }
        }

        internal void RunDrag(Func<DragDropEffects> drag)
        {
            IsDragging = true;
            try { drag(); }
            finally
            {
                // the list background can report Move without a row receiving Drop
                IsDragging = false;
                UndoPreviewInsertTaskItem();
            }
        }

        private void TaskItem_DragEnter(object sender, DragEventArgs e)
        {
            if (sender is FrameworkElement frameworkElement && CanReorder && IsDragging)
            {
                var targetTaskItem = (TaskDisplayModel)frameworkElement.DataContext; // task dropped onto
                var insertedTaskItem = (TaskDisplayModel)e.Data.GetData(DataFormats.Serializable); // dropped task
                PreviewDrag(insertedTaskItem, targetTaskItem);
            }
        }

        internal void PreviewDrag(TaskDisplayModel insertedTaskItem, TaskDisplayModel targetTaskItem)
        {
            var vm = (TaskViewModelBase?)TaskContainerListBox.DataContext;
            var rows = vm?.LocalTasks;
            if (rows == null) return;
            if (_previousLocalOrder == null)
            {
                _dragRows = rows;
                _previousLocalOrder = rows.ToArray();
            }

            if (ReferenceEquals(rows, _dragRows)) PreviewInsertTaskItem(insertedTaskItem, targetTaskItem);
        }

        private void TaskItem_DragLeave(object sender, DragEventArgs e)
        {
            HitTestResult result = VisualTreeHelper.HitTest(TaskContainerListBox, e.GetPosition(TaskContainerListBox));

            if (result == null) 
            { 
                // if dragged out of container entirely, revert local order
                UndoPreviewInsertTaskItem();
            }
        }

        private void TaskItem_Drop(object sender, DragEventArgs e)
        {
            if (sender is FrameworkElement frameworkElement && CanReorder && IsDragging)
            {
                var insertedTaskItem = (TaskDisplayModel)e.Data.GetData(DataFormats.Serializable);
                CompleteDrop(insertedTaskItem);
            }
            else
            {
                IsDragging = false;
                UndoPreviewInsertTaskItem();
            }
        }

        internal void CompleteDrop(TaskDisplayModel insertedTaskItem)
        {
            IsDragging = false;
            var previousOrder = _previousLocalOrder;
            var rows = _dragRows;
            _previousLocalOrder = null;
            _dragRows = null;

            var vm = (TaskViewModelBase?)TaskContainerListBox.DataContext;
            if (vm == null || previousOrder == null || rows == null || vm.LocalTasks != rows ||
                !previousOrder.Contains(insertedTaskItem) || rows.SequenceEqual(previousOrder)) return;

            string orderingIndex = OrderingIndex;
            // a save can rebuild the list before the next row is numbered
            var changes = rows.Select((item, index) => (item, index))
                .Where(change => (int?)change.item[orderingIndex] != change.index).ToArray();
            foreach (var (item, index) in changes)
            {
                vm.SetOrderingIndex(item, orderingIndex, () => item[orderingIndex] = index);
            }
        }

        public void PreviewInsertTaskItem(TaskDisplayModel insertedTaskItem, TaskDisplayModel targetTaskItem)
        {
            if (insertedTaskItem == targetTaskItem) return;

            var items = ((TaskViewModelBase?)TaskContainerListBox.DataContext)?.LocalTasks;
            if (items == null) return;

            int oldIndex = items.IndexOf(insertedTaskItem);
            int nextIndex = items.IndexOf(targetTaskItem);
            if (oldIndex != -1 && nextIndex != -1) items.Move(oldIndex, nextIndex);
        }

        public void UndoPreviewInsertTaskItem()
        {
            var previousOrder = _previousLocalOrder;
            var items = _dragRows;
            _previousLocalOrder = null;
            _dragRows = null;

            var vm = (TaskViewModelBase?)TaskContainerListBox.DataContext;
            if (previousOrder == null || items == null || vm?.LocalTasks != items) return;

            for (int index = 0; index < previousOrder.Length; index++)
            {
                int currentIndex = items.IndexOf(previousOrder[index]);
                if (currentIndex != -1 && currentIndex != index) items.Move(currentIndex, index);
            }
        }

        // when the observable collection LocalTasks is reordered via its Move method (in PreviewInsertTaskItem),
        // moved items are temporarily removed before being re-inserted. when these are also the selected item, WPF
        // will "prematurely" set the SelectedItem to null and selection will not be preserved once the item is
        // re-added at its new index. this workaround preserves that selection.
        private void TaskContainerListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.RemovedItems != null && (e.AddedItems == null || e.AddedItems.Count == 0))
            {
                _lastSelection = e.RemovedItems.OfType<object>().FirstOrDefault()!;
                TaskContainerListBox.SelectedItem = _lastSelection;
            }
        }
    }
}
