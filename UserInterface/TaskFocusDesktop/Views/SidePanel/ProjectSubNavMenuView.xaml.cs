using MaterialDesignThemes.Wpf;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TaskFocusDesktop.Commands;
using TaskFocusDesktop.ViewModels.SidePanel;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.Views.SidePanel
{
    /// <summary>
    /// interaction logic for ProjectSubNavMenuView.xaml
    /// </summary>
    public partial class ProjectSubNavMenuView : UserControl
    {
        private ObservableCollection<ProjectDisplayModel>? _dragRows;
        private ProjectDisplayModel[]? _previousLocalOrder;

        private object? _lastSelection;

        public static readonly DependencyProperty IsDraggingProperty =
            DependencyProperty.Register("IsDragging", typeof(bool), typeof(ProjectSubNavMenuView), new PropertyMetadata(false));

        public bool IsDragging
        {
            get { return (bool)GetValue(IsDraggingProperty); }
            set { SetValue(IsDraggingProperty, value); }
        }

        public ProjectSubNavMenuView()
        {
            InitializeComponent();
            IsEnabledChanged += CancelDragWhenDisabled;
        }

        private void CancelDragWhenDisabled(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsEnabled || !IsDragging) return;

            IsDragging = false;
            UndoPreviewInsertProjectItem();
        }

        private void ListItemTextBlock_SelectParentListBoxItem(object sender, RoutedEventArgs e)
        {
            var textBlock = sender as TextBlock;
            var parent = VisualTreeHelper.GetParent(textBlock);
            while (!(parent is ListBoxItem))
            {
                parent = VisualTreeHelper.GetParent(parent);
            }

            var item = parent as ListBoxItem;
            if (item != null)
            {
                var project = (ProjectDisplayModel)item.DataContext;
                var vm = (ProjectSubNavMenuViewModel)subNavMenuListBox.DataContext;
                vm.SelectedProject = project;
                item.IsSelected = true;
            }
        }

        private void ListItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var item = sender as ListBoxItem;
            if (item != null)
            {
                var project = (ProjectDisplayModel)item.DataContext;
                var vm = (ProjectSubNavMenuViewModel)subNavMenuListBox.DataContext;

                if (item.IsSelected && vm.SelectedProject == project)
                {
                    ContextMenu? cm = FindResource("collectionEditContextMenu") as ContextMenu;
                    if (cm != null)
                    {
                        cm.PlacementTarget = sender as ListBoxItem;
                        cm.IsOpen = true;
                    }
                }
                else if (vm.SelectedProject == project)
                {
                    item.IsSelected = true;

                    ContextMenu? cm = FindResource("collectionEditContextMenu") as ContextMenu;
                    if (cm != null)
                    {
                        cm.PlacementTarget = sender as ListBoxItem;
                        cm.IsOpen = true;
                    }
                }
                else
                {
                    vm.SelectedProject = project;
                    item.IsSelected = true;
                }
            }
        }

        private void ListItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var item = sender as ListBoxItem;
            if (item != null)
            {
                List<Type> typesToIgnore = new() {
                     typeof(PackIcon), typeof(Grid) };

                // ignore if sent from editMenuButtonGrid (will be handled by its own event handler)
                if (typesToIgnore.Contains(e.Source.GetType()))
                {
                    return;
                }

                var project = (ProjectDisplayModel)item.DataContext;
                var vm = (ProjectSubNavMenuViewModel)subNavMenuListBox.DataContext;
                vm.SelectedProject = project;
                item.IsSelected = true;
            }
        }

        private void editMenuButtonGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var buttonGrid = sender as Grid;
            if (buttonGrid == null) { return; }

            buttonGrid.Visibility = Visibility.Visible;

            var parent = VisualTreeHelper.GetParent(buttonGrid);
            while (!(parent is ListBoxItem))
            {
                parent = VisualTreeHelper.GetParent(parent);
            }

            var item = parent as ListBoxItem;
            if (item != null)
            {
                var project = (ProjectDisplayModel)item.DataContext;
                var vm = (ProjectSubNavMenuViewModel)subNavMenuListBox.DataContext;

                if (item.IsSelected && vm.SelectedProject == project)
                {
                    ContextMenu? cm = FindResource("collectionEditContextMenu") as ContextMenu;
                    if (cm != null)
                    {
                        cm.PlacementTarget = sender as ListBoxItem;
                        cm.IsOpen = true;
                    }
                }
                else if (vm.SelectedProject == project)
                {
                    item.IsSelected = true;

                    ContextMenu? cm = FindResource("collectionEditContextMenu") as ContextMenu;
                    if (cm != null)
                    {
                        cm.PlacementTarget = sender as ListBoxItem;
                        cm.IsOpen = true;
                    }
                }
                else
                {
                    vm.SelectedProject = project;
                    item.IsSelected = true;
                }
            }
        }

        private void StackPanel_MouseEnter(object sender, MouseEventArgs e)
        {
            this.addNewProjectText.Visibility = Visibility.Visible;
        }

        private void StackPanel_MouseLeave(object sender, MouseEventArgs e)
        {
            this.addNewProjectText.Visibility = Visibility.Hidden;
        }

        private void ListItem_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (IsEnabled && e.LeftButton == MouseButtonState.Pressed && sender is FrameworkElement frameworkElement)
            {
                object projectItem = frameworkElement.DataContext;
                RunDrag(() => DragDrop.DoDragDrop(frameworkElement,
                    new DataObject(DataFormats.Serializable, projectItem), DragDropEffects.Move));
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
                UndoPreviewInsertProjectItem();
            }
        }

        private void ListItem_PreviewDragEnter(object sender, DragEventArgs e)
        {
            if (!IsEnabled || !IsDragging) return;

            if (sender is FrameworkElement frameworkElement)
            {
                var targetProjectItem = (ProjectDisplayModel)frameworkElement.DataContext; // task dropped onto
                var insertedProjectItem = (ProjectDisplayModel)e.Data.GetData(DataFormats.Serializable); // dropped task
                PreviewDrag(insertedProjectItem, targetProjectItem);
            }
        }

        internal void PreviewDrag(ProjectDisplayModel insertedProjectItem, ProjectDisplayModel targetProjectItem)
        {
            var vm = (ProjectSubNavMenuViewModel?)subNavMenuListBox.DataContext;
            var rows = vm?.LocalProjects;
            if (rows == null) return;
            if (_previousLocalOrder == null)
            {
                _dragRows = rows;
                _previousLocalOrder = rows.ToArray();
            }

            if (ReferenceEquals(rows, _dragRows)) PreviewInsertProjectItem(insertedProjectItem, targetProjectItem);
        }

        private void ListItem_PreviewDragLeave(object sender, DragEventArgs e)
        {
            HitTestResult result = VisualTreeHelper.HitTest(subNavMenuListBox, e.GetPosition(subNavMenuListBox));

            if (result == null)
            {
                // if dragged out of container entirely, revert local order
                UndoPreviewInsertProjectItem();
            }
        }

        private void ListItem_PreviewDrop(object sender, DragEventArgs e)
        {
            if (!IsEnabled || !IsDragging || _previousLocalOrder == null)
            {
                UndoPreviewInsertProjectItem();
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }

            if (sender is FrameworkElement frameworkElement)
            {
                var insertedProjectItem = (ProjectDisplayModel)e.Data.GetData(DataFormats.Serializable);
                CompleteDrop(insertedProjectItem);
            }
        }

        internal void CompleteDrop(ProjectDisplayModel insertedProjectItem)
        {
            IsDragging = false;
            var previousOrder = _previousLocalOrder;
            var rows = _dragRows;
            _previousLocalOrder = null;
            _dragRows = null;

            var vm = (ProjectSubNavMenuViewModel?)subNavMenuListBox.DataContext;
            if (vm == null || previousOrder == null || rows == null || vm.LocalProjects != rows ||
                !previousOrder.Contains(insertedProjectItem) || rows.SequenceEqual(previousOrder)) return;

            // a save can rebuild the list before the next row is numbered
            var changes = rows.Select((item, index) => (item, index))
                .Where(change => change.item.OrderIndex != change.index).ToArray();
            foreach (var (item, index) in changes)
            {
                vm.SetOrderingIndex(item, nameof(ProjectDisplayModel.OrderIndex), () => item.OrderIndex = index);
            }
        }

        public void PreviewInsertProjectItem(ProjectDisplayModel insertedProjectItem, ProjectDisplayModel targetProjectItem)
        {
            if (insertedProjectItem == targetProjectItem) return;

            var items = ((ProjectSubNavMenuViewModel?)subNavMenuListBox.DataContext)?.LocalProjects;
            if (items == null) return;

            int oldIndex = items.IndexOf(insertedProjectItem);
            int nextIndex = items.IndexOf(targetProjectItem);
            if (oldIndex != -1 && nextIndex != -1) items.Move(oldIndex, nextIndex);
        }

        public void UndoPreviewInsertProjectItem()
        {
            var previousOrder = _previousLocalOrder;
            var items = _dragRows;
            _previousLocalOrder = null;
            _dragRows = null;

            var vm = (ProjectSubNavMenuViewModel?)subNavMenuListBox.DataContext;
            if (previousOrder == null || items == null || vm?.LocalProjects != items) return;

            for (int index = 0; index < previousOrder.Length; index++)
            {
                int currentIndex = items.IndexOf(previousOrder[index]);
                if (currentIndex != -1 && currentIndex != index) items.Move(currentIndex, index);
            }
        }

        // when the observable collection LocalProjects is reordered via its Move method (in PreviewInsertProjectItem),
        // moved items are temporarily removed before being re-inserted. when these are also the selected item, WPF
        // will "prematurely" set the SelectedItem to null and selection will not be preserved once the item is
        // re-added at its new index. this workaround preserves that selection.
        private void subNavMenuListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e.RemovedItems != null && (e.AddedItems == null || e.AddedItems.Count == 0))
            {
                _lastSelection = e.RemovedItems.OfType<object>().FirstOrDefault()!;
                subNavMenuListBox.SelectedItem = _lastSelection;
            }
        }
    }
}
