using System.Globalization;

namespace TaskFocusWeb.Tests;

public sealed class CalendarKeyTests(WebFixture web) : WebTest(web)
{
    private const string TaskName = "first task 1";
    private static readonly DateTime SavedDate = new(2027, 1, 31);
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    private ILocator Calendar => OpenList.Filter(new() { Has = Page.Locator(".mud-picker-calendar-content") });
    private ILocator Ring => Calendar.Locator(".calendar-key-day");
    private ILocator RowDue => Field(TaskName, "Due");
    private ILocator AddDue => Dialog.GetByPlaceholder("Due", new() { Exact = true });

    [Fact]
    public async Task EnterOpensAtTheSavedDayAndArrowsCrossMonthsBeforeEnterPicks()
    {
        await OpenRow();
        await RowDue.PressAsync("Enter");
        await Rings(SavedDate);
        await Expect(RowDue).ToBeFocusedAsync();

        await RowDue.PressAsync("ArrowRight");
        await Rings(new(2027, 2, 1));
        await RowDue.PressAsync("ArrowLeft");
        await Rings(SavedDate);
        await RowDue.PressAsync("ArrowDown");
        await Rings(new(2027, 2, 7));
        await RowDue.PressAsync("ArrowUp");
        await Rings(SavedDate);
        await RowDue.PressAsync("ArrowRight");
        await Rings(new(2027, 2, 1));
        await RowDue.PressAsync("Enter");

        await Expect(Calendar).ToBeHiddenAsync();
        await StoresRowDate(new(2027, 2, 1));
    }

    [Fact]
    public async Task PageKeysClampShortMonthsAndHomeAndEndFollowTheCalendarWeek()
    {
        await OpenRow();
        await RowDue.PressAsync("Enter");
        await RowDue.PressAsync("PageDown");
        await Rings(new(2027, 2, 28));
        await RowDue.PressAsync("PageUp");
        await Rings(new(2027, 1, 28));
        await RowDue.PressAsync("Shift+PageDown");
        await Rings(new(2028, 1, 28));
        await RowDue.PressAsync("Shift+PageUp");
        await Rings(new(2027, 1, 28));

        await RowDue.PressAsync("Home");
        await Rings(new(2027, 1, 24));
        await RowDue.PressAsync("End");
        await Rings(new(2027, 1, 30));
        foreach (var chord in new[] { "Alt+ArrowRight", "Control+PageDown", "Meta+End" })
        {
            await RowDue.PressAsync(chord);
            await Rings(new(2027, 1, 30));
        }

        await RowDue.PressAsync("Tab");
        await Expect(Calendar).ToBeHiddenAsync();
        await Expect(Field(TaskName, "Project")).ToBeFocusedAsync();
        await SavesNothing();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EscapeClosesOnlyTheCalendarAndKeepsTheDate(bool add)
    {
        await OpenRow();
        var due = RowDue;
        if (add)
        {
            await OpenAdd("Keep the date");
            due = AddDue;
            await due.FillAsync("1/31/2027");
            await due.PressAsync("Tab");
        }
        var before = await due.InputValueAsync();
        Assert.NotEmpty(before);
        await due.PressAsync("Enter");
        await Expect(Calendar).ToBeVisibleAsync();
        await due.PressAsync("ArrowLeft");
        await Rings(SavedDate.AddDays(-1));
        await due.PressAsync("Escape");

        await Expect(Calendar).ToBeHiddenAsync();
        await Expect(due).ToBeFocusedAsync();
        await Expect(due).ToHaveValueAsync(before);
        if (add) await AddStores("Keep the date", SavedDate);
        else await SavesNothing();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADateTypedBeforeEnterIsTheStartingDateAndCanBeStored(bool move)
    {
        await OpenRow();
        await OpenAdd("Typed date");
        await AddDue.FillAsync("1/31/2027");
        await AddDue.PressAsync("Enter");
        await Rings(SavedDate);
        if (move)
        {
            await AddDue.PressAsync("ArrowRight");
            await Rings(new(2027, 2, 1));
        }
        await AddDue.PressAsync(move ? "Space" : "Enter");
        await Expect(Calendar).ToBeHiddenAsync();
        var chosen = move ? new DateTime(2027, 2, 1) : SavedDate;
        await Expect(AddDue).ToHaveValueAsync(chosen.ToString("d", English));
        await AddStores("Typed date", chosen);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("1/25/2027", "2027-01-25")]
    public async Task ADateCorrectedAfterItsCalendarWasOpenedIsTheOneStored(string correction, string? stored)
    {
        await SignIn();
        await OpenAdd("Corrected date");
        if (correction != "")
        {
            // back to what the field held when it was entered, which the browser alone doesn't see as a change
            await AddDue.FillAsync(correction);
            await AddDue.PressAsync("Tab");
        }
        await AddDue.FillAsync("2/10/2028");
        await AddDue.PressAsync("Enter");
        await Rings(new(2028, 2, 10));
        await AddDue.PressAsync("Escape");
        await Expect(Calendar).ToBeHiddenAsync();
        await AddDue.FillAsync(correction);
        await AddStores("Corrected date", stored == null ? null : DateTime.Parse(stored, CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task ADateBeingTypedShowsNoErrorAndTextThatIsNoDateIsNotReplacedWithToday()
    {
        await SignIn();
        await OpenAdd("Typed date");
        var wrong = Dialog.Locator(".mud-input-error");
        await AddDue.PressSequentiallyAsync("1/31/20");
        await Expect(AddDue).ToHaveValueAsync("1/31/20");
        await Expect(wrong).ToHaveCountAsync(0);

        await AddDue.FillAsync("soon");
        await AddDue.PressAsync("Alt+ArrowDown");
        await Expect(Calendar).ToBeVisibleAsync();
        await Expect(wrong.First).ToBeVisibleAsync();
        await Expect(Ring).ToHaveCountAsync(0);
        await AddDue.PressAsync("Enter");
        await Expect(Calendar).ToBeHiddenAsync();
        await Expect(AddDue).ToHaveValueAsync("soon");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TheLastDayPointedAtWinsWithEnterOrOk(bool clickLast, bool ok)
    {
        await OpenRow();
        await Row(TaskName).GetByRole(AriaRole.Button, new() { Name = "Open Date Picker" }).ClickAsync();
        await Expect(Calendar).ToBeVisibleAsync();
        await Expect(Ring).ToHaveCountAsync(0);
        var clicked = new DateTime(2027, 1, 15);
        if (clickLast) await RowDue.PressAsync("ArrowLeft");
        await Day(clicked).ClickAsync();
        await Expect(Ring).ToHaveCountAsync(0);
        await Expect(Day(clicked)).ToHaveAttributeAsync("aria-pressed", "true");
        if (!clickLast)
        {
            await RowDue.PressAsync("ArrowRight");
            await Rings(clicked.AddDays(1));
            await Expect(Day(clicked)).ToHaveAttributeAsync("aria-pressed", "true");
        }

        if (ok) await Calendar.GetByRole(AriaRole.Button, new() { Name = "Ok", Exact = true }).ClickAsync();
        else await RowDue.PressAsync("Enter");
        await Expect(Calendar).ToBeHiddenAsync();
        await StoresRowDate(clickLast ? clicked : clicked.AddDays(1));
    }

    [Fact]
    public async Task TurningTheMonthWithTheMouseDropsTheRingButNotAClickedDayAndArrowsStartInTheMonthShown()
    {
        await OpenRow();
        await RowDue.PressAsync("Enter");
        await RowDue.PressAsync("ArrowLeft");
        await TurnsToFebruary();
        await RowDue.PressAsync("Enter");
        await Expect(Calendar).ToBeHiddenAsync();
        await SavesNothing();

        await RowDue.PressAsync("Enter");
        await Expect(Calendar.Locator(".mud-button-month")).ToHaveTextAsync("January 2027");
        await Day(new(2027, 1, 20)).ClickAsync();
        // the clicked day stays filled when the ring moves on, so it is still the one picked when the ring is out of sight
        await RowDue.PressAsync("ArrowRight");
        await Rings(new(2027, 1, 21));
        await TurnsToFebruary();
        await RowDue.PressAsync("Enter");
        await Expect(Calendar).ToBeHiddenAsync();
        await StoresRowDate(new(2027, 1, 20));

        await RowDue.PressAsync("Enter");
        await Rings(new(2027, 1, 20));
        await TurnsToFebruary();
        await RowDue.PressAsync("ArrowLeft");
        await Rings(new(2027, 2, 19));

        await Calendar.Locator(".mud-button-month").ClickAsync();
        await Expect(Calendar.Locator(".mud-picker-month-container")).ToBeVisibleAsync();
        await RowDue.PressAsync("ArrowRight");
        await Expect(Ring).ToHaveCountAsync(0);
        await Calendar.GetByRole(AriaRole.Button, new() { Name = "2027", Exact = true }).ClickAsync();
        await Expect(Calendar.GetByRole(AriaRole.Radio, new() { Name = "2027", Exact = true })).ToBeVisibleAsync();
        await RowDue.PressAsync("ArrowDown");
        await Expect(Ring).ToHaveCountAsync(0);
        await Calendar.GetByRole(AriaRole.Radio, new() { Name = "2027", Exact = true }).ClickAsync();
        await Calendar.GetByRole(AriaRole.Button, new() { Name = "March", Exact = true }).ClickAsync();
        await Expect(Ring).ToHaveCountAsync(0);
        await RowDue.PressAsync("ArrowLeft");
        await Rings(new(2027, 3, 18));
    }

    [Fact]
    public async Task DeleteClearsAndStoresTheDateInAnOpenRowCalendar()
    {
        await OpenRow();
        await RowDue.PressAsync("Enter");
        await Expect(Calendar).ToBeVisibleAsync();
        await RowDue.PressAsync("Delete");
        await Expect(RowDue).ToHaveValueAsync("");
        await StoresRowDate(null);
    }

    [Fact]
    public async Task OpeningAnEmptyDateFromTheKeyboardRingsToday()
    {
        await OpenRow(withDate: false);
        await RowDue.PressAsync("Enter");
        var today = Calendar.Locator("[aria-current=date]:not(.mud-hidden)");
        await Expect(today).ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bcalendar-key-day\b"));
        await Expect(RowDue).ToBeFocusedAsync();
        await RowDue.PressAsync("Delete");
        await Expect(Calendar).ToBeVisibleAsync();
        await SavesNothing();
    }

    private async Task OpenRow(bool withDate = true)
    {
        Api.Data.Accounts["first"].Tasks.Single(task => task.Id == 1).DueDate = withDate ? SavedDate : null;
        await SignIn();
        await Field(TaskName, "Task").FocusAsync();
        await Expect(RowDue).ToBeVisibleAsync();
    }

    private async Task OpenAdd(string name)
    {
        await Button("Add task").ClickAsync();
        await Dialog.GetByPlaceholder("Task", new() { Exact = true }).FillAsync(name);
    }

    private ILocator Day(DateTime date) =>
        Calendar.GetByRole(AriaRole.Button, new() { Name = date.ToString("D", English), Exact = true });

    private async Task Rings(DateTime date)
    {
        await Expect(Ring).ToHaveCountAsync(1);
        await Expect(Ring).ToBeVisibleAsync();
        await Expect(Ring).ToHaveAttributeAsync("aria-label", date.ToString("D", English));
        await Expect(Calendar.Locator("[aria-live=polite]")).ToHaveTextAsync(date.ToString("D", English));
    }

    private async Task TurnsToFebruary()
    {
        await Calendar.Locator(".mud-picker-nav-button-next").ClickAsync();
        await Expect(Calendar.Locator(".mud-button-month")).ToHaveTextAsync("February 2027");
        await Expect(Ring).ToHaveCountAsync(0);
    }

    private async Task SavesNothing()
    {
        await Expect(Status).ToHaveTextAsync("Saved");
        Assert.Empty(Api.Data.Writes);
    }

    private async Task AddStores(string name, DateTime? date)
    {
        await Dialog.GetByRole(AriaRole.Button, new() { Name = "Add", Exact = true }).ClickAsync();
        await Stores((name, date), account => account.Tasks.Find(task => task.Id > 2) is { } added ? (added.TaskName, added.DueDate) : default);
    }

    private Task StoresRowDate(DateTime? date) =>
        Stores(date, account => account.Tasks.Single(task => task.Id == 1).DueDate);
}
