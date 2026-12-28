using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Caliburn.Micro;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusDesktop.Views;
using TaskFocusDesktop.Views.Components;
using TaskFocusUI.Library.Tests;
using Fixture = TaskFocusDesktop.Tests.TypedTextTests.Fixture;
using MainContentView = TaskFocusDesktop.Utilities.ViewCatalog.MainContentView;

namespace TaskFocusDesktop.Tests;

public sealed class TaskDueDateTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DueDateRemainsReadableWhileEditing(bool openCalendar) => WpfThread.Run(async () =>
    {
        LoadResources();
        using var fixture = new EditFixture();
        fixture.Account.Tasks[0].DueDate = DateTime.Today.AddDays(5);
        var app = new AppState { IsAuthenticated = true, AppWindowHeight = 800 };
        var model = new InboxViewModel(new EventAggregator(), app, null!,
            fixture.State, fixture.Data, fixture.Helper);
        try
        {
            await fixture.SignIn();
            var view = new TaskItemView { DataContext = fixture.Task() };
            var list = new ListBox { DataContext = model, Items = { view } };
            using var source = new HwndSource(new HwndSourceParameters("Task due date")
            {
                WindowStyle = unchecked((int)0x80000000), Width = 1800, Height = 600
            }) { RootVisual = list };
            list.Measure(new Size(1800, 600));
            list.Arrange(new Rect(0, 0, 1800, 600));
            list.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

            var outerPicker = view.FindDescendant<DatePicker>(view);
            var picker = Assert.IsType<DatePicker>(outerPicker.Template.FindName("dueDatePicker", outerPicker));
            var formatted = Assert.IsType<TextBlock>(outerPicker.Template.FindName("dueDateText", outerPicker));
            var taskName = view.FindDescendant<TextBox>(view);

            Keyboard.Focus(taskName);
            Assert.Same(taskName, Keyboard.FocusedElement);
            Assert.False(outerPicker.IsMouseOver);
            Assert.False(picker.IsDropDownOpen);
            AssertIdle();

            var popup = Assert.IsType<Popup>(picker.Template.FindName("PART_Popup", picker));
            if (openCalendar)
            {
                // keep popup mouse capture from exercising the hover trigger in the test window
                popup.StaysOpen = true;
                picker.IsDropDownOpen = true;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Keyboard.Focus(taskName);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Same(taskName, Keyboard.FocusedElement);
                Assert.False(picker.IsKeyboardFocusWithin);
                Assert.True(picker.IsDropDownOpen);
            }
            else
            {
                var input = Assert.IsAssignableFrom<TextBox>(picker.Template.FindName("PART_TextBox", picker));
                Keyboard.Focus(input);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Same(input, Keyboard.FocusedElement);
                Assert.True(picker.IsKeyboardFocusWithin);
            }

            Assert.False(outerPicker.IsMouseOver);
            Assert.Equal(Visibility.Hidden, formatted.Visibility);
            Assert.NotEqual(Colors.Transparent, Assert.IsType<SolidColorBrush>(picker.Foreground).Color);
            if (openCalendar)
            {
                var day = Assert.IsType<CalendarDayButton>(view.FindDescendant<CalendarDayButton>(popup.Child));
                Assert.NotEqual(Colors.Transparent, Assert.IsType<SolidColorBrush>(day.Foreground).Color);
            }

            picker.IsDropDownOpen = false;
            Keyboard.Focus(taskName);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Same(taskName, Keyboard.FocusedElement);
            AssertIdle();

            void AssertIdle()
            {
                Assert.Equal(Visibility.Visible, formatted.Visibility);
                Assert.Equal(Colors.Transparent, Assert.IsType<SolidColorBrush>(picker.Foreground).Color);
            }
        }
        finally
        {
            model.StopWatchingTaskData();
        }
    });

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    public void DueDateReadsAsMonthAndDay(int yearsAway)
    {
        // June, or September while June is close enough for a word such as "Today"
        var (month, name) = DateTime.Today.Month == 6 ? (9, "Sep") : (6, "Jun");
        var due = new DateTime(DateTime.Today.Year + yearsAway, month, 9);

        var machine = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
        try
        {
            var text = new DueTextStrConverter().Convert([due, DateTime.Today], typeof(string), null!, CultureInfo.CurrentCulture);

            Assert.Equal(yearsAway == 0 ? $"{name} 9" : $"{name} 9, {due.Year}", text);
        }
        finally
        {
            CultureInfo.CurrentCulture = machine;
        }
    }

    private const string Red = "#FFFF8795", Green = "#FF6FCF7C", White = "#FFECECF1";

    [Theory]
    [InlineData(MainContentView.Inbox)]
    [InlineData(MainContentView.Today)]
    [InlineData(MainContentView.Completed)]
    public Task AfterMidnightEveryRowTellsItsDateFromTheNewDay(MainContentView page) => OnMovedDays(async () =>
    {
        var day = DateTime.Today;
        using var f = await Fixture.Open(page, account =>
        {
            account.Tasks.Clear();
            for (int i = 0; i < 4; i++)
                account.Tasks.Add(new()
                {
                    Id = i + 1, UserId = "first", TaskName = $"Due {i}", InboxIndex = i, TodayIndex = i, DueDate = day.AddDays(i - 1), Starred = true,
                    Completed = page == MainContentView.Completed, DateCompleted = page == MainContentView.Completed ? day : null
                });
        }, wholeWindow: true);
        var rows = f.Tasks.ToArray();
        var views = rows.Select(row => f.View(row.Id)).ToArray();
        Assert.Equal([("Yesterday", Red), ("Today", Green), ("Tomorrow", White), (Written(2), White)], Shown());

        await MoveTo(f, day.AddDays(1));
        Assert.Equal([(Written(-1), Red), ("Yesterday", Red), ("Today", Green), ("Tomorrow", White)], Shown());
        // asleep over the next midnight, and one more
        await MoveTo(f, day.AddDays(3));
        Assert.Equal([(Written(-1), Red), (Written(0), Red), (Written(1), Red), ("Yesterday", Red)], Shown());

        Assert.Equal(rows, f.Tasks);
        Assert.Equal(views, rows.Select(row => f.View(row.Id)));
        Assert.Empty(f.Edits.Api.TaskPuts);

        (string, string)[] Shown() => [.. rows.OrderBy(row => row.DueDate).Select(row => Label(f, row.Id!.Value)).Select(label => (label.Text, label.Foreground.ToString()))];
        string Written(int days) => day.AddDays(days) is var due && due.Year == CurrentDay.Instance.Date.Year
            ? FormattableString.Invariant($"{due:MMM d}") : FormattableString.Invariant($"{due:MMM d, yyyy}");
    });

    [Fact]
    public Task AfterNewYearADateSaysWhichYearItWasIn() => OnMovedDays(async () =>
    {
        CurrentDay.Instance.Clock = () => new(2031, 12, 31);
        CurrentDay.Instance.Look();
        using var f = await Fixture.Open(MainContentView.Inbox, account => (account.Tasks[0].DueDate, account.Tasks[1].DueDate) = (new(2031, 12, 28), new(2032, 1, 5)));
        Assert.Equal(("Dec 28", "Jan 5, 2032"), (Label(f, 1).Text, Label(f, 2).Text));
        await MoveTo(f, new(2032, 1, 1));
        Assert.Equal(("Dec 28, 2031", "Jan 5"), (Label(f, 1).Text, Label(f, 2).Text));
    });

    [Theory]
    [InlineData("name")]
    [InlineData("project")]
    [InlineData("date")]
    [InlineData("calendar")]
    public Task ANewDayLeavesAloneWhatIsUnderWay(string what) => OnMovedDays(async () =>
    {
        using var f = await Fixture.Open(MainContentView.Inbox, account => account.Tasks[0].DueDate = account.Tasks[1].DueDate = DateTime.Today);
        var picker = f.DueDate(1).TemplatedParent as DatePicker;
        var box = f.Editor(what == "calendar" ? "date" : what, 1);
        await f.Type(box, what == "date" || what == "calendar" ? "1/" : "Half");
        box.Select(1, 0);
        if (what == "calendar")
        {
            ((Popup)picker!.Template.FindName("PART_Popup", picker)).StaysOpen = true;
            picker.IsDropDownOpen = true;
            await f.Settle();
        }
        var (text, caret, focused) = (box.Text, box.SelectionStart, Keyboard.FocusedElement);

        await MoveTo(f, DateTime.Today.AddDays(1));
        Assert.Equal("Yesterday", Label(f, 2).Text);
        Assert.Equal((text, caret), (box.Text, box.SelectionStart));
        Assert.Same(focused, Keyboard.FocusedElement);
        Assert.Equal(what == "calendar", picker!.IsDropDownOpen);
        Assert.Empty(f.Edits.Api.TaskPuts);

        // the row's own words, hidden while its date is being changed, are right once they show again
        picker.IsDropDownOpen = false;
        if (what is "date" or "calendar") f.DueDate(1).Text = picker.SelectedDate!.Value.ToShortDateString();
        await f.Leave(box);
        Assert.Equal((Visibility.Visible, "Yesterday", Red), (Label(f, 1).Visibility, Label(f, 1).Text, Label(f, 1).Foreground.ToString()));
    });

    [Fact]
    public Task TheWindowLooksForANewDayUntilItCloses() => OnMovedDays(async () =>
    {
        // for the styles of the app's own window
        using var f = await Fixture.Open(MainContentView.Inbox, wholeWindow: true);
        var window = new ShellView { Content = null, ShowInTaskbar = false, ShowActivated = false, Left = -20000, Top = -20000 };
        Assert.Null(window.DayWatch);
        window.Show();
        var watch = window.DayWatch!;
        Assert.Equal((true, TimeSpan.FromMinutes(1)), (watch.IsEnabled, watch.Interval));
        watch.Interval = TimeSpan.FromMilliseconds(20);
        var day = DateTime.Today;
        CurrentDay.Instance.Clock = () => day.AddDays(1);
        for (int i = 0; i < 100 && CurrentDay.Instance.Date == day; i++) await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Equal(day.AddDays(1), CurrentDay.Instance.Date);

        window.Close();
        Assert.False(watch.IsEnabled);
    });

    // every test shares the one day
    private static Task OnMovedDays(Func<Task> test) => WpfThread.Run(async () =>
    {
        try { await test(); }
        finally
        {
            CurrentDay.Instance.Clock = () => DateTime.Today;
            CurrentDay.Instance.Look();
        }
    });

    // no sync here: the first one to get through on a new day rebuilds the rows, which would hide a missing look
    private static async Task MoveTo(Fixture f, DateTime day)
    {
        CurrentDay.Instance.Clock = () => day;
        CurrentDay.Instance.Look();
        await f.Settle();
    }

    private static TextBlock Label(Fixture f, int id)
    {
        var picker = Fixture.Descendants<DatePicker>(f.View(id)).First();
        return (TextBlock)picker.Template.FindName("dueDateText", picker);
    }

    private static void LoadResources()
    {
        var resources = Application.Current.Resources;
        if (resources.Contains("TaskPickerResourcesLoaded")) return;
        foreach (string source in new[]
        {
            "MaterialDesignThemes.Wpf;component/Themes/MaterialDesign3.Defaults.xaml",
            "TaskFocusDesktop;component/Styles/Colors.xaml",
            "TaskFocusDesktop;component/Styles/Fonts.xaml",
            "TaskFocusDesktop;component/Styles/Buttons.xaml",
            "TaskFocusDesktop;component/Styles/Texts.xaml"
        })
            resources.MergedDictionaries.Add(new() { Source = new Uri("pack://application:,,,/" + source) });
        resources["IsNullConverterInstance"] = new IsNullConverter();
        resources["InverseBooleanConverter"] = new InverseBooleanConverter();
        resources["DueTextStrConverter"] = new DueTextStrConverter();
        resources["DueTextColorConverter"] = new DueTextColorConverter();
        resources["TaskPickerResourcesLoaded"] = true;
    }
}
