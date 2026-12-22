using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using MudBlazor;

namespace TaskFocusWeb.Components;

public sealed class TaskDueDatePicker : MudDatePicker
{
    [Parameter] public EventCallback<DateTime?> DateCommitted { get; set; }

    public async Task Confirm()
    {
        await base.SubmitAsync();
        // closing redraws the row, which puts its saved date back
        var chosen = Date;
        await CloseAsync(false);
        await DateCommitted.InvokeAsync(chosen);
    }

    protected override Task SubmitAsync() => Task.CompletedTask;

    protected override async Task OnHandleKeyDownAsync(KeyboardEventArgs args)
    {
        if (Open && !GetDisabledState() && !GetReadOnlyState())
        {
            if (args.Key is "Enter" or "NumpadEnter" or " ") { await Confirm(); return; }
            // MudBlazor moves the pending day on arrow keys pressed in the field, which would replace the clicked day
            if (args.Key is "ArrowLeft" or "ArrowRight" or "ArrowUp" or "ArrowDown") return;
        }
        await base.OnHandleKeyDownAsync(args);
    }
}
