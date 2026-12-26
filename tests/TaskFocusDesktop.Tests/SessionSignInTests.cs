using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Web;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Caliburn.Micro;
using MaterialDesignThemes.Wpf;
using Microsoft.Extensions.Configuration;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.Dialogs;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusDesktop.ViewModels.SidePanel;
using TaskFocusDesktop.ViewModels.TopPanel;
using TaskFocusDesktop.Views.Dialogs;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Models;
using TaskFocusUI.Library.Tests;

namespace TaskFocusDesktop.Tests;

public sealed class SessionSignInTests
{
    [Fact]
    public Task ACurrentSignInSavesWithoutSigningInAgain() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.Edit();
        Assert.True(await f.Session.Sync.TrySync());
        f.AssertSaved();
        Assert.Equal(0, f.Server.SignInRequests);
        Assert.Empty(f.Shell.Notices);
    });

    [Fact]
    public Task AnEditIsStoredOnceAfterSigningInAgain() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.EditAfterExpiry();
        Assert.True(await f.Session.Sync.TrySync());
        f.AssertSaved();
        Assert.Equal(1, f.Server.SignInRequests);
        Assert.Equal(1, f.Server.RefusedWrites);
        Assert.Equal(f.Server.NewToken, f.User.Token);
        Assert.Empty(f.Shell.Notices);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheFinalSaveSignsInAgain(bool signOut) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.EditAfterExpiry();
        var session = f.Session.Data.SessionToken;
        bool offeredChoice = await LeaveOrOfferChoice(signOut ? f.LogOut : f.Close);

        Assert.False(offeredChoice);
        Assert.True(session.IsCancellationRequested);
        f.AssertSaved();
        Assert.Equal(1, f.Server.SignInRequests);
        Assert.Equal(signOut ? 1 : 0, f.SavedSignIn.Forgets);
        Assert.Empty(f.Shell.Notices);
    });

    [Fact]
    public Task ConcurrentRefusalsShareOneSignIn() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.EditAfterExpiry(writesOnly: false);
        using var token = f.Server.TokenHold = new("token", "");
        var saving = f.Session.Sync.TrySync();
        await AssertArrived(token, saving);
        var settings = f.GetSettings();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(settings.IsCompleted);
        Assert.Equal(1, f.Server.SignInRequests);
        Assert.Equal(2, f.Server.Refusals);
        token.Release();
        Assert.True(await saving);
        await settings;
        f.AssertSaved();
        Assert.Equal(1, f.Server.SignInRequests);
    });

    [Fact]
    public Task AnEarlierSaveUsesTheRenewedSignInAfterItsReplyArrives() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.EditAfterExpiry(writesOnly: false);
        using var reply = f.Server.RefusalHold = new("user", "UpdateName");
        var savingName = new UserEndpoint(f.Api).UpdateName(new() { Id = "first", FirstName = "Saved name" });
        await AssertArrived(reply, savingName);
        Assert.True(await f.Session.Sync.TrySync());
        reply.Release();
        await savingName;
        f.AssertSaved(expectedWrites: 2);
        Assert.Equal("Saved name", f.Session.Api.Accounts["first"].User.FirstName);
        Assert.Equal(1, f.Server.SignInRequests);
    });

    [Theory]
    [InlineData("refused")]
    [InlineData("missing")]
    [InlineData("unreadable")]
    [InlineData("another account")]
    [InlineData("renewed profile refused")]
    [InlineData("renewed save refused")]
    public Task ASignInThatCannotBeRestoredOpensOneDialog(string result) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.EditAfterExpiry();
        f.Server.TokenStatus = result == "refused" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK;
        f.SavedSignIn.State = result;
        f.Server.ProfileStatus = result == "renewed profile refused" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK;
        f.Server.RefuseRenewedRequests = result == "renewed save refused";
        Assert.False(await f.Session.Sync.TrySync());
        Assert.False(await f.Session.Sync.TrySync());
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        var dialog = Assert.Single(f.Shell.SignInDialogs);
        Assert.Same(dialog, OpenDialog);
        Assert.Equal(("first", ""), (dialog.Email, dialog.Password));
        Assert.Empty(f.Shell.Notices);
        Assert.Equal("Signed out", f.Shell.SyncStatusStr);
        Assert.True(f.Shell.CanSignInAgain);
        Assert.Equal(1, f.SavedSignIn.Reads);
        Assert.Equal(result is "missing" or "unreadable" ? 0 : 1, f.Server.SignInRequests);
        Assert.Equal(result.StartsWith("renewed", StringComparison.Ordinal) ? 1 : 0, f.Server.RenewedProfiles);
        Assert.Equal("first", f.User.Id);
        Assert.Empty(f.Session.Api.Writes);
        Assert.True(await LeaveOrOfferChoice(f.Close, leaveAnyway: true));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(WpfThread.ShellHost.IsOpen);
        Assert.Single(f.Shell.SignInDialogs);
    });

    [Theory]
    [InlineData("first")]
    [InlineData("renamed@example.test")]
    public Task SigningInAgainStoresAWaitingEditOnce(string address) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        var session = f.Session.Data.SessionToken;
        var dialog = await f.EndSignIn(address);
        await SignIn(dialog, address, "new password");
        await f.AssertSignedInAgain();
        f.AssertSaved();
        Assert.False(session.IsCancellationRequested);
        Assert.Equal("first", f.User.Id);
        Assert.Equal((address, "new password"), f.SavedSignIn.Saved);
        Assert.Equal(address, f.Session.Data.GetDataStateCurrentUser()!.Email);
        Assert.Equal("", dialog.Password);
        Assert.Empty(f.Shell.Notices);
    });

    [Fact]
    public Task TheDialogDoesNotOpenAgainAfterTheButtonOpenedItFirst() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        await f.Shell.HandleAsync(new SignInEndedEvent(f.Session.Data.SessionToken, (_, _, _) => Task.FromResult(SignInAgainResult.SignedIn)), default);
        Assert.Empty(f.Shell.SignInDialogs);
        f.Shell.SignInAgainCommand.Execute(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        OpenDialog!.CloseDialogCommand.Execute(null);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Single(f.Shell.SignInDialogs);
        Assert.Null(OpenDialog);
    });

    [Theory]
    [InlineData("wrong password", LoginWidgetViewModel.RefusedMessage)]
    [InlineData("another account", "That's a different account. To switch accounts, cancel and log out.")]
    [InlineData("too many tries", ApiRequest.TooManyRequestsMessage)]
    [InlineData("no connection", ApiRequest.ServiceUnavailableMessage)]
    [InlineData("unreadable answer", ApiRequest.RequestFailedMessage)]
    [InlineData("profile refused", LoginWidgetViewModel.RefusedMessage)]
    public Task ASignInThatFailsSaysWhyAndChangesNothing(string result, string message) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        var dialog = await f.EndSignIn();
        f.Server.TokenStatus = result == "too many tries" ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK;
        f.Server.ProfileStatus = result == "profile refused" ? HttpStatusCode.Unauthorized : HttpStatusCode.OK;
        f.Server.TokenFailure = result switch
        {
            "no connection" => () => throw new HttpRequestException("offline"),
            "unreadable answer" => () => new(HttpStatusCode.OK) { Content = new StringContent("<p>hotel wifi</p>", null, "text/html") },
            _ => null
        };
        await SignIn(dialog, result == "another account" ? "second" : "first", result is "wrong password" or "another account" ? "password" : "new password");

        Assert.Same(dialog, OpenDialog);
        Assert.Equal((true, message), (dialog.IsFeedbackError, dialog.FeedbackMessage));
        f.AssertStillSignedOut();
        Assert.True(f.Session.Sync.SaveSnapshot.Pending);

        f.Server.TokenStatus = f.Server.ProfileStatus = HttpStatusCode.OK;
        f.Server.TokenFailure = null;
        await SignIn(dialog, "first", "new password");
        await f.AssertSignedInAgain();
        f.AssertSaved();
    });

    [Fact]
    public Task AfterCancelTheButtonOpensTheDialogAgain() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        var cancelled = await f.EndSignIn();
        cancelled.Password = "new password";
        cancelled.CloseDialogCommand.Execute(null);
        Assert.Null(OpenDialog);
        Assert.Equal("", cancelled.Password);
        Assert.False(await f.Session.Sync.TrySync());
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Single(f.Shell.SignInDialogs);
        f.AssertStillSignedOut();

        f.Shell.SignInAgainCommand.Execute(null);
        var dialog = f.Shell.SignInDialogs[^1];
        Assert.NotSame(cancelled, dialog);
        Assert.Same(dialog, OpenDialog);
        Assert.Equal(("first", ""), (dialog.Email, dialog.Password));
        await SignIn(dialog, "first", "new password");
        await f.AssertSignedInAgain();
        f.AssertSaved();
    });

    public static TheoryData<string, bool> LateAnswers()
    {
        var data = new TheoryData<string, bool>();
        foreach (var leaving in new[] { "cancel", "click outside", "log out", "close", "stay" })
            foreach (var profile in new[] { false, true })
                data.Add(leaving, profile);
        return data;
    }

    [Theory]
    [MemberData(nameof(LateAnswers))]
    public Task AnAnswerThatComesTooLateChangesNothing(string leaving, bool profile) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        var dialog = await f.EndSignIn();
        var session = f.Session.Data.SessionToken;
        using var answer = new SessionApi.HeldReply("", "");
        if (profile) f.Server.ProfileHold = answer;
        else f.Server.TokenHold = answer;
        var signingIn = SignIn(dialog, "first", "new password");
        await answer.Arrived;

        if (leaving == "cancel") dialog.CloseDialogCommand.Execute(null);
        else if (leaving == "click outside") WpfThread.ShellHost.CurrentSession!.Close();
        else Assert.True(await LeaveOrOfferChoice(leaving == "log out" ? f.LogOut : f.Close, leaveAnyway: leaving != "stay"));
        answer.Release();
        await signingIn;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        bool ended = leaving is "log out" or "close";
        Assert.Equal(ended, session.IsCancellationRequested);
        if (ended) Assert.Equal(("", false), (f.User.Token, f.Shell.CanSignInAgain));
        else f.AssertStillSignedOut();
        Assert.Null(f.SavedSignIn.Saved);
        Assert.Equal("", dialog.Password);
        Assert.False(WpfThread.ShellHost.IsOpen);
        Assert.Single(f.Shell.SignInDialogs);
        Assert.Empty(f.Session.Api.Writes);
        Assert.Empty(f.Shell.Notices);
    });

    [Theory]
    [InlineData("draft", false)]
    [InlineData("draft", true)]
    [InlineData("message", false)]
    public Task AnOpenDialogComesFirst(string open, bool demo) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start(demo);
        NewTaskDialogViewModel? draft = null;
        if (open == "draft")
        {
            _ = f.Shell.ShowDialog(ViewCatalog.DialogView.AddNewTaskDialog);
            draft = Assert.IsType<NewTaskDialogViewModel>(f.Shell.Dialog);
            draft.NewTask!.TaskName = "Draft";
        }
        else
        {
            f.LoseAnEdit();
            await Until(() => f.Shell.OpenNotice != null);
        }
        int notices = f.Shell.Notices.Count;
        await f.EndSignInBehindADialog();
        Assert.Empty(f.Shell.SignInDialogs);
        Assert.Equal(notices, f.Shell.Notices.Count);
        Assert.Equal("Signed out", f.Shell.SyncStatusStr);

        if (draft != null)
        {
            Assert.Same(draft, f.Shell.Dialog);
            Assert.Equal("Draft", draft.NewTask!.TaskName);
            f.Shell.Close();
        }
        else f.Shell.OpenNotice!.Close();
        await Until(() => demo ? f.Shell.OpenNotice != null : OpenDialog != null);
        Assert.Equal(demo ? 0 : 1, f.Shell.SignInDialogs.Count);
    });

    [Fact]
    public Task AnotherEndOpensTheDialogAgain() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        var first = await f.EndSignIn();
        await SignIn(first, "first", "new password");
        await f.AssertSignedInAgain();

        f.Session.RenameTask("Later edit");
        f.Server.RefuseRenewedRequests = true;
        f.Server.Account = ("first", "newer password");
        Assert.False(await f.Session.Sync.TrySync());
        await Until(() => OpenDialog != null);
        Assert.Equal(2, f.Shell.SignInDialogs.Count);
        f.Server.RefuseRenewedRequests = false;
        await SignIn(OpenDialog!, "first", "newer password");
        await f.AssertSignedInAgain();
        Assert.Equal(["Saved edit", "Later edit"], f.Session.Api.TaskPuts);
        Assert.Equal(("first", "newer password"), f.SavedSignIn.Saved);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ALateRefusalOfTheOldSignInIsSentAgainWithTheNewOne(bool renewedBefore) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.EditAfterExpiry(writesOnly: false);
        if (!renewedBefore) f.Server.Account = ("first", "new password");
        f.Server.RefuseRenewedRequests = true;
        using var reply = new SessionApi.HeldReply("user", "GetCurrentUserSettings");
        if (renewedBefore) f.Server.RenewedRefusalHold = reply;
        else f.Server.RefusalHold = reply;
        var late = f.GetSettings();
        await AssertArrived(reply, late);
        Assert.False(await f.Session.Sync.TrySync());
        await Until(() => OpenDialog != null);

        f.Server.RefuseRenewedRequests = false;
        f.Server.Account = ("first", "new password");
        await SignIn(OpenDialog!, "first", "new password");
        await f.AssertSignedInAgain();
        f.Server.SettingsBearers.Clear();
        reply.Release();
        await late;
        Assert.Equal(new[] { f.Server.NewToken }, f.Server.SettingsBearers);
        await f.AssertSignedInAgain();
        Assert.Single(f.Shell.SignInDialogs);
        f.AssertSaved();
    });

    [Fact]
    public Task AnEndedDemoOnlySaysSo() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start(demo: true);
        await f.EndSignInBehindADialog();
        var notice = Assert.Single(f.Shell.Notices);
        Assert.Equal("The demo has ended.", notice.Message);
        Assert.Same(notice, f.Shell.OpenNotice);
        Assert.Equal("Signed out", f.Shell.SyncStatusStr);
        Assert.False(f.Shell.CanSignInAgain);
        f.Shell.SignInAgainCommand.Execute(null);
        Assert.Empty(f.Shell.SignInDialogs);
        f.Shell.EndSessionForClose();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Null(f.Shell.OpenNotice);
    });

    [Fact]
    public Task ALockerThatCannotBeWrittenKeepsTheNewSignIn() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        var dialog = await f.EndSignIn();
        f.SavedSignIn.State = "unwritable";
        await SignIn(dialog, "first", "new password");
        await f.AssertSignedInAgain();
        f.AssertSaved();
        Assert.Null(f.SavedSignIn.Saved);
    });

    [Fact]
    public Task TheDialogSignsInAndEmptiesThePassword() => WpfThread.Run(async () =>
    {
        TaskEditorCommitTests.LoadResources();
        using var f = await Fixture.Start();
        using var host = new HostWindow();
        f.Shell.ShowsViews = true;
        await f.EndSignInBehindADialog();
        var view = Assert.IsType<SignInAgainDialogView>(host.Dialogs.DialogContent);
        await Until(() => view.IsLoaded);
        var password = view.PasswordInput;
        Assert.Equal("first", view.AddressInput.Text);
        var signIn = Buttons(view).Single(button => button.IsDefault);
        Assert.False(signIn.IsEnabled);

        password.Password = "new password";
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.True(signIn.IsEnabled);
        signIn.Command.Execute(null);
        await f.AssertSignedInAgain();
        f.AssertSaved();
        Assert.False(host.Dialogs.IsOpen);
        Assert.Equal("", password.Password);
    });

    // the dialog host's own window can't take the keyboard off the screen, so an ordinary one shows the view
    [Fact]
    public Task TheCursorStartsInThePasswordAndEscapeCancels() => WpfThread.Run(async () =>
    {
        TaskEditorCommitTests.LoadResources();
        using var f = await Fixture.Start();
        var dialog = await f.EndSignIn();
        var view = new SignInAgainDialogView { DataContext = dialog };
        var window = new Window
        {
            Content = view, WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Width = 800, Height = 600, Left = -20000, Top = -20000
        };
        try
        {
            window.Show();
            await Until(() => Keyboard.FocusedElement == view.PasswordInput);
            view.PasswordInput.Password = "new password";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Equal("new password", dialog.Password);

            foreach (var key in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.PreviewKeyUpEvent })
                InputManager.Current.ProcessInput(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(view)!, Environment.TickCount, Key.Escape)
                    { RoutedEvent = key });
            await Until(() => OpenDialog == null);
            Assert.Equal(("", ""), (dialog.Password, view.PasswordInput.Password));
            f.AssertStillSignedOut();
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AnEmailLookupDoesNotConfirmTheRenewedSignIn(bool duringTheSave) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.EditAfterExpiry();
        Task<bool> Lookup() => f.Session.Data.CheckUserExists(new() { Email = "taken@example.test" });
        if (duringTheSave)
        {
            f.Server.RefuseRenewedRequests = true;
            using var reply = f.Server.RenewedRefusalHold = new("task", "");
            var saving = f.Session.Sync.TrySync();
            await AssertArrived(reply, saving);
            Assert.True(await Lookup());
            reply.Release();
            Assert.False(await saving);
        }
        else
        {
            f.Session.Api.RejectTaskUpdates = true;
            Assert.False(await f.Session.Sync.TrySync());
            Assert.True(await Lookup());
            f.Server.RefuseRenewedRequests = true;
            Assert.False(await f.Session.Sync.TrySync());
        }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        Assert.Equal(1, f.Server.SignInRequests);
        Assert.Equal("Signed out", f.Shell.SyncStatusStr);
        Assert.Same(Assert.Single(f.Shell.SignInDialogs), OpenDialog);
        Assert.True(f.Session.Sync.SaveSnapshot.Pending);
        Assert.Empty(f.Session.Api.Writes);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AServiceFailureAllowsAnotherAttemptWithoutAMessage(bool profile) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.EditAfterExpiry();
        if (profile) f.Server.ProfileStatus = HttpStatusCode.ServiceUnavailable;
        else f.Server.TokenStatus = HttpStatusCode.ServiceUnavailable;
        Assert.False(await f.Session.Sync.TrySync());
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Empty(f.Shell.Notices);
        Assert.Equal("Sync failed", f.Shell.SyncStatusStr);
        Assert.Equal(1, f.Server.SignInRequests);

        f.Server.TokenStatus = f.Server.ProfileStatus = HttpStatusCode.OK;
        Assert.True(await f.Session.Sync.TrySync());
        Assert.Equal(2, f.Server.SignInRequests);
        f.AssertSaved();
        Assert.Empty(f.Shell.Notices);
    });

    [Fact]
    public Task LoggingOutOpensAClosedMenuForTheNextSignIn() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.Shell.IsMenuOpen = false;
        await f.LogOut();
        Assert.True(f.Shell.IsMenuOpen);
        Assert.False(f.Shell.ShowMenuPanel);
    });

    [Fact]
    public Task LoggingOutDuringRenewalLeavesTheNextSignInInPlace() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.Server.Expired = true;
        using var profile = f.Server.ProfileHold = new("user", "getcurrentuser");
        var oldRequest = f.GetSettings();
        await AssertArrived(profile, oldRequest);

        await f.LogOut();
        await f.Api.GetLoggedInUserInfoAsync("second");
        profile.Release();
        await AssertRefused(oldRequest);
        Assert.Equal("second", f.User.Id);
        Assert.Equal("second", f.Api.APIClient.DefaultRequestHeaders.Authorization?.Parameter);
        Assert.Equal(1, f.Server.SignInRequests);
        Assert.Equal(1, f.SavedSignIn.Forgets);
        Assert.Equal(new[] { "first" }, f.Server.SettingsBearers);
        Assert.Empty(f.Shell.Notices);
    });

    [Fact]
    public Task ARefusalAfterTheSessionEndsLeavesTheNextSignInInPlace() => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.Server.Expired = true;
        using var reply = f.Server.RefusalHold = new("user", "GetCurrentUserSettings");
        var oldRequest = f.GetSettings();
        await AssertArrived(reply, oldRequest);

        f.Shell.EndSessionForClose();
        await f.Api.GetLoggedInUserInfoAsync("second");
        reply.Release();
        await AssertRefused(oldRequest);
        Assert.Equal("second", f.User.Id);
        Assert.Equal(0, f.Server.SignInRequests);
        Assert.Equal(new[] { "first" }, f.Server.SettingsBearers);
        Assert.Empty(f.Shell.Notices);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AFailedFinalSaveOffersAChoiceBeforeTheDialog(bool signOut) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.EditAfterExpiry();
        f.Server.TokenStatus = HttpStatusCode.Unauthorized;
        Assert.True(await LeaveOrOfferChoice(signOut ? f.LogOut : f.Close, () =>
        {
            Assert.Empty(f.Shell.Notices);
            Assert.Empty(f.Shell.SignInDialogs);
            Assert.False(f.Shell.CanSignInAgain);
        }));
        Assert.False(f.Session.Data.SessionToken.IsCancellationRequested);
        Assert.Empty(f.Session.Api.Writes);
        await Until(() => OpenDialog != null);
        Assert.Single(f.Shell.SignInDialogs);
        Assert.Empty(f.Shell.Notices);
    });

    private static SignInAgainDialogViewModel? OpenDialog =>
        WpfThread.ShellHost.IsOpen ? WpfThread.ShellHost.DialogContent as SignInAgainDialogViewModel : null;

    // returns once the dialog has closed or can be tried again
    private static async Task SignIn(SignInAgainDialogViewModel dialog, string address, string password)
    {
        (dialog.Email, dialog.Password) = (address, password);
        Assert.True(dialog.CanSignIn);
        dialog.ProcessSubmitActionCommand.Execute(null);
        await Until(() => dialog.CanSignIn || OpenDialog != dialog);
    }

    private static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 500 && !done(); i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(done());
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }

    private static IEnumerable<Button> Buttons(DependencyObject parent) => LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>()
        .SelectMany(child => child is Button button ? [button] : Buttons(child));

    private static async Task<bool> LeaveOrOfferChoice(Func<Task> leave, System.Action? inspectChoice = null, bool leaveAnyway = false)
    {
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOpened(object sender, DialogOpenedEventArgs args) => opened.TrySetResult();
        var host = WpfThread.ShellHost;
        host.DialogOpened += OnOpened;
        try
        {
            var leaving = leave();
            await Task.WhenAny(leaving, opened.Task).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            bool offeredChoice = opened.Task.IsCompletedSuccessfully;
            if (offeredChoice)
            {
                try { inspectChoice?.Invoke(); }
                finally { Choose(leaveAnyway); }
            }
            await leaving;
            return offeredChoice;
        }
        finally { host.DialogOpened -= OnOpened; }
    }

    private static void Choose(bool leave)
    {
        var content = Assert.IsType<StackPanel>(WpfThread.ShellHost.DialogContent);
        var buttons = Assert.IsType<StackPanel>(content.Children[1]);
        Assert.IsType<Button>(buttons.Children[leave ? 1 : 0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task AssertArrived(SessionApi.HeldReply reply, Task request)
    {
        var arrived = reply.Arrived;
        Assert.Same(arrived, await Task.WhenAny(arrived, request));
        Assert.True(arrived.IsCompletedSuccessfully);
    }

    private static async Task AssertRefused(Task request) =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<HttpRequestException>(() => request)).StatusCode);

    // a real dialog host in a window off the screen, in place of the shared one that has no window
    private sealed class HostWindow : IDisposable
    {
        private readonly Func<Type, IEnumerable<object>> _getAllInstances = IoC.GetAllInstances;
        private readonly Window _window = new()
        {
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false, Width = 800, Height = 600, Left = -20000, Top = -20000
        };
        internal DialogHost Dialogs { get; } = new() { Identifier = WpfThread.ShellHost.Identifier };

        internal HostWindow()
        {
            WpfThread.ShellHost.Identifier = null;
            IoC.GetAllInstances = _ => [];
            if (!AssemblySource.Instance.Contains(typeof(SignInAgainDialogView).Assembly))
                AssemblySource.Instance.Add(typeof(SignInAgainDialogView).Assembly);
            _window.Content = Dialogs;
            _window.Show();
        }

        public void Dispose()
        {
            Dialogs.CurrentSession?.Close();
            _window.Close();
            IoC.GetAllInstances = _getAllInstances;
            (WpfThread.ShellHost.Identifier, Dialogs.Identifier) = (Dialogs.Identifier, null);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly EventAggregator _events = new();
        private readonly AppState _app = new() { IsAuthenticated = true, AppWindowHeight = 800 };
        private readonly Func<Type, string, object> _getInstance = IoC.GetInstance;
        internal LoggedInUserModel User { get; } = new();
        internal APIHelper Api { get; private set; } = null!;
        internal Server Server { get; private set; } = null!;
        internal SavedSignIn SavedSignIn { get; } = new();
        internal SessionFixture Session { get; }
        internal CollectionDialogTests.TestShell Shell { get; private set; } = null!;

        private Fixture()
        {
            Session = new(connect: server =>
            {
                Server = new(server, SavedSignIn);
                var config = new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?> { ["api"] = "https://taskfocus.test" }).Build();
                return Api = SessionSignInHandler.Connect(User, config, SavedSignIn,
                    () => Session!.Data.SessionToken, _events, Server);
            });
        }

        internal static async Task<Fixture> Start(bool demo = false)
        {
            var f = new Fixture();
            try
            {
                var account = f.Session.Api.Accounts["first"].User;
                account.Email = "first";
                if (demo) account.Id = "demo-1";
                await f.Api.GetLoggedInUserInfoAsync("first");
                Assert.True(await f.Session.Sync.TrySync());
                f.Server.SettingsBearers.Clear();
                IoC.GetInstance = (type, _) => type.Name switch
                {
                    nameof(AuthWidgetViewModel) => new AuthWidgetViewModel(f.User, f._events, f._app, f.Session.Data, f.Session.State),
                    nameof(NavMenuViewModel) => new NavMenuViewModel(f._events, f._app),
                    nameof(InboxViewModel) => new InboxViewModel(f._events, f._app, null!, f.Session.State, f.Session.Data, f.Session.Helper),
                    nameof(LoginWidgetViewModel) => new LoginWidgetViewModel(f.Api, null!, f._events, f._app, f.Session.Data, f.SavedSignIn),
                    nameof(HomeViewModel) => new HomeViewModel(f._events, f._app, new UserEndpoint(f.Api)),
                    _ => throw new InvalidOperationException(type.Name)
                };
                f.Shell = new(f.Api, f.User, f._events, f.Session.Data, f.Session.Sync, f.Session.Helper,
                    f.Session.State, f._app, f.SavedSignIn);
                return f;
            }
            catch
            {
                f.Dispose();
                throw;
            }
        }

        internal void Edit() => Session.RenameTask("Saved edit");

        internal void EditAfterExpiry(bool writesOnly = true)
        {
            Edit();
            Server.Expired = true;
            Server.RefuseOnlyWrites = writesOnly;
        }

        // the password, and the address if given, changed on another device
        internal async Task<SignInAgainDialogViewModel> EndSignIn(string address = "first")
        {
            await EndSignInBehindADialog(address);
            var dialog = Assert.Single(Shell.SignInDialogs);
            Assert.Same(dialog, OpenDialog);
            AssertStillSignedOut();
            return dialog;
        }

        internal async Task EndSignInBehindADialog(string address = "first")
        {
            EditAfterExpiry();
            Server.Account = (address, "new password");
            Session.Api.Accounts["first"].User.Email = address;
            Assert.False(await Session.Sync.TrySync());
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }

        internal void LoseAnEdit() => ((Action<CancellationToken, string>)typeof(DataSyncService)
            .GetField(nameof(DataSyncService.CollectionEditLost), BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(Session.Sync)!)(Session.Data.SessionToken, "An edit was lost.");

        internal void AssertStillSignedOut()
        {
            Assert.Equal(("first", "first", "first"), (User.Token, User.Id, User.Email));
            Assert.Equal("first", Api.APIClient.DefaultRequestHeaders.Authorization?.Parameter);
            Assert.Null(SavedSignIn.Saved);
            Assert.Equal(("Signed out", true), (Shell.SyncStatusStr, Shell.CanSignInAgain));
            Assert.Empty(Session.Api.Writes);
        }

        internal async Task AssertSignedInAgain()
        {
            await Until(() => Shell.SyncStatusStr == "Synchronized" && !Session.Sync.SaveSnapshot.Pending);
            Assert.Equal(Server.NewToken, User.Token);
            Assert.False(Shell.CanSignInAgain);
            Assert.Null(OpenDialog);
        }

        internal Task<UserSettingsModel> GetSettings() => new UserEndpoint(Api).GetCurrentUserSettings();
        internal Task LogOut() => Shell.HandleAsync(new AuthStatusChangedEvent(false, Session.Data.SessionToken), default);
        internal async Task Close()
        {
            if (await Shell.RequestCloseAsync()) Shell.EndSessionForClose();
        }

        internal void AssertSaved(int expectedWrites = 1)
        {
            Assert.Equal("Saved edit", Assert.Single(Session.Api.TaskPuts));
            Assert.Equal("Saved edit", Session.Api.Accounts["first"].Tasks.Single(task => task.Id == 1).TaskName);
            Assert.Equal(expectedWrites, Session.Api.Writes.Count);
        }

        public void Dispose()
        {
            IoC.GetInstance = _getInstance;
            WpfThread.ShellHost.CurrentSession?.Close();
            (Shell?.MainContentPanel as InboxViewModel)?.StopWatchingTaskData();
            Session.Data.ResetDataStateOnLogout();
            Api?.APIClient.Dispose();
            Session.Dispose();
        }
    }

    internal sealed class SavedSignIn : ISavedSignIn
    {
        internal string? State { get; set; }
        internal (string Username, string Password)? Saved { get; private set; }
        internal int Reads { get; private set; }
        internal int Forgets { get; private set; }
        public (string Username, string Password)? Read()
        {
            Reads++;
            return State switch
            {
                "missing" => null,
                "unreadable" => throw new InvalidOperationException(),
                "another account" => ("second", "password"),
                _ => Saved ?? ("first", "password")
            };
        }
        public void Save(string username, string password) =>
            Saved = State == "unwritable" ? throw new InvalidOperationException() : (username, password);
        public void Forget() => Forgets++;
    }

    private sealed class Server : DelegatingHandler
    {
        private readonly SavedSignIn _saved;
        internal bool Expired { get; set; }
        internal bool RefuseOnlyWrites { get; set; }
        internal bool RefuseRenewedRequests { get; set; }
        internal int SignInRequests { get; private set; }
        internal int RenewedProfiles { get; private set; }
        internal int Refusals { get; private set; }
        internal int RefusedWrites { get; private set; }
        internal (string Address, string Password) Account { get; set; } = ("first", "password");
        internal HttpStatusCode TokenStatus { get; set; } = HttpStatusCode.OK;
        internal Func<HttpResponseMessage>? TokenFailure { get; set; }
        internal HttpStatusCode ProfileStatus { get; set; } = HttpStatusCode.OK;
        internal SessionApi.HeldReply? TokenHold { get; set; }
        internal SessionApi.HeldReply? ProfileHold { get; set; }
        internal SessionApi.HeldReply? RefusalHold { get; set; }
        internal SessionApi.HeldReply? RenewedRefusalHold { get; set; }
        internal List<string> SettingsBearers { get; } = [];
        internal string NewToken { get; private set; } = "";

        internal Server(SessionApi api, SavedSignIn saved) : base(api)
        {
            _saved = saved;
            api.TokenOwner = token => token == NewToken ? (_saved.State == "another account" ? "second" : "first") : token;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/token")
            {
                SignInRequests++;
                var values = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
                var login = (values["username"], values["password"]);
                var account = login == ("second", "password") ? "second" : "first";
                if (TokenHold is { } hold) await hold.WaitForRelease();
                if (TokenFailure is { } failure) return failure();
                if (TokenStatus != HttpStatusCode.OK) return new(TokenStatus);
                if (account == "first" && login != Account) return new(HttpStatusCode.BadRequest);
                var payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
                    { [ClaimTypes.NameIdentifier] = account, ["sequence"] = SignInRequests });
                NewToken = $"e30.{Convert.ToBase64String(payload).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.test";
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new AuthenticatedUser { AccessToken = NewToken }) };
            }

            if (path.EndsWith("/CheckUserExists", StringComparison.OrdinalIgnoreCase))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(true) };

            var bearer = request.Headers.Authorization!.Parameter!;
            var settings = path.EndsWith("/GetCurrentUserSettings", StringComparison.Ordinal);
            if (settings) SettingsBearers.Add(bearer);
            bool renewed = bearer == NewToken;
            if (renewed && path == "/api/user/getcurrentuser")
            {
                RenewedProfiles++;
                if (ProfileHold is { } hold) await hold.WaitForRelease();
                if (ProfileStatus != HttpStatusCode.OK) return new(ProfileStatus);
            }
            else if (renewed && RefuseRenewedRequests || bearer == "first" && Expired && (!RefuseOnlyWrites || request.Content != null))
            {
                Refusals++;
                if (request.Content is { } body)
                {
                    RefusedWrites++;
                    await body.CopyToAsync(Stream.Null, cancellationToken);
                }
                if (RefusalHold is { } hold && path.EndsWith("/" + hold.Action, StringComparison.Ordinal))
                    await hold.WaitForRelease();
                if (renewed && RenewedRefusalHold is { } renewedHold)
                {
                    RenewedRefusalHold = null;
                    await renewedHold.WaitForRelease();
                }
                return new(HttpStatusCode.Unauthorized);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }
}
