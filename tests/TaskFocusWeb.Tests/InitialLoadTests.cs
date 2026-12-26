namespace TaskFocusWeb.Tests;

public sealed class InitialLoadTests(WebFixture web) : WebTest(web)
{
    [Theory]
    [InlineData(false, "first")]
    [InlineData(true, "second")]
    public async Task AFailedLoadRecoversWithoutPressingRetry(bool signInAgain, string owner)
    {
        await Page.Clock.InstallAsync();
        if (signInAgain)
        {
            await SignIn();
            await LogOut.ClickAsync();
            await Expect(Button("Sign in")).ToBeVisibleAsync();
        }
        else
        {
            await Page.GotoAsync("/");
        }

        const string taskList = "**/api/task/GetAllTasksForUser";
        await Page.RouteAsync(taskList, route => route.FulfillAsync(new() { Status = 503 }));
        await Page.GetByPlaceholder("Email Address", new() { Exact = true }).FillAsync(WebApi.Email(owner));
        await Page.GetByPlaceholder("Password", new() { Exact = true }).FillAsync(WebApi.Password(owner));
        await Button("Sign in").ClickAsync();
        var retry = Button("Retry");
        await Expect(retry).ToBeVisibleAsync();
        await Page.UnrouteAsync(taskList);
        await Page.Clock.FastForwardAsync(181_000);

        await ShowsTasks($"{owner} task 1", $"{owner} task 2");
        await Expect(retry).ToHaveCountAsync(0);
        await Expect(Button("Add task")).ToBeVisibleAsync();
        await Expect(Status).ToHaveTextAsync("Saved");
    }

    [Fact]
    public async Task AFailedRetryDoesNotHideControlsAfterTheTimerHasLoadedTasks()
    {
        await Page.Clock.InstallAsync();
        const string taskList = "**/api/task/GetAllTasksForUser";
        int requests = 0;
        var recoveryArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRecovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Page.RouteAsync(taskList, async route =>
        {
            if (Interlocked.Increment(ref requests) == 4)
            {
                recoveryArrived.TrySetResult();
                await releaseRecovery.Task;
                await route.ContinueAsync();
            }
            else
            {
                await route.FulfillAsync(new() { Status = 503 });
            }
        });

        try
        {
            await EnterSignIn(WebApi.Email("first"), WebApi.Password("first"));
            var retry = Button("Retry");
            await Expect(retry).ToBeVisibleAsync();
            await Page.Clock.FastForwardAsync(181_000);
            await recoveryArrived.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            await retry.ClickAsync();
            await Expect(retry).ToBeDisabledAsync();

            await Page.RunAndWaitForResponseAsync(() =>
            {
                releaseRecovery.TrySetResult();
                return Task.CompletedTask;
            }, reply => reply.Status == 503 && reply.Url.EndsWith("/GetAllTasksForUser", StringComparison.Ordinal));
            await Page.Clock.RunForAsync(1_000);

            await ShowsTasks("first task 1", "first task 2");
            await Expect(retry).ToHaveCountAsync(0);
            await Expect(Button("Add task")).ToBeVisibleAsync();
            await Expect(Status).ToHaveTextAsync("Saved");
        }
        finally
        {
            releaseRecovery.TrySetResult();
        }
    }
}
