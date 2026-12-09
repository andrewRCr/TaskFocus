using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.Services.Synchronization;

namespace TaskFocusWeb.Authentication;

public sealed class SessionLogout(
    IDataService data,
    IDataSyncService sync,
    IAuthenticationService authentication,
    AppState app,
    NavigationManager navigation,
    IJSRuntime js)
{
    private Task? _transition;
    private TaskCompletionSource<bool>? _choice;
    private bool _routeRequested;
    private string? _notice;

    public event Action? Changed;
    public bool IsActive => _transition != null;
    public bool IsSaving => IsActive && !IsChoosing;
    public bool IsChoosing => _choice != null;
    public bool RequiresLogin => _notice != null;

    private IJSInProcessRuntime Browser => (IJSInProcessRuntime)js;
    private bool IsLogoutPage => Browser.Invoke<bool>("taskFocus.isLogoutPage");

    public Task RequestAsync()
    {
        if (_transition != null) return _transition;
        if (!_routeRequested)
        {
            _routeRequested = true;
            navigation.NavigateTo("/logout");
        }
        return Task.CompletedTask;
    }

    public Task VisitAsync(bool authenticated)
    {
        _routeRequested = false;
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

    public Task RequireLoginAsync(string notice)
    {
        _notice = notice;
        Changed?.Invoke();
        return StartAsync();
    }

    private Task StartAsync()
    {
        if (_transition != null) return _transition;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _transition = completion.Task;
        _ = RunAsync(completion);
        return completion.Task;
    }

    private async Task RunAsync(TaskCompletionSource completion)
    {
        try
        {
            var session = data.SessionToken;
            Browser.InvokeVoid("taskFocus.setLogoutInProgress", true);
            Browser.InvokeVoid("taskFocus.commitFocusedInput");
            app.CanRefresh = true;
            app.DialogProvider?.DismissAll();
            Changed?.Invoke();

            var leaving = await sync.SaveBeforeLeavingAsync(ChooseAsync);
            if (!session.IsCancellationRequested && (leaving || RequiresLogin))
            {
                app.CanRefresh = true;
                app.ShowProjectSubMenu = false;
                app.ShowContextSubMenu = false;
                app.FocusedProjectIdStr = null;
                app.FocusedContextIdStr = null;
                data.ResetDataStateOnLogout();
                await authentication.LogoutAsync();
                if (_notice is { } notice)
                {
                    app.AlertSeverity = Severity.Success;
                    app.AlertMessage = notice;
                }
                navigation.NavigateTo("/", replace: IsLogoutPage);
            }
            else if (IsLogoutPage && !session.IsCancellationRequested)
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
            _notice = null;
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
