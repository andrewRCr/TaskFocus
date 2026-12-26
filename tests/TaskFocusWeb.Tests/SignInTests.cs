using System.Text.RegularExpressions;

namespace TaskFocusWeb.Tests;

public sealed class SignInTests(WebFixture web) : WebTest(web)
{
    [Fact]
    public async Task SigningInShowsThatAccountsTasks()
    {
        await SignIn("second");
        await ShowsTasks("second task 1", "second task 2");
    }

    [Fact]
    public async Task AWrongPasswordShowsAnErrorAndStaysSignedOut()
    {
        await EnterSignIn(WebApi.Email("first"), "wrong");
        await Expect(Page.GetByRole(AriaRole.Alert)).ToContainTextAsync("There was an error when attempting to log in.");
        await Expect(LogOut).ToHaveCountAsync(0);
        await Page.ReloadAsync();
        await Expect(Button("Sign in")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task ReloadingThePageKeepsYouSignedIn()
    {
        await SignIn();
        await Page.ReloadAsync();
        await ShowsTasks("first task 1", "first task 2");
        await Expect(LogOut).ToBeVisibleAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("first")]
    [InlineData("second")]
    public async Task AUsedConfirmationLinkAsksForASignInUnlessThatAccountIsSignedIn(string? signedIn)
    {
        if (signedIn != null) await SignIn(signedIn);
        await Page.GotoAsync($"/unconfirmedemail?email={WebApi.Email("first").ToUpperInvariant()}&token=used");
        await Expect(Page.GetByRole(AriaRole.Status).Filter(new() { HasText = "Email confirmed." }))
            .ToHaveTextAsync(signedIn == "first" ? "Email confirmed." : "Email confirmed. Please log in to continue.");
        await Expect(signedIn == null ? Button("Sign in") : LogOut).ToBeVisibleAsync();
    }

    [Fact]
    public async Task LoggingOutReturnsToTheStartPageAndBackDoesNotBringTheTasksBack()
    {
        await SignIn();
        await ShowsTasks("first task 1", "first task 2");
        await LogOut.ClickAsync();
        await Expect(Button("Sign in")).ToBeVisibleAsync();
        await Expect(Page).ToHaveURLAsync("/");
        await Page.GoBackAsync(new() { WaitUntil = WaitUntilState.Commit });
        // Back leaves the address at the Inbox until the app returns a signed-out visitor to the start page
        await Expect(Page).ToHaveURLAsync(new Regex(@"//[^/]+/(\?|$)"));
        await Expect(Button("Sign in")).ToBeVisibleAsync();
        await ShowsTasks();
    }
}
