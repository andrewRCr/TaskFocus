using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TaskFocusDesktop.CustomControls;

namespace TaskFocusDesktop.Utilities;

// text the user is typing, which its box hands over only when it is left
internal static class TypedText
{
    // the window remembers its box while a menu or another window has the keyboard, so the keyboard's focus isn't enough
    internal static TextBox? BoxInUse(object? view) =>
        view is DependencyObject element && FocusManager.GetFocusScope(element) is { } window &&
        FocusManager.GetFocusedElement(window) is TextBox { IsVisible: true } box ? box : null;

    // saves the text as leaving the box does; the keyboard stays where it is unless it was in the box
    internal static void Commit(object? view)
    {
        if (BoxInUse(view) is not { } box) return;
        FocusManager.SetFocusedElement(FocusManager.GetFocusScope(box), null);
        if (box.IsKeyboardFocused) Keyboard.ClearFocus();
    }

    // shows new data without putting it over what is being typed
    internal static void KeepDuring(object? view, Action showData)
    {
        if (BoxInUse(view) is not { } box || !HasTyping(box))
        {
            showData();
            return;
        }

        var (text, start, length) = (box.Text, box.SelectionStart, box.SelectionLength);
        showData();
        if (box.Text == text || !box.IsVisible) return;
        box.SelectAll();
        box.SelectedText = text;
        box.Select(start, length);
    }

    // counts half-typed numbers too, which KeepDuring leaves out: put back, they could be saved over a newer number
    internal static TextBox? BoxWithTyping(object? view) => BoxInUse(view) is { } box &&
        (HasTyping(box) || box.Parent is FrameworkElement { Parent: NumericUpDown { HasTyping: true } }) ? box : null;

    // only text its control hasn't taken yet: putting any other back would undo a change made elsewhere
    private static bool HasTyping(TextBox box) => box.TemplatedParent switch
    {
        CollectionPicker picker => picker.HasTyping,
        DatePicker { SelectedDate: { } date } => Read(box.Text)?.Date != date.Date,
        DatePicker => box.Text.Length > 0,
        _ => box.GetBindingExpression(TextBox.TextProperty)?.IsDirty == true
    };

    // a date box has its own way with the computer's date format and calendar, so another one reads the text
    private static DateTime? Read(string date) => new DatePicker { Text = date }.SelectedDate;
}
