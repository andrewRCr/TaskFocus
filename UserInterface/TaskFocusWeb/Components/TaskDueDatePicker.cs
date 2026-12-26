using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using MudBlazor;

namespace TaskFocusWeb.Components;

public sealed class TaskDueDatePicker : MudDatePicker
{
    [Parameter] public EventCallback<DateTime?> DateCommitted { get; set; }

    // the focus stays in the field, so the day the keys are on is kept here
    private DateTime? _keyDay, _clickedDay;
    private bool _openedByKey;

    private DateTime StartDay => Date?.Date ?? TimeProvider.GetLocalNow().Date;

    // out of sight once the mouse has turned to another month, where a key can't pick it
    private DateTime? RingedDay => _keyDay is { } day && Shows(day) ? day : null;

    private bool Shows(DateTime day) => Open && CurrentView == OpenTo.Date && !IsAdjacentMonthDay(0, day);

    protected override string GetDayClasses(int month, DateTime day) =>
        base.GetDayClasses(month, day) + (day == RingedDay ? " calendar-key-day" : "");

    protected override RenderFragment PickerContent => builder =>
    {
        builder.AddContent(0, base.PickerContent);
        // the focus never reaches the ringed day, so a screen reader is told of it here
        builder.OpenElement(1, "span");
        builder.AddAttribute(2, "class", "mud-sr-only");
        builder.AddAttribute(3, "aria-live", "polite");
        builder.AddContent(4, RingedDay?.ToString("D", GetCulture()));
        builder.CloseElement();
    };

    protected override async Task OnPickerOpenedAsync()
    {
        await base.OnPickerOpenedAsync();
        _keyDay = _clickedDay = null;
        // text that is no date gets no ring, or a second Enter would replace it with today
        if (_openedByKey && (Date.HasValue || string.IsNullOrEmpty(Text))) MoveTo(StartDay);
    }

    protected override Task OnDayClickedAsync(DateTime day)
    {
        (_keyDay, _clickedDay) = (null, day);
        return base.OnDayClickedAsync(day);
    }

    public override Task ClearAsync(bool close = true)
    {
        _keyDay = _clickedDay = null;
        return base.ClearAsync(close);
    }

    public async Task Confirm()
    {
        if (RingedDay is { } day) await OnDayClickedAsync(day);
        await base.SubmitAsync();
        // closing redraws the row, which puts its saved date back
        var chosen = Date;
        await CloseAsync(false);
        await DateCommitted.InvokeAsync(chosen);
    }

    protected override Task SubmitAsync() => Task.CompletedTask;

    protected override async Task OnHandleKeyDownAsync(KeyboardEventArgs args)
    {
        if (GetDisabledState() || GetReadOnlyState()) return;

        var enter = args.Key is "Enter" or "NumpadEnter";
        // one long press would open the calendar and pick today
        if (args.Repeat && (enter || args.Key == " ")) return;

        var modified = args.AltKey || args.CtrlKey || args.MetaKey;
        if (!Open)
        {
            // MudBlazor's arrow keys open the calendar without telling the row or the dialog
            if (enter || args.Key == "ArrowDown" && args.AltKey || !Editable && args.Key is " " or "ArrowUp" or "ArrowDown") await OpenByKey();
            else await base.OnHandleKeyDownAsync(args);
        }
        else if (enter || args.Key == " ") await Confirm();
        // MudBlazor's own moves stay within the month and replace the clicked day
        else if (args.Key is "ArrowLeft" or "ArrowRight" or "ArrowUp" or "ArrowDown" or "PageUp" or "PageDown" or "Home" or "End")
        {
            if (CurrentView == OpenTo.Date && !modified) Move(args);
        }
        // Tab can't reach the Clear button
        else if (args.Key == "Delete" && !Editable && !modified)
        {
            if (Date == null) return;
            await ClearAsync();
            await DateCommitted.InvokeAsync(null);
        }
        else await base.OnHandleKeyDownAsync(args);
    }

    private async Task OpenByKey()
    {
        _openedByKey = true;
        await OpenAsync();
        _openedByKey = false;
        StateHasChanged();
    }

    private void Move(KeyboardEventArgs args)
    {
        var calendar = GetCulture().Calendar;
        var day = _keyDay ?? _clickedDay ?? StartDay;
        if (!Shows(day))
        {
            // the same day in the month the mouse turned to, or its last one
            var month = GetMonthStart(0);
            day = month.AddDays(Math.Min(calendar.GetDayOfMonth(day), calendar.GetDaysInMonth(calendar.GetYear(month), calendar.GetMonth(month))) - 1);
        }
        var weekday = (7 + day.DayOfWeek - GetFirstDayOfWeek()) % 7;
        try
        {
            MoveTo(args.Key switch
            {
                "ArrowLeft" => day.AddDays(-1),
                "ArrowRight" => day.AddDays(1),
                "ArrowUp" => day.AddDays(-7),
                "ArrowDown" => day.AddDays(7),
                "PageUp" => args.ShiftKey ? calendar.AddYears(day, -1) : calendar.AddMonths(day, -1),
                "PageDown" => args.ShiftKey ? calendar.AddYears(day, 1) : calendar.AddMonths(day, 1),
                "Home" => day.AddDays(-weekday),
                _ => day.AddDays(6 - weekday)
            });
        }
        catch (ArgumentException)
        {
            // there is no such day: the calendar's first or last one is reached
        }
    }

    private void MoveTo(DateTime day)
    {
        _keyDay = day;
        PickerMonth = day.AddDays(1 - GetCulture().Calendar.GetDayOfMonth(day));
        StateHasChanged();
    }
}
