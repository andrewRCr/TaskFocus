using Microsoft.AspNetCore.Components;
using MudBlazor;
using TaskFocusUI.Library.Models;

namespace TaskFocusWeb.Components;

public class CollectionAutocomplete : MudAutocomplete<string>
{
    [Parameter] public bool IsProject { get; set; }

    protected override Task SetTextAsync(string text, bool updateValue = true)
    {
        ErrorText = CollectionNames.LengthError(text, IsProject);
        Error = ErrorText != null;
        CoerceText = !Error;
        if (Error) IsOpen = false;
        return base.SetTextAsync(text, updateValue);
    }

    // a parent render can reapply the selected value while the input holds rejected text
    protected override Task UpdateTextPropertyAsync(bool updateValue) =>
        Error ? Task.CompletedTask : base.UpdateTextPropertyAsync(updateValue);
}
