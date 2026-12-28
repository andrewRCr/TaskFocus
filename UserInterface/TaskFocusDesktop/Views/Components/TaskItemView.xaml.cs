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
using TaskFocusDesktop.Utilities;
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

        private const double NarrowRow = 800;
        private bool? _narrow;

        protected override Size MeasureOverride(Size constraint)
        {
            ShowNarrow(constraint.Width < NarrowRow);
            // a scrolling list keeps its rows as wide as the widest it has seen, so a row asks for no width and takes what there is
            return new(0, base.MeasureOverride(constraint).Height);
        }

        // a narrow row puts project and context on a second line, so that every name stays readable
        private void ShowNarrow(bool narrow)
        {
            if (narrow == _narrow) return;
            _narrow = narrow;
            // the two weights are also the columns' widest sizes in a one-line row
            nameColumn.MaxWidth = narrow ? double.PositiveInfinity : nameColumn.Width.Value;
            collectionsColumn.MaxWidth = narrow ? 0 : collectionsColumn.Width.Value;
            Grid.SetRow(collections, narrow ? 1 : 0);
            Grid.SetColumn(collections, narrow ? 3 : 4);
            Grid.SetColumnSpan(collections, narrow ? 4 : 1);
            collections.Margin = narrow ? new(10, 0, 0, 0) : default;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        // a save can refresh the row while its name is being typed again
        private void RefreshEditor(object? sender, PropertyChangedEventArgs e) =>
            TypedText.KeepDuring(this, () => PropertyChanged?.Invoke(this, e));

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

        private void TaskName_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || sender is not TextBox editor) return;
            e.Handled = true;
            if (editor.GetBindingExpression(TextBox.TextProperty) is not { IsDirty: true } binding) return;

            var caret = editor.CaretIndex;
            binding.UpdateSource();
            if (editor.Text != TaskName) binding.UpdateTarget();
            if (editor.CaretIndex != caret) editor.CaretIndex = Math.Min(caret, editor.Text.Length);
        }

        private void CommitField(string field, object? value)
        {
            if (Row is not { } row) return;
            Owner?.CommitTaskField(row, field, value);
            if (field == nameof(DueDate)) MainTaskItemGrid.Focus();
        }

        private void CollectionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender is not CollectionPicker picker || Row is not { } row ||
                picker.SelectedItem is not ICollectionDisplayModel parent) return;
            if (Owner is { } owner)
            {
                if (parent.Id == (picker.IsProject ? row.ProjectId : row.ContextId) &&
                    (parent.Id != null || parent.Name == (picker.IsProject ? row.ProjectName : row.ContextName))) return;
                owner.CommitTaskAssignment(row, picker.IsProject, parent);
                MainTaskItemGrid.Focus();
            }
            else if (picker.IsProject) row.ProjectName = parent.Name;
            else row.ContextName = parent.Name;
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

    public sealed class CollectionSelectionExtension(bool isProject) : System.Windows.Markup.MarkupExtension, IMultiValueConverter
    {
        public override object ProvideValue(IServiceProvider serviceProvider)
        {
            var binding = new MultiBinding { Mode = BindingMode.OneWay, Converter = this };
            binding.Bindings.Add(new Binding(nameof(ItemsControl.ItemsSource)) { RelativeSource = RelativeSource.Self });
            binding.Bindings.Add(new Binding());
            binding.Bindings.Add(new Binding(isProject ? nameof(TaskDisplayModel.ProjectName) : nameof(TaskDisplayModel.ContextName)));
            return binding.ProvideValue(serviceProvider);
        }

        public object? Convert(object[] values, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        {
            if (values[1] is not TaskDisplayModel row) return null;
            var id = isProject ? row.ProjectId : row.ContextId;
            return (values[0] as System.Collections.IEnumerable)?.OfType<ICollectionDisplayModel>().FirstOrDefault(parent =>
                id.HasValue ? parent.Id == id : parent.Id == null && parent.Name == values[2] as string);
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
