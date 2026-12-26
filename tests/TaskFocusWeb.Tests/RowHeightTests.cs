namespace TaskFocusWeb.Tests;

public sealed class RowHeightTests(WebFixture web) : WebTest(web)
{
    [Fact]
    public async Task RowsAreOneLineHighAfterAJumpFromAWideWindowToANarrowOne()
    {
        await SignIn();
        await Expect(MenuLink("Today")).ToBeInViewportAsync();
        await Page.SetViewportSizeAsync(390, 844);
        // the names were measured beside the open menu, before it closed
        await Expect(MenuLink("Today")).Not.ToBeInViewportAsync();
        await Page.WaitForFunctionAsync("() => [...document.querySelectorAll('.task-row')].every(row => row.offsetHeight < 60)");
        await ShowsTasks("first task 1", "first task 2");
    }

    [Fact]
    public async Task WholeNamesShowAfterAPhoneIsTurned()
    {
        // each a thin letter longer, so that some of them only just fit on a line
        var tasks = Api.Data.Accounts["first"].Tasks;
        for (int id = 3; id <= 60; id++)
            tasks.Add(new() { Id = id, UserId = "first", TaskName = string.Concat(Enumerable.Repeat("a b ", 18)) + new string('i', id), InboxIndex = id - 1 });
        await Page.SetViewportSizeAsync(390, 844);
        await SignIn();

        foreach (var (width, height) in new[] { (844, 390), (390, 844), (844, 390) })
        {
            await Page.SetViewportSizeAsync(width, height);
            // past anything that still moves
            await Page.WaitForTimeoutAsync(800);
            await Page.WaitForFunctionAsync("() => { const names = [...document.querySelectorAll('.task-name textarea')]; return names.length === 60 && names.every(name => name.scrollHeight <= name.clientHeight); }");
        }
    }
}
