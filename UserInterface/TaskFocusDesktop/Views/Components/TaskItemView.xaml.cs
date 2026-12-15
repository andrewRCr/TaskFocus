using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;
using MaterialDesignThemes.Wpf.Internal;
using TaskFocusDesktop.CustomControls;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.Views.Components
{
    /// <summary>
    /// interaction logic for TaskItemView.xaml
    /// </summary>
    public partial class TaskItemView : UserControl, INotifyPropertyChanged
    {
        public TaskItemView()
        {
            InitializeComponent();
            CommandManager.AddPreviewExecutedHandler(this, CollectionComboBox_Clear);
            DataContextChanged += (_, args) =>
            {
                if (args.OldValue is TaskDisplayModel old) PropertyChangedEventManager.RemoveHandler(old, RefreshEditor, string.Empty);
                if (args.NewValue is TaskDisplayModel row) PropertyChangedEventManager.AddHandler(row, RefreshEditor, string.Empty);
                RefreshEditor(this, new(string.Empty));
            };
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        private void RefreshEditor(object? sender, PropertyChangedEventArgs e) => PropertyChanged?.Invoke(this, e);

        private TaskDisplayModel? Row => DataContext as TaskDisplayModel;
        private TaskViewModelBase? Owner => FindAncestor<ListBox>(this)?.DataContext as TaskViewModelBase;

        private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
        {
            for (; element is Visual; element = VisualTreeHelper.GetParent(element))
                if (element is T match) return match;
            return null;
        }

        public string? TaskName
        {
            get => Row?.TaskName;
            set { if (value != TaskName) CommitField(nameof(TaskName), value); }
        }
        public DateTime? DueDate { get => Row?.DueDate; set => CommitField(nameof(DueDate), value); }
        public bool Starred { get => Row?.Starred == true; set => CommitField(nameof(Starred), value); }
        public bool Completed { get => Row?.Completed == true; set => CommitField(nameof(Completed), value); }
        public string? ProjectName { get => Row?.ProjectName; set => SelectAssignment(true, value); }
        public string? ContextName { get => Row?.ContextName; set => SelectAssignment(false, value); }

        private void CommitField(string field, object? value)
        {
            if (Row is not { } row) return;
            Owner?.CommitTaskField(row, field, value);
            if (field == nameof(DueDate)) MainTaskItemGrid.Focus();
        }

        private void SelectAssignment(bool project, string? name)
        {
            if (Row is not { } row || name == null) return;
            if (Owner is { } owner)
            {
                ICollectionDisplayModel? parent = project
                    ? owner.LocalProjects?.FirstOrDefault(item => item.ProjectName == name)
                    : owner.LocalContexts?.FirstOrDefault(item => item.ContextName == name);
                if (parent == null) return;
                owner.CommitTaskAssignment(row, project, parent);
                MainTaskItemGrid.Focus();
            }
            else if (project) row.ProjectName = name;
            else row.ContextName = name;
        }

        private void CollectionComboBox_Clear(object sender, ExecutedRoutedEventArgs e)
        {
            if (e.Command == ClearText.ClearCommand && Row is { } row &&
                FindAncestor<CollectionPicker>(e.OriginalSource as DependencyObject) is { } picker)
                Owner?.CommitTaskAssignment(row, picker.IsProject, null);
        }

        private childItem FindVisualChild<childItem>(DependencyObject obj) where childItem : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(obj); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(obj, i);
                if (child != null && child is childItem)
                    return (childItem)child;
                else
                {
                    childItem childOfChild = FindVisualChild<childItem>(child);
                    if (childOfChild != null)
                        return childOfChild;
                }
            }
            return null;
        }

        public T FindDescendant<T>(DependencyObject obj) where T : DependencyObject
        {
            if (obj is T)
                return obj as T;

            int childrenCount = VisualTreeHelper.GetChildrenCount(obj);
            if (childrenCount < 1)
                return null;

            for (int i = 0; i < childrenCount; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(obj, i);
                if (child is T)
                    return child as T;
            }

            for (int i = 0; i < childrenCount; i++)
            {
                DependencyObject child = FindDescendant<T>(VisualTreeHelper.GetChild(obj, i));
                if (child != null && child is T)
                    return child as T;
            }

            return null;
        }

        private void CollectionComboBox_DropDownClosed(object sender, EventArgs e)
        {
            if (sender is DependencyObject dependencyObject)
            {
                this.MainTaskItemGrid.Focus();
            }
        }
    }
}
