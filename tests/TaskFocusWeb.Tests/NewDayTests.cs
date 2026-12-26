namespace TaskFocusWeb.Tests;

public sealed class NewDayTests(WebFixture web) : WebTest(web)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterMidnightAnOpenPageSaysYesterdayAndKeepsWhatIsBeingTyped(bool asleepAndSignedOut)
    {
        var evening = DateTime.Today.AddMinutes(-1);
        await Page.Clock.InstallAsync(new() { TimeDate = evening });
        Api.Data.Accounts["first"].Tasks[1].DueDate = evening.Date;
        await SignIn();
        var words = Row("first task 2").Locator(".task-summary");
        await Expect(words).ToHaveTextAsync("Today");
        await Field("first task 1", "Task").FillAsync("Half typ");

        // a sync would redraw the row too, but none is due within three minutes, and none works once the sign-in has run out
        if (asleepAndSignedOut) await Api.EndSignIns();
        await Page.Clock.FastForwardAsync(asleepAndSignedOut ? 8 * 60 * 60_000 : 2 * 60_000);

        await Expect(words).ToHaveTextAsync("Yesterday");
        var typed = Page.Locator(".task-row").First.GetByPlaceholder("Task", new() { Exact = true });
        await Expect(typed).ToHaveValueAsync("Half typ");
        await Expect(typed).ToBeFocusedAsync();
    }
}
