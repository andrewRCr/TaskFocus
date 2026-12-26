namespace TaskFocusWeb.Tests;

public sealed class UnsavedChangeTests(WebFixture web) : WebTest(web)
{
    [Fact]
    public async Task AFailedSaveSaysSoAndTheEditIsSentOnceTheServerAnswersAgain()
    {
        await SignIn();
        Api.Data.RejectTaskUpdates = true;
        await Rename("Sent later");
        await Expect(Status).ToHaveTextAsync("Not saved. Trying again…");
        await StoresName("first task 1");
        Api.Data.RejectTaskUpdates = false;
        await StoresName("Sent later");
        await Expect(Status).ToHaveTextAsync("Saved");
    }

    [Fact]
    public async Task LoggingOutWithAChangeThatCannotBeSavedOffersToStayAndStayingKeepsTheChange()
    {
        await Page.Clock.InstallAsync();
        await SignIn();
        Api.Data.RejectTaskUpdates = true;
        // only logging out saves this name, so the refused save below is its own; without one, staying would prove nothing
        await Field("first task 1", "Task").FillAsync("Kept by staying");
        await KeepTheCursorInTheField();
        await Page.RunAndWaitForResponseAsync(async () =>
        {
            await LogOut.ClickAsync();
            await Expect(Page.GetByText("Saving your changes...")).ToBeVisibleAsync();
        }, reply => reply.Request.Method == "PUT" && reply.Status == 503);
        // the app keeps trying to save for 15 seconds before it asks
        await Page.Clock.FastForwardAsync(15_000);
        await Button("Stay").ClickAsync();
        await ShowsTasks("Kept by staying", "first task 2");
        Api.Data.RejectTaskUpdates = false;
        await StoresName("Kept by staying");
        await Expect(LogOut).ToBeVisibleAsync();
    }

    [Fact]
    public async Task WhenTheSignInRunsOutThePasswordIsAskedForInPlaceAndTheWaitingEditIsSaved()
    {
        await SignIn();
        await Page.EvaluateAsync("() => window.notReloaded = true");
        await RenameAfterTheSignInRunsOut();
        await SignInAgain(WebApi.Password("first"));
        await Expect(Dialog).ToHaveCountAsync(0);
        await StoresName("Waiting to be saved");
        await Expect(Status).ToHaveTextAsync("Saved");
        await ShowsTasks("Waiting to be saved", "first task 2");
        Assert.True(await Page.EvaluateAsync<bool>("() => window.notReloaded === true"));
    }

    [Fact]
    public async Task AWrongPasswordWhenSigningInAgainShowsAnErrorAndKeepsTheEdit()
    {
        await SignIn();
        await RenameAfterTheSignInRunsOut();
        await SignInAgain("wrong");
        await Expect(Dialog.GetByRole(AriaRole.Alert)).ToContainTextAsync("There was an error when attempting to log in.");
        await ShowsTasks("Waiting to be saved", "first task 2");
        await Expect(Status).ToHaveTextAsync("Not saved yet");
        await StoresName("first task 1");
    }

    private async Task Rename(string name)
    {
        await Field("first task 1", "Task").FillAsync(name);
        await Page.Keyboard.PressAsync("Enter");
    }

    private async Task RenameAfterTheSignInRunsOut()
    {
        await Api.EndSignIns();
        await Rename("Waiting to be saved");
        await Expect(Page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Sign in again to resume syncing.");
    }

    private async Task SignInAgain(string password)
    {
        await Button("Sign in again").ClickAsync();
        await Dialog.GetByLabel("Password").FillAsync(password);
        await Dialog.GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true }).ClickAsync();
    }
}
