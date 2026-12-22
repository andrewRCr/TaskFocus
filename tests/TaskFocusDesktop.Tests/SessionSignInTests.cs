using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Caliburn.Micro;
using MaterialDesignThemes.Wpf;
using Microsoft.Extensions.Configuration;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusDesktop.ViewModels.SidePanel;
using TaskFocusDesktop.ViewModels.TopPanel;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Models;
using TaskFocusUI.Library.Tests;

namespace TaskFocusDesktop.Tests;

public sealed class SessionSignInTests
{
    private const string EndedMessage = "Your sign-in has ended, so new changes can't be saved. Log out and sign in again.";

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
    public Task ASignInThatCannotBeRestoredShowsOneMessage(string result) => WpfThread.Run(async () =>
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

        var notice = Assert.Single(f.Shell.Notices);
        Assert.Equal(EndedMessage, notice.Message);
        Assert.Equal("Signed out", f.Shell.SyncStatusStr);
        Assert.Same(notice, f.Shell.OpenNotice);
        Assert.Equal(1, f.SavedSignIn.Reads);
        Assert.Equal(result is "missing" or "unreadable" ? 0 : 1, f.Server.SignInRequests);
        Assert.Equal(result.StartsWith("renewed", StringComparison.Ordinal) ? 1 : 0, f.Server.RenewedProfiles);
        Assert.Equal("first", f.User.Id);
        Assert.Empty(f.Session.Api.Writes);
        f.Shell.EndSessionForClose();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Null(f.Shell.OpenNotice);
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
        Assert.Single(f.Shell.Notices);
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
    public Task AFailedFinalSaveOffersAChoiceWithoutOpeningAnotherMessage(bool signOut) => WpfThread.Run(async () =>
    {
        using var f = await Fixture.Start();
        f.EditAfterExpiry();
        f.Server.TokenStatus = HttpStatusCode.Unauthorized;
        Assert.True(await LeaveOrOfferChoice(signOut ? f.LogOut : f.Close, () => Assert.Empty(f.Shell.Notices)));
        Assert.False(f.Session.Data.SessionToken.IsCancellationRequested);
        Assert.Empty(f.Session.Api.Writes);
    });

    private static async Task<bool> LeaveOrOfferChoice(Func<Task> leave, System.Action? inspectChoice = null)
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
                finally { Stay(); }
            }
            await leaving;
            return offeredChoice;
        }
        finally { host.DialogOpened -= OnOpened; }
    }

    private static void Stay()
    {
        var content = Assert.IsType<StackPanel>(WpfThread.ShellHost.DialogContent);
        var buttons = Assert.IsType<StackPanel>(content.Children[1]);
        Assert.IsType<Button>(buttons.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task AssertArrived(SessionApi.HeldReply reply, Task request)
    {
        var arrived = reply.Arrived;
        Assert.Same(arrived, await Task.WhenAny(arrived, request));
        Assert.True(arrived.IsCompletedSuccessfully);
    }

    private static async Task AssertRefused(Task request) =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<HttpRequestException>(() => request)).StatusCode);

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

        internal static async Task<Fixture> Start()
        {
            var f = new Fixture();
            try
            {
                await f.Api.GetLoggedInUserInfoAsync("first");
                Assert.True(await f.Session.Sync.TrySync());
                f.Server.SettingsBearers.Clear();
                IoC.GetInstance = (type, _) => type.Name switch
                {
                    nameof(AuthWidgetViewModel) => new AuthWidgetViewModel(f.User, f._events, f._app, f.Session.Data),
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
            (Shell?.MainContentPanel as InboxViewModel)?.StopWatchingTaskData();
            Session.Data.ResetDataStateOnLogout();
            Api?.APIClient.Dispose();
            Session.Dispose();
        }
    }

    internal sealed class SavedSignIn : ISavedSignIn
    {
        internal string? State { get; set; }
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
                _ => ("first", "password")
            };
        }
        public void Save(string username, string password) => throw new InvalidOperationException();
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
        internal HttpStatusCode TokenStatus { get; set; } = HttpStatusCode.OK;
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
                var values = await request.Content!.ReadAsStringAsync(cancellationToken);
                Assert.Contains("password=password", values);
                var account = values.Contains("username=second", StringComparison.Ordinal) ? "second" : "first";
                if (TokenHold is { } hold) await hold.WaitForRelease();
                if (TokenStatus != HttpStatusCode.OK) return new(TokenStatus);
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
                if (renewed && RenewedRefusalHold is { } renewedHold) await renewedHold.WaitForRelease();
                return new(HttpStatusCode.Unauthorized);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }
}
