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
        SearchFunc = text => Task.FromResult(Choices.Where(row =>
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
        IsOpen = false;
        if (Error || Text == Value?.Name) return;
        var version = SaveKey == null ? 0 : SaveGuard.Capture(SaveKey);
        if (CollectionNames.ResolvePickerText(Choices, Text, IsProject) is { } row)
        {
            var unchanged = Equals(row, Value);
            await SetValueAsync(row);
            if (unchanged && SaveKey != null) SaveGuard.Finish(SaveKey, version, row.Name);
        }
        else
        {
            await SetTextAsync(Value?.Name ?? string.Empty, updateValue: false);
            if (SaveKey != null) SaveGuard.Finish(SaveKey, version, Value?.Name ?? "");
        }
    }

    protected override async Task SetTextAsync(string text, bool updateValue = true)
    {
        ErrorText = CollectionNames.LengthError(text, IsProject);
        Error = ErrorText != null;
        SelectValueOnTab = false;
        if (Error) IsOpen = false;
        await base.SetTextAsync(text, updateValue);
        if (!updateValue && SaveKey != null) SaveGuard.ReconcileBaselineText(SaveKey, text);
    }

    // a parent render can reapply the selected value while the input holds rejected text
    protected override Task UpdateTextPropertyAsync(bool updateValue) =>
        Error ? Task.CompletedTask : base.UpdateTextPropertyAsync(updateValue);
}
