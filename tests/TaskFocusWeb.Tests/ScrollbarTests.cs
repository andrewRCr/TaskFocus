namespace TaskFocusWeb.Tests;

public sealed class ScrollbarTests(WebFixture web) : WebTest(web)
{
    [Fact]
    public async Task ScrollbarsFollowTheDevicesLightOrDarkSetting()
    {
        await Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await SignIn();
        // the scrolling page itself, and a list inside it
        const string colors = "[document.documentElement, document.querySelector('.task-row')].map(part => getComputedStyle(part).scrollbarColor)";
        var dark = await Page.EvaluateAsync<string[]>(colors);
        await Page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light });
        await Page.WaitForFunctionAsync($"dark => {colors}.every((color, i) => color !== dark[i])", dark);
    }
}
