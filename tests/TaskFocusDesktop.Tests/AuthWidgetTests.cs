using System.Windows.Threading;
using Caliburn.Micro;
using Microsoft.Extensions.Configuration;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusDesktop.ViewModels.SidePanel;
using TaskFocusDesktop.ViewModels.TopPanel;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Models;
using TaskFocusUI.Library.Tests;

namespace TaskFocusDesktop.Tests;

public sealed class AuthWidgetTests
{
    [Fact]
    public Task ASavedNameFromSettingsShowsInTheStrip() => WpfThread.Run(async () =>
    {
        using var f = await TypedTextTests.Fixture.Open(ViewCatalog.MainContentView.Settings);
        var strip = Assert.IsType<AuthWidgetViewModel>(f.Shell.TopWidgetPanel);
        await ((IActivate)f.Shell).ActivateAsync(default);
        await f.Type(f.FirstName, "New name");
        await f.PressToday(menuHasTheKeyboard: false);
        await f.Sync();

        Assert.Equal("New name", f.Edits.Account.User.FirstName);
        Assert.Equal("New name", strip.UserFirstNameStr);
    });

    [Fact]
    public Task TheNextSuccessfulSyncShowsANameSavedBeforeALaterRequestFailed() => WpfThread.Run(async () =>
    {
        using var f = await TypedTextTests.Fixture.Open(ViewCatalog.MainContentView.Settings);
        var strip = Assert.IsType<AuthWidgetViewModel>(f.Shell.TopWidgetPanel);
        await ((IActivate)f.Shell).ActivateAsync(default);
        await f.Type(f.FirstName, "New name");
        await f.PressToday(menuHasTheKeyboard: false);

        f.Edits.Api.RejectTaskLists = true;
        Assert.False(await f.Edits.Sync.TrySync());
        await f.Settle();
        Assert.Equal("New name", f.Edits.Account.User.FirstName);
        Assert.Equal("first", strip.UserFirstNameStr);

        f.Edits.Api.RejectTaskLists = false;
        await f.Sync();
        Assert.Equal("New name", strip.UserFirstNameStr);
    });

    [Fact]
    public Task ANameFromAnotherDeviceShowsInTheStripAfterSync() => WpfThread.Run(async () =>
    {
        using var f = await TypedTextTests.Fixture.Open(ViewCatalog.MainContentView.Settings);
        var strip = Assert.IsType<AuthWidgetViewModel>(f.Shell.TopWidgetPanel);
        await ((IActivate)f.Shell).ActivateAsync(default);
        f.ChangeUserElsewhere(user => user.FirstName = "Elsewhere");
        await f.Sync();

        Assert.Equal("Elsewhere", f.FirstName.Text);
        Assert.Equal("Elsewhere", strip.UserFirstNameStr);
    });

    [Fact]
    public Task TheStripUsesTheSignInNameUntilUserDataLoads() => WpfThread.Run(async () =>
    {
        using var f = new SessionFixture();
        var user = new LoggedInUserModel { FirstName = "Sign-in name" };
        var strip = new AuthWidgetViewModel(user, new EventAggregator(), new AppState(), f.Data, f.State);
        await ((IActivate)strip).ActivateAsync(default);

        Assert.Null(f.Data.GetDataStateCurrentUser());
        Assert.Equal("Sign-in name", strip.UserFirstNameStr);

        f.Api.Accounts["first"].User.FirstName = "Loaded name";
        Assert.True(await f.SignIn("first"));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal("Loaded name", strip.UserFirstNameStr);
        await ((IDeactivate)strip).DeactivateAsync(true, default);
    });

    [Fact]
    public Task TheOldStripKeepsItsNameAfterSignOutAndSignIn() => WpfThread.Run(async () =>
    {
        var user = new LoggedInUserModel();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["api"] = "https://taskfocus.test" }).Build();
        APIHelper api = null!;
        using var f = new SessionFixture(connect: server => api = APIHelper.WithTransport(user, configuration, server));
        using var client = api.APIClient;
        await api.GetLoggedInUserInfoAsync("first");
        Assert.True(await f.Sync.TrySync());

        var events = new EventAggregator();
        var app = new AppState { IsAuthenticated = true, AppWindowHeight = 800 };
        var savedSignIn = new SessionSignInTests.SavedSignIn();
        var stripState = new StripDataState(f.State);
        var previous = IoC.GetInstance;
        IoC.GetInstance = (type, _) => type.Name switch
        {
            nameof(AuthWidgetViewModel) => new AuthWidgetViewModel(user, events, app, f.Data, stripState),
            nameof(NavMenuViewModel) => new NavMenuViewModel(events, app),
            nameof(InboxViewModel) => new InboxViewModel(events, app, null!, f.State, f.Data, f.Helper),
            nameof(LoginWidgetViewModel) => new LoginWidgetViewModel(api, null!, events, app, f.Data, savedSignIn),
            nameof(HomeViewModel) => new HomeViewModel(events, app, new UserEndpoint(api)),
            _ => throw new InvalidOperationException(type.Name)
        };

        try
        {
            var shell = new CollectionDialogTests.TestShell(api, user, events, f.Data, f.Sync, f.Helper, f.State, app, savedSignIn);
            await ((IActivate)shell).ActivateAsync(default);
            var oldStrip = Assert.IsType<AuthWidgetViewModel>(shell.TopWidgetPanel);
            var oldName = oldStrip.UserFirstNameStr;
            Assert.Equal(1, stripState.ListenerCount);
            await shell.HandleAsync(new AuthStatusChangedEvent(false, f.Data.SessionToken), default);
            Assert.IsType<LoginWidgetViewModel>(shell.TopWidgetPanel);
            Assert.False(oldStrip.IsActive);
            Assert.Equal(0, stripState.ListenerCount);

            await api.GetLoggedInUserInfoAsync("second");
            Assert.True(await f.Sync.TrySync());
            await shell.HandleLogIn();
            var newStrip = Assert.IsType<AuthWidgetViewModel>(shell.TopWidgetPanel);
            Assert.NotSame(oldStrip, newStrip);
            Assert.Equal("second", newStrip.UserFirstNameStr);
            Assert.Equal(1, stripState.ListenerCount);
            Assert.Equal(oldName, oldStrip.UserFirstNameStr);
            await ((IDeactivate)shell).DeactivateAsync(true, default);
            Assert.Equal(0, stripState.ListenerCount);
        }
        finally
        {
            IoC.GetInstance = previous;
            f.Data.ResetDataStateOnLogout();
        }
    });

    private sealed class StripDataState(IDataState source) : IDataState
    {
        private readonly List<DataStateChangedHandler> _listeners = [];

        internal int ListenerCount => _listeners.Count;

        public event DataStateChangedHandler DataStateChanged
        {
            add
            {
                source.DataStateChanged += value;
                _listeners.Add(value);
            }
            remove
            {
                Assert.True(_listeners.Remove(value), "The strip removed a handler it had not registered.");
                source.DataStateChanged -= value;
            }
        }

        public void InvokeDataStateChanged(string propertyName) => source.InvokeDataStateChanged(propertyName);
    }
}
