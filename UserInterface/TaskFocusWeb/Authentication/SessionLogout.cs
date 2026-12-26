using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Models;
using TaskFocusWeb.Components;
using TaskFocusWeb.Models;

namespace TaskFocusWeb.Authentication;

public sealed class SessionLogout(
    IDataService data,
    IDataSyncService sync,
    AuthStateProvider auth,
    IAuthenticationService authentication,
    AppState app,
    WorkspaceSaveGuard saveGuard,
    TaskFocusUI.Library.Models.ILoggedInUserModel user,
    NavigationManager navigation,
    IJSRuntime js)
{
    private Task? _transition;
    private TaskCompletionSource<bool>? _choice;
    private (int Generation, CancellationToken Session) _noticeOwner;
    private string? _notice;
    private int _signOutsElsewhere;

    public event Action? Changed;
    public bool IsActive => _transition != null;
    public bool IsSaving => IsActive && !IsChoosing;
    public bool IsChoosing => _choice != null;
    public string? Notice => IsCurrent(_noticeOwner.Generation, _noticeOwner.Session) ? _notice : null;

    internal bool IsCurrent(int generation, CancellationToken session) =>
        auth.IsCurrent(generation) && session == data.SessionToken && !session.IsCancellationRequested;

    private IJSInProcessRuntime Browser => (IJSInProcessRuntime)js;
    private bool IsLogoutPage => Browser.Invoke<bool>("taskFocus.isLogoutPage");

    public Task RequestAsync() => StartAsync();

    public Task VisitAsync(bool authenticated)
    {
        if (!IsLogoutPage) return Task.CompletedTask;
        var freshEntry = Browser.Invoke<bool>("taskFocus.consumeLogout");
        if (IsActive) return Task.CompletedTask;
        if (!freshEntry || !authenticated)
        {
            navigation.NavigateTo(authenticated ? "/inbox" : "/", replace: true);
            return Task.CompletedTask;
        }
        return StartAsync();
    }

    internal void ObserveSignInRequired(int generation, CancellationToken session)
    {
        if (!IsActive && Notice is null && IsCurrent(generation, session))
            SetNotice(DemoAccount.IsDemo(user.Id) ? "The demo has ended." : "Sign in again to resume syncing.", generation, session);
    }

    public void WatchOtherTabs() => Browser.InvokeVoid("taskFocus.onSignOut", DotNetObjectReference.Create(this));

    // a tab with nothing to lose signs out too; one with unsent changes or half-typed text keeps them behind the notice
    [JSInvokable]
    public async Task SignedOutInAnotherTab(string? account)
    {
        if (!auth.IsSignedInAs(account)) return;
        _signOutsElsewhere++;
        SetNotice("You signed out in another tab.", auth.Generation, data.SessionToken);
        await auth.DropLoginAsync();
        if (!IsActive && auth.LoginDropped && saveGuard.AllSaved && !Browser.Invoke<bool>("taskFocus.hasOpenForm")) await StartAsync(saved: true);
    }

    private void SetNotice(string notice, int generation, CancellationToken session)
    {
        _notice = notice;
        _noticeOwner = (generation, session);
        Changed?.Invoke();
    }

    public async Task<SignInAgainResult> SignInAgainAsync(AuthenticationUserModel user, Func<bool> isWanted)
    {
        var (generation, session) = _noticeOwner;
        // a sign-out in another tab meanwhile takes back an answer still on its way
        var signOuts = _signOutsElsewhere;
        var result = await authentication.SignInAgainAsync(user, () =>
            isWanted() && !IsActive && signOuts == _signOutsElsewhere && IsCurrent(generation, session));
        if (result == SignInAgainResult.SignedIn && IsCurrent(generation, session))
        {
            _notice = null;
            Changed?.Invoke();
        }
        return result;
    }

    public Task RequireLoginAsync(string notice)
    {
        SetNotice(notice, auth.Generation, data.SessionToken);
        return StartAsync();
    }

    public async Task TrySaveWorkspaceAsync()
    {
        Browser.InvokeVoid("taskFocus.commitFocusedInput");
        await Task.Yield();
        try { await sync.TrySync().WaitAsync(TimeSpan.FromSeconds(3), data.SessionToken); }
        catch (TimeoutException) { }
    }

    private Task StartAsync(bool saved = false)
    {
        if (_transition != null) return _transition;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _transition = completion.Task;
        _ = RunAsync(completion, saved);
        return completion.Task;
    }

    private async Task RunAsync(TaskCompletionSource completion, bool saved)
    {
        try
        {
            var session = data.SessionToken;
            var generation = auth.Generation;
            Browser.InvokeVoid("taskFocus.setLogoutInProgress", true);
            Browser.InvokeVoid("taskFocus.commitFocusedInput");
            // the field's change arrives once this call returns, and leaving turns edits away
            await Task.Yield();
            app.CanRefresh = true;
            Changed?.Invoke();

            // leaving the field can still have turned up a change
            var leaving = saved && saveGuard.AllSaved || await sync.SaveBeforeLeavingAsync(ChooseAsync);
            if (leaving && IsCurrent(generation, session))
            {
                var notice = Notice;
                app.DialogProvider?.DismissAll();
                app.CanRefresh = true;
                app.ShowProjectSubMenu = false;
                app.ShowContextSubMenu = false;
                app.FocusedProjectIdStr = null;
                app.FocusedContextIdStr = null;
                data.ResetDataStateOnLogout();
                var signingOut = auth.NotifyUserLogoutAsync();
                var signedOutGeneration = auth.Generation;
                await signingOut;
                if (auth.IsCurrent(signedOutGeneration))
                {
                    if (notice != null)
                    {
                        app.AlertSeverity = Severity.Info;
                        app.AlertMessage = notice;
                    }
                    navigation.NavigateTo("/", replace: IsLogoutPage);
                }
            }
            else if (IsLogoutPage && IsCurrent(generation, session))
            {
                navigation.NavigateTo("/inbox", replace: true);
            }
            completion.SetResult();
        }
        catch (Exception error)
        {
            completion.SetException(error);
        }
        finally
        {
            _transition = null;
            _choice = null;
            Browser.InvokeVoid("taskFocus.setLogoutInProgress", false);
            Changed?.Invoke();
        }
    }

    private Task<bool> ChooseAsync()
    {
        _choice = new TaskCompletionSource<bool>();
        Changed?.Invoke();
        return _choice.Task;
    }

    public void Choose(bool leave) => _choice?.TrySetResult(leave);
}
