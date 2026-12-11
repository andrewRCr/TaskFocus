using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MaterialDesignThemes.Wpf;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.CustomControls;

public class CollectionPicker : ComboBox
{
    public bool IsProject { get; set; }
    internal string? NameError => HintAssist.GetHelperText(this) is string { Length: > 0 } error ? error : null;

    public CollectionPicker() => DataObject.AddPastingHandler(this, OnPasting);

    protected override void OnPreviewTextInput(TextCompositionEventArgs e)
    {
        base.OnPreviewTextInput(e);
        if (e.OriginalSource is TextBox box && RejectInsertion(box, e.Text)) e.Handled = true;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == TextProperty) HintAssist.SetHelperText(this, string.Empty);
    }

    private void OnPasting(object sender, DataObjectPastingEventArgs e)
    {
        if (e.OriginalSource is not TextBox box || e.DataObject.GetData(DataFormats.UnicodeText) is not string text) return;
        if (RejectInsertion(box, text))
        {
            e.CancelCommand();
        }
        else if (box.SelectionLength == box.Text.Length && text.Length > CollectionNames.Limit(IsProject))
        {
            // the editable combo box matches the pasted text against the displayed name
            e.DataObject = new DataObject(DataFormats.UnicodeText, text.Trim());
            e.FormatToApply = DataFormats.UnicodeText;
        }
    }

    private bool RejectInsertion(TextBox box, string text)
    {
        var proposed = box.Text.Remove(box.SelectionStart, box.SelectionLength).Insert(box.SelectionStart, text);
        var error = CollectionNames.LengthError(proposed, IsProject);
        HintAssist.SetHelperText(this, error ?? string.Empty);
        return error != null;
    }
}
