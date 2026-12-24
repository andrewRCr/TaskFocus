using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using MudBlazor;
using TaskFocusUI.Library.Models;

namespace TaskFocusWeb.Components;

public class CollectionAutocomplete : MudAutocomplete<ICollectionDisplayModel>
{
    [Inject] public WorkspaceSaveGuard SaveGuard { get; set; } = default!;
    [Parameter] public string? SaveKey { get; set; }

    [Parameter] public bool IsProject { get; set; }

    [Parameter] public IEnumerable<ICollectionDisplayModel> Choices { get; set; } = [];

    protected override void OnInitialized()
    {
        ToStringFunc = row => row?.Name ?? string.Empty;
        SearchFunc = (text, _) => Task.FromResult(Choices.Where(row =>
            row.Name.Contains(text?.Trim() ?? string.Empty, StringComparison.InvariantCultureIgnoreCase)));
        CoerceText = false;
        ListItemClass = "pa-0";
        OnBlur = EventCallback.Factory.Create<FocusEventArgs>(this, CommitText);
        OnKeyDown = EventCallback.Factory.Create<KeyboardEventArgs>(this, args =>
        {
            if (args.Key is "ArrowUp" or "ArrowDown") SelectValueOnTab = true;
            return (args.Key is "Enter" or "NumpadEnter") && !SelectValueOnTab ? CommitText() : Task.CompletedTask;
        });
        base.OnInitialized();
    }

    private async Task CommitText()
    {
        // not awaited before the text is saved: Back or Log Out can take the field away while the list closes
        var closing = CloseMenuAsync();
        if (!ErrorState.Value && ReadText != ReadValue?.Name) await CommitChangedText();
        await closing;
    }

    private async Task CommitChangedText()
    {
        var version = SaveKey == null ? 0 : SaveGuard.Capture(SaveKey);
        if (CollectionNames.ResolvePickerText(Choices, ReadText, IsProject) is { } row)
        {
            var unchanged = Equals(row, ReadValue);
            await SetValueAndUpdateTextAsync(row);
            if (unchanged) await SetTextAndUpdateValueAsync(row.Name, updateValue: false);
            if (unchanged && SaveKey != null) SaveGuard.Finish(SaveKey, version, row.Name);
        }
        else
        {
            await SetTextAndUpdateValueAsync(ReadValue?.Name ?? string.Empty, updateValue: false);
            if (SaveKey != null) SaveGuard.Finish(SaveKey, version, ReadValue?.Name ?? "");
        }
    }

    protected override async Task SetTextAndUpdateValueAsync(string? text, bool updateValue = true)
    {
        var error = CollectionNames.LengthError(text, IsProject);
        await ErrorTextState.SetValueAsync(error);
        await ErrorState.SetValueAsync(error != null);
        SelectValueOnTab = false;

        // keep rejected text visible without searching on it
        await base.SetTextAndUpdateValueAsync(text, updateValue && error == null);
        if (error != null) await CloseMenuAsync();
        if (!updateValue && SaveKey != null) SaveGuard.ReconcileBaselineText(SaveKey, text ?? string.Empty);
    }

    // a parent render can reapply the selected value while the input holds rejected text
    protected override Task UpdateTextPropertyAsync(bool updateValue) =>
        ErrorState.Value ? Task.CompletedTask : base.UpdateTextPropertyAsync(updateValue);
}
