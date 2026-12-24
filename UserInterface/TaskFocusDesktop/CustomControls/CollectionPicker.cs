using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MaterialDesignThemes.Wpf;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.CustomControls;

public class CollectionPicker : ComboBox
{
    public bool IsProject { get; set; }
    internal bool HasTyping => Text != ((SelectedItem as ICollectionDisplayModel)?.Name ?? string.Empty);
    internal string? NameError => HintAssist.GetHelperText(this) is string { Length: > 0 } error ? error : null;

    public CollectionPicker()
    {
        // WPF text search can rewrite the editor before the raw spelling can be matched
        IsTextSearchEnabled = false;
        DataObject.AddPastingHandler(this, OnPasting);
        IsKeyboardFocusWithinChanged += (_, _) => { if (!IsKeyboardFocusWithin && !IsDropDownOpen) CommitText(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter && !IsDropDownOpen) CommitText(); };
    }

    private void CommitText()
    {
        if (NameError == null && Text != (SelectedItem as ICollectionDisplayModel)?.Name &&
            CollectionNames.ResolvePickerText(Items.OfType<ICollectionDisplayModel>(), Text, IsProject) is { } row)
            SetCurrentValue(SelectedItemProperty, row);
    }

    protected override void OnPreviewTextInput(TextCompositionEventArgs e)
    {
        base.OnPreviewTextInput(e);
        if (e.OriginalSource is TextBox box && RejectInsertion(box, e.Text)) e.Handled = true;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property != TextProperty) return;
        HintAssist.SetHelperText(this, string.Empty);
        if (!IsKeyboardFocusWithin) Dispatcher.InvokeAsync(CommitText, DispatcherPriority.DataBind);
    }

    private void OnPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.OriginalSource is not TextBox box || e.DataObject.GetData(DataFormats.UnicodeText) is not string text) return;
        if (RejectInsertion(box, text)) e.CancelCommand();
    }

    private bool RejectInsertion(TextBox box, string text)
    {
        var proposed = box.Text.Remove(box.SelectionStart, box.SelectionLength).Insert(box.SelectionStart, text);
        var error = CollectionNames.LengthError(proposed, IsProject);
        HintAssist.SetHelperText(this, error ?? string.Empty);
        return error != null;
    }
}
