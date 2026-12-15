using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using MudBlazor;

namespace TaskFocusWeb.Components;

public sealed class TaskDueDatePicker : MudDatePicker
{
    [Parameter] public EventCallback<DateTime?> DateCommitted { get; set; }

    public Task Confirm()
    {
        base.Submit();
        Close(false);
        return DateCommitted.InvokeAsync(Date);
    }

    protected override void Submit() { }

    protected override async void HandleKeyDown(KeyboardEventArgs args)
    {
        if (IsOpen && (args.Key is "Enter" or "NumpadEnter" or " ")) await Confirm();
        else base.HandleKeyDown(args);
    }
}
