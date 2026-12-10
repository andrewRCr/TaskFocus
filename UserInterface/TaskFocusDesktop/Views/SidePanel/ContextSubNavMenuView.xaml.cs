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
using TaskFocusDesktop.ViewModels.SidePanel;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.Views.SidePanel
{
    /// <summary>
    /// interaction logic for ContextSubNavMenu.xaml
    /// </summary>
    public partial class ContextSubNavMenuView : UserControl
    {
        private ObservableCollection<ContextDisplayModel>? _dragRows;
        private ContextDisplayModel[]? _previousLocalOrder;

        private object? _lastSelection;

        public static readonly DependencyProperty IsDraggingProperty =
            DependencyProperty.Register("IsDragging", typeof(bool), typeof(ContextSubNavMenuView), new PropertyMetadata(false));

        public bool IsDragging
        {
            get { return (bool)GetValue(IsDraggingProperty); }
            set { SetValue(IsDraggingProperty, value); }
        }

        public ContextSubNavMenuView()
        {
            InitializeComponent();
            IsEnabledChanged += CancelDragWhenDisabled;
        }

        private void CancelDragWhenDisabled(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsEnabled || !IsDragging) return;

            IsDragging = false;
            UndoPreviewInsertContextItem();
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
                var context = (ContextDisplayModel)item.DataContext;
                var vm = (ContextSubNavMenuViewModel)subNavMenuListBox.DataContext;
                vm.SelectedContext = context;
                item.IsSelected = true;
            }
        }

        private void ListItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var item = sender as ListBoxItem;
            if (item != null)
            {
                var context = (ContextDisplayModel)item.DataContext;
                var vm = (ContextSubNavMenuViewModel)subNavMenuListBox.DataContext;

                if (item.IsSelected && vm.SelectedContext == context)
                {
                    ContextMenu? cm = FindResource("collectionEditContextMenu") as ContextMenu;
                    if (cm != null)
                    {
                        cm.PlacementTarget = sender as ListBoxItem;
                        cm.IsOpen = true;
                    }
                }
                else if (vm.SelectedContext == context)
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
                    vm.SelectedContext = context;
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

                var context = (ContextDisplayModel)item.DataContext;
                var vm = (ContextSubNavMenuViewModel)subNavMenuListBox.DataContext;
                vm.SelectedContext = context;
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
                var context = (ContextDisplayModel)item.DataContext;
                var vm = (ContextSubNavMenuViewModel)subNavMenuListBox.DataContext;

                if (item.IsSelected && vm.SelectedContext == context)
                {
                    ContextMenu? cm = FindResource("collectionEditContextMenu") as ContextMenu;
                    if (cm != null)
                    {
                        cm.PlacementTarget = sender as ListBoxItem;
                        cm.IsOpen = true;
                    }
                }
                else if (vm.SelectedContext == context)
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
                    vm.SelectedContext = context;
                    item.IsSelected = true;
                }
            }
        }

        private void StackPanel_MouseEnter(object sender, MouseEventArgs e)
        {
            this.addNewContextText.Visibility = Visibility.Visible;
        }

        private void StackPanel_MouseLeave(object sender, MouseEventArgs e)
        {
            this.addNewContextText.Visibility = Visibility.Hidden;
        }

        private void ListItem_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (IsEnabled && e.LeftButton == MouseButtonState.Pressed && sender is FrameworkElement frameworkElement)
            {
                object contextItem = frameworkElement.DataContext;
                RunDrag(() => DragDrop.DoDragDrop(frameworkElement,
                    new DataObject(DataFormats.Serializable, contextItem), DragDropEffects.Move));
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
                UndoPreviewInsertContextItem();
            }
        }

        private void ListItem_PreviewDragEnter(object sender, DragEventArgs e)
        {
            if (!IsEnabled || !IsDragging) return;

            if (sender is FrameworkElement frameworkElement)
            {
                var targetContextItem = (ContextDisplayModel)frameworkElement.DataContext; // task dropped onto
                var insertedContextItem = (ContextDisplayModel)e.Data.GetData(DataFormats.Serializable); // dropped task
                PreviewDrag(insertedContextItem, targetContextItem);
            }
        }

        internal void PreviewDrag(ContextDisplayModel insertedContextItem, ContextDisplayModel targetContextItem)
        {
            var vm = (ContextSubNavMenuViewModel?)subNavMenuListBox.DataContext;
            var rows = vm?.LocalContexts;
            if (rows == null) return;
            if (_previousLocalOrder == null)
            {
                _dragRows = rows;
                _previousLocalOrder = rows.ToArray();
            }

            if (ReferenceEquals(rows, _dragRows)) PreviewInsertContextItem(insertedContextItem, targetContextItem);
        }

        private void ListItem_PreviewDragLeave(object sender, DragEventArgs e)
        {
            HitTestResult result = VisualTreeHelper.HitTest(subNavMenuListBox, e.GetPosition(subNavMenuListBox));

            if (result == null)
            {
                // if dragged out of container entirely, revert local order
                UndoPreviewInsertContextItem();
            }
        }

        private void ListItem_PreviewDrop(object sender, DragEventArgs e)
        {
            if (!IsEnabled || !IsDragging || _previousLocalOrder == null)
            {
                UndoPreviewInsertContextItem();
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }

            if (sender is FrameworkElement frameworkElement)
            {
                var insertedContextItem = (ContextDisplayModel)e.Data.GetData(DataFormats.Serializable);
                CompleteDrop(insertedContextItem);
            }
        }

        internal void CompleteDrop(ContextDisplayModel insertedContextItem)
        {
            IsDragging = false;
            var previousOrder = _previousLocalOrder;
            var rows = _dragRows;
            _previousLocalOrder = null;
            _dragRows = null;

            var vm = (ContextSubNavMenuViewModel?)subNavMenuListBox.DataContext;
            if (vm == null || previousOrder == null || rows == null || vm.LocalContexts != rows ||
                !previousOrder.Contains(insertedContextItem) || rows.SequenceEqual(previousOrder)) return;

            // a save can rebuild the list before the next row is numbered
            var changes = rows.Select((item, index) => (item, index))
                .Where(change => change.item.OrderIndex != change.index).ToArray();
            foreach (var (item, index) in changes)
            {
                vm.SetOrderingIndex(item, nameof(ContextDisplayModel.OrderIndex), () => item.OrderIndex = index);
            }
        }

        public void PreviewInsertContextItem(ContextDisplayModel insertedContextItem, ContextDisplayModel targetContextItem)
        {
            if (insertedContextItem == targetContextItem) return;

            var items = ((ContextSubNavMenuViewModel?)subNavMenuListBox.DataContext)?.LocalContexts;
            if (items == null) return;

            int oldIndex = items.IndexOf(insertedContextItem);
            int nextIndex = items.IndexOf(targetContextItem);
            if (oldIndex != -1 && nextIndex != -1) items.Move(oldIndex, nextIndex);
        }

        public void UndoPreviewInsertContextItem()
        {
            var previousOrder = _previousLocalOrder;
            var items = _dragRows;
            _previousLocalOrder = null;
            _dragRows = null;

            var vm = (ContextSubNavMenuViewModel?)subNavMenuListBox.DataContext;
            if (previousOrder == null || items == null || vm?.LocalContexts != items) return;

            for (int index = 0; index < previousOrder.Length; index++)
            {
                int currentIndex = items.IndexOf(previousOrder[index]);
                if (currentIndex != -1 && currentIndex != index) items.Move(currentIndex, index);
            }
        }

        // when the observable collection LocalContexts is reordered via its Move method (in PreviewInsertContextItem),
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
