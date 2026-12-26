namespace TaskFocusWeb.Tests;

public sealed class DemoTests(WebFixture web) : WebTest(web)
{
    [Fact]
    public async Task TryTheDemoOpensASignedInDemoThatShowsItsSignInAndOffersNoChangePassword()
    {
        await Page.GotoAsync("/");
        await Button("Try the demo").ClickAsync();
        await Expect(Status).ToHaveTextAsync("Saved");
        await ShowsTasks($"{WebApi.Demo} task 1", $"{WebApi.Demo} task 2");
        await Expect(Page.GetByRole(AriaRole.Status).Filter(new() { HasText = "This demo is yours alone" }))
            .ToContainTextAsync($"sign in with {WebApi.Email(WebApi.Demo)} and the password {WebApi.Password(WebApi.Demo)}.");

        await MenuLink("Settings").ClickAsync();
        await Expect(Button("Manual Sync")).ToBeVisibleAsync();
        await Expect(Button("Change password")).ToBeHiddenAsync();
    }
}
