namespace TaskFocusWeb.Tests;

// two tabs of one browser share its storage; Page is the tab in use
public sealed class TwoTabTests(WebFixture web) : WebTest(web)
{
    private const string SignedOutElsewhere = "You signed out in another tab.";
    private ILocator Notice => Page.GetByRole(AriaRole.Alert).Filter(new() { HasText = SignedOutElsewhere });

    // each tab signs in for itself, so storage holds the second tab's login; or the second tab opens on the first one's
    public static TheoryData<bool, bool> SignInsAndSignOuts => new() { { true, true }, { true, false }, { false, true }, { false, false } };

    [Theory]
    [MemberData(nameof(SignInsAndSignOuts))]
    public async Task SigningOutInOneTabSignsTheOtherOutTooAndAReloadAsksForThePassword(bool separately, bool inTheFirst)
    {
        var (first, second) = await SignInTwice(separately);
        Page = inTheFirst ? first : second;
        await LogOut.ClickAsync();
        await AsksForThePassword();
        Page = inTheFirst ? second : first;
        await AsksForThePassword();
        await Expect(Page.GetByText(SignedOutElsewhere)).ToBeVisibleAsync();
        foreach (var tab in new[] { first, second })
        {
            Page = tab;
            await Page.ReloadAsync();
            await AsksForThePassword();
        }
    }

    [Theory]
    [MemberData(nameof(SignInsAndSignOuts))]
    public async Task AfterSigningOutInAnotherTabAnUnsentChangeWaitsUntilThePasswordIsGiven(bool separately, bool inTheFirst)
    {
        var (first, second) = await SignInTwice(separately);
        var (leaving, other) = inTheFirst ? (first, second) : (second, first);
        Page = other;
        Api.Data.RejectTaskUpdates = true;
        await Rename("Waiting to be saved");
        await Expect(Status).ToHaveTextAsync("Not saved. Trying again…");
        Page = leaving;
        await LogOut.ClickAsync();
        await AsksForThePassword();

        Page = other;
        await Expect(Notice).ToBeVisibleAsync();
        await ShowsTasks("Waiting to be saved", "first task 2");
        // the change waits here, even now that it could be saved
        var sent = new List<string>();
        Page.Request += (_, request) => sent.Add(request.Url);
        Api.Data.RejectTaskUpdates = false;
        await Expect(Status).ToHaveTextAsync("Not saved yet");
        await Task.Delay(3_000, TestContext.Current.CancellationToken);
        Assert.Empty(sent);
        await StoresName("first task 1");

        await SignInAgain();
        await StoresName("Waiting to be saved");
        await Expect(Status).ToHaveTextAsync("Saved");
        await Expect(Notice).ToHaveCountAsync(0);
        await Page.ReloadAsync();
        await ShowsTasks("Waiting to be saved", "first task 2");
    }

    [Fact]
    public async Task AfterSigningOutInAnotherTabHalfTypedTextStaysWithTheCursorInIt()
    {
        var (first, second) = await SignInTwice(separately: true);
        await Field("first task 1", "Task").FillAsync("Half typ");
        Page = first;
        await LogOut.ClickAsync();
        await AsksForThePassword();
        Page = second;
        await Expect(Notice).ToBeVisibleAsync();
        var typed = Page.Locator(".task-row").First.GetByPlaceholder("Task", new() { Exact = true });
        await Expect(typed).ToHaveValueAsync("Half typ");
        await Expect(typed).ToBeFocusedAsync();
    }

    [Theory]
    [InlineData("/settings", "Email Address")]
    [InlineData("/resetpw?email=first@example.invalid&token=unused", "New password")]
    public async Task AfterSigningOutInAnotherTabAHalfFilledAccountFormStays(string page, string field)
    {
        var (first, second) = await SignInTwice(separately: false);
        await Page.GotoAsync(page);
        if (page == "/settings") await Button("Update email").ClickAsync();
        var typed = (page == "/settings" ? Dialog : Page.Locator("form")).GetByLabel(field, new() { Exact = true });
        await typed.FillAsync("half typed");
        Page = first;
        await LogOut.ClickAsync();
        await AsksForThePassword();
        Page = second;
        await Expect(Page.GetByText(SignedOutElsewhere)).ToBeVisibleAsync();
        await Expect(typed).ToHaveValueAsync("half typed");
        await Expect(typed).ToBeFocusedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TextTypedBeforeThePageCouldTrackItIsKept(bool tracksLater)
    {
        await SignIn();
        var first = Page;
        await OpenTab();
        var (_, answer) = await HoldBack("**/workspace-save.js");
        await Page.GotoAsync("/");
        await Field("first task 1", "Task").FillAsync("Half typ");
        if (tracksLater) await Page.RunAndWaitForRequestFinishedAsync(() => { answer.SetResult(); return Task.CompletedTask; },
            new() { Predicate = request => request.Url.EndsWith("/workspace-save.js") });
        var second = Page;
        Page = first;
        await LogOut.ClickAsync();
        await AsksForThePassword();
        Page = second;
        // the page took the text for saved, so it asks once leaving the field turns it up
        if (tracksLater) await Button("Stay").ClickAsync();
        await Expect(Notice).ToBeVisibleAsync();
        await ShowsTasks("Half typ", "first task 2");
        answer.TrySetResult();
    }

    [Fact]
    public async Task ATabSignedOutElsewhereStillLearnsHowAnAddressIsChanged()
    {
        var (first, second) = await SignInTwice(separately: false);
        await Field("first task 1", "Task").FillAsync("Half typ");
        Page = first;
        await LogOut.ClickAsync();
        Page = second;
        await Expect(Notice).ToBeVisibleAsync();
        await Page.RouteAsync("**/api/User/EmailChangeFlow", route => route.FulfillAsync(new() { ContentType = "application/json", Body = "\"two-inbox\"" }));
        await Page.RunAndWaitForRequestAsync(() => Page.EvaluateAsync("() => Blazor.navigateTo('/unconfirmedupdatedemail')"), "**/api/User/EmailChangeFlow");
    }

    [Fact]
    public async Task SigningOutInAnotherTabTakesBackAPasswordStillBeingChecked()
    {
        var (first, second) = await SignInTwice(separately: false);
        await Api.EndSignIns();
        await Rename("Waiting to be saved");
        var (asked, answer) = await HoldBack("**/token");
        await Button("Sign in again").ClickAsync();
        await Dialog.GetByLabel("Password").FillAsync(WebApi.Password("first"));
        await Dialog.GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true }).ClickAsync();
        await asked;
        Page = first;
        await LogOut.ClickAsync();
        await AsksForThePassword();
        Page = second;
        await Expect(Page.GetByText(SignedOutElsewhere)).ToBeVisibleAsync();
        answer.SetResult();
        await Expect(Dialog).ToHaveCountAsync(0);
        await Expect(Notice).ToBeVisibleAsync();
        await ShowsTasks("Waiting to be saved", "first task 2");
        Page = first;
        await Page.ReloadAsync();
        await AsksForThePassword();
        // asked for again, it is taken
        Page = second;
        await SignInAgain();
        await StoresName("Waiting to be saved");
    }

    [Fact]
    public async Task LeavingFromTheNoticeDoesNotEndASignInMadeSinceInTheOtherTab()
    {
        var (first, second) = await SignInTwice(separately: false);
        await Field("first task 1", "Task").FillAsync("Given up");
        Page = first;
        await LogOut.ClickAsync();
        await SignInHere("first");
        Page = second;
        await Button("Sign out").ClickAsync();
        await Button("Sign out anyway").ClickAsync();
        await AsksForThePassword();
        Page = first;
        await Expect(LogOut).ToBeVisibleAsync();
        await Page.ReloadAsync();
        await ShowsTasks("first task 1", "first task 2");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherAccountInAnotherTabStaysSignedIn(bool signedInLast)
    {
        await Page.GotoAsync("/");
        var first = Page;
        await OpenTab();
        await Page.GotoAsync("/");
        var second = Page;
        foreach (var tab in signedInLast ? new[] { first, second } : [second, first])
        {
            Page = tab;
            await SignInHere(tab == first ? "first" : "second");
        }
        Page = first;
        await LogOut.ClickAsync();
        await AsksForThePassword();
        Page = second;
        await ShowsTasks("second task 1", "second task 2");
        await Expect(LogOut).ToBeVisibleAsync();
        await Expect(Notice).ToHaveCountAsync(0);
        if (!signedInLast) return;
        await Page.ReloadAsync();
        await ShowsTasks("second task 1", "second task 2");
    }

    [Fact]
    public async Task ADemoSignsOutInBothTabsAndOneWithAnUnsentChangeOffersANewDemo()
    {
        await Page.GotoAsync("/");
        await Button("Try the demo").ClickAsync();
        await Expect(Status).ToHaveTextAsync("Saved");
        var first = Page;
        await OpenTab();
        await Page.GotoAsync("/");
        await Expect(Status).ToHaveTextAsync("Saved");
        var saved = Page;
        await OpenTab();
        await Page.GotoAsync("/");
        await Page.Locator(".task-row").First.GetByPlaceholder("Task", new() { Exact = true }).FillAsync("Half typ");
        var typing = Page;

        Page = first;
        await LogOut.ClickAsync();
        Page = saved;
        await AsksForThePassword();
        Page = typing;
        await Expect(Notice).ToBeVisibleAsync();
        await Expect(Notice).Not.ToContainTextAsync("has ended");
        await Button("Start a new demo").ClickAsync();
        await Button("Sign out anyway").ClickAsync();
        await Expect(Status).ToHaveTextAsync("Saved");
        await ShowsTasks($"{WebApi.Demo} task 1", $"{WebApi.Demo} task 2");
    }

    [Fact]
    public async Task SigningInAgainInEachTabLeavesAReloadSignedInAfterALaterEndToo()
    {
        var (first, second) = await SignInTwice(separately: false);
        foreach (var tab in new[] { first, second, second })
        {
            Page = tab;
            await Api.EndSignIns();
            await Rename($"Renamed {Guid.NewGuid():N}");
            await SignInAgain();
            await Expect(Status).ToHaveTextAsync("Saved");
        }
        await first.CloseAsync();
        await Page.ReloadAsync();
        await Expect(LogOut).ToBeVisibleAsync();
        await Expect(Page.Locator(".task-row")).ToHaveCountAsync(2);
    }

    [Fact]
    public async Task SigningInAgainLeavesAnotherAccountsSignInForTheNextReload()
    {
        await SignIn();
        var first = Page;
        await Api.EndSignIns();
        await Rename("Waiting to be saved");
        await Expect(Button("Sign in again")).ToBeVisibleAsync();
        await OpenTab();
        await Page.GotoAsync("/");
        await SignInHere("second");
        var second = Page;
        Page = first;
        await SignInAgain();
        await StoresName("Waiting to be saved");
        Page = second;
        await Page.ReloadAsync();
        await ShowsTasks("second task 1", "second task 2");
    }

    [Theory]
    [InlineData("**/api/user/getcurrentuser")]
    [InlineData("**/api/task/GetAllTasksForUser")]
    public async Task ATabStillLoadingWhenTheOtherSignsOutAsksForThePassword(string request)
    {
        var (first, second) = await SignInTwice(separately: false);
        var (asked, answer) = await HoldBack(request);
        await second.ReloadAsync(new() { WaitUntil = WaitUntilState.Commit });
        await asked;
        Page = first;
        await LogOut.ClickAsync();
        await AsksForThePassword();
        // the tasks aren't waited for
        if (request.EndsWith("user")) answer.SetResult();
        Page = second;
        await AsksForThePassword();
        answer.TrySetResult();
    }

    [Fact]
    public async Task ASignInStoredWithoutItsAccountStillWorksAndEndsInBothTabs()
    {
        await SignIn();
        await Page.EvaluateAsync("""
            () => {
                const { id, token } = JSON.parse(localStorage.getItem("authToken.v1"));
                localStorage.setItem("authToken.v1", JSON.stringify({ id, token }));
            }
            """);
        await Page.ReloadAsync();
        await Expect(Status).ToHaveTextAsync("Saved");
        var first = Page;
        await OpenTab();
        await Page.GotoAsync("/");
        await Expect(Status).ToHaveTextAsync("Saved");
        await LogOut.ClickAsync();
        await AsksForThePassword();
        Page = first;
        await AsksForThePassword();
        await Page.ReloadAsync();
        await AsksForThePassword();
    }

    private async Task<(IPage First, IPage Second)> SignInTwice(bool separately)
    {
        await Page.GotoAsync("/");
        var first = Page;
        if (!separately) await SignInHere("first");
        await OpenTab();
        await Page.GotoAsync("/");
        var second = Page;
        if (separately)
        {
            await Expect(Button("Sign in")).ToBeVisibleAsync();
            Page = first;
            await SignInHere("first");
            Page = second;
            await SignInHere("first");
        }
        await Expect(Status).ToHaveTextAsync("Saved");
        await ShowsTasks("first task 1", "first task 2");
        return (first, second);
    }

    private async Task SignInHere(string owner)
    {
        await FillSignIn(WebApi.Email(owner), WebApi.Password(owner));
        await Expect(Status).ToHaveTextAsync("Saved");
    }

    private async Task AsksForThePassword()
    {
        await Expect(Button("Sign in")).ToBeVisibleAsync();
        await Expect(LogOut).ToHaveCountAsync(0);
        await ShowsTasks();
    }

    // the next such request in this tab waits until it is answered
    private async Task<(Task Asked, TaskCompletionSource Answer)> HoldBack(string request)
    {
        var (asked, answer) = (new TaskCompletionSource(), new TaskCompletionSource());
        await Page.RouteAsync(request, async route =>
        {
            asked.TrySetResult();
            await answer.Task;
            await route.ContinueAsync();
        });
        return (asked.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken), answer);
    }

    private async Task Rename(string name)
    {
        await Page.Locator(".task-row").First.GetByPlaceholder("Task", new() { Exact = true }).FillAsync(name);
        await Page.Keyboard.PressAsync("Enter");
    }

    private async Task SignInAgain()
    {
        await Button("Sign in again").ClickAsync();
        await Dialog.GetByLabel("Password").FillAsync(WebApi.Password("first"));
        await Dialog.GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true }).ClickAsync();
        await Expect(Dialog).ToHaveCountAsync(0);
    }
}
